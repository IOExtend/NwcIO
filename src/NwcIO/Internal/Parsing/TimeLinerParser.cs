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

        // Binary header [100][106][count][length][XML or legacy CSV bytes]
        if (BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0)) == 100 &&
            BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4)) == 106 &&
            data.Length >= 16)
        {
            var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(12));
            if (payloadLength > 0 && payloadLength <= data.Length - 16)
            {
                return TryReadPayload(data, 16, payloadLength, out failure);
            }
        }

        // Direct XML or legacy CSV payload. It was chosen by a CSV signature that other data can hold too, such as a
        // mesh name in a split geometry chunk, so a payload that does not parse is skipped quietly, as before.
        return TryReadPayload(data, 0, data.Length, out _);
    }

    /// <summary>
    /// Reads the payload, or returns null when it cannot be read. XML that fails to parse gives a failure, which a
    /// framed schedule reports, so that a broken TimeLiner schedule leaves the rest of the document readable and the
    /// reason goes to the document's diagnostics; anything else is skipped quietly, as before.
    /// </summary>
    private static NwcTimeLinerSchedule? TryReadPayload(byte[] data, int offset, int length, out string? failure)
    {
        failure = null;
        try
        {
            using var ms = new MemoryStream(data, offset, length, writable: false);
            return ReadPayload(ms);
        }
        catch (System.Xml.XmlException ex)
        {
            failure = ex.Message;
            return null;
        }
        catch (InvalidDataException ex) when (ex.Data.Contains(Model.TimeLiner.NwcTimeLinerXmlSerializer.NestingTooDeep))
        {
            // Well-formed XML whose tasks nest past the reader's limit is as unreadable as XML that does not parse.
            failure = ex.Message;
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or IOException)
        {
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
