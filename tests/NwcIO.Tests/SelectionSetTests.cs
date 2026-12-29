using System.Text;
using System.Xml;
using System.Xml.Linq;
using NwcIO.Internal.Container;
using NwcIO.Internal.Parsing;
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
    public void ReadAndWrite_HandleFoldersAtTheLimitOnASmallThreadStack()
    {
        // macOS gives secondary threads 512 KB; a thread of 256 KB reads and writes the deepest sets allowed
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var deepest = new MemoryStream(Encoding.UTF8.GetBytes(NestedFolders(NwcXmlSetSerializer.MaxFolderDepth)));
                var sets = NwcXmlSetSerializer.Read(deepest);
                using var written = new MemoryStream();
                NwcXmlSetSerializer.Write(sets, written);
                written.Position = 0;
                Assert.Single(NwcXmlSetSerializer.Read(written));
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }, maxStackSize: 256 * 1024);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }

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

    [Fact]
    public void ReadAndWrite_ReportTheFirstFaultInDocumentOrder()
    {
        // One folder holding a branch that reaches the 257th level and a folder with a set whose operator is unknown.
        // Reading keeps the unknown operator, so the depth is the fault either way; writing an operator outside the
        // enumeration is a fault too, and the one that comes first is reported.
        string branch = string.Concat(Enumerable.Repeat("<viewfolder name=\"f\">", NwcXmlSetSerializer.MaxFolderDepth)) +
            string.Concat(Enumerable.Repeat("</viewfolder>", NwcXmlSetSerializer.MaxFolderDepth));
        const string unknown = "<viewfolder name=\"g\"><selectionset name=\"bad\"><findspec><conditions>" +
            "<condition test=\"unsupported\"/></conditions></findspec></selectionset></viewfolder>";
        static string Top(string first, string second) =>
            $"<exchange><selectionsets><viewfolder name=\"top\">{first}{second}</viewfolder></selectionsets></exchange>";

        using var depthFirst = new MemoryStream(Encoding.UTF8.GetBytes(Top(branch, unknown)));
        Assert.Throws<InvalidDataException>(() => NwcXmlSetSerializer.Read(depthFirst));
        Assert.Single(OpenFramedSets(Top(branch, unknown)).Diagnostics, d => d.Code == "selection-sets-unreadable");
        using var operatorFirst = new MemoryStream(Encoding.UTF8.GetBytes(Top(unknown, branch)));
        Assert.Throws<InvalidDataException>(() => NwcXmlSetSerializer.Read(operatorFirst));

        var bad = new NwcSelectionSetFolder("g");
        bad.Children.Add(new NwcSearchSet("bad", [new NwcSearchCondition("Item", "Name", (NwcSearchOperator)99, "x")]));
        var top = new NwcSelectionSetFolder("top");
        top.Children.Add(FolderChain(NwcXmlSetSerializer.MaxFolderDepth));
        top.Children.Add(bad);
        using var output = new MemoryStream();
        Assert.Throws<ArgumentException>(() => NwcXmlSetSerializer.Write([top], output));
        top.Children.Reverse();
        Assert.Throws<ArgumentOutOfRangeException>(() => NwcXmlSetSerializer.Write([top], output));
        Assert.Equal(0, output.Length);
    }

    private static byte[] Words(params int[] words) => words.SelectMany(BitConverter.GetBytes).ToArray();

    // A writer mesh record split at the start of its name, the record and the two chunks, with a catalog over them
    private static (byte[] Record, byte[] Head, byte[] Tail, byte[] Catalog) SplitAtName(string name)
    {
        name += new string(' ', (4 - Encoding.UTF8.GetByteCount(name) % 4) % 4);
        var mesh = new NwcMesh { Id = 7, Name = name, Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], Indices = [0, 1, 2] };
        NwcStreamSerializer.BuildGeometryAndTocStreams([mesh], out byte[] record, out _);
        int at = record.AsSpan().IndexOf(Encoding.UTF8.GetBytes(name[..10]));
        Assert.True(at > 0);
        return (record, record[..at], record[at..], Words(1, 2, at, record.Length - at, record.Length));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_WarnsForDeepSetXmlThatTheCatalogPutsInsideAGeometryRecord(bool catalogInNextSection)
    {
        // A mesh record split at its name, which is set XML with folders nested too deep: the catalog puts the second
        // chunk inside the record, so its depth is a warning and a strict open still reads the mesh, wherever the
        // catalog is, as the mesh reader takes the chunks before it by index
        var (_, head, tail, catalog) = SplitAtName(NestedFolders(NwcXmlSetSerializer.MaxFolderDepth + 1));
        byte[] file = catalogInNextSection
            ? [.. NwcContainerWriter.Write([head, tail]), .. NwcContainerWriter.Write([catalog])]
            : NwcContainerWriter.Write([head, tail, catalog]);
        foreach (bool keepCatalog in new[] { true, false })
        {
            using var input = new MemoryStream(file);
            var document = NwcDocument.Open(input, new NwcReaderOptions { Strict = true, KeepStreamCatalog = keepCatalog });
            var read = Assert.Single(document.Meshes);
            Assert.Equal(7, read.Id);
            Assert.Equal([0, 1, 2], read.Indices);
            var warning = Assert.Single(document.Diagnostics, d => d.Code == "selection-sets-unreadable");
            Assert.Equal(NwcDiagnosticSeverity.Warning, warning.Severity);
        }

        // A set named after a node class is a scene tree, as before, so nothing is reported for it
        var (_, revitHead, revitTail, revitCatalog) = SplitAtName("<exchange><selectionsets><selectionset name=\"LcRevitExport\"/></selectionsets></exchange>");
        using var revit = new MemoryStream(NwcContainerWriter.Write([revitHead, revitTail, revitCatalog]));
        var revitDocument = NwcDocument.Open(revit, new NwcReaderOptions { Strict = true });
        Assert.Single(revitDocument.Meshes);
        Assert.Empty(revitDocument.SelectionSets);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(NwcXmlSetSerializer.MaxFolderDepth + 1)]
    public void Open_ReadsASetStreamAfterAWholeRecordAsBefore_AndWarnsWhenTheCatalogClaimsIt(int depth)
    {
        // A whole triangle record, then a framed set stream: a catalog with one record over both puts the set inside
        // the record, and one with a record for each does not
        var triangle = new NwcMesh { Id = 3, Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], Indices = [0, 1, 2] };
        NwcStreamSerializer.BuildGeometryAndTocStreams([triangle], out byte[] record, out _);
        byte[] text = Encoding.UTF8.GetBytes(NestedFolders(depth));
        byte[] set = [.. Words(100, 105, 1, text.Length), .. text];
        int g = record.Length, n = set.Length;
        foreach (bool claimed in new[] { true, false })
        {
            byte[] catalog = claimed ? Words(1, 2, g, n, g + n) : Words(2, 2, g, n, g, n);
            byte[] file = NwcContainerWriter.Write([record, set, catalog]);
            using var input = new MemoryStream(file);
            var document = NwcDocument.Open(input);
            Assert.Equal(3, Assert.Single(document.Meshes).Id);
            if (depth == 1)
            {
                // Sets are read from the stream as before, and kept by a save
                Assert.Single(document.SelectionSets);
                using var saved = new MemoryStream();
                document.Save(saved);
                saved.Position = 0;
                Assert.Single(NwcDocument.Open(saved).SelectionSets);
                continue;
            }

            var diagnostic = Assert.Single(document.Diagnostics, d => d.Code == "selection-sets-unreadable");
            Assert.Equal(claimed ? NwcDiagnosticSeverity.Warning : NwcDiagnosticSeverity.Error, diagnostic.Severity);
            using var strict = new MemoryStream(file);
            if (claimed) NwcDocument.Open(strict, new NwcReaderOptions { Strict = true });
            else Assert.Throws<InvalidDataException>(() => NwcDocument.Open(strict, new NwcReaderOptions { Strict = true }));
        }
    }

    [Fact]
    public void Open_ChecksADeepSetInsideALargeGeometryRecordWithoutInflatingTheRecord()
    {
        // The check reads only the record's header from the deferred chunk that holds it
        var vertices = Enumerable.Range(0, 200_000).Select(i => new Vector3d(i, 0, 0)).ToList();
        string name = NestedFolders(NwcXmlSetSerializer.MaxFolderDepth + 1);
        name += new string(' ', (4 - Encoding.UTF8.GetByteCount(name) % 4) % 4);
        var mesh = new NwcMesh { Id = 7, Name = name, Vertices = vertices, Indices = [0, 1, 2] };
        NwcStreamSerializer.BuildGeometryAndTocStreams([mesh], out byte[] record, out _);
        int at = record.AsSpan().IndexOf(Encoding.UTF8.GetBytes("<exchange>"));
        byte[] file = NwcContainerWriter.Write([record[..at], record[at..], Words(1, 2, at, record.Length - at, record.Length)]);
        var options = new NwcReaderOptions { KeepStreamCatalog = false, ReadMeshes = false };
        string path = Path.Join(Path.GetTempPath(), "nwcio-sets-" + Guid.NewGuid().ToString("N") + ".nwc");
        File.WriteAllBytes(path, file);
        try
        {
            NwcDocument.Open(path, options);
            long before = GC.GetAllocatedBytesForCurrentThread();
            var document = NwcDocument.Open(path, options);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Single(document.Diagnostics, d => d.Code == "selection-sets-unreadable" && d.Severity == NwcDiagnosticSeverity.Warning);
            Assert.True(allocated < 2_000_000, $"allocated {allocated} bytes");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Open_ChecksAGeometryHeaderLateInAChunkWithoutKeepingTheBytesBeforeIt()
    {
        // A large record before the record whose name is the deep set, in the same deferred chunk
        var large = new NwcMesh { Id = 2, Vertices = Enumerable.Range(0, 200_000).Select(i => new Vector3d(i, 0, 0)).ToList(), Indices = [0, 1, 2] };
        NwcStreamSerializer.BuildGeometryAndTocStreams([large], out byte[] first, out _);
        var (record, head, tail, _) = SplitAtName(NestedFolders(NwcXmlSetSerializer.MaxFolderDepth + 1));
        byte[] file = NwcContainerWriter.Write([[.. first, .. head], tail, Words(2, 2, first.Length + head.Length, tail.Length, first.Length, record.Length)]);
        var options = new NwcReaderOptions { KeepStreamCatalog = false, ReadMeshes = false };
        string path = Path.Join(Path.GetTempPath(), "nwcio-sets-" + Guid.NewGuid().ToString("N") + ".nwc");
        File.WriteAllBytes(path, file);
        try
        {
            NwcDocument.Open(path, options);
            long before = GC.GetAllocatedBytesForCurrentThread();
            var document = NwcDocument.Open(path, options);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Single(document.Diagnostics, d => d.Code == "selection-sets-unreadable" && d.Severity == NwcDiagnosticSeverity.Warning);
            Assert.True(allocated < 1_000_000, $"allocated {allocated} bytes");

            using var strict = new MemoryStream(file);
            var meshes = NwcDocument.Open(strict, new NwcReaderOptions { Strict = true }).Meshes;
            Assert.Equal([2, 7], meshes.Select(m => m.Id));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Open_ReportsManyDeepSetsAfterALargeCatalogWithoutReadingTheCatalogForEach()
    {
        // 128 deep framed set streams after a catalog of many records: they are outside its chunks, so each is an error
        // and the catalog is not inflated for them
        var triangle = new NwcMesh { Id = 3, Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], Indices = [0, 1, 2] };
        NwcStreamSerializer.BuildGeometryAndTocStreams([triangle], out byte[] record, out _);
        byte[] text = Encoding.UTF8.GetBytes(NestedFolders(NwcXmlSetSerializer.MaxFolderDepth + 1));
        byte[] set = [.. Words(100, 105, 1, text.Length), .. text];
        long Allocated(int records)
        {
            // One chunk of whole records, each of them listed
            byte[] chunk = [.. Enumerable.Range(0, records).SelectMany(_ => record)];
            int[] catalog = [records, 1, chunk.Length, .. Enumerable.Repeat(record.Length, records)];
            byte[][] streams = [chunk, Words(catalog), .. Enumerable.Repeat(set, 128)];
            string path = Path.Join(Path.GetTempPath(), "nwcio-sets-" + Guid.NewGuid().ToString("N") + ".nwc");
            File.WriteAllBytes(path, NwcContainerWriter.Write(streams));
            try
            {
                var options = new NwcReaderOptions { KeepStreamCatalog = false, ReadMeshes = false };
                NwcDocument.Open(path, options);
                long before = GC.GetAllocatedBytesForCurrentThread();
                var document = NwcDocument.Open(path, options);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(128, document.Diagnostics.Count(d => d.Code == "selection-sets-unreadable" && d.Severity == NwcDiagnosticSeverity.Error));
                return allocated;
            }
            finally
            {
                File.Delete(path);
            }
        }

        long small = Allocated(1024), large = Allocated(250_000);
        Assert.True(large - small < 8_000_000, $"allocated {large} bytes with 250,000 records and {small} with 1,024");
    }

    [Theory]
    [InlineData("<a/>", 4)]
    [InlineData("<!DOCTYPE a [<!-- don't ]> --><?p \"?>]><a/><!--x-->", 43)]
    [InlineData("<?xml version=\"1.0\"?><!DOCTYPE a [<!ENTITY e \"]>\">]><a b=\">\"><![CDATA[</a>]]><!--</a>--><?p </a>?></a><!--x-->", 102)]
    [InlineData("<a><b/><c></c></a> <?pi <?nested?>", 18)]
    [InlineData("<a><b></a>", null)]
    [InlineData("<a", null)]
    public void RootElementEnd_FindsTheEndOfTheRootByItsMarkup(string xml, int? end)
    {
        Assert.Equal(end, StreamClassifier.RootElementEnd(Encoding.UTF8.GetBytes(xml)));
    }

    [Theory]
    [InlineData("    ")]
    [InlineData("<!--x-->")]
    [InlineData("<?pi x?>")]
    [InlineData(" <!-- a - b --> <?b?>\n")]
    [InlineData("<?pi literal <?nested?>")]
    public async Task Open_WarnsForBareSetXmlInsideARecordWhenAnEpilogueFollowsTheRecord(string epilogue)
    {
        // White space, a comment or a processing instruction after the record, in the tail chunk but not in its catalog
        // length: the set reader takes the document and ignores the epilogue after it, which the record need not hold
        var (record, head, tail, _) = SplitAtName(NestedFolders(NwcXmlSetSerializer.MaxFolderDepth + 1));
        byte[] spaced = [.. tail, .. Encoding.UTF8.GetBytes(epilogue)];
        byte[] file = NwcContainerWriter.Write([head, spaced, Words(1, 2, head.Length, spaced.Length, record.Length)]);
        foreach (bool keepCatalog in new[] { true, false })
        {
            var options = new NwcReaderOptions { Strict = true, KeepStreamCatalog = keepCatalog };
            using var input = new MemoryStream(file);
            var document = NwcDocument.Open(input, options);
            Assert.Equal([0, 1, 2], Assert.Single(document.Meshes).Indices);
            Assert.Equal(NwcDiagnosticSeverity.Warning, Assert.Single(document.Diagnostics, d => d.Code == "selection-sets-unreadable").Severity);
            using var asyncInput = new MemoryStream(file);
            var opened = await NwcDocument.OpenAsync(asyncInput, options);
            Assert.Single(opened.Meshes);
        }
    }

    [Fact]
    public void Open_InflatesADeepSetStreamOnceToReportIt()
    {
        // A standalone framed set, with random text in its XML so its stream does not compress away, read with the
        // catalog not kept: the stream is inflated once for its sets and for the check of its diagnostic
        var random = new Random(5);
        string filler = string.Concat(Enumerable.Range(0, 1 << 20).Select(_ => (char)random.Next('a', 'z' + 1)));
        string text = NestedFolders(NwcXmlSetSerializer.MaxFolderDepth + 1).Replace("<selectionsets>", $"<selectionsets><!--{filler}-->", StringComparison.Ordinal);
        byte[] xml = Encoding.UTF8.GetBytes(text);
        byte[] file = NwcContainerWriter.Write([[.. Words(100, 105, 1, xml.Length), .. xml]]);
        using var counting = new CountingStream(new MemoryStream(file));
        var document = NwcDocument.Open(counting, new NwcReaderOptions { KeepStreamCatalog = false });
        Assert.Equal(NwcDiagnosticSeverity.Error, Assert.Single(document.Diagnostics, d => d.Code == "selection-sets-unreadable").Severity);
        // The container reader checks the stream as it scans; the set reader then inflates it once (four passes before)
        Assert.True(counting.BytesRead < file.Length * 7L / 2, $"read {counting.BytesRead} bytes of a {file.Length}-byte file");
    }

    private sealed class CountingStream(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { int n = inner.Read(buffer, offset, count); BytesRead += n; return n; }
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void Open_ReadsALateGeometryHeaderOnceForManySetStreamsInOneRecord()
    {
        // A large record, then a mesh whose name is 32 deep set documents, each in a chunk of its own: all of them lie in
        // the one record, whose header sits late in the first chunk
        var large = new NwcMesh { Id = 2, Vertices = Enumerable.Range(0, 200_000).Select(i => new Vector3d(i, 0, 0)).ToList(), Indices = [0, 1, 2] };
        NwcStreamSerializer.BuildGeometryAndTocStreams([large], out byte[] first, out _);
        string doc = NestedFolders(NwcXmlSetSerializer.MaxFolderDepth + 1);
        doc += new string(' ', (4 - Encoding.UTF8.GetByteCount(doc) % 4) % 4);
        var named = new NwcMesh { Id = 7, Name = string.Concat(Enumerable.Repeat(doc, 32)), Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], Indices = [0, 1, 2] };
        NwcStreamSerializer.BuildGeometryAndTocStreams([named], out byte[] record, out _);
        int at = record.AsSpan().IndexOf("<exchange>"u8);
        int size = Encoding.UTF8.GetByteCount(doc);
        byte[] firstChunk = [.. first, .. record[..at]];
        var chunks = new List<byte[]> { firstChunk };
        for (int d = 0; d < 31; d++) chunks.Add(record[(at + d * size)..(at + (d + 1) * size)]);
        chunks.Add(record[(at + 31 * size)..]);
        byte[] catalog = Words([2, chunks.Count, .. chunks.Select(c => c.Length), first.Length, record.Length]);
        byte[] file = NwcContainerWriter.Write([.. chunks, catalog]);

        using var counting = new CountingStream(new MemoryStream(file));
        var document = NwcDocument.Open(counting, new NwcReaderOptions { ReadMeshes = false, KeepStreamCatalog = false });
        var unreadable = document.Diagnostics.Where(d => d.Code == "selection-sets-unreadable").ToList();
        Assert.True(unreadable.Count >= 31, $"{unreadable.Count} diagnostics");
        Assert.All(unreadable, d => Assert.Equal(NwcDiagnosticSeverity.Warning, d.Severity));
        Assert.True(counting.BytesRead < 4L * file.Length, $"read {counting.BytesRead} bytes of a {file.Length}-byte file");

        using var strict = new MemoryStream(file);
        Assert.Equal([2, 7], NwcDocument.Open(strict, new NwcReaderOptions { Strict = true }).Meshes.Select(m => m.Id));
    }

    [Fact]
    public void Open_WarnsForAFramedSetInsideARecordThatEndsBeforeItsChunk()
    {
        // A mesh's last indices, ID and name length read as a set header for its name, which is deep set XML; the record
        // is split before them, and the next mesh follows in the same chunk
        string name = NestedFolders(NwcXmlSetSerializer.MaxFolderDepth + 1);
        name += new string(' ', (4 - Encoding.UTF8.GetByteCount(name) % 4) % 4);
        var framed = new NwcMesh { Id = 1, Name = name, Vertices = Enumerable.Range(0, 106).Select(i => new Vector3d(i, i % 2, 0)).ToList(), Indices = [0, 100, 105] };
        var next = new NwcMesh { Id = 3, Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], Indices = [0, 1, 2] };
        NwcStreamSerializer.BuildGeometryAndTocStreams([framed], out byte[] a, out _);
        NwcStreamSerializer.BuildGeometryAndTocStreams([next], out byte[] b, out _);
        int at = a.AsSpan().IndexOf(Words(100, 105, 1, Encoding.UTF8.GetByteCount(name)));
        Assert.True(at > 0);
        byte[] tail = [.. a[at..], .. b];
        byte[] file = NwcContainerWriter.Write([a[..at], tail, Words(2, 2, at, tail.Length, a.Length, b.Length)]);
        foreach (bool keepCatalog in new[] { true, false })
        {
            using var input = new MemoryStream(file);
            var document = NwcDocument.Open(input, new NwcReaderOptions { Strict = true, KeepStreamCatalog = keepCatalog });
            Assert.Equal([1, 3], document.Meshes.Select(m => m.Id));
            Assert.Equal([0, 100, 105], document.Meshes[0].Indices);
            Assert.Equal([0, 1, 2], document.Meshes[1].Indices);
            var warning = Assert.Single(document.Diagnostics, d => d.Code == "selection-sets-unreadable");
            Assert.Equal(NwcDiagnosticSeverity.Warning, warning.Severity);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_ReportsASetStreamBesideGeometryAsAnErrorWhereverTheCatalogIs(bool catalogInOwnSection)
    {
        // An intact triangle and a set stream that starts a record of its own: a catalog over both, in their section or
        // in another one, does not make the set geometry
        var triangle = new NwcMesh { Id = 3, Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], Indices = [0, 1, 2] };
        NwcStreamSerializer.BuildGeometryAndTocStreams([triangle], out byte[] record, out _);
        foreach (int depth in new[] { NwcXmlSetSerializer.MaxFolderDepth, NwcXmlSetSerializer.MaxFolderDepth + 1 })
        {
            byte[] text = Encoding.UTF8.GetBytes(NestedFolders(depth));
            byte[] set = [.. Words(100, 105, 1, text.Length), .. text];
            byte[] catalog = Words(2, 2, record.Length, set.Length, record.Length, set.Length);
            byte[] file = catalogInOwnSection
                ? [.. NwcContainerWriter.Write([record, set]), .. NwcContainerWriter.Write([catalog])]
                : NwcContainerWriter.Write([record, set, catalog]);
            foreach (bool keepCatalog in new[] { true, false })
            {
                var options = new NwcReaderOptions { Strict = true, KeepStreamCatalog = keepCatalog };
                if (depth > NwcXmlSetSerializer.MaxFolderDepth)
                {
                    using var strict = new MemoryStream(file);
                    Assert.Throws<InvalidDataException>(() => NwcDocument.Open(strict, options));
                    continue;
                }

                using var input = new MemoryStream(file);
                var document = NwcDocument.Open(input, options);
                Assert.Single(document.SelectionSets);
                using var saved = new MemoryStream();
                document.Save(saved);
                saved.Position = 0;
                Assert.Single(NwcDocument.Open(saved).SelectionSets);
            }
        }
    }

    [Fact]
    public void Open_KeepsAGuidTableWhosePayloadHoldsSetXml()
    {
        int length = 8 + 105 * 16;
        string[] payloads = ["<selectionsets><selectionset name='s'/></selectionsets>", "<exchange><selectionsets><selectionset name='s'/></selectionsets></exchange>"];
        foreach (byte[] text in payloads.Select(Encoding.UTF8.GetBytes))
        {
            byte[] guids = [.. Words(100, 105, 1, length - 16), .. text, .. Enumerable.Repeat((byte)' ', length - 16 - text.Length)];
            using var input = new MemoryStream(NwcContainerWriter.Write([guids]));
            var document = NwcDocument.Open(input, new NwcReaderOptions { Strict = true });
            Assert.Equal(105, document.Guids.Count);
            using var saved = new MemoryStream();
            document.Save(saved);
            saved.Position = 0;
            Assert.Equal(105, NwcDocument.Open(saved).Guids.Count);
        }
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
    public void SearchSetXml_UnknownTest_IsKeptAndMatchesNothing()
    {
        const string xml = """
<exchange><selectionsets><selectionset name="Bad"><findspec mode="all"><conditions>
<condition test="bogus"><category><name>Item</name></category><property><name>Name</name></property></condition>
</conditions></findspec></selectionset></selectionsets></exchange>
""";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));

        var condition = Assert.Single(Assert.IsType<NwcSearchSet>(Assert.Single(NwcXmlSetSerializer.Read(input))).Conditions);
        Assert.Equal("bogus", condition.UnrecognizedTest);
        Assert.False(condition.Evaluate(new NwcNode { Id = 1, Name = string.Empty, Class = "LcOaNode" }));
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
    public void SearchSet_UnknownOperator_IsKeptInsteadOfFallingBackToEquals()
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
        var condition = Assert.Single(Assert.IsType<NwcSearchSet>(Assert.Single(NwcXmlSetSerializer.Read(invalid))).Conditions);
        Assert.Equal("regex", condition.UnrecognizedTest);
        // Equality would match this node
        Assert.False(condition.Evaluate(new NwcNode { Id = 1, Name = "x", Class = "LcOaNode" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_KeepsASearchSetWhoseConditionTestIsUnrecognized(bool strict)
    {
        // A raw XML sets stream (no [100][105] binary header) holding one valid set
        // plus a condition with a test this library does not know.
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

        // The file opens, strictly too, with both sets
        var document = NwcDocument.Open(file, new NwcReaderOptions { Strict = strict });
        Assert.Equal(["Piles", "S"], document.SelectionSets.Select(s => s.Name));
        var condition = Assert.Single(Assert.IsType<NwcSearchSet>(document.SelectionSets[1]).Conditions);
        Assert.Equal("bogus_operator", condition.UnrecognizedTest);
        // A test whose meaning is unknown matches nothing, not even the node the original equality matched
        Assert.False(condition.Evaluate(new NwcNode { Id = 1, Name = "x", Class = "LcOaNode" }));
        var warning = Assert.Single(document.Diagnostics, d => d.Code == "selection-set-condition-unrecognized");
        Assert.Equal(NwcDiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains("'S' (bogus_operator)", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Write_KeepsAnUnrecognizedConditionTestAsItWasRead()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <exchange><selectionsets>
              <selectionset name="Unknown tests"><findspec mode="any" disjoint="0"><conditions>
                <condition test="some_future_test" flags="10"><category><name internal="LcOaNode">Item</name></category><property><name internal="LcOaSceneBaseUserName">Name</name></property></condition>
                <condition test="another_test" flags="74"><category><name>Item</name></category><property><name>Name</name></property><value><data type="wstring">Wall</data></value></condition>
                <condition test="equals" flags="10"><category><name>Item</name></category><property><name>Name</name></property><value><data type="wstring">Door</data></value></condition>
              </conditions></findspec></selectionset>
            </selectionsets></exchange>
            """;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var set = Assert.IsType<NwcSearchSet>(Assert.Single(NwcXmlSetSerializer.Read(input)));
        Assert.Equal(["some_future_test", "another_test", null], set.Conditions.Select(c => c.UnrecognizedTest));
        // Under "any", the known condition still matches; the unrecognized ones match nothing
        Assert.True(set.Matches(new NwcNode { Id = 1, Name = "Door", Class = "LcOaNode" }));
        Assert.False(set.Matches(new NwcNode { Id = 2, Name = "Wall", Class = "LcOaNode" }));

        using var written = new MemoryStream();
        NwcXmlSetSerializer.Write([set], written);
        written.Position = 0;
        var conditions = System.Xml.Linq.XDocument.Load(written).Descendants("condition").ToList();
        Assert.Equal(["some_future_test", "another_test", "equals"], conditions.Select(c => (string?)c.Attribute("test")));
        Assert.Equal(["10", "74", "10"], conditions.Select(c => (string?)c.Attribute("flags")));
        // A condition read without a value is written without one
        Assert.Null(conditions[0].Element("value"));
        Assert.Equal("Wall", conditions[1].Element("value")!.Element("data")!.Value);

        // Choosing a known comparison replaces the unrecognized test
        set.Conditions[0].Operator = NwcSearchOperator.Contains;
        Assert.Null(set.Conditions[0].UnrecognizedTest);
        using var edited = new MemoryStream();
        NwcXmlSetSerializer.Write([set], edited);
        edited.Position = 0;
        Assert.Equal("contains", (string?)XDocument.Load(edited).Descendants("condition").First().Attribute("test"));
    }

    [Fact]
    public void ReadSetXml_ExpandsInternalEntitiesInSetsAndManifests()
    {
        const string declaration = " [<!ENTITY label 'Wall'>]>";
        const string exchange = """
            <exchange><selectionsets><selectionset name="S"><findspec><conditions>
            <condition test="equals"><value><data type="wstring">&label;</data></value></condition>
            </conditions></findspec></selectionset></selectionsets></exchange>
            """;
        string xml = "<!DOCTYPE exchange" + declaration + exchange;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        AssertValue(NwcXmlSetSerializer.Read(input));

        var document = OpenFramedSets(xml, new NwcReaderOptions { Strict = true });
        AssertValue(document.SelectionSets);
        Assert.DoesNotContain(document.Diagnostics, d => d.Code == "selection-sets-unreadable");

        using var manifest = new MemoryStream(Encoding.UTF8.GetBytes(
            "<!DOCTYPE NavisworksFederation" + declaration + "<NavisworksFederation><Sets>" + exchange + "</Sets></NavisworksFederation>"));
        AssertValue(Model.Clash.NwcNwfManifest.Read(manifest).Sets);

        static void AssertValue(IReadOnlyList<NwcSetItem> items) =>
            Assert.Equal("Wall", Assert.Single(Assert.IsType<NwcSearchSet>(Assert.Single(items)).Conditions).Value);
    }

    [Fact]
    public void ReadSetXml_DoesNotResolveExternalSubsets()
    {
        string path = Path.Join(Path.GetTempPath(), "nwcio-sets-" + Guid.NewGuid().ToString("N") + ".dtd");
        try
        {
            File.WriteAllText(path, "<!ATTLIST selectionset name CDATA 'external'>");
            string xml = $"<!DOCTYPE exchange SYSTEM \"{new Uri(path).AbsoluteUri}\">"
                + "<exchange><selectionsets><selectionset/></selectionsets></exchange>";
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
            Assert.Equal(string.Empty, Assert.Single(NwcXmlSetSerializer.Read(input)).Name);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReadSetXml_LimitsInternalEntityExpansion()
    {
        string entity = new('x', 10_000);
        string references = string.Concat(Enumerable.Repeat("&label;", 1001));
        string xml = $"<!DOCTYPE exchange [<!ENTITY label '{entity}'>]>"
            + $"<exchange><selectionsets><selectionset name='{references}'/></selectionsets></exchange>";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var error = Assert.Throws<XmlException>(() => NwcXmlSetSerializer.Read(input));
        Assert.Contains(nameof(XmlReaderSettings.MaxCharactersFromEntities), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WriteManifest_KeepsMatchingForWhitespaceInheritedByKnownConditions()
    {
        const string xml = """
            <NavisworksFederation xml:space="preserve"><Sets><exchange><selectionsets>
            <selectionset name="S"><findspec><conditions>
            <condition test="contains"><value><data type="wstring"> </data></value></condition>
            <condition test="contains"><value><data xml:space="default" type="wstring"> </data></value></condition>
            <condition test="SpaceTest"><value><data type="wstring"> </data></value></condition>
            </conditions></findspec></selectionset></selectionsets></exchange></Sets></NavisworksFederation>
            """;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var manifest = Model.Clash.NwcNwfManifest.Read(input);
        AssertMatching(manifest);

        using var written = new MemoryStream();
        manifest.Write(written);
        written.Position = 0;
        AssertMatching(Model.Clash.NwcNwfManifest.Read(written));

        static void AssertMatching(Model.Clash.NwcNwfManifest manifest)
        {
            var conditions = Assert.IsType<NwcSearchSet>(Assert.Single(manifest.Sets)).Conditions;
            Assert.Equal([" ", string.Empty, " "], conditions.Select(c => c.Value));
            var wall = new NwcNode { Id = 1, Name = "Wall", Class = "LcOaNode" };
            Assert.False(conditions[0].Evaluate(wall));
            Assert.True(conditions[1].Evaluate(wall));
            Assert.False(conditions[2].Evaluate(wall));
        }
    }

    [Theory]
    [InlineData(" ", "Code", "Wall", false)]
    [InlineData("", "Code", "Wall", true)]
    [InlineData("Details", "Code", "Wall", true)]
    [InlineData("Details", " ", "Door", true)]
    [InlineData("Details", "", "Door", false)]
    public void WriteManifest_KeepsMatchingForWhitespaceInConditionNames(string category, string property, string value, bool expectedMatch)
    {
        string xml = $"""
            <NavisworksFederation xml:space="preserve"><Sets><exchange><selectionsets>
            <selectionset name="S"><findspec><conditions><condition test="equals">
            <category><name>{category}</name></category><property><name>{property}</name></property>
            <value><data type="wstring">{value}</data></value>
            </condition></conditions></findspec></selectionset></selectionsets></exchange></Sets></NavisworksFederation>
            """;
        var node = new NwcNode { Id = 1, Name = "Wall", Class = "LcOaNode" };
        node.Properties.Add(new NwcPropertyRecord { FirstInt = 1, Tag = 52, Class = "Details", Name = "Code", Value = "Wall" });
        node.Properties.Add(new NwcPropertyRecord { FirstInt = 2, Tag = 52, Class = "Details", Name = " ", Value = "Door" });

        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var manifest = Model.Clash.NwcNwfManifest.Read(input);
        AssertMatching(manifest);

        using var written = new MemoryStream();
        manifest.Write(written);
        written.Position = 0;
        AssertMatching(Model.Clash.NwcNwfManifest.Read(written));

        void AssertMatching(Model.Clash.NwcNwfManifest source)
        {
            var condition = Assert.Single(Assert.IsType<NwcSearchSet>(Assert.Single(source.Sets)).Conditions);
            Assert.Equal(expectedMatch, condition.Evaluate(node));
        }
    }

    [Fact]
    public void ReadManifest_KeepsCarriageReturnInEmbeddedSetValue()
    {
        const string xml = """
            <NavisworksFederation xml:space="preserve"><Sets><exchange><selectionsets>
            <selectionset name="Unknown"><findspec><conditions>
            <condition test="FutureTest"><value><data type="wstring"><name>L&#xD;R</name></data></value></condition>
            <condition test="SpaceTest"><value><data type="wstring"> </data></value></condition>
            </conditions></findspec></selectionset></selectionsets></exchange></Sets></NavisworksFederation>
            """;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var set = Assert.IsType<NwcSearchSet>(Assert.Single(Model.Clash.NwcNwfManifest.Read(input).Sets));
        Assert.Equal(["L\rR", " "], set.Conditions.Select(c => c.Value));
    }

    [Theory]
    [InlineData(false, false, "urn:shape")]
    [InlineData(false, true, "urn:local")]
    [InlineData(true, false, "urn:shape")]
    [InlineData(true, true, "urn:local")]
    public void UnrecognizedValueXml_KeepsQNameBindings(bool embedded, bool local, string expectedNamespace)
    {
        const string xsi = "http://www.w3.org/2001/XMLSchema-instance";
        string localDeclaration = local ? " xmlns:shape=\"urn:local\"" : "";
        string exchange = $"""
            <exchange xmlns:shape="urn:outer" xmlns:xsi="{xsi}"><selectionsets xmlns:shape="urn:shape">
            <selectionset><findspec><conditions><condition test="FutureTest">
            <value{localDeclaration}><data type="wstring" xsi:type="shape:Label">Wall</data></value>
            </condition></conditions></findspec></selectionset></selectionsets></exchange>
            """;
        using var written = RoundTripSetXml(exchange, embedded);
        AssertBinding(XDocument.Load(written).Descendants("data").Single());
        written.Position = 0;
        var condition = Assert.Single(ReadSearchSet(written, embedded).Conditions);
        AssertBinding(condition.OriginalValueElement!.Element("data")!);

        void AssertBinding(XElement data)
        {
            string qname = (string)data.Attribute(XName.Get("type", xsi))!;
            Assert.Equal("shape:Label", qname);
            Assert.Equal(expectedNamespace, data.GetNamespaceOfPrefix(qname.Split(':')[0])?.NamespaceName);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnrecognizedValueXml_KeepsWhitespaceBetweenElements(bool embedded)
    {
        const string exchange = """
            <exchange><selectionsets><selectionset><findspec><conditions>
            <condition test="FutureTest"><value><data type="wstring"><word>New</word> <word>Wall</word></data></value></condition>
            <condition test="equals"><value><data type="wstring"><word>New</word> <word>Wall</word></data></value></condition>
            <condition test="equals"><value><data type="wstring" xml:space="preserve"><word>New</word> <word>Wall</word></data></value></condition>
            </conditions></findspec></selectionset></selectionsets></exchange>
            """;
        using var written = RoundTripSetXml(exchange, embedded);
        string[] expected = ["New Wall", "NewWall", "New Wall"];
        var values = XDocument.Load(written, LoadOptions.PreserveWhitespace).Descendants("data").ToArray();
        Assert.Equal(expected, values.Select(data => data.Value));
        Assert.Collection(values[0].Nodes(),
            node => Assert.Equal("New", Assert.IsType<XElement>(node).Value),
            node => Assert.Equal(" ", Assert.IsType<XText>(node).Value),
            node => Assert.Equal("Wall", Assert.IsType<XElement>(node).Value));
        written.Position = 0;
        Assert.Equal(expected, ReadSearchSet(written, embedded).Conditions.Select(c => c.Value));
    }

    [Theory]
    [InlineData(4095, false, false, false)]
    [InlineData(4096, false, false, true)]
    [InlineData(4096, false, true, true)]
    [InlineData(4095, true, false, true)]
    [InlineData(4096, true, false, true)]
    public void SearchSetXml_InterpretedValueKeepsTheReaderWhitespaceClassification(int length, bool preserve, bool embedded, bool retained)
    {
        string spaces = new string(' ', length);
        string spaceAttribute = preserve ? " xml:space=\"preserve\"" : string.Empty;
        string exchange = $"<exchange><selectionsets><selectionset name=\"S\"><findspec mode=\"all\"><conditions>" +
            $"<condition test=\"contains\"><category><name>Item</name></category><property><name>Name</name></property>" +
            $"<value><data type=\"wstring\"{spaceAttribute}>{spaces}</data></value></condition></conditions></findspec></selectionset></selectionsets></exchange>";
        string xml = embedded ? $"<NavisworksFederation><Sets>{exchange}</Sets></NavisworksFederation>" : exchange;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        IReadOnlyList<NwcSetItem> items = embedded ? Model.Clash.NwcNwfManifest.Read(input).Sets : NwcXmlSetSerializer.Read(input);
        var condition = Assert.Single(Assert.IsType<NwcSearchSet>(Assert.Single(items)).Conditions);
        Assert.Equal(NwcSearchOperator.Contains, condition.Operator);
        Assert.Equal(retained ? spaces : string.Empty, condition.Value);
        Assert.Equal(!retained, condition.Evaluate(new NwcNode { Id = 1, Name = "Wall", Class = "LcOaNode" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnrecognizedValueXml_RetainsLongWhitespaceOperand(bool embedded)
    {
        string spaces = new string(' ', 4096);
        string exchange = "<exchange><selectionsets><selectionset><findspec><conditions>" +
            "<condition test=\"FutureTest\"><value><data type=\"wstring\">" + spaces + "</data></value></condition>" +
            "</conditions></findspec></selectionset></selectionsets></exchange>";
        using var written = RoundTripSetXml(exchange, embedded);
        written.Position = 0;
        var condition = Assert.Single(ReadSearchSet(written, embedded).Conditions);
        Assert.Equal("FutureTest", condition.UnrecognizedTest);
        Assert.Equal(spaces, condition.Value);
    }

    private static MemoryStream RoundTripSetXml(string exchange, bool embedded)
    {
        string xml = embedded ? $"<NavisworksFederation><Sets>{exchange}</Sets></NavisworksFederation>" : exchange;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var output = new MemoryStream();
        if (embedded) Model.Clash.NwcNwfManifest.Read(input).Write(output);
        else NwcXmlSetSerializer.Write(NwcXmlSetSerializer.Read(input), output);
        output.Position = 0;
        return output;
    }

    private static NwcSearchSet ReadSearchSet(Stream stream, bool embedded) => Assert.IsType<NwcSearchSet>(
        Assert.Single(embedded ? Model.Clash.NwcNwfManifest.Read(stream).Sets : NwcXmlSetSerializer.Read(stream)));

    [Fact]
    public void WriteManifest_KeepsCarriageReturnAndNestedXmlInEmbeddedSetValue()
    {
        const string xml = """
            <exchange xml:space="preserve"><selectionsets><selectionset name="Unknown"><findspec><conditions>
            <condition test="FutureTest"><value><data type="wstring"><name>L&#xD;R</name></data></value></condition>
            </conditions></findspec></selectionset></selectionsets></exchange>
            """;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var manifest = new Model.Clash.NwcNwfManifest();
        manifest.Sets.AddRange(NwcXmlSetSerializer.Read(input));

        using var written = new MemoryStream();
        manifest.Write(written);
        written.Position = 0;
        Assert.Equal("L\rR", Assert.Single(XDocument.Load(written).Descendants("data")).Value);
        written.Position = 0;
        var reopened = Assert.IsType<NwcSearchSet>(Assert.Single(Model.Clash.NwcNwfManifest.Read(written).Sets));
        var condition = Assert.Single(reopened.Conditions);
        Assert.Equal("FutureTest", condition.UnrecognizedTest);
        Assert.Equal("L\rR", condition.Value);
    }

    [Fact]
    public void Write_DoesNotIndentNestedValueXmlOfAnUnrecognizedCondition()
    {
        const string xml = """
            <exchange xml:space="preserve"><selectionsets><selectionset name="Nested value"><findspec><conditions>
            <condition test="FutureTest"><value><data type="wstring"><name>Wall</name></data></value></condition>
            </conditions></findspec></selectionset></selectionsets></exchange>
            """;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var set = Assert.IsType<NwcSearchSet>(Assert.Single(NwcXmlSetSerializer.Read(input)));
        Assert.Equal("Wall", Assert.Single(set.Conditions).Value);

        using var written = new MemoryStream();
        NwcXmlSetSerializer.Write([set], written);
        written.Position = 0;
        var reopened = Assert.IsType<NwcSearchSet>(Assert.Single(NwcXmlSetSerializer.Read(written)));
        Assert.Equal("Wall", Assert.Single(reopened.Conditions).Value);
        written.Position = 0;
        var value = Assert.Single(XDocument.Load(written).Descendants("value"));
        Assert.True(XNode.DeepEquals(XElement.Parse("""
            <value xml:space="preserve"><data type="wstring"><name>Wall</name></data></value>
            """), value));
    }

    [Fact]
    public void Write_KeepsTheValueXmlOfAnUnrecognizedConditionAsRead()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <exchange xml:space="preserve"><selectionsets>
              <selectionset name="Unknown values"><findspec mode="all" disjoint="0"><conditions>
                <condition test="FutureTest"><category><name>Item</name></category><property><name>Name</name></property><value><data type="wstring"> </data></value></condition>
                <condition test="AnotherTest"><category><name>Item</name></category><property><name>Name</name></property><value><data type="wstring">L&#xD;R</data></value></condition>
                <condition test="LocalPreserve"><value xml:space="default"><data type="wstring" xml:space="preserve"> </data></value></condition>
                <condition test="LocalDefault"><value xml:space="default"><data type="wstring"> </data></value></condition>
              </conditions></findspec></selectionset>
            </selectionsets></exchange>
            """;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var set = Assert.IsType<NwcSearchSet>(Assert.Single(NwcXmlSetSerializer.Read(input)));
        Assert.Equal([" ", "L\rR", " ", " "], set.Conditions.Select(c => c.Value));

        using var written = new MemoryStream();
        NwcXmlSetSerializer.Write([set], written);
        written.Position = 0;
        var reloaded = Assert.IsType<NwcSearchSet>(Assert.Single(NwcXmlSetSerializer.Read(written)));
        Assert.Equal(["FutureTest", "AnotherTest", "LocalPreserve", "LocalDefault"], reloaded.Conditions.Select(c => c.UnrecognizedTest));
        Assert.Equal([" ", "L\rR", " ", " "], reloaded.Conditions.Select(c => c.Value));
        written.Position = 0;
        var values = XDocument.Load(written, LoadOptions.PreserveWhitespace).Descendants("value").ToList();
        var space = XNamespace.Xml + "space";
        Assert.Equal("preserve", (string?)values[0].Attribute(space));
        Assert.Equal("default", (string?)values[2].Attribute(space));
        Assert.Equal("preserve", (string?)values[2].Element("data")!.Attribute(space));
        Assert.Equal("default", (string?)values[3].Attribute(space));
        Assert.Equal(" ", values[3].Value);

        // Editing the value writes the edited value instead of the one read
        set.Conditions[0].Value = "Wall";
        using var edited = new MemoryStream();
        NwcXmlSetSerializer.Write([set], edited);
        edited.Position = 0;
        Assert.Equal("Wall", XDocument.Load(edited).Descendants("data").First().Value);
    }
}
