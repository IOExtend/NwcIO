using System.Buffers.Binary;
using System.Text;
using NwcIO.Internal.Container;
using NwcIO.Model;

namespace NwcIO.Internal.Parsing;

/// <summary>
/// Parses the partition-0 header stream (kind <see cref="NwcStreamKind.PartitionHeader"/>):
/// [int64 7][len-prefixed source path, -1 for null][zero pad to 4][int32 -1][zero pad to 8 from the stream start]
/// [int64 timestamp][int64 source size][len-prefixed loader plugin][zero pad to 4]
/// followed by export options (partially decoded). It stops at the first unexpected field.
/// </summary>
internal static class PartitionHeaderParser
{
    internal const string WriterUnitPrefix = "IOExtend.NwcWriter.LengthUnit/1:";

    public static NwcFileInfo Parse(LcRawStream stream, bool readWriterUnit = false) => Parse(stream.Data, readWriterUnit, sourceOnly: false, out _);

    /// <summary>Reads only the source path and its timestamp, which come first in the header. <paramref name="complete"/>
    /// is false when the header stopped before those fields, as a prefix of it may.</summary>
    public static NwcFileInfo ParseSource(byte[] data, out bool complete) =>
        Parse(data, readWriterUnit: false, sourceOnly: true, out complete);

    /// <summary>How many bytes from the start the source path and its time take, judged from the path's length prefix
    /// at offset 8: [int64 7][int32 length][path][pad to 4][int32 -1][pad to 8][int64 time][int64 size].</summary>
    public static long SourceBytes(byte[] prefix)
    {
        long path = prefix.Length >= 12 ? Math.Max(0, BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(8))) : 0;
        return 8 + 4 + path + 3 + 4 + 4 + 16;
    }

    /// <summary>The source and loader that NwcIO writes into a header when it is given no source.</summary>
    internal const string PlaceholderSource = "Model.rvt";
    internal const string PlaceholderLoader = "LcOpRevitExport";

    /// <summary>Whether a header holds the source and loader that NwcIO writes when it is given no source, so it
    /// records no real source file. A Navisworks export records the source with its folder.</summary>
    public static bool IsWriterPlaceholder(NwcFileInfo info) =>
        info.SourcePath == PlaceholderSource && info.LoaderPlugin == PlaceholderLoader;

    /// <summary>How many bytes from the start the source record and a loader name as long as the placeholder's take.</summary>
    public static long PlaceholderBytes(byte[] prefix) => SourceBytes(prefix) + 4 + ((PlaceholderLoader.Length + 3) & ~3);

    /// <summary>The source a header records for the check against a link: its source path, or null when it records
    /// none or only the writer's placeholder. <paramref name="data"/> must hold the whole source record, and the loader
    /// name too when the path is the placeholder's.</summary>
    public static string? CheckedSource(byte[] data, NwcFileInfo source) =>
        source.SourcePath == PlaceholderSource && IsWriterPlaceholder(Parse(data, readWriterUnit: false, sourceOnly: false, out _))
            ? null
            : source.SourcePath;

    private static NwcFileInfo Parse(byte[] data, bool readWriterUnit, bool sourceOnly, out bool sourceComplete)
    {
        sourceComplete = false;
        var info = new NwcFileInfo();
        int pos = 8; // skip int64 marker

        string? path = null;
        bool padded = true;
        if (pos + 4 <= data.Length && BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos)) == -1)
        {
            pos += 4;   // a null path, as a null string elsewhere in the format
        }
        else if (!TryReadLengthPrefixedString(data, ref pos, out path, out padded))
        {
            return info;
        }

        info.SourcePath = path;
        if (!padded || pos + 4 > data.Length || BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos)) != -1)
        {
            return info;
        }

        pos += 4;
        if (pos % 8 == 4)
        {
            if (pos + 4 > data.Length || BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos)) != 0)
            {
                return info;
            }

            pos += 4;
        }

        // [int64 timestamp][int64 source size]
        if (pos + 16 > data.Length)
        {
            return info;
        }

        long seconds = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(pos));
        if (seconds is > 0 and <= 253402300799)
        {
            info.SourceTimestampUtc = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
        }

        sourceComplete = true;
        info.SourceRecordComplete = true;
        if (sourceOnly)
        {
            return info;
        }

        long sourceSize = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(pos + 8));
        if (sourceSize >= 0)
        {
            info.SourceByteSize = sourceSize;
        }

        pos += 16;

        if (!TryReadLengthPrefixedString(data, ref pos, out var plugin, out padded))
        {
            return info;
        }

        info.LoaderPlugin = plugin!.TrimEnd('\0');
        if (padded)
        {
            var options = ScanOptionStrings(data, pos);
            if (readWriterUnit && options.Count > 0 && options[0].StartsWith(WriterUnitPrefix, StringComparison.Ordinal))
            {
                var name = options[0].AsSpan(WriterUnitPrefix.Length);
                // Enum.TryParse alone also accepts numbers, comma-separated names and whitespace.
                if (Enum.TryParse<NwcLengthUnit>(name, out var unit) && unit != NwcLengthUnit.Unknown
                    && name.SequenceEqual(Enum.GetName(unit)))
                {
                    info.LengthUnit = unit;
                    options.RemoveAt(0);
                }
            }

            info.Options = options;
        }

        return info;
    }

    /// <summary>
    /// Collects length-prefixed UTF-8 strings after the plugin name.
    /// The option record layout is not fully decoded yet; the raw string sequence
    /// preserves names and values in order until the scanner loses the pattern.
    /// </summary>
    private static List<string> ScanOptionStrings(byte[] data, int pos)
    {
        var result = new List<string>();
        while (pos + 4 <= data.Length)
        {
            int len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos));
            if (len is <= 0 or > 4096 || pos + 4 + len > data.Length)
            {
                break;
            }

            var candidate = data.AsSpan(pos + 4, len);
            bool printable = true;
            foreach (var b in candidate)
            {
                if (b < 0x20 && b != 0x0A)
                {
                    printable = false;
                    break;
                }
            }

            if (!printable)
            {
                break;
            }

            result.Add(Encoding.UTF8.GetString(candidate));
            pos += 4 + len;
        }

        return result;
    }

    /// <summary>Reads [i32 len][len bytes] and steps over the zero pad to 4; <paramref name="padded"/> is false when the pad runs past the end or is not zero.</summary>
    private static bool TryReadLengthPrefixedString(byte[] data, ref int pos, out string? value, out bool padded)
    {
        value = null;
        padded = false;
        if (pos + 4 > data.Length)
        {
            return false;
        }

        int len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos));
        if (len is <= 0 or > 8192 || pos + 4 + len > data.Length)
        {
            return false;
        }

        value = Encoding.UTF8.GetString(data, pos + 4, len);
        int end = pos + 4 + len;
        pos += 4 + ((len + 3) & ~3);
        padded = pos <= data.Length && !data.AsSpan(end, pos - end).ContainsAnyExcept((byte)0);
        return true;
    }
}
