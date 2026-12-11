using NwcIO.Internal.Container;

namespace NwcIO.Internal.Parsing;

// A forward cursor over inflated geometry chunks. The strict TOC validates the total length;
// the lenient reader clips each request to the remaining bytes before calling.
internal sealed class GeometryChunkReader(IReadOnlyList<LcRawStream> chunks, int firstChunk = 0)
{
    private int _nextChunk = firstChunk;
    private byte[] _data = [];
    private int _offset;

    public ValueTask<ArraySegment<byte>> ReadAsync(int length, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return length <= _data.Length - _offset
            ? ValueTask.FromResult(Take(length))
            : ReadMoreAsync(length, cancellationToken);
    }

    private ArraySegment<byte> Take(int length)
    {
        var record = new ArraySegment<byte>(_data, _offset, length);
        _offset += length;
        return record;
    }

    private async ValueTask<ArraySegment<byte>> ReadMoreAsync(int length, CancellationToken cancellationToken)
    {
        while (_offset == _data.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _data = await chunks[_nextChunk++].GetDataAsync().ConfigureAwait(false);
            _offset = 0;
        }

        if (length <= _data.Length - _offset)
        {
            return Take(length);
        }

        // Only a record crossing a boundary needs contiguous scratch space.
        var copy = GC.AllocateUninitializedArray<byte>(length);
        int done = _data.Length - _offset;
        _data.AsSpan(_offset).CopyTo(copy);
        while (done < length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _data = await chunks[_nextChunk++].GetDataAsync().ConfigureAwait(false);
            _offset = Math.Min(length - done, _data.Length);
            _data.AsSpan(0, _offset).CopyTo(copy.AsSpan(done));
            done += _offset;
        }

        return new ArraySegment<byte>(copy);
    }
}
