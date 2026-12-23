using System.Buffers.Binary;
using System.Collections;
using System.Numerics;
using System.Text;
using System.Text.Unicode;
using NwcIO.Model;

namespace NwcIO.Internal.Parsing;

/// <summary>A decoded triangle, line, point, text or parametric geometry record.</summary>
internal sealed class GeometryRecord
{
    public required bool IsLines { get; init; }
    public bool IsPoints { get; init; }

    /// <summary>A class-181 record, reported as a point-cloud voxel reference: the reader leaves its body unread and gives it no geometry.</summary>
    public bool IsPointCloudReference { get; init; }

    public ParametricFragment? Parametric { get; init; }
    public string? Text { get; init; }
    public int? TextStyleIndex { get; init; }

    /// <summary>Render vertices: render vertex r sits at position VMap[r].</summary>
    public required IReadOnlyList<Vector3d> Vertices { get; init; }

    /// <summary>Triangles over <see cref="Vertices"/>, counter-clockwise; empty for lines.</summary>
    public required IReadOnlyList<int> Indices { get; init; }

    /// <summary>Segment pairs over <see cref="Vertices"/>; empty for triangles.</summary>
    public required int[] LineIndices { get; init; }

    /// <summary>One unit normal per render vertex, <see cref="Vector3d.Zero"/> for none; null for lines.</summary>
    public required Vector3d[]? Normals { get; init; }

    /// <summary>One texture coordinate per render vertex, when present.</summary>
    public Vector2[]? TexCoords { get; init; }

    /// <summary>One colour per render vertex for lines; null for triangles.</summary>
    public RgbaColor[]? LineColors { get; init; }

    /// <summary>One colour per point when stored.</summary>
    public RgbaColor[]? PointColors { get; init; }

    /// <summary>Axis-aligned bounds in local geometry coordinates.</summary>
    public required BoundingBox3d Bounds { get; init; }

    public int PrimitiveCount => IsPoints ? Vertices.Count : IsLines ? LineIndices.Length / 2 : Indices.Count / 3;

    public GeometryLink Link => new(Bounds, PrimitiveCount, IsPointCloudReference, Indices.Count != 0, Text is not null, Parametric);
}

/// <summary>How a geometry store writes vertex, attribute and topology arrays (docs/format-notes.md §2.6).</summary>
internal enum GeometryLayout
{
    /// <summary>Palettes with token maps, packed strip lengths and token corners.</summary>
    Packed,

    /// <summary>One plain entry per vertex and plain strip and corner arrays.</summary>
    Raw,
}

/// <summary>
/// Strict decoder of one <c>LcOpNwdGeometry</c> record. Every rule violation throws
/// <see cref="InvalidDataException"/> with the message "&lt;rule&gt; at +&lt;offset&gt;" (offset from the record start).
/// </summary>
internal static class GeometryRecordParser
{
    // Axis codes -1..-6 (leads D0..D5): +X, -X, +Y, -Y, +Z, -Z.
    private static readonly Vector3d[] Axes =
        [new(1, 0, 0), new(-1, 0, 0), new(0, 1, 0), new(0, -1, 0), new(0, 0, 1), new(0, 0, -1)];

