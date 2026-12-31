using NwcIO.Model;

namespace NwcIO.Internal.Parsing;

internal readonly record struct NativeViewReview(
    IReadOnlyList<int>? Hidden, IReadOnlyList<int>? Required,
    IReadOnlyDictionary<int, RgbaColor>? Appearance, bool Unsupported)
{
    /// <param name="data">The saved-views stream.</param>
    /// <param name="start">Where the overrides of one view start.</param>
    /// <param name="remainingBytes">Bytes that this and later views may still read as overrides; none are read once it is used up.</param>
    internal static NativeViewReview Read(byte[] data, int start, ref long remainingBytes)
    {
        if (start > data.Length - 8) return default;
        if (remainingBytes <= 0) return new(null, null, null, true);
        var reader = new LcObjectReader(data, "saved-view overrides", start);
        if (reader.ReadInt32() != 0) return new(null, null, null, true);
        int count = reader.ReadInt32();
        if (count == 0) return default;
        if (count is < 0 or > 2) return new(null, null, null, true);

        IReadOnlyList<int>? hidden = null, required = null;
        Dictionary<int, RgbaColor>? appearance = null;
        try
        {
            for (int i = 0; i < count; i++)
            {
                reader.ReadPointer([89], _ =>
                {
                    switch (reader.ReadString())
                    {
                        case "LcOpShadOverridesElement" when hidden is null:
                            hidden = ReadNodeIds(reader);
                            required = ReadNodeIds(reader);
                            break;
                        case "LcOpShadFragMaterialElement" when appearance is null:
                            appearance = ReadAppearance(reader);
                            break;
                        default:
                            throw reader.Fail("unrecognized saved-view override element");
                    }
                    return new object();
                }, allowNull: false, allowBackReference: false);
            }
            return new(hidden, required, appearance, false);
        }
        catch (InvalidDataException)
        {
            return new(hidden, required, appearance, true);
        }
        finally
        {
            remainingBytes -= reader.Position - start;
        }
    }

    // The lists grow as they are read: a malformed list must not reserve memory for its declared count.
    private static List<int> ReadNodeIds(LcObjectReader reader)
    {
        int count = reader.ReadCount(sizeof(int));
        var ids = new List<int>();
        for (int i = 0; i < count; i++) ids.Add(ReadNodeId(reader));
        return ids;
    }

    private static int ReadNodeId(LcObjectReader reader)
    {
        int id = reader.ReadInt32();
        return id >= 0 ? id : throw reader.Fail("negative node index");
    }

    private static Dictionary<int, RgbaColor> ReadAppearance(LcObjectReader reader)
    {
        int paletteCount = reader.ReadCount(8);
        var palette = new List<RgbaColor>();
        bool hasSharedAppearance = false;
        for (int i = 0; i < paletteCount; i++)
        {
            reader.TryReadPointer([55], _ =>
            {
                int flags = reader.ReadInt32();
                if (flags is not (17 or 49)) throw reader.Fail("unrecognized saved-view appearance flags");
                reader.TryReadPointer([54], _ =>
                {
                    Span<float> values = stackalloc float[14];
                    for (int j = 0; j < values.Length; j++) values[j] = reader.ReadSingle();
                    if (values[3] is not (>= 0 and <= 1) || values[4] is not (>= 0 and <= 1) ||
                        values[5] is not (>= 0 and <= 1) || values[13] is not (>= 0 and <= 1))
                    {
                        throw reader.Fail("invalid saved-view diffuse color or transparency");
                    }
                    return new RgbaColor(values[3], values[4], values[5], 1 - values[13]);
                }, out RgbaColor color, allowNull: false);
                if (flags == 49)
                {
                    if (reader.ReadInt32() <= 0 || reader.ReadInt32() != 0)
                        throw reader.Fail("unrecognized saved-view shared appearance reference");
                    hasSharedAppearance = true;
                }
                return color;
            }, out RgbaColor look, allowNull: false);
            palette.Add(look);
        }

        int count = reader.ReadCount(8);
        if (hasSharedAppearance && reader.ReadInt32() != 0)
            throw reader.Fail("unrecognized saved-view appearance table header");
        var appearance = new Dictionary<int, RgbaColor>();
        for (int i = 0; i < count; i++)
        {
            int node = ReadNodeId(reader);
            int material = reader.ReadInt32();
            if ((uint)material >= (uint)palette.Count || !appearance.TryAdd(node, palette[material]))
                throw reader.Fail("invalid saved-view appearance index");
        }
        return appearance;
    }

    private const string MissingNodes = "document visibility references missing nodes";

    internal static void ApplyDocumentVisibility(byte[] data, NwcNode root)
    {
        var (reader, hidden) = ReadOverrides(data);
        var pending = new Stack<NwcNode>();
        var resolved = new List<(NwcNode Node, bool Hidden)>(hidden.Count);
        pending.Push(root);
        while (pending.TryPop(out var node) && hidden.Count > 0)
        {
            if (hidden.Remove(node.Id, out bool value)) resolved.Add((node, value));
            foreach (var child in node.Children) pending.Push(child);
        }
        if (hidden.Count != 0) throw reader.Fail(MissingNodes);
        foreach (var (node, value) in resolved) node.IsHidden = value;
    }

    /// <summary>The overrides by preorder node index, for a tree of <paramref name="nodeCount"/> nodes that is not built.</summary>
    internal static IReadOnlyDictionary<int, bool> ReadDocumentVisibility(byte[] data, long nodeCount)
    {
        var (reader, hidden) = ReadOverrides(data);
        return hidden.Keys.All(index => index < nodeCount) ? hidden : throw reader.Fail(MissingNodes);
    }

    private static (LcObjectReader Reader, Dictionary<int, bool> Hidden) ReadOverrides(byte[] data)
    {
        var reader = new LcObjectReader(data, "LcOpShadOverridesElement");
        int count = reader.ReadCount(8);
        var hidden = new Dictionary<int, bool>(count);
        for (int i = 0; i < count; i++)
        {
            int index = ReadNodeId(reader);
            int flags = reader.ReadInt32();
            if ((flags & 1) != 0 && !hidden.TryAdd(index, (flags & 256) != 0))
                throw reader.Fail("duplicate node visibility override");
        }
        if (reader.ReadInt32() != 0) throw reader.Fail("unrecognized document visibility trailer");
        reader.ReadEnd();
        return (reader, hidden);
    }
}
