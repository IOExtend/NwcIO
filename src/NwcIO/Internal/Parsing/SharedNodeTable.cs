using System.Buffers.Binary;

namespace NwcIO.Internal.Parsing;

/// <summary>Material and font objects referenced by index across model streams.</summary>
internal sealed class SharedNodeTable(byte[] data, bool readTextures)
{
    private sealed record Entry(int ClassId, string? Texture);
    private Entry?[]? _entries;
    private static ReadOnlySpan<int> Classes => [102, 185];

    public bool HasIndex(int index) => BinaryPrimitives.TryReadInt32LittleEndian(data, out int count) && index >= 0 && index < count;

    public bool TryReadMaterial(LcObjectReader reader, out string? texture)
    {
        texture = null;
        int index = reader.PeekInt32();
        if (index < 1 || reader.NextIsPointer(185))
        {
            return false;
        }

        // 2 to 99 can only be shared indices. 1 also starts a back-reference, which the caller (class 182) and the check above
        // (class 185) take first when its id is a finished asset; 100 and up can also be new object IDs.
        if ((index is 1 or >= 100) && !HasIndex(index))
        {
            return false;
        }

        reader.ReadInt32();
        _entries ??= ReadEntries();
        if (index >= _entries.Length)
        {
            throw reader.Fail($"material shared index {index} is outside LcOpSharedNodes");
        }

        var entry = _entries[index];
        if (entry is not null && entry.ClassId != 185)
        {
            throw reader.Fail($"material shared index {index} refers to class {entry.ClassId}");
        }

        texture = entry?.Texture;
        return true;
    }

    private Entry?[] ReadEntries()
    {
        var reader = new LcObjectReader(data, "LcOpSharedNodes");
        var entries = new Entry?[reader.ReadCount(4)];
        for (int i = 0; i < entries.Length; i++)
        {
            entries[i] = (Entry?)reader.ReadPointer(Classes, cls => cls == 185
                ? new Entry(cls, HierarchyParser.ReadMaterialJson(reader, readTextures) as string)
                : ReadFont(reader));
        }

        reader.ReadEnd();
        return entries;
    }

    // Class 102 stores the font name, one aligned double and four 32-bit fields.
    private static Entry ReadFont(LcObjectReader reader)
    {
        reader.ReadString();
        if (!double.IsFinite(reader.ReadDouble()))
        {
            throw reader.Fail("class-102 font value is not finite");
        }

        for (int i = 0; i < 4; i++)
        {
            reader.ReadInt32();
        }

        return new Entry(102, null);
    }
}
