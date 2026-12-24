using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public class MeshPlacementTests
{
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, NwcLengthUnit.Millimeters)]
    public async Task OpenAsync_StreamsTheSamePlacementsAndReturnsTheUnlinkedTree(bool keepCatalog, NwcLengthUnit? unit)
    {
        var shared = new TreeNode("Block", "Solid", Slots: [new PId(42)]);
        var (hierarchy, props) = SyntheticTree.Write(1,
            new("A", "Group", Slots: [new HMat("Brick")], Children: [shared]),
            new("B", "Group", Slots: [new HMat("Glass")], Children: [shared, new("C", "Solid", Slots: [new HMat(null)])]));
        var first = new Frag(2, new(1, 2, 3), -1, 2, 4, Rec: 1, Look: new Look(1, 0, 0, 0, 0.25f));
        byte[] fragments = SyntheticFragments.Build(first,
            first with { T = Vector3d.Zero, SharesGeometryOf = 0, Look = null },
            first with { Seq = 4, Look = new Look(0, 0, 0, 0, 0, Flags: 0x40, Overrides: [5]) },
            first with { Seq = 5 });
        byte[] header = SyntheticNwcFile.PartitionHeader("model.rvt", 0, "nwexportrevit");
        byte[] bytes = SyntheticNwcFile.Build(hierarchy, fragments, [FormatVectors.R1], [120],
            partitionProps: props, extraStreams: [("Header", header)]);
        using var reference = new MemoryStream(bytes);
        var expected = NwcDocument.Open(reference, new() { LengthUnit = unit });
        using var input = new MemoryStream(bytes);
        var placements = new List<(int Leaf, NwcMesh Mesh, NwcLengthUnit Unit)>();
        var document = await NwcDocument.OpenAsync(input, new()
        {
            KeepStreamCatalog = keepCatalog,
            LengthUnit = unit,
            OnMeshPlacement = (id, mesh, effectiveUnit) => placements.Add((id, mesh, effectiveUnit)),
        });

        Assert.Equal(unit ?? NwcLengthUnit.Feet, document.LengthUnit);
        Assert.Equal([2, 2, 4, 5], placements.Select(p => p.Leaf));
        Assert.Equal(["Brick", "Brick", "Glass", "Default"], placements.Select(p => p.Mesh.Material!.Name));
        Assert.True(placements[2].Mesh.Material!.IsInferred);
        Assert.Same(placements[0].Mesh.Vertices, placements[1].Mesh.Vertices);
        Assert.Equal(expected.Meshes.Count, placements.Count);
        for (int i = 0; i < placements.Count; i++)
        {
            var (leaf, mesh, effectiveUnit) = placements[i];
            var original = expected.Meshes[i];
            Assert.Equal(expected.LengthUnit, effectiveUnit);
            Assert.Equal(original.Node!.Id, leaf);
            Assert.Null(mesh.Node);
            Assert.Equal((original.Id, original.GeometryIndex), (mesh.Id, mesh.GeometryIndex));
            Assert.Equal(original.Indices, mesh.Indices);
            Assert.Equal(original.Normals, mesh.Normals);
            Assert.Equal(original.Transform!.ToMatrix4x4(), mesh.Transform!.ToMatrix4x4());
            Assert.Equal(original.GetWorldVertices(), mesh.GetWorldVertices());
            Assert.Equal(original.Material!.Color, mesh.Material!.Color);
            Assert.Same(document.Materials[original.Material.Id], mesh.Material);
        }

        Assert.Empty(document.Meshes);
        Assert.Empty(document.Transforms);
        var leaves = document.RootNode!.Children.SelectMany(group => group.Children).ToArray();
        Assert.Equal([2, 4, 5], leaves.Select(n => n.Id));
        Assert.All(leaves, leaf => { Assert.Empty(leaf.Meshes); Assert.Null(leaf.Mesh); });
        Assert.All(leaves.Take(2), leaf => Assert.Equal("42", Assert.Single(leaf.Properties).Value));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task OpenAsync_BorrowedPlacementsMatchStoredGeometryAndPose(bool useScratch, bool attributes)
    {
        var first = new Frag(2, new(1, 2, 3), -2, 2, 4, Rec: 1, Look: new Look(1, 0, 0, 0, 0.25f));
        byte[] fragments = SyntheticFragments.Build(first,
            first with { LinearPose = [2, 1, 0, 0, 1, 0, 0, 0, 1], SharesGeometryOf = 0, Look = null });
        byte[] bytes = SyntheticNwcFile.Build(FormatVectors.H1, fragments, [FormatVectors.R1], [120]);
        using var reference = new MemoryStream(bytes);
        var expected = NwcDocument.Open(reference, new() { LengthUnit = NwcLengthUnit.Millimeters });
        using var input = new MemoryStream(bytes);
        int arrived = 0;
        var actual = await NwcDocument.OpenAsync(input, new()
        {
            KeepStreamCatalog = false,
            PlacementScratchDirectory = useScratch ? Path.GetTempPath() : null,
            RetainPlacementNormals = attributes,
            ReadTransforms = attributes,
            ReadMaterials = attributes,
            LengthUnit = expected.LengthUnit,
            OnBorrowedMeshPlacement = (leafId, placement, unit) =>
            {
                var mesh = expected.Meshes[arrived++];
                Assert.Equal(expected.LengthUnit, unit);
                Assert.Equal(mesh.Node!.Id, leafId);
                Assert.Equal((mesh.Id, mesh.GeometryIndex), (placement.Id, placement.GeometryIndex));
                Assert.Equal(mesh.Vertices, placement.Vertices);
                Assert.Equal(mesh.Indices, placement.Indices);
                Assert.Equal(mesh.BoundingBox, placement.BoundingBox);
                Assert.Equal(attributes, placement.HasTransform);
                Assert.Equal(attributes ? mesh.Transform!.BoundingBox : null, placement.TransformBoundingBox);
                Assert.Equal(attributes ? mesh.Transform!.Translation : Vector3d.Zero, placement.Translation);
                Assert.Equal(attributes ? mesh.Transform!.Rotation : Quaterniond.Identity, placement.Rotation);
                Assert.Equal(attributes ? mesh.Transform!.Scale : 1, placement.Scale);
                Assert.Equal(attributes ? mesh.Transform!.Matrix ?? [] : [], placement.Matrix.ToArray());
                Assert.Equal(attributes ? mesh.Normals : null, placement.Normals);
                Assert.Equal(attributes ? mesh.Material!.Name : null, placement.Material?.Name);
                Assert.Equal(attributes ? mesh.Material!.Color : null, placement.Material?.Color);
            },
        });

        Assert.Equal(expected.Meshes.Count, arrived);
        Assert.Empty(actual.Meshes);
        Assert.Empty(actual.Transforms);
        Assert.NotEmpty(actual.RootNode!.Children);
    }

    [Fact]
    public async Task OpenAsync_BorrowedPlacementsExposeLinesPointsTexCoordsTextAndParametric()
    {
        // Keep R1's positions, axis normals and added colour slot, then replace the triangle data with a point flag.
        static byte[] Words(uint[] words)
        {
            var data = new byte[4 * words.Length];
            for (int i = 0; i < words.Length; i++)
            {
                BitConverter.TryWriteBytes(data.AsSpan(4 * i), words[i]);
            }

            return data;
        }
        byte[] r1Colours = [.. FormatVectors.R1[..96], .. Words([103, 58, 5634, 0xFFFFFFFC, 1, 0x33221100, 0x00008200]), .. FormatVectors.R1[100..]];
        byte[] points = [.. Words([100, 96]), .. r1Colours[8..124], .. Words([1])];
        byte[] text = new LcGraphWriter().Int(100).Int(103).Str("Étage 1")
            .Float(0).Float(0).Float(0).Float(1).Float(1).Float(0)
            .Float(0).Float(0).Float(0).Float(1).Float(2).Float(3).Int(7).ToArray();
        byte[] disk = new LcGraphWriter().Int(100).Int(104).Int(3)
            .Float(1).Float(1).Float(0)
            .Float(1).Float(0).Float(0).Float(0).Float(1).Float(0)
            .Float(1).ToArray();
        byte[] side = new LcGraphWriter().Int(100).Int(105).Int(0x00030003)
            .Float(1).Float(1).Float(0).Float(1).Float(1).Float(3)
            .Float(1).Float(0).Float(0).Float(0).Float(1).Float(0)
            .Float(1).ToArray();
        byte[][] records = [FormatVectors.R3, FormatVectors.R4, points, text, disk, side];
        byte[] fragments = SyntheticFragments.Build(
            new Frag(2, new(1, 2, 3), -2, 4, 4, Rec: 1),
            new Frag(2, new(1, 2, 3), -2, 2, 4, Rec: 2),
            new Frag(2, new(1, 2, 3), -2, 4, 4, Rec: 3),
            new Frag(2, new(10, 0, 0), -2, 9, 27, Rec: 4, MaxY: 2, MaxZ: 3),
            new Frag(2, new(10, 0, 0), 1, 32, 0, Rec: 5, MaxX: 2, MaxY: 2),
            new Frag(2, new(10, 0, 0), 1, 64, 0, Rec: 6, MaxX: 2.25f, MaxY: 2, MaxZ: 3));
        byte[] bytes = SyntheticNwcFile.Build(FormatVectors.H1, fragments, [[.. records[0], .. records[1], .. records[2], .. records[3], .. records[4], .. records[5]]],
            records.Select(r => r.Length).ToArray());
        using var reference = new MemoryStream(bytes);
        var expected = NwcDocument.Open(reference);
        using var input = new MemoryStream(bytes);
        int arrived = 0;
        await NwcDocument.OpenAsync(input, new()
        {
            OnBorrowedMeshPlacement = (leafId, placement, unit) =>
            {
                var mesh = expected.Meshes[arrived++];
                Assert.Equal(2, leafId);
                Assert.Equal((mesh.Id, mesh.GeometryIndex), (placement.Id, placement.GeometryIndex));
                Assert.Equal(mesh.Vertices, placement.Vertices);
                Assert.Equal(mesh.Indices, placement.Indices);
                Assert.Equal(mesh.LineIndices, placement.LineIndices);
                Assert.Equal(mesh.Normals, placement.Normals);
                Assert.Equal(mesh.TexCoords, placement.TexCoords);
                Assert.Equal(mesh.LineColors, placement.LineColors);
                Assert.Equal(mesh.IsPointSet, placement.IsPointSet);
                Assert.Equal(mesh.PointColors, placement.PointColors);
                Assert.Equal(mesh.Text, placement.Text);
                Assert.Equal(mesh.TextStyleIndex, placement.TextStyleIndex);
                Assert.Equal(mesh.BoundingBox, placement.BoundingBox);
                Assert.Equal(mesh.RoundGeometry, placement.RoundGeometry);
                Assert.Equal(mesh.Transform!.BoundingBox, placement.TransformBoundingBox);
                Assert.Equal(mesh.Transform.Translation, placement.Translation);
                Assert.Equal(mesh.Transform.Rotation, placement.Rotation);
                Assert.Equal(mesh.Transform.Scale, placement.Scale);
                Assert.Equal(mesh.Transform.Matrix ?? [], placement.Matrix.ToArray());
            },
        });

        Assert.Equal(expected.Meshes.Count, arrived);
        Assert.Equal(6, arrived);
        Assert.Equal("Étage 1", expected.Meshes[3].Text);
        Assert.True(expected.Meshes[2].IsPointSet);
        Assert.NotNull(expected.Meshes[5].RoundGeometry);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_RejectsBothPlacementCallbacks(bool asynchronous)
    {
        using var input = new MemoryStream(SyntheticNwcFile.PointSet());
        var options = new NwcReaderOptions
        {
            OnMeshPlacement = (_, _, _) => Assert.Fail("Unexpected callback"),
            OnBorrowedMeshPlacement = (_, _, _) => Assert.Fail("Unexpected callback"),
        };
        var error = asynchronous
            ? await Assert.ThrowsAsync<ArgumentException>(() => NwcDocument.OpenAsync(input, options))
            : Assert.Throws<ArgumentException>(() => NwcDocument.Open(input, options));
        Assert.Contains("Only one mesh placement callback", error.Message);
    }

    [Fact]
    public void Open_OmitsUnrequestedAttributesAndSkipsPointCloudReferencesWithoutRenumbering()
    {
        byte[] cloud = new LcGraphWriter().Int(100).Int(181).ToArray();
        var first = new Frag(2, Vector3d.Zero, 1, 2, 4, Rec: 1);
        byte[] fragments = SyntheticFragments.Build(first, first with { Rec = 2 });
        byte[] quad = FormatVectors.R5;
        using var input = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, fragments,
            [[.. cloud, .. quad]], [cloud.Length, quad.Length]));
        var placements = new List<NwcMesh>();
        var document = NwcDocument.Open(input, new()
        {
            OnMeshPlacement = (_, mesh, _) => placements.Add(mesh),
            RetainPlacementNormals = false,
            ReadTransforms = false,
            ReadMaterials = false,
        });

        var mesh = Assert.Single(placements);
        Assert.Equal((1, 1, 2), (mesh.Id, mesh.GeometryIndex, mesh.TriangleCount));
        Assert.Null(mesh.Normals);
        Assert.Null(mesh.Material);
        Assert.Null(mesh.Transform);
        Assert.Contains(document.Diagnostics, d => d.Code == "pointcloud-reference-skipped");
    }

    [Theory]
    [InlineData(2, 4, 1)] // non-leaf
    [InlineData(2, 8, 1)] // outside the preorder
    [InlineData(3, 2, 1)] // decreasing preorder
    [InlineData(2, 2, 2)] // missing geometry
    public void Open_ValidatesEveryLinkBeforeTheFirstCallback(int first, int second, int record)
    {
        byte[] fragments = SyntheticFragments.Build(new Frag(first, Vector3d.Zero, 1, 2, 4, Rec: 1),
            new Frag(second, Vector3d.Zero, 1, 2, 4, Rec: record));
        byte[] bytes = SyntheticNwcFile.Build(FormatVectors.H1, fragments, [FormatVectors.R1], [120]);
        using var reference = new MemoryStream(bytes);
        var expected = Assert.Throws<InvalidDataException>(() => NwcDocument.Open(reference));
        using var input = new MemoryStream(bytes);
        int calls = 0;
        var error = Assert.Throws<InvalidDataException>(() => NwcDocument.Open(input, new() { OnMeshPlacement = (_, _, _) => calls++ }));
        using var borrowedInput = new MemoryStream(bytes);
        var borrowedError = Assert.Throws<InvalidDataException>(() =>
            NwcDocument.Open(borrowedInput, new() { OnBorrowedMeshPlacement = (_, _, _) => calls++ }));

        Assert.Equal(0, calls);
        Assert.Contains("fragment 1", error.Message);
        Assert.Equal(expected.Message, error.Message);
        Assert.Equal(expected.Message, borrowedError.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_ReportsAMalformedFragmentBeforeMalformedGeometry(bool borrowed)
    {
        byte[] fragments = SyntheticFragments.Build(new Frag(2, new(double.NaN, 0, 0), 1, 2, 4, Rec: 1));
        byte[] quad = FormatVectors.R1;
        quad[^20] = 0xFF;
        using var input = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, fragments, [quad], [quad.Length]));
        var error = Assert.Throws<InvalidDataException>(() => NwcDocument.Open(input, new()
        {
            OnMeshPlacement = borrowed ? null : (_, _, _) => Assert.Fail("Invalid input was emitted"),
            OnBorrowedMeshPlacement = borrowed ? (_, _, _) => Assert.Fail("Invalid input was emitted") : null,
        }));
        Assert.Contains("pose value is not finite", error.Message);
    }

    // Flag 0x61 without its override word reads only under the earlier trailer rules.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_StreamsFragmentsThatNeedTheEarlierTrailerRules(bool borrowed)
    {
        byte[] fragments = SyntheticFragments.Build(
            new Frag(2, new(1, 2, 3), 1, 2, 4, Rec: 1, Look: new Look(1, 0, 0, 0, 0, MaterialJson: "{}", Flags: 0x61)),
            new Frag(7, new(4, 5, 6), 1, 2, 4, Rec: 1));
        byte[] bytes = SyntheticNwcFile.Build(FormatVectors.H1, fragments, [FormatVectors.R1], [120]);
        using var reference = new MemoryStream(bytes);
        var expected = NwcDocument.Open(reference).Meshes;
        using var input = new MemoryStream(bytes);
        var placements = new List<(int, Vector3d, RgbaColor)>();
        NwcDocument.Open(input, new()
        {
            OnMeshPlacement = borrowed ? null : (_, mesh, _) => placements.Add((mesh.Id, mesh.Transform!.Translation, mesh.Material!.Color)),
            OnBorrowedMeshPlacement = borrowed ? (_, view, _) => placements.Add((view.Id, view.Translation, view.Material!.Color)) : null,
        });

        Assert.Equal(2, expected.Count);
        Assert.Equal(expected.Select(m => (m.Id, m.Transform!.Translation, m.Material!.Color)), placements);
    }

    // A shared pose that is read again gives a new matrix, and a fragment that is read between two callbacks allocates its material there.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_ReadsEachFragmentDuringDelivery(bool keepCatalog)
    {
        const int Count = 10, JsonLength = 100_000;
        var look = new Look(1, 0, 0, 0, 0, MaterialJson: "{}".PadRight(JsonLength));
        var first = new Frag(2, new(1, 2, 3), 1, 2, 4, Rec: 1, Look: look, LinearPose: [2, 0, 0, 0, 3, 0, 0, 0, 4]);
        byte[] fragments = SyntheticFragments.Build([first, .. Enumerable.Repeat(first with { SharesPoseOf = 0 }, Count - 1)]);
        using var input = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, fragments, [FormatVectors.R1], [120]));
        var matrices = new List<double[]>();
        long start = 0, end = 0;
        NwcDocument.Open(input, new()
        {
            KeepStreamCatalog = keepCatalog,
            OnMeshPlacement = (_, mesh, _) =>
            {
                matrices.Add(mesh.Transform!.Matrix!);
                end = GC.GetAllocatedBytesForCurrentThread();
                if (matrices.Count == 1) start = end;
            },
        });

        Assert.Equal(Count, matrices.Count);
        Assert.All(matrices, m => Assert.Equal(matrices[0], m));
        Assert.Equal(Count, matrices.Distinct(ReferenceEqualityComparer.Instance).Count());
        Assert.True(end - start > (Count - 1) * JsonLength, $"{end - start} bytes allocated between the callbacks");
    }

    [Fact]
    public void Open_OmittingNormalsStillValidatesTheirTokens()
    {
        byte[] quad = FormatVectors.R1;
        quad[Array.IndexOf(quad, (byte)0xD4)] = 0xFF; // undefined lead instead of the first axis normal
        using var input = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, FormatVectors.F1, [quad], [quad.Length]));
        var error = Assert.Throws<InvalidDataException>(() => NwcDocument.Open(input, new()
        {
            RetainPlacementNormals = false,
            OnMeshPlacement = (_, _, _) => Assert.Fail("Invalid geometry was emitted"),
        }));
        Assert.Contains("lead byte is undefined", error.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task OpenAsync_CancellationFromACallbackAbortsTheOpen(int cancelAt)
    {
        using var input = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, FormatVectors.F1, [FormatVectors.R1], [120]));
        using var source = new CancellationTokenSource();
        int calls = 0;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NwcDocument.OpenAsync(input, new()
        {
            KeepStreamCatalog = false,
            OnMeshPlacement = (_, _, _) => { if (++calls == cancelAt) source.Cancel(); },
        }, cancellationToken: source.Token));
        Assert.Equal(source.Token, error.CancellationToken);
        Assert.Equal(cancelAt, calls);
        Assert.True(input.CanRead);
    }

    [Fact]
    public void Open_PropagatesConsumerFailures()
    {
        using var input = new MemoryStream(SyntheticNwcFile.PointSet());
        var failure = new InvalidOperationException("Consumer failed");
        var error = Assert.Throws<InvalidOperationException>(() => NwcDocument.Open(input,
            new() { OnMeshPlacement = (_, _, _) => throw failure }));
        Assert.Same(failure, error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Open_WithoutAnIndexedTreeRetainsOrdinaryMeshes(bool writerFile)
    {
        byte[] bytes = writerFile
            ? NwcDocument.Create(meshes: [new NwcMesh
            {
                Id = 1, Name = "Triangle", Vertices = [Vector3d.Zero, new(1, 0, 0), new(0, 1, 0)], Indices = [0, 1, 2],
                Transform = new() { Id = 1, Translation = new(1, 2, 3) },
            }]).ToByteArray()
            : SyntheticNwcFile.Build(FormatVectors.H1, FormatVectors.F1, [FormatVectors.R1], [120]);
        using var input = new MemoryStream(bytes);
        var document = NwcDocument.Open(input, new()
        {
            BuildSceneTree = writerFile,
            OnMeshPlacement = (_, _, _) => Assert.Fail("No indexed tree is available"),
        });
        Assert.Equal(writerFile ? 1 : 2, document.Meshes.Count);
        Assert.All(document.Meshes, mesh => Assert.NotNull(mesh.Transform));
    }
}
