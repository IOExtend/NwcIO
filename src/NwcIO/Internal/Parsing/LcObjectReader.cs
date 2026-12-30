using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;

namespace NwcIO.Internal.Parsing;

/// <summary>
/// Strict reader of one object-graph stream (docs/format-notes.md §2.2): little-endian primitives, f64 and i64 aligned to 8 from the stream
/// start, zero-padded UTF-8 strings, and pointers that are null, a back-reference to a finished object or a new object.
/// </summary>
internal sealed class LcObjectReader
{
    // shortcut: fixed cap on pointer nesting and expanded tree height, so parsing and the recursive tree walkers (MaterialParser, JsonExporter, diff, sets) cannot overflow the stack; raise it if a measured real tree comes near it
    public const int MaxNestingDepth = 256;

    private readonly byte[] _data;
    private readonly string _segment;
    private readonly int _firstId;

    // Index = id - _firstId; Body stays null until the object's body is finished.
    private ObjectTable<(int ClassId, object? Body)> _objects;
    private int _depth;

    // The new objects whose bodies are being read, outermost first; _depth entries are live.
    // Grows with nesting so a shallow stream does not reserve space for the depth cap.
    private (int ClassId, int Id, int BodyPosition)[] _open = [];

    // Replaces _objects when the caller names classes whose bodies can be read again.
    private readonly CompactObjects? _compact;

    // While a finished body is read again: the id its next new object took the first time. 0 otherwise.
    private int _againNext;

    /// <param name="rereadableClasses">Classes whose objects keep only a position, so a back-reference reads the body again; equal bodies of
    /// the other classes are kept once. Null keeps every body.</param>
    /// <param name="keepReferenced">Keeps the body that the first back-reference reads, so any number of them costs one more read, and
    /// keeps the bodies of the other classes without comparing them.</param>
    public LcObjectReader(byte[] data, string segment, int position = 0, int firstId = 100, int[]? rereadableClasses = null,
        bool keepReferenced = false)
    {
        _compact = rereadableClasses is null ? null : new CompactObjects(data, rereadableClasses, keepReferenced);
        _data = data;
        _segment = segment;
        _firstId = firstId;
        Position = position;
    }

    public int Position { get; private set; }

    public ReadOnlySpan<byte> Remaining => _data.AsSpan(Position);

    /// <summary>The id the next new object takes; inside a body, the body's own id is <c>Next - 1</c> until it reads a pointer.</summary>
    public int Next => _againNext != 0 ? _againNext : _firstId + ObjectCount;

    private int ObjectCount => _compact?.Count ?? _objects.Count;

    public int PeekInt32() => BinaryPrimitives.TryReadInt32LittleEndian(_data.AsSpan(Position), out int value)
        ? value : throw Fail("i32 passes the end of the data");

    public readonly record struct Checkpoint(int Position, int ObjectCount, int Depth);

    public Checkpoint Save() => new(Position, ObjectCount, _depth);

    // Only restore across complete pointer slots. Earlier object bodies must remain unchanged.
    public void Restore(Checkpoint start)
    {
        Position = start.Position;
        _depth = start.Depth;
        if (_compact is not null)
        {
            _compact.RemoveFrom(start.ObjectCount);
            return;
        }

        _objects.RemoveFrom(start.ObjectCount);
    }

    public bool NextIsPointer(int classId)
    {
        if (_data.Length - Position < 8)
        {
            return false;
        }

        var span = _data.AsSpan(Position);
        int lead = BinaryPrimitives.ReadInt32LittleEndian(span);
        int next = BinaryPrimitives.ReadInt32LittleEndian(span[4..]);
        if (lead == Next)
        {
            return next == classId;
        }

        if (lead != 1 || next < _firstId || next >= Next)
        {
            return false;
        }

        var reference = Find(next - _firstId);
        return reference.Finished && reference.ClassId == classId;
    }

    public bool NextWordsAre(ReadOnlySpan<int> words)
    {
        var remaining = Remaining;
        if (words.Length > remaining.Length / sizeof(int))
        {
            return false;
        }

        foreach (int word in words)
        {
            if (BinaryPrimitives.ReadInt32LittleEndian(remaining) != word)
            {
                return false;
            }

            remaining = remaining[sizeof(int)..];
        }

        return true;
    }

