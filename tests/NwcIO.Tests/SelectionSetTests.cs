using System.Text;
using NwcIO.Internal.Container;
using NwcIO.Model;
using NwcIO.Model.Sets;
using Xunit;

namespace NwcIO.Tests;

public class SelectionSetTests
{
    [Theory]
    [InlineData(5)]
    [InlineData(int.MaxValue)]
    [InlineData(-1)]
    [InlineData(0)]
    public void Open_MalformedBinarySelectionXml_SkipsSets(int xmlLength)
    {
        using var payload = new MemoryStream();
        using var writer = new BinaryWriter(payload);
        writer.Write(100);
        writer.Write(105);
        writer.Write(1);
        writer.Write(xmlLength);
        writer.Write(Encoding.UTF8.GetBytes("<abc "));
        using var file = new MemoryStream(NwcContainerWriter.Write([payload.ToArray()]));

        Assert.Empty(NwcDocument.Open(file).SelectionSets);
    }

    [Fact]
    public void Open_MalformedDirectSelectionXml_SkipsSets()
    {
        using var file = new MemoryStream(NwcContainerWriter.Write([Encoding.UTF8.GetBytes("<selectionsets><x")]));

        Assert.Empty(NwcDocument.Open(file).SelectionSets);
    }

    private static string NestedFolders(int depth) =>
        "<exchange><selectionsets>" +
        string.Concat(Enumerable.Repeat("<viewfolder name=\"f\">", depth)) +
        "<selectionset name=\"s\"/>" +
        string.Concat(Enumerable.Repeat("</viewfolder>", depth)) +
        "</selectionsets></exchange>";

    [Fact]
    public void Read_RejectsFoldersNestedPastTheLimitInsteadOfOverflowingTheStack()
    {
        using var deepest = new MemoryStream(Encoding.UTF8.GetBytes(NestedFolders(NwcXmlSetSerializer.MaxFolderDepth)));
        var item = Assert.Single(NwcXmlSetSerializer.Read(deepest));
        for (int level = 1; level < NwcXmlSetSerializer.MaxFolderDepth; level++)
        {
            item = Assert.Single(Assert.IsType<NwcSelectionSetFolder>(item).Children);
        }
        var leaf = Assert.IsType<NwcSelectionSet>(Assert.Single(Assert.IsType<NwcSelectionSetFolder>(item).Children));
        Assert.Equal("s", leaf.Name);

        using var tooDeep = new MemoryStream(Encoding.UTF8.GetBytes(NestedFolders(NwcXmlSetSerializer.MaxFolderDepth + 1)));
        Assert.Throws<InvalidDataException>(() => NwcXmlSetSerializer.Read(tooDeep));

        // Through a document: shallow folders read, and 20000 levels overflowed the stack and ended the process
        Assert.Single(OpenFramedSets(NestedFolders(3)).SelectionSets);
        Assert.Empty(OpenFramedSets(NestedFolders(20_000)).SelectionSets);
    }

