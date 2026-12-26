using System.Buffers.Binary;
using NwcIO.Internal.Container;

namespace NwcIO.Internal.Parsing;

/// <summary>
/// Assigns a <see cref="NwcStreamKind"/> to a decompressed stream based on its leading bytes.
/// Classification is best-effort: unrecognized streams stay <see cref="NwcStreamKind.Unknown"/>
/// rather than being guessed into a wrong category.
/// </summary>
internal static class StreamClassifier
{
    // Saved-view signatures may start 512 bytes into the stream and need 96 bytes of remaining data.
    internal const int PrefixLength = 608;

    public static void ClassifyAll(IReadOnlyList<LcRawStream> streams) =>
        ClassifyAllAsync(streams, default).GetSynchronousResult();

    public static async ValueTask ClassifyAllAsync(IReadOnlyList<LcRawStream> streams, CancellationToken cancellationToken)
    {
        for (int i = 0; i < streams.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stream = streams[i];
            stream.Kind = stream.VerifiedPrefixKind ?? Classify(await stream.GetDataAsync().ConfigureAwait(false));
        }

        // Post-pass: TOC catalogs preceding geometry chunks in Section 0
        var toc = streams.FirstOrDefault(s => s.Kind == NwcStreamKind.Toc);
        if (toc is not null && toc.DecompressedLength >= 8)
        {
            int chunkCount = ReadInt32(await toc.GetDataAsync().ConfigureAwait(false), 4);
            int start = Math.Max(0, toc.Index - chunkCount);
            for (int i = start; i < toc.Index; i++)
            {
                if (streams[i].SectionIndex == toc.SectionIndex && streams[i].Kind == NwcStreamKind.Unknown)
                {
                    streams[i].Kind = NwcStreamKind.Geometry;
                }
            }
        }
    }

    /// <summary>The set streams that the mesh reader takes in whole as part of one geometry record: a stream after the
    /// first chunk the catalog lists, in the catalog's section, that lies entirely inside a record, by the catalog's
    /// record lengths over the chunks' own lengths, which opens with a geometry header. Such a stream is the rest of a
    /// record, such as its mesh name, whatever its own bytes look like. A stream that starts a record, or reaches past
    /// the record it starts in, is not one.</summary>
    internal static async ValueTask<HashSet<int>> GeometryContinuationsAsync(IReadOnlyList<LcRawStream> streams)
    {
        var continuations = new HashSet<int>();
        var toc = streams.FirstOrDefault(s => s.Kind == NwcStreamKind.Toc);
        if (toc is null || toc.DecompressedLength < 16) return continuations;
        byte[] catalog = await toc.GetDataAsync().ConfigureAwait(false);
        int records = ReadInt32(catalog, 0);
        int chunks = ReadInt32(catalog, 4);
        int first = toc.Index - chunks;
        // The bounds the mesh reader keeps to
        if (records <= 0 || chunks <= 0 || chunks > 5000 || first < 0) return continuations;
        int lengths = 8 + 4 * chunks;
        if (lengths > catalog.Length || records > (catalog.Length - lengths) / 4) return continuations;

        var candidates = Enumerable.Range(first + 1, chunks - 1)
            .Where(i => streams[i].Kind == NwcStreamKind.SelectionSets && streams[i].SectionIndex == toc.SectionIndex)
            .ToList();
        if (candidates.Count == 0) return continuations;

        var chunkStart = new long[chunks + 1];
        for (int c = 0; c < chunks; c++) chunkStart[c + 1] = chunkStart[c] + streams[first + c].DecompressedLength;

        long position = 0;
        for (int r = 0; r < records && position < chunkStart[chunks]; r++)
        {
            long length = Math.Min(ReadInt32(catalog, lengths + 4 * r), chunkStart[chunks] - position);
            if (length < 0) break;
            long end = position + length;
            foreach (int i in candidates)
            {
                int c = i - first;
                if (position < chunkStart[c] && chunkStart[c + 1] <= end && length >= 24 &&
                    await IsGeometryHeaderAsync(streams, first, chunkStart, position).ConfigureAwait(false))
                {
                    continuations.Add(i);
                }
            }

            position = end;
        }

        return continuations;
    }

