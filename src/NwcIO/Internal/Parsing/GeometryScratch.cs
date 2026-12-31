using NwcIO.Model;

namespace NwcIO.Internal.Parsing;

/// <summary>The facts of a geometry record that the fragment link checks compare.</summary>
internal readonly record struct GeometryLink(
    BoundingBox3d Bounds, int PrimitiveCount, bool IsPointCloudReference, bool HasTriangles, bool HasText, ParametricFragment? Parametric);

/// <summary>
/// Keeps the bytes of validated geometry records in a temporary file and decodes them again on demand. Only the link facts, the file
/// positions and the most recently used records stay in memory. The file is deleted on disposal, unless the caller owns it.
/// </summary>
internal sealed class GeometryScratch : IDisposable
{
    private readonly Stream _file;
    private readonly long _cacheBytes;
    private readonly bool _retainNormals;
    private readonly bool _leaveOpen;
    private readonly int? _formatVersion;
    private readonly Dictionary<int, LinkedListNode<(int Index, GeometryRecord Record)>> _cached = [];
    private readonly LinkedList<(int Index, GeometryRecord Record)> _recent = new();

    // Collects small records before a write, then holds the record being read.
    private byte[] _buffer = new byte[64 * 1024];
    private int _pending;
    private long _cachedBytes;
    // Grows with the records that parse, because the record count comes from the file.
    private readonly List<Entry> _entries = [];
    private int _normalBits;
    private GeometryLayout _layout;

    /// <param name="file">An empty stream; one that this object owns must not buffer writes.</param>
    /// <param name="cacheBytes">Budget for decoded records. The current record is kept even when it is larger.</param>
    public GeometryScratch(Stream file, long cacheBytes, bool retainNormals, int? formatVersion, bool leaveOpen = false)
    {
        _file = file;
        _leaveOpen = leaveOpen;
        _cacheBytes = cacheBytes;
        _retainNormals = retainNormals;
        _formatVersion = formatVersion;
    }

    /// <summary>Creates a file in an existing directory that is deleted when it is closed.</summary>
    public static FileStream CreateFile(string directory)
    {
        // FileStream does not buffer: disposing it must not retry a failed write and hide the first error.
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Options = FileOptions.DeleteOnClose,
            BufferSize = 0,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(Path.Combine(directory, $"nwcio-{Guid.NewGuid():N}.tmp"), options);
    }

    public int Count => _entries.Count;

    public GeometryLink Link(int index) => _entries[index].Link;

    /// <summary>Starts a decoding attempt under one layout, replacing the records of a rejected attempt.</summary>
    public void Begin(int normalBits, GeometryLayout layout)
    {
        _entries.Clear();
        _normalBits = normalBits;
        _layout = layout;
        _pending = 0;
        _file.Position = 0;
    }

    /// <summary>Adds the next record of the store.</summary>
    public void Write(GeometryRecord record, ReadOnlySpan<byte> bytes)
    {
        _entries.Add(new Entry(record.Link, _file.Position + _pending, bytes.Length, DecodedBytes(record)));
        if (record.IsPointCloudReference)
        {
            return; // Its fragments are skipped, so it is never read back.
        }

        if (bytes.Length > _buffer.Length - _pending)
        {
            Flush();
        }

        if (bytes.Length > _buffer.Length)
        {
            _file.Write(bytes);
            return;
        }

        bytes.CopyTo(_buffer.AsSpan(_pending));
        _pending += bytes.Length;
    }

    /// <summary>Writes out the collected records. Required after the last <see cref="Write"/> and before <see cref="Read"/>.</summary>
    public void Flush()
    {
        _file.Write(_buffer.AsSpan(0, _pending));
        _pending = 0;
    }

    public GeometryRecord Read(int index)
    {
        if (_cached.TryGetValue(index, out var node))
        {
            _recent.Remove(node);
            _recent.AddFirst(node);
            return node.Value.Record;
        }

        // Make room first, so the cache and the new record do not add up.
        var entry = _entries[index];
        while (_recent.Last is { } oldest && _cachedBytes > _cacheBytes - entry.DecodedBytes)
        {
            _recent.RemoveLast();
            _cached.Remove(oldest.Value.Index);
            _cachedBytes -= _entries[oldest.Value.Index].DecodedBytes;
        }

        if (_buffer.Length < entry.Length)
        {
            _buffer = GC.AllocateUninitializedArray<byte>(entry.Length);
        }

        var bytes = _buffer.AsSpan(0, entry.Length);
        _file.Position = entry.Offset;
        _file.ReadExactly(bytes);
        var record = GeometryRecordParser.Parse(bytes, _normalBits, compact: false, _layout, _formatVersion, _retainNormals);
        _cached.Add(index, _recent.AddFirst((index, record)));
        _cachedBytes += entry.DecodedBytes;
        return record;
    }

    public void Dispose()
    {
        if (!_leaveOpen) _file.Dispose();
    }

    // An upper estimate of the arrays a decoded record holds, plus its objects and cache entry.
    private static long DecodedBytes(GeometryRecord record) =>
        512 + (24L * record.Vertices.Count) + (4L * record.Indices.Count) + (4L * record.LineIndices.Length)
        + (24L * (record.Normals?.Length ?? 0)) + (8L * (record.TexCoords?.Length ?? 0))
        + (16L * ((record.LineColors?.Length ?? 0) + (record.PointColors?.Length ?? 0))) + (2L * (record.Text?.Length ?? 0));

    private readonly record struct Entry(GeometryLink Link, long Offset, int Length, long DecodedBytes);
}
