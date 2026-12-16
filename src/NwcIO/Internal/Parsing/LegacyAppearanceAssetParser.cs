namespace NwcIO.Internal.Parsing;

/// <summary>Consumes legacy class-182 typed appearance assets without treating their unsupported styling as a material.</summary>
internal static class LegacyAppearanceAssetParser
{
    private static readonly object MetadataOnly = new();
    private static ReadOnlySpan<int> AssetClass => [182];
    private static ReadOnlySpan<int> SchemaClass => [183];

    public static object ReadAsset(LcObjectReader reader, Func<int, object> readBody)
    {
        reader.SkipString(); // asset-library id
        reader.SkipString(); // asset type
        int count = reader.ReadCount(24);
        for (int i = 0; i < count; i++) ReadProperty(reader, readBody);

        reader.ReadPointer(SchemaClass, readBody);
        reader.SkipPadded(16); // GUID
        ReadStringList(reader);
        ReadStringList(reader);
        ReadStringList(reader);
        reader.SkipString();
        reader.SkipString();
        reader.SkipString();
        return MetadataOnly;
    }

    public static object ReadSchema(LcObjectReader reader, Func<int, object> readBody)
    {
        reader.SkipString();
        reader.SkipString();
        reader.SkipString();
        reader.ReadPointer(SchemaClass, readBody);
        return MetadataOnly;
    }

    private static void ReadProperty(LcObjectReader reader, Func<int, object> readBody)
    {
        int type = reader.ReadInt32();
        reader.ReadInt32();
        reader.SkipString();
        int choices = reader.ReadCount(type is 9 or 15 ? 8 : 0);
        reader.ReadInt32();
        int connections = reader.ReadCount(8);
        for (int i = 0; i < connections; i++)
        {
            reader.ReadPointer(AssetClass, readBody, allowNull: false, slot: "class-182 property connection");
        }

        switch (type)
        {
            case 2:
            case 6:
                reader.ReadInt32();
                break;
            case 4:
                for (int i = 0; i < 4; i++) reader.ReadDouble();
                break;
            case 8:
                reader.ReadDouble();
                break;
            case 9:
                for (int i = 0; i < choices; i++) reader.ReadDouble();
                break;
            case 10:
            case 12:
                reader.SkipString();
                break;
            case 11: // Entire value is in the connections.
                break;
            case 15:
                reader.ReadInt32(); // Selected enum value.
                for (int i = 0; i < choices; i++)
                {
                    reader.ReadInt32();
                    reader.SkipString();
                }
                break;
            case 16:
                // shortcut: only a zero word is documented by #310; extend when a nonzero encoding is verified.
                if (reader.ReadInt32() != 0)
                {
                    throw reader.Fail("unsupported nonzero class-182 property type 16 value");
                }
                break;
            default:
                throw reader.Fail($"unsupported class-182 property type {type}");
        }
    }

    private static void ReadStringList(LcObjectReader reader)
    {
        int count = reader.ReadCount(4);
        for (int i = 0; i < count; i++) reader.SkipString();
    }
}