    // Whether the record at this offset of the chunks opens like the geometry records the mesh reader reads
    private static async ValueTask<bool> IsGeometryHeaderAsync(IReadOnlyList<LcRawStream> streams, int first, long[] chunkStart, long position)
    {
        var header = new byte[16];
        for (int b = 0; b < header.Length; b++)
        {
            long at = position + b;
            int c = Array.FindLastIndex(chunkStart, start => start <= at);
            if (c >= chunkStart.Length - 1) return false;
            byte[] data = await streams[first + c].GetDataAsync().ConfigureAwait(false);
            header[b] = data[at - chunkStart[c]];
        }

        return ReadInt32(header, 4) is 94 or 95 && ReadInt32(header, 12) == 60;
    }

    public static NwcStreamKind Classify(LcRawStream stream) => stream.VerifiedPrefixKind ?? Classify(stream.Data);

    private static NwcStreamKind Classify(byte[] data) => ClassifyPrefix(data, data.Length)!.Value;

    // A TOC whose entries extend past the prefix still needs its full data.
    internal static NwcStreamKind? ClassifyPrefix(ReadOnlySpan<byte> data, int length)
    {
        if (data.Length < 8)
        {
            return NwcStreamKind.Unknown;
        }

        // Partition header: starts with int64 7, then a length-prefixed source path, or a null path [-1] and the -1 marker.
        if (BinaryPrimitives.ReadInt64LittleEndian(data) == 7 &&
            (LooksLikeLengthPrefixedText(data, 8, length) || (ReadInt32(data, 8) == -1 && ReadInt32(data, 12) == -1)))
        {
            return NwcStreamKind.PartitionHeader;
        }

        // Scene tree / property records: starts with [100][86] or contains a node class signature.
        // Revit exports write LcRevit*; other loaders write LcOa* object classes.
        if ((ReadInt32(data, 0) == 100 && ReadInt32(data, 4) == 86) ||
            ContainsAscii(data, 0, Math.Min(data.Length, 256), "LcRevit") ||
            ContainsAscii(data, 0, Math.Min(data.Length, 256), "LcOaNode") ||
            ContainsAscii(data, 0, Math.Min(data.Length, 256), "LcOaGroup") ||
            ContainsAscii(data, 0, Math.Min(data.Length, 256), "LcOaScene"))
        {
            return NwcStreamKind.SceneTree;
        }

        // Writer-side per-mesh transform links: [magic "NWTL"][count][indices]. A link stream with
        // exactly 100 meshes whose first index is 13 also matches the legacy [n][100][13] layout,
        // so the explicit magic must win.
        if (data.Length >= 8 && ReadInt32(data, 0) == TransformStreamFormat.LinksMagic)
        {
            return NwcStreamKind.TransformLinks;
        }

        // Transforms: writer marker "NWTR", or the Navisworks layout [n][100][13].
        if ((data.Length >= 4 && ReadInt32(data, 0) == TransformStreamFormat.TransformsMagic) ||
            (data.Length >= 12 && ReadInt32(data, 4) == 100 && ReadInt32(data, 8) == 13))
        {
            return NwcStreamKind.Transforms;
        }

        // Mesh record IDs are arbitrary. Recognize a vertex buffer before the GUID heuristic.
        if (data.Length >= 24 && ReadInt32(data, 4) is 94 or 95 && ReadInt32(data, 12) == 60)
        {
            var p1 = ReadInt32(data, 16);
            var p2 = ReadInt32(data, 20);
            var vertexCount = p2 > 0 && p2 % 3 == 0 ? p2 / 3 : p1;
            if (vertexCount >= 3 && 24L + 12L * vertexCount <= length)
            {
                return NwcStreamKind.Geometry;
            }
        }

        // TOC: [int32 recCount][int32 chunkCount][chunkCount x int32 sizes][recCount x int32 lengths]
        // Its size and chunk count can also satisfy the GUID-table heuristic.
        if (data.Length >= 16)
        {
            var recCount = ReadInt32(data, 0);
            var chunkCount = ReadInt32(data, 4);
            if (recCount > 0 && recCount < 1_000_000 && chunkCount > 0 && chunkCount < 5000)
            {
                var expected = 8 + 4 * chunkCount + 4 * recCount;
                if (length == expected || length == expected + 4)
                {
                    if (data.Length < expected)
                    {
                        return null;
                    }

                    // GUID bytes can also match the header; catalog sizes and lengths must be positive.
                    var validEntries = true;
                    for (var offset = 8; offset < expected; offset += 4)
                    {
                        if (ReadInt32(data, offset) <= 0)
                        {
                            validEntries = false;
                            break;
                        }
                    }
                    if (validEntries)
                    {
                        return NwcStreamKind.Toc;
                    }
                }
            }
        }

        // GUID table: [a][count] followed by exactly count 16-byte GUIDs.
        if ((length - 8) % 16 == 0)
        {
            int count = ReadInt32(data, 4);
            if (count > 0 && count == (length - 8) / 16)
            {
                return NwcStreamKind.Guids;
            }
        }

        // XRefTable JSON: a length-prefixed JSON document.
        if (ContainsAscii(data, 0, Math.Min(data.Length, 128), "{\"Type\":"))
        {
            return NwcStreamKind.XRefJson;
        }

        if (ContainsAscii(data, 0, Math.Min(data.Length, 64), "LcOpDBCache"))
        {
            return NwcStreamKind.DbCache;
        }

        // Geometry mesh records starting with [100][94] or [100][95]
        if (data.Length >= 8 && ReadInt32(data, 0) == 100 && (ReadInt32(data, 4) is 94 or 95))
        {
            return NwcStreamKind.Geometry;
        }

        // Saved viewpoints and cameras (starts with tag 517 + camera quaternion)
        if (data.Length >= 120 && IsSavedViewsStream(data))
        {
            return NwcStreamKind.SavedViews;
        }

        // Selection sets / search sets (tag 100 + 105 or XML containing <selectionsets>)
        if ((ReadInt32(data, 0) == 100 && ReadInt32(data, 4) == 105) ||
            ContainsAscii(data, 0, Math.Min(data.Length, 256), "<selectionsets>"))
        {
            return NwcStreamKind.SelectionSets;
        }

        // 4D TimeLiner schedules (tag 100 + 106 or CSV header)
        if ((ReadInt32(data, 0) == 100 && ReadInt32(data, 4) == 106) ||
            ContainsAscii(data, 0, Math.Min(data.Length, 128), "Task ID,Task Name"))
        {
            return NwcStreamKind.TimeLiner;
        }

        return NwcStreamKind.Unknown;
    }

