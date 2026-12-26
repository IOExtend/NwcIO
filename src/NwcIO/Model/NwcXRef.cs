namespace NwcIO.Model;

/// <summary>
/// Represents an external cross-reference (XRef) to an external file
/// (e.g., texture, CAD file, link model) referenced by a Navisworks document.
/// </summary>
public sealed record NwcXRef(string OriginalPath, string RemappedPath)
{
    /// <summary>
    /// Gets the most specific available path (remapped path if present, otherwise original path).
    /// </summary>
    public string EffectivePath => !string.IsNullOrEmpty(RemappedPath) ? RemappedPath : OriginalPath;

    /// <summary>
    /// Checks whether the referenced file exists on disk, optionally relative to a base directory.
    /// </summary>
    public bool Exists(string? baseDirectory = null) => TryResolve(baseDirectory, out _);

    /// <summary>
    /// Resolves the reference to an existing file. Relative paths are resolved against
    /// <paramref name="baseDirectory"/> when provided, otherwise against the process working
    /// directory. An absolute stored path is tried first,
    /// and when it is missing the trailing path segments are matched under the base
    /// directory, longest suffix first, so a reference to <c>&lt;old-root&gt;/Arch/A.nwc</c>
    /// resolves to <c>&lt;base&gt;/Arch/A.nwc</c> before <c>&lt;base&gt;/A.nwc</c>.
    /// </summary>
    /// <param name="baseDirectory">Directory to resolve against, typically the directory of the referencing file.</param>
    /// <param name="resolvedPath">The first existing candidate, in the order described above.</param>
    /// <returns>True when an existing file was found.</returns>
    public bool TryResolve(string? baseDirectory, out string resolvedPath)
    {
        foreach (string candidate in CandidatePaths(baseDirectory))
        {
            if (File.Exists(candidate))
            {
                resolvedPath = candidate;
                return true;
            }
        }

        resolvedPath = "";
        return false;
    }

    /// <summary>
    /// The places <see cref="TryResolve"/> looks, in order. A stored path may use either separator whatever the
    /// platform, since Navisworks writes Windows paths; the recorded paths themselves are not changed.
    /// </summary>
    internal IEnumerable<string> CandidatePaths(string? baseDirectory)
    {
        string path = Path.DirectorySeparatorChar == '\\' ? EffectivePath : EffectivePath.Replace('\\', '/');
        bool hasBase = !string.IsNullOrEmpty(baseDirectory);
        if (!hasBase || Path.IsPathRooted(path))
        {
            yield return path;
        }

        if (!hasBase)
        {
            yield break;
        }

        // Skip drive roots ("C:") so they are never joined onto the base directory.
        var segments = path.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        int first = segments.Length > 1 && segments[0].EndsWith(':') ? 1 : 0;

        // Longest suffix first (start ascends); the last iteration is the bare file name.
        for (int start = first; start < segments.Length; start++)
        {
            yield return Path.Combine(baseDirectory!, string.Join(Path.DirectorySeparatorChar, segments[start..]));
        }
    }
}

/// <summary>
/// Table of external references embedded in the Navisworks file container.
/// </summary>
public sealed record NwcXRefTable(
    string Type,
    int Version,
    string SavedFilename,
    IReadOnlyList<NwcXRef> References);
