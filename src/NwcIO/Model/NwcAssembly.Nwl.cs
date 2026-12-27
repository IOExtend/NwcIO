using NwcIO.Internal;
using System.Text;

namespace NwcIO.Model;

public sealed partial class NwcAssembly
{
    /// <summary>
    /// Opens a Navisworks list file (.nwl): one model file name per line, absolute or relative to the list.
    /// </summary>
    /// <remarks>
    /// Lines may end with LF, CRLF or CR; blank lines are ignored and <c>%NAME%</c> environment variables are expanded.
    /// Each entry is read only at the path it states, absolute or relative to the list; unlike an NWF link, it is not
    /// looked for at shorter suffixes of that path. A line that names a native file (.rvt, .dwg, ...) is read through
    /// its Navisworks cache beside it, the file with the same name and the .nwc extension, checked as in
    /// <see cref="OpenNwf(string, NwcReaderOptions?)"/>. A list cannot name another .nwf or .nwl; such lines, whether
    /// or not the file exists, and other files that are not models are reported in <see cref="SkippedXRefs"/>, and
    /// missing files in <see cref="UnresolvedXRefs"/>, each with a <c>NwfSkippedXref</c> or <c>NwfUnresolvedXref</c> warning.
    /// The file is read as UTF-8 unless it starts with a byte order mark.
    /// </remarks>
    /// <exception cref="FileNotFoundException">The list does not exist, or none of its lines loads a model.</exception>
    /// <exception cref="InvalidDataException">A listed model is not an LcUStream container.</exception>
    public static NwcAssembly OpenNwl(string nwlPath, NwcReaderOptions? options = null)
        => OpenNwl(nwlPath, options, null, default);

    /// <summary>Opens a .nwl list with cancellation and progress for each listed model.</summary>
    public static NwcAssembly OpenNwl(
        string nwlPath,
        NwcReaderOptions? options,
        IProgress<NwcProgress>? progress,
        CancellationToken cancellationToken)
        => OpenNwlCore(nwlPath, options, progress, asynchronous: false, cancellationToken).GetSynchronousResult();

    /// <summary>Opens a .nwl list and its models using asynchronous file reads.</summary>
    public static Task<NwcAssembly> OpenNwlAsync(
        string nwlPath,
        NwcReaderOptions? options = null,
        IProgress<NwcProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => OpenNwlCore(nwlPath, options, progress, asynchronous: true, cancellationToken).AsTask();

    private static async ValueTask<NwcAssembly> OpenNwlCore(
        string nwlPath,
        NwcReaderOptions? options,
        IProgress<NwcProgress>? progress,
        bool asynchronous,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nwlPath);
        if (asynchronous) cancellationToken.ThrowIfCancellationRequested();

        // One absolute path for the list, taken first, so the list that is read and the folder its entries are found in
        // stay the same even if the working directory changes while it is read
        string listPath = Path.GetFullPath(nwlPath);
        if (!File.Exists(listPath))
        {
            throw new FileNotFoundException($"NWL file not found: {nwlPath}", nwlPath);
        }

        string text = asynchronous
            ? await File.ReadAllTextAsync(listPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false)
            : File.ReadAllText(listPath, Encoding.UTF8);
        var references = ParseNwl(text);

        var baseDir = Path.GetDirectoryName(listPath) ?? ".";
        var loadedDocs = new List<NwcDocument>();
        progress?.Report(new NwcProgress("load-models", 0, references.Count));
        var loaded = await LoadReferences(references, baseDir, loadedDocs, options, progress, 0, references.Count, asynchronous, cancellationToken,
            statedPathsOnly: true).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (loadedDocs.Count == 0)
        {
            // Say why each entry did not load, so a list whose only model was kept out by its cache explains itself
            var reasons = loaded.Describe("NWL entry").Take(MaxReasonsInError).ToList();
            string detail = reasons.Count == 0 ? "" : " " + string.Join(" ", reasons);
            throw new FileNotFoundException($"No .nwc or .nwd models listed in '{nwlPath}' could be loaded.{detail}", nwlPath);
        }

        var assembly = Create(Path.GetFileNameWithoutExtension(nwlPath), loadedDocs);
        loaded.ApplyTo(assembly, "NWL entry");
        return assembly;
    }

    private const int MaxReasonsInError = 10;

    /// <summary>The entries of a .nwl list: one per line that is not blank, trimmed, as written. Environment variables in
    /// an entry are expanded only to look it up, so a warning or diagnostic names the entry as the list does and never
    /// carries a variable's value.</summary>
    internal static List<NwcXRef> ParseNwl(string text)
    {
        var references = new List<NwcXRef>();
        using var reader = new StringReader(text);
        // ReadLine ends a line at LF, CRLF or a bare CR
        while (reader.ReadLine() is { } raw)
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            // Kept as the list writes it, backslashes included, so reports name the entry so on every platform; the
            // lookup reads a backslash as a separator off Windows
            references.Add(new NwcXRef(line, ""));
        }

        return references;
    }
}
