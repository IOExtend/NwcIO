namespace NwcIO.Internal.Container;

/// <summary>How a raw stream was identified.</summary>
internal enum NwcStreamKind
{
    Unknown,
    /// <summary>Partition 0 header: source file path, timestamp, loader plugin, export options.</summary>
    PartitionHeader,
    /// <summary>Table of contents: [int32 x][int32 count][count x int32 compressed sizes][...].</summary>
    Toc,
    /// <summary>Scene tree / property records (starts with 64 00 00 00 56 00 00 00).</summary>
    SceneTree,
    /// <summary>GUID table: [int32 ?][int32 count][count x 16B GUIDs].</summary>
    Guids,
    /// <summary>Transform records (4x4 matrices).</summary>
    Transforms,
    /// <summary>3D mesh geometry and vertex buffers (tags 94, 60).</summary>
    Geometry,
    /// <summary>XRefTable JSON fragment.</summary>
    XRefJson,
    /// <summary>LcOpDBCache products footer.</summary>
    DbCache,
    /// <summary>Saved viewpoints and cameras (tag 517 with position and quaternion records).</summary>
    SavedViews,
    /// <summary>Selection sets, search sets, and set folders.</summary>
    SelectionSets,
    /// <summary>4D TimeLiner construction schedule and tasks.</summary>
    TimeLiner,
    /// <summary>Writer-side per-mesh transform ids ("NWTL").</summary>
    TransformLinks,
}

/// <summary>
/// One zlib-decompressed stream ("chunk") of the container plus its raw placement in the file.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Matches Navisworks LcUStream naming convention")]
internal sealed record LcRawStream
{
    private readonly byte[]? _data;

    public required int Index { get; init; }

    /// <summary>Absolute file offset where the zlib data starts.</summary>
    public required long FileOffset { get; init; }

    /// <summary>Compressed (zlib) byte length in the file.</summary>
    public required long CompressedLength { get; init; }

    /// <summary>Bytes skipped in the file right before this stream (framing/section text).</summary>
    public required long GapBefore { get; init; }

    public byte[] Data
    {
        get => RequiresAsyncRead ? throw new InvalidOperationException("Use GetDataAsync to read this stream.") : GetDataAsync().GetSynchronousResult();
        init => _data = value;
    }

    public Func<Memory<byte>, ValueTask>? ReadPayload { get; init; }

    /// <summary>Inflates the first bytes of a deferred stream into a buffer of that length.</summary>
    internal Func<Memory<byte>, ValueTask>? ReadPrefix { get; init; }

    /// <summary>Inflates a range of a deferred stream into a buffer of that length, reading through a fixed buffer to it.</summary>
    internal Func<long, Memory<byte>, ValueTask>? ReadRange { get; init; }

    /// <summary>The bytes of the stream from <paramref name="start"/>, at most <paramref name="length"/> of them, without
    /// keeping the bytes before them.</summary>
    internal async ValueTask<byte[]> GetRangeAsync(long start, int length)
    {
        long end = Math.Min(DecompressedLength, start + length);
        if (start < 0 || start >= end) return [];
        if (_data is not null || ReadRange is null) return (await GetDataAsync().ConfigureAwait(false))[(int)start..(int)end];
        var range = new byte[end - start];
        await ReadRange(start, range).ConfigureAwait(false);
        return range;
    }

    /// <summary>The first <paramref name="length"/> bytes of the stream, or all of it when it is no longer.</summary>
    internal async ValueTask<byte[]> GetPrefixAsync(int length)
    {
        if (_data is not null || ReadPrefix is null || length >= DeferredLength) return await GetDataAsync().ConfigureAwait(false);
        var prefix = new byte[length];
        await ReadPrefix(prefix).ConfigureAwait(false);
        return prefix;
    }
    public bool RequiresAsyncRead { get; init; }

    public ValueTask<byte[]> GetDataAsync() => _data is not null ? ValueTask.FromResult(_data) : ReadOwnedPayloadAsync();

    private async ValueTask<byte[]> ReadOwnedPayloadAsync()
    {
        var payload = GC.AllocateUninitializedArray<byte>(DeferredLength);
        await ReadPayload!(payload).ConfigureAwait(false);
        return payload;
    }

    public async ValueTask<LcRawStream> LoadAsync() =>
        RequiresAsyncRead
            ? this with { Data = await GetDataAsync().ConfigureAwait(false), ReadPayload = null, ReadPrefix = null, ReadRange = null, RequiresAsyncRead = false }
            : this;
    public int DeferredLength { get; init; }
    public int DecompressedLength => _data?.Length ?? DeferredLength;
    internal NwcStreamKind? VerifiedPrefixKind { get; init; }

    /// <summary>The first bytes of a deferred partition header, as far as the inflate pass kept them.</summary>
    internal byte[]? HeaderPrefix { get; init; }

    public NwcStreamKind Kind { get; set; } = NwcStreamKind.Unknown;

    /// <summary>Index of the LcUStream section this stream belongs to.</summary>
    public required int SectionIndex { get; init; }
}

/// <summary>The parsed container: section headers and the ordered stream list.</summary>
internal sealed record NwcContainer
{
    public required IReadOnlyList<LcUStreamHeader> Sections { get; init; }

    public required IReadOnlyList<LcRawStream> Streams { get; init; }

    public required long FileLength { get; init; }

    /// <summary>Bytes at the file tail that could not be attributed to any stream.</summary>
    public required long TrailingGap { get; init; }
}
