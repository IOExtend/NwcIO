using NwcIO.Internal.Parsing;
using NwcIO.Model;
using NwcIO.Model.Clash;
using Xunit;

namespace NwcIO.Tests;

public class ParametricFragmentTests
{
    private static byte[] Record(bool side, int flags, float radius, float endZ = 0, bool rotated = false, float centerX = 0, float tilt = 0,
        float endShift = 0)
    {
        var w = new LcGraphWriter().Int(100).Int(side ? 105 : 104).Int(flags).Float(centerX).Float(0).Float(0);
        if (side) w.Float(centerX + endShift).Float(0).Float(endZ);
        float u = rotated ? 0.6f : 1, v = rotated ? 0.8f : 0;
        return w.Float(u).Float(v).Float(0).Float(-v).Float(u).Float(tilt).Float(radius).ToArray();
    }

    private static NwcMesh Open(byte[] record, int count, BoundingBox3d box, bool transforms = true)
        => Assert.Single(OpenDocument(record, count, box, transforms).Meshes);

    private static NwcDocument OpenDocument(byte[] record, int count, BoundingBox3d box, bool transforms, Vector3d translation = default)
    {
        var fragment = new Frag(2, translation, 1, count, 4, Rec: 1, Min: box.Min,
            MaxX: (float)box.Max.X, MaxY: (float)box.Max.Y, MaxZ: (float)box.Max.Z);
        using var file = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, SyntheticFragments.Build(fragment),
            [record], [record.Length]));
        return NwcDocument.Open(file, new NwcReaderOptions { ReadTransforms = transforms });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InstancesExposeTheOriginalRoundParametersInLocalCoordinates(bool side)
    {
        float endZ = side ? -5 : 0;
        var record = Record(side, side ? 0x00030003 : 3, 2, endZ, rotated: true, centerX: 4);
        var first = new Frag(2, Vector3d.Zero, 1, side ? 64 : 32, 4, Rec: 1,
            Min: new(2, -2, endZ), MaxX: 6, MaxY: 2);
        var second = first with { T = new(10, 20, 30), SharesGeometryOf = 0 };
        using var file = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, SyntheticFragments.Build(first, second),
            [record], [record.Length]));
        var meshes = NwcDocument.Open(file).Meshes;

        Assert.Equal(2, meshes.Count);
        var geometry = Assert.IsType<NwcRoundGeometry>(meshes[0].RoundGeometry);
        Assert.Same(geometry, meshes[1].RoundGeometry);
        Assert.Equal(!side, geometry.IsDisk);
        Assert.Equal(new Vector3d(4, 0, 0), geometry.Start);
        Assert.Equal(new Vector3d(4, 0, endZ), geometry.End);
        Assert.Equal(new Vector3d(0.6f, 0.8f, 0), geometry.U);
        Assert.Equal(new Vector3d(-0.8f, 0.6f, 0), geometry.V);
        Assert.Equal(2, geometry.Radius);
    }

    [Theory]
    [InlineData(1, 8)]
    [InlineData(2, 16)]
    [InlineData(3, 32)]
    [InlineData(4, 32)]
    [InlineData(5, 64)]
    [InlineData(6, 128)]
    [InlineData(7, 256)]
    public void SubdivisionCodeSetsTheSegmentCount(int code, int segments)
    {
        var disk = Open(Record(false, code, 1), segments, new BoundingBox3d(new(-1, -1, 0), new(1, 1, 0)));
        Assert.Equal(segments, disk.TriangleCount);
        Assert.Equal(segments + 1, disk.Vertices.Count);

        var record = Record(true, code << 16 | code, 1, endZ: 1);
        var box = new BoundingBox3d(new(-1, -1, 0), new(1, 1, 1));
        var side = Open(record, 2 * segments, box);
        Assert.Equal(2 * segments, side.TriangleCount);
        Assert.Equal(2 * segments, side.Vertices.Count);
        Assert.Contains($"primitive count {2 * segments + 2} differs from the record's {2 * segments}",
            Assert.Throws<InvalidDataException>(() => Open(record, 2 * segments + 2, box)).Message);

        var point = new BoundingBox3d(Vector3d.Zero, Vector3d.Zero);
        Assert.Empty(Open(Record(true, code << 16 | code, 1), 2 * segments, point).Indices);
    }

    [Theory]
    [InlineData(false, 8)]
    [InlineData(false, -1)]
    [InlineData(false, 0x00030003)]
    [InlineData(true, 3)]
    [InlineData(true, 0x00020003)]
    [InlineData(true, 0x00080008)]
    public void OtherSubdivisionFlagsAreRejected(bool side, int flags)
    {
        var error = Assert.Throws<InvalidDataException>(() => GeometryRecordParser.Parse(Record(side, flags, 1, endZ: side ? 1 : 0), 8));
        Assert.Equal($"unsupported parametric geometry flags {flags:X8} at +8", error.Message);
    }

    [Theory]
    [InlineData(false, 32)]
    [InlineData(true, 64)]
    public void StreamingWithoutNormalsKeepsDiskAndCylinderGeometry(bool side, int triangles)
    {
        float endZ = side ? 2 : 0;
        var record = Record(side, side ? 0x00030003 : 3, 1, endZ);
        var fragment = new Frag(2, Vector3d.Zero, 1, triangles, 4, Rec: 1, Min: new(-1, -1, 0), MaxZ: endZ);
        using var file = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, SyntheticFragments.Build(fragment),
            [record], [record.Length]));
        var placements = new List<NwcMesh>();
        NwcDocument.Open(file, new()
        {
            RetainPlacementNormals = false,
            OnMeshPlacement = (_, mesh, _) => placements.Add(mesh),
        });

        var mesh = Assert.Single(placements);
        Assert.Null(mesh.Normals);
        Assert.Equal(triangles, mesh.TriangleCount);
        Assert.Equal(!side, Assert.IsType<NwcRoundGeometry>(mesh.RoundGeometry).IsDisk);
    }

    // Code 1 with an all-zero basis and radius stores four primitives, like code 0.
    [Fact]
    public void EmptyDiskWithCodeOneIsAnAnchor()
    {
        byte[] Empty(int code, float basis) => new LcGraphWriter().Int(100).Int(104).Int(code).Float(3).Float(0).Float(0)
            .Float(basis).Float(0).Float(0).Float(0).Float(0).Float(0).Float(0).ToArray();
        var point = new BoundingBox3d(new(3, 0, 0), new(3, 0, 0));

        var mesh = Open(Empty(1, 0), 4, point);

        Assert.NotNull(mesh.Node);
        Assert.Null(mesh.RoundGeometry);
        Assert.Empty(mesh.Indices);
        Assert.Contains("primitive count", Assert.Throws<InvalidDataException>(() => Open(Empty(1, 0), 8, point)).Message);
        Assert.Contains("radius is not positive", Assert.Throws<InvalidDataException>(() => Open(Empty(1, 1), 4, point)).Message);
        Assert.Contains("radius is not positive", Assert.Throws<InvalidDataException>(() => Open(Empty(2, 0), 4, point)).Message);
    }

    // The ends are shifted by 2^-10 over a length of 64, so a section of radius 2 across the axis extends 2^-15 past each end,
    // or up to sqrt(2) times that for its square. The stored basis is still exactly perpendicular to Z.
    [Theory]
    [InlineData(0.0009765625f, 1, true)]
    [InlineData(0.0009765625f, 1.4, true)]
    [InlineData(0.0009765625f, 2, false)]
    [InlineData(0, 1, false)]
    public void CylinderBoundsCanFollowTheAxisOfItsCenters(float shift, double extents, bool accepted)
    {
        var side = Record(true, 0x00040004, 2, endZ: 64, endShift: shift);
        var box = new BoundingBox3d(new(-2, -2, -extents / 32768), new(2 + shift, 2, 64));
        if (accepted)
        {
            Assert.Equal(64, Open(side, 64, box).TriangleCount);
        }
        else
        {
            Assert.Contains("bounding box", Assert.Throws<InvalidDataException>(() => Open(side, 64, box)).Message);
        }
    }

    // The same cylinder along each axis, with its end shifted along either of the other two.
    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 0)]
    [InlineData(1, 2)]
    [InlineData(2, 0)]
    [InlineData(2, 1)]
    public void CylinderBoundsFollowTheCentersAlongEveryAxis(int axis, int shifted)
    {
        const float shift = 0.0009765625f;
        const double extent = 1.0 / 32768;
        int u = (axis + 1) % 3, v = (axis + 2) % 3;
        var w = new LcGraphWriter().Int(100).Int(105).Int(0x00040004).Float(0).Float(0).Float(0);
        for (int i = 0; i < 3; i++) w.Float(i == axis ? 64 : i == shifted ? shift : 0);
        for (int i = 0; i < 3; i++) w.Float(i == u ? 1 : 0);
        for (int i = 0; i < 3; i++) w.Float(i == v ? 1 : 0);
        byte[] record = w.Float(2).ToArray();
        BoundingBox3d Box(double past)
        {
            double Min(int i) => i == axis ? -past : -2;
            double Max(int i) => i == axis ? 64 : i == shifted ? 2 + shift : 2;
            return new(new(Min(0), Min(1), Min(2)), new(Max(0), Max(1), Max(2)));
        }

        Assert.Equal(64, Open(record, 64, Box(extent)).TriangleCount);
        Assert.Contains("bounding box", Assert.Throws<InvalidDataException>(() => Open(record, 64, Box(2 * extent))).Message);
    }
    [Fact]
    public void CoincidentCylinderEndsKeepTheOwnerAndRoundParametersWithoutTriangles()
    {
        var side = Record(true, 0x00030003, 2, centerX: 3);
        var center = new Vector3d(3, 0, 0);
        var point = new BoundingBox3d(center, center);
        var mesh = Open(side, 64, point);

        Assert.NotNull(mesh.Node);
        Assert.Empty(mesh.Vertices);
        Assert.Empty(mesh.Indices);
        Assert.Equal(point, mesh.BoundingBox);
        Assert.Equal(point, mesh.GetWorldBoundingBox());
        var source = Assert.IsType<NwcRoundGeometry>(mesh.RoundGeometry);
        Assert.False(source.IsDisk);
        Assert.Equal(center, source.Start);
        Assert.Equal(center, source.End);
        Assert.Equal(2, source.Radius);
        Assert.Contains("primitive count", Assert.Throws<InvalidDataException>(() => Open(side, 0, point)).Message);
        var wrongBox = new BoundingBox3d(new(1, -2, 0), new(5, 2, 0));
        Assert.Contains("bounding box", Assert.Throws<InvalidDataException>(() => Open(side, 64, wrongBox)).Message);
    }

    [Fact]
    public void ShortCylinderStillHasASide()
    {
        const float height = 1e-12f;
        var side = Record(true, 0x00030003, 1, endZ: height);
        var box = new BoundingBox3d(new(-1, -1, 0), new(1, 1, height));
        Assert.Equal(64, Open(side, 64, box).TriangleCount);
    }

    [Fact]
    public void TrianglesHaveNoRoundParameters()
    {
        var mesh = Open(FormatVectors.R1, 2, new BoundingBox3d(Vector3d.Zero, new(1, 1, 0)));
        Assert.Null(mesh.RoundGeometry);
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 8)]
    public void ZeroLayoutRetainsTheOwnerAndChecksTheStoredCount(bool side, int count)
    {
        var record = Record(side, 0, 0);
        var box = new BoundingBox3d(Vector3d.Zero, Vector3d.Zero);
        var mesh = Open(record, count, box);
        Assert.Null(mesh.RoundGeometry);
        Assert.NotNull(mesh.Node);
        Assert.Empty(mesh.Vertices);
        Assert.Empty(mesh.Indices);
        Assert.Equal(box, mesh.BoundingBox);
        Assert.Contains("primitive count", Assert.Throws<InvalidDataException>(() => Open(record, 0, box)).Message);
    }

    [Theory]
    [InlineData(false, 4, false)]
    [InlineData(false, 4, true)]
    [InlineData(true, 8, false)]
    [InlineData(true, 8, true)]
    public void ZeroLayoutPlacesTheAnchorInWorldSpace(bool side, int count, bool transforms)
    {
        var local = new Vector3d(3, 0, 0);
        var translation = new Vector3d(2, -5, 7);
        var record = Record(side, 0, 0, centerX: (float)local.X);
        var document = OpenDocument(record, count, new(local, local), transforms, translation);
        var mesh = Assert.Single(document.Meshes);
        var anchor = transforms ? local + translation : local;
        var expected = new BoundingBox3d(anchor, anchor);
        Assert.Empty(mesh.GetWorldVertices());
        Assert.Equal(0, mesh.TriangleCount);
        Assert.Equal(expected, mesh.GetWorldBoundingBox());
        Assert.Equal(expected, document.BoundingBox);
        Assert.Same(mesh, Assert.Single(document.SpatialIndex.QueryBox(expected)));
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 8)]
    public void ZeroLayoutDoesNotProduceClashes(bool side, int count)
    {
        var point = new BoundingBox3d(Vector3d.Zero, Vector3d.Zero);
        var anchor = OpenDocument(Record(side, 0, 0), count, point, true, new(3, 3, 0));
        var triangle = new NwcMesh { Id = 100, Vertices = [new(0, 0, 0), new(4, 0, 0), new(0, 4, 0)], Indices = [0, 1, 2] };
        var document = NwcDocument.Create(meshes: [anchor.Meshes[0], triangle]);
        var triangleModel = NwcDocument.Create(fileInfo: new NwcFileInfo { SourcePath = "triangle.nwc" }, meshes: [triangle]);
        var anchorModel = NwcDocument.Create(fileInfo: new NwcFileInfo { SourcePath = "anchor.nwc" }, meshes: anchor.Meshes);
        var assembly = NwcAssembly.Create("Federation", triangleModel, anchorModel);

        // The point lies inside the triangle's box, outside the triangle itself.
        Assert.Empty(assembly.FindClashes());
        Assert.Empty(NwcAssembly.Create("Reverse", anchorModel, triangleModel).FindClashes());
        foreach (var type in new[] { NwcClashTestType.Hard, NwcClashTestType.Conservative, NwcClashTestType.Clearance })
        {
            Assert.Empty(document.RunClashDetection(new NwcClashTest("Single", type, 0)).Results);
            Assert.Empty(NwcClashDetector.Run(assembly, new NwcClashTest("Federated", type, 0)).Results);
            var matrix = NwcClashMatrix.CreateFromAssembly(assembly, defaultTolerance: 0);
            var cell = Assert.Single(matrix.Cells);
            cell.TestType = type;
            matrix.Run(assembly);
            Assert.Equal(0, cell.ClashCount);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ZeroLayoutsDoNotProvideDuplicateGeometry(bool useMatrix)
    {
        var point = new BoundingBox3d(Vector3d.Zero, Vector3d.Zero);
        var disk = Open(Record(false, 0, 0), 4, point);
        var side = Open(Record(true, 0, 0), 8, point);
        var assembly = NwcAssembly.Create("Federation",
            NwcDocument.Create(fileInfo: new NwcFileInfo { SourcePath = "disk.nwc" }, meshes: [disk]),
            NwcDocument.Create(fileInfo: new NwcFileInfo { SourcePath = "side.nwc" }, meshes: [side]));

        if (useMatrix)
        {
            var matrix = NwcClashMatrix.CreateFromAssembly(assembly);
            var cell = Assert.Single(matrix.Cells);
            cell.TestType = NwcClashTestType.Duplicates;
            matrix.Run(assembly);
            Assert.Equal(0, cell.ClashCount);
        }
        else
        {
            var test = new NwcClashTest("Duplicates", NwcClashTestType.Duplicates);
            NwcClashDetector.Run(assembly, test);
            Assert.Empty(test.Results);
        }
    }

    [Theory]
    [InlineData(false, 1, 0)]
    [InlineData(true, 0, 1)]
    public void ZeroLayoutRequiresZeroRadiusAndCoincidentCenters(bool side, float radius, float endZ)
    {
        Assert.Throws<InvalidDataException>(() => GeometryRecordParser.Parse(Record(side, 0, radius, endZ), 8));
    }

    [Fact]
    public void RotatedDiskRejectsAnotherDisksBoxEvenWhenItEnclosesTheCircle()
    {
        var disk = Record(false, 3, 1, rotated: true);
        var projected = new BoundingBox3d(new(-1.4f, -1.4f, 0), new(1.4f, 1.4f, 0));
        var mesh = Open(disk, 32, projected, transforms: false);
        Assert.Equal(32, mesh.TriangleCount);
        double radius = Math.Sqrt((double)0.6f * 0.6f + (double)0.8f * 0.8f);
        Assert.Equal(new BoundingBox3d(new(-radius, -radius, 0), new(radius, radius, 0)), mesh.GetWorldBoundingBox());
        var tight = new BoundingBox3d(new(-1, -1, 0), new(1, 1, 0));
        Assert.Equal(32, Open(disk, 32, tight).TriangleCount);
        var other = new BoundingBox3d(new(-1.2f, -1.2f, 0), new(1.2f, 1.2f, 0));
        Assert.Contains("bounding box", Assert.Throws<InvalidDataException>(() => Open(disk, 32, other)).Message);
    }

    [Fact]
    public void DiskAcceptsRoundedBoundsForNearOrthogonalFrame()
    {
        var disk = Record(false, 3, 1, tilt: 1e-9f);
        var box = new BoundingBox3d(new(-1, -1, -0.9999e-9f), new(1, 1, 0.9999e-9f));
        Assert.Equal(32, Open(disk, 32, box).TriangleCount);
    }

    [Theory]
    [InlineData(0.8f, 0.9f)]
    [InlineData(-0.9f, -0.8f)]
    public void DiskRejectsBoundsDisplacedOffItsShallowAxis(float minZ, float maxZ)
    {
        const float radius = 1_000_000;
        var disk = Record(false, 3, radius, tilt: 1e-9f);
        var valid = new BoundingBox3d(new(-radius, -radius, -0.001f), new(radius, radius, 0.001f));
        Assert.Equal(32, Open(disk, 32, valid).TriangleCount);

        var displaced = new BoundingBox3d(new(-radius, -radius, minZ), new(radius, radius, maxZ));
        Assert.Contains("bounding box", Assert.Throws<InvalidDataException>(() => Open(disk, 32, displaced)).Message);
    }

    [Fact]
    public void DiskAcceptsRoundedEndpointNearZero()
    {
        // The float32 frame gives a projected radius just above one before rounding.
        var disk = Record(false, 3, 1, rotated: true, centerX: 1);
        var box = new BoundingBox3d(new(0, -1, 0), new(2, 1, 0));
        Assert.Equal(32, Open(disk, 32, box).TriangleCount);
    }

    [Fact]
    public void DiskRejectsInvertedBoundsEvenWithinRoundingTolerance()
    {
        var box = new BoundingBox3d(new(-1, -1, float.Epsilon), new(1, 1, 0));
        Assert.Contains("bounding box", Assert.Throws<InvalidDataException>(() => Open(Record(false, 3, 1), 32, box)).Message);
    }

    [Theory]
    [InlineData(0.125f)]
    [InlineData(1024f)]
    public void CylinderAllowsOnlyRadiusScaledRoundoffNearAnAxialEnd(float radius)
    {
        var side = Record(true, 0x00030003, radius, endZ: -3, tilt: 5e-14f);
        var min = new Vector3d(-radius, -radius, -3);
        var rounded = new BoundingBox3d(min, new(radius, radius, radius * 1.5e-13f));
        Assert.Equal(64, Open(side, 64, rounded).TriangleCount);

        var displaced = new BoundingBox3d(min, new(radius, radius, radius * 1e-12f));
        Assert.Contains("bounding box", Assert.Throws<InvalidDataException>(() => Open(side, 64, displaced)).Message);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(1, 2)]
    public void CylinderRejectsBoundsBeyondItsSectionOrEnds(float halfWidth, float top)
    {
        var side = Record(true, 0x00030003, 1, endZ: 1);
        var box = new BoundingBox3d(new(-halfWidth, -1, 0), new(halfWidth, 1, top));
        Assert.Contains("bounding box", Assert.Throws<InvalidDataException>(() => Open(side, 64, box)).Message);
    }

    [Theory]
    [InlineData(1_000_000_000f)]
    [InlineData(-1_000_000_000f)]
    public void CylinderChecksRoundingAtEachEnd(float endZ)
    {
        var side = Record(true, 0x00030003, 1, endZ: endZ);
        var valid = new BoundingBox3d(new(-1, -1, endZ < 0 ? float.BitDecrement(endZ) : 0),
            new(1, 1, endZ > 0 ? float.BitIncrement(endZ) : 0));
        Assert.Equal(64, Open(side, 64, valid).TriangleCount);
        var invalid = new BoundingBox3d(new(-1, -1, endZ < 0 ? endZ : -500),
            new(1, 1, endZ > 0 ? endZ : 500));
        Assert.Contains("bounding box", Assert.Throws<InvalidDataException>(() => Open(side, 64, invalid)).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalBoundsRetainTheStoredBoxAndEncloseRoundedVertices(bool transforms)
    {
        var side = Record(true, 0x00030003, 1, endZ: 1);
        float rounded = float.BitDecrement(1);
        var box = new BoundingBox3d(new(-rounded, -1.25f, 0), new(rounded, 1.25f, 1));
        var mesh = Open(side, 64, box, transforms);
        var bounds = mesh.BoundingBox!.Value;
        Assert.True(bounds.Contains(box.Min) && bounds.Contains(box.Max));
        Assert.All(mesh.Vertices, vertex => Assert.True(bounds.Contains(vertex)));
        if (transforms) Assert.Equal(bounds, mesh.Transform!.BoundingBox);
        var surface = new BoundingBox3d(new(-1, -1, 0), new(1, 1, 1));
        // The identity pose preserves each sampled vertex. Without a pose the reader uses the analytic box.
        var expected = transforms
            ? mesh.Vertices.Aggregate(BoundingBox3d.Empty, static (box, vertex) => box.Union(vertex))
            : surface;
        Assert.Equal(expected, mesh.GetWorldBoundingBox());
        mesh.Transform = null;
        Assert.Equal(surface, mesh.GetWorldBoundingBox());
    }
}
