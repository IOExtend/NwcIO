using System.Buffers;
using System.IO.Compression;
using NwcIO.Model;

namespace NwcIO.Internal.Container;

internal sealed class NativeCacheGeometryWriter : IDisposable
{
    private const int ChunkSize = 65536;
    private const string SegmentName = @"cache\LcOpNwdGeometry";
    private readonly NativeCacheBinaryWriter _segment = new();
    private readonly List<int> _chunkLengths = [];
    private byte[]? _pending;
    private int _used;

    public NativeCacheGeometryWriter() => _segment.Write(ChunkSize);

    public static (byte[] Data, BoundingBox3d Bounds, int PrimitiveCount) WriteMesh(NwcMesh mesh, double feetPerUnit)
    {
        bool points = mesh.IsPointSet;
        bool lines = mesh.LineIndices.Count != 0;
        IReadOnlyList<int> indices = lines ? mesh.LineIndices : mesh.Indices;
        int vertexCount = points ? mesh.Vertices.Count : indices.Count;
        int verticesPerPrimitive = points ? 1 : lines ? 2 : 3;
        if (vertexCount == 0 || vertexCount % verticesPerPrimitive != 0 ||
            (points && indices.Count != 0) || (lines && mesh.Indices.Count != 0))
            throw new ArgumentException("Native NWC output requires one nonempty triangle, line or point set per mesh.", nameof(mesh));
        if (mesh.PointColors is { } pointColors && (!points || pointColors.Count != mesh.Vertices.Count))
            throw new ArgumentException("Native NWC point colors must match the source point count.", nameof(mesh));
        if (mesh.LineColors is { } lineColors && (!lines || lineColors.Count != mesh.Vertices.Count))
            throw new ArgumentException("Native NWC line colors must match the source vertex count.", nameof(mesh));

        using var record = new NativeCacheBinaryWriter();
        // Only triangles need the rounded positions again to compute face normals.
        Vector3d[]? vertices = points || lines ? null : new Vector3d[vertexCount];
        var min = new Vector3d(double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity);
        var max = new Vector3d(double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity);
        record.Write(100);
        record.Write(points ? 96 : lines ? 95 : 94);
        record.Write(101);
        record.Write(60);
        record.Write(vertexCount);
        record.Write(checked(3 * vertexCount));
        for (int i = 0; i < vertexCount; i++)
        {
            int index = points ? i : indices[i];
            if ((uint)index >= (uint)mesh.Vertices.Count)
                throw new ArgumentException("A native NWC index is outside its vertex buffer.", nameof(mesh));

            Vector3d position = mesh.Vertices[index] * feetPerUnit;
            float x = (float)position.X, y = (float)position.Y, z = (float)position.Z;
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                throw new ArgumentException("A native NWC vertex is outside the finite single-precision range.", nameof(mesh));

            record.Write(x);
            record.Write(y);
            record.Write(z);
            if (vertices is not null)
                vertices[i] = new(x, y, z);
            min = new(Math.Min(min.X, x), Math.Min(min.Y, y), Math.Min(min.Z, z));
            max = new(Math.Max(max.X, x), Math.Max(max.Y, y), Math.Max(max.Z, z));
        }

        int primitiveCount = vertexCount / verticesPerPrimitive;
        record.Write(0); // UV slot
        if (vertices is null)
        {
            record.Write(0); // Normal slot
            WriteColors(record, points ? mesh.PointColors : mesh.LineColors, points ? null : indices);
            if (points)
                record.Write(0); // Point record flag
            else
                WritePrimitiveLengths(record, primitiveCount, 2);
            return (record.Finish(), new(min, max), primitiveCount);
        }

        record.Write(102);
        record.Write(100);
        record.Write(-vertexCount);
        record.Write(vertexCount);
        uint pendingWord = 0;
        bool highHalf = true;
        for (int i = 0; i < vertexCount; i += 3)
        {
            Vector3d normal = Vector3d.Cross(vertices[i + 1] - vertices[i], vertices[i + 2] - vertices[i]).Normalize();
            ushort x = PackNormal(normal.X), y = PackNormal(normal.Y), z = PackNormal(normal.Z);
            for (int corner = 0; corner < 3; corner++)
            {
                WriteNormal(x);
                WriteNormal(y);
                WriteNormal(z);
            }
        }

        if (!highHalf)
            record.Write(pendingWord);

        record.Write(0); // colour slot
        // Each triangle is an independent strip with three render vertices in index order.
        WritePrimitiveLengths(record, primitiveCount, 3);
        record.Write(0); // Corner vertices are already in strip order.
        return (record.Finish(), new(min, max), primitiveCount);

        void WriteNormal(ushort part)
        {
            if (highHalf)
                pendingWord = (uint)part << 16;
            else
                record.Write(pendingWord | part);
            highHalf = !highHalf;
        }
    }

