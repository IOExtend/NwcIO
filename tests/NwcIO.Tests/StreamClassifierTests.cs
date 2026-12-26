using System.Buffers.Binary;
using NwcIO.Internal.Container;
using NwcIO.Internal.Parsing;
using Xunit;

namespace NwcIO.Tests;

public class StreamClassifierTests
{
    [Fact]
    public void ClassifyPrefix_LongPartitionPath_UsesTheStreamLength()
    {
        const int pathLength = 2_000;
        var data = new byte[12 + pathLength];
        BinaryPrimitives.WriteInt64LittleEndian(data, 7);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), pathLength);
        data.AsSpan(12).Fill((byte)'a');

        var prefix = data.AsSpan(0, StreamClassifier.PrefixLength);
        Assert.Equal(NwcStreamKind.PartitionHeader, StreamClassifier.ClassifyPrefix(prefix, data.Length));
        Assert.Equal(NwcStreamKind.Unknown, StreamClassifier.ClassifyPrefix(prefix, data.Length - 1));
    }

    // A mesh record split right before triangle indices 100, 106, 0 leaves a chunk that starts with the TimeLiner tag.
    // A TOC whose sizes match the chunks makes it geometry; a real schedule after the TOC is still a schedule.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClassifyAll_VerifiedTocChunkWithTheTimeLinerTag_IsGeometry(bool withSchedule)
    {
        var first = new byte[24];
        first.AsSpan().Fill(0x11);
        var continuation = new byte[24];
        BinaryPrimitives.WriteInt32LittleEndian(continuation, 100);
        BinaryPrimitives.WriteInt32LittleEndian(continuation.AsSpan(4), 106);
        var toc = new byte[8 + 4 * 2 + 4 * 1];
        BinaryPrimitives.WriteInt32LittleEndian(toc, 1);
        BinaryPrimitives.WriteInt32LittleEndian(toc.AsSpan(4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(toc.AsSpan(8), first.Length);
        BinaryPrimitives.WriteInt32LittleEndian(toc.AsSpan(12), continuation.Length);
        BinaryPrimitives.WriteInt32LittleEndian(toc.AsSpan(16), first.Length + continuation.Length);

        var data = new List<byte[]> { first, continuation, toc };
        if (withSchedule)
        {
            var xml = "<timeliner><tasks/></timeliner>"u8.ToArray();
            var frame = new byte[16 + xml.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, 100);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), 106);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(12), xml.Length);
            xml.CopyTo(frame, 16);
            data.Add(frame);
        }
        var streams = data.Select((bytes, i) => new LcRawStream
        {
            Index = i,
            SectionIndex = 0,
            FileOffset = 0,
            CompressedLength = 0,
            GapBefore = 0,
            Data = bytes,
        }).ToList();

        await StreamClassifier.ClassifyAllAsync(streams, CancellationToken.None);

        Assert.Equal(NwcStreamKind.Geometry, streams[1].Kind);
        Assert.Equal(NwcStreamKind.Toc, streams[2].Kind);
        if (withSchedule) Assert.Equal(NwcStreamKind.TimeLiner, streams[3].Kind);
    }

    [Fact]
    public void ClassifyPrefix_SavedViewAtLastSupportedOffset_ReturnsSavedViews()
    {
        var data = new byte[2_000];
        SavedViewStream(1).Data.CopyTo(data, 512);

        Assert.Equal(NwcStreamKind.SavedViews,
            StreamClassifier.ClassifyPrefix(data.AsSpan(0, StreamClassifier.PrefixLength), data.Length));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Classify_LargeTocChecksEntriesBeyondThePrefix(bool invalidLastEntry)
    {
        const int recordCount = 200;
        var data = new byte[8 + sizeof(int) * (recordCount + 1)];
        BinaryPrimitives.WriteInt32LittleEndian(data, recordCount);
        for (int offset = 4; offset < data.Length; offset += sizeof(int))
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset), 1);
        }
        if (invalidLastEntry)
        {
            data.AsSpan(data.Length - sizeof(int)).Clear();
        }

        Assert.Null(StreamClassifier.ClassifyPrefix(data.AsSpan(0, StreamClassifier.PrefixLength), data.Length));
        Assert.Equal(invalidLastEntry ? NwcStreamKind.Unknown : NwcStreamKind.Toc,
            StreamClassifier.ClassifyPrefix(data, data.Length));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Classify_GuidShapedToc_ReturnsToc(int chunkCount)
    {
        var recordCount = 3 * chunkCount;
        var data = new byte[8 + 4 * chunkCount + 4 * recordCount];
        BinaryPrimitives.WriteInt32LittleEndian(data, recordCount);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), chunkCount);
        for (var i = 0; i < chunkCount; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8 + 4 * i), 180);
        }
        for (var i = 0; i < recordCount; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8 + 4 * chunkCount + 4 * i), 60);
        }

        var stream = new LcRawStream
        {
            Index = chunkCount,
            SectionIndex = 0,
            FileOffset = 0,
            CompressedLength = 0,
            GapBefore = 0,
            Data = data,
        };

        Assert.Equal(NwcStreamKind.Toc, StreamClassifier.Classify(stream));
    }

    [Fact]
    public void Classify_LinkStreamThatMatchesLegacyTransformHeader_ReturnsTransformLinks()
    {
        // NWTL with 100 links, the first one an index of 13, also matches the legacy [n][100][13] layout.
        var data = new byte[8 + 4 * 100];
        BinaryPrimitives.WriteInt32LittleEndian(data, TransformStreamFormat.LinksMagic);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), 100);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), 13);
        for (var i = 1; i < 100; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8 + 4 * i), -1);
        }

        var stream = new LcRawStream
        {
            Index = 0,
            SectionIndex = 0,
            FileOffset = 0,
            CompressedLength = 0,
            GapBefore = 0,
            Data = data,
        };

        Assert.Equal(NwcStreamKind.TransformLinks, StreamClassifier.Classify(stream));
    }

    [Theory]
    [InlineData("LcOaNode")]
    [InlineData("LcOaGroup")]
    [InlineData("LcOaScene")]
    public void Classify_NonRevitNodeClass_ReturnsSceneTree(string marker)
    {
        var data = new byte[64];
        BinaryPrimitives.WriteInt32LittleEndian(data, 1);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), 2);
        System.Text.Encoding.ASCII.GetBytes(marker).CopyTo(data, 8);

        var stream = new LcRawStream
        {
            Index = 0,
            SectionIndex = 0,
            FileOffset = 0,
            CompressedLength = 0,
            GapBefore = 0,
            Data = data,
        };

        Assert.Equal(NwcStreamKind.SceneTree, StreamClassifier.Classify(stream));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Classify_SavedViewWithEitherProjection_ReturnsSavedViews(int projection)
    {
        Assert.Equal(NwcStreamKind.SavedViews, StreamClassifier.Classify(SavedViewStream(projection)));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public void Classify_SavedViewWithUnknownProjection_IsNotSavedViews(int projection)
    {
        Assert.NotEqual(NwcStreamKind.SavedViews, StreamClassifier.Classify(SavedViewStream(projection)));
    }

    private static LcRawStream SavedViewStream(int projection)
    {
        var data = new byte[200];
        BinaryPrimitives.WriteInt32LittleEndian(data, 517);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), projection);
        BinaryPrimitives.WriteDoubleLittleEndian(data.AsSpan(36), 0.0);
        BinaryPrimitives.WriteDoubleLittleEndian(data.AsSpan(44), 0.0);
        BinaryPrimitives.WriteDoubleLittleEndian(data.AsSpan(52), 0.0);
        BinaryPrimitives.WriteDoubleLittleEndian(data.AsSpan(60), 1.0);

        return new LcRawStream
        {
            Index = 0,
            SectionIndex = 0,
            FileOffset = 0,
            CompressedLength = 0,
            GapBefore = 0,
            Data = data,
        };
    }
}
