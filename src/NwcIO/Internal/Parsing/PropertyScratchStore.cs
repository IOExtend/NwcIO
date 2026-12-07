using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using NwcIO.Model;

namespace NwcIO.Internal.Parsing;

/// <summary>Stores one tab at a time and retains only the most recently requested records.</summary>
[SuppressMessage("Design", "CA1001", Justification = "The binary codecs leave the caller-owned stream open. Writes are flushed explicitly before returning the document.")]
internal sealed class PropertyScratchStore
{
    private const int MaxSharedNames = 1 << 16;
    private const int MaxSharedNameLength = 256;

    private readonly Stream _scratch;
    private readonly BinaryReader _reader;
    private readonly BinaryWriter _writer;
    private readonly object _readLock = new();
    private readonly Dictionary<(string Name, string? InternalName), int> _nameIds = [];
    private readonly List<(string Name, string? InternalName)> _names = [];
    private long _end;
    private StoredTab? _cachedTab;
    private NwcPropertyRecord[]? _cachedRecords;

    public PropertyScratchStore(Stream scratch)
    {
        if (!scratch.CanRead || !scratch.CanWrite || !scratch.CanSeek || scratch.Length != 0 || scratch.Position != 0)
            throw new ArgumentException("Property scratch must be an empty, readable, writable, seekable stream at position zero.", nameof(scratch));

        _scratch = scratch;
        _reader = new BinaryReader(scratch, Encoding.UTF8, leaveOpen: true);
        _writer = new BinaryWriter(scratch, Encoding.UTF8, leaveOpen: true);
    }

    public IReadOnlyList<NwcPropertyRecord> Store(string name, string? internalName, IReadOnlyList<NwcPropertyRecord> records)
    {
        if (records.Count == 0) return records;
        if (_scratch.Position != _end) _scratch.Position = _end;
        long start = _end;
        foreach (var record in records)
        {
            _writer.Write(record.FirstInt);
            _writer.Write((byte)record.ValueType);
            WriteName(record.Name, record.InternalName);
            WriteOptional(record.Value);
            if (record.ValueType == 15) _writer.Write(record.IntValue!.Value);
        }
        _end = _scratch.Position;
        return new StoredTab(this, name, internalName, start, records.Count);
    }

    public void Flush()
    {
        _writer.Flush();
        _nameIds.Clear();
        _nameIds.TrimExcess();
    }

    private void WriteName(string name, string? internalName)
    {
        var key = (name, internalName);
        if (!_nameIds.TryGetValue(key, out int id) && _names.Count < MaxSharedNames &&
            name.Length <= MaxSharedNameLength && (internalName?.Length ?? 0) <= MaxSharedNameLength)
        {
            id = _names.Count + 1;
            _names.Add(key);
            _nameIds.Add(key, id);
        }
        _writer.Write7BitEncodedInt(id);
        if (id != 0) return;
        _writer.Write(name);
        WriteOptional(internalName);
    }

    private void WriteOptional(string? value)
    {
        _writer.Write(value is not null);
        if (value is not null) _writer.Write(value);
    }

    private string? ReadOptional() => _reader.ReadBoolean() ? _reader.ReadString() : null;

    private NwcPropertyRecord[] Read(StoredTab tab)
    {
        lock (_readLock)
        {
            if (ReferenceEquals(_cachedTab, tab)) return _cachedRecords!;
            _scratch.Position = tab.Offset;
            var records = new NwcPropertyRecord[tab.Count];
            for (int i = 0; i < records.Length; i++)
            {
                int key = _reader.ReadInt32();
                int type = _reader.ReadByte();
                int nameId = _reader.Read7BitEncodedInt();
                var (name, internalName) = nameId == 0 ? (_reader.ReadString(), ReadOptional()) : _names[nameId - 1];
                records[i] = new NwcPropertyRecord
                {
                    FirstInt = key,
                    Tag = 52,
                    Name = name,
                    Class = tab.Name,
                    ValueType = type,
                    InternalName = internalName,
                    TabInternalName = tab.InternalName,
                    Value = ReadOptional(),
                    IntValue = type == 15 ? _reader.ReadInt64() : null,
                };
            }
            _cachedTab = tab;
            _cachedRecords = records;
            return records;
        }
    }

    private sealed class StoredTab(PropertyScratchStore store, string name, string? internalName, long offset, int count)
        : IReadOnlyList<NwcPropertyRecord>
    {
        public string Name => name;
        public string? InternalName => internalName;
        public long Offset => offset;
        public int Count => count;

        public NwcPropertyRecord this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
                return store.Read(this)[index];
            }
        }

        public IEnumerator<NwcPropertyRecord> GetEnumerator() =>
            ((IEnumerable<NwcPropertyRecord>)store.Read(this)).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
