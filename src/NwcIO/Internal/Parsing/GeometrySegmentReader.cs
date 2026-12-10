using System.Buffers.Binary;
using NwcIO.Internal.Container;

namespace NwcIO.Internal.Parsing;

/// <summary>
/// Strict reader of the <c>LcOpNwdGeometry</c> segment: checks the TOC against the inflated chunk streams,
/// cuts the records and decodes them under the one layout and normal width B every record accepts (docs/format-notes.md §2.5, §2.6).
/// </summary>
internal static class GeometrySegmentReader
{
    /// <param name="chunks">The segment's inflated chunk streams, in file order.</param>
    /// <param name="toc">The inflated TOC stream: [N][ch][ch x size][N x len], zero padded to a multiple of 8.</param>
    /// <returns>The records in TOC order.</returns>
    public static GeometryRecord[] Read(IReadOnlyList<LcRawStream> chunks, LcRawStream toc)
        => ReadAsync(chunks, toc, default).GetSynchronousResult().Records;

    /// <param name="formatVersion">The container's format version, which selects raw array widths; null for current files.</param>
    public static async ValueTask<(GeometryRecord[] Records, bool Compact)> ReadAsync(
        IReadOnlyList<LcRawStream> chunks, LcRawStream toc, CancellationToken cancellationToken, bool allowCompact = false,
        int? formatVersion = null)
    {
        var (lengths, compact, canBeCompact) = ReadToc(chunks, await toc.GetDataAsync().ConfigureAwait(false), allowCompact);

        // 16 wins when both widths parse: a file without palettes, or a palette valid under both (docs/format-notes.md §2.6).
        var wide = await TryParseAll(chunks, lengths, 16, compact, GeometryLayout.Packed, formatVersion, cancellationToken).ConfigureAwait(false);
        if (wide.Records is not null)
        {
            return (wide.Records, compact);
        }

        if (compact)
        {
            throw new InvalidDataException($"LcOpNwdGeometry record {wide.FailedAt}: {wide.Error!.Message}", wide.Error);
        }

        var narrow = await TryParseAll(chunks, lengths, 8, compact: false, GeometryLayout.Packed, formatVersion, cancellationToken)
            .ConfigureAwait(false);
        if (narrow.Records is not null)
        {
            return (narrow.Records, false);
        }

        // An unpadded TOC and all its records can already be aligned to eight bytes.
        // Prefer normal decoding when both layouts fit; only geometry-only caches may try the compact layout.
        if (canBeCompact)
        {
            var fallback = await TryParseAll(chunks, lengths, 16, compact: true, GeometryLayout.Packed, formatVersion, cancellationToken)
                .ConfigureAwait(false);
            if (fallback.Records is not null)
            {
                return (fallback.Records, true);
            }
        }

        // A store without compression writes plain arrays; it is tried last, so a store that parses packed stays packed.
        var raw = await TryParseAll(chunks, lengths, 16, compact: false, GeometryLayout.Raw, formatVersion, cancellationToken)
            .ConfigureAwait(false);
        if (raw.Records is not null)
        {
            return (raw.Records, false);
        }

        // Report the attempt that read the most records; a tie keeps the packed error.
        var (index, inner) = narrow.FailedAt > wide.FailedAt ? (narrow.FailedAt, narrow.Error!) : (wide.FailedAt, wide.Error!);
        if (raw.FailedAt > index)
        {
            (index, inner) = (raw.FailedAt, raw.Error!);
        }

        throw new InvalidDataException($"LcOpNwdGeometry record {index}: {inner.Message}", inner);
    }

