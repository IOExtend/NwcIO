using NwcIO.Internal.Container;
using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public class NativeCacheWriterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeRoundTripKeepsTheOwnedTriangleAndItsPlacement(bool properties)
    {
        var owner = new NwcNode { Id = 2, Name = "Wall", Class = "LcRevitElement", IfcGlobalId = "0000000000000000000001" };
        var root = new NwcNode { Id = 1, Name = "model.rvt", Class = "LcRevitLayer" };
        root.Children.Add(owner);
        if (properties)
        {
            owner.Properties.Add(new() { FirstInt = 2, Tag = 52, Class = "Revit", Name = "Element ID", ValueType = 4, Value = "42" });
        }

        var mesh = new NwcMesh
        {
            Id = 1,
            Node = owner,
            Vertices = [new(0, 0, 0), new(0.3048, 0, 0), new(0, 0.3048, 0)],
            Indices = [0, 1, 2],
            Transform = new() { Id = 1, Translation = new(30.48, 0, 0) },
        };
        var document = NwcDocument.Create(
            fileInfo: new() { SourcePath = "model.rvt", LengthUnit = NwcLengthUnit.Meters },
            meshes: [mesh], rootNode: root);
        using var stream = new MemoryStream();
        NwcWriter.WriteNative(document, stream);
        stream.Position = 0;
        var reopened = NwcDocument.Open(stream, new() { Strict = true });
        Assert.Equal(NwcLengthUnit.Feet, reopened.LengthUnit);
        Assert.Equal("model.rvt", reopened.FileInfo.SourcePath);
        Assert.NotNull(reopened.DbCache?.Find("LcOpNwdGeometry"));
        var loaded = Assert.Single(reopened.Meshes);
        Assert.Equal(mesh.Indices, loaded.Indices);
        Assert.Equal(101, loaded.GetWorldVertices()[1].X, 9);
        Assert.Equal("Wall", loaded.Node?.Name);
        Assert.Equal(owner.IfcGlobalId, loaded.Node?.IfcGlobalId);
        if (properties)
        {
            Assert.Contains(loaded.Node!.Properties, p => p.InternalName == "LcRevitId" && p.Value == "42");
        }
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(2.5)]
    [InlineData(-2.0)]
    public void NativeRoundTripKeepsRotationAndSignedScaleSeparateFromLocalGeometry(double scale)
    {
        var document = PlacedTriangle(new()
        {
            Id = 1,
            Translation = new(3.048, 6.096, 9.144),
            Rotation = new(0, 0, 2, 2), // 90 degrees about Z, not yet normalized
            Scale = scale,
        });
        using var stream = new MemoryStream();
        NwcWriter.WriteNative(document, stream);
        stream.Position = 0;
        var mesh = Assert.Single(NwcDocument.Open(stream, new() { Strict = true }).Meshes);

        Assert.Equal(new Vector3d(1, 0, 0), mesh.Vertices[1]);
        Assert.True(mesh.Transform!.Rotation.IsNormalized());
        Assert.Equal(scale, mesh.Transform.Scale);
        var world = mesh.GetWorldVertices();
        Assert.Equal(10, world[1].X, 9);
        Assert.Equal(20 + scale, world[1].Y, 9);
        Assert.Equal(10 - scale, world[2].X, 9);
        Assert.Equal(30, world[2].Z, 9);
        IReadOnlyList<int> winding = scale < 0 ? [0, 2, 1] : [0, 1, 2];
        Assert.Equal(winding, mesh.GetWorldIndices());
    }

    [Fact]
    public void NativeRoundTripUsesTheExplicitMatrixIncludingItsTranslationAndHandedness()
    {
        var document = PlacedTriangle(new()
        {
            Id = 1,
            Translation = new(999, 999, 999),
            Matrix = [
                0, -2, 0, 0,
                -3, 0, 1, 0,
                0, 0, 4, 0,
                3.048, 6.096, 9.144, 1,
            ],
        });
        using var stream = new MemoryStream();
        NwcWriter.WriteNative(document, stream);
        stream.Position = 0;
        var mesh = Assert.Single(NwcDocument.Open(stream, new() { Strict = true }).Meshes);

        Assert.False(mesh.Transform!.IsUniform);
        Assert.Equal(4, mesh.Transform.Matrix![10]);
        var world = mesh.GetWorldVertices();
        Assert.Equal(10, world[1].X, 9);
        Assert.Equal(18, world[1].Y, 9);
        Assert.Equal(7, world[2].X, 9);
        Assert.Equal(20, world[2].Y, 9);
        Assert.Equal(31, world[2].Z, 9);
        Assert.Equal([0, 2, 1], mesh.GetWorldIndices());
    }

    [Theory]
    [InlineData("zero scale")]
    [InlineData("nonfinite scale")]
    [InlineData("nonfinite rotation")]
    [InlineData("short matrix")]
    [InlineData("projective matrix")]
    [InlineData("basis overflow")]
    [InlineData("basis underflow")]
    [InlineData("nonfinite matrix translation")]
    public void InvalidPoseLeavesTheDestinationEmpty(string defect)
    {
        double[] matrix = new NwcTransform { Id = 1 }.ToMatrix4x4();
        if (defect == "projective matrix") matrix[3] = 1;
        if (defect == "basis overflow") matrix[0] = double.MaxValue;
        if (defect == "basis underflow") matrix[0] = double.Epsilon;
        if (defect == "nonfinite matrix translation") matrix[12] = double.NaN;
        NwcTransform pose = defect switch
        {
            "zero scale" => new() { Id = 1, Scale = 0 },
            "nonfinite scale" => new() { Id = 1, Scale = double.NegativeInfinity },
            "nonfinite rotation" => new() { Id = 1, Rotation = new(double.NaN, 0, 0, 1) },
            "short matrix" => new() { Id = 1, Matrix = [1] },
            _ => new() { Id = 1, Matrix = matrix },
        };
        using var stream = new MemoryStream();
        Assert.Throws<ArgumentException>(() => NwcWriter.WriteNative(PlacedTriangle(pose), stream));
        Assert.Equal(0, stream.Length);
    }

    private static NwcDocument PlacedTriangle(NwcTransform pose)
    {
        var owner = new NwcNode { Id = 1, Name = "Bracket", Class = "Model" };
        var triangle = new NwcMesh
        {
            Id = 1,
            Node = owner,
            Vertices = [new(0, 0, 0), new(0.3048, 0, 0), new(0, 0.3048, 0)],
            Indices = [0, 1, 2],
            Transform = pose,
        };
        return NwcDocument.Create(fileInfo: new() { LengthUnit = NwcLengthUnit.Meters }, rootNode: owner, meshes: [triangle]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeRoundTripKeepsLinePairsAndTheirOwner(bool withColors)
    {
        var root = new NwcNode { Id = 1, Name = "model.rvt", Class = "Model" };
        var owner = new NwcNode { Id = 2, Name = "Model Lines", Class = "LcRevitElement" };
        root.Children.Add(owner);
        var source = new NwcMesh
        {
            Id = 1,
            Node = owner,
            Vertices = [new(1, 0, 0), new(0, 2, 0), new(0, 0, 3)],
            Indices = [],
            LineIndices = Enumerable.Range(0, 17).SelectMany(i => new[] { i % 3, (i + 1) % 3 }).ToArray(),
            LineColors = withColors ? [new(1, 0, 0), new(0, 1, 0), new(0, 0, 1)] : null,
            Transform = new() { Id = 1, Translation = new(10, 20, 30) },
        };
        var document = NwcDocument.Create(
            fileInfo: new() { LengthUnit = NwcLengthUnit.Feet }, rootNode: root, meshes: [source]);
        using var stream = new MemoryStream();
        NwcWriter.WriteNative(document, stream);
        stream.Position = 0;
        var loaded = Assert.Single(NwcDocument.Open(stream, new() { Strict = true }).Meshes);
        Assert.Equal(owner.Name, loaded.Node?.Name);
        Assert.Empty(loaded.Indices);
        Assert.Equal(Enumerable.Range(0, 34), loaded.LineIndices);
        Assert.Equal(source.LineIndices.Select(i => source.Vertices[i] + new Vector3d(10, 20, 30)), loaded.GetWorldVertices());
        if (withColors)
            Assert.Equal(source.LineIndices.Select(i => source.LineColors![i]), loaded.LineColors);
        else
            Assert.Null(loaded.LineColors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeRoundTripKeepsOwnedPoints(bool withColors)
    {
        var root = new NwcNode { Id = 1, Name = "model.rvt", Class = "Model" };
        var owner = new NwcNode { Id = 2, Name = "Survey", Class = "LcRevitElement" };
        root.Children.Add(owner);
        var points = new NwcMesh
        {
            Id = 1,
            Node = owner,
            IsPointSet = true,
            Vertices = [new(0, 0, 0), new(0.3048, 0, 0), new(0, 0.3048, 0)],
            Indices = [],
            Transform = new() { Id = 1, Translation = new(0.3048, 0, 0) },
            PointColors = withColors ? [new(1, 0, 0, 0), new(0, 1, 0), new(0, 0, 1)] : null,
        };
        var triangle = new NwcMesh
        {
            Id = 2,
            Node = owner,
            Vertices = [new(0, 0, 1), new(1, 0, 1), new(0, 1, 1)],
            Indices = [0, 1, 2],
        };
        var document = NwcDocument.Create(
            fileInfo: new() { LengthUnit = NwcLengthUnit.Meters }, rootNode: root, meshes: [points, triangle]);
        using var stream = new MemoryStream();
        NwcWriter.WriteNative(document, stream);
        stream.Position = 0;
        var loaded = NwcDocument.Open(stream, new() { Strict = true });
        var loadedPoints = Assert.Single(loaded.Meshes, mesh => mesh.IsPointSet);
        Assert.Equal(owner.Name, loadedPoints.Node?.Name);
        var worldPoints = loadedPoints.GetWorldVertices();
        Assert.Equal(3, worldPoints.Count);
        Assert.Equal(1, worldPoints[0].X, 6);
        Assert.Equal(2, worldPoints[1].X, 6);
        Assert.Equal(1, worldPoints[2].X, 6);
        Assert.Equal(1, worldPoints[2].Y, 6);
        var bounds = loadedPoints.GetWorldBoundingBox();
        Assert.Equal(1, bounds.Min.X, 6);
        Assert.Equal(2, bounds.Max.X, 6);
        Assert.Equal(1, bounds.Max.Y, 6);
        if (withColors)
            Assert.Equal(points.PointColors, loadedPoints.PointColors);
        else
            Assert.Null(loadedPoints.PointColors);
        Assert.Single(loaded.Meshes, mesh => !mesh.IsPointSet && mesh.Indices.Count == 3);
    }

    [Fact]
    public void NativeRoundTripKeepsASinglePointWithoutIndices()
    {
        var root = new NwcNode { Id = 1, Name = "Survey", Class = "Model", IsHidden = true };
        var point = new NwcMesh { Id = 1, Node = root, IsPointSet = true, Vertices = [new(2, 3, 4)], Indices = [] };
        var document = NwcDocument.Create(fileInfo: new() { LengthUnit = NwcLengthUnit.Feet }, rootNode: root, meshes: [point]);
        using var stream = new MemoryStream();
        NwcWriter.WriteNative(document, stream);
        stream.Position = 0;

        var loaded = Assert.Single(NwcDocument.Open(stream, new() { Strict = true }).Meshes);
        Assert.Equal("Survey", loaded.Node?.Name);
        Assert.True(loaded.Node?.Parent?.IsHidden);
        Assert.True(loaded.IsPointSet);
        Assert.Equal(new Vector3d(2, 3, 4), Assert.Single(loaded.Vertices));
        Assert.Empty(loaded.Indices);
        Assert.Empty(loaded.LineIndices);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void InvalidPointTopologyOrColorsLeavesOutputEmpty(bool hasLineTopology, bool mismatchedColors)
    {
        var root = new NwcNode { Id = 1, Name = "Model", Class = "Model" };
        var invalid = new NwcMesh
        {
            Id = 1,
            Node = root,
            IsPointSet = true,
            Vertices = [new(0, 0, 0), new(1, 0, 0)],
            Indices = [],
            LineIndices = hasLineTopology ? [0, 1] : [],
            PointColors = mismatchedColors ? [new(1, 0, 0)] : null,
        };
        var document = NwcDocument.Create(fileInfo: new() { LengthUnit = NwcLengthUnit.Feet }, rootNode: root, meshes: [invalid]);
        using var stream = new MemoryStream();
        Assert.Throws<ArgumentException>(() => NwcWriter.WriteNative(document, stream));
        Assert.Equal(0, stream.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidLineTopologyLeavesOutputEmpty(bool mixed)
    {
        var root = new NwcNode { Id = 1, Name = "model.rvt", Class = "Model" };
        var invalid = new NwcMesh
        {
            Id = 1,
            Node = root,
            Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
            Indices = mixed ? [0, 1, 2] : [],
            LineIndices = mixed ? [0, 1] : [0, 3],
        };
        var document = NwcDocument.Create(fileInfo: new() { LengthUnit = NwcLengthUnit.Feet }, rootNode: root, meshes: [invalid]);
        using var stream = new MemoryStream();
        Assert.Throws<ArgumentException>(() => NwcWriter.WriteNative(document, stream));
        Assert.Equal(0, stream.Length);
    }

    [Theory]
    [InlineData(2697, 1)] // The two records together end exactly at 65,536 bytes.
    [InlineData(2698, 2)]
    [InlineData(8000, 3)] // One record spans three chunks.
    public void NativeRoundTripKeepsRecordsAcrossGeometryChunks(int segments, int chunks)
    {
        using var output = new MemoryStream();
        var doc = LineRecords(segments);
        NwcWriter.WriteNative(doc, output);

        output.Position = 0;
        var loaded = NwcDocument.Open(output, new() { Strict = true });
        var sizes = loaded.Container.Streams.Where(s => s.Kind == NwcStreamKind.Geometry).Select(s => s.DecompressedLength).ToArray();
        Assert.Equal(chunks, sizes.Length);
        Assert.All(sizes.Take(chunks - 1), size => Assert.Equal(65536, size));
        Assert.InRange(sizes[^1], 1, 65536);
        Assert.Equal(2, loaded.Meshes.Count);
        for (int i = 0; i < doc.Meshes.Count; i++)
        {
            var original = doc.Meshes[i];
            Assert.Equal(original.LineIndices.Select(index => original.Vertices[index]), loaded.Meshes[i].Vertices);
            Assert.Equal(Enumerable.Range(0, original.LineIndices.Count), loaded.Meshes[i].LineIndices);
        }
    }

    [Fact]
    public void InvalidRecordAfterFullChunksLeavesDestinationEmpty()
    {
        using var output = new MemoryStream();
        Assert.Throws<ArgumentException>(() => NwcWriter.WriteNative(LineRecords(8000, invalidLast: true), output));
        Assert.Equal(0, output.Length);
    }

    private static NwcDocument LineRecords(int segments, bool invalidLast = false)
    {
        var root = new NwcNode { Id = 1, Name = "Model", Class = "Model" };
        var owner = new NwcNode { Id = 2, Name = "Lines", Class = "Leaf" };
        root.Children.Add(owner);
        NwcMesh Lines(int id, int count) => new()
        {
            Id = id,
            Node = owner,
            Vertices = [new(id, 0, 0), new(id, 1, 0), new(id, 1, 1)],
            Indices = [],
            LineIndices = [.. Enumerable.Range(0, 2 * count).Select(i => i % 3)],
        };
        var meshes = new List<NwcMesh> { Lines(1, 1), Lines(2, segments) };
        if (invalidLast)
            meshes.Add(new NwcMesh { Id = 3, Node = owner, Vertices = [], Indices = [], LineIndices = [0, 1] });
        return NwcDocument.Create(fileInfo: new() { LengthUnit = NwcLengthUnit.Feet }, rootNode: root, meshes: meshes);
    }

    [Fact]
    public void NativeRoundTripKeepsHiddenNodesAndTheirGeometry()
    {
        var root = new NwcNode { Id = 1, Name = "Model", Class = "Model" };
        var hidden = new NwcNode { Id = 2, Name = "Grid", Class = "LcRevitElement", IsHidden = true };
        var visible = new NwcNode { Id = 3, Name = "Model line", Class = "LcRevitElement" };
        root.Children.AddRange([hidden, visible]);
        var document = NwcDocument.Create(
            fileInfo: new() { LengthUnit = NwcLengthUnit.Feet },
            rootNode: root,
            meshes: [Line(1, hidden), Line(2, visible)]);
        using var stream = new MemoryStream();
        NwcWriter.WriteNative(document, stream);
        stream.Position = 0;

        var reopened = NwcDocument.Open(stream, new() { Strict = true });
        Assert.NotNull(reopened.DbCache?.Find("LcOpShadOverridesElement"));
        var meshes = reopened.Meshes;
        Assert.Equal(2, meshes.Count);
        Assert.True(Assert.Single(meshes, mesh => mesh.Node?.Name == "Grid").Node!.IsHidden);
        Assert.False(Assert.Single(meshes, mesh => mesh.Node?.Name == "Model line").Node!.IsHidden);
        Assert.All(meshes, mesh => Assert.Equal(2, mesh.LineIndices.Count));

        static NwcMesh Line(int id, NwcNode owner) => new()
        {
            Id = id,
            Node = owner,
            Vertices = [new(0, 0, 0), new(1, 0, 0)],
            Indices = [],
            LineIndices = [0, 1],
        };
    }

    [Fact]
    public void UnsupportedMeshLeavesOutputEmpty()
    {
        var root = new NwcNode { Id = 1, Name = "model.rvt", Class = "Model" };
        var invalid = new NwcMesh { Id = 1, Node = root, Vertices = [], Indices = [0, 1, 2] };
        var document = NwcDocument.Create(fileInfo: new() { LengthUnit = NwcLengthUnit.Feet }, rootNode: root, meshes: [invalid]);
        using var stream = new MemoryStream();
        Assert.Throws<ArgumentException>(() => NwcWriter.WriteNative(document, stream));
        Assert.Equal(0, stream.Length);
    }
}
