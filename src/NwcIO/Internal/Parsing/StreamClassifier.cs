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

    /// <summary>The catalog of a container's geometry records, read for the streams that ask about it, at most once, with
    /// each record's header read at most once too.</summary>
    internal sealed class GeometryRecords(IReadOnlyList<LcRawStream> streams)
    {
        private readonly LcRawStream? _toc = streams.FirstOrDefault(s => s.Kind == NwcStreamKind.Toc);
        private byte[]? _header;
        private byte[]? _catalog;
        private long[]? _chunkStart;
        private readonly Dictionary<long, bool> _opensWithGeometry = [];

        // Where the last walk of the catalog stopped: streams are asked about in order, so the next walk goes on from
        // there rather than from the first record
        private int _cursorRecord;
        private long _cursorPosition;

        /// <summary>Whether the catalog puts this stream's set data inside a geometry record: the mesh reader's chunks (the
        /// streams before the catalog, by index), its record lengths, and a record that starts before the stream, reaches
        /// past the bytes the set reader takes (a framed stream's declared XML, or the whole stream up to the white space
        /// that may end it) and opens with a geometry header. Such a stream may be the rest of a record whose mesh name reads
        /// as set XML, or a set stream that a catalog miscounts; the bytes cannot tell which. A stream outside the mesh
        /// reader's chunks is told from the catalog's first bytes, and the catalog is read whole once, for the first stream
        /// inside them.</summary>
        internal async ValueTask<bool> ContainsAsync(int index, byte[] data)
        {
            if (_toc is null || _toc.DecompressedLength < 16) return false;
            _header ??= await _toc.GetRangeAsync(0, 8).ConfigureAwait(false);
            if (_header.Length < 8) return false;
            int records = ReadInt32(_header, 0);
            int chunks = ReadInt32(_header, 4);
            if (records <= 0 || chunks <= 0 || chunks > 5000) return false;

            // The chunks the mesh reader takes
            int first = _toc.Index - chunks;
            if (first < 0) first = 1;
            int end = Math.Min(streams.Count, first + chunks);
            if (index <= first || index >= end) return false;

            _catalog ??= await _toc.GetDataAsync().ConfigureAwait(false);
            int lengths = 8 + 4 * chunks;
            if (lengths > _catalog.Length || records > (_catalog.Length - lengths) / 4) return false;
            if (_chunkStart is null)
            {
                _chunkStart = new long[end - first + 1];
                for (int c = first; c < end; c++) _chunkStart[c - first + 1] = _chunkStart[c - first] + streams[c].DecompressedLength;
            }

            long from = _chunkStart[index - first];
            long to = from + SetDataLength(data);

            // The record that holds the stream's first byte, as the mesh reader cuts the records
            if (_cursorPosition > from) (_cursorRecord, _cursorPosition) = (0, 0);
            long position = _cursorPosition, total = _chunkStart[^1];
            for (int r = _cursorRecord; r < records && position < total; r++)
            {
                long length = Math.Min(ReadInt32(_catalog, lengths + 4 * r), total - position);
                if (length < 0) return false;
                if (position + length > from)
                {
                    (_cursorRecord, _cursorPosition) = (r, position);
                    if (position >= from || position + length < to || length < 24) return false;
                    if (!_opensWithGeometry.TryGetValue(position, out bool opens))
                    {
                        opens = await OpensWithGeometryHeaderAsync(streams, first, _chunkStart, position).ConfigureAwait(false);
                        _opensWithGeometry[position] = opens;
                    }

                    return opens;
                }

                position += length;
            }

            // No record reaches the stream: the walk ends here, and so does the next one for a later stream
            (_cursorRecord, _cursorPosition) = (records, position);
            return false;
        }
    }

    // The bytes of a set stream the set reader takes: a framed stream's header and declared XML, or the whole stream up to
    // the end of its root element, without the white space, comments and processing instructions that may follow it
    private static long SetDataLength(byte[] data)
    {
        if (data.Length >= 16 && ReadInt32(data, 0) == 100 && ReadInt32(data, 4) == 105 &&
            ReadInt32(data, 12) is > 0 and int xmlLength && xmlLength <= data.Length - 16)
            return 16 + xmlLength;
        return RootElementEnd(data) ?? data.Length;
    }

    /// <summary>Where the root element of an XML document ends, found by its markup from the start: comments,
    /// processing instructions, CDATA sections, a document type declaration and quoted attribute values are passed over
    /// whole, so markup inside them is never taken for a tag. Null when the bytes do not read that way.</summary>
    internal static int? RootElementEnd(ReadOnlySpan<byte> xml)
    {
        int depth = 0, i = 0;
        while (i < xml.Length)
        {
            int open = xml[i..].IndexOf((byte)'<');
            if (open < 0) return null;
            i += open;
            var rest = xml[i..];
            int end;
            if (rest.StartsWith("<!--"u8)) end = Skip(rest, "-->"u8, 4);
            else if (rest.StartsWith("<![CDATA["u8)) end = Skip(rest, "]]>"u8, 9);
            else if (rest.StartsWith("<?"u8)) end = Skip(rest, "?>"u8, 2);
            else if (rest.StartsWith("<!"u8)) end = DeclarationEnd(rest);
            else
            {
                end = TagEnd(rest);
                if (end < 0) return null;
                bool closing = rest.Length > 1 && rest[1] == (byte)'/';
                bool empty = !closing && rest[end - 2] == (byte)'/';
                if (closing) depth--;
                else if (!empty) depth++;
                if (depth < 0) return null;
                if (depth == 0) return i + end;
            }

            if (end < 0) return null;
            i += end;
        }

        return null;
    }

    // The length of markup up to and with its terminator, searched for after its opener; -1 when it does not end
    private static int Skip(ReadOnlySpan<byte> markup, ReadOnlySpan<byte> terminator, int opener)
    {
        int at = markup[opener..].IndexOf(terminator);
        return at < 0 ? -1 : opener + at + terminator.Length;
    }

    // The length of a tag up to its '>', outside quoted attribute values
    private static int TagEnd(ReadOnlySpan<byte> tag)
    {
        byte quote = 0;
        for (int j = 1; j < tag.Length; j++)
        {
            byte b = tag[j];
            if (quote != 0) { if (b == quote) quote = 0; }
            else if (b is (byte)'"' or (byte)'\'') quote = b;
            else if (b == (byte)'>') return j + 1;
        }

        return -1;
    }

    // The length of a declaration such as a document type, with an internal subset in brackets; its quoted literals,
    // comments and processing instructions are passed over whole
    private static int DeclarationEnd(ReadOnlySpan<byte> declaration)
    {
        byte quote = 0;
        int brackets = 0;
        for (int j = 2; j < declaration.Length; j++)
        {
            byte b = declaration[j];
            if (quote != 0) { if (b == quote) quote = 0; }
            else if (b is (byte)'"' or (byte)'\'') quote = b;
            else if (declaration[j..].StartsWith("<!--"u8) || declaration[j..].StartsWith("<?"u8))
            {
                var markup = declaration[j..];
                int length = markup[1] == (byte)'!' ? Skip(markup, "-->"u8, 4) : Skip(markup, "?>"u8, 2);
                if (length < 0) return -1;
                j += length - 1;
            }
            else if (b == (byte)'[') brackets++;
            else if (b == (byte)']') brackets--;
            else if (b == (byte)'>' && brackets <= 0) return j + 1;
        }

        return -1;
    }

    // Whether the record at this offset of the chunks opens like the geometry records the mesh reader decodes; each
    // chunk the 16 header bytes span is read once, and only up to them
    private static async ValueTask<bool> OpensWithGeometryHeaderAsync(IReadOnlyList<LcRawStream> streams, int first, long[] chunkStart, long position)
    {
        var header = new byte[16];
        int filled = 0;
        int c = Array.FindLastIndex(chunkStart, start => start <= position);
        while (filled < header.Length && c < chunkStart.Length - 1)
        {
            long at = position + filled - chunkStart[c];
            // Only the header's bytes are kept, so a deferred chunk is neither held whole nor up to the header
            byte[] data = await streams[first + c].GetRangeAsync(at, header.Length - filled).ConfigureAwait(false);
            data.CopyTo(header.AsSpan(filled));
            filled += data.Length;

            c++;
        }

        return filled == header.Length && ReadInt32(header, 4) is 94 or 95 && ReadInt32(header, 12) == 60;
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
