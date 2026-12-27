using System.Text;
using NwcIO.Internal.Container;
using NwcIO.Model;
using NwcIO.Model.TimeLiner;
using Xunit;

namespace NwcIO.Tests;

public class TimeLinerTests
{
    [Fact]
    public void FlattenTasks_TakesAPrefixWithoutAllocatingForUnvisitedSiblings()
    {
        var flat = new NwcTimeLinerSchedule("Flat");
        for (int i = 0; i < 100_000; i++)
            flat.Tasks.Add(new NwcTimeLinerTask($"t{i}", $"t{i}", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1)));
        _ = new NwcTimeLinerSchedule("Warm", [flat.Tasks[0]]).FlattenTasks().First();

        long before = GC.GetAllocatedBytesForCurrentThread();
        var first = flat.FlattenTasks().First();
        long flatAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal("t0", first.Id);
        // A stack filled with every top-level sibling grew with the width of the schedule
        Assert.True(flatAllocated < 1024, $"taking the first of {flat.Tasks.Count} flat tasks allocated {flatAllocated} bytes");

        var wide = new NwcTimeLinerSchedule("Wide");
        var parent = new NwcTimeLinerTask("p", "p", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1));
        for (int i = 0; i < 100_000; i++)
            parent.Children.Add(new NwcTimeLinerTask($"c{i}", $"c{i}", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1)));
        wide.Tasks.Add(parent);
        _ = new NwcTimeLinerSchedule("Warm", [new NwcTimeLinerTask("p", "p", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1))])
            .FlattenTasks().First();

        before = GC.GetAllocatedBytesForCurrentThread();
        var prefix = wide.FlattenTasks().Take(2).ToArray();
        long childAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(["p", "c0"], prefix.Select(task => task.Id));
        // A stack filled with every child before yielding the first grew with the number of siblings
        Assert.True(childAllocated < 1024, $"taking the first child of {parent.Children.Count} allocated {childAllocated} bytes");
    }

    [Fact]
    public void TimeLinerSchedule_NwcRoundtrip_PreservesTaskTreeAndMetadata()
    {
        var start = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var parent = new NwcTimeLinerTask("P", "Phase 1", start, start.AddDays(30))
        {
            Progress = 0.5,
        };
        parent.AttachedNodeIds.AddRange([7, 8]);
        var child = new NwcTimeLinerTask("C", "Child", start, start.AddDays(10))
        {
            Progress = 1.0,
        };
        child.AttachedNodeIds.Add(9);
        parent.Children.Add(child);
        var multiline = new NwcTimeLinerTask("M", "Line1\nLine2\r\nLine3", start, start.AddDays(5));
        var schedule = new NwcTimeLinerSchedule("My Schedule", [parent, multiline]);
        var doc = new NwcDocumentBuilder()
            .SetFileInfo("ScheduleModel.nwc")
            .SetTimeLiner(schedule)
            .Build();

        using var ms = new MemoryStream();
        doc.Save(ms);
        ms.Position = 0;

        var loaded = NwcDocument.Open(ms).TimeLiner;
        Assert.NotNull(loaded);
        Assert.Equal(schedule.Name, loaded.Name);
        Assert.Equal(2, loaded.Tasks.Count);
        Assert.Equal(3, loaded.FlattenTasks().Count());
        var loadedParent = loaded.Tasks[0];
        Assert.Equal(parent.Id, loadedParent.Id);
        Assert.Equal(parent.Name, loadedParent.Name);
        Assert.Equal(parent.Progress, loadedParent.Progress);
        Assert.Equal(parent.AttachedNodeIds, loadedParent.AttachedNodeIds);
        var loadedChild = Assert.Single(loadedParent.Children);
        Assert.Equal(child.Id, loadedChild.Id);
        Assert.Equal(child.Name, loadedChild.Name);
        Assert.Equal(child.Progress, loadedChild.Progress);
        Assert.Equal(child.AttachedNodeIds, loadedChild.AttachedNodeIds);
        Assert.Empty(loadedChild.Children);
        Assert.Equal(multiline.Id, loaded.Tasks[1].Id);
        Assert.Equal(multiline.Name, loaded.Tasks[1].Name);
    }

    [Fact]
    public void TimeLinerSchedule_OpensLegacyEmbeddedCsv()
    {
        // Construct the old binary payload independently of the current writer.
        var csv = "\uFEFFTask ID,Task Name,Task Type,Planned Start,Planned End,Actual Start,Actual End,Planned Cost,ActualCost,Attached Set,Progress\r\n"
            + "A1,Groundworks,Construct,2026-09-01 00:00:00,2026-09-15 00:00:00,,,75000.00,,Groundwork Elements,50 %\r\n";
        var csvBytes = Encoding.UTF8.GetBytes(csv);
        using var payload = new MemoryStream();
        using (var writer = new BinaryWriter(payload, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(100);
            writer.Write(106);
            writer.Write(1);
            writer.Write(csvBytes.Length);
            writer.Write(csvBytes);
        }

        using var ms = new MemoryStream();
        NwcContainerWriter.Write(ms, [payload.ToArray()]);
        ms.Position = 0;

        var loaded = NwcDocument.Open(ms).TimeLiner;
        Assert.NotNull(loaded);
        Assert.Equal("TimeLiner Schedule", loaded.Name);
        var task = Assert.Single(loaded.Tasks);
        Assert.Equal("A1", task.Id);
        Assert.Equal("Groundworks", task.Name);
        Assert.Equal(NwcTimeLinerTaskType.Construct, task.TaskType);
        Assert.Equal(new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero), task.PlannedStart);
        Assert.Equal(task.PlannedStart.AddDays(14), task.PlannedEnd);
        Assert.Equal(75000m, task.PlannedCost);
        Assert.Equal("Groundwork Elements", task.AttachedSelectionSetName);
        Assert.Equal(0.5, task.Progress);
    }

    [Fact]
    public void TimeLinerSchedule_ComputesDatesAndProgress()
    {
        var baseDate = new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.Zero);

        var task1 = new NwcTimeLinerTask("T1", "Excavation", baseDate, baseDate.AddDays(10), NwcTimeLinerTaskType.Construct)
        {
            PlannedCost = 50000m,
        };
        task1.AttachedNodeIds.Add(101);

        var task2 = new NwcTimeLinerTask("T2", "Foundations", baseDate.AddDays(10), baseDate.AddDays(25), NwcTimeLinerTaskType.Construct)
        {
            PlannedCost = 120000m,
        };
        task2.AttachedNodeIds.Add(102);

        var schedule = new NwcTimeLinerSchedule([task1, task2]);

        Assert.Equal(baseDate, schedule.OverallStart);
        Assert.Equal(baseDate.AddDays(25), schedule.OverallEnd);
        Assert.Equal(170000m, schedule.TotalPlannedCost);

        // Simulation query on day 5 (during task 1)
        var midDate = baseDate.AddDays(5);
        var active = schedule.GetActiveTasksAt(midDate);
        var activeTask = Assert.Single(active);
        Assert.Equal("Excavation", activeTask.Name);

        // Simulation states for node 101 and 102
        Assert.Equal(NwcTimeLinerSimulationState.InProgress, schedule.GetNodeStateAt(101, midDate));
        Assert.Equal(NwcTimeLinerSimulationState.NotStarted, schedule.GetNodeStateAt(102, midDate));

        // Simulation query on day 15 (after task 1, during task 2)
        var laterDate = baseDate.AddDays(15);
        Assert.Equal(NwcTimeLinerSimulationState.Completed, schedule.GetNodeStateAt(101, laterDate));
        Assert.Equal(NwcTimeLinerSimulationState.InProgress, schedule.GetNodeStateAt(102, laterDate));

        // Simulation overall progress: 5 days / 25 days = 20%
        double progress = schedule.GetSimulationProgressAt(midDate);
        Assert.Equal(0.2, progress, precision: 2);
    }

    [Fact]
    public void TimeLinerSchedule_RoundtripsThroughCsv()
    {
        var baseDate = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var schedule = new NwcTimeLinerSchedule(
        [
            new NwcTimeLinerTask("1", "Demolish Old Shed", baseDate, baseDate.AddDays(3), NwcTimeLinerTaskType.Demolish)
            {
                PlannedCost = 15000m,
                ActualCost = 14200m,
                AttachedSelectionSetName = "ShedElements",
                Progress = 1,
            },
            new NwcTimeLinerTask("2", "Erect Steel Frame", baseDate.AddDays(4), baseDate.AddDays(20), NwcTimeLinerTaskType.Construct)
            {
                PlannedCost = 350000m,
                AttachedSelectionSetName = "SteelStructure",
                Progress = 0.25,
            }
        ]);

        using var ms = new MemoryStream();
        NwcTimeLinerCsvSerializer.Write(schedule, ms);
        ms.Position = 0;

        var loaded = NwcTimeLinerCsvSerializer.Read(ms);
        Assert.Equal(2, loaded.Tasks.Count);

        var t1 = loaded.Tasks[0];
        Assert.Equal("1", t1.Id);
        Assert.Equal("Demolish Old Shed", t1.Name);
        Assert.Equal(NwcTimeLinerTaskType.Demolish, t1.TaskType);
        Assert.Equal(15000m, t1.PlannedCost);
        Assert.Equal(14200m, t1.ActualCost);
        Assert.Equal("ShedElements", t1.AttachedSelectionSetName);
        Assert.Equal(1, t1.Progress);

        var t2 = loaded.Tasks[1];
        Assert.Equal("2", t2.Id);
        Assert.Equal("Erect Steel Frame", t2.Name);
        Assert.Equal(NwcTimeLinerTaskType.Construct, t2.TaskType);
        Assert.Equal(350000m, t2.PlannedCost);
        Assert.Equal(0.25, t2.Progress);
    }

    [Theory]
    [InlineData("50 %", 0.5)]
    [InlineData("12.5%", 0.125)]
    [InlineData("75", 0.75)]
    [InlineData("150 %", 1.0)]
    [InlineData("-5 %", 0.0)]
    public void Csv_ProgressColumn_IsReadAsPercent(string progress, double expected)
    {
        string csv = "h\nT1,A,Construct,2020-01-01,2020-02-01,,,,,," + progress + "\n";

        var task = Assert.Single(NwcTimeLinerCsvSerializer.Read(new StringReader(csv)).Tasks);

        Assert.Equal(expected, task.Progress);
    }

    [Fact]
    public void Csv_InvalidProgress_IsWarnedAndLeftAtZero()
    {
        const string csv = "h\nT1,A,Construct,2020-01-01,2020-02-01,,,,,,half\nT2,B,Construct,2020-01-01,2020-02-01,,,,,,\n";

        var loaded = NwcTimeLinerCsvSerializer.Read(new StringReader(csv));

        Assert.All(loaded.Tasks, t => Assert.Equal(0, t.Progress));
        var warning = Assert.Single(loaded.Warnings);
        Assert.Contains("progress 'half'", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Csv_QuotedFieldsWithLineBreaksAndSpaces_RoundtripExactly()
    {
        var start = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var schedule = new NwcTimeLinerSchedule(
        [
            new NwcTimeLinerTask("1", "Pour slab\r\nlevel 2, zone \"A\"", start, start.AddDays(2))
            {
                AttachedSelectionSetName = "Slab\nL2",
            },
            new NwcTimeLinerTask("2", " Strip forms ", start.AddDays(3), start.AddDays(4))
            {
                AttachedSelectionSetName = "Forms, L2",
            },
        ]);

        using var ms = new MemoryStream();
        NwcTimeLinerCsvSerializer.Write(schedule, ms);
        ms.Position = 0;

        var loaded = NwcTimeLinerCsvSerializer.Read(ms);

        Assert.Equal(2, loaded.Tasks.Count);
        Assert.Empty(loaded.Warnings);
        Assert.Equal("1", loaded.Tasks[0].Id);
        Assert.Equal("Pour slab\r\nlevel 2, zone \"A\"", loaded.Tasks[0].Name);
        Assert.Equal(start, loaded.Tasks[0].PlannedStart);
        Assert.Equal("Slab\nL2", loaded.Tasks[0].AttachedSelectionSetName);
        Assert.Equal("2", loaded.Tasks[1].Id);
        Assert.Equal(" Strip forms ", loaded.Tasks[1].Name);
        Assert.Equal("Forms, L2", loaded.Tasks[1].AttachedSelectionSetName);
    }

    [Fact]
    public void Csv_UnquotedFieldsAreTrimmedAndAnUnterminatedQuoteIsWarned()
    {
        const string csv = "h\r\n T1 , A ,Construct, 2020-01-01 ,2020-02-01\r\nT2,\"open,Construct,2020-01-01,2020-02-01\r\n";

        var loaded = NwcTimeLinerCsvSerializer.Read(new StringReader(csv));

        var task = Assert.Single(loaded.Tasks);
        Assert.Equal("T1", task.Id);
        Assert.Equal("A", task.Name);
        Assert.Equal(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), task.PlannedStart);
        Assert.Contains(loaded.Warnings, w => w.StartsWith("Row 3: a quoted field is not closed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void Csv_AnUnterminatedQuote_DoesNotDropTheTasksAfterIt(string newline)
    {
        string csv = string.Join(newline,
            "Id,Name,Type,PlannedStart,PlannedEnd",
            "bad,\"open",
            "ok,Complete,Construct,2020-01-01,2020-01-02",
            "T3,\"keeps \"\"this\"\", too\",Demolish,2020-02-01,2020-02-02") + newline;

        var loaded = NwcTimeLinerCsvSerializer.Read(new StringReader(csv));

        Assert.Equal(["ok", "T3"], loaded.Tasks.Select(t => t.Id));
        Assert.Equal("keeps \"this\", too", loaded.Tasks[1].Name);
        Assert.Equal(NwcTimeLinerTaskType.Demolish, loaded.Tasks[1].TaskType);
        var warning = Assert.Single(loaded.Warnings);
        Assert.StartsWith("Row 2: a quoted field is not closed", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void Csv_AnUnterminatedQuoteInAFullRow_KeepsTheRestOfItsLine()
    {
        const string csv = "h\nT1,\"Name, open,Construct,2020-01-01,2020-01-02\nT2,B,Construct,2020-01-01,2020-01-02\n";

        var loaded = NwcTimeLinerCsvSerializer.Read(new StringReader(csv));

        // The open field takes the rest of its line, so the first row has too few fields and is skipped; T2 is kept.
        Assert.Equal("T2", Assert.Single(loaded.Tasks).Id);
        Assert.Single(loaded.Warnings, w => w.StartsWith("Row 2: a quoted field is not closed", StringComparison.Ordinal));
    }

    [Fact]
    public void Csv_UnterminatedFinalFieldPreservesEarlierColumns()
    {
        const string csv = "h\nT1,A,Construct,2020-01-01,2020-02-01,,,,,\"Unfinished";

        var loaded = NwcTimeLinerCsvSerializer.Read(new StringReader(csv));

        var task = Assert.Single(loaded.Tasks);
        Assert.Equal("T1", task.Id);
        Assert.Equal("Unfinished", task.AttachedSelectionSetName);
        Assert.Single(loaded.Warnings, w => w.StartsWith("Row 2: a quoted field is not closed", StringComparison.Ordinal));
    }

    [Fact]
    public void Csv_UnterminatedHeaderWarnsAndPreservesTasks()
    {
        const string csv = "\"Task ID,Task Name\nT1,A,Construct,2020-01-01,2020-02-01";

        var loaded = NwcTimeLinerCsvSerializer.Read(new StringReader(csv));

        Assert.Equal("T1", Assert.Single(loaded.Tasks).Id);
        Assert.Equal("Row 1: unterminated quoted CSV header; ignored.", Assert.Single(loaded.Warnings));
    }

    [Fact]
    public void Csv_InvalidDatesAndMissingId_AreDeterministicAndWarned()
    {
        const string csv = "h\nT1,A,Construct,2020-01-01,2020-02-01\n,B,Construct,not-a-date,\n";

        var first = NwcTimeLinerCsvSerializer.Read(new StringReader(csv));
        var second = NwcTimeLinerCsvSerializer.Read(new StringReader(csv));

        Assert.Equal(2, first.Tasks.Count);
        Assert.Equal("row-3", first.Tasks[1].Id);
        Assert.Equal(DateTimeOffset.UnixEpoch, first.Tasks[1].PlannedStart);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddDays(7), first.Tasks[1].PlannedEnd);
        Assert.Equal(first.Tasks[1].PlannedStart, second.Tasks[1].PlannedStart);
        Assert.Equal(first.Tasks[1].PlannedEnd, second.Tasks[1].PlannedEnd);
        Assert.Contains(first.Warnings, w => w.Contains("id is missing", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(first.Warnings, w => w.Contains("planned start", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(first.Warnings, w => w.Contains("planned end", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TimeLinerSchedule_RoundtripsThroughNwcFile()
    {
        var start = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var schedule = new NwcTimeLinerSchedule(
        [
            new NwcTimeLinerTask("A1", "Groundworks", start, start.AddDays(14)) { PlannedCost = 75000m }
        ]);

        var doc = new NwcDocumentBuilder()
            .SetFileInfo("ScheduleModel.nwc")
            .SetTimeLiner(schedule)
            .Build();

        using var ms = new MemoryStream();
        doc.Save(ms);
        ms.Position = 0;

        var reopened = NwcDocument.Open(ms);
        Assert.NotNull(reopened.TimeLiner);
        var task = Assert.Single(reopened.TimeLiner.Tasks);
        Assert.Equal("A1", task.Id);
        Assert.Equal("Groundworks", task.Name);
        Assert.Equal(75000m, task.PlannedCost);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_ReportsADamagedTimeLinerScheduleThatItSkips(bool keepStreamCatalog)
    {
        var damaged = Encoding.UTF8.GetBytes("<timeliner><tasks><task");
        using var payload = new MemoryStream();
        using (var writer = new BinaryWriter(payload, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(100);
            writer.Write(106);
            writer.Write(1);
            writer.Write(damaged.Length);
            writer.Write(damaged);
        }

        using var ms = new MemoryStream();
        NwcContainerWriter.Write(ms, [payload.ToArray()]);

        ms.Position = 0;
        var document = NwcDocument.Open(ms, new NwcReaderOptions { KeepStreamCatalog = keepStreamCatalog });
        Assert.Null(document.TimeLiner);
        var diagnostic = Assert.Single(document.Diagnostics, d => d.Code == "timeliner-unreadable");
        Assert.Equal(NwcDiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal(0, diagnostic.StreamIndex);
        Assert.StartsWith(UnparsedCandidateMessage, diagnostic.Message, StringComparison.Ordinal);

        ms.Position = 0;
        Assert.Throws<InvalidDataException>(() =>
            NwcDocument.Open(ms, new NwcReaderOptions { KeepStreamCatalog = keepStreamCatalog, Strict = true }));
    }

    // It must not say that a schedule was stored: other data can start like the header
    private const string UnparsedCandidateMessage =
        "XML parsing failed for an unverified TimeLiner candidate stream, so no schedule was read from it: ";

    // Split before its last two indices, this mesh record leaves a chunk that reads as [100][106][count 1][length 6]
    // followed by the name, while the words are two indices, the mesh id and the name length
    [Fact]
    public void Open_DoesNotClaimAScheduleForASplitGeometryChunkThatStartsLikeAFrame()
    {
        var vertices = Enumerable.Range(0, 107).Select(i => new Vector3d(i, i % 2, 0)).ToArray();
        var mesh = new NwcMesh { Id = 1, Name = "<Panel", Vertices = vertices, Indices = [0, 100, 106] };
        NwcStreamSerializer.BuildGeometryAndTocStreams([mesh], out byte[] record, out byte[] wholeToc);
        byte[] head = record[..^24];
        byte[] tail = record[^24..];
        Assert.Equal([100, 106, 1, 6], Enumerable.Range(0, 4).Select(i => BitConverter.ToInt32(tail, i * 4)));
        byte[] splitToc = [.. new[] { 1, 2, head.Length, tail.Length, record.Length }.SelectMany(v => BitConverter.GetBytes(v))];

        var document = OpenStreams(head, tail, splitToc);

        var read = Assert.Single(document.Meshes);
        Assert.Equal(1, read.Id);
        Assert.Equal("<Panel", read.Name);
        Assert.Equal([0, 100, 106], read.Indices);
        Assert.Equal(vertices, read.Vertices);
        Assert.Null(document.TimeLiner);
        var diagnostic = Assert.Single(document.Diagnostics, d => d.Code == "timeliner-unreadable");
        Assert.Equal(1, diagnostic.StreamIndex);
        Assert.StartsWith(UnparsedCandidateMessage, diagnostic.Message, StringComparison.Ordinal);

        // the same record in one chunk is only geometry
        var whole = OpenStrict(record, wholeToc);
        Assert.Equal([0, 100, 106], Assert.Single(whole.Meshes).Indices);
        Assert.DoesNotContain(whole.Diagnostics, d => d.Code == "timeliner-unreadable");
    }

    private static byte[] TimeLinerFrame(byte[] xml, int declaredLength)
    {
        using var payload = new MemoryStream();
        using (var writer = new BinaryWriter(payload, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(100);
            writer.Write(106);
            writer.Write(1);
            writer.Write(declaredLength);
            writer.Write(xml);
        }

        return payload.ToArray();
    }

    private static NwcDocument OpenStreams(params byte[][] streams)
    {
        using var ms = new MemoryStream();
        NwcContainerWriter.Write(ms, streams);
        ms.Position = 0;
        return NwcDocument.Open(ms);
    }

    private static void AssertReportedAndStrictThrows(params byte[][] streams)
    {
        var document = OpenStreams(streams);
        Assert.Null(document.TimeLiner);
        Assert.Single(document.Diagnostics, d => d.Code == "timeliner-unreadable");

        using var ms = new MemoryStream();
        NwcContainerWriter.Write(ms, streams);
        ms.Position = 0;
        Assert.Throws<InvalidDataException>(() => NwcDocument.Open(ms, new NwcReaderOptions { Strict = true }));
    }

    private static byte[] OneTaskXml(string name = "Pour slab")
    {
        using var xml = new MemoryStream();
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        NwcTimeLinerXmlSerializer.Write(new NwcTimeLinerSchedule("Slab", [new NwcTimeLinerTask("T1", name, start, start.AddDays(1))]), xml);
        return xml.ToArray();
    }

    public static TheoryData<string> ReadableFramedPayloads => ["utf-16le", "utf-16be", "spaces", "quoted-csv", "csv-letter-case"];

    [Theory]
    [MemberData(nameof(ReadableFramedPayloads))]
    public void Open_ReadsAFramedScheduleWhateverItsEncodingAndLeadingWhitespace(string kind)
    {
        // without its declaration, which XML allows no whitespace before
        string xmlText = System.Text.RegularExpressions.Regex.Replace(
            Encoding.UTF8.GetString(OneTaskXml()).TrimStart('\uFEFF'), @"^<\?xml[^>]*\?>\s*", "");
        byte[] payload = kind switch
        {
            "utf-16le" => [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("\n" + xmlText)],
            "utf-16be" => [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes("\n" + xmlText)],
            "spaces" => Encoding.UTF8.GetBytes(new string(' ', 128) + xmlText),
            "csv-letter-case" => Encoding.UTF8.GetBytes("Task Id,Task name,Task Type,Planned Start,Planned End,Actual Start,Actual End,Planned Cost,ActualCost,Attached Set,Progress\r\n"
                + "A1,Groundworks,Construct,2026-09-01 00:00:00,2026-09-15 00:00:00,,,,,,\r\n"),
            _ => Encoding.UTF8.GetBytes("\"Task ID\",\"Task Name\",Task Type,Planned Start,Planned End,Actual Start,Actual End,Planned Cost,ActualCost,Attached Set,Progress\r\n"
                + "A1,Groundworks,Construct,2026-09-01 00:00:00,2026-09-15 00:00:00,,,,,,\r\n"),
        };

        var document = OpenStreams(TimeLinerFrame(payload, payload.Length));
        Assert.DoesNotContain(document.Diagnostics, d => d.Code == "timeliner-unreadable");
        Assert.Single(document.TimeLiner!.Tasks);
    }

    // The legacy CSV payloads that the reader salvages tasks from are still read when framed
    [Theory]
    [InlineData("\"Task ID,Task Name\nT1,A,Construct,2020-01-01,2020-02-01")]
    [InlineData("Id,Name,Type,PlannedStart,PlannedEnd\nT1,Complete,Construct,2020-01-01,2020-01-02\n")]
    [InlineData("h\nT1,A,Construct,2020-01-01,2020-02-01\n")]
    [InlineData("h\n\n\n\n\n\n\n\n\n\n\n\n\n\n\n\nT1,A,Construct,2020-01-01,2020-02-01\n")]
    [InlineData("Id,Name,Type,PlannedStart,PlannedEnd,ActualStart\nT1,Groundworks,Construct,,,2026-01-03\n")]
    public void Open_ReadsAFramedLegacyCsvWithoutTheUsualHeader(string csv)
    {
        byte[] payload = Encoding.UTF8.GetBytes(csv);
        var document = OpenStreams(TimeLinerFrame(payload, payload.Length));
        Assert.DoesNotContain(document.Diagnostics, d => d.Code == "timeliner-unreadable");
        Assert.Equal("T1", Assert.Single(document.TimeLiner!.Tasks).Id);
    }

    // A stream without the frame is a TimeLiner stream only by the CSV signature, which a mesh name such as
    // "<Task ID,Task Name" in a split geometry chunk also holds; it stays quiet, even in strict mode
    [Fact]
    public void Open_SkipsAnUnframedStreamWithTheCsvSignatureThatIsNotXmlQuietly()
    {
        byte[] chunk = Encoding.UTF8.GetBytes("<Task ID,Task Name\u0001\u0002");
        var document = OpenStreams(chunk);
        Assert.Null(document.TimeLiner);
        Assert.DoesNotContain(document.Diagnostics, d => d.Code == "timeliner-unreadable");

        using var ms = new MemoryStream();
        NwcContainerWriter.Write(ms, [chunk]);
        ms.Position = 0;
        var strict = NwcDocument.Open(ms, new NwcReaderOptions { Strict = true });
        Assert.Null(strict.TimeLiner);

        // the same damage inside the frame is reported
        AssertReportedAndStrictThrows(TimeLinerFrame(chunk, chunk.Length));
    }

    [Fact]
    public void Open_ReadsAnEmptyTimeLinerFrameAsNoSchedule()
    {
        var document = OpenStreams(TimeLinerFrame([], 0));
        Assert.Empty(document.TimeLiner?.Tasks ?? []);
        Assert.DoesNotContain(document.Diagnostics, d => d.Code == "timeliner-unreadable");
    }

    // A zero length with bytes after the header falls back to the whole stream, as before, so legacy CSV is kept
    [Fact]
    public void Open_ReadsCsvAfterAFrameThatDeclaresNoLength()
    {
        byte[] csv = Encoding.UTF8.GetBytes("Id,Name,Type,PlannedStart,PlannedEnd\nT1,Groundworks,Construct,2026-01-01,2026-01-02\n");
        byte[] frame = TimeLinerFrame(csv, 0);
        Assert.Equal("T1", Assert.Single(OpenStreams(frame).TimeLiner!.Tasks).Id);
        Assert.Equal("T1", Assert.Single(OpenStrict(frame).TimeLiner!.Tasks).Id);
    }

    private static NwcDocument OpenStrict(params byte[][] streams)
    {
        using var ms = new MemoryStream();
        NwcContainerWriter.Write(ms, streams);
        ms.Position = 0;
        return NwcDocument.Open(ms, new NwcReaderOptions { Strict = true });
    }

    [Fact]
    public void Open_ReportsNothingForADocumentWithoutATimeLinerSchedule()
    {
        using var ms = new MemoryStream();
        new NwcDocumentBuilder().SetFileInfo("NoSchedule.nwc").Build().Save(ms);
        ms.Position = 0;

        var document = NwcDocument.Open(ms, new NwcReaderOptions { Strict = true });
        Assert.Null(document.TimeLiner);
        Assert.DoesNotContain(document.Diagnostics, d => d.Code == "timeliner-unreadable");
    }
}