    private static (int[] Lengths, bool Compact, bool CanBeCompact) ReadToc(IReadOnlyList<LcRawStream> chunks, byte[] toc, bool allowCompact)
    {
        if (toc.Length < 8)
        {
            throw Toc("header passes the end at +0");
        }

        int count = BinaryPrimitives.ReadInt32LittleEndian(toc);
        int chunkCount = BinaryPrimitives.ReadInt32LittleEndian(toc.AsSpan(4));
        if (count < 0)
        {
            throw Toc("record count is negative at +0");
        }

        if (chunkCount != chunks.Count)
        {
            throw Toc("chunk count does not match the chunk streams at +4");
        }

        long body = 8 + (4L * chunkCount) + (4L * count);
        bool canBeCompact = allowCompact && toc.Length == body;
        if (!canBeCompact && toc.Length != (body + 7) / 8 * 8)
        {
            throw Toc("length is not 8 + 4ch + 4N rounded up to 8");
        }

        int pad = toc.AsSpan((int)body).IndexOfAnyExcept((byte)0);
        if (pad >= 0)
        {
            throw Toc($"pad byte is not zero at +{body + pad}");
        }

        for (int i = 0; i < chunkCount; i++)
        {
            if (BinaryPrimitives.ReadInt32LittleEndian(toc.AsSpan(8 + (4 * i))) != chunks[i].CompressedLength)
            {
                throw Toc($"chunk size does not match the compressed length at +{8 + (4 * i)}");
            }
        }

        var lengths = new int[count];
        bool compact = canBeCompact && body % 8 != 0;
        long sum = 0;
        for (int k = 0; k < count; k++)
        {
            int at = 8 + (4 * chunkCount) + (4 * k);
            lengths[k] = BinaryPrimitives.ReadInt32LittleEndian(toc.AsSpan(at));
            if (lengths[k] <= 0 || lengths[k] % (canBeCompact ? 4 : 8) != 0)
            {
                string alignment = canBeCompact ? "4" : "8";
                throw Toc($"record length is not a positive multiple of {alignment} at +{at}");
            }

            compact |= lengths[k] % 8 != 0;

            sum += lengths[k];
        }

        long block = 0;
        foreach (var chunk in chunks)
        {
            block += chunk.DecompressedLength;
        }

        if (sum != block)
        {
            throw Toc("record lengths do not sum to the inflated chunk length");
        }

        return (lengths, compact, canBeCompact);
    }

    // A record inside one chunk stays a slice of it; a crossing record is copied once. Stop at the first invalid record.
    private static async ValueTask<(GeometryRecord[]? Records, int FailedAt, InvalidDataException? Error)> TryParseAll(
        IReadOnlyList<LcRawStream> chunks, int[] lengths, int normalBits, bool compact, GeometryLayout layout, int? formatVersion,
        CancellationToken cancellationToken)
    {
        var result = new GeometryRecord[lengths.Length];
        int nextChunk = 0, offset = 0;
        byte[] data = [];
        for (int k = 0; k < lengths.Length; k++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int length = lengths[k];

            // The sum check guarantees the remaining chunks hold every remaining record byte.
            while (offset == data.Length)
            {
                data = await chunks[nextChunk++].GetDataAsync().ConfigureAwait(false);
                offset = 0;
            }

            ReadOnlyMemory<byte> record;
            if (data.Length - offset >= length)
            {
                record = data.AsMemory(offset, length);
                offset += length;
            }
            else
            {
                var copy = new byte[length];
                int done = data.Length - offset;
                data.AsSpan(offset).CopyTo(copy);
                while (done < length)
                {
                    data = await chunks[nextChunk++].GetDataAsync().ConfigureAwait(false);
                    offset = Math.Min(length - done, data.Length);
                    data.AsSpan(0, offset).CopyTo(copy.AsSpan(done));
                    done += offset;
                }

                record = copy;
            }

            try
            {
                result[k] = GeometryRecordParser.Parse(record.Span, normalBits, compact, layout, formatVersion);
            }
            catch (InvalidDataException ex)
            {
                return (null, k, ex);
            }
        }

        return (result, -1, null);
    }

    private static InvalidDataException Toc(string rule) => new($"LcOpNwdGeometry TOC: {rule}");
}
