using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using NwcIO.Internal.Container;
using NwcIO.Internal.Parsing;
using NwcIO.Model;
using NwcIO.Model.Sets;
using NwcIO.Model.TimeLiner;
using Xunit;

namespace NwcIO.Tests;

public class TimeLinerXmlTests
{
    private static readonly int[] Phase1Nodes = [101, 102, 103];
    private static readonly int[] Phase2Nodes = [201, 202, 203, 204];
    private static readonly int[] SetPilesNodes = [501, 502, 503];
    private static readonly int[] SetColumnsNodes = [601, 602];

    private static string NestedTasks(int depth) =>
        "<schedule>" +
        string.Concat(Enumerable.Repeat("<tasks><task id=\"t\" name=\"t\">", depth)) +
        string.Concat(Enumerable.Repeat("</task></tasks>", depth)) +
        "</schedule>";

    [Fact]
    public void Write_ChecksTaskDepthWithoutAllocatingPerFlatTask()
    {
        var schedule = new NwcTimeLinerSchedule("Flat");
        for (int i = 0; i < 20_000; i++)
            schedule.Tasks.Add(new NwcTimeLinerTask($"t{i}", $"t{i}", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1)));
        using var stream = new MemoryStream(32 << 20);
        NwcTimeLinerXmlSerializer.Write(schedule, stream);
        long written = stream.Length;

