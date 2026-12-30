using NwcIO.Internal.Parsing;
using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public sealed class PlacementScratchTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("nwcio-scratch-");

    public void Dispose() => _directory.Delete(recursive: true);

    private static readonly byte[] Cloud = new LcGraphWriter().Int(100).Int(181).ToArray();
    private static readonly byte[] Points = new LcGraphWriter().Int(100).Int(96).Int(101).Int(60).Int(2).Int(6)
        .Float(0).Float(0).Float(0).Float(1).Float(2).Float(3).Int(0).Int(0).Int(0).Int(0).ToArray();
    private static readonly byte[] Disk = new LcGraphWriter().Int(100).Int(104).Int(3).Float(0).Float(0).Float(0)
        .Float(1).Float(0).Float(0).Float(0).Float(1).Float(0).Float(1).ToArray();

    private static byte[] Text(string text) => new LcGraphWriter().Int(100).Int(103).Str(text)
        .Float(0).Float(0).Float(0).Float(1).Float(1).Float(0)
        .Float(0).Float(0).Float(0).Float(1).Float(2).Float(3).Int(7).ToArray();

    private static readonly Frag Quad = new(2, Vector3d.Zero, 1, 2, 4);

    private static byte[][] MixedRecords =>
        [FormatVectors.R1, Cloud, FormatVectors.R3, Points, Text(new string('x', 70_000)), Disk, FormatVectors.R5, FormatVectors.R4];

    // Every record kind, with records reused both in a row and with others in between. One triangle box has a rounded end.
    private static byte[] MixedFile()
    {
        byte[][] records = MixedRecords;
        var lines = Quad with { A = 4, Rec = 3 };
        var points = Quad with { Rec = 4, MaxY = 2, MaxZ = 3 };
        var text = points with { Rec = 5, A = 9 };
        var disk = Quad with { Rec = 6, A = 32, Min = new(-1, -1, 0) };
        var red = new Look(1, 0, 0, 0, 0.5f);
        Frag[] fragments = [Quad with { Rec = 7, Look = red }, Quad with { Rec = 1 }, Quad with { Rec = 1, T = new(5, 0, 0), MaxX = MathF.BitIncrement(1) }, Quad with { Rec = 2 },
            lines, points, text with { S = -2 }, disk, Quad with { Rec = 8 }, Quad with { Rec = 7, Seq = 7 }, disk with { Seq = 7 }, text with { Seq = 7 }];
        byte[] data = [.. records.SelectMany(r => r)];
        // The first chunk ends inside a record.
        return SyntheticNwcFile.Build(FormatVectors.H1, SyntheticFragments.Build(fragments),
            [data[..170], data[170..]], [.. records.Select(r => r.Length)]);
    }

    private static async Task<(NwcDocument Document, List<(int Leaf, NwcMesh Mesh, NwcLengthUnit Unit)> Placements)> Stream(
        byte[] file, NwcReaderOptions options, bool async = false)
    {
        var placements = new List<(int, NwcMesh, NwcLengthUnit)>();
        var inspect = options.OnMeshPlacement;
        options.OnMeshPlacement = (leaf, mesh, unit) =>
        {
            inspect?.Invoke(leaf, mesh, unit);
            placements.Add((leaf, mesh, unit));
        };
        using var input = new MemoryStream(file);
        return (async ? await NwcDocument.OpenAsync(input, options) : NwcDocument.Open(input, options), placements);
    }

    private async Task AssertSameAsInMemory(byte[] file, long cacheBytes, bool async, bool keepCatalog, bool normals)
    {
        var (expectedDocument, expected) = await Stream(file, new() { RetainPlacementNormals = normals });
        var (document, actual) = await Stream(file, new()
        {
            RetainPlacementNormals = normals,
            KeepStreamCatalog = keepCatalog,
            PlacementScratchDirectory = _directory.FullName,
            PlacementCacheBytes = cacheBytes,
            OnMeshPlacement = (_, _, _) => Assert.Single(_directory.GetFileSystemInfos()),
        }, async);

        Assert.Empty(_directory.GetFileSystemInfos());
        Assert.NotEmpty(actual);
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            var (e, a) = (expected[i].Mesh, actual[i].Mesh);
            Assert.Equal((expected[i].Leaf, expected[i].Unit), (actual[i].Leaf, actual[i].Unit));
            Assert.Equal((e.Id, e.Name, e.GeometryIndex, e.BoundingBox), (a.Id, a.Name, a.GeometryIndex, a.BoundingBox));
            Assert.Equal((e.IsPointSet, e.Text, e.TextStyleIndex, e.RoundGeometry), (a.IsPointSet, a.Text, a.TextStyleIndex, a.RoundGeometry));
            Assert.Equal(e.Vertices, a.Vertices);
            Assert.Equal(e.Indices, a.Indices);
            Assert.Equal(e.Normals, a.Normals);
            Assert.Equal(e.TexCoords, a.TexCoords);
            Assert.Equal(e.LineIndices, a.LineIndices);
            Assert.Equal(e.LineColors, a.LineColors);
            Assert.Equal(e.PointColors, a.PointColors);
            Assert.Equal(e.Transform!.ToMatrix4x4(), a.Transform!.ToMatrix4x4());
            Assert.Equal(e.Transform.BoundingBox, a.Transform.BoundingBox);
            Assert.Equal((e.Material!.Id, e.Material.Name, e.Material.Color), (a.Material!.Id, a.Material.Name, a.Material.Color));
            Assert.Same(document.Materials[a.Material.Id], a.Material);
        }

        Assert.Equal(expectedDocument.Diagnostics, document.Diagnostics);
        Assert.Equal(Tree(expectedDocument.RootNode!), Tree(document.RootNode!));
        Assert.Empty(document.Meshes);
        Assert.Empty(document.Transforms);

        static IEnumerable<(int, string, int)> Tree(NwcNode node) => node.Children.SelectMany(Tree).Prepend((node.Id, node.Name, node.Children.Count));
    }

    [Theory]
    [InlineData(0, false, false, true)]
    [InlineData(0, true, false, false)]
    [InlineData(4096, true, true, true)]
    [InlineData(64 << 20, false, true, false)]
    public async Task Open_WithScratchStreamsTheSamePlacementsAndTree(long cacheBytes, bool async, bool keepCatalog, bool normals)
    {
        await AssertSameAsInMemory(MixedFile(), cacheBytes, async, keepCatalog, normals);
    }

    [Fact]
    public async Task Open_TheFileHoldsEachReadableRecordOnceAfterARejectedAttempt()
    {
        // The 8-bit palette of R5 rejects the first attempt after it has written the records before R5.
        long length = 0;
        await Stream(MixedFile(), new()
        {
            PlacementScratchDirectory = _directory.FullName,
            OnMeshPlacement = (_, _, _) =>
            {
                using var file = new FileStream(_directory.GetFiles().Single().FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                length = file.Length;
            },
        });
        Assert.Equal(MixedRecords.Sum(r => r.Length) - Cloud.Length, length);
    }

    [Fact]
    public async Task Open_WithScratchReplaysTheUncompressedLayout()
    {
        var w = new LcGraphWriter().Int(100).Int(94).Int(101).Int(60).Int(4)
            .Float(0).Float(0).Float(0).Float(1).Float(0).Float(0).Float(0).Float(1).Float(0).Float(1).Float(1).Float(0)
            .Int(0).Int(102).Int(59).Int(4);
        for (int i = 0; i < 4; i++) w.Float(0).Float(0).Float(2);
        byte[] raw = w.Int(0).Int(1).Int(4).Int(0).ToArray();
        byte[] file = SyntheticNwcFile.Build(FormatVectors.H1, SyntheticFragments.Build(Quad with { Rec = 1 }, Quad with { Rec = 2 }),
            [[.. raw, .. raw]], [raw.Length, raw.Length]);
        await AssertSameAsInMemory(file, 0, async: false, keepCatalog: false, normals: true);
    }

    [Fact]
    public async Task Open_WithScratchKeepsRecordOrderAcrossBufferedWrites()
    {
        // 1200 records of 120 bytes pass the 64 KiB write buffer twice; the marker texts tell them apart.
        byte[][] records = [.. Enumerable.Range(0, 1200).Select(i => i % 100 == 0 ? Text($"record {i}") : FormatVectors.R1)];
        Frag[] fragments = [.. Enumerable.Range(0, 1200).Reverse().Select(i => i % 100 == 0
            ? new Frag(2, Vector3d.Zero, 1, 0, 0, Rec: i + 1, MaxY: 2, MaxZ: 3) : Quad with { Rec = i + 1 })];
        var (_, placements) = await Stream(SyntheticNwcFile.Build(FormatVectors.H1, SyntheticFragments.Build(fragments),
            [[.. records.SelectMany(r => r)]], [.. records.Select(r => r.Length)]),
            new() { PlacementScratchDirectory = _directory.FullName, PlacementCacheBytes = 0 });

        Assert.Equal(1200, placements.Count);
        Assert.All(placements, p =>
        {
            Assert.Equal(p.Mesh.GeometryIndex % 100 == 0 ? $"record {p.Mesh.GeometryIndex}" : null, p.Mesh.Text);
            Assert.Equal(p.Mesh.Text is null ? 2 : 0, p.Mesh.TriangleCount);
        });
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(64 << 20, true)]
    public async Task Open_TheCacheBudgetDecidesWhetherSeparatedPlacementsShareArrays(long cacheBytes, bool shared)
    {
        byte[] file = SyntheticNwcFile.Build(FormatVectors.H1,
            SyntheticFragments.Build(Quad with { Rec = 1 }, Quad with { Rec = 1 }, Quad with { Rec = 2 }, Quad with { Rec = 1 }),
            [[.. FormatVectors.R1, .. FormatVectors.R1]], [120, 120]);
        var (_, placements) = await Stream(file, new() { PlacementScratchDirectory = _directory.FullName, PlacementCacheBytes = cacheBytes });

        Assert.Same(placements[0].Mesh.Vertices, placements[1].Mesh.Vertices);
        Assert.Equal(shared, ReferenceEquals(placements[0].Mesh.Vertices, placements[3].Mesh.Vertices));
        Assert.Equal(placements[0].Mesh.Vertices, placements[3].Mesh.Vertices);
    }

    [Theory]
    [InlineData("missing record", "record 4 is outside 1..3")]
    [InlineData("malformed record", "LcOpNwdGeometry record 2: ")]
    [InlineData("triangle box", "bounding box differs")]
    [InlineData("point box", "bounding box differs")] // only triangles may have a rounded box
    [InlineData("primitive count", "primitive count 3 differs from the record's 2")]
    public void Open_InvalidInputLeavesNoFileAndCallsNothing(string defect, string message)
    {
        var points = Quad with { Rec = 2, MaxY = 2, MaxZ = 3 };
        byte[] last = FormatVectors.R1;
        if (defect == "malformed record") last[^20] = 0xFF;
        var bad = defect switch
        {
            "missing record" => Quad with { Rec = 4 },
            "triangle box" => Quad with { Rec = 3, MaxX = 2 },
            "point box" => points with { MaxX = MathF.BitIncrement(1) },
            "primitive count" => Quad with { Rec = 3, A = 3 },
            _ => Quad with { Rec = 3 },
        };
        byte[] bytes = SyntheticNwcFile.Build(FormatVectors.H1, SyntheticFragments.Build(Quad with { Rec = 1 }, points, bad),
            [[.. FormatVectors.R1, .. Points, .. last]], [120, Points.Length, 120]);
        using var reference = new MemoryStream(bytes);
        var expected = Assert.Throws<InvalidDataException>(() => NwcDocument.Open(reference));
        using var input = new MemoryStream(bytes);
        var error = Assert.Throws<InvalidDataException>(() => NwcDocument.Open(input, new()
        {
            PlacementScratchDirectory = _directory.FullName,
            OnMeshPlacement = (_, _, _) => Assert.Fail("Invalid input was emitted"),
        }));

        Assert.Contains(message, expected.Message);
        Assert.Equal(expected.Message, error.Message);
        Assert.Empty(_directory.GetFileSystemInfos());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAsync_CancellationOrACallbackFailureDeletesTheFile(bool cancel)
    {
        using var source = new CancellationTokenSource();
        using var input = new MemoryStream(MixedFile());
        var failure = new InvalidOperationException("Consumer failed");
        int calls = 0;
        var error = await Assert.ThrowsAnyAsync<Exception>(() => NwcDocument.OpenAsync(input, new()
        {
            KeepStreamCatalog = false,
            PlacementScratchDirectory = _directory.FullName,
            OnMeshPlacement = (_, _, _) =>
            {
                Assert.Single(_directory.GetFileSystemInfos());
                if (++calls < 2) return;
                if (!cancel) throw failure;
                source.Cancel();
            },
        }, cancellationToken: source.Token));

        Assert.Equal(2, calls);
        if (cancel) Assert.Equal(source.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        else Assert.Same(failure, error);
        Assert.Empty(_directory.GetFileSystemInfos());
    }

    [Fact]
    public void Open_AnUnavailableDirectoryFailsBeforeTheFirstCallback()
    {
        using var input = new MemoryStream(MixedFile());
        var options = new NwcReaderOptions
        {
            PlacementScratchDirectory = Path.Combine(_directory.FullName, "missing"),
            OnMeshPlacement = (_, _, _) => Assert.Fail("Nothing can be stored"),
        };
        Assert.Throws<DirectoryNotFoundException>(() => NwcDocument.Open(input, options));

        // Without an indexed tree nothing is streamed, so the directory is not used.
        input.Position = 0;
        options.BuildSceneTree = false;
        Assert.NotEmpty(NwcDocument.Open(input, options).Meshes);
    }

    private sealed class FullDisk : MemoryStream
    {
        public IOException Error { get; } = new("Disk full");

        public int Writes { get; private set; }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Writes++;
            throw Error;
        }
    }

    [Theory]
    [InlineData(10)] // waits in the buffer until the flush
    [InlineData(70_000)] // is written at once
    public void Scratch_AWriteFailureIsReportedAndNotRetriedOnDisposal(int textLength)
    {
        var disk = new FullDisk();
        byte[] bytes = Text(new string('x', textLength));
        var record = GeometryRecordParser.Parse(bytes, 16);
        var error = Assert.Throws<IOException>(() =>
        {
            using var scratch = new GeometryScratch(disk, 0, true, null);
            scratch.Begin(16, GeometryLayout.Packed);
            scratch.Write(record, bytes);
            scratch.Flush();
        });

        Assert.Same(disk.Error, error);
        Assert.Equal(1, disk.Writes);
        Assert.False(disk.CanWrite);
    }

    [Fact]
    public void Scratch_AShortReadIsReported()
    {
        var file = new MemoryStream();
        using var scratch = new GeometryScratch(file, 0, true, null);
        scratch.Begin(16, GeometryLayout.Packed);
        scratch.Write(GeometryRecordParser.Parse(FormatVectors.R1, 16), FormatVectors.R1);
        scratch.Flush();
        file.SetLength(60);

        Assert.Throws<EndOfStreamException>(() => scratch.Read(0));
    }

    [Fact]
    public void Options_RejectAnEmptyDirectoryAndANegativeBudget()
    {
        var options = new NwcReaderOptions();
        Assert.Null(options.PlacementScratchDirectory);
        Assert.Throws<ArgumentException>(() => options.PlacementScratchDirectory = " ");
        Assert.Throws<ArgumentOutOfRangeException>(() => options.PlacementCacheBytes = -1);
        options.PlacementScratchDirectory = null;
        options.PlacementCacheBytes = 0;
    }

    [Fact]
    public async Task Stream_OfTheCaller_GivesTheSamePlacementsAndStaysOpen()
    {
        byte[] file = MixedFile();
        var (_, expected) = await Stream(file, new());
        using var scratch = new MemoryStream();
        // Data that a handler appends does not disturb the later reads.
        var (_, actual) = await Stream(file, new()
        {
            PlacementScratch = scratch,
            PlacementCacheBytes = 0,
            OnMeshPlacement = (_, _, _) => { scratch.Position = scratch.Length; scratch.WriteByte(255); },
        });

        Assert.True(scratch.CanRead);
        Assert.NotEmpty(actual);
        Assert.Equal(expected.Select(p => p.Leaf), actual.Select(p => p.Leaf));
        Assert.All(expected.Zip(actual), pair => Assert.Equal(pair.First.Mesh.Vertices, pair.Second.Mesh.Vertices));
        await Assert.ThrowsAsync<ArgumentException>(() => Stream(file, new() { PlacementScratch = scratch, PlacementScratchDirectory = _directory.FullName }));
    }
}