    [Fact]
    public void Open_ReportsSetFoldersNestedPastTheLimitInsteadOfDroppingThemQuietly()
    {
        // A shallow set beside a branch one level too deep: the stream's sets are not read, and the document says so
        string tooDeep = NestedFolders(NwcXmlSetSerializer.MaxFolderDepth + 1)
            .Replace("<selectionsets>", "<selectionsets><selectionset name=\"shallow\"/>", StringComparison.Ordinal);
        var document = OpenFramedSets(tooDeep);
        Assert.Empty(document.SelectionSets);
        var diagnostic = Assert.Single(document.Diagnostics, d => d.Code == "selection-sets-unreadable");
        Assert.Equal(NwcDiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal(0, diagnostic.StreamIndex);
        Assert.Throws<InvalidDataException>(() => OpenFramedSets(tooDeep, new NwcReaderOptions { Strict = true }));

        // Folders at the limit read as before, and a stream that is no set XML is still skipped quietly
        var deepest = OpenFramedSets(NestedFolders(NwcXmlSetSerializer.MaxFolderDepth), new NwcReaderOptions { Strict = true });
        Assert.Single(deepest.SelectionSets);
        Assert.DoesNotContain(OpenFramedSets("<selectionsets><x").Diagnostics, d => d.Code == "selection-sets-unreadable");
    }

    [Theory]
    [InlineData(true, "<selectionsets>")]
    [InlineData(false, "<selectionsets>")]
    [InlineData(true, "<selectionsets >")]
    [InlineData(false, "<selectionsets\n>")]
    public void Open_ReportsSetFoldersNestedPastTheLimitWhateverTheSetIsNamed(bool framed, string element)
    {
        // A set named after a node class must not make the stream read as a scene tree, however the element is spelled
        string Named(int depth) => NestedFolders(depth)
            .Replace("<selectionsets>", element + "<selectionset name=\"LcRevitExport\"/>", StringComparison.Ordinal);
        NwcDocument Open(string xml, bool strict)
        {
            var options = new NwcReaderOptions { Strict = strict };
            if (framed) return OpenFramedSets(xml, options);
            using var file = new MemoryStream(NwcContainerWriter.Write([Encoding.UTF8.GetBytes(xml)]));
            return NwcDocument.Open(file, options);
        }

        var accepted = Open(Named(NwcXmlSetSerializer.MaxFolderDepth), strict: true);
        Assert.Equal(["LcRevitExport", "f"], accepted.SelectionSets.Select(item => item.Name));

        var tooDeep = Open(Named(NwcXmlSetSerializer.MaxFolderDepth + 1), strict: false);
        Assert.Empty(tooDeep.SelectionSets);
        Assert.Single(tooDeep.Diagnostics, d => d.Code == "selection-sets-unreadable");
        Assert.Throws<InvalidDataException>(() => Open(Named(NwcXmlSetSerializer.MaxFolderDepth + 1), strict: true));
    }

    [Fact]
    public void Open_ReportsSetFoldersNestedPastTheLimitBehindLeadingWhiteSpaceWithEitherCatalogSetting()
    {
        // The white space runs past the bytes a deferred stream keeps for its classification
        byte[] xml = Encoding.UTF8.GetBytes(new string(' ', 640) + NestedFolders(NwcXmlSetSerializer.MaxFolderDepth + 1));
        byte[] file = NwcContainerWriter.Write([xml]);
        foreach (bool keepCatalog in new[] { true, false })
        {
            using var input = new MemoryStream(file);
            var document = NwcDocument.Open(input, new NwcReaderOptions { KeepStreamCatalog = keepCatalog });
            Assert.Single(document.Diagnostics, d => d.Code == "selection-sets-unreadable");
        }
    }

    [Fact]
    public void Classify_TakesForSetXmlOnlyATagWithANameWithinTheDeclaredPayload()
    {
        static byte[] Words(params int[] words) => words.SelectMany(BitConverter.GetBytes).ToArray();
        byte[] token = Encoding.ASCII.GetBytes("<selectionsets>");

        // A property record whose first word is 60, '<' followed by zero bytes, with the element text in a string value
        byte[] record = [.. Words(60, 52), .. Encoding.ASCII.GetBytes("LcRevitPropertyElementName"), .. Words(15), .. token, .. new byte[16]];
        Assert.Equal(NwcIO.Internal.Container.NwcStreamKind.SceneTree, NwcIO.Internal.Parsing.StreamClassifier.ClassifyPrefix(record, record.Length));

        // A GUID table that starts like a frame claiming a one-byte payload, the element text after it
        byte[] guids = [.. Words(100, 105, 1, 1), .. token, .. new byte[8 + 105 * 16 - 16 - token.Length]];
        Assert.Equal(NwcIO.Internal.Container.NwcStreamKind.Guids, NwcIO.Internal.Parsing.StreamClassifier.ClassifyPrefix(guids, guids.Length));

        // A GUID table whose claimed payload starts like a tag but is no XML
        byte[] tagLike = [.. Words(100, 105, 1, 8 + 105 * 16 - 16), .. Encoding.ASCII.GetBytes("<a"), 0, .. Encoding.ASCII.GetBytes("ABCD<selectionsets >")];
        byte[] guidsWithTag = [.. tagLike, .. new byte[8 + 105 * 16 - tagLike.Length]];
        Assert.Equal(NwcIO.Internal.Container.NwcStreamKind.Guids, NwcIO.Internal.Parsing.StreamClassifier.ClassifyPrefix(guidsWithTag, guidsWithTag.Length));

        // Set XML, framed or not, is recognised
        byte[] bare = Encoding.UTF8.GetBytes("\uFEFF <exchange><selectionsets/></exchange>");
        Assert.Equal(NwcIO.Internal.Container.NwcStreamKind.SelectionSets, NwcIO.Internal.Parsing.StreamClassifier.ClassifyPrefix(bare, bare.Length));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Open_FindsSetXmlBehindALongCommentNamingANodeClass(bool framed, bool keepCatalog)
    {
        string Commented(int depth) => "<!--LcRevitExport " + new string('x', 300) + "-->" + NestedFolders(depth);
        NwcDocument Open(string xml, bool strict)
        {
            var options = new NwcReaderOptions { Strict = strict, KeepStreamCatalog = keepCatalog };
            if (framed) return OpenFramedSets(xml, options);
            using var file = new MemoryStream(NwcContainerWriter.Write([Encoding.UTF8.GetBytes(xml)]));
            return NwcDocument.Open(file, options);
        }

        Assert.Single(Open(Commented(NwcXmlSetSerializer.MaxFolderDepth), strict: true).SelectionSets);
        Assert.Single(Open(Commented(NwcXmlSetSerializer.MaxFolderDepth + 1), strict: false).Diagnostics, d => d.Code == "selection-sets-unreadable");
        Assert.Throws<InvalidDataException>(() => Open(Commented(NwcXmlSetSerializer.MaxFolderDepth + 1), strict: true));
    }

    [Fact]
    public void Open_ReadsASetStreamBeforeAStreamThatOnlyLooksLikeACatalog()
    {
        // [3][1][S][S-8][4][4] reads as a catalog of one chunk, the set stream before it, but no geometry record starts there
        static byte[] Framed(string xml)
        {
            byte[] text = Encoding.UTF8.GetBytes(xml);
            return [.. BitConverter.GetBytes(100), .. BitConverter.GetBytes(105), .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(text.Length), .. text];
        }

        static byte[] Catalog(int size) => new[] { 3, 1, size, size - 8, 4, 4 }.SelectMany(BitConverter.GetBytes).ToArray();
        string twoSets = "<exchange><selectionsets><selectionset name=\"a\"/><selectionset name=\"b\"/></selectionsets></exchange>";
        byte[] shallow = Framed(twoSets);
        using (var input = new MemoryStream(NwcContainerWriter.Write([shallow, Catalog(shallow.Length)])))
        {
            Assert.Equal(["a", "b"], NwcDocument.Open(input).SelectionSets.Select(item => item.Name));
        }

        byte[] deep = Framed(NestedFolders(NwcXmlSetSerializer.MaxFolderDepth + 1));
        byte[] file = NwcContainerWriter.Write([deep, Catalog(deep.Length)]);
        using (var input = new MemoryStream(file))
        {
            Assert.Single(NwcDocument.Open(input).Diagnostics, d => d.Code == "selection-sets-unreadable");
        }

        using (var input = new MemoryStream(file))
        {
            Assert.Throws<InvalidDataException>(() => NwcDocument.Open(input, new NwcReaderOptions { Strict = true }));
        }
    }

    [Fact]
    public void Open_DoesNotReadSetsFromAGeometryChunkThatStartsLikeSetXml()
    {
        // A writer mesh record split at the start of its name, which is set XML with folders nested too deep and
        // whose length needs no padding, so the chunk after the split is well-formed XML
        string name = NestedFolders(NwcXmlSetSerializer.MaxFolderDepth + 1);
        name += new string(' ', (4 - Encoding.UTF8.GetByteCount(name) % 4) % 4);
        var mesh = new NwcMesh { Id = 7, Name = name, Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], Indices = [0, 1, 2] };
        NwcIO.Internal.Container.NwcStreamSerializer.BuildGeometryAndTocStreams([mesh], out byte[] record, out _);
        int at = record.AsSpan().IndexOf(Encoding.UTF8.GetBytes("<exchange>"));
        Assert.True(at > 0);
        byte[] head = record[..at];
        byte[] tail = record[at..];
        byte[] splitToc = [.. new[] { 1, 2, head.Length, tail.Length, record.Length }.SelectMany(BitConverter.GetBytes)];
        byte[] tooDeep = Encoding.UTF8.GetBytes(name);

        using (var input = new MemoryStream(NwcContainerWriter.Write([head, tail, splitToc])))
        {
            var document = NwcDocument.Open(input, new NwcReaderOptions { Strict = true });
            var read = Assert.Single(document.Meshes);
            Assert.Equal(7, read.Id);
            Assert.Equal([0, 1, 2], read.Indices);

            // The chunk may be a set stream as well, so its depth is reported, as a warning
            var warning = Assert.Single(document.Diagnostics, d => d.Code == "selection-sets-unreadable");
            Assert.Equal(NwcDiagnosticSeverity.Warning, warning.Severity);
        }

        // A real set stream after the catalog is still reported as an error
        foreach (bool readMeshes in new[] { true, false })
        {
            using var input = new MemoryStream(NwcContainerWriter.Write([head, tail, splitToc, tooDeep]));
            var document = NwcDocument.Open(input, new NwcReaderOptions { ReadMeshes = readMeshes });
            Assert.Single(document.Diagnostics, d => d.Code == "selection-sets-unreadable" && d.Severity == NwcDiagnosticSeverity.Error);
        }
    }

    [Fact]
    public void Open_TellsAGeometryChunkFromASetStreamByTheCatalogsRecordBoundaries()
    {
        static byte[] Words(params int[] words) => words.SelectMany(BitConverter.GetBytes).ToArray();
        static byte[] Framed(string xml)
        {
            byte[] text = Encoding.UTF8.GetBytes(xml);
            return [.. Words(100, 105, 1, text.Length), .. text];
        }

        var triangle = new NwcMesh { Id = 3, Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], Indices = [0, 1, 2] };
        NwcIO.Internal.Container.NwcStreamSerializer.BuildGeometryAndTocStreams([triangle], out byte[] record, out _);

        // A set stream that starts a record of its own, by a catalog of two chunks and two records, stays a set stream
        foreach (int depth in new[] { 1, NwcXmlSetSerializer.MaxFolderDepth + 1 })
        {
            byte[] set = Framed(NestedFolders(depth));
            byte[] catalog = Words(2, 2, record.Length, set.Length, record.Length, set.Length);
            using var input = new MemoryStream(NwcContainerWriter.Write([record, set, catalog]));
            var document = NwcDocument.Open(input);
            Assert.Equal(3, Assert.Single(document.Meshes).Id);
            if (depth == 1)
            {
                Assert.Single(document.SelectionSets);
                using var saved = new MemoryStream();
                document.Save(saved);
                saved.Position = 0;
                Assert.Single(NwcDocument.Open(saved).SelectionSets);
            }
            else
            {
                Assert.Single(document.Diagnostics, d => d.Code == "selection-sets-unreadable");
            }
        }

        // A record split after 16 bytes and again at its XML name: no chunk after the first starts a record, so both
        // continue the geometry, though the first is too short to be taken for a geometry header
        string name = NestedFolders(NwcXmlSetSerializer.MaxFolderDepth + 1);
        name += new string(' ', (4 - Encoding.UTF8.GetByteCount(name) % 4) % 4);
        var named = new NwcMesh { Id = 7, Name = name, Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], Indices = [0, 1, 2] };
        NwcIO.Internal.Container.NwcStreamSerializer.BuildGeometryAndTocStreams([named], out byte[] namedRecord, out _);
        int at = namedRecord.AsSpan().IndexOf(Encoding.UTF8.GetBytes("<exchange>"));
        byte[][] chunks = [namedRecord[..16], namedRecord[16..at], namedRecord[at..]];
        byte[] splitCatalog = Words([1, 3, .. chunks.Select(c => c.Length), namedRecord.Length]);
        using (var input = new MemoryStream(NwcContainerWriter.Write([.. chunks, splitCatalog])))
        {
            var document = NwcDocument.Open(input, new NwcReaderOptions { Strict = true });
            var read = Assert.Single(document.Meshes);
            Assert.Equal(7, read.Id);
            Assert.Equal([0, 1, 2], read.Indices);
        }
    }

    [Fact]
    public void Classify_KeepsAGuidTableWhoseFramedPayloadOnlyStartsLikeSetXml()
    {
        static byte[] Words(params int[] words) => words.SelectMany(BitConverter.GetBytes).ToArray();
        int length = 8 + 105 * 16;
        byte[] start = Encoding.ASCII.GetBytes("<exchange><selectionsets/>");

        // [100][105] also opens a GUID table of 105 entries; its claimed payload is set-like text, then binary
        byte[] guids = [.. Words(100, 105, 1, length - 16), .. start, .. Enumerable.Repeat((byte)0xFF, length - 16 - start.Length)];
        Assert.Equal(NwcIO.Internal.Container.NwcStreamKind.Guids, NwcIO.Internal.Parsing.StreamClassifier.ClassifyPrefix(guids, guids.Length));
        using (var input = new MemoryStream(NwcContainerWriter.Write([guids])))
        {
            var document = NwcDocument.Open(input, new NwcReaderOptions { Strict = true });
            Assert.Equal(105, document.Guids.Count);
            Assert.Empty(document.SelectionSets);
        }

        // Complete set XML of the same byte count is still a set stream
        string xml = "<exchange><selectionsets><selectionset name=\"s\"/></selectionsets></exchange>";
        xml += new string(' ', length - 16 - Encoding.UTF8.GetByteCount(xml));
        byte[] sets = [.. Words(100, 105, 1, length - 16), .. Encoding.UTF8.GetBytes(xml)];
        Assert.Equal(length, sets.Length);
        Assert.Equal(NwcIO.Internal.Container.NwcStreamKind.SelectionSets, NwcIO.Internal.Parsing.StreamClassifier.ClassifyPrefix(sets, sets.Length));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Open_FindsSetXmlBehindACommentLongerThanAnySniff(bool framed, bool keepCatalog)
    {
        string Commented(int depth) => "<!--LcRevitExport " + new string('x', 70 * 1024) + "-->" + NestedFolders(depth);
        NwcDocument Open(string xml, bool strict)
        {
            var options = new NwcReaderOptions { Strict = strict, KeepStreamCatalog = keepCatalog };
            if (framed) return OpenFramedSets(xml, options);
            using var file = new MemoryStream(NwcContainerWriter.Write([Encoding.UTF8.GetBytes(xml)]));
            return NwcDocument.Open(file, options);
        }

        Assert.Single(Open(Commented(NwcXmlSetSerializer.MaxFolderDepth), strict: true).SelectionSets);
        Assert.Single(Open(Commented(NwcXmlSetSerializer.MaxFolderDepth + 1), strict: false).Diagnostics, d => d.Code == "selection-sets-unreadable");
        Assert.Throws<InvalidDataException>(() => Open(Commented(NwcXmlSetSerializer.MaxFolderDepth + 1), strict: true));
    }

    [Fact]
    public void Open_KeepsAGuidTableWithCompleteSetXmlInsideItsFirstBytes()
    {
        static byte[] Words(params int[] words) => words.SelectMany(BitConverter.GetBytes).ToArray();
        int length = 8 + 105 * 16;
        byte[] xml = Encoding.UTF8.GetBytes("<exchange><selectionsets><selectionset name=\"s\"/></selectionsets></exchange>");
        byte[] guids = [.. Words(100, 105, 1, xml.Length), .. xml, .. Enumerable.Repeat((byte)0xA5, length - 16 - xml.Length)];

        using var input = new MemoryStream(NwcContainerWriter.Write([guids]));
        var document = NwcDocument.Open(input, new NwcReaderOptions { Strict = true });
        Assert.Equal(105, document.Guids.Count);
        Assert.Empty(document.SelectionSets);
        using var saved = new MemoryStream();
        document.Save(saved);
        saved.Position = 0;
        Assert.Equal(105, NwcDocument.Open(saved).Guids.Count);
    }

    [Fact]
    public void Open_ReadsASetListedByACatalogThatDescribesNoGeometry()
    {
        static byte[] Words(params int[] words) => words.SelectMany(BitConverter.GetBytes).ToArray();
        var triangle = new NwcMesh { Id = 3, Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], Indices = [0, 1, 2] };
        NwcIO.Internal.Container.NwcStreamSerializer.BuildGeometryAndTocStreams([triangle], out byte[] record, out _);
        foreach (int depth in new[] { 1, NwcXmlSetSerializer.MaxFolderDepth + 1 })
        {
            byte[] text = Encoding.UTF8.GetBytes(NestedFolders(depth));
            byte[] set = [.. Words(100, 105, 1, text.Length), .. text];
            int g = record.Length, n = set.Length;
            byte[] catalog = Words(6, 2, g, n, g + 4, 4, 4, 4, 4, n - 20);
            using var input = new MemoryStream(NwcContainerWriter.Write([record, set, catalog]));
            var document = NwcDocument.Open(input);
            Assert.Equal(3, Assert.Single(document.Meshes).Id);
            if (depth == 1)
            {
                Assert.Single(document.SelectionSets);
                using var saved = new MemoryStream();
                document.Save(saved);
                saved.Position = 0;
                Assert.Single(NwcDocument.Open(saved).SelectionSets);
            }
            else
            {
                Assert.Single(document.Diagnostics, d => d.Code == "selection-sets-unreadable");
            }
        }
    }

    [Theory]
    [InlineData("utf8-accented", true)]
    [InlineData("utf8-accented", false)]
    [InlineData("utf16", true)]
    [InlineData("utf16", false)]
    public void Open_ReportsDeepSetsInXmlOfAnyEncodingNamedAfterANodeClass(string encoding, bool framed)
    {
        string Xml(int depth)
        {
            string wrapper = encoding == "utf8-accented" ? "\u00C9change" : "exchange";
            return "<" + wrapper + "><selectionsets><selectionset name=\"LcRevitExport\"/>" +
                string.Concat(Enumerable.Repeat("<viewfolder name=\"f\">", depth)) + "<selectionset name=\"s\"/>" +
                string.Concat(Enumerable.Repeat("</viewfolder>", depth)) + "</selectionsets></" + wrapper + ">";
        }

        byte[] Bytes(int depth) => encoding == "utf16"
            ? [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(Xml(depth))]
            : Encoding.UTF8.GetBytes(Xml(depth));
        NwcDocument Open(int depth, bool strict)
        {
            byte[] payload = Bytes(depth);
            byte[] stream = framed
                ? [.. BitConverter.GetBytes(100), .. BitConverter.GetBytes(105), .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(payload.Length), .. payload]
                : payload;
            using var file = new MemoryStream(NwcContainerWriter.Write([stream]));
            return NwcDocument.Open(file, new NwcReaderOptions { Strict = strict });
        }

        Assert.Equal(2, Open(NwcXmlSetSerializer.MaxFolderDepth, strict: true).SelectionSets.Count);
        Assert.Single(Open(NwcXmlSetSerializer.MaxFolderDepth + 1, strict: false).Diagnostics, d => d.Code == "selection-sets-unreadable");
        Assert.Throws<InvalidDataException>(() => Open(NwcXmlSetSerializer.MaxFolderDepth + 1, strict: true));
    }

    [Fact]
    public void Open_DoesNotParseOrdinarySetXmlWhenSetsAreNotRead()
    {
        var builder = new NwcDocumentBuilder().SetFileInfo("Sets.rvt");
        for (int i = 0; i < 25_000; i++) builder.AddSelectionSet(new NwcSelectionSet { Name = "s" + i });
        byte[] file = builder.Build().ToByteArray();
        var options = new NwcReaderOptions { KeepStreamCatalog = false, ReadSelectionSets = false };
        long Measure()
        {
            using var input = new MemoryStream(file);
            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.Empty(NwcDocument.Open(input, options).SelectionSets);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Measure();
        long least = Enumerable.Range(0, 3).Min(_ => Measure());

        // Inflating the set stream is all the work its bytes cost: no copy of it and no XML parse
        Assert.True(least < 2L * file.Length + (1 << 20), $"{least} bytes allocated for a {file.Length}-byte file");
    }

    [Fact]
    public void ManifestRead_ChecksSetDepthWithoutReindentingTheSetTree()
    {
        static byte[] Manifest(int depth) =>
            Encoding.UTF8.GetBytes("<NavisworksProject><Sets>" + NestedFolders(depth) + "</Sets></NavisworksProject>");

        using var deep = new MemoryStream(Manifest(16_000));
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => NwcIO.Model.Clash.NwcNwfManifest.Read(deep));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 200L * 1024 * 1024);

        using var shallowInput = new MemoryStream(Manifest(3));
        var shallow = NwcIO.Model.Clash.NwcNwfManifest.Read(shallowInput);
        var folder = Assert.IsType<NwcSelectionSetFolder>(Assert.Single(shallow.Sets));
        Assert.Equal("f", folder.Name);
    }

    private static NwcSelectionSetFolder FolderChain(int depth)
    {
        var top = new NwcSelectionSetFolder("f");
        var folder = top;
        for (int level = 1; level < depth; level++)
        {
            var child = new NwcSelectionSetFolder("f");
            folder.Children.Add(child);
            folder = child;
        }
        folder.Children.Add(new NwcSelectionSet("s"));
        return top;
    }

    [Fact]
    public void Write_RefusesFoldersTheReaderWouldReject_BeforeWritingAnything()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-depth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 256 folders round-trip through XML and through a document, leaf included
            var deepest = FolderChain(NwcXmlSetSerializer.MaxFolderDepth);
            using (var xml = new MemoryStream())
            {
                NwcXmlSetSerializer.Write([deepest], xml);
                xml.Position = 0;
                Assert.Single(NwcXmlSetSerializer.Read(xml));
            }
            using var deepStream = new MemoryStream(new NwcDocumentBuilder().SetFileInfo("Deep.nwc").AddSelectionSet(deepest).Build().ToByteArray());
            var saved = NwcDocument.Open(deepStream);
            NwcSetItem item = Assert.Single(saved.SelectionSets);
            for (int level = 1; level < NwcXmlSetSerializer.MaxFolderDepth; level++)
            {
                item = Assert.Single(Assert.IsType<NwcSelectionSetFolder>(item).Children);
            }
            Assert.Equal("s", Assert.IsType<NwcSelectionSet>(Assert.Single(Assert.IsType<NwcSelectionSetFolder>(item).Children)).Name);

            // 257 are refused by every writer, and an existing file is left as it was
            var tooDeep = FolderChain(NwcXmlSetSerializer.MaxFolderDepth + 1);
            using var refused = new MemoryStream();
            Assert.Throws<ArgumentException>(() => NwcXmlSetSerializer.Write([tooDeep], refused));
            Assert.Equal(0, refused.Length);
            string xmlPath = Path.Join(dir, "sets.xml");
            string nwcPath = Path.Join(dir, "deep.nwc");
            File.WriteAllText(xmlPath, "before");
            File.WriteAllText(nwcPath, "before");
            Assert.Throws<ArgumentException>(() => NwcXmlSetSerializer.Save([tooDeep], xmlPath));
            var document = new NwcDocumentBuilder().SetFileInfo("Deep.nwc").AddSelectionSet(tooDeep).Build();
            Assert.Throws<ArgumentException>(() => document.ToByteArray());
            Assert.Throws<ArgumentException>(() => document.Save(nwcPath));
            Assert.Equal("before", File.ReadAllText(xmlPath));
            Assert.Equal("before", File.ReadAllText(nwcPath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Write_ChecksFolderDepthWithoutAllocatingPerFlatSet()
    {
        var sets = Enumerable.Range(0, 20_000).Select(i => (NwcSetItem)new NwcSelectionSet($"set{i}", [i])).ToList();
        using var stream = new MemoryStream(16 << 20);
        NwcXmlSetSerializer.Write(sets, stream);
        long written = stream.Length;

        stream.SetLength(0);
        long before = GC.GetAllocatedBytesForCurrentThread();
        NwcXmlSetSerializer.Write(sets, stream);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(written, stream.Length);
        // A depth check with a stack of its own per set cost about 120 bytes per set more
        Assert.True(allocated < 600L * sets.Count, $"writing {sets.Count} sets allocated {allocated} bytes");
    }

    [Fact]
    public void Write_And_Save_EnumerateTheirSetsOnce()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-sets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var xml = new MemoryStream();
            NwcXmlSetSerializer.Write(ReusedItem(), xml);
            xml.Position = 0;
            Assert.Equal(["walls", "doors"], NwcXmlSetSerializer.Read(xml).Select(set => set.Name));

            string path = Path.Join(dir, "sets.xml");
            NwcXmlSetSerializer.Save(ReusedItem(), path);
            Assert.Equal(["walls", "doors"], NwcXmlSetSerializer.Open(path).Select(set => set.Name));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // A single-pass source that yields one set object twice, renamed in between, and fails if enumerated again
    private static IEnumerable<NwcSetItem> ReusedItem()
    {
        var set = new NwcSelectionSet { Name = "walls" };
        bool used = false;
        return Enumerate();

        IEnumerable<NwcSetItem> Enumerate()
        {
            Assert.False(used, "The sets were enumerated twice.");
            used = true;
            yield return set;
            set.Name = "doors";
            yield return set;
        }
    }

    [Fact]
    public void NwfManifestSave_LeavesTheFileAsItWasWhenTheSetsCannotBeWritten()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-sets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Join(dir, "fed.nwf.xml");
            File.WriteAllText(path, "before");
            var manifest = new NwcIO.Model.Clash.NwcNwfManifest("Project");
            manifest.Sets.Add(FolderChain(NwcXmlSetSerializer.MaxFolderDepth + 1));

            Assert.Throws<ArgumentException>(() => manifest.Save(path));
            Assert.Equal("before", File.ReadAllText(path));
            string inNewFolder = Path.Join(dir, "new", "fed.nwf.xml");
            Assert.Throws<ArgumentException>(() => manifest.Save(inNewFolder));
            Assert.False(Directory.Exists(Path.Join(dir, "new")));
            using var stream = new MemoryStream();
            Assert.Throws<ArgumentException>(() => manifest.Write(stream));
            Assert.Equal(0, stream.Length);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void NwfManifestSave_StreamsAManifestWithoutSetsToTheFile()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-sets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Join(dir, "fed.nwf.xml");
            var manifest = new NwcIO.Model.Clash.NwcNwfManifest("Project");
            for (int i = 0; i < 20_000; i++)
            {
                manifest.ModelPaths.Add($@"C:\Models\Building\Level{i:D5}\Model{i:D5}.nwc");
            }

            manifest.Save(path);
            long before = GC.GetAllocatedBytesForCurrentThread();
            manifest.Save(path);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            // The file is several megabytes; staging it in memory would allocate more than that
            Assert.True(new FileInfo(path).Length > 1_000_000);
            Assert.True(allocated < 256 * 1024, $"saving allocated {allocated} bytes");
            Assert.Equal(20_000, NwcIO.Model.Clash.NwcNwfManifest.Open(path).ModelPaths.Count);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static NwcDocument OpenFramedSets(string xml, NwcReaderOptions? options = null)
    {
        using var payload = new MemoryStream();
        using var writer = new BinaryWriter(payload);
        byte[] text = Encoding.UTF8.GetBytes(xml);
        writer.Write(100);
        writer.Write(105);
        writer.Write(1);
        writer.Write(text.Length);
        writer.Write(text);
        using var file = new MemoryStream(NwcContainerWriter.Write([payload.ToArray()]));
        return NwcDocument.Open(file, options);
    }

    private static NwcDocument CreateSampleDocumentWithTree()
    {
        var root = new NwcNode { Id = 1, Name = "RootModel", Class = "LcOaModel" };
        var arch = new NwcNode { Id = 2, Name = "Architecture", Class = "LcOaLayer", Parent = root };
        var wall1 = new NwcNode { Id = 10, Name = "Basic Wall: Generic - 200mm", Class = "LcRevitData_Element", Parent = arch };
        var wall2 = new NwcNode { Id = 11, Name = "Curtain Wall: Storefront", Class = "LcRevitData_Element", Parent = arch };
        var col1 = new NwcNode { Id = 20, Name = "M_Concrete-Round-Column: 450mm", Class = "LcRevitData_Element", Parent = arch };

        arch.Children.Add(wall1);
        arch.Children.Add(wall2);
        arch.Children.Add(col1);
        root.Children.Add(arch);

        return NwcDocument.Create(rootNode: root);
    }

    [Fact]
    public void SelectionSet_ResolvesNodesByIdAndPath()
    {
        var doc = CreateSampleDocumentWithTree();
        var set = new NwcSelectionSet("SelectedWalls", [10, 11]);

        var resolved = set.ResolveNodes(doc);

        Assert.Equal(2, resolved.Count);
        Assert.Contains(resolved, n => n.Id == 10);
        Assert.Contains(resolved, n => n.Id == 11);
    }

    [Fact]
    public void SearchSet_EvaluatesDynamicConditions()
    {
        var doc = CreateSampleDocumentWithTree();
        var searchSet = new NwcSearchSet("All Columns",
        [
            new NwcSearchCondition("Item", "Name", NwcSearchOperator.Contains, "Column")
        ]);

        var matching = searchSet.Evaluate(doc);

        var col = Assert.Single(matching);
        Assert.Equal(20, col.Id);
        Assert.Contains("Column", col.Name);
    }

    [Fact]
    public void SearchSet_WildcardOperatorMatches()
    {
        var doc = CreateSampleDocumentWithTree();
        var searchSet = new NwcSearchSet("Walls Wildcard",
        [
            new NwcSearchCondition("Item", "Name", NwcSearchOperator.Wildcard, "*Wall*")
        ]);

        var matching = searchSet.Evaluate(doc);

        Assert.Equal(2, matching.Count);
        Assert.Contains(matching, n => n.Id == 10);
        Assert.Contains(matching, n => n.Id == 11);
    }

    [Theory]
    [InlineData("Name", "Wall")]
    [InlineData("Class", "LcRevitData_Element")]
    [InlineData("Type", "LcRevitData_Element")]
    [InlineData("Id", "7")]
    [InlineData("Guid", "11111111-1111-1111-1111-111111111111")]
    public void SearchCondition_ItemBuiltInsAndItemRecordsAreCandidates(string property, string value)
    {
        var node = new NwcNode
        {
            Id = 7,
            Name = "Wall",
            Class = "LcRevitData_Element",
            ElementGuid = Guid.Parse("11111111-1111-1111-1111-111111111111")
        };
        node.Properties.Add(new NwcPropertyRecord { FirstInt = 1, Tag = 52, Class = "Element", Name = property, Value = "456" });
        node.Properties.Add(new NwcPropertyRecord { FirstInt = 2, Tag = 52, Class = "Item", Name = property, Value = "123" });

        Assert.True(new NwcSearchCondition("item", property, NwcSearchOperator.Equals, "123").Evaluate(node));
        Assert.False(new NwcSearchCondition("item", property, NwcSearchOperator.NotEquals, value).Evaluate(node));
        Assert.True(new NwcSearchCondition("item", property, NwcSearchOperator.Equals, value).Evaluate(node));
        Assert.False(new NwcSearchCondition("item", property, NwcSearchOperator.NotEquals, "123").Evaluate(node));
        Assert.False(new NwcSearchCondition("item", property, NwcSearchOperator.Equals, "456").Evaluate(node));
        Assert.True(new NwcSearchCondition("item", property, NwcSearchOperator.NotEquals, "456").Evaluate(node));
    }

    [Theory]
    [InlineData("Type", NwcSearchOperator.Contains, "HVAC")]
    [InlineData("Custom", NwcSearchOperator.Equals, "HVAC Duct")]
    [InlineData("Guid", NwcSearchOperator.Equals, "HVAC Duct")]
    public void SearchCondition_ItemRecordCanSupplyMatchingValue(string property, NwcSearchOperator op, string value)
    {
        var node = new NwcNode { Id = 7, Name = "Wall", Class = "LcRevitData_Element" };
        node.Properties.Add(new NwcPropertyRecord { FirstInt = 1, Tag = 52, Class = "iTeM", Name = property, Value = "HVAC Duct" });

        Assert.True(new NwcSearchCondition("Item", property, op, value).Evaluate(node));
        Assert.False(new NwcSearchCondition("Item", property, NwcSearchOperator.NotEquals, "HVAC Duct").Evaluate(node));
        Assert.True(new NwcSearchCondition("Item", property, NwcSearchOperator.NotEquals, "Other").Evaluate(node));
    }

    [Theory]
    [InlineData("Item", "item")]
    [InlineData("Element", "element")]
    public void SearchCondition_ExplicitCategoryMatchesExactlyIgnoringCase(string category, string recordClass)
    {
        var node = new NwcNode { Id = 7, Name = "Wall", Class = "LcRevitData_Element" };
        node.Properties.Add(new NwcPropertyRecord { FirstInt = 1, Tag = 52, Class = category + " ID", Name = "Value", Value = "123" });
        node.Properties.Add(new NwcPropertyRecord { FirstInt = 2, Tag = 52, Class = recordClass, Name = "Value", Value = "999" });

        Assert.False(new NwcSearchCondition(category, "Value", NwcSearchOperator.Equals, "123").Evaluate(node));
        Assert.True(new NwcSearchCondition(category, "value", NwcSearchOperator.Equals, "999").Evaluate(node));
        Assert.True(new NwcSearchCondition(category, "Value", NwcSearchOperator.NotEquals, "123").Evaluate(node));
        Assert.False(new NwcSearchCondition(category, "Value", NwcSearchOperator.NotEquals, "999").Evaluate(node));
    }

    [Theory]
    [InlineData("Element", false)]
    [InlineData("Element", true)]
    [InlineData("Item", false)]
    [InlineData("Item", true)]
    [InlineData("", false)]
    [InlineData("", true)]
    public void SearchCondition_NotEqualsRejectsAnyEqualCandidate(string category, bool reverse)
    {
        var node = new NwcNode { Id = 7, Name = "Wall", Class = "LcRevitData_Element" };
        var recordClass = string.IsNullOrEmpty(category) ? "Element" : category;
        node.Properties.Add(new NwcPropertyRecord { FirstInt = 1, Tag = 52, Class = recordClass, Name = "Value", Value = "999" });
        node.Properties.Add(new NwcPropertyRecord { FirstInt = 2, Tag = 52, Class = recordClass, Name = "Value", Value = "123" });
        if (reverse)
        {
            node.Properties.Reverse();
        }

        Assert.False(new NwcSearchCondition(category, "Value", NwcSearchOperator.NotEquals, "123").Evaluate(node));
        Assert.True(new NwcSearchCondition(category, "Value", NwcSearchOperator.NotEquals, "456").Evaluate(node));
        Assert.True(new NwcSearchCondition(category, "Value", NwcSearchOperator.Equals, "123").Evaluate(node));
    }

    [Theory]
    [InlineData("nonnumeric")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e999")]
    public void SearchCondition_IdNotEqualsRejectsInvalidNumericTarget(string value)
    {
        var node = new NwcNode { Id = 7, Name = "Wall", Class = "LcRevitData_Element" };

        Assert.False(new NwcSearchCondition("Item", "Id", NwcSearchOperator.NotEquals, value).Evaluate(node));
    }

    [Theory]
    [InlineData("7", false)]
    [InlineData("8", true)]
    public void SearchCondition_IdNotEqualsComparesValidNumericTarget(string value, bool expected)
    {
        var node = new NwcNode { Id = 7, Name = "Wall", Class = "LcRevitData_Element" };

        Assert.Equal(expected, new NwcSearchCondition("Item", "Id", NwcSearchOperator.NotEquals, value).Evaluate(node));
    }

    [Theory]
    [InlineData("Element", "Missing")]
    [InlineData("Element", "NullValue")]
    [InlineData("Item", "Guid")]
    [InlineData("Item", "Missing")]
    public void SearchCondition_NotEqualsRequiresAnExistingValue(string category, string property)
    {
        var node = new NwcNode { Id = 7, Name = "Wall", Class = "LcRevitData_Element" };
        node.Properties.Add(new NwcPropertyRecord { FirstInt = 1, Tag = 52, Class = "Element", Name = "NullValue" });
        node.Properties.Add(new NwcPropertyRecord { FirstInt = 2, Tag = 52, Class = "Other", Name = "Missing", Value = "123" });
        node.Properties.Add(new NwcPropertyRecord { FirstInt = 3, Tag = 52, Class = "Item", Name = "Guid" });

        Assert.False(new NwcSearchCondition(category, property, NwcSearchOperator.NotEquals, "456").Evaluate(node));
    }

    [Fact]
    public void SearchSetXml_PreservesFlagsInternalNamesAndValueType()
    {
        const string xml = """
<exchange><selectionsets><selectionset name="Complex" guid="11111111-1111-1111-1111-111111111111">
<findspec mode="all" disjoint="0"><conditions>
<condition test="contains" flags="5">
<category><name internal="CatInternal">Cat</name></category>
<property><name internal="PropInternal">Prop</name></property>
<value><data type="wstring">abc</data></value></condition>
<condition test="equals"><category><name>Item</name></category><property><name>Name</name></property>
<value><data type="double">1.5</data></value></condition>
</conditions></findspec></selectionset></selectionsets></exchange>
""";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var search = Assert.IsType<NwcSearchSet>(Assert.Single(NwcXmlSetSerializer.Read(input)));

        Assert.Equal(2, search.Conditions.Count);
        var first = search.Conditions[0];
        Assert.Equal(NwcSearchOperator.Contains, first.Operator);
        Assert.Equal("5", first.Flags);
        Assert.Equal("CatInternal", first.InternalCategory);
        Assert.Equal("PropInternal", first.InternalProperty);
        var second = search.Conditions[1];
        Assert.Equal("double", second.ValueType);
        Assert.Equal("1.5", second.Value);

        using var output = new MemoryStream();
        NwcXmlSetSerializer.Write([search], output);
        output.Position = 0;
        var reloaded = Assert.IsType<NwcSearchSet>(Assert.Single(NwcXmlSetSerializer.Read(output)));
        var reloadedFirst = reloaded.Conditions[0];
        Assert.Equal("5", reloadedFirst.Flags);
        Assert.Equal(NwcSearchOperator.Contains, reloadedFirst.Operator);
        Assert.Equal("CatInternal", reloadedFirst.InternalCategory);
        Assert.Equal("PropInternal", reloadedFirst.InternalProperty);
        Assert.Equal("double", reloaded.Conditions[1].ValueType);
    }

    [Fact]
    public void SearchSetXml_UnknownTest_Throws()
    {
        const string xml = """
<exchange><selectionsets><selectionset name="Bad"><findspec mode="all"><conditions>
<condition test="bogus"><category><name>Item</name></category><property><name>Name</name></property></condition>
</conditions></findspec></selectionset></selectionsets></exchange>
""";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));

        Assert.Throws<FormatException>(() => NwcXmlSetSerializer.Read(input));
    }

    [Fact]
    public void SelectionSets_RoundtripThroughNavisworksXml()
    {
        var folder = new NwcSelectionSetFolder("Structural");
        var explicitSet = new NwcSelectionSet("Piles", [101, 102, 103]);
        var searchSet = new NwcSearchSet("Concrete Slabs",
        [
            new NwcSearchCondition("Item", "Name", NwcSearchOperator.StartsWith, "Floor"),
            new NwcSearchCondition("Item", "Class", NwcSearchOperator.Equals, "LcRevitData_Element")
        ]);

        folder.Children.Add(explicitSet);
        folder.Children.Add(searchSet);

        using var ms = new MemoryStream();
        NwcXmlSetSerializer.Write([folder], ms);
        ms.Position = 0;

        var loaded = NwcXmlSetSerializer.Read(ms);
        var loadedFolder = Assert.IsType<NwcSelectionSetFolder>(Assert.Single(loaded));
        Assert.Equal("Structural", loadedFolder.Name);
        Assert.Equal(2, loadedFolder.Children.Count);

        var loadedExplicit = Assert.IsType<NwcSelectionSet>(loadedFolder.Children[0]);
        Assert.Equal("Piles", loadedExplicit.Name);
        Assert.Equal(3, loadedExplicit.NodeIds.Count);

        var loadedSearch = Assert.IsType<NwcSearchSet>(loadedFolder.Children[1]);
        Assert.Equal("Concrete Slabs", loadedSearch.Name);
        Assert.Equal(2, loadedSearch.Conditions.Count);
        Assert.Equal(NwcSearchOperator.StartsWith, loadedSearch.Conditions[0].Operator);
    }

    [Fact]
    public void SelectionSets_RoundtripThroughNwcFile()
    {
        var explicitSet = new NwcSelectionSet("MySelection", [50, 51]);
        var searchSet = new NwcSearchSet("MySearch", [new NwcSearchCondition("Item", "Name", NwcSearchOperator.Contains, "Beam")]);

        var doc = new NwcDocumentBuilder()
            .SetFileInfo("SetsModel.rvt")
            .AddSelectionSet(explicitSet)
            .AddSelectionSet(searchSet)
            .Build();

        using var ms = new MemoryStream();
        doc.Save(ms);
        ms.Position = 0;

        var reopened = NwcDocument.Open(ms);
        Assert.Equal(2, reopened.SelectionSets.Count);

        var s1 = Assert.IsType<NwcSelectionSet>(reopened.SelectionSets[0]);
        Assert.Equal("MySelection", s1.Name);
        Assert.Equal([50, 51], s1.NodeIds);

        var s2 = Assert.IsType<NwcSearchSet>(reopened.SelectionSets[1]);
        Assert.Equal("MySearch", s2.Name);
        Assert.Single(s2.Conditions);
        Assert.Equal("Beam", s2.Conditions[0].Value);
    }

    [Fact]
    public void SearchSet_EveryOperatorRoundtripsThroughNavisworksXml()
    {
        foreach (var op in Enum.GetValues<NwcSearchOperator>())
        {
            var searchSet = new NwcSearchSet("S", [new NwcSearchCondition("Item", "Name", op, "Duct*")]);

            using var ms = new MemoryStream();
            NwcXmlSetSerializer.Write([searchSet], ms);
            ms.Position = 0;

            var loaded = Assert.IsType<NwcSearchSet>(Assert.Single(NwcXmlSetSerializer.Read(ms)));
            var back = Assert.Single(loaded.Conditions).Operator;
            Assert.Equal(op, back);
        }
    }

    [Fact]
    public void SearchSet_ReadsProfilerStyleInclusiveOperatorSpelling()
    {
        var searchSet = new NwcSearchSet("S", [new NwcSearchCondition("Item", "Name", NwcSearchOperator.LessThanOrEqual, "5")]);

        using var ms = new MemoryStream();
        NwcXmlSetSerializer.Write([searchSet], ms);
        ms.Position = 0;
        string xml;
        using (var reader = new StreamReader(ms))
        {
            xml = reader.ReadToEnd();
        }

        // The appearance profiler serializer writes "less_equal"; both spellings must be accepted.
        Assert.Contains("less_or_equal", xml);
        using var alternate = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml.Replace("less_or_equal", "less_equal")));
        var loaded = Assert.IsType<NwcSearchSet>(Assert.Single(NwcXmlSetSerializer.Read(alternate)));
        Assert.Equal(NwcSearchOperator.LessThanOrEqual, Assert.Single(loaded.Conditions).Operator);
    }

    [Fact]
    public void SearchSet_UnknownOperator_ThrowsInsteadOfFallingBackToEquals()
    {
        var searchSet = new NwcSearchSet("S", [new NwcSearchCondition("Item", "Name", NwcSearchOperator.Equals, "x")]);

        using var ms = new MemoryStream();
        NwcXmlSetSerializer.Write([searchSet], ms);
        ms.Position = 0;
        string xml;
        using (var reader = new StreamReader(ms))
        {
            xml = reader.ReadToEnd();
        }

        using var invalid = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml.Replace("equals", "regex")));
        Assert.Throws<FormatException>(() => NwcXmlSetSerializer.Read(invalid));
    }

    [Fact]
    public void Open_UnknownOperatorInRawSetsStream_ThrowsInsteadOfReturningZeroSets()
    {
        // A raw XML sets stream (no [100][105] binary header) holding one valid set
        // plus a condition with an operator this library does not know.
        using var xmlMs = new MemoryStream();
        NwcXmlSetSerializer.Write(
        [
            new NwcSelectionSet("Piles", [1, 2]),
            new NwcSearchSet("S", [new NwcSearchCondition("Item", "Name", NwcSearchOperator.Equals, "x")]),
        ], xmlMs);
        string xml = Encoding.UTF8.GetString(xmlMs.ToArray());
        byte[] raw = Encoding.UTF8.GetBytes(xml.Replace("equals", "bogus_operator"));

        using var file = new MemoryStream();
        NwcContainerWriter.Write(file, [raw]);
        file.Position = 0;

        Assert.Throws<FormatException>(() => NwcDocument.Open(file));
    }
}
