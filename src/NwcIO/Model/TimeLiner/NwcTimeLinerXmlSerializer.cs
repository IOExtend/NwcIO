using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace NwcIO.Model.TimeLiner;

/// <summary>
/// Serializes and deserializes Navisworks 4D TimeLiner construction simulation schedules
/// to and from standard Navisworks XML format (.xml).
/// </summary>
public static class NwcTimeLinerXmlSerializer
{
    private const string SchemaLocation = "http://download.autodesk.com/us/navisworks/schemas/nw-timeliner-12.0.xsd";

    /// <summary>
    /// Serializes a 4D TimeLiner schedule to an XML file.
    /// </summary>
    /// <exception cref="ArgumentException">Tasks nest deeper than 256 levels; the file is not created.</exception>
    public static void Save(NwcTimeLinerSchedule schedule, string filePath)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(filePath);
        // The document is built, and its depth checked, before the folder or file is touched
        var doc = BuildDocument(schedule);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var fs = File.Create(filePath);
        SaveDocument(doc, fs);
    }

    /// <summary>
    /// Serializes a 4D TimeLiner schedule to an XML stream.
    /// </summary>
    /// <exception cref="ArgumentException">Tasks nest deeper than 256 levels, which <see cref="Read"/> rejects; nothing is written.</exception>
    public static void Write(NwcTimeLinerSchedule schedule, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(stream);
        SaveDocument(BuildDocument(schedule), stream);
    }

    private static XDocument BuildDocument(NwcTimeLinerSchedule schedule)
    {
        var root = new XElement("exchange",
            new XAttribute(XNamespace.Xmlns + "xsi", "http://www.w3.org/2001/XMLSchema-instance"),
            new XAttribute(XNamespace.Get("http://www.w3.org/2001/XMLSchema-instance") + "noNamespaceSchemaLocation", SchemaLocation),
            new XAttribute("name", schedule.Name));

        var tasksElem = new XElement("tasks");
        root.Add(tasksElem);

        // Written in document order with one stack for the whole schedule, as the reader reads; a method per level would
        // put a frame of its own on the stack for each one. Top-level tasks go straight in, so a flat schedule needs no
        // stack at all.
        var pending = new Stack<(NwcTimeLinerTask Task, XElement Into, int Depth)>();
        foreach (var top in schedule.Tasks)
        {
            pending.Push((top, tasksElem, 1));
            while (pending.TryPop(out var item))
            {
                var elem = SerializeTask(item.Task, item.Depth, nameof(schedule));
                item.Into.Add(elem);
                if (item.Task.Children.Count == 0) continue;
                var subtasksElem = new XElement("tasks");
                elem.Add(subtasksElem);
                for (int i = item.Task.Children.Count - 1; i >= 0; i--)
                    pending.Push((item.Task.Children[i], subtasksElem, item.Depth + 1));
            }
        }

        return new XDocument(new XDeclaration("1.0", "UTF-8", null), root);
    }

    private static void SaveDocument(XDocument doc, Stream stream)
    {
        using var writer = new StreamWriter(stream, Encoding.UTF8, bufferSize: 4096, leaveOpen: true);
        doc.Save(writer);
    }

    // One task's own values, without its subtasks; the reader rejects tasks deeper than MaxTaskDepth, so the writer
    // refuses them.
    private static XElement SerializeTask(NwcTimeLinerTask task, int depth, string paramName)
    {
        if (depth > MaxTaskDepth)
            throw new ArgumentException($"TimeLiner tasks nest deeper than {MaxTaskDepth} levels, which the reader rejects.", paramName);

        var elem = new XElement("task",
            new XAttribute("id", task.Id),
            new XAttribute("name", task.Name),
            new XAttribute("type", task.TaskType.ToString()),
            new XAttribute("progress", task.Progress.ToString("F3", CultureInfo.InvariantCulture)));

        var plannedElem = new XElement("planned",
            new XAttribute("start", task.PlannedStart.ToString("o", CultureInfo.InvariantCulture)),
            new XAttribute("end", task.PlannedEnd.ToString("o", CultureInfo.InvariantCulture)));

        if (task.PlannedCost.HasValue)
        {
            plannedElem.Add(new XAttribute("cost", task.PlannedCost.Value.ToString("F2", CultureInfo.InvariantCulture)));
        }
        elem.Add(plannedElem);

        // An in-progress task can have an actual start (and cost) but no actual end yet;
        // each value is written independently so nothing is silently dropped.
        if (task.ActualStart.HasValue || task.ActualEnd.HasValue || task.ActualCost.HasValue)
        {
            var actualElem = new XElement("actual");

            if (task.ActualStart.HasValue)
            {
                actualElem.Add(new XAttribute("start", task.ActualStart.Value.ToString("o", CultureInfo.InvariantCulture)));
            }
            if (task.ActualEnd.HasValue)
            {
                actualElem.Add(new XAttribute("end", task.ActualEnd.Value.ToString("o", CultureInfo.InvariantCulture)));
            }
            if (task.ActualCost.HasValue)
            {
                actualElem.Add(new XAttribute("cost", task.ActualCost.Value.ToString("F2", CultureInfo.InvariantCulture)));
            }
            elem.Add(actualElem);
        }

        if (!string.IsNullOrEmpty(task.AttachedSelectionSetName))
        {
            elem.Add(new XElement("selectionSet", new XAttribute("name", task.AttachedSelectionSetName)));
        }

        if (task.AttachedNodeIds.Count > 0)
        {
            var nodesElem = new XElement("attachedNodes");
            foreach (int nodeId in task.AttachedNodeIds)
            {
                nodesElem.Add(new XElement("node", new XAttribute("id", nodeId)));
            }
            elem.Add(nodesElem);
        }

        return elem;
    }

    /// <summary>
    /// Loads a 4D TimeLiner schedule from an XML file.
    /// </summary>
    public static NwcTimeLinerSchedule Load(string filePath)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        using var fs = File.OpenRead(filePath);
        return Read(fs, Path.GetFileNameWithoutExtension(filePath));
    }

    /// <summary>
    /// Opens and deserializes a 4D TimeLiner schedule from an XML file.
    /// </summary>
    public static NwcTimeLinerSchedule Open(string filePath) => Load(filePath);

    /// <summary>
    /// Reads a 4D TimeLiner schedule from an XML stream.
    /// </summary>
    /// <exception cref="System.Xml.XmlException">The stream is not well-formed XML.</exception>
    /// <exception cref="InvalidDataException">Tasks nest deeper than 256 levels.</exception>
    public static NwcTimeLinerSchedule Read(Stream stream, string defaultName = "TimeLiner Schedule")
    {
        ArgumentNullException.ThrowIfNull(stream);

        var doc = XDocument.Load(stream);
        var root = doc.Root;
        if (root is null)
        {
            return new NwcTimeLinerSchedule(defaultName);
        }

        string scheduleName = root.Attribute("name")?.Value ?? defaultName;
        var schedule = new NwcTimeLinerSchedule(scheduleName);

        var tasksElem = root.Element("tasks") ?? (root.Name.LocalName == "tasks" ? root : null);
        if (tasksElem is not null)
        {
            int taskIndex = 0;
            // One stack for the whole schedule; a stack per root allocated even for files of flat tasks.
            var pending = new Stack<(XElement Element, NwcTimeLinerTask? Parent, int Depth)>();
            foreach (var taskElem in tasksElem.Elements("task"))
            {
                schedule.Tasks.Add(ParseTask(taskElem, schedule, ref taskIndex, depth: 1, pending));
            }
        }

        return schedule;
    }

    // The trees that hold tasks are walked recursively later; past this depth a file is rejected instead of
    // overflowing the stack, which no caller could catch.
    internal const int MaxTaskDepth = 256;

    // A task and its subtasks, read in document order with a stack shared across roots: each task is read by a method
    // whose frame, about 2 KB, would otherwise be on the stack once for every level, and 257 levels overflowed the
    // 512 KB that macOS gives a secondary thread.
    private static NwcTimeLinerTask ParseTask(
        XElement elem,
        NwcTimeLinerSchedule schedule,
        ref int taskIndex,
        int depth,
        Stack<(XElement Element, NwcTimeLinerTask? Parent, int Depth)> pending)
    {
        NwcTimeLinerTask? first = null;
        pending.Push((elem, null, depth));
        while (pending.TryPop(out var item))
        {
            if (item.Depth > MaxTaskDepth)
            {
                var error = new InvalidDataException($"TimeLiner tasks nest deeper than {MaxTaskDepth} levels.");
                error.Data[NestingTooDeep] = true;
                throw error;
            }

            var task = ReadTask(item.Element, schedule, ++taskIndex);
            if (item.Parent is null) first = task;
            else item.Parent.Children.Add(task);

            // Later siblings below, so the first subtask and its own subtasks are read next
            if (item.Element.Element("tasks") is { } subtasksElem)
            {
                foreach (var childElem in subtasksElem.Elements("task").Reverse())
                    pending.Push((childElem, task, item.Depth + 1));
            }
        }

        return first!;
    }

    // One task's own values, without its subtasks
    private static NwcTimeLinerTask ReadTask(XElement elem, NwcTimeLinerSchedule schedule, int index)
    {
        string id = elem.Attribute("id")?.Value ?? string.Empty;
        if (string.IsNullOrWhiteSpace(id))
        {
            id = $"task-{index}";
            schedule.Warnings.Add($"Task {index}: id is missing; using '{id}'.");
        }
        string name = elem.Attribute("name")?.Value ?? "Unnamed Task";

        string typeStr = elem.Attribute("type")?.Value ?? "Construct";
        var taskType = Enum.TryParse<NwcTimeLinerTaskType>(typeStr, true, out var parsedType)
            ? parsedType
            : NwcTimeLinerTaskType.Construct;

        double progress = 0.0;
        string? progressStr = elem.Attribute("progress")?.Value;
        if (!string.IsNullOrEmpty(progressStr) && double.TryParse(progressStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double p))
        {
            progress = p > 1.0 ? p / 100.0 : p;
        }

        var plannedElem = elem.Element("planned");
        string? startStr = plannedElem?.Attribute("start")?.Value;
        string? endStr = plannedElem?.Attribute("end")?.Value;
        bool hasStart = DateTimeOffset.TryParse(startStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var plannedStart);
        bool hasEnd = DateTimeOffset.TryParse(endStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var plannedEnd);
        if (!hasStart)
        {
            // A valid end pins the task; only with no dates at all does the epoch placeholder remain.
            plannedStart = hasEnd ? NwcTimeLinerDates.AddDays(plannedEnd, -7) : DateTimeOffset.UnixEpoch;
            schedule.Warnings.Add(
                $"Task '{id}': planned start '{startStr}' is missing or invalid; using {plannedStart:o}.");
        }

        if (!hasEnd)
        {
            // A parsed start may sit at DateTimeOffset.MaxValue; AddDays would throw.
            plannedEnd = NwcTimeLinerDates.AddDays(plannedStart, 7);
            schedule.Warnings.Add(
                $"Task '{id}': planned end '{endStr}' is missing or invalid; using {plannedEnd:o}.");
        }

        decimal? plannedCost = null;
        string? costStr = plannedElem?.Attribute("cost")?.Value;
        if (!string.IsNullOrEmpty(costStr) && decimal.TryParse(costStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var pc))
        {
            plannedCost = pc;
        }

        var task = new NwcTimeLinerTask(id, name, plannedStart, plannedEnd, taskType)
        {
            Progress = progress,
            PlannedCost = plannedCost,
        };

        var actualElem = elem.Element("actual");
        if (actualElem is not null)
        {
            string? actualStartStr = actualElem.Attribute("start")?.Value;
            if (!string.IsNullOrEmpty(actualStartStr))
            {
                if (DateTimeOffset.TryParse(actualStartStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var actStart))
                {
                    task.ActualStart = actStart;
                }
                else
                {
                    schedule.Warnings.Add($"Task '{id}': actual start '{actualStartStr}' is invalid; ignored.");
                }
            }

            string? actualEndStr = actualElem.Attribute("end")?.Value;
            if (!string.IsNullOrEmpty(actualEndStr))
            {
                if (DateTimeOffset.TryParse(actualEndStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var actEnd))
                {
                    task.ActualEnd = actEnd;
                }
                else
                {
                    schedule.Warnings.Add($"Task '{id}': actual end '{actualEndStr}' is invalid; ignored.");
                }
            }

            string? actualCostStr = actualElem.Attribute("cost")?.Value;
            if (!string.IsNullOrEmpty(actualCostStr) && decimal.TryParse(actualCostStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var actCost))
            {
                task.ActualCost = actCost;
            }
        }

        task.AttachedSelectionSetName = elem.Element("selectionSet")?.Attribute("name")?.Value ?? elem.Attribute("selectionSet")?.Value;

        var nodesElem = elem.Element("attachedNodes");
        if (nodesElem is not null)
        {
            foreach (var nodeElem in nodesElem.Elements("node"))
            {
                if (int.TryParse(nodeElem.Attribute("id")?.Value, out int nodeId))
                {
                    task.AttachedNodeIds.Add(nodeId);
                }
            }
        }

        return task;
    }

    /// <summary>Marks the <see cref="InvalidDataException"/> for tasks nested past <see cref="MaxTaskDepth"/>, which a
    /// document reports as an unreadable schedule.</summary>
    internal const string NestingTooDeep = "NwcIO.TimeLinerNestingTooDeep";
}
