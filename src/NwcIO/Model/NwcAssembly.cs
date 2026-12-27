using NwcIO.Internal;
using NwcIO.Internal.IO;
using NwcIO.Internal.Json;

namespace NwcIO.Model;

/// <summary>
/// A federated multi-model BIM assembly combining multiple Navisworks documents
/// (.nwc, .nwd, or .nwf external references) in a unified coordinate system.
/// </summary>
public sealed partial class NwcAssembly
{
    private readonly Dictionary<NwcMesh, int> _meshModelIndexes;

    public string Name { get; }
    public IReadOnlyList<NwcDocument> Models { get; }

    /// <summary>True when the contributing models report different length units; the assembly does not rescale them.</summary>
    public bool HasMixedLengthUnits =>
        Models.Select(model => model.LengthUnit)
            .Where(unit => unit != NwcLengthUnit.Unknown)
            .Distinct()
            .Skip(1)
            .Any();

    internal NwcLengthUnit CommonLengthUnit => HasMixedLengthUnits
        ? NwcLengthUnit.Unknown
        : Models.Select(model => model.LengthUnit).FirstOrDefault(unit => unit.GetMetresPerUnit().HasValue);

    /// <summary>
    /// Synthetic assembly root. Its id is negative so it cannot collide with the
    /// document roots (id 0); node ids are otherwise unique only within a document.
    /// </summary>
    public NwcNode RootNode { get; }
    public IReadOnlyList<NwcMesh> AllMeshes { get; }
    public IReadOnlyList<NwcMaterial> AllMaterials { get; }
    public BoundingBox3d BoundingBox { get; }

    /// <summary>Saved viewpoints aggregated from contributing models or generated for the assembly.</summary>
    public IReadOnlyList<NwcSavedViewpoint> SavedViewpoints { get; }

    /// <summary>Gets the primary/default viewpoint of the federated assembly.</summary>
    public NwcSavedViewpoint? DefaultViewpoint =>
        SavedViewpoints.Count > 0 ? SavedViewpoints[0] : (!BoundingBox.IsEmpty ? NwcSavedViewpoint.CreateDefault(BoundingBox, $"{Name} Overview") : null);

    /// <summary>4D TimeLiner construction simulation schedule.</summary>
    public TimeLiner.NwcTimeLinerSchedule? TimeLiner { get; set; }

    /// <summary>Selection Sets and Search Sets defined in the federated assembly.</summary>
    public List<Sets.NwcSetItem> SelectionSets { get; } = [];

    /// <summary>Diagnostics from contributing models plus assembly-level issues such as unresolved references.</summary>
    public IReadOnlyList<NwcDiagnostic> Diagnostics { get; internal set; } = [];

    /// <summary>
    /// XRef entries of the opened federation that could not be resolved to an existing file,
    /// so the corresponding component model is missing from <see cref="Models"/>.
    /// Populated by <see cref="OpenNwf"/>; empty for assemblies built otherwise.
    /// </summary>
    public IReadOnlyList<NwcXRef> UnresolvedXRefs { get; internal set; } = [];

    /// <summary>
    /// XRef entries that resolved to an existing file which this loader does not append
    /// (anything other than .nwc/.nwd, including nested .nwf files). A link to a native file
    /// (.rvt, .dwg, ...) is read through the Navisworks cache with the same name and the .nwc
    /// extension when one exists, and lands here without one or when the cache records another
    /// source file. Populated by
    /// <see cref="OpenNwf"/>; empty for assemblies built otherwise.
    /// </summary>
    public IReadOnlyList<NwcXRef> SkippedXRefs { get; internal set; } = [];

    /// <summary>
    /// The references in <see cref="SkippedXRefs"/> whose cache warning in <see cref="Diagnostics"/>
    /// (<c>NwfCacheMissing</c>, <c>NwfCacheUnreadable</c> or <c>NwfCacheSourceMismatch</c>) says why they were left out,
    /// so a caller that lists both can tell them apart without reading the warnings' text. Empty for an assembly that
    /// reads no native file through its cache.
    /// </summary>
    public IReadOnlySet<NwcXRef> CacheExplainedXRefs { get; internal set; } = new HashSet<NwcXRef>();

    private NwcAssembly(
        string name,
        IReadOnlyList<NwcDocument> models,
        NwcNode rootNode,
        IReadOnlyList<NwcMesh> allMeshes,
        IReadOnlyList<NwcMaterial> allMaterials,
        BoundingBox3d boundingBox,
        IReadOnlyList<NwcSavedViewpoint> savedViewpoints,
        Dictionary<NwcMesh, int> meshModelIndexes)
    {
        Name = name;
        Models = models;
        RootNode = rootNode;
        AllMeshes = allMeshes;
        AllMaterials = allMaterials;
        BoundingBox = boundingBox;
        SavedViewpoints = savedViewpoints;
        _meshModelIndexes = meshModelIndexes;
    }