    /// <param name="record">The record bytes, exactly its TOC length.</param>
    /// <param name="normalBits">Palette value width B: 16 in <c>.nwc</c>, 8 in <c>.nwd</c>.</param>
    /// <param name="compact">Read the geometry-only encoding with literal corner indices and no per-vertex attributes.</param>
    /// <param name="layout">The store's layout of triangle, line and point records.</param>
    /// <param name="formatVersion">The container's format version; it selects the raw array widths. Null reads them as in current files.</param>
    /// <param name="retainNormals">False validates normal slots without keeping a per-vertex normal array.</param>
    public static GeometryRecord Parse(ReadOnlySpan<byte> record, int normalBits, bool compact = false,
        GeometryLayout layout = GeometryLayout.Packed, int? formatVersion = null, bool retainNormals = true)
    {
        if (normalBits is not (8 or 16))
        {
            throw new ArgumentOutOfRangeException(nameof(normalBits), normalBits, "B is 16 or 8.");
        }

        if (compact && layout != GeometryLayout.Packed)
        {
            throw new ArgumentException("The compact encoding is a packed layout.", nameof(layout));
        }

        int pos = 0;
        Expect(record, ref pos, 100, "record id is not 100");
        int at = pos;
        int cls = ReadInt32(record, ref pos);
        if (compact && cls != 94)
        {
            throw Fail("compact geometry must be a triangle record", at);
        }

        if (cls == 103)
        {
            return ReadText(record, pos);
        }

        if (cls is 104 or 105)
        {
            return ReadParametric(record, pos, hasSide: cls == 105, retainNormals);
        }

        // Class 181 is reported to refer to external point-cloud voxels instead of holding mesh data (docs/format-notes.md §2.6).
        // Only the class is checked: the body is left unread.
        if (cls == 181)
        {
            return new GeometryRecord
            {
                IsLines = false,
                IsPointCloudReference = true,
                Vertices = [],
                Indices = [],
                LineIndices = [],
                Normals = null,
                Bounds = BoundingBox3d.Empty,
            };
        }

        if (cls is not (94 or 95 or 96))
        {
            throw Fail($"class {cls} is not 94, 95, 96, 103, 104, 105 or 181", at);
        }

        if (layout == GeometryLayout.Raw)
        {
            return ParseRaw(record, pos, cls, formatVersion ?? int.MaxValue, retainNormals);
        }

        bool lines = cls == 95;
        Expect(record, ref pos, 101, "position object id is not 101");
        Expect(record, ref pos, 60, "position class is not 60");
        at = pos;
        int p1 = ReadInt32(record, ref pos);
        FloatPositions vertices;
        BoundingBox3d bounds;
        if (p1 < 0 && p1 != int.MinValue && !compact)
        {
            p1 = -p1;
            CheckDensity(p1, record, "render vertex count is above the record length", at);
            (vertices, bounds) = ReadQuantisedPositions(record, ref pos, p1);
        }
        else
        {
            (vertices, bounds) = ReadFloatPositions(record, ref pos, p1, compact, at);
        }

        int nextId = 102;
        at = pos;
        int id = ReadInt32(record, ref pos);
        bool hasUv = id != 0;
        Vector2[]? texCoords = null;
        if (hasUv)
        {
            ExpectId(id, ref nextId, at);
            Expect(record, ref pos, 61, "UV class is not 61");
            at = pos;
            int n = ReadInt32(record, ref pos);
            if (n == p1)
            {
                at = pos;
                int fc = ReadInt32(record, ref pos);
                if (fc <= 0 || fc % 2 != 0)
                {
                    throw Fail("UV float count is not positive and even", at);
                }

                int pairsOffset = pos;
                Skip(record, ref pos, 4L * fc, "UV floats pass the end");
                var pairs = new Vector2[fc / 2];
                for (int i = 0; i < pairs.Length; i++)
                {
                    pairs[i] = ReadUv(record, pairsOffset + 8 * i);
                }
                texCoords = MapUv(record, ref pos, p1, pairs);
            }
            else if (n == -p1)
            {
                int range = pos;
                Skip(record, ref pos, 16, "UV range passes the end");
                var minimum = ReadUv(record, range);
                var maximum = ReadUv(record, range + 8);
                if (maximum.X < minimum.X || maximum.Y < minimum.Y)
                {
                    throw Fail("UV range maximum is below its minimum", range);
                }
                at = pos;
                int w = ReadInt32(record, ref pos);
                int bu = w & 0xFF, bv = w >> 8;
                if (w >> 16 != 0 || (bu == 0 && bv == 0 && minimum != maximum))
                {
                    throw Fail("UV bit widths are not two bytes with one non-zero", at);
                }

                at = pos;
                int m = ReadInt32(record, ref pos);
                if (m <= 0 || m > p1)
                {
                    throw Fail("UV value count is not in 1..p1", at);
                }

                int packedOffset = pos;
                SkipPacked(record, ref pos, m, bu + bv);
                var packed = record[packedOffset..pos];
                var pairs = new Vector2[m];
                long bit = 0;
                for (int i = 0; i < m; i++)
                {
                    double u = ReadPackedUnit(packed, ref bit, bu);
                    double v = ReadPackedUnit(packed, ref bit, bv);
                    pairs[i] = new Vector2((float)(minimum.X + u * ((double)maximum.X - minimum.X)),
                        (float)(minimum.Y + v * ((double)maximum.Y - minimum.Y)));
                }
                texCoords = MapUv(record, ref pos, p1, pairs);
            }
            else
            {
                throw Fail("UV count is neither p1 nor -p1", at);
            }
        }

        Vector3d[]? normals = null;
        at = pos;
        id = ReadInt32(record, ref pos);
        bool hasNormals = id != 0;
        if (hasNormals)
        {
            ExpectId(id, ref nextId, at);
            Expect(record, ref pos, 100, "normal class is not 100");
            Expect(record, ref pos, -p1, "normal count is not -p1");
            at = pos;
            int pal = ReadInt32(record, ref pos);
            if (pal < 0 || pal > int.MaxValue / 3)
            {
                throw Fail("normal palette size is out of range", at);
            }

            if (retainNormals && cls != 96)
            {
                int[] raw = DecodePacked(record, ref pos, 3 * pal, normalBits);
                var palette = new Vector3d[pal];
                for (int k = 0; k < pal; k++)
                {
                    palette[k] = DecodePaletteEntry(raw[3 * k], raw[(3 * k) + 1], raw[(3 * k) + 2], normalBits);
                }

                normals = pal == p1
                    ? palette
                    : Array.ConvertAll(Tokens(record, ref pos, p1, pal, true), k => k >= 0 ? palette[k] : Axes[-k - 1]);
            }
            else
            {
                SkipPacked(record, ref pos, 3 * pal, normalBits);
                if (pal != p1)
                    Tokens(record, ref pos, p1, pal, true);
            }
        }

        at = pos;
        id = ReadInt32(record, ref pos);
        bool hasColour = id != 0;
        RgbaColor[]? colors = null;
        if (hasColour)
        {
            ExpectId(id, ref nextId, at);
            Expect(record, ref pos, 58, "colour class is not 58");
            Expect(record, ref pos, 5634, "colour flag is not 5634");
            Expect(record, ref pos, -p1, "colour count is not -p1");
            at = pos;
            int cpal = ReadInt32(record, ref pos);
            if (cpal <= 0)
            {
                throw Fail("colour palette size is not positive", at);
            }

            // Entry [b0 b1 b2 b3] is A = b0, B = b1, G = b2, R = b3 (docs/format-notes.md §2.6).
            if (4L * cpal > record.Length - pos)
            {
                throw Fail("colour entries pass the end", pos);
            }

            var palette = new RgbaColor[cpal];
            for (int k = 0; k < cpal; k++, pos += 4)
            {
                palette[k] = new RgbaColor(record[pos + 3] / 255f, record[pos + 2] / 255f, record[pos + 1] / 255f, record[pos] / 255f);
            }

            colors = cpal == p1
                ? palette
                : Array.ConvertAll(Tokens(record, ref pos, p1, cpal, false), k => palette[k]);
        }

        bool invalidSlots = cls switch
        {
            94 => compact ? hasUv || hasNormals || hasColour : !hasNormals,
            _ => hasUv, // Packed lines and points allow normals but no UVs.
        };
        if (invalidSlots)
        {
            throw Fail("slot set does not match the class", pos);
        }

        if (cls == 96)
        {
            if (ReadInt32(record, ref pos) is not (0 or 1))
            {
                throw Fail("point record flag is neither 0 nor 1", pos - 4);
            }
            CheckEnd(record, ref pos);
            return new GeometryRecord
            {
                IsLines = false,
                IsPoints = true,
                Vertices = vertices,
                Indices = [],
                LineIndices = [],
                Normals = null,
                PointColors = colors,
                Bounds = bounds,
            };
        }

        at = pos;
        int count = ReadInt32(record, ref pos);
        if (count <= 0)
        {
            throw Fail("primitive count is not positive", at);
        }

        int bits = ReadInt32(record, ref pos);
        if (bits is < 1 or > 31)
        {
            throw Fail("primitive length width is not in 1..31", at + 4);
        }

        Expect(record, ref pos, count, "second primitive count differs");
        int lengthsAt = pos;
        int[] lengths = DecodePacked(record, ref pos, count, bits);
        long sum = 0;
        foreach (int length in lengths)
        {
            if (length < (lines ? 2 : 3))
            {
                throw Fail("primitive length is too short", lengthsAt);
            }

            sum += length;
        }

        int[] corners = [];
        if (!lines)
        {
            at = pos;
            int s = ReadInt32(record, ref pos);
            if (s < 0)
            {
                throw Fail("corner count is negative", at);
            }

            // S = p1 spells out the identity corners that S = 0 implies: its tokens must introduce every render vertex once, in order.
            if (!compact && s > 0 && s < p1)
            {
                throw Fail($"corner count {s} is below p1 {p1}", at);
            }

            int cornerCount = s == 0 ? p1 : s;
            if (3L * (cornerCount - (2L * count)) > Array.MaxLength)
            {
                throw Fail("triangle index count is above the array limit", at);
            }

            CheckDensity(cornerCount, record, "corner count is above the record length", at);
            corners = s == 0 ? Enumerable.Range(0, p1).ToArray()
                : compact ? ReadLiteralCorners(record, ref pos, s, p1) : Tokens(record, ref pos, s, p1, false);
            if (sum != corners.Length)
            {
                throw Fail("primitive lengths do not sum to the corner count", lengthsAt);
            }
        }
        else if (sum != p1)
        {
            throw Fail("primitive lengths do not sum to p1", lengthsAt);
        }
        else if (2L * (p1 - count) > Array.MaxLength)
        {
            throw Fail("line index count is above the array limit", at);
        }

        CheckEnd(record, ref pos, compact ? 4 : 8);
        return Primitives(lines, vertices, lengths, corners, normals, texCoords, colors, bounds);
    }