    private static void WriteColors(NativeCacheBinaryWriter record, IReadOnlyList<RgbaColor>? colors, IReadOnlyList<int>? indices)
    {
        if (colors is null)
        {
            record.Write(0);
            return;
        }

        record.Write(102);
        record.Write(58);
        record.Write(5634);
        int count = indices?.Count ?? colors.Count;
        record.Write(-count);
        record.Write(count);
        for (int i = 0; i < count; i++)
        {
            var color = colors[indices?[i] ?? i];
            record.Write(PackColor(color.A));
            record.Write(PackColor(color.B));
            record.Write(PackColor(color.G));
            record.Write(PackColor(color.R));
        }

        static byte PackColor(float channel) =>
            float.IsFinite(channel) && channel is >= 0 and <= 1
                ? (byte)Math.Round(channel * 255)
                : throw new ArgumentException("Native NWC vertex color channels must be finite and between 0 and 1.");
    }

    private static void WritePrimitiveLengths(NativeCacheBinaryWriter record, int count, int length)
    {
        record.Write(count);
        record.Write(2);
        record.Write(count);
        uint packed = 0x55555555u * (uint)length;
        for (int i = 0; i < count / 16; i++)
            record.Write(packed);
        if (count % 16 != 0)
            record.Write(packed & (uint.MaxValue << (32 - 2 * (count % 16))));
    }

    // Record boundaries are independent of zlib boundaries. Only partial chunks need a buffer.
    public void Write(ReadOnlySpan<byte> record)
    {
        while (!record.IsEmpty)
        {
            if (_used == 0 && record.Length >= ChunkSize)
            {
                WriteChunk(record[..ChunkSize]);
                record = record[ChunkSize..];
                continue;
            }

            _pending ??= ArrayPool<byte>.Shared.Rent(ChunkSize);
            int count = Math.Min(record.Length, ChunkSize - _used);
            record[..count].CopyTo(_pending.AsSpan(_used));
            _used += count;
            record = record[count..];
            if (_used == ChunkSize)
            {
                WriteChunk(_pending.AsSpan(0, _used));
                _used = 0;
            }
        }
    }

    private void WriteChunk(ReadOnlySpan<byte> data)
    {
        // The compressed geometry contributes to the cache identity. Feed zlib one whole chunk
        // per write as before; splitting the input at record boundaries can change its output.
        long start = _segment.BaseStream.Position;
        using (var zlib = new ZLibStream(_segment.BaseStream, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(data);
        _chunkLengths.Add(checked((int)(_segment.BaseStream.Position - start)));
    }

    public NativeCacheSegment BuildSegment(IReadOnlyList<int> recordLengths)
    {
        if (_used != 0)
            WriteChunk(_pending.AsSpan(0, _used));

        using var toc = new NativeCacheBinaryWriter();
        toc.Write(recordLengths.Count);
        toc.Write(_chunkLengths.Count);
        foreach (int length in _chunkLengths)
            toc.Write(length);
        foreach (int length in recordLengths)
            toc.Write(length);
        byte[] compressedToc = NativeCacheContainerWriter.Compress(toc.Finish());
        _segment.Write(compressedToc);
        return new(SegmentName, ((MemoryStream)_segment.BaseStream).ToArray(), PrefixBytes: 4, TocBytes: compressedToc.Length);
    }

    public void Dispose()
    {
        if (_pending is not null)
        {
            ArrayPool<byte>.Shared.Return(_pending);
            _pending = null;
        }
        _segment.Dispose();
    }

    private static ushort PackNormal(double value) => unchecked((ushort)(short)Math.Round(value * 32767));
}
