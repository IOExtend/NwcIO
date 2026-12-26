using System.Buffers.Binary;
using System.Text;
using NwcIO.Internal.Container;
using NwcIO.Model.TimeLiner;

namespace NwcIO.Internal.Parsing;

internal static class TimeLinerParser
{
    public static NwcTimeLinerSchedule? Parse(LcRawStream stream) => Parse(stream, out _);

    /// <summary>
    /// Reads the schedule. A damaged payload gives null, with the reason in <paramref name="failure"/>, so that the
    /// document can report it; an empty or absent schedule gives null with no failure.
    /// </summary>
    public static NwcTimeLinerSchedule? Parse(LcRawStream stream, out string? failure)
    {
        ArgumentNullException.ThrowIfNull(stream);
        failure = null;
        var data = stream.Data;
        if (data.Length < 8) return null;

        // Binary header [100][106][count][length][XML or legacy CSV bytes]. Once the tag matches, the frame must be
        // whole: a short header or a length past the end is a damaged schedule, not a headerless one.
        if (BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0)) == 100 &&
            BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4)) == 106)
        {
            if (data.Length < 16)
            {
                failure = $"The TimeLiner header is incomplete: {data.Length} of 16 bytes.";
                return null;
            }

            var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(12));
            if (payloadLength < 0 || payloadLength > data.Length - 16)
            {
                failure = $"The TimeLiner payload length {payloadLength} does not fit the {data.Length - 16} bytes after the header.";
                return null;
            }

            // An empty frame holds no schedule. A nonempty one must hold XML or a legacy CSV header: anything else
            // would reach the permissive CSV reader and come back as an empty schedule.
            if (payloadLength == 0) return null;
            if (!LooksLikePayload(data.AsSpan(16, payloadLength)))
            {
                failure = "The TimeLiner payload is neither XML nor a legacy CSV schedule.";
                return null;
            }

            return TryReadPayload(data, 16, payloadLength, out failure);
        }

        // Direct XML or legacy CSV payload
        return TryReadPayload(data, 0, data.Length, out failure);
    }

    /// <summary>
    /// Whether the start of a TimeLiner payload is text that opens XML (after a byte order mark and whitespace) or
    /// holds the legacy CSV header. Only the first bytes are looked at, so a prefix of the payload is enough.
    /// </summary>
    internal static bool LooksLikePayload(ReadOnlySpan<byte> payload)
    {
        // UTF-16 XML, which StreamReader also reads: a byte order mark, then '<'
        if (payload.Length >= 4 &&
            ((payload[0] == 0xFF && payload[1] == 0xFE && payload[2] == (byte)'<' && payload[3] == 0) ||
             (payload[0] == 0xFE && payload[1] == 0xFF && payload[2] == 0 && payload[3] == (byte)'<')))
        {
            return true;
        }

        var head = payload[..Math.Min(payload.Length, 128)];
        if (head.Contains((byte)0)) return false;
        if (head.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) head = head[3..];
        head = head.TrimStart(" \t\r\n"u8);
        return head.Length > 0 && (head[0] == (byte)'<' || head.IndexOf("Task ID,Task Name"u8) >= 0);
    }

    /// <summary>
    /// Reads the payload, or returns null when it is damaged, so that a broken TimeLiner stream leaves the rest of
    /// the document readable; the reason goes to the document's diagnostics.
    /// </summary>
    private static NwcTimeLinerSchedule? TryReadPayload(byte[] data, int offset, int length, out string? failure)
    {
        failure = null;
        try
        {
            using var ms = new MemoryStream(data, offset, length, writable: false);
            return ReadPayload(ms);
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or System.Xml.XmlException or IOException)
        {
            failure = ex.Message;
            return null;
        }
    }

    private static NwcTimeLinerSchedule ReadPayload(Stream stream)
    {
        var position = stream.Position;
        int firstCharacter;
        using (var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true))
        {
            // StreamReader handles the BOM; skip whitespace before the XML marker.
            do
            {
                firstCharacter = reader.Read();
            }
            while (firstCharacter >= 0 && char.IsWhiteSpace((char)firstCharacter));
        }

        stream.Position = position;
        return firstCharacter == '<'
            ? NwcTimeLinerXmlSerializer.Read(stream)
            : NwcTimeLinerCsvSerializer.Read(stream);
    }
}