    // Lengths and corners are checked: they sum to each other (triangles) or to the vertex count (lines).
    private static GeometryRecord Primitives(bool lines, IReadOnlyList<Vector3d> vertices, int[] lengths, int[] corners,
        Vector3d[]? normals, Vector2[]? texCoords, RgbaColor[]? colors, BoundingBox3d bounds)
    {
        IReadOnlyList<int> indices = [];
        int[] lineIndices = [];
        if (lines)
        {
            lineIndices = new int[2 * (vertices.Count - lengths.Length)];
            int start = 0;
            int k = 0;
            foreach (int length in lengths)
            {
                for (int r = start; r + 1 < start + length; r++)
                {
                    lineIndices[k++] = r;
                    lineIndices[k++] = r + 1;
                }

                start += length;
            }
        }
        else
        {
            indices = vertices.Count <= ushort.MaxValue + 1
                ? new NarrowIndices(DecodeTriangleIndices<ushort>(corners, lengths))
                : DecodeTriangleIndices<int>(corners, lengths);
        }

        return new GeometryRecord
        {
            IsLines = lines,
            Vertices = vertices,
            Indices = indices,
            LineIndices = lineIndices,
            Normals = normals,
            TexCoords = texCoords,
            LineColors = lines ? colors : null,
            Bounds = bounds,
        };
    }

    // V := [p2][p2 x f32 xyz] VMAP?, after p1 (docs/format-notes.md §2.6).
    private static (FloatPositions Vertices, BoundingBox3d Bounds) ReadFloatPositions(
        ReadOnlySpan<byte> record, ref int pos, int p1, bool compact, int at)
    {
        if (p1 <= 0)
        {
            throw Fail("render vertex count is not positive", at);
        }

        CheckDensity(p1, record, "render vertex count is above the record length", at);
        int p2 = ReadInt32(record, ref pos);
        if (p2 <= 0 || p2 % 3 != 0)
        {
            throw Fail("position float count is not a positive multiple of 3", at + 4);
        }

        int npos = p2 / 3;
        if (p2 > (record.Length - pos) / 4)
        {
            throw Fail("positions pass the end", pos);
        }

        if (p1 < npos)
        {
            throw Fail("render vertex count is below the position count", at);
        }

        if (compact && p1 != npos)
        {
            throw Fail("compact positions require one position per vertex", at);
        }

        var (positions, bounds) = ReadPoints(record, pos, npos);
        pos += 4 * p2;
        return (new FloatPositions(positions, p1 == npos ? null : Tokens(record, ref pos, p1, npos, false)), bounds);
    }

    // QV := [f32 precision][3 x f32 min][3 x f32 max][3 x u8 widths] pad4 [m] PACKED points VMAP?, after -p1 (docs/format-notes.md §2.6).
    private static (FloatPositions Vertices, BoundingBox3d Bounds) ReadQuantisedPositions(ReadOnlySpan<byte> record, ref int pos, int p1)
    {
        int at = pos;
        float precision = ReadFiniteSingle(record, ref pos, "position precision is not finite");
        if (precision <= 0)
        {
            throw Fail("position precision is not positive", at);
        }

        int rangeAt = pos;
        Span<float> range = stackalloc float[6];
        for (int i = 0; i < range.Length; i++)
        {
            range[i] = ReadFiniteSingle(record, ref pos, "position range is not finite");
        }

        Span<int> widths = stackalloc int[3];
        Span<float> steps = stackalloc float[3];
        Span<uint> maxCodes = stackalloc uint[3];
        int widthsAt = pos;
        int stride = 0;
        for (int axis = 0; axis < 3; axis++)
        {
            float extent = range[axis + 3] - range[axis];
            if (!(extent >= 0) || !float.IsFinite(extent))
            {
                throw Fail("position range maximum is below its minimum", rangeAt + 4 * axis);
            }

            widths[axis] = ReadByte(record, ref pos);
            if (widths[axis] > 32)
            {
                throw Fail("position bit width is above 32", widthsAt + axis);
            }

            stride += widths[axis];
            uint maxCode = widths[axis] switch
            {
                0 => 0,
                1 => 1,
                _ when extent == 0 => uint.MaxValue,
                _ => Intervals(extent, precision, at),
            };
            maxCodes[axis] = maxCode;
            steps[axis] = maxCode == 0 ? 0 : extent / maxCode;
        }

        Pad(record, ref pos, 4);
        at = pos;
        int m = ReadInt32(record, ref pos);
        if (m <= 0 || m > p1)
        {
            throw Fail("quantised position count is not in 1..p1", at);
        }

        int packedAt = pos;
        SkipPacked(record, ref pos, m, stride);
        var packed = record[packedAt..pos];
        var positions = new Vector3[m];
        var bounds = BoundingBox3d.Empty;
        long bit = 0;
        Span<float> point = stackalloc float[3];
        for (int k = 0; k < m; k++)
        {
            for (int axis = 0; axis < 3; axis++)
            {
                // Single precision, as the stored range and step are single precision.
                uint code = ReadBits(packed, ref bit, widths[axis]);
                if (code > maxCodes[axis])
                {
                    throw Fail("quantised position code exceeds the range", packedAt);
                }

                point[axis] = range[axis] + (code * steps[axis]);
                if (!float.IsFinite(point[axis]))
                {
                    throw Fail("quantised position is not finite", packedAt);
                }
            }

            positions[k] = new Vector3(point[0], point[1], point[2]);
            bounds = bounds.Union(new Vector3d(point[0], point[1], point[2]));
        }

        return (new FloatPositions(positions, m == p1 ? null : Tokens(record, ref pos, p1, m, false)), bounds);
    }

