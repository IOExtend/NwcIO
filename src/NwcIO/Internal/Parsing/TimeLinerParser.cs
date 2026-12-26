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
        return Parse(stream.Data, out failure);
    }

    internal static NwcTimeLinerSchedule? Parse(byte[] data, out string? failure)
    {
        failure = null;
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
            return payloadLength == 0 ? null : TryReadPayload(data, 16, payloadLength, requireCsvHeader: true, out failure);
        }

        // Direct XML or legacy CSV payload
        return TryReadPayload(data, 0, data.Length, requireCsvHeader: false, out failure);
    }

    /// <summary>
    /// Reads the payload, or returns null when it is damaged, so that a broken TimeLiner stream leaves the rest of
    /// the document readable; the reason goes to the document's diagnostics.
    /// </summary>
    private static NwcTimeLinerSchedule? TryReadPayload(byte[] data, int offset, int length, bool requireCsvHeader, out string? failure)
    {
        failure = null;
        try
        {
            using var ms = new MemoryStream(data, offset, length, writable: false);
            return ReadPayload(ms, requireCsvHeader);
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or System.Xml.XmlException or IOException)
        {
            failure = ex.Message;
            return null;
        }
    }

    private static NwcTimeLinerSchedule ReadPayload(Stream stream, bool requireCsvHeader)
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
        if (firstCharacter == '<') return NwcTimeLinerXmlSerializer.Read(stream);

        // A framed payload that is not XML must start with the legacy CSV header, or the permissive CSV reader would
        // turn any damaged bytes into an empty schedule.
        if (requireCsvHeader)
        {
            bool csv;
            using (var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true))
                csv = NwcTimeLinerCsvSerializer.StartsWithScheduleHeader(reader);
            if (!csv) throw new InvalidDataException("The TimeLiner payload is neither XML nor a legacy CSV schedule.");
            stream.Position = position;
        }

        return NwcTimeLinerCsvSerializer.Read(stream);
    }
}
