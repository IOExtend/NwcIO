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

    // [100][106] is the TimeLiner tag, but also the start of a TOC with 100 records in 106 chunks and of a GUID
    // table with 106 entries. Each keeps its kind, and a real schedule of the same length is still a schedule.
    [Fact]
    public void ClassifyPrefix_TimeLinerTagCollisions_KeepTheirKinds()
    {
        var toc = new byte[8 + 4 * 106 + 4 * 100];
        BinaryPrimitives.WriteInt32LittleEndian(toc, 100);
        BinaryPrimitives.WriteInt32LittleEndian(toc.AsSpan(4), 106);
        for (int offset = 8; offset < toc.Length; offset += 4)
            BinaryPrimitives.WriteInt32LittleEndian(toc.AsSpan(offset), 36);

        var guids = new byte[8 + 16 * 106];
        BinaryPrimitives.WriteInt32LittleEndian(guids, 100);
        BinaryPrimitives.WriteInt32LittleEndian(guids.AsSpan(4), 106);
        for (int i = 0; i < 106; i++)
            new Guid(i + 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11).TryWriteBytes(guids.AsSpan(8 + 16 * i));

        Assert.Equal(NwcStreamKind.Toc, Classify(toc));
        Assert.Equal(NwcStreamKind.Guids, Classify(guids));

        // chunk sizes that read as a fitting payload length and a UTF-16 byte order mark with '<'
        var tocLikeUtf16 = (byte[])toc.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(tocLikeUtf16.AsSpan(12), 32);
        BinaryPrimitives.WriteInt32LittleEndian(tocLikeUtf16.AsSpan(16), 0x003CFEFF);
        Assert.Equal(NwcStreamKind.Toc, Classify(tocLikeUtf16));

        // GUID bytes that read as a length of 4 and "<x/>"
        var guidsLikeXml = (byte[])guids.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(guidsLikeXml.AsSpan(12), 4);
        "<x/>"u8.CopyTo(guidsLikeXml.AsSpan(16));
        Assert.Equal(NwcStreamKind.Guids, Classify(guidsLikeXml));

        Assert.Equal(NwcStreamKind.TimeLiner, Classify(PaddedTimeLinerFrame(toc.Length)));
        Assert.Equal(NwcStreamKind.TimeLiner, Classify(PaddedTimeLinerFrame(guids.Length)));

        // a damaged schedule of those lengths is still a schedule, so that it is reported
        foreach (int length in new[] { toc.Length, toc.Length + 4, guids.Length })
        {
            var damaged = PaddedTimeLinerFrame(length);
            damaged[Array.LastIndexOf(damaged, (byte)'>')] = (byte)' ';
            Assert.Equal(NwcStreamKind.TimeLiner, Classify(damaged));
        }
    }

    // A mesh record split right before triangle indices 100, 106, 0 leaves a chunk that starts with the TimeLiner tag;
    // the TOC that lists it makes it geometry, and a real schedule after the TOC is still a schedule.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClassifyAll_TocChunkWithTheTimeLinerTag_IsGeometry(bool withSchedule)
    {
        var first = new byte[24];
        first.AsSpan().Fill(0x11);
        var continuation = new byte[24];
        BinaryPrimitives.WriteInt32LittleEndian(continuation, 100);
        BinaryPrimitives.WriteInt32LittleEndian(continuation.AsSpan(4), 106);
        BinaryPrimitives.WriteInt32LittleEndian(continuation.AsSpan(8), 0);
        var toc = new byte[8 + 4 * 2 + 4 * 1];
        BinaryPrimitives.WriteInt32LittleEndian(toc, 1);
        BinaryPrimitives.WriteInt32LittleEndian(toc.AsSpan(4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(toc.AsSpan(8), first.Length);
        BinaryPrimitives.WriteInt32LittleEndian(toc.AsSpan(12), continuation.Length);
        BinaryPrimitives.WriteInt32LittleEndian(toc.AsSpan(16), first.Length + continuation.Length);

        var data = new List<byte[]> { first, continuation, toc };
        if (withSchedule) data.Add(PaddedTimeLinerFrame(4096));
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
    public void ClassifyPrefix_TimeLinerFrameWhoseXmlNamesARevitClass_IsTimeLiner()
    {
        var xml = System.Text.Encoding.UTF8.GetBytes("<exchange name='LcRevit coordination'><tasks><task");
        var frame = new byte[16 + xml.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, 100);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), 106);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(8), 1);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(12), xml.Length);
        xml.CopyTo(frame, 16);

        Assert.Equal(NwcStreamKind.TimeLiner, Classify(frame));
    }

    // The prefix first, as the reader does, then the whole stream when the prefix cannot decide.
    private static NwcStreamKind? Classify(byte[] data) =>
        StreamClassifier.ClassifyPrefix(data.AsSpan(0, Math.Min(data.Length, StreamClassifier.PrefixLength)), data.Length)
        ?? StreamClassifier.ClassifyPrefix(data, data.Length);

    // XML schedule framed as the writer does, padded with spaces to the given stream length.
    private static byte[] PaddedTimeLinerFrame(int length)
    {
        var frame = new byte[length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, 100);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), 106);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(8), 0);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(12), length - 16);
        using var xmlStream = new MemoryStream();
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        NwcIO.Model.TimeLiner.NwcTimeLinerXmlSerializer.Write(
            new NwcIO.Model.TimeLiner.NwcTimeLinerSchedule("Slab", [new NwcIO.Model.TimeLiner.NwcTimeLinerTask("T1", "Pour", start, start.AddDays(1))]), xmlStream);
        var xml = xmlStream.ToArray();
        Assert.True(16 + xml.Length <= length);
        xml.CopyTo(frame.AsSpan(16));
        frame.AsSpan(16 + xml.Length).Fill((byte)' ');
        return frame;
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
