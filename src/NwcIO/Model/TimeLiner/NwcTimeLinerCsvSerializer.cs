using System.Globalization;
using System.Text;

namespace NwcIO.Model.TimeLiner;

/// <summary>
/// Serializes and deserializes Navisworks 4D TimeLiner schedules to/from CSV format.
/// Fully compatible with Navisworks TimeLiner "Import/Export Tasks to CSV", Microsoft Project, and Primavera P6.
/// CSV has no UTC offset field: dates are written as UTC and read back as UTC, so instants round-trip to the format precision (whole minutes in XER, whole seconds in CSV and Project XML).
/// </summary>
public static class NwcTimeLinerCsvSerializer
{
    private const string DateFormat = "yyyy-MM-dd HH:mm:ss";

    public static void Save(NwcTimeLinerSchedule schedule, string filePath)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(filePath);

        using var fs = File.Create(filePath);
        Write(schedule, fs);
    }

    public static void Write(NwcTimeLinerSchedule schedule, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(stream);

        using var writer = new StreamWriter(stream, Encoding.UTF8, bufferSize: 4096, leaveOpen: true);

        // Header
        writer.WriteLine("Task ID,Task Name,Task Type,Planned Start,Planned End,Actual Start,Actual End,Planned Cost,ActualCost,Attached Set,Progress");

        foreach (var task in schedule.FlattenTasks())
        {
            string line = string.Join(",",
                EscapeCsv(task.Id),
                EscapeCsv(task.Name),
                task.TaskType.ToString(),
                task.PlannedStart.UtcDateTime.ToString(DateFormat, CultureInfo.InvariantCulture),
                task.PlannedEnd.UtcDateTime.ToString(DateFormat, CultureInfo.InvariantCulture),
                task.ActualStart?.UtcDateTime.ToString(DateFormat, CultureInfo.InvariantCulture) ?? string.Empty,
                task.ActualEnd?.UtcDateTime.ToString(DateFormat, CultureInfo.InvariantCulture) ?? string.Empty,
                task.PlannedCost?.ToString("F2", CultureInfo.InvariantCulture) ?? string.Empty,
                task.ActualCost?.ToString("F2", CultureInfo.InvariantCulture) ?? string.Empty,
                EscapeCsv(task.AttachedSelectionSetName ?? string.Empty),
                task.Progress.ToString("P0", CultureInfo.InvariantCulture));

            writer.WriteLine(line);
        }
    }

    public static NwcTimeLinerSchedule Open(string filePath)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        using var fs = File.OpenRead(filePath);
        return Read(fs);
    }

    public static NwcTimeLinerSchedule Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        return Read(reader);
    }

    public static NwcTimeLinerSchedule Read(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var schedule = new NwcTimeLinerSchedule();
        var records = new CsvRecordReader(reader);
        if (records.Read(out _) is null) return schedule;

        // Rows are counted as CSV records: a quoted field may span several lines.
        int rowNumber = 1;
        List<string>? parts;
        while ((parts = records.Read(out bool blank)) != null)
        {
            rowNumber++;
            if (records.Unterminated)
            {
                schedule.Warnings.Add(
                    $"Row {rowNumber}: a quoted field is not closed; the row was read up to the end of its line.");
            }
            if (blank) continue;

            if (parts.Count < 5) continue;

            string id = parts[0];
            if (string.IsNullOrWhiteSpace(id))
            {
                id = $"row-{rowNumber}";
                schedule.Warnings.Add($"Row {rowNumber}: task id is missing; using '{id}'.");
            }
            string name = parts[1];
            string typeStr = parts[2];
            string plannedStartStr = parts[3];
            string plannedEndStr = parts[4];

            if (!Enum.TryParse<NwcTimeLinerTaskType>(typeStr, ignoreCase: true, out var taskType))
            {
                taskType = NwcTimeLinerTaskType.Construct;
            }

            bool hasStart = DateTimeOffset.TryParse(plannedStartStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var pStart);
            bool hasEnd = DateTimeOffset.TryParse(plannedEndStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var pEnd);
            if (!hasStart)
            {
                // A valid end pins the task; only with no dates at all does the epoch placeholder remain.
                pStart = hasEnd ? NwcTimeLinerDates.AddDays(pEnd, -7) : DateTimeOffset.UnixEpoch;
                schedule.Warnings.Add(
                    $"Row {rowNumber} ('{id}'): planned start '{plannedStartStr}' is missing or invalid; using {pStart:o}.");
            }
            if (!hasEnd)
            {
                pEnd = NwcTimeLinerDates.AddDays(pStart, 7);
                schedule.Warnings.Add(
                    $"Row {rowNumber} ('{id}'): planned end '{plannedEndStr}' is missing or invalid; using {pEnd:o}.");
            }

            var task = new NwcTimeLinerTask(id, name, pStart, pEnd, taskType);

            if (parts.Count > 5 && !string.IsNullOrWhiteSpace(parts[5]))
            {
                if (DateTimeOffset.TryParse(parts[5], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var aStart))
                {
                    task.ActualStart = aStart;
                }
                else
                {
                    schedule.Warnings.Add($"Row {rowNumber} ('{id}'): actual start '{parts[5]}' is invalid; ignored.");
                }
            }
            if (parts.Count > 6 && !string.IsNullOrWhiteSpace(parts[6]))
            {
                if (DateTimeOffset.TryParse(parts[6], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var aEnd))
                {
                    task.ActualEnd = aEnd;
                }
                else
                {
                    schedule.Warnings.Add($"Row {rowNumber} ('{id}'): actual end '{parts[6]}' is invalid; ignored.");
                }
            }
            if (parts.Count > 7 && decimal.TryParse(parts[7], NumberStyles.Float, CultureInfo.InvariantCulture, out var pCost))
            {
                task.PlannedCost = pCost;
            }
            if (parts.Count > 8 && decimal.TryParse(parts[8], NumberStyles.Float, CultureInfo.InvariantCulture, out var aCost))
            {
                task.ActualCost = aCost;
            }
            if (parts.Count > 9 && !string.IsNullOrWhiteSpace(parts[9]))
            {
                task.AttachedSelectionSetName = parts[9];
            }

            schedule.Tasks.Add(task);
        }

        return schedule;
    }

    private static string EscapeCsv(string text)
    {
        // Quoted, because the reader trims unquoted fields, and keeps quoted fields exactly.
        if (text.Contains(',') || text.Contains('"') || text.Contains('\n') || text.Contains('\r') ||
            (text.Length > 0 && (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1]))))
        {
            return $"\"{text.Replace("\"", "\"\"")}\"";
        }
        return text;
    }

    /// <summary>
    /// Reads CSV records as <see cref="Write"/> produces them (RFC 4180): a quoted field keeps its text exactly, including
    /// commas, doubled quotes and line breaks; an unquoted field is trimmed. A quote that is still open at the end of the
    /// input is not allowed to swallow the rows after it: that record is read again with its line break ending it, the
    /// open field keeps the rest of that line, and <see cref="Unterminated"/> is set.
    /// </summary>
    private sealed class CsvRecordReader(TextReader reader)
    {
        private readonly string _text = reader.ReadToEnd();
        private int _pos;

        /// <summary>True when the record last read had a quoted field that was never closed.</summary>
        public bool Unterminated { get; private set; }

        /// <summary>Reads the next record; null at the end of the input. <paramref name="blank"/> tells a line of white
        /// space only.</summary>
        public List<string>? Read(out bool blank)
        {
            Unterminated = false;
            if (_pos >= _text.Length)
            {
                blank = true;
                return null;
            }

            int start = _pos;
            var fields = Parse(lineBreakEndsQuote: false, out blank, out bool open, out bool brokeInQuote);
            if (open)
            {
                Unterminated = true;
                if (brokeInQuote)
                {
                    // Read the record again as one line, so that the records after it survive.
                    _pos = start;
                    fields = Parse(lineBreakEndsQuote: true, out blank, out _, out _);
                }
            }
            return fields;
        }

        private List<string> Parse(bool lineBreakEndsQuote, out bool blank, out bool open, out bool brokeInQuote)
        {
            blank = true;
            brokeInQuote = false;
            var fields = new List<string>();
            var sb = new StringBuilder();
            bool inQuotes = false;
            bool quoted = false;
            while (_pos < _text.Length)
            {
                char ch = _text[_pos++];
                if (inQuotes)
                {
                    if (ch is '\r' or '\n')
                    {
                        brokeInQuote = true;
                        if (lineBreakEndsQuote)
                        {
                            if (ch == '\r' && Peek() == '\n') _pos++;
                            inQuotes = false;
                            break;
                        }
                        sb.Append(ch);
                    }
                    else if (ch != '"')
                    {
                        sb.Append(ch);
                    }
                    else if (Peek() == '"')
                    {
                        sb.Append('"');
                        _pos++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                    continue;
                }

                if (ch is '\r' or '\n')
                {
                    if (ch == '\r' && Peek() == '\n') _pos++;
                    break;
                }

                if (ch == '"')
                {
                    // White space before the opening quote is not part of the field.
                    if (!quoted && string.IsNullOrWhiteSpace(sb.ToString())) sb.Clear();
                    inQuotes = true;
                    quoted = true;
                    blank = false;
                }
                else if (ch == ',')
                {
                    fields.Add(Field(sb, quoted));
                    sb.Clear();
                    quoted = false;
                    blank = false;
                }
                else if (!(quoted && char.IsWhiteSpace(ch)))
                {
                    // White space after the closing quote is not part of the field either.
                    sb.Append(ch);
                    if (!char.IsWhiteSpace(ch)) blank = false;
                }
            }

            open = inQuotes;
            fields.Add(Field(sb, quoted));
            return fields;
        }

        private static string Field(StringBuilder sb, bool quoted) => quoted ? sb.ToString() : sb.ToString().Trim();

        private int Peek() => _pos < _text.Length ? _text[_pos] : -1;
    }
}