    /// <summary>
    /// Returns the zero-based index of the source model that owns <paramref name="mesh"/>,
    /// or -1 when the mesh does not belong to this assembly.
    /// </summary>
    public int GetModelIndex(NwcMesh mesh)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        return _meshModelIndexes.TryGetValue(mesh, out int index) ? index : -1;
    }

    /// <summary>
    /// Returns the source model that owns <paramref name="mesh"/>, or null when the
    /// mesh does not belong to this assembly.
    /// </summary>
    public NwcDocument? GetModelOf(NwcMesh mesh)
    {
        int index = GetModelIndex(mesh);
        return index >= 0 && index < Models.Count ? Models[index] : null;
    }

    /// <summary>
    /// Creates a federated assembly from an arbitrary collection of opened Navisworks documents.
    /// </summary>
    public static NwcAssembly Create(string name, params NwcDocument[] models) =>
        Create(name, (IEnumerable<NwcDocument>)models);

    /// <summary>
    /// Creates a federated assembly from an arbitrary collection of opened Navisworks documents.
    /// </summary>
    public static NwcAssembly Create(string name, IEnumerable<NwcDocument> models)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(models);

        var modelList = models.ToList();
        var allMeshes = new List<NwcMesh>();
        var meshModelIndexes = new Dictionary<NwcMesh, int>();
        // Dedupe by reference, NOT by name: disciplines routinely define their own
        // material with a shared name (Concrete, Steel) and different colours, and a
        // by-name map would silently drop the later ones from AllMaterials.
        var matSet = new HashSet<NwcMaterial>();

        var rootChildren = new List<NwcNode>();
        var totalBox = BoundingBox3d.Empty;

        for (int m = 0; m < modelList.Count; m++)
        {
            var doc = modelList[m];
            foreach (var mesh in doc.Meshes)
            {
                allMeshes.Add(mesh);
                meshModelIndexes[mesh] = m;
            }

            foreach (var mat in doc.Materials)
            {
                matSet.Add(mat);
            }

            foreach (var mesh in doc.Meshes)
            {
                totalBox = totalBox.Union(mesh.GetWorldBoundingBox());
            }

            if (doc.RootNode is not null)
            {
                rootChildren.Add(doc.RootNode);
            }
            else
            {
                string docName = doc.FileInfo.GetRootName(Path.GetFileNameWithoutExtension(doc.GetLoadedPath())) ?? $"Model_{m + 1}";
                var fallbackNode = new NwcNode
                {
                    Id = -(m + 2),
                    Name = docName,
                    Class = "LcOpModelFile",
                };
                fallbackNode.Properties.AddRange(doc.PropertyRecords);
                rootChildren.Add(fallbackNode);
            }
        }

        var allViewpoints = new List<NwcSavedViewpoint>();
        foreach (var doc in modelList)
        {
            allViewpoints.AddRange(doc.SavedViewpoints);
        }

        if (allViewpoints.Count == 0 && !totalBox.IsEmpty)
        {
            allViewpoints.Add(NwcSavedViewpoint.CreateDefault(totalBox, $"{name} Overview"));
            allViewpoints.Add(NwcSavedViewpoint.CreateTop(totalBox, $"{name} Top View"));
        }

        var rootNode = new NwcNode
        {
            Id = -1,
            Name = name,
            Class = "LcOpModelAssembly",
        };
        rootNode.Children.AddRange(rootChildren);

        var assembly = new NwcAssembly(name, modelList, rootNode, allMeshes, [.. matSet], totalBox, allViewpoints, meshModelIndexes);
        var diagnostics = modelList.SelectMany(m => m.Diagnostics).ToList();
        if (assembly.HasMixedLengthUnits)
        {
            diagnostics.Add(new NwcDiagnostic(NwcDiagnosticSeverity.Warning, "MixedLengthUnits",
                "The assembly contains models with different length units. Their original coordinates were retained."));
        }
        assembly.Diagnostics = diagnostics;
        return assembly;
    }

    /// <summary>
    /// Discovers and loads all .nwc models in a folder into a single federated assembly.
    /// </summary>
    /// <exception cref="InvalidDataException">A file is not an LcUStream container, or its DbCache directory names model segments that break the format.</exception>
    public static NwcAssembly LoadFromDirectory(
        string directoryPath,
        string searchPattern = "*.nwc",
        NwcReaderOptions? options = null) =>
        LoadFromDirectory(directoryPath, [searchPattern], recursive: false, options);

    /// <summary>
    /// Discovers and loads files matching any of <paramref name="searchPatterns"/> into a
    /// single federated assembly, optionally recursing into subfolders. Files are opened
    /// in a deterministic case-insensitive path order.
    /// </summary>
    public static NwcAssembly LoadFromDirectory(
        string directoryPath,
        IReadOnlyList<string> searchPatterns,
        bool recursive = false,
        NwcReaderOptions? options = null)
        => LoadFromDirectory(directoryPath, searchPatterns, recursive, options, null, default);

    /// <summary>
    /// Loads a folder of models with cancellation and per-model progress.
    /// </summary>
    public static NwcAssembly LoadFromDirectory(
        string directoryPath,
        string searchPattern,
        NwcReaderOptions? options,
        IProgress<NwcProgress>? progress,
        CancellationToken cancellationToken)
        => LoadFromDirectory(directoryPath, [searchPattern], recursive: false, options, progress, cancellationToken);

    /// <summary>
    /// Loads files matching any of <paramref name="searchPatterns"/> with cancellation and per-model progress.
    /// </summary>
    public static NwcAssembly LoadFromDirectory(
        string directoryPath,
        IReadOnlyList<string> searchPatterns,
        bool recursive,
        NwcReaderOptions? options,
        IProgress<NwcProgress>? progress,
        CancellationToken cancellationToken)
        => LoadFromDirectoryCore(directoryPath, searchPatterns, recursive, options, progress, asynchronous: false, cancellationToken)
            .GetSynchronousResult();

    private static async ValueTask<NwcAssembly> LoadFromDirectoryCore(
        string directoryPath,
        IReadOnlyList<string> searchPatterns,
        bool recursive,
        NwcReaderOptions? options,
        IProgress<NwcProgress>? progress,
        bool asynchronous,
        CancellationToken cancellationToken)
    {
        if (asynchronous) cancellationToken.ThrowIfCancellationRequested();

        ArgumentNullException.ThrowIfNull(searchPatterns);
        if (!Directory.Exists(directoryPath))
        {
            throw new DirectoryNotFoundException($"Directory not found: {directoryPath}");
        }
        if (searchPatterns.Count == 0)
        {
            throw new ArgumentException("At least one search pattern is required.", nameof(searchPatterns));
        }

        var searchOption = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var files = searchPatterns
            .SelectMany(pattern => Directory.GetFiles(directoryPath, pattern, searchOption))
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f, StringComparer.Ordinal)
            .ToArray();
        if (files.Length == 0)
        {
            throw new FileNotFoundException(
                $"No files matching '{string.Join(";", searchPatterns)}' found in {directoryPath}");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var docs = new List<NwcDocument>(files.Length);
        for (int i = 0; i < files.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            docs.Add(await OpenModel(files[i], options, asynchronous, cancellationToken).ConfigureAwait(false));
            progress?.Report(new NwcProgress("load-models", i + 1, files.Length));
        }

        string assemblyName = Path.GetFileName(directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        cancellationToken.ThrowIfCancellationRequested();
        var assembly = Create(assemblyName, docs);
        cancellationToken.ThrowIfCancellationRequested();
        return assembly;
    }

    /// <summary>
    /// Opens a Navisworks File (.nwf) assembly, automatically discovering and loading its external references.
    /// </summary>
    /// <exception cref="InvalidDataException">A file is not an LcUStream container, or its DbCache directory names model segments that break the format.</exception>
    public static NwcAssembly OpenNwf(string nwfPath, NwcReaderOptions? options = null)
        => OpenNwf(nwfPath, options, null, default);

    /// <summary>
    /// Opens a .nwf assembly with cancellation and progress for each loaded model.
    /// </summary>
    public static NwcAssembly OpenNwf(
        string nwfPath,
        NwcReaderOptions? options,
        IProgress<NwcProgress>? progress,
        CancellationToken cancellationToken)
        => OpenNwfCore(nwfPath, options, progress, asynchronous: false, cancellationToken).GetSynchronousResult();

    private static async ValueTask<NwcAssembly> OpenNwfCore(
        string nwfPath,
        NwcReaderOptions? options,
        IProgress<NwcProgress>? progress,
        bool asynchronous,
        CancellationToken cancellationToken)
    {
        if (asynchronous) cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(nwfPath))
        {
            throw new FileNotFoundException($"NWF file not found: {nwfPath}", nwfPath);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var primaryDoc = await OpenModel(nwfPath, options, asynchronous, cancellationToken).ConfigureAwait(false);
        var baseDir = Path.GetDirectoryName(Path.GetFullPath(nwfPath)) ?? ".";

        var loadedDocs = new List<NwcDocument> { primaryDoc };
        var references = primaryDoc.XRefs?.References ?? [];
        int total = 1 + references.Count;
        progress?.Report(new NwcProgress("load-models", 1, total));
        var loaded = await LoadReferences(references, baseDir, loadedDocs, options, progress, 1, total, asynchronous, cancellationToken)
            .ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        string assemblyName = Path.GetFileNameWithoutExtension(nwfPath);
        var assembly = Create(assemblyName, loadedDocs);
        loaded.ApplyTo(assembly, "NWF reference");
        cancellationToken.ThrowIfCancellationRequested();
        return assembly;
    }

    /// <summary>The references of a federation that did not load as a model, and the caches read in place of newer native files.</summary>
    private sealed record LoadedReferences(
        List<NwcXRef> Unresolved,
        List<NwcXRef> Skipped,
        List<(NwcXRef XRef, string Cache, string Source)> StaleCaches,
        List<(NwcXRef XRef, string Cache, string Source)> MismatchedCaches,
        List<(NwcXRef XRef, string Cache, string Reason)> UnreadableCaches,
        List<(NwcXRef XRef, string Cache)> MissingCaches)
    {
        public void ApplyTo(NwcAssembly assembly, string kind)
        {
            assembly.UnresolvedXRefs = Unresolved;
            assembly.SkippedXRefs = Skipped;
            // A cache warning may name a link that a later place still resolved, loaded or left unresolved; only a skipped
            // reference counts as explained.
            var explained = MissingCaches.Select(x => x.XRef).Concat(UnreadableCaches.Select(x => x.XRef))
                .Concat(MismatchedCaches.Select(x => x.XRef)).ToHashSet();
            explained.IntersectWith(Skipped);
            assembly.CacheExplainedXRefs = explained;
            var added = Diagnostics(kind).ToList();
            if (added.Count == 0) return;
            assembly.Diagnostics = [.. assembly.Diagnostics, .. added];
        }

        /// <summary>One sentence for each reference that did not load as it should, a skipped reference whose cache
        /// already says why left out.</summary>
        public IEnumerable<string> Describe(string kind)
        {
            // The endings of the generic lines for entries whose cache says why, looked up once per quote of a line
            var explained = MismatchedCaches.Select(m => m.XRef).Concat(MissingCaches.Select(m => m.XRef))
                .Concat(UnreadableCaches.Select(m => m.XRef)).Select(x => $"'{x.EffectivePath}'.").ToHashSet(StringComparer.Ordinal);
            bool Explained(string message)
            {
                for (int quote = message.IndexOf('\''); quote >= 0; quote = message.IndexOf('\'', quote + 1))
                {
                    if (explained.Contains(message[quote..])) return true;
                }

                return false;
            }

            return Diagnostics(kind).Where(d => d.Code != "NwfSkippedXref" || !Explained(d.Message)).Select(d => d.Message);
        }

        private IEnumerable<NwcDiagnostic> Diagnostics(string kind) =>
            MissingCaches.Select(x => new NwcDiagnostic(
                NwcDiagnosticSeverity.Warning,
                "NwfCacheMissing",
                $"{kind} '{x.XRef.EffectivePath}' was not read from '{x.Cache}', which does not exist beside the native file."))
            .Concat(UnreadableCaches.Select(x => new NwcDiagnostic(
                NwcDiagnosticSeverity.Warning,
                "NwfCacheUnreadable",
                $"{kind} '{x.XRef.EffectivePath}' was not read from '{x.Cache}': {x.Reason}")))
            .Concat(MismatchedCaches.Select(x => new NwcDiagnostic(
                NwcDiagnosticSeverity.Warning,
                "NwfCacheSourceMismatch",
                x.Source.Length == 0
                    ? $"{kind} '{x.XRef.EffectivePath}' was not read from '{x.Cache}', which was made from another file."
                    : $"{kind} '{x.XRef.EffectivePath}' was not read from '{x.Cache}', which was made from '{x.Source}'.")))
            .Concat(StaleCaches.Select(x => new NwcDiagnostic(
                NwcDiagnosticSeverity.Warning,
                "NwfCacheOlderThanSource",
                $"{kind} '{x.XRef.EffectivePath}' was read from '{x.Cache}', which is older than '{x.Source}'.")))
            .Concat(Unresolved.Select(x => new NwcDiagnostic(
                NwcDiagnosticSeverity.Warning,
                "NwfUnresolvedXref",
                $"Unresolved {kind}: '{x.EffectivePath}'.")))
            .Concat(Skipped.Select(x => new NwcDiagnostic(
                NwcDiagnosticSeverity.Warning,
                "NwfSkippedXref",
                $"Skipped unsupported {kind}: '{x.EffectivePath}'.")));
    }

    /// <summary>Loads each reference once, through the Navisworks cache of a native file where needed, reporting
    /// progress from <paramref name="processed"/> + 1 up to <paramref name="total"/>.</summary>
    private static async ValueTask<LoadedReferences> LoadReferences(
        IReadOnlyList<NwcXRef> references,
        string baseDir,
        List<NwcDocument> loadedDocs,
        NwcReaderOptions? options,
        IProgress<NwcProgress>? progress,
        int processed,
        int total,
        bool asynchronous,
        CancellationToken cancellationToken,
        bool statedPathsOnly = false)
    {
        var loader = new ReferenceLoader(loadedDocs, options, asynchronous, cancellationToken) { StatedPathsOnly = statedPathsOnly };
        foreach (var xref in references)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await loader.AddAsync(xref, baseDir).ConfigureAwait(false);

            // Every reference counts, including entries that did not load a model.
            processed++;
            progress?.Report(new NwcProgress("load-models", processed, total));
        }

        return new LoadedReferences(loader.Unresolved, loader.Skipped, loader.StaleCaches, loader.MismatchedCaches, loader.UnreadableCaches, loader.MissingCaches);
    }


    /// <summary>Where a list entry points: a fully qualified path as it stands, and any other path within the folder of
    /// the list. A Windows path that is rooted but not fully qualified is anchored to that folder too, never to the
    /// process's working directory: <c>\\models\\a.nwc</c> to the root of its drive, and <c>C:a.nwc</c> to the folder when
    /// it is on drive C; null for a drive-relative path on another drive, which is reported as unresolved.</summary>
    internal static string? StatedPath(string path, string baseDirectory)
    {
        if (Path.IsPathFullyQualified(path)) return path;
        if (!Path.IsPathRooted(path)) return JoinUnder(baseDirectory, path);

        string baseRoot = Path.GetPathRoot(Path.GetFullPath(baseDirectory)) ?? "";
        string root = Path.GetPathRoot(path) ?? "";
        if (root.Length > 0 && (root[0] == '\\' || root[0] == '/'))
            return JoinUnder(baseRoot, path[root.Length..]);
        // The list's drive, whether its folder is spelled C:\ or \\?\C:\; the entry is still joined to that folder
        bool sameDrive = DriveOf(root) is { } drive && (DriveOf(baseRoot) is { } baseDrive
            ? char.ToUpperInvariant(drive) == char.ToUpperInvariant(baseDrive)
            : NamesVolume(drive, baseRoot));
        return sameDrive ? JoinUnder(baseDirectory, path[root.Length..]) : null;
    }

    /// <summary>A relative path joined to a folder. Under a verbatim or device folder on Windows (<c>\\?\</c>,
    /// <c>\\.\</c>), which the file system takes as spelled, its separators and <c>.</c> and <c>..</c> segments are
    /// resolved first, as they are for an ordinary folder.</summary>
    internal static string JoinUnder(string baseDirectory, string relative)
    {
        if (!OperatingSystem.IsWindows() ||
            (!baseDirectory.StartsWith(@"\\?\", StringComparison.Ordinal) && !baseDirectory.StartsWith(@"\\.\", StringComparison.Ordinal)))
            return Path.Join(baseDirectory, relative);

        string root = (Path.GetPathRoot(baseDirectory) ?? baseDirectory).TrimEnd('\\') + "\\";
        string[] parts = baseDirectory.Length > root.Length
            ? baseDirectory[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries)
            : [];

        // The entry is normalized as an ordinary path is (separators, . and .., trailing dots and spaces), over stand-ins
        // for the folder's own segments, which keep their verbatim spelling; a stand-in is no part of the entry, so no
        // segment of the entry is taken for one of the folder's
        var standIn = new System.Text.StringBuilder("\uE000nwcio");
        while (relative.Contains(standIn.ToString(), StringComparison.Ordinal)) standIn.Append('\uE000');
        string StandIn = standIn.ToString();
        string ordinary = @"C:\" + string.Concat(parts.Select((_, i) => StandIn + i + "\\")) + relative;
        string[] normalized = Path.GetFullPath(ordinary)[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        int kept = 0;
        while (kept < normalized.Length && kept < parts.Length && normalized[kept] == StandIn + kept) kept++;
        return root + string.Join('\\', parts[..kept].Concat(normalized[kept..]));
    }

    /// <summary>Whether a drive names the volume of a list opened through the volume's own name (<c>\\?\Volume{…}\</c>),
    /// as the file system says, without the working directory.</summary>
    private static bool NamesVolume(char drive, string baseRoot)
    {
        if (!baseRoot.StartsWith(@"\\?\", StringComparison.Ordinal) && !baseRoot.StartsWith(@"\\.\", StringComparison.Ordinal)) return false;
        return FileSystemEntry.VolumeName(drive + @":\") is { } volume &&
            string.Equals(volume[4..].TrimEnd('\\'), baseRoot[4..].TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    private static char? DriveOf(string root)
    {
        if (root.Length >= 2 && char.IsAsciiLetter(root[0]) && root[1] == ':') return root[0];
        bool device = root.StartsWith(@"\\?\", StringComparison.Ordinal) || root.StartsWith(@"\\.\", StringComparison.Ordinal);
        return device && root.Length >= 6 && char.IsAsciiLetter(root[4]) && root[5] == ':' ? root[4] : null;
    }

    /// <summary>The key a loaded file is known by: its full path, with a verbatim or device spelling of a drive or share
    /// path (<c>\\?\C:\</c>, <c>\\?\UNC\</c>) read as that path on Windows, so one file stated two ways loads once.</summary>
    internal static string LoadKey(string path)
    {
        string full = Path.GetFullPath(path);
        if (!OperatingSystem.IsWindows() || (!full.StartsWith(@"\\?\", StringComparison.Ordinal) && !full.StartsWith(@"\\.\", StringComparison.Ordinal)))
            return full;
        string rest = full[4..];
        // Only where the ordinary spelling names the same entry: a verbatim path keeps a trailing dot or space that the
        // ordinary one drops, so then it names another file
        string? ordinary = rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + rest[4..]
            : rest.Length >= 2 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' ? rest : null;
        return ordinary is not null && Path.GetFullPath(ordinary) == ordinary ? ordinary : full;
    }

    private static bool IsModelPath(string path)
    {
        string name = ModelName(path);
        return name.EndsWith(".nwc", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".nwd", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The name a file is read by: on Windows, an ordinary path as the system resolves it (without a dot or
    /// space that ends it) and without the <c>:$DATA</c> type of a data stream, so <c>a.nwc.</c>, <c>a.nwc::$DATA</c> and
    /// <c>a.nwc:b.nwc:$DATA</c> read as <c>a.nwc</c> and the stream <c>b.nwc</c>; a verbatim path keeps its spelling.</summary>
    internal static string ModelName(string path)
    {
        if (!OperatingSystem.IsWindows()) return path;
        string name = path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)
            ? path
            : Path.GetFullPath(path);
        if (name.EndsWith(":$DATA", StringComparison.OrdinalIgnoreCase)) name = name[..^6];
        return name.EndsWith(':') ? name[..^1] : name;
    }

    // Native files Navisworks reads and caches as .nwc. A reference with another extension, such as a texture,
    // is never read through a cache.
    private static readonly HashSet<string> NativeSourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".rvt", ".rfa", ".rte", ".dwg", ".dxf", ".dwf", ".dwfx", ".dgn", ".prp", ".prw", ".ifc", ".skp", ".3ds", ".prj",
        ".fbx", ".rvm", ".stp", ".step", ".igs", ".iges", ".ipt", ".iam", ".ipj", ".jt", ".sat", ".sab", ".prt", ".asm",
        ".sldprt", ".sldasm", ".catpart", ".catproduct", ".cgr", ".model", ".session", ".exp", ".3dm", ".stl", ".wrl",
        ".wrz", ".x_t", ".x_b", ".xpr", ".xas", ".neu", ".g", ".dri", ".man", ".zfc", ".zfs", ".vue", ".obj",
    };

    private static bool IsNativeSource(NwcXRef xref) => NativeSourceExtensions.Contains(ExtensionOf(xref.EffectivePath));

    /// <summary>The source file a cache records, when that file was last changed, if the header says, and the time of
    /// the cache file that was read.</summary>
    private readonly record struct RecordedSource(string? Path, DateTime? TimestampUtc, DateTime FileTimeUtc = default, bool Complete = true);

    private enum CacheVerdict { Loaded, Rejected, NotAContainer }

    private const string IncompleteSourceReason = "Its header does not hold a whole record of its source.";

    /// <summary>
    /// Loads the references of a federation, each file once, through the Navisworks cache of a native file where
    /// needed, and collects what did not load.
    /// </summary>
    private sealed class ReferenceLoader(List<NwcDocument> documents, NwcReaderOptions? options, bool asynchronous, CancellationToken cancellationToken)
    {
        private readonly HashSet<string> _loadedPaths = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        // The key each loaded file was first known by, under its identity, so a file stated by another spelling (a
        // volume's name, a short 8.3 name, a link) is the one already loaded, while a path keeps its key when the file
        // at it is replaced
        private readonly Dictionary<(ulong Device, ulong File, string Stream), string> _keysByIdentity = [];

        // The identity and exact spelling each key was loaded under, so a path that matches a loaded key only when case is
        // ignored, but names another file, as in a case-sensitive folder, is held apart
        private readonly Dictionary<string, (string Spelling, (ulong, ulong, string)? Identity)> _loadedAs = new(StringComparer.Ordinal);

        /// <summary>The identity a model is read by: its file, and on Windows the data stream of the file it names, so two
        /// named streams of one file, or a stream and the file's own data, are two models.</summary>
        private static (ulong Device, ulong File, string Stream)? ModelIdentity(string path) =>
            FileSystemEntry.Identity(path) is { } id ? (id.Device, id.File, StreamOf(path)) : null;

        private static string StreamOf(string path)
        {
            if (!OperatingSystem.IsWindows()) return "";
            string name = Path.GetFileName(path);
            int colon = name.IndexOf(':');
            if (colon < 0) return "";
            // The file's own data is its unnamed stream, however it is spelled; stream names ignore case
            string stream = name[(colon + 1)..];
            if (stream.EndsWith(":$DATA", StringComparison.OrdinalIgnoreCase)) stream = stream[..^6];
            return stream.ToUpperInvariant();
        }

        /// <summary>The key a file is held under: the key of a loaded path, the key of the loaded file it is another
        /// name of, or <see cref="LoadKey"/>.</summary>
        private string Key(string path)
        {
            string key = LoadKey(path);
            var id = ModelIdentity(path);
            if (_loadedPaths.Contains(key))
            {
                // The same spelling keeps its key, even when the file at it was replaced; another spelling of a loaded key
                // that is another file is held under a key of its own
                if (!_loadedAs.TryGetValue(key.ToUpperInvariant(), out var loaded) || loaded.Spelling == key ||
                    id is null || loaded.Identity is null || loaded.Identity == id)
                    return key;
                // A file already loaded by another name keeps the key it was loaded under
                if (_keysByIdentity.TryGetValue(id.Value, out string? other)) return other;
                return key + "\0" + id.Value.Device + ":" + id.Value.File + ":" + id.Value.Stream;
            }

            return id is { } known && _keysByIdentity.TryGetValue(known, out string? existing) ? existing : key;
        }

        // Files skipped without being read, each reported once by its path; model loading never consults them
        private readonly HashSet<string> _skippedPaths = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        /// <summary>Marks a file skipped, and whether it was not skipped yet.</summary>
        private bool MarkSkipped(string path) => _skippedPaths.Add(LoadKey(path));

        /// <summary>Marks a file loaded as a model under its key, and whether it was not loaded yet.</summary>
        private bool MarkLoaded(string path, string key)
        {
            if (!_loadedPaths.Add(key)) return false;
            var id = ModelIdentity(path);
            _loadedAs.TryAdd(key.ToUpperInvariant(), (key, id));
            if (id is { } known) _keysByIdentity.TryAdd(known, key);
            return true;
        }
        private readonly Dictionary<string, RecordedSource> _recorded = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        public List<NwcDocument> Documents => documents;

        /// <summary>Read each entry only at the path it states, absolute or relative to the base directory, as a list
        /// file's entries are, rather than also at the shorter suffixes an NWF link of a moved project may need; a list
        /// cannot name another federation, so a .nwf or .nwl entry is skipped without a lookup.</summary>
        public bool StatedPathsOnly { get; init; }

        private IEnumerable<string> Candidates(NwcXRef xref, string baseDirectory)
        {
            if (!StatedPathsOnly) return xref.CandidatePaths(baseDirectory);
            string path = Path.DirectorySeparatorChar == '\\' ? xref.EffectivePath : xref.EffectivePath.Replace('\\', '/');
            return StatedPath(path, baseDirectory) is { } stated ? [stated] : [];
        }
        public List<NwcXRef> Unresolved { get; } = [];
        public List<NwcXRef> Skipped { get; } = [];
        public List<(NwcXRef XRef, string Cache, string Source)> StaleCaches { get; } = [];
        public List<(NwcXRef XRef, string Cache, string Source)> MismatchedCaches { get; } = [];
        public List<(NwcXRef XRef, string Cache, string Reason)> UnreadableCaches { get; } = [];
        public List<(NwcXRef XRef, string Cache)> MissingCaches { get; } = [];

        public async ValueTask AddAsync(NwcXRef stated, string baseDirectory)
        {
            // A list entry is looked up with its environment variables expanded, and reported as the list states it
            NwcXRef xref = StatedPathsOnly ? stated with { OriginalPath = Environment.ExpandEnvironmentVariables(stated.OriginalPath) } : stated;
            // A list entry's one place is its stated path, so where a variable was expanded, a path reported for it, the
            // cache beside it or the file itself, is spelled from the entry as written and never carries the value
            bool expanded = !ReferenceEquals(xref, stated) && xref.OriginalPath != stated.OriginalPath;
            string ShownCache(string cache) => expanded ? CachePath(stated.EffectivePath) : Path.GetFullPath(cache);
            string ShownSource(string candidate) => expanded ? stated.EffectivePath : candidate;
            string ShownReason(string reason, string cache, string candidate) => !expanded ? reason : reason
                .Replace(Path.GetFullPath(cache), ShownCache(cache), StringComparison.Ordinal)
                .Replace(cache, ShownCache(cache), StringComparison.Ordinal)
                .Replace(Path.GetFullPath(candidate), ShownSource(candidate), StringComparison.Ordinal)
                .Replace(candidate, ShownSource(candidate), StringComparison.Ordinal);
            if (StatedPathsOnly && ExtensionOf(xref.EffectivePath).ToLowerInvariant() is ".nwf" or ".nwl")
            {
                Skipped.Add(stated);
                return;
            }

            if (!IsNativeSource(xref))
            {
                string? resolved = Candidates(xref, baseDirectory).FirstOrDefault(File.Exists);
                if (resolved is null)
                {
                    Unresolved.Add(stated);
                }
                else if (!IsModelPath(resolved))
                {
                    if (MarkSkipped(resolved)) Skipped.Add(stated);
                }
                else
                {
                    await LoadOnceAsync(resolved, check: null).ConfigureAwait(false);
                }

                return;
            }

            // The way Navisworks finds a native file's cache: at each place the link may point to, longest path
            // first, an existing native file pins the lookup to the cache in its folder (or is skipped without one);
            // otherwise a cache with its name there is read if it was made from the linked file.
            (string Cache, string Source)? rejected = null;
            var reportedUnreadable = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (string candidate in Candidates(xref, baseDirectory))
            {
                string cache = CachePath(candidate);
                bool native = File.Exists(candidate);
                if (!File.Exists(cache))
                {
                    if (!native) continue;
                    // A native file with no cache beside it is skipped for that reason, not for its extension
                    if (MarkSkipped(candidate))
                    {
                        MissingCaches.Add((stated, ShownCache(cache)));
                        Skipped.Add(stated);
                    }

                    return;
                }

                var (verdict, recorded, reason) = await LoadIfMadeFromAsync(cache, xref).ConfigureAwait(false);
                if (verdict == CacheVerdict.NotAContainer)
                {
                    // Passed over, but not unnoticed: the caller sees which file stood in the way and why, by its full path
                    // and once per cache path for each link, even when two of the places the link may point to name it
                    if (reportedUnreadable.Add(Key(cache))) UnreadableCaches.Add((stated, ShownCache(cache), ShownReason(reason!, cache, candidate)));
                    // A file that is no container at all is no cache: the lookup goes on, unless a native file pins it
                    if (!native) continue;
                    if (MarkSkipped(candidate)) Skipped.Add(stated);
                    return;
                }

                if (verdict == CacheVerdict.Rejected)
                {
                    // A native file stops the search, so its cache is the one that kept the link from loading.
                    if (native)
                    {
                        rejected = (cache, recorded.Path!);
                        break;
                    }

                    rejected ??= (cache, recorded.Path!);
                    continue;
                }

                if (native)
                {
                    // Header timestamps are whole seconds; a copied cache keeps the recorded time, not its file time.
                    // Without one, the cache is judged by the time of the file that was read, not one written since.
                    DateTime sourceTime = File.GetLastWriteTimeUtc(candidate);
                    bool stale = recorded.TimestampUtc is { } recordedTime
                        ? sourceTime.AddTicks(-(sourceTime.Ticks % TimeSpan.TicksPerSecond)) > recordedTime
                        : sourceTime > recorded.FileTimeUtc;
                    if (stale) StaleCaches.Add((stated, expanded ? ShownCache(cache) : cache, ShownSource(candidate)));
                }

                return;
            }

            if (rejected is { } mismatch)
            {
                // The source a cache records may be spelled with the variable's value, in its folder or its name, so it
                // is not reported then
                MismatchedCaches.Add((stated, expanded ? ShownCache(mismatch.Cache) : mismatch.Cache, expanded ? "" : mismatch.Source));
                Skipped.Add(stated);
            }
            else
            {
                Unresolved.Add(stated);
            }
        }

        /// <summary>Loads a cache found by name if the link's source check accepts it. A cache that is not loaded yet
        /// is opened with this link's check every time, so its current header is checked before its geometry is
        /// decoded or handed to a placement callback; only a model already loaded is judged from what it recorded.</summary>
        private async ValueTask<(CacheVerdict Verdict, RecordedSource Recorded, string? Reason)> LoadIfMadeFromAsync(string cache, NwcXRef xref)
        {
            string full = Key(cache);
            if (_loadedPaths.Contains(full) && _recorded.TryGetValue(full, out var loaded))
            {
                // A model an explicit link opened from a header that stops inside its source record names no source
                // this link can be checked against: it stays in the assembly, and the lookup goes on past it
                if (!loaded.Complete) return (CacheVerdict.NotAContainer, loaded, IncompleteSourceReason);
                return (ContradictsLink(loaded.Path, xref) ? CacheVerdict.Rejected : CacheVerdict.Loaded, loaded, null);
            }

            // A file found by name that cannot be read as far as the source in its header is no cache of anything:
            // the lookup passes over it. Once its source was accepted, it is read and validated like any model, and an
            // explicit link to a broken file still fails the open.
            bool sourceRead = false;
            try
            {
                await LoadOnceAsync(cache, path =>
                {
                    sourceRead = true;
                    return !ContradictsLink(path, xref);
                }).ConfigureAwait(false);
                return (CacheVerdict.Loaded, _recorded[full], null);
            }
            catch (Exception ex) when (!sourceRead && ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                // Also a file that is locked, unreadable or gone by the time it is opened: it is passed over like one
                // that is no cache, while an error after its source was accepted still fails the open
                return (CacheVerdict.NotAContainer, default, ex.Message);
            }
            catch (NwcSourceRejectedException rejected)
            {
                return (CacheVerdict.Rejected, new RecordedSource(rejected.SourcePath, rejected.SourceTimestampUtc), null);
            }
        }

        // Load every accepted file once, whatever the stored path spelled like.
        private async ValueTask LoadOnceAsync(string path, Func<string?, bool>? check)
        {
            string full = Key(path);
            if (_loadedPaths.Contains(full)) return;
            var readOptions = check is null ? options : (options ?? NwcReaderOptions.Default).WithSourceCheck(check);
            DateTime fileTime = File.GetLastWriteTimeUtc(path);
            var model = await OpenModel(path, readOptions, asynchronous, cancellationToken).ConfigureAwait(false);
            MarkLoaded(path, full);
            _recorded[full] = new RecordedSource(model.FileInfo.SourcePath, model.FileInfo.SourceTimestampUtc, fileTime,
                model.FileInfo.SourceRecordComplete);
            Documents.Add(model);
        }
    }

    /// <summary>Whether a cache records a source file whose name matches neither stored path of the link. Folders are
    /// ignored, so a cache made before the project moved still counts.</summary>
    private static bool ContradictsLink(string? recordedSource, NwcXRef xref)
    {
        string recorded = FileNameOf(recordedSource);
        if (recorded.Length == 0) return false;
        return !recorded.Equals(FileNameOf(xref.OriginalPath), StringComparison.OrdinalIgnoreCase) &&
            !recorded.Equals(FileNameOf(xref.RemappedPath), StringComparison.OrdinalIgnoreCase);
    }

    // The name after the last folder, or after a drive designator with no folder, as in C:model.rvt
    private static string FileNameOf(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        int start = path.LastIndexOfAny(['/', '\\']) + 1;
        if (start == 0 && path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':') start = 2;
        return path[start..];
    }

    private static string CachePath(string path)
    {
        int extension = ExtensionStart(path);
        return extension < 0 ? path : path[..extension] + ".nwc";
    }

    private static string ExtensionOf(string path)
    {
        int extension = ExtensionStart(path);
        return extension < 0 ? "" : path[extension..];
    }

    /// <summary>The index of the dot that starts the file name's extension, or -1. Stored paths may use
    /// either separator whatever the platform.</summary>
    private static int ExtensionStart(string path)
    {
        int name = path.LastIndexOfAny(['/', '\\']) + 1;
        int dot = path.LastIndexOf('.');
        return dot > name && dot < path.Length - 1 ? dot : -1;
    }

    private static ValueTask<NwcDocument> OpenModel(
        string path, NwcReaderOptions? options, bool asynchronous, CancellationToken cancellationToken) =>
        asynchronous
            ? new ValueTask<NwcDocument>(NwcDocument.OpenAsync(path, options, cancellationToken: cancellationToken))
            : ValueTask.FromResult(NwcDocument.Open(path, options, progress: null, cancellationToken));

    /// <summary>Loads documents in a folder using asynchronous file reads.</summary>
    public static Task<NwcAssembly> LoadFromDirectoryAsync(
        string directoryPath,
        string searchPattern = "*.nwc",
        NwcReaderOptions? options = null,
        IProgress<NwcProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => LoadFromDirectoryCore(directoryPath, [searchPattern], recursive: false, options, progress,
            asynchronous: true, cancellationToken).AsTask();

    /// <summary>Opens a .nwf and its referenced models using asynchronous file reads.</summary>
    public static Task<NwcAssembly> OpenNwfAsync(
        string nwfPath,
        NwcReaderOptions? options = null,
        IProgress<NwcProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => OpenNwfCore(nwfPath, options, progress, asynchronous: true, cancellationToken).AsTask();

    /// <summary>
    /// Builds a single document that carries the assembly scene tree and its explicit visibility flags,
    /// meshes with their transforms, viewpoints, GUIDs, the assembly selection sets and the assembly TimeLiner schedule.
    /// The file info is neutral and does not claim a Revit origin.
    /// </summary>
    /// <remarks>
    /// Node ids of different models overlap (every document root is 0), so the exported tree is a copy
    /// numbered depth-first from 0 (the assembly root). Mesh links point to the copied nodes. Geometry records
    /// are numbered per source document and record, so placements of one record still share it. The length unit
    /// is kept only when all models agree; coordinates are not converted. The assembly itself is not changed. Selection sets
    /// and TimeLiner tasks stored in the source models bind to the ids of their own tree and are not
    /// carried over; only <see cref="SelectionSets"/> and <see cref="TimeLiner"/> of the assembly are
    /// written, unchanged. Materials are part of the returned document but the .nwc writer does not store them.
    /// </remarks>
    public NwcDocument ToDocument()
    {
        int nextId = 0;
        NwcNode CopyNode(NwcNode source, NwcNode? parent)
        {
            var copy = new NwcNode
            {
                Id = nextId++,
                Name = source.Name,
                Class = source.Class,
                Tag = source.Tag,
                Value = source.Value,
                IsHidden = source.IsHidden,
                Parent = parent,
                IsElement = source.IsElement,
                IsLinkPlacement = source.IsLinkPlacement,
                IsLinkRoot = source.IsLinkRoot,
                ElementGuid = source.ElementGuid,
                IfcGlobalId = source.IfcGlobalId,
                SourceIfcGlobalId = source.SourceIfcGlobalId,
                Transform = source.Transform,
                Material = source.Material,
                MaterialName = source.MaterialName,
            };
            copy.Properties.AddRange(source.Properties);
            copy.PropertyTabs.AddRange(source.PropertyTabs);
            copy.Hyperlinks.AddRange(source.Hyperlinks);
            return copy;
        }

        NwcNode Renumber(NwcNode source, NwcNode parent, Dictionary<NwcNode, NwcNode> nodes)
        {
            var copy = CopyNode(source, parent);
            nodes.TryAdd(source, copy);
            foreach (var child in source.Children)
            {
                copy.Children.Add(Renumber(child, copy, nodes));
            }
            return copy;
        }

        var root = CopyNode(RootNode, null);
        // A component may appear more than once. Each occurrence gets its own node IDs.
        var modelTrees = new Dictionary<NwcNode, Queue<Dictionary<NwcNode, NwcNode>>>();
        foreach (var sourceRoot in RootNode.Children)
        {
            var nodes = new Dictionary<NwcNode, NwcNode>();
            root.Children.Add(Renumber(sourceRoot, root, nodes));
            // Element may point across subtrees, but never into another occurrence of the model.
            foreach (var (source, copy) in nodes)
            {
                if (source.Element is { } element)
                {
                    copy.Element = nodes.GetValueOrDefault(element);
                }
            }

            if (!modelTrees.TryGetValue(sourceRoot, out var copies))
            {
                copies = new Queue<Dictionary<NwcNode, NwcNode>>();
                modelTrees.Add(sourceRoot, copies);
            }
            copies.Enqueue(nodes);
        }

        var meshes = new List<NwcMesh>(AllMeshes.Count);
        var geometryIndices = new Dictionary<(NwcDocument, int), int>();
        var unit = Models.Count == 0 ? NwcLengthUnit.Unknown : Models[0].LengthUnit;
        foreach (var model in Models)
        {
            if (model.LengthUnit != unit)
            {
                unit = NwcLengthUnit.Unknown;
            }

            Dictionary<NwcNode, NwcNode>? nodes = null;
            if (model.RootNode is { } sourceRoot && modelTrees.TryGetValue(sourceRoot, out var copies))
            {
                copies.TryDequeue(out nodes);
            }

            foreach (var mesh in model.Meshes)
            {
                int geometryIndex = mesh.GeometryIndex;
                if (geometryIndex >= 0 && !geometryIndices.TryGetValue((model, mesh.GeometryIndex), out geometryIndex))
                {
                    geometryIndex = geometryIndices.Count;
                    geometryIndices.Add((model, mesh.GeometryIndex), geometryIndex);
                }

                if (mesh.Node is null && geometryIndex == mesh.GeometryIndex)
                {
                    meshes.Add(mesh);
                    continue;
                }

                var node = mesh.Node is null ? null : nodes?.GetValueOrDefault(mesh.Node);
                var copy = mesh.ForAssembly(node, geometryIndex);
                meshes.Add(copy);
                if (node is not null)
                {
                    node.Meshes.Add(copy);
                    node.Mesh ??= copy;
                }
            }
        }

        return NwcDocument.CreateNative(
            fileInfo: new NwcFileInfo
            {
                SourcePath = $"{Name}.nwc",
                LoaderPlugin = "LcOpNwcIOAssembly",
                LengthUnit = unit,
            },
            meshes: meshes,
            savedViewpoints: SavedViewpoints,
            guids: Models.SelectMany(m => m.Guids),
            materials: AllMaterials,
            rootNode: root,
            selectionSets: SelectionSets,
            timeLiner: TimeLiner);
    }

    /// <summary>Exports the federated assembly as a single .nwc document.</summary>
    public void SaveNwc(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        ToDocument().Save(path);
    }

    /// <summary>Exports a structured summary of the federated assembly to a stream in JSON format.</summary>
    public void SaveJson(Stream stream, NwcJsonExportOptions? options = null)
        => SaveJson(stream, options, null, default);

    /// <summary>Exports the assembly JSON to a stream with cancellation and progress.</summary>
    public void SaveJson(Stream stream, NwcJsonExportOptions? options, IProgress<NwcProgress>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new NwcProgress("export-json", 0, 1));
        cancellationToken.ThrowIfCancellationRequested();
        SaveJsonCore(stream, options);
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new NwcProgress("export-json", 1, 1));
    }

    private void SaveJsonCore(Stream stream, NwcJsonExportOptions? options)
    {
        ArgumentNullException.ThrowIfNull(stream);
        options ??= NwcJsonExportOptions.Default;
        using var writer = new System.Text.Json.Utf8JsonWriter(stream, new System.Text.Json.JsonWriterOptions
        {
            Indented = options.Indented
        });

        writer.WriteStartObject();
        writer.WriteString("assemblyName", Name);
        writer.WriteNumber("modelCount", Models.Count);
        writer.WriteNumber("totalMeshes", AllMeshes.Count);
        writer.WriteNumber("totalMaterials", AllMaterials.Count);

        writer.WriteStartObject("boundingBox");
        writer.WriteString("min", BoundingBox.Min.ToString());
        writer.WriteString("max", BoundingBox.Max.ToString());
        writer.WriteString("size", BoundingBox.Size.ToString());
        writer.WriteEndObject();

        if (Diagnostics.Count > 0)
        {
            writer.WriteStartArray("diagnostics");
            foreach (var diagnostic in Diagnostics)
            {
                writer.WriteStartObject();
                writer.WriteString("severity", diagnostic.Severity.ToString());
                writer.WriteString("code", diagnostic.Code);
                writer.WriteString("message", diagnostic.Message);
                if (diagnostic.StreamIndex is int streamIndex)
                {
                    writer.WriteNumber("streamIndex", streamIndex);
                }
                if (diagnostic.ByteOffset is long byteOffset)
                {
                    writer.WriteNumber("byteOffset", byteOffset);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        writer.WriteStartArray("models");
        foreach (var m in Models)
        {
            writer.WriteStartObject();
            writer.WriteString("sourcePath", m.FileInfo.SourcePath ?? "");
            JsonExporter.WriteModelMetadata(writer, m);
            writer.WriteNumber("meshes", m.Meshes.Count);
            writer.WriteNumber("properties", m.PropertyRecords.Count);
            writer.WriteNumber("transforms", m.Transforms.Count);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        if (SavedViewpoints.Count > 0)
        {
            writer.WriteStartArray("savedViewpoints");
            foreach (var vp in SavedViewpoints)
            {
                writer.WriteStartObject();
                writer.WriteString("id", vp.Id?.ToString("D"));
                writer.WriteString("name", vp.Name);
                writer.WriteString("projection", vp.Camera.Projection.ToString());
                writer.WriteNumber("fieldOfView", vp.Camera.FieldOfView);
                writer.WriteNumber("focalDistance", vp.Camera.FocalDistance);
                writer.WriteString("position", vp.Camera.Position.ToString());
                writer.WriteString("direction", vp.Camera.Direction.ToString());
                writer.WriteString("target", vp.Camera.Target.ToString());
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    /// <summary>Exports a structured summary of the federated assembly to a JSON file.</summary>
    public void SaveJson(string path, NwcJsonExportOptions? options = null)
        => SaveJson(path, options, null, default);

    /// <summary>Exports the assembly JSON to a file with cancellation and progress.</summary>
    public void SaveJson(string path, NwcJsonExportOptions? options, IProgress<NwcProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        cancellationToken.ThrowIfCancellationRequested();
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = File.Create(temp))
            {
                SaveJson(fs, options, progress, cancellationToken);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }
}