        stream.SetLength(0);
        long before = GC.GetAllocatedBytesForCurrentThread();
        NwcTimeLinerXmlSerializer.Write(schedule, stream);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(written, stream.Length);
        // A depth check with a stack of its own grew with the number of top-level tasks, about 50 bytes a task
        Assert.True(allocated < 810L * schedule.Tasks.Count, $"writing {schedule.Tasks.Count} tasks allocated {allocated} bytes");
    }

    [Fact]
    public void Read_DoesNotAllocateAPendingStackPerFlatTask()
    {
        var xml = new StringBuilder("<exchange name=\"Flat\"><tasks>");
        for (int i = 0; i < 20_000; i++)
        {
            xml.Append(CultureInfo.InvariantCulture, $"<task id=\"t{i}\" name=\"t{i}\"><planned start=\"2026-01-01T00:00:00.0000000+00:00\" end=\"2026-01-02T00:00:00.0000000+00:00\" /></task>");
        }
        xml.Append("</tasks></exchange>");
        byte[] bytes = Encoding.UTF8.GetBytes(xml.ToString());
        using (var warm = new MemoryStream(bytes))
            _ = NwcTimeLinerXmlSerializer.Read(warm);

        using var stream = new MemoryStream(bytes);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var read = NwcTimeLinerXmlSerializer.Read(stream);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(20_000, read.Tasks.Count);
        Assert.Empty(read.Warnings);
        // A pending stack of its own for each root grew with the number of top-level tasks
        Assert.True(allocated < 1000L * read.Tasks.Count, $"reading {read.Tasks.Count} flat tasks allocated {allocated} bytes");
    }

    [Fact]
    public void WideNestedXml_UsesNearlyTheSameAllocationAsFlatXml()
    {
        const int count = 20_000;
        var flat = new NwcTimeLinerSchedule("Wide");
        var nested = TaskChain(1);
        var parent = Assert.Single(nested.Tasks);
        for (int i = 0; i < count; i++)
        {
            var leaf = new NwcTimeLinerTask($"leaf-{i}", "Leaf", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1));
            flat.Tasks.Add(leaf);
            parent.Children.Add(leaf);
        }

        using var flatXml = new MemoryStream();
        using var nestedXml = new MemoryStream();
        NwcTimeLinerXmlSerializer.Write(flat, flatXml);
        NwcTimeLinerXmlSerializer.Write(nested, nestedXml);
        _ = ReadMeasured(flatXml);
        _ = ReadMeasured(nestedXml);

        var (read, nestedRead) = ReadMeasured(nestedXml);
        var (_, flatRead) = ReadMeasured(flatXml);
        long flatWrite = WriteMeasured(flat);
        long nestedWrite = WriteMeasured(nested);

        var children = Assert.Single(read.Tasks).Children;
        Assert.Equal(count, children.Count);
        Assert.Equal(flat.Tasks.Select(task => task.Id), children.Select(task => task.Id));
        Assert.Empty(read.Warnings);
        // Leave room for the extra parent and bookkeeping, not for copies of all its children.
        const long allowance = count * 16L;
        Assert.True(nestedRead <= flatRead + allowance && nestedWrite <= flatWrite + allowance,
            $"Allocated bytes (flat/nested): read {flatRead}/{nestedRead}; write {flatWrite}/{nestedWrite}");

        static (NwcTimeLinerSchedule Schedule, long Allocated) ReadMeasured(MemoryStream stream)
        {
            stream.Position = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            var schedule = NwcTimeLinerXmlSerializer.Read(stream);
            return (schedule, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        static long WriteMeasured(NwcTimeLinerSchedule schedule)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            NwcTimeLinerXmlSerializer.Write(schedule, Stream.Null);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    [Fact]
    public void ReadAndWrite_HandleTasksAtTheLimitOnASmallThreadStack()
    {
        // macOS gives secondary threads 512 KB, and there 257 nested reads overflowed the stack on .NET 8; a thread of
        // 256 KB reads and writes the deepest schedule allowed
        Exception? failure = null;
        int depth = 0;
        var thread = new Thread(() =>
        {
            try
            {
                using var deepest = new MemoryStream(Encoding.UTF8.GetBytes(NestedTasks(NwcTimeLinerXmlSerializer.MaxTaskDepth)));
                var schedule = NwcTimeLinerXmlSerializer.Read(deepest);
                for (var task = Assert.Single(schedule.Tasks); ; task = Assert.Single(task.Children))
                {
                    depth++;
                    if (task.Children.Count == 0) break;
                }

                using var written = new MemoryStream();
                NwcTimeLinerXmlSerializer.Write(schedule, written);
                written.Position = 0;
                Assert.Single(NwcTimeLinerXmlSerializer.Read(written).Tasks);
                Assert.Equal(NwcTimeLinerXmlSerializer.MaxTaskDepth, schedule.FlattenTasks().Count());
                NwcTimeLinerMsProjectXmlSerializer.Write(schedule, new MemoryStream());
                NwcTimeLinerPrimaveraXerSerializer.Write(schedule, new MemoryStream());
                NwcTimeLinerCsvSerializer.Write(schedule, new MemoryStream());
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }, maxStackSize: 256 * 1024);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
        Assert.Equal(NwcTimeLinerXmlSerializer.MaxTaskDepth, depth);
    }

    [Fact]
    public void Read_RejectsTasksNestedPastTheLimitInsteadOfOverflowingTheStack()
    {
        using var deepest = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(NestedTasks(NwcTimeLinerXmlSerializer.MaxTaskDepth)));
        var task = Assert.Single(NwcTimeLinerXmlSerializer.Read(deepest).Tasks);
        for (int level = 1; level < NwcTimeLinerXmlSerializer.MaxTaskDepth; level++)
        {
            task = Assert.Single(task.Children);
        }
        Assert.Empty(task.Children);

        using var tooDeep = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(NestedTasks(NwcTimeLinerXmlSerializer.MaxTaskDepth + 1)));
        Assert.Throws<InvalidDataException>(() => NwcTimeLinerXmlSerializer.Read(tooDeep));

        // Through a document: a shallow schedule reads, and 6000 levels overflowed the stack and ended the process.
        // An ordinary open now keeps the rest and reports the schedule as unreadable; a strict open rejects the file.
        Assert.Single(OpenFramedSchedule(NestedTasks(3)).TimeLiner!.Tasks);
        var opened = OpenFramedSchedule(NestedTasks(6_000));
        Assert.Null(opened.TimeLiner);
        var unreadable = Assert.Single(opened.Diagnostics, d => d.Code == "timeliner-unreadable");
        Assert.Contains("deeper than 256 levels", unreadable.Message, StringComparison.Ordinal);
        var error = Assert.Throws<InvalidDataException>(() => OpenFramedSchedule(NestedTasks(6_000), new NwcReaderOptions { Strict = true }));
        Assert.Contains("deeper than 256 levels", error.Message, StringComparison.Ordinal);
    }

    private static NwcTimeLinerSchedule TaskChain(int depth)
    {
        var schedule = new NwcTimeLinerSchedule("Deep");
        var task = new NwcTimeLinerTask("t1", "t1", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1));
        schedule.Tasks.Add(task);
        for (int level = 2; level <= depth; level++)
        {
            var child = new NwcTimeLinerTask($"t{level}", $"t{level}", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1));
            task.Children.Add(child);
            task = child;
        }
        return schedule;
    }

    [Fact]
    public void Write_RefusesTasksTheReaderWouldReject_BeforeWritingAnything()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-depth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 256 levels round-trip through XML and through a document
            var deepest = TaskChain(NwcTimeLinerXmlSerializer.MaxTaskDepth);
            using (var xml = new MemoryStream())
            {
                NwcTimeLinerXmlSerializer.Write(deepest, xml);
                xml.Position = 0;
                Assert.Single(NwcTimeLinerXmlSerializer.Read(xml).Tasks);
            }
            using var deepStream = new MemoryStream(new NwcDocumentBuilder().SetFileInfo("Deep.nwc").SetTimeLiner(deepest).Build().ToByteArray());
            var saved = NwcDocument.Open(deepStream);
            var task = Assert.Single(saved.TimeLiner!.Tasks);
            for (int level = 1; level < NwcTimeLinerXmlSerializer.MaxTaskDepth; level++)
            {
                task = Assert.Single(task.Children);
            }
            Assert.Equal("t256", task.Id);

            // 257 are refused by every writer, and an existing file is left as it was
            var tooDeep = TaskChain(NwcTimeLinerXmlSerializer.MaxTaskDepth + 1);
            using var refused = new MemoryStream();
            Assert.Throws<ArgumentException>(() => NwcTimeLinerXmlSerializer.Write(tooDeep, refused));
            Assert.Equal(0, refused.Length);
            string xmlPath = Path.Join(dir, "schedule.xml");
            string nwcPath = Path.Join(dir, "deep.nwc");
            File.WriteAllText(xmlPath, "before");
            File.WriteAllText(nwcPath, "before");
            Assert.Throws<ArgumentException>(() => NwcTimeLinerXmlSerializer.Save(tooDeep, xmlPath));
            var document = new NwcDocumentBuilder().SetFileInfo("Deep.nwc").SetTimeLiner(tooDeep).Build();
            Assert.Throws<ArgumentException>(() => document.ToByteArray());
            Assert.Throws<ArgumentException>(() => document.Save(nwcPath));
            Assert.Equal("before", File.ReadAllText(xmlPath));
            Assert.Equal("before", File.ReadAllText(nwcPath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static NwcDocument OpenFramedSchedule(string xml, NwcReaderOptions? options = null)
    {
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(xml);
        var stream = new byte[16 + payload.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(stream, 100);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(stream.AsSpan(4), 106);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(stream.AsSpan(8), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(stream.AsSpan(12), payload.Length);
        payload.CopyTo(stream, 16);
        using var file = new MemoryStream(NwcIO.Internal.Container.NwcContainerWriter.Write([stream]));
        return NwcDocument.Open(file, options);
    }

    [Fact]
    public void Roundtrip_FullSchedule_MatchesOriginal()
    {
        var schedule = new NwcTimeLinerSchedule("Commercial Tower 4D");

        var phase1 = new NwcTimeLinerTask("T1", "Substructure",
            DateTimeOffset.Parse("2026-03-01T08:00:00Z", CultureInfo.InvariantCulture),
            DateTimeOffset.Parse("2026-05-30T17:00:00Z", CultureInfo.InvariantCulture),
            NwcTimeLinerTaskType.Construct)
        {
            PlannedCost = 250000m,
            Progress = 1.0,
            ActualStart = DateTimeOffset.Parse("2026-03-02T08:00:00Z", CultureInfo.InvariantCulture),
            ActualEnd = DateTimeOffset.Parse("2026-05-28T17:00:00Z", CultureInfo.InvariantCulture),
            ActualCost = 245000m,
            AttachedSelectionSetName = "Foundation Piles"
        };
        phase1.AttachedNodeIds.AddRange(Phase1Nodes);

        var subtaskA = new NwcTimeLinerTask("T1.1", "Excavation",
            DateTimeOffset.Parse("2026-03-01T08:00:00Z", CultureInfo.InvariantCulture),
            DateTimeOffset.Parse("2026-03-25T17:00:00Z", CultureInfo.InvariantCulture),
            NwcTimeLinerTaskType.Temporary);

        var subtaskB = new NwcTimeLinerTask("T1.2", "Piling Rig Demobilization",
            DateTimeOffset.Parse("2026-05-20T08:00:00Z", CultureInfo.InvariantCulture),
            DateTimeOffset.Parse("2026-05-30T17:00:00Z", CultureInfo.InvariantCulture),
            NwcTimeLinerTaskType.Demolish);

        phase1.Children.Add(subtaskA);
        phase1.Children.Add(subtaskB);
        schedule.Tasks.Add(phase1);

        var phase2 = new NwcTimeLinerTask("T2", "Superstructure Concrete",
            DateTimeOffset.Parse("2026-06-01T08:00:00Z", CultureInfo.InvariantCulture),
            DateTimeOffset.Parse("2026-10-31T17:00:00Z", CultureInfo.InvariantCulture),
            NwcTimeLinerTaskType.Construct)
        {
            PlannedCost = 1200000m,
            Progress = 0.35,
            AttachedSelectionSetName = "Columns and Slabs"
        };
        phase2.AttachedNodeIds.AddRange(Phase2Nodes);
        schedule.Tasks.Add(phase2);

        // Serialize to stream
        using var ms = new MemoryStream();
        NwcTimeLinerXmlSerializer.Write(schedule, ms);
        ms.Position = 0;

        // Deserialize back
        var roundtripped = NwcTimeLinerXmlSerializer.Read(ms);

        Assert.NotNull(roundtripped);
        Assert.Equal("Commercial Tower 4D", roundtripped.Name);
        Assert.Equal(2, roundtripped.Tasks.Count);

        var t1 = roundtripped.Tasks[0];
        Assert.Equal("T1", t1.Id);
        Assert.Equal("Substructure", t1.Name);
        Assert.Equal(NwcTimeLinerTaskType.Construct, t1.TaskType);
        Assert.Equal(250000m, t1.PlannedCost);
        Assert.Equal(245000m, t1.ActualCost);
        Assert.Equal(1.0, t1.Progress);
        Assert.Equal("Foundation Piles", t1.AttachedSelectionSetName);
        Assert.Equal(Phase1Nodes, t1.AttachedNodeIds);
        Assert.Equal(2, t1.Children.Count);

        var t1_1 = t1.Children[0];
        Assert.Equal("T1.1", t1_1.Id);
        Assert.Equal("Excavation", t1_1.Name);
        Assert.Equal(NwcTimeLinerTaskType.Temporary, t1_1.TaskType);

        var t1_2 = t1.Children[1];
        Assert.Equal("T1.2", t1_2.Id);
        Assert.Equal("Piling Rig Demobilization", t1_2.Name);
        Assert.Equal(NwcTimeLinerTaskType.Demolish, t1_2.TaskType);

        var t2 = roundtripped.Tasks[1];
        Assert.Equal("T2", t2.Id);
        Assert.Equal("Superstructure Concrete", t2.Name);
        Assert.Equal(1200000m, t2.PlannedCost);
        Assert.Equal(0.35, t2.Progress);
        Assert.Equal("Columns and Slabs", t2.AttachedSelectionSetName);
        Assert.Equal(Phase2Nodes, t2.AttachedNodeIds);
    }

    [Fact]
    public void AutoLink_WithSelectionSets_AttachesNodeIds()
    {
        var schedule = new NwcTimeLinerSchedule("AutoLink Test");
        var taskPiles = new NwcTimeLinerTask("1", "Piles",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(10))
        {
            AttachedSelectionSetName = "Set_Piles"
        };
        var taskColumns = new NwcTimeLinerTask("2", "Columns",
            DateTimeOffset.UtcNow.AddDays(11), DateTimeOffset.UtcNow.AddDays(30))
        {
            AttachedSelectionSetName = "Set_Columns"
        };
        schedule.Tasks.Add(taskPiles);
        schedule.Tasks.Add(taskColumns);

        var setPiles = new NwcSelectionSet("Set_Piles", SetPilesNodes);
        var setColumns = new NwcSelectionSet("Set_Columns", SetColumnsNodes);

        var sets = new List<NwcSetItem> { setPiles, setColumns };

        int linked = NwcTimeLinerLinker.AutoLink(schedule, sets);

        Assert.Equal(2, linked);
        Assert.Equal(SetPilesNodes, taskPiles.AttachedNodeIds);
        Assert.Equal(SetColumnsNodes, taskColumns.AttachedNodeIds);
    }

    [Fact]
    public void LinkByNodeName_FindsMatchingSceneNodes()
    {
        var schedule = new NwcTimeLinerSchedule("NameLink Test");
        var taskRoof = new NwcTimeLinerTask("R1", "Roof Truss",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(5));
        schedule.Tasks.Add(taskRoof);

        var root = new NwcNode { Id = 1, Name = "Model", Class = "Root" };
        var level1 = new NwcNode { Id = 2, Name = "Level 1", Class = "Storey" };
        var truss1 = new NwcNode { Id = 10, Name = "Steel Roof Truss A", Class = "Element" };
        var truss2 = new NwcNode { Id = 11, Name = "Steel Roof Truss B", Class = "Element" };
        var wall = new NwcNode { Id = 12, Name = "Curtain Wall", Class = "Element" };

        level1.Children.Add(truss1);
        level1.Children.Add(truss2);
        level1.Children.Add(wall);
        root.Children.Add(level1);

        int linked = NwcTimeLinerLinker.LinkByNodeName(schedule, root, exactMatch: false);

        Assert.Equal(1, linked);
        Assert.Equal(2, taskRoof.AttachedNodeIds.Count);
        Assert.Contains(10, taskRoof.AttachedNodeIds);
        Assert.Contains(11, taskRoof.AttachedNodeIds);
    }

    [Fact]
    public void LinkByNodeName_EmptyTaskName_LinksNothing()
    {
        var root = new NwcNode { Id = 0, Name = "Root", Class = "C" };
        for (int i = 1; i <= 5; i++)
        {
            root.Children.Add(new NwcNode { Id = i, Name = "Wall " + i, Class = "C" });
        }

        var schedule = new NwcTimeLinerSchedule("S");
        var emptyName = new NwcTimeLinerTask("T1", "",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
        var whitespaceName = new NwcTimeLinerTask("T2", "   ",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
        schedule.Tasks.Add(emptyName);
        schedule.Tasks.Add(whitespaceName);

        int linked = NwcTimeLinerLinker.LinkByNodeName(schedule, root);

        Assert.Equal(0, linked);
        Assert.Empty(emptyName.AttachedNodeIds);
        Assert.Empty(whitespaceName.AttachedNodeIds);
    }

    [Fact]
    public void XmlRoundtrip_InProgressTask_KeepsActualStartAndCostWithoutActualEnd()
    {
        var schedule = new NwcTimeLinerSchedule("S");
        var task = new NwcTimeLinerTask("T2", "InProg",
            DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal),
            DateTimeOffset.Parse("2026-01-10T00:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal))
        {
            ActualStart = DateTimeOffset.Parse("2026-01-02T00:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal),
            ActualCost = 10m,
        };
        schedule.Tasks.Add(task);

        using var ms = new MemoryStream();
        NwcTimeLinerXmlSerializer.Write(schedule, ms);
        ms.Position = 0;

        var read = NwcTimeLinerXmlSerializer.Read(ms);
        var roundtripped = Assert.Single(read.Tasks);

        Assert.NotNull(roundtripped.ActualStart);
        Assert.Equal(task.ActualStart.Value, roundtripped.ActualStart!.Value);
        Assert.Null(roundtripped.ActualEnd);
        Assert.NotNull(roundtripped.ActualCost);
        Assert.Equal(10m, roundtripped.ActualCost!.Value);
    }

    [Fact]
    public void Xml_MissingEndAndId_UsesParsedStartAndDeterministicId()
    {
        const string xml = """
            <exchange name="S">
              <tasks>
                <task name="A"><planned start="2026-01-01T00:00:00+03:00" /></task>
              </tasks>
            </exchange>
            """;
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml));

        var read = NwcTimeLinerXmlSerializer.Read(stream);

        var task = Assert.Single(read.Tasks);
        Assert.Equal("task-1", task.Id);
        var start = DateTimeOffset.Parse("2026-01-01T00:00:00+03:00", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        Assert.Equal(start, task.PlannedStart);
        Assert.Equal(start.AddDays(7), task.PlannedEnd);
        Assert.Contains(read.Warnings, w => w.Contains("id is missing", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(read.Warnings, w => w.Contains("planned end", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("<timeliner><tasks><task", false)]
    [InlineData("<timeliner/>", true)]
    public void Parse_HeaderedPayload_ReturnsNullWhenTheXmlIsDamaged(string xml, bool readable)
    {
        var payload = Encoding.UTF8.GetBytes(xml);
        var data = new byte[16 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0), 100);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), 106);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), 1);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(12), payload.Length);
        payload.CopyTo(data, 16);
        var stream = new LcRawStream { Index = 0, FileOffset = 0, CompressedLength = 0, GapBefore = 0, Data = data, SectionIndex = 0 };

        var schedule = TimeLinerParser.Parse(stream);

        Assert.Equal(readable, schedule is not null);
    }
}