    // The whole number of precision steps in an axis extent, as an unsigned 32-bit count.
    private static uint Intervals(float extent, float precision, int at)
    {
        float ratio = MathF.Truncate(extent / precision);
        if (!(ratio >= 1) || (double)ratio > uint.MaxValue)
        {
            throw Fail("position precision gives no step count for its range", at);
        }

        return (uint)ratio;
    }

    // An unsigned value of 0..32 bits from a PACKED stream at bit position bit, most significant bit first.
    private static uint ReadBits(ReadOnlySpan<byte> packed, ref long bit, int width)
    {
        if (width == 0)
        {
            return 0;
        }

        int word = 4 * (int)(bit >> 5);
        int shift = (int)(bit & 31);
        ulong window = (ulong)BinaryPrimitives.ReadUInt32LittleEndian(packed[word..]) << 32;
        if (shift + width > 32)
        {
            window |= BinaryPrimitives.ReadUInt32LittleEndian(packed[(word + 4)..]);
        }

        bit += width;
        return (uint)((window >> (64 - shift - width)) & ((1UL << width) - 1));
    }

    private static (Vector3[] Points, BoundingBox3d Bounds) ReadPoints(ReadOnlySpan<byte> record, int pos, int count)
    {
        var positions = new Vector3[count];
        var bounds = BoundingBox3d.Empty;
        for (int i = 0; i < count; i++)
        {
            var span = record[(pos + 12 * i)..];
            var point = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(span),
                BinaryPrimitives.ReadSingleLittleEndian(span[4..]),
                BinaryPrimitives.ReadSingleLittleEndian(span[8..]));
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z))
            {
                throw Fail("position is not finite", pos + 12 * i);
            }

            positions[i] = point;
            bounds = bounds.Union(new Vector3d(point.X, point.Y, point.Z));
        }

        return (positions, bounds);
    }

    /// <summary>
    /// The raw layout of classes 94, 95 and 96 (docs/format-notes.md §2.6): plain positions, one attribute entry per vertex, and plain
    /// primitive length and corner arrays whose entries are 16-bit from format version 75 and 32-bit before.
    /// </summary>
    private static GeometryRecord ParseRaw(ReadOnlySpan<byte> record, int pos, int cls, int version, bool retainNormals)
    {
        bool lines = cls == 95;
        Expect(record, ref pos, 101, "position object id is not 101");
        Expect(record, ref pos, 60, "position class is not 60");
        int at = pos;
        int n = ReadInt32(record, ref pos);
        if (n <= 0)
        {
            throw Fail("vertex count is not positive", at);
        }

        if (n > (record.Length - pos) / 12)
        {
            throw Fail("positions pass the end", pos);
        }

        var (positions, bounds) = ReadPoints(record, pos, n);
        pos += 12 * n;
        var vertices = new FloatPositions(positions, null);

        int nextId = 102;
        at = pos;
        int id = ReadInt32(record, ref pos);
        Vector2[]? texCoords = null;
        if (id != 0)
        {
            ExpectId(id, ref nextId, at);
            Expect(record, ref pos, 61, "UV class is not 61");
            Expect(record, ref pos, n, "UV count is not the vertex count");
            int pairs = pos;
            Skip(record, ref pos, 8L * n, "UV floats pass the end");
            texCoords = new Vector2[n];
            for (int i = 0; i < n; i++)
            {
                texCoords[i] = ReadUv(record, pairs + 8 * i);
            }
        }

        at = pos;
        id = ReadInt32(record, ref pos);
        bool hasNormals = id != 0;
        Vector3d[]? normals = null;
        if (hasNormals)
        {
            ExpectId(id, ref nextId, at);
            at = pos;
            int kind = ReadInt32(record, ref pos);
            if (kind is not (100 or 59))
            {
                throw Fail("normal class is not 100 or 59", at);
            }

            Expect(record, ref pos, n, "normal count is not the vertex count");
            int entries = pos;
            int size = kind == 100 ? 6 : 12;
            Skip(record, ref pos, (long)size * n, "normals pass the end");
            if (retainNormals)
            {
                normals = new Vector3d[n];
                for (int i = 0; i < n; i++)
                {
                    var entry = record[(entries + size * i)..];
                    normals[i] = kind == 100
                        ? new Vector3d(BinaryPrimitives.ReadInt16LittleEndian(entry), BinaryPrimitives.ReadInt16LittleEndian(entry[2..]),
                            BinaryPrimitives.ReadInt16LittleEndian(entry[4..])).Normalize()
                        : ReadFloatNormal(entry, entries + size * i);
                }
            }
            else if (kind == 59)
            {
                for (int offset = entries; offset < pos; offset += size)
                    ReadFloatNormal(record[offset..], offset);
            }

            Pad(record, ref pos, 4);
        }

        at = pos;
        id = ReadInt32(record, ref pos);
        RgbaColor[]? colors = null;
        if (id != 0)
        {
            ExpectId(id, ref nextId, at);
            Expect(record, ref pos, 58, "colour class is not 58");
            ReadInt32(record, ref pos);
            Expect(record, ref pos, n, "colour count is not the vertex count");
            int entries = pos;
            Skip(record, ref pos, 4L * n, "colour entries pass the end");
            colors = new RgbaColor[n];
            for (int i = 0, k = entries; i < n; i++, k += 4)
            {
                colors[i] = new RgbaColor(record[k] / 255f, record[k + 1] / 255f, record[k + 2] / 255f, record[k + 3] / 255f);
            }
        }

        bool invalidSlots = cls switch
        {
            94 => !hasNormals,
            95 => texCoords is not null,
            _ => texCoords is not null || hasNormals,
        };
        if (invalidSlots)
        {
            throw Fail("slot set does not match the class", pos);
        }

        if (cls == 96)
        {
            if (version >= 14 && ReadInt32(record, ref pos) is not (0 or 1))
            {
                throw Fail("point record flag is neither 0 nor 1", pos - 4);
            }

            CheckEnd(record, ref pos);
            return new GeometryRecord
            {
                IsLines = false,
                IsPoints = true,
                Vertices = vertices,
                Indices = [],
                LineIndices = [],
                Normals = null,
                PointColors = colors,
                Bounds = bounds,
            };
        }

        at = pos;
        int count = ReadInt32(record, ref pos);
        if (count <= 0)
        {
            throw Fail("primitive count is not positive", at);
        }

        int lengthsAt = pos;
        int[] lengths = ReadPlainArray(record, ref pos, count, version, "primitive lengths pass the end");
        long sum = 0;
        foreach (int length in lengths)
        {
            if (length < (lines ? 2 : 3))
            {
                throw Fail("primitive length is too short", lengthsAt);
            }

            sum += length;
        }

        int[] corners = [];
        if (!lines)
        {
            at = pos;
            int s = version >= 20 ? ReadInt32(record, ref pos) : 0;
            if (s < 0)
            {
                throw Fail("corner count is negative", at);
            }

            int cornersAt = pos;
            corners = s == 0 ? Enumerable.Range(0, n).ToArray() : ReadPlainArray(record, ref pos, s, version, "corners pass the end");
            if (Array.Exists(corners, c => c >= n))
            {
                throw Fail("corner index is outside the vertex array", cornersAt);
            }

            if (sum != corners.Length)
            {
                throw Fail("primitive lengths do not sum to the corner count", lengthsAt);
            }
        }
        else if (sum != n)
        {
            throw Fail("primitive lengths do not sum to the vertex count", lengthsAt);
        }

        CheckEnd(record, ref pos);
        return Primitives(lines, vertices, lengths, corners, normals, texCoords, colors, bounds);
    }

    private static Vector3d ReadFloatNormal(ReadOnlySpan<byte> entry, int offset)
    {
        float x = BinaryPrimitives.ReadSingleLittleEndian(entry);
        float y = BinaryPrimitives.ReadSingleLittleEndian(entry[4..]);
        float z = BinaryPrimitives.ReadSingleLittleEndian(entry[8..]);
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
        {
            throw Fail("normal is not finite", offset);
        }

        return new Vector3d(x, y, z).Normalize();
    }

    // [count x u16] from format version 75, [count x i32] before, then the zero pad to 4.
    private static int[] ReadPlainArray(ReadOnlySpan<byte> record, ref int pos, int count, int version, string rule)
    {
        int size = version >= 75 ? 2 : 4;
        if (count > (record.Length - pos) / size)
        {
            throw Fail(rule, pos);
        }

        var values = new int[count];
        for (int k = 0; k < count; k++)
        {
            int at = pos + size * k;
            values[k] = size == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(record[at..]) : BinaryPrimitives.ReadInt32LittleEndian(record[at..]);
            if (values[k] < 0)
            {
                throw Fail("array value is negative", at);
            }
        }

        pos += size * count;
        Pad(record, ref pos, 4);
        return values;
    }

    private static T[] DecodeTriangleIndices<T>(int[] corners, int[] lengths) where T : IBinaryInteger<T>
    {
        var indices = new T[3 * (corners.Length - (2 * lengths.Length))];
        int start = 0;
        int k = 0;
        foreach (int length in lengths)
        {
            for (int i = 0; i + 2 < length; i++)
            {
                // Corners are already in range. Swap the first two on odd triangles to preserve winding.
                T a = T.CreateTruncating(corners[start + i]);
                T b = T.CreateTruncating(corners[start + i + 1]);
                indices[k++] = i % 2 == 0 ? a : b;
                indices[k++] = i % 2 == 0 ? b : a;
                indices[k++] = T.CreateTruncating(corners[start + i + 2]);
            }

            start += length;
        }

        return indices;
    }

    // Source positions are binary32. Widening on access preserves the exact values and the render-vertex map.
    private sealed class FloatPositions(Vector3[] positions, int[]? map) : IReadOnlyList<Vector3d>
    {
        public int Count => map?.Length ?? positions.Length;

        public Vector3d this[int index]
        {
            get
            {
                var point = positions[map is null ? index : map[index]];
                return new Vector3d(point.X, point.Y, point.Z);
            }
        }

        public IEnumerator<Vector3d> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class NarrowIndices(ushort[] indices) : IReadOnlyList<int>
    {
        public int Count => indices.Length;
        public int this[int index] => indices[index];

        public IEnumerator<int> GetEnumerator()
        {
            foreach (ushort index in indices) yield return index;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private const int MaxSubdivision = 7;

    private static GeometryRecord ReadParametric(ReadOnlySpan<byte> record, int pos, bool hasSide, bool retainNormals)
    {
        int flagsOffset = pos;
        int flags = ReadInt32(record, ref pos);
        // A side repeats the subdivision code of its rims in both halves.
        int subdivision = flags & 0xFFFF;
        if (subdivision > MaxSubdivision || flags != (hasSide ? subdivision << 16 | subdivision : subdivision))
        {
            throw Fail($"unsupported parametric geometry flags {flags:X8}", flagsOffset);
        }
        Vector3d start = ReadParametricVector(record, ref pos);
        Vector3d end = hasSide ? ReadParametricVector(record, ref pos) : start;
        int basisOffset = pos;
        Vector3d u = ReadParametricVector(record, ref pos);
        Vector3d v = ReadParametricVector(record, ref pos);
        int radiusOffset = pos;
        double radius = ReadFiniteSingle(record, ref pos, "parametric radius is not finite");
        // A disk with code 1 can have an all-zero basis and radius. It then stores four primitives, like code 0.
        bool emptyDisk = !hasSide && flags == 1 && radius == 0 && u == Vector3d.Zero && v == Vector3d.Zero;
        if (flags == 0 || emptyDisk)
        {
            if (radius != 0 || start != end)
            {
                throw Fail("zero subdivision requires a zero radius and coincident centers", flagsOffset);
            }

            CheckEnd(record, ref pos);
            return ParametricAnchor(start, hasSide ? 8 : 4, isDisk: !hasSide, retainNormals);
        }

        if (radius <= 0)
        {
            throw Fail("parametric radius is not positive", radiusOffset);
        }

        CheckEnd(record, ref pos);
        const double basisTolerance = 1e-4;
        if (Math.Abs(u.LengthSquared - 1) > basisTolerance || Math.Abs(v.LengthSquared - 1) > basisTolerance ||
            Math.Abs(Vector3d.Dot(u, v)) > basisTolerance)
        {
            throw Fail("parametric basis is not orthonormal", basisOffset);
        }

        // Codes 1 to 3 give 8, 16 and 32 segments, and codes 4 to 7 give 32, 64, 128 and 256. The fragment's stored primitive
        // count is checked against the result.
        int segments = (subdivision < 4 ? 4 : 2) << subdivision;
        var source = new NwcRoundGeometry(!hasSide, start, end, u, v, radius);
        if (hasSide && start == end)
        {
            // The two rims coincide. The fragment still counts both triangles per segment.
            return ParametricAnchor(start, 2 * segments, isDisk: false, retainNormals, source);
        }

        var normal = Vector3d.Cross(u, v).Normalize();
        if (hasSide)
        {
            var axis = end - start;
            double alignment = Vector3d.Dot(normal, axis) / axis.Length;
            if (!double.IsFinite(alignment) || Math.Abs(alignment) < 1 - basisTolerance)
            {
                throw Fail("cylinder axis is not perpendicular to its cross section", basisOffset);
            }

            if (alignment < 0)
            {
                v = -v;
            }
        }

        var vertices = new Vector3d[segments + (hasSide ? segments : 1)];
        var normals = retainNormals ? new Vector3d[vertices.Length] : null;
        var indices = new int[segments * (hasSide ? 6 : 3)];
        for (int i = 0; i < segments; i++)
        {
            var (sin, cos) = Math.SinCos(Math.Tau * i / segments);
            var radial = u * cos + v * sin;
            var offset = radial * radius;
            vertices[i] = start + offset;
            int next = (i + 1) % segments;
            if (hasSide)
            {
                vertices[i + segments] = end + offset;
                if (normals is not null)
                    normals[i] = normals[i + segments] = radial.Normalize();
                int corner = 6 * i;
                indices[corner] = i;
                indices[corner + 1] = next;
                indices[corner + 2] = i + segments;
                indices[corner + 3] = next;
                indices[corner + 4] = next + segments;
                indices[corner + 5] = i + segments;
            }
            else
            {
                if (normals is not null)
                    normals[i] = normal;
                indices[3 * i] = segments;
                indices[3 * i + 1] = i;
                indices[3 * i + 2] = next;
            }
        }

        if (!hasSide)
        {
            vertices[segments] = start;
            if (normals is not null)
                normals[segments] = normal;
        }

        var radiusBounds = radius * new Vector3d(Math.Sqrt(u.X * u.X + v.X * v.X), Math.Sqrt(u.Y * u.Y + v.Y * v.Y),
            Math.Sqrt(u.Z * u.Z + v.Z * v.Z));
        var centers = new BoundingBox3d(start, start).Union(end);
        var bounds = new BoundingBox3d(centers.Min - radiusBounds, centers.Max + radiusBounds);
        // A sampled vertex and the analytic extent can round in opposite directions.
        foreach (var vertex in vertices)
        {
            bounds = bounds.Union(vertex);
        }

        // Disk fragment boxes can project the frame-aligned square. A cylinder's section
        // square can be rotated about its axis; its projection is bounded by sqrt(2) radii.
        Vector3d outerRadius;
        if (hasSide)
        {
            // The float32 centers can tilt the axis slightly against the stored basis, and the fragment box can follow either.
            var axis = (end - start).Normalize();
            var axisBounds = radius * new Vector3d(Math.Sqrt(axis.Y * axis.Y + axis.Z * axis.Z),
                Math.Sqrt(axis.X * axis.X + axis.Z * axis.Z), Math.Sqrt(axis.X * axis.X + axis.Y * axis.Y));
            outerRadius = Math.Sqrt(2) * new Vector3d(Math.Max(radiusBounds.X, axisBounds.X),
                Math.Max(radiusBounds.Y, axisBounds.Y), Math.Max(radiusBounds.Z, axisBounds.Z));
        }
        else
        {
            outerRadius = radius * new Vector3d(
                Math.Abs(u.X) + Math.Abs(v.X), Math.Abs(u.Y) + Math.Abs(v.Y), Math.Abs(u.Z) + Math.Abs(v.Z));
        }

        var outer = new BoundingBox3d(centers.Min - outerRadius, centers.Max + outerRadius);
        return new GeometryRecord
        {
            IsLines = false,
            Parametric = new(indices.Length / 3, bounds, outer, radiusBounds, radius, IsDisk: !hasSide, RoundGeometry: source),
            Vertices = vertices,
            Normals = normals,
            Indices = indices,
            LineIndices = [],
            Bounds = bounds,
        };
    }

    private static GeometryRecord ParametricAnchor(Vector3d center, int storedCount, bool isDisk, bool retainNormals, NwcRoundGeometry? source = null)
    {
        var point = new BoundingBox3d(center, center);
        return new GeometryRecord
        {
            IsLines = false,
            Vertices = [],
            Indices = [],
            LineIndices = [],
            Normals = retainNormals ? [] : null,
            Bounds = point,
            Parametric = new(storedCount, point, point, Vector3d.Zero, source?.Radius ?? 0, isDisk, source),
        };
    }

    private static Vector3d ReadParametricVector(ReadOnlySpan<byte> record, ref int pos)
    {
        const string nonFinite = "parametric geometry value is not finite";
        return new(ReadFiniteSingle(record, ref pos, nonFinite), ReadFiniteSingle(record, ref pos, nonFinite),
            ReadFiniteSingle(record, ref pos, nonFinite));
    }

    private static GeometryRecord ReadText(ReadOnlySpan<byte> record, int pos)
    {
        int lengthOffset = pos;
        int length = ReadInt32(record, ref pos);
        if (length < 0)
        {
            throw Fail("text byte length is negative", lengthOffset);
        }

        int start = pos;
        Skip(record, ref pos, length, "text passes the end");
        var bytes = record[start..pos];
        if (!Utf8.IsValid(bytes))
        {
            throw Fail("text is not valid UTF-8", start);
        }

        Pad(record, ref pos, 4);
        for (int i = 0; i < 6; i++)
        {
            ReadTextNumber(record, ref pos);
        }

        var min = new Vector3d(ReadTextNumber(record, ref pos), ReadTextNumber(record, ref pos), ReadTextNumber(record, ref pos));
        var max = new Vector3d(ReadTextNumber(record, ref pos), ReadTextNumber(record, ref pos), ReadTextNumber(record, ref pos));
        var bounds = new BoundingBox3d(min, max);
        if (bounds.IsEmpty)
        {
            throw Fail("text bounding box is inverted", pos - 24);
        }

        int style = ReadInt32(record, ref pos);
        CheckEnd(record, ref pos);
        return new GeometryRecord
        {
            IsLines = false,
            Text = Encoding.UTF8.GetString(bytes),
            TextStyleIndex = style,
            Vertices = [],
            Indices = [],
            LineIndices = [],
            Normals = null,
            Bounds = bounds,
        };
    }

    private static float ReadTextNumber(ReadOnlySpan<byte> record, ref int pos) =>
        ReadFiniteSingle(record, ref pos, "text geometry value is not finite");

    private static float ReadFiniteSingle(ReadOnlySpan<byte> record, ref int pos, string error)
    {
        float value = BitConverter.Int32BitsToSingle(ReadInt32(record, ref pos));
        return float.IsFinite(value) ? value : throw Fail(error, pos - 4);
    }

    private static void CheckEnd(ReadOnlySpan<byte> record, ref int pos, int alignment = 8)
    {
        Pad(record, ref pos, alignment);
        if (pos != record.Length)
        {
            throw Fail("record does not end at its TOC length", pos);
        }
    }

    private static int[] ReadLiteralCorners(ReadOnlySpan<byte> record, ref int pos, int count, int vertexCount)
    {
        if (count > (record.Length - pos) / 3)
        {
            throw Fail("literal corners pass the end", pos);
        }

        var corners = new int[count];
        for (int i = 0; i < count; i++)
        {
            int at = pos;
            if (ReadByte(record, ref pos) != 0xF0)
            {
                throw Fail("compact corner is not a literal", at);
            }

            int index = (ReadByte(record, ref pos) << 8) | ReadByte(record, ref pos);
            if (index >= vertexCount)
            {
                throw Fail("compact corner index is outside the vertex array", at);
            }

            corners[i] = index;
        }

        Pad(record, ref pos, 4);
        return corners;
    }

    private static Vector2 ReadUv(ReadOnlySpan<byte> data, int offset)
    {
        var uv = new Vector2(BinaryPrimitives.ReadSingleLittleEndian(data[offset..]),
            BinaryPrimitives.ReadSingleLittleEndian(data[(offset + 4)..]));
        if (!float.IsFinite(uv.X) || !float.IsFinite(uv.Y)) throw Fail("UV is not finite", offset);
        return uv;
    }

    private static Vector2[] MapUv(ReadOnlySpan<byte> record, ref int pos, int count, Vector2[] pairs) =>
        pairs.Length == count ? pairs : Array.ConvertAll(Tokens(record, ref pos, count, pairs.Length, false), i => pairs[i]);

    private static double ReadPackedUnit(ReadOnlySpan<byte> packed, ref long bit, int width)
    {
        if (width == 0) return 0;

        double value = 0;
        for (int remaining = width; remaining > 0;)
        {
            int available = 32 - (int)(bit & 31);
            int take = Math.Min(remaining, available);
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(packed[(4 * (int)(bit >> 5))..]);
            uint chunk = (word >> (available - take)) & (uint.MaxValue >> (32 - take));
            value = Math.ScaleB(value, take) + chunk;
            remaining -= take;
            bit += take;
        }
        return value / (Math.ScaleB(1, width) - 1);
    }

    /// <summary>
    /// TOKENS(count, fresh, axis), without the pad4 that follows it in a record.
    /// Runs introduce 0..fresh-1 once each, in order; axis codes decode to -1..-6.
    /// </summary>
    internal static int[] DecodeTokens(ReadOnlySpan<byte> data, ref int pos, int count, int fresh, bool axisCodes)
    {
        // One lead byte yields at most 64 values.
        if (count < 0 || count > 64L * (data.Length - pos))
        {
            throw Fail("token count passes the end", pos);
        }

        // Grow with the decoded output, so a crafted count allocates nothing beyond what the bytes decode to.
        var values = new int[Math.Min(count, data.Length - pos)];
        int n = 0, next = 0;
        while (n < count)
        {
            int at = pos;
            int b = ReadByte(data, ref pos);
            int add = b <= 0x3F ? b + 1 : b is >= 0x80 and <= 0xBF ? b - 0x7F : 1;
            if (add > count - n)
            {
                throw Fail("token passes the count", at);
            }

            if (n + add > values.Length)
            {
                Array.Resize(ref values, (int)Math.Min(count, Math.Max(n + add, 2L * values.Length)));
            }

            if (b <= 0x3F)
            {
                for (int i = 0; i < add; i++)
                {
                    values[n++] = next++;
                }
            }
            else if (b <= 0x7F)
            {
                values[n] = values[n - Distance(b - 0x40, n, at)];
                n++;
            }
            else if (b <= 0xBF)
            {
                if (n == 0)
                {
                    throw Fail("repeat has no previous value", at);
                }

                values.AsSpan(n, add).Fill(values[n - 1]);
                n += add;
            }
            else if (axisCodes && b is >= 0xD0 and <= 0xD5)
            {
                values[n++] = 0xCF - b;
            }
            else if (b is >= 0xE0 and <= 0xEF)
            {
                int d = ((b & 0x0F) << 8) | ReadByte(data, ref pos);
                values[n] = values[n - Distance(d, n, at)];
                n++;
            }
            else if (b == 0xF0)
            {
                int literal = ReadByte(data, ref pos) << 8;
                literal |= ReadByte(data, ref pos);
                if (literal >= next)
                {
                    throw Fail("literal is not below the next fresh value", at);
                }

                values[n++] = literal;
            }
            else
            {
                throw Fail("lead byte is undefined", at);
            }
        }

        if (next != fresh)
        {
            throw Fail("tokens do not introduce exactly the fresh values", pos);
        }

        return values;
    }

    /// <summary>
    /// PACKED(count, width): stream bit j is bit 31 - j%32 of little-endian word j/32 (MSB first);
    /// whole words are consumed and their unused tail bits must be 0. <paramref name="width"/> is 1..31.
    /// </summary>
    internal static int[] DecodePacked(ReadOnlySpan<byte> data, ref int pos, int count, int width)
    {
        int start = pos;
        SkipPacked(data, ref pos, count, width);
        var values = new int[count];
        ulong mask = (1UL << width) - 1;
        for (int k = 0; k < count; k++)
        {
            long bit = (long)k * width;
            int word = start + (4 * (int)(bit >> 5));

            // A value of at most 31 bits spans at most two words: read them as one MSB-first 64-bit window.
            ulong window = (ulong)BinaryPrimitives.ReadUInt32LittleEndian(data[word..]) << 32;
            if (word + 4 < pos)
            {
                window |= BinaryPrimitives.ReadUInt32LittleEndian(data[(word + 4)..]);
            }

            values[k] = (int)((window >> (64 - (int)(bit & 31) - width)) & mask);
        }

        return values;
    }

    /// <summary>Palette entry: three B-bit two's complement values, divided by 2^(B-1)-1, then normalised; all zero gives Zero.</summary>
    internal static Vector3d DecodePaletteEntry(int x, int y, int z, int bits)
    {
        int half = 1 << (bits - 1);
        double scale = half - 1;
        return new Vector3d(Signed(x) / scale, Signed(y) / scale, Signed(z) / scale).Normalize();

        int Signed(int v) => v >= half ? v - (2 * half) : v;
    }

    private static void SkipPacked(ReadOnlySpan<byte> data, ref int pos, long count, int width)
    {
        long bits = count * width;
        long words = (bits + 31) / 32;
        if (words > (data.Length - pos) / 4)
        {
            throw Fail("packed words pass the end", pos);
        }

        int last = pos + (4 * ((int)words - 1));
        int used = (int)(bits % 32);
        if (used != 0 && (BinaryPrimitives.ReadUInt32LittleEndian(data[last..]) & (uint.MaxValue >> used)) != 0)
        {
            throw Fail("unused packed bit is set", last);
        }

        pos += 4 * (int)words;
    }

    // shortcut: a record never yields more render vertices or corners than it has bytes (real records peak at 0.22 per byte); raise it if a real exporter writes denser records
    private static void CheckDensity(int count, ReadOnlySpan<byte> record, string rule, int at)
    {
        if (count > record.Length)
        {
            throw Fail(rule, at);
        }
    }

    private static int[] Tokens(ReadOnlySpan<byte> data, ref int pos, int count, int fresh, bool axisCodes)
    {
        int[] values = DecodeTokens(data, ref pos, count, fresh, axisCodes);
        Pad(data, ref pos, 4);
        return values;
    }

    private static int Distance(int d, int n, int at)
        => d >= 1 && d <= n ? d : throw Fail("back-reference distance is out of range", at);

    private static void ExpectId(int id, ref int nextId, int at)
    {
        // Slot objects take the next id in slot order; anything else (a back-reference included) never occurs.
        if (id != nextId++)
        {
            throw Fail("slot id is out of order", at);
        }
    }

    private static void Expect(ReadOnlySpan<byte> data, ref int pos, int expected, string rule)
    {
        int at = pos;
        if (ReadInt32(data, ref pos) != expected)
        {
            throw Fail(rule, at);
        }
    }

    private static void Pad(ReadOnlySpan<byte> data, ref int pos, int alignment)
    {
        while (pos % alignment != 0)
        {
            if (ReadByte(data, ref pos) != 0)
            {
                throw Fail("pad byte is not zero", pos - 1);
            }
        }
    }

    private static void Skip(ReadOnlySpan<byte> data, ref int pos, long bytes, string rule)
    {
        if (bytes > data.Length - pos)
        {
            throw Fail(rule, pos);
        }

        pos += (int)bytes;
    }

    private static int ReadInt32(ReadOnlySpan<byte> data, ref int pos)
    {
        if (data.Length - pos < 4)
        {
            throw Fail("unexpected end", pos);
        }

        int value = BinaryPrimitives.ReadInt32LittleEndian(data[pos..]);
        pos += 4;
        return value;
    }

    private static int ReadByte(ReadOnlySpan<byte> data, ref int pos)
    {
        if (pos >= data.Length)
        {
            throw Fail("unexpected end", pos);
        }

        return data[pos++];
    }

    private static InvalidDataException Fail(string rule, int offset) => new($"{rule} at +{offset}");
}
