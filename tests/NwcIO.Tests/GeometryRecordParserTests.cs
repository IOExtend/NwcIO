using System.Buffers.Binary;
using System.Numerics;
using NwcIO.Internal.Parsing;
using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public class GeometryRecordParserTests
{
    private static readonly RgbaColor Red = new(1, 0, 0, 1), Green = new(0, 1, 0, 1);

    [Fact]
    public void Parse_ParametricCylinderWithZeroRadius_RejectsTheRecord()
    {
        var record = new LcGraphWriter().Int(100).Int(105).Int(0x00030003)
            .Float(0).Float(0).Float(0).Float(0).Float(0).Float(1)
            .Float(1).Float(0).Float(0).Float(0).Float(1).Float(0)
            .Float(0).ToArray();
        AssertRule("parametric radius is not positive", record);
    }

    [Fact]
    public void Parse_LinePalette_IsAbgr()
    {
        Assert.Equal(Enumerable.Repeat(new RgbaColor(0x33 / 255f, 0x22 / 255f, 0x11 / 255f, 1), 6), GeometryRecordParser.Parse(FormatVectors.R3, 16).LineColors!);
        Assert.Equal([Red, Red], GeometryRecordParser.Parse(FormatVectors.R6, 16).LineColors!);
        Assert.Equal([Red, Red, Green, Green], GeometryRecordParser.Parse(FormatVectors.R7, 16).LineColors!);
        Assert.Equal([0, 1, 2, 3], GeometryRecordParser.Parse(FormatVectors.R7, 16).LineIndices);
        Assert.Null(GeometryRecordParser.Parse(FormatVectors.R1, 16).LineColors);
    }

    [Fact]
    public void Parse_LinePaletteTokens_MapVerticesToEntries()
    {
        var g = GeometryRecordParser.Parse(BuildR7TokenColours(), 16);
        Assert.Equal([Red, Red, Green, Green], g.LineColors!);
        Assert.Equal([0, 1, 2, 3], g.LineIndices);
    }

    private static void AssertR1(GeometryRecord g)
    {
        Assert.False(g.IsLines);
        Assert.Equal([new Vector3d(0, 0, 0), new(1, 0, 0), new(0, 1, 0), new(1, 1, 0)], g.Vertices);
        Assert.Equal([0, 1, 2, 2, 1, 3], g.Indices);
        Assert.Empty(g.LineIndices);
        Assert.All(g.Normals!, n => Assert.Equal(new Vector3d(0, 0, 1), n));
        Assert.Equal(new BoundingBox3d(new(0, 0, 0), new(1, 1, 0)), g.Bounds);
        Assert.Equal(2, g.PrimitiveCount);
    }

    private static byte[] Vector(string name) => name switch
    {
        "R1" => FormatVectors.R1,
        "R2" => FormatVectors.R2,
        "R3" => FormatVectors.R3,
        "R4" => FormatVectors.R4,
        "R5" => FormatVectors.R5,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    // R1q (168 bytes) = R1[0..72) + i32 102, 61, -4; f32 0,0,1,1; i32 0x0808, 2; u32 0x0000FFFF; bytes 01 80 F0 00 00 00 00 00
    //                 + R1[76..120) with its first int 102 -> 103 + 4 zero bytes
    private static byte[] BuildR1q()
    {
        var r1 = FormatVectors.R1;
        using var stream = new MemoryStream();
        using (var w = new BinaryWriter(stream))
        {
            w.Write(r1, 0, 72);
            w.Write(102);
            w.Write(61);
            w.Write(-4);
            w.Write(0f);
            w.Write(0f);
            w.Write(1f);
            w.Write(1f);
            w.Write(0x0808);
            w.Write(2);
            w.Write(0x0000FFFFu);
            w.Write(Convert.FromHexString("0180F00000000000"));
            w.Write(103);
            w.Write(r1, 80, 40);
            w.Write(0);
        }

        return stream.ToArray();
    }

    // R1 with the identity normal form pal = p1 = 4 and no NTOK: R1[0..88) + pal 4 + four 16-bit entries (0, 0, 32767) + R1[96..120) + pad (144 bytes)
    private static byte[] BuildR1IdentityNormals() =>
        [.. FormatVectors.R1[..88], .. Words([4, 0, 0x7FFF0000, 0x00007FFF, 0, 0x7FFF0000, 0x00007FFF]), .. FormatVectors.R1[96..], 0, 0, 0, 0];

    // R3 with the identity colour form cpal = p1 = 6 and no CTOK: R3[0..92) + cpal 6 + six zero entries + R3[104..120) (136 bytes)
    private static byte[] BuildR3IdentityColours() => [.. FormatVectors.R3[..92], .. Words([6]), .. new byte[24], .. FormatVectors.R3[104..]];

    // R7 with the token colour form cpal 2 < p1 4: R7[0..96) + cpal 2 + red, green (bytes FF0000FF, FF00FF00) + CTOK 00 80 00 80
    // (fresh 0, repeat, fresh 1, repeat: entries 0, 0, 1, 1) + R7[116..132), whose 8-byte pad the shorter record no longer needs (128 bytes)
    private static byte[] BuildR7TokenColours() => [.. FormatVectors.R7[..96], .. Words([2, 0xFF0000FF, 0x00FF00FF, 0x80008000]), .. FormatVectors.R7[116..132]];

    // R1 + a colour slot after its normals: R1[0..96) + i32 103, 58, 5634, -4, cpal 1; one entry; CTOK 00 82 + pad; R1[100..120)
    private static byte[] BuildR1WithColours() =>
        [.. FormatVectors.R1[..96], .. Words([103, 58, 5634, 0xFFFFFFFC, 1, 0x33221100, 0x00008200]), .. FormatVectors.R1[100..]];

    // R3 + a raw UV slot: R3[0..68) + i32 102, 61, n 6, fc 12; 12 x f32 0; R3[72..76) (no normals); colour id 103; R3[80..120)
    private static byte[] BuildR3WithUv() =>
        [.. FormatVectors.R3[..68], .. Words([102, 61, 6, 12]), .. new byte[48], .. FormatVectors.R3[72..76], .. Words([103]), .. FormatVectors.R3[80..]];

    // R3 without its colour slot: R3[0..76) + colour id 0; R3[104..120) (96 bytes)
    private static byte[] BuildR3WithoutColours() => [.. FormatVectors.R3[..76], .. Words([0]), .. FormatVectors.R3[104..]];

    private static void AssertRule(string rule, byte[] record)
    {
        var ex = Assert.Throws<InvalidDataException>(() => GeometryRecordParser.Parse(record, 16));
        Assert.StartsWith(rule + " at +", ex.Message, StringComparison.Ordinal);
    }

    private static byte[] Words(uint[] words)
    {
        var data = new byte[4 * words.Length];
        for (int i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4 * i), words[i]);
        }

        return data;
    }

    [Theory]
    [InlineData(16)]
    [InlineData(8)]
    public void Parse_R1AxisQuad_DecodesTrianglesAndAxisNormals(int bits) => AssertR1(GeometryRecordParser.Parse(FormatVectors.R1, bits));

    [Fact]
    public void Parse_SinglePrecisionPositions_PreserveSignedZeroAndSubnormal()
    {
        byte[] record = FormatVectors.Patched(FormatVectors.R1, 24, [0, 0, 0, 0x80, 1, 0, 0, 0]);
        var geometry = GeometryRecordParser.Parse(record, 16);
        Assert.Equal(long.MinValue, BitConverter.DoubleToInt64Bits(geometry.Vertices[0].X));
        Assert.Equal((double)float.Epsilon, geometry.Vertices[0].Y);
    }

    [Fact]
    public void Parse_CompactTriangle_PreservesTheLargestSixteenBitIndex()
    {
        const int vertexCount = ushort.MaxValue + 1;
        var header = new LcGraphWriter().Int(100).Int(94).Int(101).Int(60).Int(vertexCount).Int(3 * vertexCount);
        var tail = new LcGraphWriter().Int(0).Int(0).Int(0)
            .Int(1).Int(2).Int(1).Int(unchecked((int)0xC0000000)).Int(3);
        byte[] data = [.. header.ToArray(), .. new byte[12 * vertexCount], .. tail.ToArray(),
            0xF0, 0, 0, 0xF0, 0, 1, 0xF0, 0xFF, 0xFF, 0, 0, 0];

        var record = GeometryRecordParser.Parse(data, 16, compact: true);

        Assert.Equal(vertexCount, record.Vertices.Count);
        Assert.Equal([0, 1, (int)ushort.MaxValue], record.Indices);
    }

    [Theory]
    [InlineData(ushort.MaxValue + 1, sizeof(ushort))]
    [InlineData(ushort.MaxValue + 2, sizeof(int))]
    public void Parse_CompactStrip_AllocatesOnlyTheFinalTriangleIndexBuffer(int vertexCount, int bytesPerIndex)
    {
        const int lengthBits = 17;
        var header = new LcGraphWriter().Int(100).Int(94).Int(101).Int(60).Int(vertexCount).Int(3 * vertexCount);
        var tail = new LcGraphWriter().Int(0).Int(0).Int(0)
            .Int(1).Int(lengthBits).Int(1).Int(vertexCount << (32 - lengthBits)).Int(0);
        byte[] data = [.. header.ToArray(), .. new byte[12 * vertexCount], .. tail.ToArray()];

        long before = GC.GetAllocatedBytesForCurrentThread();
        var record = GeometryRecordParser.Parse(data, 16, compact: true);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        int indexCount = 3 * (vertexCount - 2);
        Assert.Equal(indexCount, record.Indices.Count);
        Assert.Equal(vertexCount - 1, record.Indices[^1]);
        // Position, corner and triangle arrays dominate, with room for object headers and parser bookkeeping.
        long expected = (12L + sizeof(int)) * vertexCount + (long)bytesPerIndex * indexCount;
        Assert.InRange(allocated, 0L, expected + 16 * 1024);
    }

    // Normals (docs/format-notes.md §2.6): D0 +X, D1 -X, D2 +Y, D3 -Y, D4 +Z, D5 -Z; R1 bytes 92..95 are its four NTOK codes
    [Theory]
    [InlineData("D0D0D0D0", 1, 0, 0)]
    [InlineData("D1D1D1D1", -1, 0, 0)]
    [InlineData("D2D2D2D2", 0, 1, 0)]
    [InlineData("D3D3D3D3", 0, -1, 0)]
    [InlineData("D4D4D4D4", 0, 0, 1)]
    [InlineData("D5D5D5D5", 0, 0, -1)]
    public void Parse_R1AxisCode_MapsToAxis(string codes, double x, double y, double z)
    {
        var g = GeometryRecordParser.Parse(FormatVectors.Patched(FormatVectors.R1, 92, Convert.FromHexString(codes)), 16);
        Assert.All(g.Normals!, n => Assert.Equal(new Vector3d(x, y, z), n));
    }

    [Fact]
    public void Parse_R2VmapPaletteAndCornerList_DecodesThreeStrips()
    {
        var g = GeometryRecordParser.Parse(FormatVectors.R2, 16);
        Assert.Equal([new Vector3d(0, 0, 0), new(0, 1, 0), new(1, 0, 0), new(1, 1, 0), new(1, 0, 0), new(0, 1, 0), new(0, 0, 1)], g.Vertices);
        Assert.Equal([0, 1, 2, 2, 1, 3, 4, 5, 6], g.Indices); // parity restarts per strip: second triangle is (2,1,3)
        for (int r = 0; r < 4; r++)
        {
            Assert.Equal(new Vector3d(0, 0, -1), g.Normals![r]);
        }

        for (int r = 4; r < 7; r++)
        {
            Assert.Equal(0.57735, g.Normals![r].X, 5);
            Assert.Equal(0.57735, g.Normals[r].Y, 5);
            Assert.Equal(0.57735, g.Normals[r].Z, 5);
        }

        Assert.Equal(new BoundingBox3d(new(0, 0, 0), new(1, 1, 1)), g.Bounds);
        Assert.Equal(3, g.PrimitiveCount);
    }

    [Fact]
    public void Parse_R2WithEightBitNormals_Throws() => Assert.Throws<InvalidDataException>(() => GeometryRecordParser.Parse(FormatVectors.R2, 8));

    [Fact]
    public void Parse_R3ClosedPolyline_DecodesSegments()
    {
        var g = GeometryRecordParser.Parse(FormatVectors.R3, 16);
        Assert.True(g.IsLines);
        Assert.Equal([new Vector3d(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 0, 0), new(1, 0, 0), new(1, 1, 0)], g.Vertices);
        Assert.Equal([0, 1, 1, 2, 2, 3, 4, 5], g.LineIndices); // no implicit closing segment
        Assert.Empty(g.Indices);
        Assert.Null(g.Normals);
        Assert.Equal(4, g.PrimitiveCount);
        Assert.Equal(new BoundingBox3d(new(0, 0, 0), new(1, 1, 0)), g.Bounds);
    }

    [Fact]
    public void Parse_R4RawUvSlot_ShiftsNormalIdAndDecodesAsR1()
    {
        Assert.Equal(160, FormatVectors.R4.Length);
        var geometry = GeometryRecordParser.Parse(FormatVectors.R4, 16);
        AssertR1(geometry);
        Assert.Equal([Vector2.Zero, Vector2.One, Vector2.One, Vector2.Zero], geometry.TexCoords!);
    }

    [Fact]
    public void Parse_QuantisedUvSlot_DecodesAsR1()
    {
        var geometry = GeometryRecordParser.Parse(BuildR1q(), 16);
        AssertR1(geometry);
        Assert.Equal([Vector2.Zero, Vector2.One, Vector2.One, Vector2.Zero], geometry.TexCoords!);
    }

    [Fact]
    public void Parse_QuantisedUv_InterleavesUnequalWidthsAcrossWords()
    {
        byte[] record = [.. BuildR1q()[..84], .. Words([0x3E000000, 0x3E800000, 0x3F600000, 0x3F200000, 0x0108, 4]),
            .. Convert.FromHexString("7F957F00000000F0"), .. BuildR1q()[120..164]];
        var geometry = GeometryRecordParser.Parse(record, 16);
        AssertR1(geometry);
        Assert.Equal([new Vector2(0.125f, 0.25f), new(0.875f, 0.25f), new(0.375f, 0.625f), new(0.875f, 0.625f)], geometry.TexCoords!);
    }

    // R1q header: w at +100, m at +104 (quantised UV, docs/format-notes.md §2.6)
    [Theory]
    [InlineData(100, "00000000", "UV bit widths are not two bytes with one non-zero")] // bu = bv = 0
    [InlineData(100, "08080100", "UV bit widths are not two bytes with one non-zero")] // w >> 16 != 0
    [InlineData(104, "00000000", "UV value count is not in 1..p1")]           // m = 0
    [InlineData(104, "05000000", "UV value count is not in 1..p1")]           // m > p1
    public void Parse_QuantisedUvHeaderDefect_Throws(int offset, string bytes, string rule)
        => AssertRule(rule, FormatVectors.Patched(BuildR1q(), offset, Convert.FromHexString(bytes)));

    // One UV width may be 0, a coordinate constant over the record (seen in .nwd files saved by Navisworks 2026): R1q with
    // widths w at +100 and its packed word at +108 cleared, as only 16 of its bits are used
    [Theory]
    [InlineData("08000000")] // bv = 0
    [InlineData("00080000")] // bu = 0
    public void Parse_QuantisedUvOneZeroWidth_DecodesAsR1(string bytes)
    {
        var record = FormatVectors.Patched(FormatVectors.Patched(BuildR1q(), 100, Convert.FromHexString(bytes)), 108, new byte[4]);
        AssertR1(GeometryRecordParser.Parse(record, 16));
    }

    // Triangles with 0 < S < p1 (docs/format-notes.md §2.6): R1 with S = 3 at +116 names both numbers. S = p1 = 4 is the accepted case.
    [Fact]
    public void Parse_CornerCountBelowP1_ThrowsWithBothNumbers()
    {
        var ex = Assert.Throws<InvalidDataException>(() => GeometryRecordParser.Parse([.. FormatVectors.R1[..116], 3, 0, 0, 0, 3, 0, 0, 0, 0, 0, 0, 0], 16));
        Assert.Equal("corner count 3 is below p1 4 at +116", ex.Message);
    }

    [Fact]
    public void Parse_R5EightBitPalette_DecodesDiagonalNormal()
    {
        var g = GeometryRecordParser.Parse(FormatVectors.R5, 8);
        Assert.All(g.Normals!, n =>
        {
            Assert.Equal(0.707107, n.X, 6);
            Assert.Equal(-0.707107, n.Y, 6);
            Assert.Equal(0, n.Z, 12);
        });
        Assert.Throws<InvalidDataException>(() => GeometryRecordParser.Parse(FormatVectors.R5, 16));
    }

    // A class-181 record: the head [100][181] and a body the reader must leave unread, so its bytes are filler.
    private static byte[] PointCloudReference(int length = 24) => [.. Words([100, 181]), .. Enumerable.Repeat((byte)0xA5, length - 8)];

    // R1 with S = p1 = 4: R1[0..116) + S 4 + token run of four fresh values (03) padded to 4 + pad to 8 (128 bytes)
    private static byte[] BuildR1WithExplicitIdentityCorners(params byte[] tokens) =>
        [.. FormatVectors.R1[..116], .. Words([4]), .. tokens, .. new byte[128 - 120 - tokens.Length]];

    [Theory]
    [InlineData(16)]
    [InlineData(8)]
    public void Parse_PointCloudVoxelReference_ReturnsAnEmptyPlaceholderWithoutReadingItsBody(int bits)
    {
        var record = GeometryRecordParser.Parse(PointCloudReference(), bits);

        Assert.True(record.IsPointCloudReference);
        Assert.Empty(record.Vertices);
        Assert.Empty(record.Indices);
        Assert.Empty(record.LineIndices);
        Assert.Null(record.Normals);
        Assert.Equal(0, record.PrimitiveCount);
        Assert.False(GeometryRecordParser.Parse(FormatVectors.R1, bits).IsPointCloudReference);
    }

    [Fact]
    public void Parse_PointCloudVoxelReference_IsNotACompactRecord()
    {
        var ex = Assert.Throws<InvalidDataException>(() => GeometryRecordParser.Parse(PointCloudReference(), 16, compact: true));
        Assert.StartsWith("compact geometry must be a triangle record at +", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(8)]
    public void Parse_CornerCountEqualToP1_DecodesTheIdentityCorners(int bits)
        => AssertR1(GeometryRecordParser.Parse(BuildR1WithExplicitIdentityCorners(0x03), bits));

    // S = p1 still needs tokens that introduce every render vertex once, in order: a run of two, a copy, a run of one is not that.
    [Fact]
    public void Parse_CornerCountEqualToP1_RejectsTokensThatAreNotTheIdentity()
        => AssertRule("tokens do not introduce exactly the fresh values", BuildR1WithExplicitIdentityCorners(0x01, 0x41, 0x00, 0x00));

    // Mutation table: (vector, byte offset, new little-endian bytes as hex)
    [Theory]
    [InlineData("R1", 92, "D6", "lead byte is undefined")]                              // axis lead past D5
    [InlineData("R1", 92, "C0", "lead byte is undefined")]                              // undefined NTOK lead
    [InlineData("R1", 112, "01000040", "unused packed bit is set")]                     // unused packed bit
    [InlineData("R1", 76, "67000000", "slot id is out of order")]                       // N id 103: id order
    [InlineData("R1", 4, "61000000", "class 97 is not 94, 95, 96, 103, 104, 105 or 181")]  // unknown class 97
    [InlineData("R1", -1, "0000000000000000", "record does not end at its TOC length")] // -1 = append: end != TOC length
    [InlineData("R2", 122, "01", "pad byte is not zero")]                               // non-zero pad4
    [InlineData("R2", 84, "D5", "lead byte is undefined")]                              // axis code outside N
    [InlineData("R2", 150, "47", "back-reference distance is out of range")]            // back-reference d=7 > n=4
    [InlineData("R3", 63, "03", "literal is not below the next fresh value")]           // F0 literal >= next
    [InlineData("R3", 84, "03160000", "colour flag is not 5634")]                       // colour flag 5635
    public void Parse_Mutation_Throws(string vector, int offset, string bytes, string rule)
        => AssertRule(rule, FormatVectors.Patched(Vector(vector), offset, Convert.FromHexString(bytes)));

    // Further grammar rules of docs/format-notes.md §2.6, as R1/R2/R3/R4 byte edits; the first six are crafted counts
    [Theory]
    [InlineData("R1", 16, "FFFFFF7F", "render vertex count is above the record length")] // p1 = int.MaxValue
    [InlineData("R1", 20, "FEFFFF7F", "positions pass the end")]                         // p2 = 2147483646
    [InlineData("R2", 144, "FFFFFF7F", "triangle index count is above the array limit")] // S = int.MaxValue
    // P L = [716,000,000] (31 bits), S = 716,000,000: 3 * (S - 2) passes Array.MaxLength
    [InlineData("R1", 100, "010000001F0000000100000000965A55004BAD2A", "triangle index count is above the array limit")]
    // Density cap: counts above the record length that the 64 x remaining-bytes token bound still allows
    [InlineData("R1", 16, "C8000000", "render vertex count is above the record length")] // p1 = 200 > 120
    [InlineData("R2", 144, "C8000000", "corner count is above the record length")]       // S = 200 > 152
    [InlineData("R1", 84, "FDFFFFFF", "normal count is not -p1")]                              // N count -3 != -p1
    [InlineData("R3", 88, "FBFFFFFF", "colour count is not -p1")]                              // C count -5 != -p1
    [InlineData("R1", 104, "20000000", "primitive length width is not in 1..31")]              // P bits = 32
    [InlineData("R3", 116, "00000043", "primitive lengths do not sum to p1")]                  // class 95 L = [4,3]: ΣL != p1
    [InlineData("R3", 116, "00000041", "primitive length is too short")]                       // class 95 L = [4,1]: L < 2
    [InlineData("R4", 84, "03000000", "UV float count is not positive and even")]              // raw UV fc odd
    [InlineData("R4", 84, "00000000", "UV float count is not positive and even")]              // raw UV fc = 0
    [InlineData("R1", 20, "0D000000", "position float count is not a positive multiple of 3")] // p2 % 3 != 0
    [InlineData("R1", 16, "03000000", "render vertex count is below the position count")]      // p1 < npos
    [InlineData("R1", 16, "00000000", "render vertex count is not positive")]                  // p1 = 0
    [InlineData("R1", 16, "00000080", "render vertex count is not positive")]                  // p1 = int.MinValue has no quantised count
    [InlineData("R1", 112, "00000020", "primitive length is too short")]                       // L = [2] < 3 for class 94
    [InlineData("R1", 112, "00000050", "primitive lengths do not sum to the corner count")]    // L = [5]: ΣL != corner count
    [InlineData("R1", 108, "02000000", "second primitive count differs")]                      // second P count differs
    [InlineData("R1", 104, "00000000", "primitive length width is not in 1..31")]              // P bits = 0
    [InlineData("R1", 116, "FFFFFFFF", "corner count is negative")]                            // S < 0
    [InlineData("R1", 4, "60000000", "record does not end at its TOC length")]              // triangle data after the point flag
    [InlineData("R4", 4, "60000000", "slot set does not match the class")]                     // points with UVs
    [InlineData("R4", 80, "05000000", "UV count is neither p1 nor -p1")]                       // UV count neither p1 nor -p1
    [InlineData("R3", 92, "00000000", "colour palette size is not positive")]                  // colour palette size 0
    public void Parse_GrammarViolation_Throws(string vector, int offset, string bytes, string rule)
        => AssertRule(rule, FormatVectors.Patched(Vector(vector), offset, Convert.FromHexString(bytes)));

    // Keep R1's positions, axis normals and added colour slot, then replace the triangle data with a point flag.
    private static byte[] PackedPointsWithNormals() =>
        [.. Words([100, 96]), .. BuildR1WithColours()[8..124], .. Words([1])];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Parse_PackedPointsWithNormals_PreservesPositionsAndColours(bool retainNormals)
    {
        var points = GeometryRecordParser.Parse(PackedPointsWithNormals(), 16, retainNormals: retainNormals);

        Assert.True(points.IsPoints);
        Assert.Equal(GeometryRecordParser.Parse(FormatVectors.R1, 16).Vertices, points.Vertices);
        Assert.Equal(Enumerable.Repeat(new RgbaColor(0x33 / 255f, 0x22 / 255f, 0x11 / 255f, 0), 4), points.PointColors);
        Assert.Null(points.Normals);
        Assert.Empty(points.Indices);
        Assert.Empty(points.LineIndices);
    }

    [Theory]
    [InlineData(84, "FDFFFFFF", "normal count is not -p1")]
    [InlineData(92, "D6", "lead byte is undefined")]
    [InlineData(124, "02000000", "point record flag is neither 0 nor 1")]
    public void Parse_MalformedPackedPointsWithNormals_Throws(int offset, string bytes, string rule)
        => AssertRule(rule, FormatVectors.Patched(PackedPointsWithNormals(), offset, Convert.FromHexString(bytes)));

    // A slot set the class forbids, each slot otherwise well formed (docs/format-notes.md §2.6): R3 + a raw UV slot before its colours
    [Fact]
    public void Parse_LinesWithUv_Throws() => AssertRule("slot set does not match the class", BuildR3WithUv());

    // The colour slot is optional in both classes (seen in .nwd files saved by Navisworks 2026)
    [Fact]
    public void Parse_TrianglesWithColour_DecodesAsR1WithoutColours()
    {
        var g = GeometryRecordParser.Parse(BuildR1WithColours(), 16);
        AssertR1(g);
        Assert.Null(g.LineColors);
    }

    [Fact]
    public void Parse_LinesWithoutColour_DecodesAsR3WithoutColours()
    {
        var r3 = GeometryRecordParser.Parse(FormatVectors.R3, 16);
        var g = GeometryRecordParser.Parse(BuildR3WithoutColours(), 16);
        Assert.True(g.IsLines);
        Assert.Equal(r3.Vertices, g.Vertices);
        Assert.Equal(r3.LineIndices, g.LineIndices);
        Assert.Null(g.LineColors);
    }

    [Fact]
    public void Parse_LinesWithNormals_PreservesNormalsAndSegments()
    {
        byte[] r3 = FormatVectors.R3;
        // Six normals share the eight-bit (0, 0, 127) palette entry. Tokens select it for all six vertices.
        byte[] record = [.. r3[..72], .. Words([102, 100, unchecked((uint)-6), 1, 0x00007F00, 0x00008400, 0]), .. r3[104..], 0, 0, 0, 0];

        var geometry = GeometryRecordParser.Parse(record, 8);

        Assert.True(geometry.IsLines);
        Assert.Equal(GeometryRecordParser.Parse(r3, 16).LineIndices, geometry.LineIndices);
        Assert.Equal(Enumerable.Repeat(new Vector3d(0, 0, 1), 6), geometry.Normals);
        Assert.Null(geometry.TexCoords);
        Assert.Null(geometry.LineColors);
    }

    [Fact]
    public void Parse_IdentityNormalPalette_DecodesAsR1() => AssertR1(GeometryRecordParser.Parse(BuildR1IdentityNormals(), 16));

    [Fact]
    public void Parse_IdentityColourPalette_DecodesAsR3()
    {
        var r3 = GeometryRecordParser.Parse(FormatVectors.R3, 16);
        var g = GeometryRecordParser.Parse(BuildR3IdentityColours(), 16);
        Assert.Equal(r3.Vertices, g.Vertices);
        Assert.Equal(r3.LineIndices, g.LineIndices);
        Assert.Null(g.Normals);
    }

    [Theory]
    [InlineData(24, float.NaN)]                 // first position x
    [InlineData(68, float.NegativeInfinity)]    // last position z
    public void Parse_NonFinitePosition_Throws(int offset, float value)
    {
        var record = FormatVectors.Patched(FormatVectors.R1, offset, BitConverter.GetBytes(value));
        var ex = Assert.Throws<InvalidDataException>(() => GeometryRecordParser.Parse(record, 16));
        Assert.StartsWith("position is not finite at +", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0480", 6, 5, false, new[] { 0, 1, 2, 3, 4, 4 })]
    [InlineData("0242", 4, 3, false, new[] { 0, 1, 2, 1 })]
    [InlineData("D0D1D5", 3, 0, true, new[] { -1, -2, -6 })]
    public void DecodeTokens_Vector_ReturnsValues(string hex, int count, int fresh, bool axis, int[] expected)
    {
        int pos = 0;
        Assert.Equal(expected, GeometryRecordParser.DecodeTokens(Convert.FromHexString(hex), ref pos, count, fresh, axis));
        Assert.Equal(hex.Length / 2, pos);
    }

    [Fact]
    public void DecodeTokens_EFormDistance64_ReturnsValues()
    {
        int pos = 0;
        Assert.Equal([.. Enumerable.Range(0, 65), 1], GeometryRecordParser.DecodeTokens(Convert.FromHexString("3F00E040"), ref pos, 66, 65, false));
        Assert.Equal(4, pos);
    }

    [Fact]
    public void DecodeTokens_Distance4096_NeedsLiteral()
    {
        byte[] data = [.. Enumerable.Repeat((byte)0x3F, 64), 0x00, 0xF0, 0x00, 0x01];
        int pos = 0;
        Assert.Equal([.. Enumerable.Range(0, 4097), 1], GeometryRecordParser.DecodeTokens(data, ref pos, 4098, 4097, false));
        Assert.Equal(data.Length, pos);
    }

    [Theory]
    [InlineData("D0D1D5", 3, 0, false, "lead byte is undefined at +0")]                  // axis codes where none are allowed
    [InlineData("0040", 2, 1, false, "back-reference distance is out of range at +1")]   // 40: d = 0
    [InlineData("80", 1, 0, false, "repeat has no previous value at +0")]
    [InlineData("01", 1, 2, false, "token passes the count at +0")]
    [InlineData("00", 1, 2, false, "tokens do not introduce exactly the fresh values at +1")]
    [InlineData("00F1", 2, 1, true, "lead byte is undefined at +1")]
    [InlineData("00FF", 2, 1, true, "lead byte is undefined at +1")]
    [InlineData("00C0", 2, 1, true, "lead byte is undefined at +1")]
    [InlineData("00DF", 2, 1, true, "lead byte is undefined at +1")]
    [InlineData("00D6", 2, 1, true, "lead byte is undefined at +1")]
    [InlineData("0081", 2, 1, false, "token passes the count at +1")]                    // repeat passes count
    [InlineData("00E000", 2, 1, false, "back-reference distance is out of range at +1")] // E form d = 0
    public void DecodeTokens_Invalid_Throws(string hex, int count, int fresh, bool axis, string message)
    {
        var data = Convert.FromHexString(hex);
        var ex = Assert.Throws<InvalidDataException>(() =>
        {
            int pos = 0;
            GeometryRecordParser.DecodeTokens(data, ref pos, count, fresh, axis);
        });
        Assert.Equal(message, ex.Message);
    }

    [Theory]
    [InlineData(new uint[] { 0x6D800000 }, 3, 3, new[] { 3, 3, 3 })]
    [InlineData(new uint[] { 0x49E649E6, 0x49E60000 }, 3, 16, new[] { 18918, 18918, 18918 })]
    [InlineData(new uint[] { 0x7FFF0000, 0 }, 3, 16, new[] { 32767, 0, 0 })]
    [InlineData(new uint[] { 0x80010000, 0 }, 3, 16, new[] { 32769, 0, 0 })]
    [InlineData(new uint[] { 0x7F810000 }, 3, 8, new[] { 127, 129, 0 })]
    [InlineData(new uint[] { 0x80000000 }, 3, 8, new[] { 128, 0, 0 })]
    public void DecodePacked_Vector_ReturnsValues(uint[] words, int count, int width, int[] expected)
    {
        int pos = 0;
        Assert.Equal(expected, GeometryRecordParser.DecodePacked(Words(words), ref pos, count, width));
        Assert.Equal(4 * words.Length, pos);
    }

    [Fact]
    public void DecodePacked_NonZeroTailBit_Throws()
    {
        var data = Words([0x6D800001]);
        Assert.Throws<InvalidDataException>(() =>
        {
            int pos = 0;
            GeometryRecordParser.DecodePacked(data, ref pos, 3, 3);
        });
    }

    [Theory]
    [InlineData(18918, 18918, 18918, 16, 0.57735, 0.57735, 0.57735)]
    [InlineData(32767, 0, 0, 16, 1, 0, 0)]
    [InlineData(32769, 0, 0, 16, -1, 0, 0)]
    [InlineData(0, 0, 0, 16, 0, 0, 0)] // no normal
    [InlineData(127, 129, 0, 8, 0.707107, -0.707107, 0)]
    [InlineData(128, 0, 0, 8, -1, 0, 0)]
    public void DecodePaletteEntry_Vector_ReturnsUnitOrZero(int x, int y, int z, int bits, double ex, double ey, double ez)
    {
        var n = GeometryRecordParser.DecodePaletteEntry(x, y, z, bits);
        Assert.Equal(ex, n.X, 5);
        Assert.Equal(ey, n.Y, 5);
        Assert.Equal(ez, n.Z, 5);
    }
}
