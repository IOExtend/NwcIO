namespace NwcIO.Model;

/// <summary>
/// Source-file metadata parsed from the partition-0 header stream:
/// the originating document, its timestamp, and the loader plugin that produced the cache.
/// </summary>
public sealed class NwcFileInfo
{
    /// <summary>Path of the source document the cache was exported from (e.g. an .rvt file).</summary>
    public string? SourcePath { get; set; }

    internal string? GetRootName(string? fallbackRootName) =>
        GetPortablePathStem(SourcePath) ?? (string.IsNullOrEmpty(fallbackRootName) ? null : fallbackRootName);

    internal static string? GetPortablePathStem(string? value)
    {
        // Embedded paths can use either separator, regardless of the reader's operating system.
        ReadOnlySpan<char> path = value;
        var name = Path.GetFileNameWithoutExtension(path[(path.LastIndexOfAny('/', '\\') + 1)..]);
        return name.IsEmpty ? null : name.ToString();
    }

    /// <summary>Whether the header held the whole source record (path, marker and time), so the source it names was
    /// read in full rather than from a header that stops inside it.</summary>
    internal bool SourceRecordComplete { get; set; }

    /// <summary>Timestamp stored in the file (Unix seconds, interpreted as UTC).</summary>
    public DateTime? SourceTimestampUtc { get; set; }

    /// <summary>Size of the source document in bytes, if recorded in the header stream.</summary>
    public long? SourceByteSize { get; set; }

    /// <summary>Loader plugin identifier, e.g. "LcNwcLoaderPlugin:lcldrevit".</summary>
    public string? LoaderPlugin { get; set; }

    /// <summary>Export options recorded by the writer (structure under reverse engineering;
    /// provided as an ordered string list for now).</summary>
    public IReadOnlyList<string> Options { get; set; } = [];

    /// <summary>Internal format version declared in the section header (e.g. 448 for Navisworks 2016–2025); null when undeclared.</summary>
    public int? FormatVersion { get; set; }

    /// <summary>Text character encoding declared by the section header ("C" or "utf8"); null when undeclared.</summary>
    public string? Encoding { get; set; }

    /// <summary>Chunk layout marker declared by the section header ("lichunk-008", "lizlib"); null when undeclared.</summary>
    public string? ChunkMarker { get; set; }

    /// <summary>
    /// Length unit of coordinates and raw length values, from the root partition or NwcIO writer header.
    /// Without a declaration the reader uses metres for linked writer caches, feet for the Revit loader/exporter
    /// and <see cref="NwcLengthUnit.Unknown"/> otherwise. Override with <see cref="NwcReaderOptions.LengthUnit"/>.
    /// </summary>
    public NwcLengthUnit LengthUnit { get; set; } = NwcLengthUnit.Unknown;
}
