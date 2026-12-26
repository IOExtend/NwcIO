using NwcIO.Internal.Container;

namespace NwcIO.Internal.Parsing;

// A forward cursor over inflated geometry chunks. The strict TOC validates the total length;
// the lenient reader clips each request to the remaining bytes before calling.
internal sealed class GeometryChunkReader(IReadOnlyList<LcRawStream> chunks, int firstChunk = 0)
{
    private int _nextChunk = firstChunk;
    private ArraySegment<byte> _data = new([]);
    private byte[] _inflateBuffer = [];
    private int _offset;

    // The index of the chunk the next byte comes from, given that a read starts in the chunk after a finished one
    public int NextByteChunk => _offset < _data.Count ? _nextChunk - 1 : _nextChunk;

    // The index of the chunk the last byte read came from
    public int LastReadChunk => _nextChunk - 1;

    // The returned slice is valid only until the next read.
    public ValueTask<ArraySegment<byte>> ReadAsync(int length, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return length <= _data.Count - _offset
            ? ValueTask.FromResult(Take(length))
            : ReadMoreAsync(length, cancellationToken);
    }

    private ArraySegment<byte> Take(int length)
    {
        var record = _data.Slice(_offset, length);
        _offset += length;
        return record;
    }

    private async ValueTask<ArraySegment<byte>> ReadMoreAsync(int length, CancellationToken cancellationToken)
    {
        while (_offset == _data.Count)
        {
            await LoadNextChunkAsync(cancellationToken).ConfigureAwait(false);
        }

        if (length <= _data.Count - _offset)
        {
            return Take(length);
        }

        // Only a record crossing a boundary needs contiguous scratch space.
        var copy = GC.AllocateUninitializedArray<byte>(length);
        int done = _data.Count - _offset;
        _data.AsSpan(_offset).CopyTo(copy);
        while (done < length)
        {
            await LoadNextChunkAsync(cancellationToken).ConfigureAwait(false);
            _offset = Math.Min(length - done, _data.Count);
            _data.AsSpan(0, _offset).CopyTo(copy.AsSpan(done));
            done += _offset;
        }

        return new ArraySegment<byte>(copy);
    }

    private async ValueTask LoadNextChunkAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var chunk = chunks[_nextChunk++];
        if (chunk.ReadPayload is { } inflate)
        {
            int length = chunk.DecompressedLength;
            if (_inflateBuffer.Length < length)
            {
                _inflateBuffer = GC.AllocateUninitializedArray<byte>(length);
            }

            await inflate(_inflateBuffer.AsMemory(0, length)).ConfigureAwait(false);
            _data = new ArraySegment<byte>(_inflateBuffer, 0, length);
        }
        else
        {
            _data = await chunk.GetDataAsync().ConfigureAwait(false);
        }

        _offset = 0;
    }
}
