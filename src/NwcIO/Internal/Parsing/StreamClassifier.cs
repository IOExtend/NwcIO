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
            byte[] catalog = await toc.GetDataAsync().ConfigureAwait(false);
            int chunkCount = ReadInt32(catalog, 4);
            int start = Math.Max(0, toc.Index - chunkCount);
            var recordStarts = RecordStarts(catalog, toc.Index - chunkCount);
            long offset = 0;
            for (int i = start; i < toc.Index; i++)
            {
                // A chunk that starts inside a record, by the catalog's chunk sizes and record lengths, continues that
                // geometry record even when it reads like set XML, as a mesh name may; a chunk that starts a record is
                // judged by its own bytes, so a set stream there stays a set stream
                bool continuation = recordStarts is not null && i > start && !recordStarts.Contains(offset);
                if (streams[i].SectionIndex == toc.SectionIndex &&
                    (streams[i].Kind == NwcStreamKind.Unknown || (continuation && streams[i].Kind == NwcStreamKind.SelectionSets)))
                {
                    streams[i].Kind = NwcStreamKind.Geometry;
                }

                if (recordStarts is not null) offset += ReadInt32(catalog, 8 + 4 * (i - start));
            }
        }
    }

    /// <summary>Where each record starts in the catalog's chunks, from [recCount][chunkCount][chunk sizes][record lengths];
    /// null when the catalog does not describe the streams before it, or its sizes are not all positive.</summary>
    private static HashSet<long>? RecordStarts(byte[] catalog, int firstChunk)
    {
        if (firstChunk < 0 || catalog.Length < 8) return null;
        long records = ReadInt32(catalog, 0);
        long chunks = ReadInt32(catalog, 4);
        if (records <= 0 || chunks <= 0 || 8 + 4 * (records + chunks) > catalog.Length) return null;
        for (long c = 0; c < chunks; c++)
        {
            if (ReadInt32(catalog, (int)(8 + 4 * c)) <= 0) return null;
        }

        var starts = new HashSet<long>();
        long position = 0;
        for (long r = 0; r < records; r++)
        {
            starts.Add(position);
            int recordLength = ReadInt32(catalog, (int)(8 + 4 * (chunks + r)));
            if (recordLength <= 0) return null;
            position += recordLength;
        }

        starts.Add(position);
        return starts;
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

        // Selection-set XML, framed or not, before the scene-tree text search below: a set may be named after a
        // node class, such as "LcRevitExport"
        switch (SetXml(data, length))
        {
            case true:
                return NwcStreamKind.SelectionSets;
            case null:
                return null;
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

    // Selection-set XML: [100][105][count][length] with a length the stream holds, or no frame, then within that payload
    // an optional BOM and white space and a tag that starts with a name, and the whole payload must be well-formed XML
    // with a <selectionsets> root or a <selectionsets> child of the root, as the set reader needs it. Null when a stored
    // prefix ends before the payload does, so the whole stream decides; a stream of another kind whose start only looks
    // like set XML, such as a GUID table or a chunk of a geometry record named like a tag, fails the parse.
    private static bool? SetXml(ReadOnlySpan<byte> data, int length)
    {
        int start = 0;
        long end = length;
        if (data.Length >= 16 && ReadInt32(data, 0) == 100 && ReadInt32(data, 4) == 105)
        {
            int xmlLength = ReadInt32(data, 12);
            if (xmlLength <= 0 || xmlLength > length - 16) return false;
            start = 16;
            end = 16L + xmlLength;
        }

        if (data.Length < start) return false;
        bool partial = data.Length < end;
        var payload = data[start..(int)Math.Min(data.Length, end)];
        var text = payload;
        if (text.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) text = text[3..];
        int first = text.IndexOfAnyExcept(" \t\r\n"u8);
        if (first < 0) return partial ? null : false;
        text = text[first..];
        if (text[0] != (byte)'<') return false;
        if (text.Length < 2) return partial ? null : false;
        byte next = text[1];
        if (!(next is (byte)'?' or (byte)'!' or (byte)'_' || (next | 0x20) is >= (byte)'a' and <= (byte)'z')) return false;
        if (partial) return null;

        try
        {
            using var input = new MemoryStream(payload.ToArray(), writable: false);
            using var reader = System.Xml.XmlReader.Create(input, new System.Xml.XmlReaderSettings
            {
                DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                IgnoreWhitespace = true,
            });
            bool sets = false;
            while (reader.Read())
            {
                if (reader.NodeType == System.Xml.XmlNodeType.Element && reader.Depth <= 1 && reader.LocalName == "selectionsets")
                    sets = true;
            }

            return sets;
        }
        catch (System.Xml.XmlException)
        {
            return false;
        }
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
