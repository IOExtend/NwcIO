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

    // Whether the text reads as a CSV schedule: its first record names the Task ID and Task Name columns (quoted or
    // not, in any letter case), or a record holds the five leading task fields with a planned start or end that
    // reads as a date, as a task row does, and whose ID is not markup. Damaged XML, even a comment line with commas, and binary
    // bytes have neither.
    internal static bool LooksLikeSchedule(TextReader reader)
    {
        var records = new CsvRecordReader(reader);
        var header = records.Read(out _, out _);
        if (header is null) return false;
        if (header.Count >= 2 &&
            header[0].Trim().Equals("Task ID", StringComparison.OrdinalIgnoreCase) &&
            header[1].Trim().Equals("Task Name", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // The reader takes the first record as the header, so task rows are the ones after it, however many blank
        // rows come between
        for (var record = records.Read(out _, out _); record is not null; record = records.Read(out _, out _))
        {
            if (record.Count >= 5 && !record[0].TrimStart().StartsWith('<') && (IsDate(record[3]) || IsDate(record[4])))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsDate(string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _);

    public static NwcTimeLinerSchedule Read(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var schedule = new NwcTimeLinerSchedule();
        var records = new CsvRecordReader(reader);
        if (records.Read(out _, out bool unterminatedHeader) is null) return schedule;
        if (unterminatedHeader)
        {
            schedule.Warnings.Add("Row 1: unterminated quoted CSV header; ignored.");
        }

        // Rows are counted as CSV records: a quoted field may span several lines.
        int rowNumber = 1;
        List<string>? parts;
        while ((parts = records.Read(out bool blank, out bool unterminated)) != null)
        {
            rowNumber++;
            if (unterminated)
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
            if (parts.Count > 10 && !string.IsNullOrWhiteSpace(parts[10]))
            {
                if (TryParsePercent(parts[10], out double progress))
                {
                    task.Progress = progress;
                }
                else
                {
                    schedule.Warnings.Add($"Row {rowNumber} ('{id}'): progress '{parts[10]}' is invalid; ignored.");
                }
            }

            schedule.Tasks.Add(task);
        }

        return schedule;
    }

    // Write stores progress as a whole percent ("50 %"); a bare number is read as a percent as well.
    private static bool TryParsePercent(string text, out double fraction)
    {
        fraction = 0;
        string number = text.Trim();
        if (number.EndsWith('%')) number = number[..^1].TrimEnd();
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double percent) ||
            !double.IsFinite(percent))
        {
            return false;
        }
        fraction = Math.Clamp(percent / 100.0, 0.0, 1.0);
        return true;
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
    /// commas, doubled quotes and line breaks; an unquoted field is trimmed. If a quote is still open at EOF, the
    /// first physical line is returned with a warning and subsequent lines are read again as separate records.
    /// </summary>
    private sealed class CsvRecordReader(TextReader reader)
    {
        private int _peeked = -2;
        private string? _pendingInput;
        private int _pendingPosition;

        /// <summary>Reads the next record, or null at the end of the input.</summary>
        public List<string>? Read(out bool blank, out bool unterminated)
        {
            blank = true;
            unterminated = false;
            int c = Next();
            if (c < 0) return null;

            var fields = new List<string>();
            var sb = new StringBuilder();
            bool inQuotes = false;
            bool quoted = false;
            List<string>? firstLine = null;
            StringBuilder? continuation = null;
            for (; c >= 0; c = Next())
            {
                char ch = (char)c;
                continuation?.Append(ch);
                if (inQuotes)
                {
                    if (ch != '"')
                    {
                        sb.Append(ch);
                        if (continuation is null && (ch is '\r' or '\n'))
                        {
                            firstLine = [.. fields, sb.ToString(0, sb.Length - 1)];
                            if (ch == '\r' && Peek() == '\n') sb.Append((char)Next());
                            continuation = new StringBuilder();
                        }
                    }
                    else if (Peek() == '"')
                    {
                        sb.Append('"');
                        continuation?.Append('"');
                        Next();
                    }
                    else
                    {
                        inQuotes = false;
                    }
                    continue;
                }

                if (ch is '\r' or '\n')
                {
                    if (ch == '\r' && Peek() == '\n') Next();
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

            if (inQuotes)
            {
                unterminated = true;
                if (firstLine is not null && continuation is not null)
                {
                    // Only retry once we know the quote never closed. Valid multiline fields
                    // can contain text that looks like a separate record.
                    _pendingInput = continuation.ToString();
                    _pendingPosition = 0;
                    return firstLine;
                }
            }

            fields.Add(Field(sb, quoted));
            return fields;
        }

        private static string Field(StringBuilder sb, bool quoted) => quoted ? sb.ToString() : sb.ToString().Trim();

        private int Next()
        {
            if (_peeked == -2) return ReadCharacter();
            int c = _peeked;
            _peeked = -2;
            return c;
        }

        private int Peek()
        {
            if (_peeked == -2) _peeked = ReadCharacter();
            return _peeked;
        }

        private int ReadCharacter()
        {
            if (_pendingInput is not null)
            {
                if (_pendingPosition < _pendingInput.Length) return _pendingInput[_pendingPosition++];
                _pendingInput = null;
            }
            return reader.Read();
        }
    }
}
