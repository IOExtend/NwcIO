using System.Buffers.Binary;
using System.Numerics;
using NwcIO.Internal.Container;
using NwcIO.Internal.Parsing;
using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

/// <summary>Raw (uncompressed) geometry records and quantised positions (docs/format-notes.md §2.6), built byte by byte.</summary>
public class RawGeometryRecordTests
{
    private static readonly Vector3d[] Quad = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0), new(1, 1, 0)];

    [Fact]
    public void ParseRaw_TriangleQuadWithAllSlots_DecodesEveryArray()
    {
        var g = Raw(RawQuad(version: 448), 448);

        Assert.False(g.IsLines);
        Assert.Equal(Quad, g.Vertices);
        Assert.Equal([0, 1, 2, 2, 1, 3], g.Indices);
        Assert.Equal(2, g.PrimitiveCount);
        Assert.All(g.Normals!, n => Assert.Equal(new Vector3d(0, 0, 1), n));
        Assert.Equal([new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 1), new Vector2(1, 1)], g.TexCoords!);
        Assert.Equal(new BoundingBox3d(new(0, 0, 0), new(1, 1, 0)), g.Bounds);
        // Triangle colours are read for length and dropped, as in the packed layout.
        Assert.Null(g.LineColors);
    }

    [Fact]
    public void ParseRaw_NullVersion_ReadsSixteenBitArrays()
        => Assert.Equal([0, 1, 2, 2, 1, 3], GeometryRecordParser.Parse(RawQuad(version: 448), 16, layout: GeometryLayout.Raw).Indices);

    [Theory]
    [InlineData(448)]
    [InlineData(75)]
    [InlineData(74)]
    [InlineData(20)]
    public void ParseRaw_ExplicitCorners_UseTheVersionWidth(int version)
    {
        var g = Raw(RawExplicitCorners(version), version);

        // Strip (1, 3, 0, 2): triangle 0 is (1, 3, 0), triangle 1 swaps its first two corners: (0, 3, 2).
        Assert.Equal([1, 3, 0, 0, 3, 2], g.Indices);
    }

    [Fact]
    public void ParseRaw_BeforeVersion20_HasNoCornerField()
    {
        var b = RawHead(94, Quad);
        b.I32(0);
        Normals100(b, 102, Quad.Length);
        b.I32(0);
        b.I32(1).Plain(19, 4);
        Assert.Equal([0, 1, 2, 2, 1, 3], Raw(b.ToRecord(), 19).Indices);
    }

    [Fact]
    public void ParseRaw_OddNormalBytes_ArePaddedToFour()
    {
        Vector3d[] triangle = [new(0, 0, 0), new(2, 0, 0), new(0, 2, 0)];
        var b = RawHead(94, triangle);
        b.I32(0);
        b.I32(102).I32(100).I32(3);
        foreach (var (x, y, z) in new (short, short, short)[] { (0, 0, 32767), (0, 0, -32767), (3, 4, 0) })
        {
            b.I16(x).I16(y).I16(z);
        }

        b.Zeros(2);
        b.I32(0);
        b.I32(1).Plain(448, 3);
        b.I32(0);
        var g = Raw(b.ToRecord(), 448);

        Assert.Equal([0, 1, 2], g.Indices);
        Assert.Equal(new Vector3d(0, 0, 1), g.Normals![0]);
        Assert.Equal(new Vector3d(0, 0, -1), g.Normals[1]);
        Assert.Equal(0.6, g.Normals[2].X, 12);
        Assert.Equal(0.8, g.Normals[2].Y, 12);
    }

    [Fact]
    public void ParseRaw_LinesWithFloatNormalsAndColours_KeepVertexColours()
    {
        Vector3d[] points = [new(0, 0, 0), new(1, 0, 0), new(1, 1, 0)];
        var b = RawHead(95, points);
        b.I32(0);
        b.I32(102).I32(59).I32(3);
        for (int i = 0; i < 3; i++)
        {
            b.F32(0).F32(0).F32(2);
        }

        b.I32(103).I32(58).I32(0).I32(3);
        b.U8(0xFF).U8(0x00).U8(0x00).U8(0xFF);              // red
        b.U8(0x00).U8(0xFF).U8(0x00).U8(0xFF);              // green
        b.U8(0x00).U8(0x00).U8(0xFF).U8(0x80);              // half-transparent blue
        b.I32(1).Plain(448, 3);
        var g = Raw(b.ToRecord(), 448);

        Assert.True(g.IsLines);
        Assert.Equal([0, 1, 1, 2], g.LineIndices);
        Assert.All(g.Normals!, n => Assert.Equal(new Vector3d(0, 0, 1), n));
        Assert.Equal([new RgbaColor(1, 0, 0, 1), new RgbaColor(0, 1, 0, 1), new RgbaColor(0, 0, 1, 0x80 / 255f)], g.LineColors!);
        Assert.Equal(2, g.PrimitiveCount);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void Open_OmittingRawNormalsStillRejectsANonFiniteComponent(float invalid)
    {
        // A valid raw record first makes the reader report the raw error rather than a packed-layout error.
        byte[] first = RawQuad(version: 448);
        var b = RawHead(94, Quad).I32(0).I32(102).I32(59).I32(Quad.Length);
        for (int i = 0; i < Quad.Length; i++)
        {
            b.F32(0).F32(0).F32(i == Quad.Length - 1 ? invalid : 1);
        }

        byte[] second = b.I32(0).I32(1).Plain(448, 4).I32(0).ToRecord();
        var fragment = new Frag(2, Vector3d.Zero, 1, 2, 4, Rec: 1);
        byte[] fragments = SyntheticFragments.Build(fragment, fragment with { Rec = 2 });
        using var file = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, fragments,
            [[.. first, .. second]], [first.Length, second.Length]));
        var error = Assert.Throws<InvalidDataException>(() => NwcDocument.Open(file, new()
        {
            RetainPlacementNormals = false,
            OnMeshPlacement = (_, _, _) => Assert.Fail("Invalid geometry store was emitted"),
        }));
        Assert.Contains("normal is not finite", error.Message);
    }

    [Theory]
    [InlineData(448, true)]
    [InlineData(13, false)]
    public void ParseRaw_Points_ReadTheFlagFromVersion14(int version, bool flag)
    {
        Vector3d[] points = [new(5, 6, 7), new(-1, -2, -3)];
        var b = RawHead(96, points);
        b.I32(0).I32(0).I32(0);
        if (flag)
        {
            b.I32(1);
        }

        var g = Raw(b.ToRecord(), version);
        Assert.True(g.IsPoints);
        Assert.Equal(points, g.Vertices);
        Assert.Equal(2, g.PrimitiveCount);
    }

    [Theory]
    [InlineData("uvCount", "UV count is not the vertex count")]
    [InlineData("normalClass", "normal class is not 100 or 59")]
    [InlineData("normalCount", "normal count is not the vertex count")]
    [InlineData("cornerOutside", "corner index is outside the vertex array")]
    [InlineData("cornerSum", "primitive lengths do not sum to the corner count")]
    [InlineData("shortStrip", "primitive length is too short")]
    [InlineData("noStrips", "primitive count is not positive")]
    [InlineData("noNormals", "slot set does not match the class")]
    [InlineData("stripPad", "pad byte is not zero")]
    [InlineData("tail", "record does not end at its TOC length")]
    [InlineData("vertexCount", "vertex count is not positive")]
    [InlineData("positions", "positions pass the end")]
    public void ParseRaw_GrammarViolation_Throws(string defect, string rule)
    {
        var b = new RecordBytes().I32(100).I32(94).I32(101).I32(60);
        if (defect == "vertexCount")
        {
            b.I32(0);
        }
        else if (defect == "positions")
        {
            b.I32(1000);
        }
        else
        {
            b.I32(Quad.Length);
        }

        foreach (var p in Quad)
        {
            b.F32((float)p.X).F32((float)p.Y).F32((float)p.Z);
        }

        b.I32(102).I32(61).I32(defect == "uvCount" ? 3 : 4);
        for (int i = 0; i < 8; i++)
        {
            b.F32(0);
        }

        if (defect == "noNormals")
        {
            b.I32(0);
        }
        else
        {
            b.I32(103).I32(defect == "normalClass" ? 101 : 100).I32(defect == "normalCount" ? 5 : 4);
            for (int i = 0; i < 4; i++)
            {
                b.I16(0).I16(0).I16(32767);
            }
        }

        b.I32(0);
        b.I32(defect == "noStrips" ? 0 : 1).U16((ushort)(defect == "shortStrip" ? 2 : 4)).U8(0).U8(defect == "stripPad" ? (byte)1 : (byte)0);
        if (defect == "cornerOutside")
        {
            b.I32(4).Plain(448, 0, 1, 2, 4);
        }
        else if (defect == "cornerSum")
        {
            b.I32(6).Plain(448, 0, 1, 2, 3, 3, 0);              // six corners for one strip of four
        }
        else
        {
            b.I32(0);
        }

        byte[] record = b.ToRecord();
        if (defect == "tail")
        {
            record = [.. record, 0, 0, 0, 0, 0, 0, 0, 0];
        }

        var ex = Assert.Throws<InvalidDataException>(() => Raw(record, 448));
        Assert.StartsWith(rule + " at +", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseRaw_EveryTruncation_ThrowsInvalidData()
    {
        byte[] record = RawQuad(version: 448);
        for (int length = 0; length < record.Length - 7; length++)
        {
            int cut = length;
            Assert.Throws<InvalidDataException>(() => Raw(record[..cut], 448));
        }
    }

    [Fact]
    public void ParseRaw_PackedRecord_IsRejected() =>
        Assert.Throws<InvalidDataException>(() => Raw(FormatVectors.R1, 448));

    [Fact]
    public void ParsePacked_RawRecord_IsRejected() =>
        Assert.Throws<InvalidDataException>(() => GeometryRecordParser.Parse(RawQuad(version: 448), 16));

    // R1 with its float positions replaced by 52 bytes of quantised positions over the same four points.
    [Fact]
    public void ParseQuantised_TriangleRecord_DecodesLikeFloatPositions()
    {
        var b = new RecordBytes();
        b.Raw(FormatVectors.R1[..16]).I32(-4);
        b.F32(1 / 1024f).F32(0).F32(0).F32(0).F32(1).F32(1).F32(0);
        b.U8(11).U8(11).U8(4).U8(0);
        b.I32(4);
        b.Raw(Pack([(0, 11), (0, 11), (0, 4), (1024, 11), (0, 11), (0, 4), (0, 11), (1024, 11), (0, 4), (1024, 11), (1024, 11), (0, 4)]));
        b.Raw(FormatVectors.R1[72..]);
        byte[] record = [.. b.Data];
        Assert.Equal(FormatVectors.R1.Length, record.Length);

        var g = GeometryRecordParser.Parse(record, 16);
        var reference = GeometryRecordParser.Parse(FormatVectors.R1, 16);
        Assert.Equal(reference.Vertices, g.Vertices);
        Assert.Equal(reference.Indices, g.Indices);
        Assert.Equal(reference.Normals, g.Normals);
        Assert.Equal(reference.Bounds, g.Bounds);
    }

    [Fact]
    public void ParseQuantised_Widths0To21_DecodeMinimumPlusSteps()
    {
        // Precision 2^-10: x spans 1 in 1024 steps (11 bits), y spans 8 in 8192 steps (21 bits), z is constant (0 bits).
        var g = QuantisedPoints(1 / 1024f, [1, -2, 0.5f, 2, 6, 0.5f], [11, 21, 0],
            [[0, 0, 0], [512, 4096, 0], [1024, 8191, 0]]);
        Assert.Equal([new Vector3d(1, -2, 0.5), new(1.5, 2, 0.5), new(2, 5.9990234375, 0.5)], g.Vertices);
        Assert.Equal(new BoundingBox3d(new(1, -2, 0.5), new(2, 5.9990234375, 0.5)), g.Bounds);
    }

    [Fact]
    public void ParseQuantised_OneBitWidth_TakesTheMinimumOrTheMaximum()
    {
        var g = QuantisedPoints(0.25f, [0, 0, 0, 3, 5, 7], [1, 1, 1], [[0, 1, 0], [1, 0, 1]]);
        Assert.Equal([new Vector3d(0, 5, 0), new(3, 0, 7)], g.Vertices);
    }

    [Fact]
    public void ParseQuantised_UnevenRange_UsesTheWholeStepCount()
    {
        // 1 / 0.3 has 3 whole steps, so a code of 3 lands on the maximum and a code of 1 on a third of the range.
        var g = QuantisedPoints(0.3f, [10, 0, 0, 11, 0, 0], [2, 0, 0], [[1, 0, 0], [3, 0, 0]]);
        float step = 1f / 3f;
        Assert.Equal(10 + step, g.Vertices[0].X, 6);
        Assert.Equal(11, g.Vertices[1].X, 5);
        Assert.InRange(Math.Abs(g.Vertices[0].X - (10 + 1.0 / 3)), 0, step / 2);
    }

    [Fact]
    public void ParseQuantised_RejectsACodeBeyondTheLastStep()
    {
        float[] range = [0, 0, 0, 1, 0, 0];
        int[] widths = [2, 0, 0];
        var endpoint = QuantisedPoints(0.4f, range, widths, [[0, 0, 0], [2, 0, 0]]);
        Assert.Equal(1, endpoint.Vertices[1].X);

        var error = Assert.Throws<InvalidDataException>(
            () => QuantisedPoints(0.4f, range, widths, [[0, 0, 0], [3, 0, 0]]));
        Assert.Contains("quantised position code exceeds the range", error.Message);
    }

    [Fact]
    public void ParseQuantised_RejectsAStepCountOfTwoToThePowerOf32()
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            QuantisedPoints(MathF.ScaleB(1, -32), [0, 0, 0, 1, 0, 0], [32, 0, 0], [[0, 0, 0]]));
        Assert.Contains("position precision gives no step count for its range", error.Message);
    }

    [Fact]
    public void ParseQuantised_TwentyOneBitCodes_StayWithinHalfAStep()
    {
        // Power-of-two precision and extents: 65536, 1638400 and 2048 steps, each exact in single precision.
        const float precision = 1f / 16384;
        var random = new Random(7);
        int[][] codes = [.. Enumerable.Range(0, 64).Select(_ => new[] { random.Next(1 << 16), random.Next(1638400), random.Next(1 << 11) })];
        float[] range = [-50, 100, -0.0625f, -46, 200, 0.0625f];
        var g = QuantisedPoints(precision, range, [17, 21, 11], codes);
        for (int k = 0; k < codes.Length; k++)
        {
            var p = g.Vertices[k];
            double[] actual = [p.X, p.Y, p.Z];
            for (int axis = 0; axis < 3; axis++)
            {
                double extent = (double)range[axis + 3] - range[axis];
                double steps = Math.Truncate(extent / precision);
                Assert.InRange(Math.Abs(actual[axis] - (range[axis] + codes[k][axis] * extent / steps)), 0, 0.5 * extent / steps);
            }
        }
    }

    [Fact]
    public void ParseQuantised_FewerPointsThanVertices_MapsThroughTokens()
    {
        // Two stored points, four render vertices: tokens 01 (fresh 0, 1), 42 (copy back 2), 42 (copy back 2), then one pad byte.
        var g = QuantisedPoints(0.5f, [0, 0, 0, 1, 1, 1], [1, 1, 1], [[0, 0, 0], [1, 1, 1]], vertexCount: 4, tokens: [0x01, 0x42, 0x42, 0x00]);
        Assert.Equal([new Vector3d(0, 0, 0), new(1, 1, 1), new(0, 0, 0), new(1, 1, 1)], g.Vertices);
    }

    [Theory]
    [InlineData("precision", "position precision is not positive")]
    [InlineData("nanPrecision", "position precision is not finite")]
    [InlineData("range", "position range maximum is below its minimum")]
    [InlineData("width", "position bit width is above 32")]
    [InlineData("steps", "position precision gives no step count for its range")]
    [InlineData("countZero", "quantised position count is not in 1..p1")]
    [InlineData("countAbove", "quantised position count is not in 1..p1")]
    [InlineData("widthPad", "pad byte is not zero")]
    [InlineData("tailBits", "unused packed bit is set")]
    public void ParseQuantised_GrammarViolation_Throws(string defect, string rule)
    {
        float precision = defect switch { "precision" => 0, "nanPrecision" => float.NaN, "steps" => 4, _ => 0.25f };
        float[] range = defect == "range" ? [0, 0, 0, -1, 1, 1] : [0, 0, 0, 1, 1, 1];
        int[] widths = defect == "width" ? [33, 1, 1] : [2, 2, 2];
        var b = new RecordBytes().I32(100).I32(96).I32(101).I32(60).I32(-2).F32(precision);
        foreach (float value in range)
        {
            b.F32(value);
        }

        b.U8((byte)widths[0]).U8((byte)widths[1]).U8((byte)widths[2]).U8(defect == "widthPad" ? (byte)1 : (byte)0);
        b.I32(defect switch { "countZero" => 0, "countAbove" => 3, _ => 2 });
        b.I32(defect == "tailBits" ? 1 : 0);
        b.I32(0).I32(0).I32(0).I32(0);
        var ex = Assert.Throws<InvalidDataException>(() => GeometryRecordParser.Parse(b.ToRecord(), 16));
        Assert.StartsWith(rule + " at +", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseQuantised_EveryTruncation_ThrowsInvalidData()
    {
        byte[] record = QuantisedPointsRecord(0.5f, [0, 0, 0, 1, 1, 1], [1, 1, 1], [[0, 0, 0], [1, 1, 1]], 4, [0x01, 0x42, 0x42, 0x00]);
        GeometryRecordParser.Parse(record, 16);
        for (int length = 0; length < record.Length - 7; length++)
        {
            int cut = length;
            Assert.Throws<InvalidDataException>(() => GeometryRecordParser.Parse(record.AsSpan(0, cut), 16));
        }
    }

    [Fact]
    public void ParseQuantised_CompactEncoding_KeepsFloatPositions()
    {
        byte[] record = FormatVectors.Patched(FormatVectors.R1, 16, [0xFC, 0xFF, 0xFF, 0xFF]);
        var ex = Assert.Throws<InvalidDataException>(() => GeometryRecordParser.Parse(record, 16, compact: true));
        Assert.StartsWith("render vertex count is not positive at +16", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadSegment_RawStore_SelectsTheRawLayout()
    {
        byte[] first = RawQuad(version: 448);
        byte[] second = RawLine();
        var (records, compact) = await GeometrySegmentReader.ReadAsync([Chunk([.. first, .. second])],
            Toc([first.Length, second.Length]), default, formatVersion: 448);

        Assert.False(compact);
        Assert.Equal([2, 1], records.Select(r => r.PrimitiveCount));
        Assert.Equal(Quad, records[0].Vertices);
        Assert.True(records[1].IsLines);
    }

    [Fact]
    public async Task ReadSegment_OldRawStore_UsesThirtyTwoBitArrays()
    {
        byte[] record = RawExplicitCorners(version: 70);
        var (records, _) = await GeometrySegmentReader.ReadAsync([Chunk(record)], Toc([record.Length]), default, formatVersion: 70);
        Assert.Equal([1, 3, 0, 0, 3, 2], records[0].Indices);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await GeometrySegmentReader.ReadAsync([Chunk(record)], Toc([record.Length]), default, formatVersion: 448));
    }

    [Fact]
    public async Task ReadSegment_PackedAndRawRecordsMixed_Throws()
    {
        byte[] raw = RawQuad(version: 448);
        var ex = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await GeometrySegmentReader.ReadAsync([Chunk([.. FormatVectors.R1, .. raw])], Toc([FormatVectors.R1.Length, raw.Length]),
                default, formatVersion: 448));
        Assert.StartsWith("LcOpNwdGeometry record ", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadSegment_PackedStore_StaysPacked()
    {
        byte[] block = [.. FormatVectors.R1, .. FormatVectors.R3];
        var (records, _) = await GeometrySegmentReader.ReadAsync([Chunk(block)], Toc([120, 120]), default, formatVersion: 448);
        Assert.Equal(GeometryRecordParser.Parse(FormatVectors.R1, 16).Indices, records[0].Indices);
        Assert.Equal(GeometryRecordParser.Parse(FormatVectors.R3, 16).LineColors, records[1].LineColors);
    }

    private static GeometryRecord Raw(byte[] record, int version) =>
        GeometryRecordParser.Parse(record, 16, layout: GeometryLayout.Raw, formatVersion: version);

    // [100][cls][101][60][n][n x f32 xyz]
    private static RecordBytes RawHead(int cls, Vector3d[] points)
    {
        var b = new RecordBytes().I32(100).I32(cls).I32(101).I32(60).I32(points.Length);
        foreach (var p in points)
        {
            b.F32((float)p.X).F32((float)p.Y).F32((float)p.Z);
        }

        return b;
    }

    // Normal slot of class 100 with one +Z entry per vertex.
    private static void Normals100(RecordBytes b, int id, int count)
    {
        b.I32(id).I32(100).I32(count);
        for (int i = 0; i < count; i++)
        {
            b.I16(0).I16(0).I16(32767);
        }

        b.Zeros((6 * count) % 4 == 0 ? 0 : 2);
    }

    // The quad with normals only, one strip of four and the explicit corners 1, 3, 0, 2.
    private static byte[] RawExplicitCorners(int version)
    {
        var b = RawHead(94, Quad);
        b.I32(0);                                           // no UV
        Normals100(b, 102, Quad.Length);
        b.I32(0);                                           // no colours
        b.I32(1).Plain(version, 4);                         // one strip of four corners
        b.I32(4).Plain(version, 1, 3, 0, 2);                // explicit corners
        return b.ToRecord();
    }

    // The quad with UVs, normals and colours, one strip of four and no explicit corners.
    private static byte[] RawQuad(int version)
    {
        var b = RawHead(94, Quad);
        b.I32(102).I32(61).I32(4);
        foreach (var p in Quad)
        {
            b.F32((float)p.X).F32((float)p.Y);
        }

        Normals100(b, 103, Quad.Length);
        b.I32(104).I32(58).I32(5634).I32(4);
        for (int i = 0; i < 4; i++)
        {
            b.U8(0x10).U8(0x20).U8(0x30).U8(0xFF);
        }

        b.I32(1).Plain(version, 4);
        b.I32(0);
        return b.ToRecord();
    }

    private static byte[] RawLine()
    {
        var b = RawHead(95, [new(0, 0, 0), new(0, 0, 1)]);
        b.I32(0).I32(0).I32(0);
        b.I32(1).Plain(448, 2);
        return b.ToRecord();
    }

    private static GeometryRecord QuantisedPoints(float precision, float[] range, int[] widths, int[][] codes,
        int? vertexCount = null, byte[]? tokens = null) =>
        GeometryRecordParser.Parse(QuantisedPointsRecord(precision, range, widths, codes, vertexCount ?? codes.Length, tokens), 16);

    // A class-96 record with quantised positions and no attribute slots: [100][96][101][60][-p1] QV [0][0][0][flag 0] pad8.
    private static byte[] QuantisedPointsRecord(float precision, float[] range, int[] widths, int[][] codes, int vertexCount, byte[]? tokens)
    {
        var b = new RecordBytes().I32(100).I32(96).I32(101).I32(60).I32(-vertexCount).F32(precision);
        foreach (float value in range)
        {
            b.F32(value);
        }

        b.U8((byte)widths[0]).U8((byte)widths[1]).U8((byte)widths[2]).U8(0);
        b.I32(codes.Length);
        b.Raw(Pack([.. codes.SelectMany(c => c.Select((q, axis) => ((uint)q, widths[axis])))]));
        if (tokens is not null)
        {
            b.Raw(tokens);
        }

        b.I32(0).I32(0).I32(0).I32(0);
        return b.ToRecord();
    }

    // Values most significant bit first into little-endian 32-bit words, the last word zero filled.
    private static byte[] Pack((uint Value, int Width)[] values)
    {
        var bits = new List<bool>();
        foreach (var (value, width) in values)
        {
            for (int i = width - 1; i >= 0; i--)
            {
                bits.Add(((value >> i) & 1) != 0);
            }
        }

        var data = new byte[4 * ((bits.Count + 31) / 32)];
        for (int j = 0; j < bits.Count; j++)
        {
            if (bits[j])
            {
                int word = j / 32;
                uint current = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4 * word));
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4 * word), current | (1u << (31 - (j % 32))));
            }
        }

        return data;
    }

    private static LcRawStream Chunk(byte[] data) => new()
    {
        Index = 0,
        FileOffset = 0,
        CompressedLength = data.Length,
        GapBefore = 0,
        Data = data,
        SectionIndex = 0,
    };

    // [N][1][chunk size][N x len], zero padded to 8, for one chunk whose compressed length is its byte length.
    private static LcRawStream Toc(int[] lengths)
    {
        var b = new RecordBytes().I32(lengths.Length).I32(1).I32(lengths.Sum());
        foreach (int length in lengths)
        {
            b.I32(length);
        }

        return Chunk(b.ToRecord());
    }

    private sealed class RecordBytes
    {
        public List<byte> Data { get; } = [];

        public RecordBytes I32(int value) => Raw(BitConverter.GetBytes(value));

        public RecordBytes F32(float value) => Raw(BitConverter.GetBytes(value));

        public RecordBytes I16(short value) => Raw(BitConverter.GetBytes(value));

        public RecordBytes U16(ushort value) => Raw(BitConverter.GetBytes(value));

        public RecordBytes U8(byte value)
        {
            Data.Add(value);
            return this;
        }

        public RecordBytes Zeros(int count) => Raw(new byte[count]);

        public RecordBytes Raw(byte[] values)
        {
            Data.AddRange(values);
            return this;
        }

        // Entries of a plain array: 16-bit from version 75, 32-bit before, then the zero pad to 4.
        public RecordBytes Plain(int version, params int[] values)
        {
            foreach (int value in values)
            {
                if (version >= 75)
                {
                    U16((ushort)value);
                }
                else
                {
                    I32(value);
                }
            }

            return Zeros((4 - (Data.Count % 4)) % 4);
        }

        // The record, zero padded to a multiple of 8.
        public byte[] ToRecord() => [.. Data, .. new byte[(8 - (Data.Count % 8)) % 8]];
    }
}
