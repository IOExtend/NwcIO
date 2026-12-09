using NwcIO.Internal.Parsing;
using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public class ParametricFragmentTests
{
    private static byte[] Record(bool side, int flags, float radius, float endZ = 0, bool rotated = false)
    {
        var w = new LcGraphWriter().Int(100).Int(side ? 105 : 104).Int(flags).Float(0).Float(0).Float(0);
        if (side) w.Float(0).Float(0).Float(endZ);
        float u = rotated ? 0.6f : 1, v = rotated ? 0.8f : 0;
        return w.Float(u).Float(v).Float(0).Float(-v).Float(u).Float(0).Float(radius).ToArray();
    }

    private static NwcMesh Open(byte[] record, int count, BoundingBox3d box, bool transforms = true)
    {
        var fragment = new Frag(2, Vector3d.Zero, 1, count, 4, Rec: 1, Min: box.Min,
            MaxX: (float)box.Max.X, MaxY: (float)box.Max.Y, MaxZ: (float)box.Max.Z);
        using var file = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, SyntheticFragments.Build(fragment),
            [record], [record.Length]));
        return Assert.Single(NwcDocument.Open(file, new NwcReaderOptions { ReadTransforms = transforms }).Meshes);
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 8)]
    public void ZeroLayoutRetainsTheOwnerAndChecksTheStoredCount(bool side, int count)
    {
        var record = Record(side, 0, 0);
        var box = new BoundingBox3d(Vector3d.Zero, Vector3d.Zero);
        var mesh = Open(record, count, box);
        Assert.NotNull(mesh.Node);
        Assert.Empty(mesh.Vertices);
        Assert.Empty(mesh.Indices);
        Assert.Equal(box, mesh.BoundingBox);
        Assert.Contains("primitive count", Assert.Throws<InvalidDataException>(() => Open(record, 0, box)).Message);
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
        Assert.Equal(32, Open(disk, 32, projected).TriangleCount);
        var tight = new BoundingBox3d(new(-1, -1, 0), new(1, 1, 0));
        Assert.Equal(32, Open(disk, 32, tight).TriangleCount);
        var other = new BoundingBox3d(new(-1.2f, -1.2f, 0), new(1.2f, 1.2f, 0));
        Assert.Contains("bounding box", Assert.Throws<InvalidDataException>(() => Open(disk, 32, other)).Message);
    }

    [Fact]
    public void DiskRejectsInvertedBoundsEvenWithinRoundingTolerance()
    {
        var box = new BoundingBox3d(new(-1, -1, float.Epsilon), new(1, 1, 0));
        Assert.Contains("bounding box", Assert.Throws<InvalidDataException>(() => Open(Record(false, 3, 1), 32, box)).Message);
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
    }
}
