using System.Collections;

namespace NwcIO.Internal.Parsing;

/// <summary>Stores validated record bytes and holds the decoded lists for the most recently accessed record.</summary>
internal sealed class GeometryScratchStore(Stream scratch, int normalBits)
{
    private readonly object _readLock = new();
    private byte[] _buffer = [];
    private CachedRecord? _cached;

    public GeometryRecord Write(GeometryRecord decoded, ReadOnlySpan<byte> bytes)
    {
        var key = new RecordKey(scratch.Position, bytes.Length);
        scratch.Write(bytes);
        return new GeometryRecord
        {
            IsLines = decoded.IsLines,
            IsPoints = decoded.IsPoints,
            IsParametric = decoded.IsParametric,
            HasReadOnlyVectorStorage = true,
            Text = decoded.Text,
            TextStyleIndex = decoded.TextStyleIndex,
            Bounds = decoded.Bounds,
            Vertices = StoreList(key, decoded.Vertices, static record => record.Vertices)!,
            Indices = StoreList(key, decoded.Indices, static record => record.Indices)!,
            LineIndices = StoreList(key, decoded.LineIndices, static record => record.LineIndices)!,
            Normals = StoreList(key, decoded.Normals, static record => record.Normals!),
            TexCoords = StoreList(key, decoded.TexCoords, static record => record.TexCoords!),
            LineColors = StoreList(key, decoded.LineColors, static record => record.LineColors!),
            PointColors = StoreList(key, decoded.PointColors, static record => record.PointColors!),
        };
    }

    private IReadOnlyList<T>? StoreList<T>(RecordKey key, IReadOnlyList<T>? list, Func<GeometryRecord, IReadOnlyList<T>> select)
    {
        if (list is null) return null;
        return list.Count == 0 ? list : new StoredList<T>(this, key, list.Count, select);
    }

    private GeometryRecord Read(RecordKey key)
    {
        if (Volatile.Read(ref _cached) is { } cached && cached.Key == key) return cached.Record;
        lock (_readLock)
        {
            if (_cached is { } current && current.Key == key) return current.Record;
            if (_buffer.Length < key.Length) _buffer = GC.AllocateUninitializedArray<byte>(key.Length);
            var bytes = _buffer.AsSpan(0, key.Length);
            scratch.Position = key.Offset;
            scratch.ReadExactly(bytes);
            // Write retained the bounds. Only the decoded lists are read from this replay.
            var decoded = GeometryRecordParser.Parse(bytes, normalBits, includePositionBounds: false);
            Volatile.Write(ref _cached, new CachedRecord(key, decoded));
            return decoded;
        }
    }

    private readonly record struct RecordKey(long Offset, int Length);
    private sealed record CachedRecord(RecordKey Key, GeometryRecord Record);

    private sealed class StoredList<T>(GeometryScratchStore store, RecordKey key, int count,
        Func<GeometryRecord, IReadOnlyList<T>> select) : IReadOnlyList<T>
    {
        public int Count => count;
        public T this[int index] => select(store.Read(key))[index];
        public IEnumerator<T> GetEnumerator() => select(store.Read(key)).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
