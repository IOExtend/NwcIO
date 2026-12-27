using System.Buffers.Binary;
using System.Text;
using NwcIO.Internal.Container;
using NwcIO.Model.Sets;

namespace NwcIO.Internal.Parsing;

internal static class SelectionSetParser
{
    /// <summary>Reads the sets of a stream. Well-formed set XML whose folders nest past the reader's limit gives a
    /// failure for the document to report; a stream that is no set XML gives no sets, quietly.</summary>
    public static IReadOnlyList<NwcSetItem> Parse(LcRawStream stream, out string? failure)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Parse(stream.Data, out failure);
    }

    /// <summary>Reads the sets of a stream's bytes, as <see cref="Parse(LcRawStream, out string?)"/> does.</summary>
    public static IReadOnlyList<NwcSetItem> Parse(byte[] data, out string? failure)
    {
        ArgumentNullException.ThrowIfNull(data);
        failure = null;
        if (data.Length < 8) return Array.Empty<NwcSetItem>();

        try
        {
            // Binary header [100][105][count][length][xml bytes]
            if (BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0)) == 100 &&
                BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4)) == 105 &&
                data.Length >= 16)
            {
                var xmlLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(12));
                if (xmlLen <= 0 || xmlLen > data.Length - 16)
                {
                    return Array.Empty<NwcSetItem>();
                }

                using var xml = new MemoryStream(data, 16, xmlLen, writable: false);
                return NwcXmlSetSerializer.Read(xml);
            }

            // Direct XML payload
            using var ms = new MemoryStream(data, writable: false);
            return NwcXmlSetSerializer.Read(ms);
        }
        catch (InvalidDataException ex) when (ex.Data.Contains(NwcXmlSetSerializer.NestingTooDeep))
        {
            failure = ex.Message;
            return Array.Empty<NwcSetItem>();
        }
        catch (FormatException)
        {
            // Valid XML whose condition uses an operator this library does not know must
            // surface to the caller; swallowing it here made Open return zero sets.
            throw;
        }
        catch
        {
            // The stream is not XML at all — leave the set list empty rather than failing Open.
            return Array.Empty<NwcSetItem>();
        }
    }
}
