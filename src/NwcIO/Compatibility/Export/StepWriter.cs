using System.Globalization;
using System.Text;

namespace NwcIO.Internal.Export;

/// <summary>
/// Streaming IFC STEP physical file writer (ISO 10303-21). The header is written on construction and each
/// entity is written as it is added, so memory does not grow with the model.
/// </summary>
internal sealed class StepWriter
{
    private readonly TextWriter _writer;
    private int _nextId = 1;

    public StepWriter(
        TextWriter writer,
        string fileName,
        string schema = "IFC2X3",
        string description = "ViewDefinition [CoordinationView_V2.0]",
        string application = "NwcIO",
        string organization = "NwcIO",
        string author = "")
    {
        _writer = writer;
        var now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

        _writer.WriteLine("ISO-10303-21;");
        _writer.WriteLine("HEADER;");
        _writer.WriteLine($"FILE_DESCRIPTION(('{Escape(description)}'),'2;1');");
        _writer.WriteLine($"FILE_NAME('{Escape(fileName)}','{now}',('{Escape(author)}'),('{Escape(organization)}'),'{Escape(application)}','NwcIO','');");
        _writer.WriteLine($"FILE_SCHEMA(('{Escape(schema)}'));");
        _writer.WriteLine("ENDSEC;");
        _writer.WriteLine("DATA;");
    }

    public int NextId() => _nextId++;

    /// <summary>Adds an entity and writes it to the output.</summary>
    public int Add(string type, string args)
    {
        int id = _nextId++;
        _writer.Write('#');
        _writer.Write(id);
        _writer.Write('=');
        _writer.Write(type);
        _writer.Write('(');
        _writer.Write(args);
        _writer.WriteLine(");");
        return id;
    }

    /// <summary>Writes the file trailer; no entities can be added afterwards.</summary>
    public void Complete()
    {
        _writer.WriteLine("ENDSEC;");
        _writer.WriteLine("END-ISO-10303-21;");
        _writer.Flush();
    }

    public static string Ref(int id) => $"#{id}";

    public static string Str(string? s) => s is null ? "$" : $"'{Escape(s)}'";

    public static string Enum(string v) => $".{v}.";

    public static string List(params string[] items) => $"({string.Join(",", items)})";

    public static string List(IEnumerable<string> items) => $"({string.Join(",", items)})";

    public static string Real(double v)
    {
        string text = v.ToString("0.######", CultureInfo.InvariantCulture);
        return text.Contains('.') ? text : text + ".";
    }

    public static string RealExact(double v)
    {
        string text = v.ToString("G15", CultureInfo.InvariantCulture);
        if (!text.Contains('.') && !text.Contains('E') && !text.Contains('e'))
        {
            text += ".";
        }
        return text;
    }

    /// <summary>
    /// Escapes string according to ISO 10303-21 STEP rules:
    /// - Characters from U+0080 to U+00FF and control characters encoded as \X\HH
    /// - Other characters of the Basic Multilingual Plane (e.g. Cyrillic) encoded as \X2\HHHH...\X0\
    /// - Characters beyond it (a UTF-16 surrogate pair) encoded as \X4\HHHHHHHH...\X0\, because \X2\ holds
    ///   16-bit characters only; an unpaired surrogate stays a 16-bit code
    /// - Single quotes escaped as ''
    /// - Backslashes escaped as \\
    /// </summary>
    public static string Escape(string s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(s.Length * 2);
        // The open \X2\ or \X4\ run, or null.
        string? run = null;

        void Open(string directive)
        {
            if (run == directive) return;
            if (run != null) sb.Append("\\X0\\");
            sb.Append(directive);
            run = directive;
        }

        void Close()
        {
            if (run == null) return;
            sb.Append("\\X0\\");
            run = null;
        }

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                Open("\\X4\\");
                sb.Append(char.ConvertToUtf32(c, s[++i]).ToString("X8", CultureInfo.InvariantCulture));
            }
            else if (c < 0x100 && (c > 0x7E || c < 0x20))
            {
                Close();
                sb.Append("\\X\\").Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            }
            else if (c > 0x7E || c < 0x20)
            {
                Open("\\X2\\");
                sb.Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            }
            else
            {
                Close();
                if (c == '\\') sb.Append("\\\\");
                else if (c == '\'') sb.Append("''");
                else sb.Append(c);
            }
        }

        Close();
        return sb.ToString();
    }
}