    private static bool IsSavedViewsStream(ReadOnlySpan<byte> data)
    {
        int limit = Math.Min(data.Length - 96, 512);
        for (int i = 0; i <= limit; i += 4)
        {
            if (ReadInt32(data, i) == 517 && ReadInt32(data, i + 4) is 0 or 1)
            {
                // Check if quaternion at i + 36 is approximately normalized
                double qx = BinaryPrimitives.ReadDoubleLittleEndian(data[(i + 36)..]);
                double qy = BinaryPrimitives.ReadDoubleLittleEndian(data[(i + 44)..]);
                double qz = BinaryPrimitives.ReadDoubleLittleEndian(data[(i + 52)..]);
                double qw = BinaryPrimitives.ReadDoubleLittleEndian(data[(i + 60)..]);
                double norm = qx * qx + qy * qy + qz * qz + qw * qw;
                // W = 0 is a 180° turn, so the camera position, not W, rules out a chance match
                if (Math.Abs(norm - 1.0) < 0.005 && HasFinitePosition(data, i))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool HasFinitePosition(ReadOnlySpan<byte> data, int offset) =>
        double.IsFinite(BinaryPrimitives.ReadDoubleLittleEndian(data[(offset + 12)..])) &&
        double.IsFinite(BinaryPrimitives.ReadDoubleLittleEndian(data[(offset + 20)..])) &&
        double.IsFinite(BinaryPrimitives.ReadDoubleLittleEndian(data[(offset + 28)..]));

    private static int ReadInt32(ReadOnlySpan<byte> data, int offset) =>
        offset + 4 <= data.Length ? BinaryPrimitives.ReadInt32LittleEndian(data[offset..]) : 0;

    private static bool LooksLikeLengthPrefixedText(ReadOnlySpan<byte> data, int offset, int length)
    {
        if (offset + 4 > data.Length)
        {
            return false;
        }

        int len = ReadInt32(data, offset);
        if (len is <= 0 or > 8192 || offset + 4 + len > length)
        {
            return false;
        }

        // Path-ish text: UTF-8, mostly printable.
        for (int i = 0; i < Math.Min(len, 64); i++)
        {
            byte b = data[offset + 4 + i];
            if (b < 0x20 && b != 0x0A)
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsAscii(ReadOnlySpan<byte> data, int start, int end, string needle)
    {
        if (end + needle.Length > data.Length)
        {
            end = data.Length - needle.Length;
        }

        for (int i = start; i <= end; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (data[i + j] != (byte)needle[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }
}