    public bool NextInt32IsEnd(int value)
    {
        int end = (Position + sizeof(int) + 7) & ~7;
        var remaining = _data.AsSpan(Position);
        return _data.Length == end
            && remaining.Length >= sizeof(int)
            && BinaryPrimitives.ReadInt32LittleEndian(remaining) == value
            && remaining[sizeof(int)..].IndexOfAnyExcept((byte)0) < 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4, "i32"));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float ReadSingle() => BinaryPrimitives.ReadSingleLittleEndian(Take(4, "f32"));

    public double ReadDouble()
    {
        Align8("f64");
        return BinaryPrimitives.ReadDoubleLittleEndian(Take(8, "f64"));
    }

    public long ReadInt64()
    {
        Align8("i64");
        return BinaryPrimitives.ReadInt64LittleEndian(Take(8, "i64"));
    }

    /// <summary>[len][UTF-8 bytes][zero pad to 4]; a length of -1 is null.</summary>
    public string? ReadString() => ReadString(decode: true);

    public void SkipString() => ReadString(decode: false);

    private string? ReadString(bool decode)
    {
        int length = ReadInt32();
        if (length == -1)
        {
            return null;
        }

        int start = Position;
        SkipPadded(length);
        var bytes = _data.AsSpan(start, length);
        if (Utf8.IsValid(bytes))
        {
            return decode ? Encoding.UTF8.GetString(bytes) : null;
        }

        // Some writers store UTF-16 surrogate code units as three-byte sequences in UTF-8 strings.
        byte[]? repaired = null;
        for (int i = 0; i < bytes.Length - 2; i++)
        {
            if (bytes[i] == 0xED && bytes[i + 1] is >= 0xA0 and <= 0xBF && bytes[i + 2] is >= 0x80 and <= 0xBF)
            {
                repaired ??= bytes.ToArray();
                "\uFFFD"u8.CopyTo(repaired.AsSpan(i));
                i += 2;
            }
        }

        if (repaired is not null && Utf8.IsValid(repaired))
        {
            return decode ? Encoding.UTF8.GetString(repaired) : null;
        }

        throw Fail("string is not valid UTF-8");
    }

    /// <summary>Skips <paramref name="length"/> bytes and the zero pad after them to a multiple of 4.</summary>
    public void SkipPadded(long length)
    {
        if (length < 0)
        {
            throw Fail($"byte length {length} is negative");
        }

        int remaining = _data.Length - Position;
        if (length > remaining || ((length + 3) & ~3) > remaining)
        {
            throw Fail($"{length} bytes pass the end of the data");
        }

        int end = Position + (int)length;
        int padded = (int)((length + 3) & ~3);
        if (_data.AsSpan(end, padded - (int)length).IndexOfAnyExcept((byte)0) >= 0)
        {
            throw Fail("pad after the bytes is not zero");
        }

        Position += padded;
    }

    /// <summary>Reads a count that is not negative and whose items, each at least <paramref name="minBytesPerItem"/> bytes, fit in the remaining data.</summary>
    public int ReadCount(int minBytesPerItem)
    {
        int count = ReadInt32();
        if (count < 0 || (long)count * minBytesPerItem > _data.Length - Position)
        {
            throw Fail($"count {count} is negative or exceeds the remaining bytes");
        }

        return count;
    }

    /// <summary>The hierarchy's implicit root (docs/format-notes.md §2.2): an id with no class and no body, never finished.</summary>
    public void ReadImplicitRoot()
    {
        int expected = Next;
        if (ReadInt32() != expected)
        {
            throw Fail($"implicit root id is not {expected}");
        }

        Add(0);
    }

    // Position is set instead of Body when the body has to be read again.
    private readonly record struct Reference(int ClassId, object? Body, int Position = 0)
    {
        public bool Finished => Body is not null || Position != 0;
    }

    private Reference Find(int index)
    {
        if (_compact is not null)
        {
            return _compact.Find(index);
        }

        var (classId, body) = _objects[index];
        return new Reference(classId, body);
    }

    private void Add(int classId)
    {
        if (_compact is not null)
        {
            _compact.Add();
        }
        else
        {
            _objects.Add((classId, null));
        }
    }

    private void Finish<T>(int index, int classId, in T body, int position)
    {
        if (_compact is not null)
        {
            _compact.Finish(index, classId, body, position);
        }
        else
        {
            _objects[index] = (classId, body);
        }
    }

    // Growing a single array copies millions of live pointers and needs both arrays at once.
    // Keep the first page directly in the reader. Only larger streams need a list of additional pages.
    private struct ObjectTable<T>
    {
        private const int PageSize = 4096;
        private T[]? _first;
        private List<T[]>? _additional;
        private int _capacity;

        public int Count { get; private set; }

        public readonly ref T this[int index]
        {
            get
            {
                var page = index < PageSize ? _first! : _additional![index / PageSize - 1];
                return ref page[index % PageSize];
            }
        }

        public void Add(T value)
        {
            if (Count == _capacity) Grow();
            this[Count++] = value;
        }

        private void Grow()
        {
            if (_capacity < PageSize)
            {
                Array.Resize(ref _first, _capacity == 0 ? 4 : _capacity * 2);
                _capacity = _first.Length;
                return;
            }

            (_additional ??= []).Add(new T[PageSize]);
            _capacity += PageSize;
        }

        public void RemoveFrom(int index)
        {
            while (Count > index)
                this[--Count] = default!;
        }
    }

    // One int per object: 0 while its body is unfinished, the position of a body to read again, or ~index of a kept body.
    private sealed class CompactObjects(byte[] data, int[] rereadableClasses, bool keepReferenced)
    {
        private ObjectTable<int> _slots;
        private readonly List<(int ClassId, object Body)> _kept = [];
        private readonly Dictionary<(int, object), int> _keptIndex = [];

        // Entries of _kept whose objects were removed.
        private readonly Stack<int> _free = [];

        public int Count => _slots.Count;

        public void Add() => _slots.Add(0);

        public void RemoveFrom(int index)
        {
            // Without sharing, every kept body belongs to one object.
            for (int i = index; keepReferenced && i < _slots.Count; i++)
            {
                if (_slots[i] < 0)
                {
                    _kept[~_slots[i]] = default;
                    _free.Push(~_slots[i]);
                }
            }

            _slots.RemoveFrom(index);
        }

        public void Finish<T>(int index, int classId, in T body, int position)
        {
            if (rereadableClasses.AsSpan().Contains(classId))
            {
                _slots[index] = position;
                return;
            }

            // Only retained bodies need an object. Replayable value types stay unboxed.
            object stored = body!;
            if (keepReferenced)
            {
                Keep(index, classId, stored);
                return;
            }

            if (!_keptIndex.TryGetValue((classId, stored), out int kept))
            {
                kept = _kept.Count;
                _kept.Add((classId, stored));
                _keptIndex.Add((classId, stored), kept);
            }

            _slots[index] = ~kept;
        }

        public void Referenced<T>(int index, int classId, in T body)
        {
            if (keepReferenced)
            {
                Keep(index, classId, body!);
            }
        }

        // Only an object that was referenced has a body to replace.
        public void Replace(int index, object body)
        {
            if (_slots[index] < 0)
            {
                _kept[~_slots[index]] = (_kept[~_slots[index]].ClassId, body);
            }
        }

        private void Keep(int index, int classId, object body)
        {
            if (_free.TryPop(out int kept))
            {
                _kept[kept] = (classId, body);
            }
            else
            {
                kept = _kept.Count;
                _kept.Add((classId, body));
            }

            _slots[index] = ~kept;
        }

        // The class word of a new object is directly before its body.
        public Reference Find(int index) => _slots[index] switch
        {
            0 => default,
            > 0 and int position => new Reference(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(position - sizeof(int))), null, position),
            int kept => new Reference(_kept[~kept].ClassId, _kept[~kept].Body),
        };
    }

    /// <summary>
    /// Reads a pointer slot (docs/format-notes.md §2.2): <c>0</c> null, <c>[1][id]</c> a finished object, <c>[Next][class]</c> a new object
    /// whose body <paramref name="readBody"/> reads from its class id. Only <paramref name="allowedClasses"/> may fill the slot.
    /// </summary>
    public T? ReadPointer<T>(
        ReadOnlySpan<int> allowedClasses,
        Func<int, T> readBody,
        bool allowNull = true,
        bool allowBackReference = true,
        string? slot = null)
        where T : class
    {
        TryReadPointer(allowedClasses, readBody, out var body, allowNull, allowBackReference, slot);
        return body;
    }

    // Write large values into the caller's slot. A null pointer has no body, even when T is a struct.
    public bool TryReadPointer<T>(
        ReadOnlySpan<int> allowedClasses,
        Func<int, T> readBody,
        out T? body,
        bool allowNull = true,
        bool allowBackReference = true,
        string? slot = null)
    {
        int lead = ReadInt32();
        if (lead == 0)
        {
            if (!allowNull)
                throw Fail(slot is null ? "null pointer in a slot that needs an object" : $"null pointer in {slot}");

            body = default;
            return false;
        }

        if (lead == 1)
        {
            if (!allowBackReference)
            {
                throw Fail("back-reference in a slot that needs a new object");
            }

            int id = ReadInt32();
            if (id < _firstId || id >= Next)
            {
                throw Fail($"back-reference to unknown id {id}");
            }

            var reference = Find(id - _firstId);
            if (!reference.Finished)
            {
                throw Fail($"back-reference to unfinished object {id}");
            }

            if (!allowedClasses.Contains(reference.ClassId))
            {
                throw Fail($"back-reference to class {reference.ClassId}, which this slot does not allow");
            }

            if (reference.Body is not null)
            {
                body = (T)reference.Body;
                return true;
            }

            body = ReadAgain(id, reference.Position, readBody);
            _compact!.Referenced(id - _firstId, reference.ClassId, body);
            return true;
        }

        if (lead != Next)
        {
            throw Fail($"pointer {lead} is neither 0, 1 nor the next id {Next}");
        }

        int newClass = ReadInt32();
        if (!allowedClasses.Contains(newClass))
        {
            throw Fail($"class {newClass}, which this slot does not allow");
        }

        if (_againNext != 0)
        {
            // The first read numbered, added and checked this object.
            _againNext++;
            body = readBody(newClass);
            return true;
        }

        if (_depth == MaxNestingDepth)
        {
            throw Fail($"nesting deeper than {MaxNestingDepth}");
        }

        int index = lead - _firstId;
        int bodyPosition = Position;
        if (_depth == _open.Length)
        {
            Array.Resize(ref _open, Math.Min(MaxNestingDepth, Math.Max(4, _open.Length * 2)));
        }

        _open[_depth] = (newClass, lead, bodyPosition);
        Add(newClass);
        _depth++;
        body = readBody(newClass);
        _depth--;
        Finish(index, newClass, body, bodyPosition);
        return true;
    }

    /// <summary>Reads the finished body at <paramref name="position"/> of the object <paramref name="id"/> again; objects in it keep their ids.</summary>
    public T ReadAgain<T>(int id, int position, Func<int, T> readBody)
    {
        var resume = (Position, _againNext);
        (Position, _againNext) = (position, id + 1);
        T body = readBody(BinaryPrimitives.ReadInt32LittleEndian(_data.AsSpan(position - sizeof(int))));
        (Position, _againNext) = resume;
        return body;
    }

    /// <summary>The kept body of a finished object, null when it was never referenced.</summary>
    public object? FindKept(int id) => Find(id - _firstId).Body;

    /// <summary>Exchanges the body that <see cref="FindKept"/> gives, when there is one.</summary>
    public void ReplaceKept(int id, object body) => _compact!.Replace(id - _firstId, body);

    /// <summary>Zero bytes up to the stream's alignment, then the end of the data.</summary>
    public void ReadEnd(int alignment = 8)
    {
        if (_data.Length != ((Position + alignment - 1) & ~(alignment - 1)))
        {
            throw Fail($"data does not end at the zero pad to a multiple of {alignment}");
        }

        if (_data.AsSpan(Position).IndexOfAnyExcept((byte)0) >= 0)
        {
            throw Fail("end pad is not zero");
        }

        Position = _data.Length;
    }

    /// <summary>An error that names the stream, the byte and the objects whose bodies were being read,
    /// innermost first, so a report from a file that cannot be shared still says which class broke.</summary>
    public InvalidDataException Fail(string rule)
    {
        if (_depth == 0)
        {
            return new($"{_segment} at byte {Position}: {rule}");
        }

        const int Shown = 3;
        var context = new StringBuilder();
        var (classId, id, body) = _open[_depth - 1];
        context.Append(CultureInfo.InvariantCulture, $" in class {classId} object {id} (body from byte {body})");
        for (int level = _depth - 2; level >= Math.Max(0, _depth - Shown); level--)
        {
            context.Append(CultureInfo.InvariantCulture, $", inside class {_open[level].ClassId} object {_open[level].Id}");
        }

        if (_depth > Shown)
        {
            int outer = _depth - Shown;
            context.Append(CultureInfo.InvariantCulture, $" and {outer} outer {(outer == 1 ? "object" : "objects")}");
        }

        return new($"{_segment} at byte {Position},{context}: {rule}");
    }

    private ReadOnlySpan<byte> Take(int length, string what)
    {
        if (_data.Length - Position < length)
        {
            throw Fail($"{what} passes the end of the data");
        }

        var span = _data.AsSpan(Position, length);
        Position += length;
        return span;
    }

    // Every read keeps the cursor at 0 or 4 mod 8, so one zero i32 is the whole pad.
    private void Align8(string what)
    {
        if (Position % 8 == 4 && ReadInt32() != 0)
        {
            throw Fail($"{what} alignment pad is not zero");
        }
    }
}
