using System.Runtime.CompilerServices;
using NwcIO.Internal;
using NwcIO.Internal.Container;
using NwcIO.Internal.Parsing;
using NwcIO.Model;

namespace NwcIO;

/// <summary>
/// An opened Navisworks document (.nwc cache, .nwd document) parsed without Navisworks installed.
/// </summary>
public sealed partial class NwcDocument
{
    private NwcDocument(
        NwcFileInfo fileInfo,
        IReadOnlyList<NwcPropertyRecord> records,
        IReadOnlyList<Guid> guids,
        IReadOnlyList<NwcTransform> transforms,
        IReadOnlyList<NwcMesh> meshes,
        IReadOnlyList<NwcMaterial> materials,
        NwcNode? rootNode,
        NwcXRefTable? xRefs,
        NwcDbCacheDirectory? dbCache,
        IReadOnlyList<NwcSavedViewpoint> savedViewpoints,
        IReadOnlyList<Model.Sets.NwcSetItem> selectionSets,
        Model.TimeLiner.NwcTimeLinerSchedule? timeLiner,
        NwcContainer container)
    {
        FileInfo = fileInfo;
        PropertyRecords = records;
        Guids = guids;
        Transforms = transforms;
        Meshes = meshes;
        Materials = materials;
        RootNode = rootNode;
        XRefs = xRefs;
        DbCache = dbCache;
        SavedViewpoints = savedViewpoints;
        SelectionSets = selectionSets;
        TimeLiner = timeLiner;
        Container = container;
    }

    public NwcFileInfo FileInfo { get; }

    /// <summary>Length unit of the document coordinates and raw length values, inferred or overridden.</summary>
    public NwcLengthUnit LengthUnit => FileInfo.LengthUnit;

    /// <summary>
    /// True when the loader plugin is exactly (ordinal) the Revit loader <c>LcNwcLoaderPlugin:lcldrevit</c> (Navisworks reading a
    /// <c>.rvt</c>) or the Revit NWC exporter <c>nwexportrevit</c>. Computed from <see cref="FileInfo"/>.
    /// </summary>
    public bool IsRevitSource => FileInfo.LoaderPlugin is "LcNwcLoaderPlugin:lcldrevit" or "nwexportrevit";

    /// <summary>Metres in one <see cref="LengthUnit"/> (0.3048 for feet); null when the unit is unknown.</summary>
    public double? MetresPerUnit => LengthUnit.GetMetresPerUnit();

    /// <summary>Flat records scanned from the scene-tree/property streams, separate from the DbCache hierarchy's node properties.</summary>
    public IReadOnlyList<NwcPropertyRecord> PropertyRecords { get; }

    /// <summary>GUIDs from the GUID table streams, in file order; for model files read through their DbCache directory, the <c>LcOpGuidStore</c> table.</summary>
    public IReadOnlyList<Guid> Guids { get; }

    /// <summary>3D spatial transformations and bounding boxes parsed from transform streams.</summary>
    public IReadOnlyList<NwcTransform> Transforms { get; }

    /// <summary>3D polygon meshes extracted from geometry streams and TOC tables.</summary>
    public IReadOnlyList<NwcMesh> Meshes { get; }

    /// <summary>Surface materials, RGBA colors and PBR properties: for model files read through their DbCache directory, the materials decoded from the fragments' appearances (none without the scene tree); for other files, the materials named in property records with their `revit_Color` colours (neutral and `IsInferred` when none) plus one inferred default for meshes without a material.</summary>
    public IReadOnlyList<NwcMaterial> Materials { get; }

    /// <summary>Root of the hierarchical scene graph tree (matching Navisworks selection tree).</summary>
    public NwcNode? RootNode { get; }

    /// <summary>External references (XRefs) parsed from XRefJson streams.</summary>
    public NwcXRefTable? XRefs { get; }

    /// <summary>Database cache directory parsed from LcOpDBCache streams.</summary>
    public NwcDbCacheDirectory? DbCache { get; }

    /// <summary>Saved viewpoints and camera views extracted from container viewpoint streams.</summary>
    public IReadOnlyList<NwcSavedViewpoint> SavedViewpoints { get; }

    /// <summary>Selection Sets and Search Sets defined in the document.</summary>
    public IReadOnlyList<Model.Sets.NwcSetItem> SelectionSets { get; }

    /// <summary>4D TimeLiner construction simulation schedule.</summary>
    public Model.TimeLiner.NwcTimeLinerSchedule? TimeLiner { get; set; }

    /// <summary>Reader diagnostics for data that was skipped or substituted.</summary>
    public IReadOnlyList<NwcDiagnostic> Diagnostics { get; internal set; } = [];

    /// <summary>Gets the total 3D bounding box over all meshes in the document.</summary>
    public BoundingBox3d BoundingBox
    {
        get
        {
            BoundingBox3d? indexedBounds = null;
            GetIndexedBounds(ref indexedBounds);
            return indexedBounds ?? (_bounds ??= Meshes.Aggregate(BoundingBox3d.Empty,
                static (bounds, mesh) => bounds.Union(mesh.GetWorldBoundingBox())));
        }
    }

    /// <summary>Gets the primary/default viewpoint of the document.</summary>
    public NwcSavedViewpoint? DefaultViewpoint =>
        SavedViewpoints.Count > 0 ? SavedViewpoints[0] : (!BoundingBox.IsEmpty ? NwcSavedViewpoint.CreateDefault(BoundingBox) : null);

    private BoundingBox3d? _bounds;
    partial void GetIndexedBounds(ref BoundingBox3d? bounds);

    internal NwcContainer Container { get; }

    private string? _loadedPath;

    /// <summary>Returns the full path passed to the file-based reader, or <see langword="null"/> for a stream or an in-memory document.</summary>
    /// <remarks>This is the location of the Navisworks file. <see cref="NwcFileInfo.SourcePath"/> comes from the file's metadata.</remarks>
    public string? GetLoadedPath() => _loadedPath;

    /// <summary>Opens and parses a Navisworks file from disk.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file is not an LcUStream container, a stream exceeds <see cref="NwcReaderOptions.MaxDecompressedStreamBytes"/> or <see cref="NwcReaderOptions.MaxTotalDecompressedBytes"/>, or its DbCache directory names model segments that break the format.</exception>
    public static NwcDocument Open(string path, NwcReaderOptions? options = null)
        => Open(path, options, null, default);

    /// <summary>
    /// Opens and parses a Navisworks file from disk with cancellation and progress reporting.
    /// </summary>
    public static NwcDocument Open(
        string path,
        NwcReaderOptions? options,
        IProgress<NwcProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Navisworks file not found: {path}", path);
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var stream = File.OpenRead(path);
        var document = OpenCore(stream, options, Path.GetFileNameWithoutExtension(path), progress, cancellationToken);
        document._loadedPath = Path.GetFullPath(path);
        return document;
    }

    /// <summary>Opens and parses a Navisworks file from a stream.</summary>
    /// <exception cref="InvalidDataException">The stream is not an LcUStream container, a stream exceeds <see cref="NwcReaderOptions.MaxDecompressedStreamBytes"/> or <see cref="NwcReaderOptions.MaxTotalDecompressedBytes"/>, or its DbCache directory names model segments that break the format.</exception>
    public static NwcDocument Open(Stream stream, NwcReaderOptions? options = null, string? fallbackName = null)
        => Open(stream, options, fallbackName, null, default);

    /// <summary>
    /// Opens and parses a Navisworks file from a stream with cancellation and progress reporting.
    /// </summary>
    public static NwcDocument Open(
        Stream stream,
        NwcReaderOptions? options,
        string? fallbackName,
        IProgress<NwcProgress>? progress,
        CancellationToken cancellationToken)
        => OpenCore(stream, options, NwcFileInfo.GetPortablePathStem(fallbackName), progress, cancellationToken);

    // The search set conditions of a sets stream that use a test NwcIO does not know, in document order
    private static List<(string Set, string Test)> UnrecognizedConditions(IReadOnlyList<Model.Sets.NwcSetItem> sets)
    {
        var found = new List<(string Set, string Test)>();
        var pending = new Stack<Model.Sets.NwcSetItem>(sets.Reverse());
        while (pending.TryPop(out var item))
        {
            if (item is Model.Sets.NwcSelectionSetFolder folder)
            {
                for (int i = folder.Children.Count - 1; i >= 0; i--) pending.Push(folder.Children[i]);
            }
            else if (item is Model.Sets.NwcSearchSet search)
            {
                foreach (var condition in search.Conditions)
                {
                    if (condition.UnrecognizedTest is { } test) found.Add((search.Name, test));
                }
            }
        }
        return found;
    }

    private static NwcDocument OpenCore(
        Stream stream,
        NwcReaderOptions? options,
        string? fallbackRootName,
        IProgress<NwcProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        options ??= NwcReaderOptions.Default;
        cancellationToken.ThrowIfCancellationRequested();
        options.ValidateCallbacks();

        bool keepStreamCatalog = options.KeepStreamCatalog;
        var verdict = new StrongBox<bool>();
        return NwcContainerReader.Read(stream, options.MaxDecompressedStreamBytes, options.MaxTotalDecompressedBytes,
            deferPayloads: !keepStreamCatalog,
            container => ParseContainer(container, options, keepStreamCatalog, fallbackRootName, progress, verdict, cancellationToken).GetSynchronousResult(),
            cancellationToken, SourceCheck(options, verdict));
    }

    /// <summary>
    /// Checks the recorded source as soon as the partition header is inflated, whichever stream it is and whatever its
    /// size, so a file made from another source is rejected before later streams are inflated or their limits apply.
    /// Only the source path and time at the start of the header are read.
    /// </summary>
    private static Func<LcRawStream, ValueTask<bool>>? SourceCheck(NwcReaderOptions options, StrongBox<bool> verdict) =>
        options.AcceptSourcePath is not { } accept
            ? null
            : async stream =>
            {
                // A deferred stream was classified from its prefix when it was inflated; a stream whose prefix left
                // the kind open is a table of contents, not a header.
                NwcStreamKind? kind = stream.RequiresAsyncRead || stream.DeferredLength > 0
                    ? stream.VerifiedPrefixKind
                    : StreamClassifier.ClassifyPrefix(stream.Data, stream.Data.Length);
                if (kind != NwcStreamKind.PartitionHeader) return false;

                // A deferred header kept its first bytes; when the source path runs past them, only as much of the header
                // as the path and its time take is inflated, not the whole header
                byte[] bytes = stream.HeaderPrefix ?? await stream.GetDataAsync().ConfigureAwait(false);
                var source = PartitionHeaderParser.ParseSource(bytes, out bool complete);
                if (!complete && bytes.Length < stream.DecompressedLength)
                {
                    int needed = (int)Math.Min(stream.DecompressedLength, (long)PartitionHeaderParser.SourceBytes(bytes));
                    source = PartitionHeaderParser.ParseSource(await stream.GetPrefixAsync(Math.Max(needed, bytes.Length + 1)).ConfigureAwait(false), out complete);
                }

                // A stream that starts like a header but holds no whole source record, such as a split geometry chunk,
                // is no header to check: a later stream may be the header, and the parse checks what remains
                if (!complete) return false;
                if (!accept(source.SourcePath)) throw new NwcSourceRejectedException(source.SourcePath, source.SourceTimestampUtc);
                verdict.Value = true;
                return true;
            };

    private const string IncompleteSource = "The file has no partition header that holds a whole record of its source.";

    private static async ValueTask<NwcDocument> ParseContainer(
        NwcContainer container,
        NwcReaderOptions options,
        bool keepStreamCatalog,
        string? fallbackRootName,
        IProgress<NwcProgress>? progress,
        StrongBox<bool> sourceChecked,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new NwcProgress("read-container", 1, 1));
        await StreamClassifier.ClassifyAllAsync(container.Streams, cancellationToken).ConfigureAwait(false);
        if (options.AcceptSourcePath is { } acceptSource && !sourceChecked.Value)
        {
            // A header the inflate pass did not check (or no header) is checked before the model segments are
            // validated, so a file made from another source is rejected as such and never read further.
            // A file without a header records no source to check, so it is not taken for the linked file's cache
            // The first stream taken for a header that holds a whole source record is the one checked, so a chunk of
            // other data that only starts like a header does not stand in for it
            Model.NwcFileInfo? recorded = null;
            foreach (var candidate in container.Streams.Where(s => s.Kind == NwcStreamKind.PartitionHeader))
            {
                var source = PartitionHeaderParser.ParseSource(await candidate.GetDataAsync().ConfigureAwait(false), out bool complete);
                if (complete)
                {
                    recorded = source;
                    break;
                }
            }

            if (recorded is null) throw new InvalidDataException(IncompleteSource);
            if (!acceptSource(recorded.SourcePath))
            {
                throw new Internal.NwcSourceRejectedException(recorded.SourcePath, recorded.SourceTimestampUtc);
            }
        }

        var segments = await ModelGraphReader.LocateAsync(container).ConfigureAwait(false);

        // The file's header is the first stream taken for one that holds a whole source record, or else the first
        // stream taken for one, so a chunk of other data that only starts like a header does not name the source
        var fileInfo = new NwcFileInfo();
        NwcFileInfo? firstHeader = null;
        foreach (var headerStream in container.Streams.Where(s => s.Kind == NwcStreamKind.PartitionHeader))
        {
            var parsed = PartitionHeaderParser.Parse(await headerStream.LoadAsync().ConfigureAwait(false), readWriterUnit: segments is null);
            firstHeader ??= parsed;
            if (parsed.SourceRecordComplete)
            {
                fileInfo = parsed;
                break;
            }
        }

        if (!fileInfo.SourceRecordComplete && firstHeader is not null) fileInfo = firstHeader;

        fileInfo.FormatVersion ??= container.Sections.Select(s => s.InternalVersion).FirstOrDefault(v => v is not null);
        bool linkedWriterCache = segments is null && fileInfo.Options.Contains(WriterSceneLinks.MetreCacheOption);
        var declaredUnit = options.LengthUnit ?? (segments is null
            ? fileInfo.LengthUnit
            : await ModelGraphReader.ReadPartitionUnitAsync(container, segments).ConfigureAwait(false));
        fileInfo.LengthUnit = options.LengthUnit is not null || declaredUnit != NwcLengthUnit.Unknown
            ? declaredUnit
            : linkedWriterCache ? NwcLengthUnit.Meters : InferLengthUnit(fileInfo.LoaderPlugin);
        fileInfo.Encoding ??= container.Sections.Select(s => s.Encoding).FirstOrDefault(e => e is not null);
        fileInfo.ChunkMarker ??= container.Sections.Select(s => s.Marker).FirstOrDefault(m => m is not null);

        string rootName = fileInfo.GetRootName(fallbackRootName) ?? "Model";

        var diagnostics = new List<NwcDiagnostic>();
        var records = new List<NwcPropertyRecord>();
        cancellationToken.ThrowIfCancellationRequested();
        if (options.ReadPropertyRecords && (segments is null || options.ReadFlatPropertyRecords))
        {
            foreach (var s in container.Streams.Where(s => s.Kind == NwcStreamKind.SceneTree))
            {
                var scanner = new PropertyRecordScanner(await s.GetDataAsync().ConfigureAwait(false));
                records.AddRange(scanner.Scan());
                if (segments is null && scanner.FailureReason is not null)
                {
                    // The lenient scanner searches forward; a rejected probe is not a lost record.
                    diagnostics.Add(new NwcDiagnostic(
                        NwcDiagnosticSeverity.Warning,
                        "property-scan-failed",
                        scanner.FailureReason,
                        s.Index,
                        scanner.FailureOffset));
                }
            }
        }

        var guids = new List<Guid>();
        if (options.ReadGuids && segments is null)
        {
            foreach (var s in container.Streams.Where(s => s.Kind == NwcStreamKind.Guids))
            {
                if (GuidTableParser.TryParse(await s.LoadAsync().ConfigureAwait(false), out var parsed))
                {
                    guids.AddRange(parsed);
                }
            }
        }

        NwcXRefTable? xRefs = null;
        var xrefStream = container.Streams.FirstOrDefault(s => s.Kind == NwcStreamKind.XRefJson);
        if (xrefStream is not null)
        {
            xRefs = XRefTableParser.Parse(await xrefStream.LoadAsync().ConfigureAwait(false));
        }

        var transforms = new List<NwcTransform>();
        var meshes = new List<NwcMesh>();
        int skippedMeshRecords = 0;
        var materials = new List<NwcMaterial>();
        NwcNode? rootNode = null;
        cancellationToken.ThrowIfCancellationRequested();
        if (segments is not null)
        {
            var graph = await ModelGraphReader.ReadAsync(segments, options, rootName, xRefs, fileInfo.LengthUnit, cancellationToken).ConfigureAwait(false);
            transforms.AddRange(graph.Transforms);
            meshes.AddRange(graph.Meshes);
            materials.AddRange(graph.Materials);
            rootNode = graph.Root;
            if (graph.PointCloudReferences > 0)
            {
                string skipped = graph.PointCloudReferences == 1 ? "1 fragment was" : $"{graph.PointCloudReferences} fragments were";
                diagnostics.Add(new NwcDiagnostic(
                    NwcDiagnosticSeverity.Warning,
                    "pointcloud-reference-skipped",
                    $"{skipped} skipped: their geometry records have class 181, reported as point-cloud voxel references. " +
                    "The records are not read."));
            }

            if (options.ReadGuids)
            {
                guids.AddRange(graph.Guids);
            }

            if (graph.VisibilityError is { } visibilityError)
            {
                diagnostics.Add(new NwcDiagnostic(NwcDiagnosticSeverity.Warning, "document-visibility-unreadable", visibilityError));
            }
        }
        else
        {
            if (options.ReadTransforms)
            {
                foreach (var s in container.Streams.Where(s => s.Kind == NwcStreamKind.Transforms))
                {
                    transforms.AddRange(TransformParser.Parse(await s.LoadAsync().ConfigureAwait(false)));
                }
            }

            if (options.ReadMeshes)
            {
                IReadOnlyList<int>? transformIndices = null;
                var linksStream = container.Streams.FirstOrDefault(s => s.Kind == NwcStreamKind.TransformLinks);
                if (linksStream is not null)
                {
                    transformIndices = TransformLinkParser.TryParse(await linksStream.LoadAsync().ConfigureAwait(false));
                }

                var meshResult = await MeshParser.ParseAsync(container, transforms, options.MaxMeshVertices, transformIndices, cancellationToken).ConfigureAwait(false);
                meshes.AddRange(meshResult.Meshes);
                skippedMeshRecords = meshResult.SkippedRecords;
            }

            if (options.BuildSceneTree)
            {
                rootNode = SceneTreeBuilder.Build(rootName, records, transforms, guids);
                if (linkedWriterCache)
                    WriterSceneLinks.Attach(rootNode, meshes, options.ReadMeshes, diagnostics);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new NwcProgress("read-geometry", 1, 1));

        // The name and colour heuristics apply only to files not read through their DbCache directory.
        if (segments is null && options.ReadMaterials)
        {
            materials.AddRange(MaterialParser.Parse(records, meshes, rootNode));
        }

        var dbCache = segments?.Directory;
        var dbCacheStream = container.Streams.FirstOrDefault(s => s.Kind == NwcStreamKind.DbCache);
        if (dbCache is null && dbCacheStream is not null)
        {
            dbCache = DbCacheParser.Parse(await dbCacheStream.LoadAsync().ConfigureAwait(false));
        }

        var savedViewpoints = new List<NwcSavedViewpoint>();
        if (segments is not null && rootNode is not null)
        {
            try
            {
                var visibility = segments.DocumentVisibility();
                if (visibility is not null)
                {
                    NativeViewReview.ApplyDocumentVisibility(await visibility.GetDataAsync().ConfigureAwait(false), rootNode);
                }
            }
            catch (InvalidDataException ex)
            {
                diagnostics.Add(new NwcDiagnostic(NwcDiagnosticSeverity.Warning, "document-visibility-unreadable", ex.Message));
            }
        }
        if (options.ReadSavedViewpoints)
        {
            LcRawStream? namedViews = null;
            try
            {
                namedViews = ModelGraphReader.FindNamedStream(container, dbCache, "LcOpSavedViewsElement");
                if (namedViews is not null)
                {
                    savedViewpoints.AddRange(ViewpointParser.ParseSavedViewsElement(
                        await namedViews.GetDataAsync().ConfigureAwait(false), diagnostics));
                }
            }
            catch (InvalidDataException ex)
            {
                diagnostics.Add(new NwcDiagnostic(NwcDiagnosticSeverity.Warning, "saved-views-unreadable", ex.Message));
            }

            foreach (var s in container.Streams.Where(s => s.Kind == NwcStreamKind.SavedViews && s != namedViews))
            {
                savedViewpoints.AddRange(ViewpointParser.Parse(await s.LoadAsync().ConfigureAwait(false)));
            }
            int unsupported = savedViewpoints.Count(view => view.HasUnsupportedReviewOverrides);
            if (unsupported > 0)
            {
                diagnostics.Add(new NwcDiagnostic(NwcDiagnosticSeverity.Warning, "saved-view-overrides-unreadable",
                    FormattableString.Invariant($"{unsupported} saved viewpoints carry unsupported review overrides.")));
            }
        }

        var selectionSets = new List<Model.Sets.NwcSetItem>();
        if (options.ReadSelectionSets)
        {
            var geometryRecords = new StreamClassifier.GeometryRecords(container.Streams);
            foreach (var s in container.Streams.Where(s => s.Kind == NwcStreamKind.SelectionSets))
            {
                // Inflated once, for the sets and for the check below
                byte[] data = await s.GetDataAsync().ConfigureAwait(false);
                var streamSets = SelectionSetParser.Parse(data, out string? failure);
                selectionSets.AddRange(streamSets);
                if (UnrecognizedConditions(streamSets) is { Count: > 0 } unrecognized)
                {
                    // The sets are kept and are written back as they were read, but no node can be matched against them
                    diagnostics.Add(new NwcDiagnostic(NwcDiagnosticSeverity.Warning, "selection-set-condition-unrecognized",
                        $"{unrecognized.Count} search set condition(s) of a stream use a test that is not evaluated and match no node: " +
                        string.Join(", ", unrecognized.Take(5).Select(u => $"'{u.Set}' ({u.Test})")) + (unrecognized.Count > 5 ? ", ..." : "") + ".",
                        s.Index));
                }
                if (failure is not null)
                {
                    // An error, so that a strict open rejects the file and a save does not drop the sets unnoticed. A
                    // stream that the catalog puts inside a geometry record may be the rest of that record, whose mesh
                    // name reads as set XML, so there it is a warning; its sets are left out either way
                    bool inRecord = await geometryRecords.ContainsAsync(s.Index, data).ConfigureAwait(false);
                    diagnostics.Add(new NwcDiagnostic(
                        inRecord ? NwcDiagnosticSeverity.Warning : NwcDiagnosticSeverity.Error,
                        "selection-sets-unreadable",
                        inRecord
                            ? $"The selection sets of a stream that the catalog puts inside a geometry record were not read: {failure}"
                            : $"The selection sets of a stream were not read: {failure}",
                        s.Index));
                }
            }
        }

        Model.TimeLiner.NwcTimeLinerSchedule? timeLiner = null;
        cancellationToken.ThrowIfCancellationRequested();
        if (options.ReadTimeLiner)
        {
            var tlStream = container.Streams.FirstOrDefault(s => s.Kind == NwcStreamKind.TimeLiner);
            if (tlStream is not null)
            {
                timeLiner = TimeLinerParser.Parse(await tlStream.LoadAsync().ConfigureAwait(false), out string? failure);
                if (failure is not null)
                {
                    // An error, so that a strict open still rejects the file; an ordinary open keeps the rest. The stream is
                    // only a candidate: a split geometry chunk can start like the header, so no schedule is claimed.
                    diagnostics.Add(new NwcDiagnostic(
                        NwcDiagnosticSeverity.Error,
                        "timeliner-unreadable",
                        $"XML parsing failed for an unverified TimeLiner candidate stream, so no schedule was read from it: {failure}",
                        tlStream.Index));
                }
            }
        }

        if (!keepStreamCatalog)
        {
            container = container with { Streams = [] };
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (skippedMeshRecords > 0)
        {
            diagnostics.Add(new NwcDiagnostic(
                NwcDiagnosticSeverity.Warning,
                "meshes-skipped",
                $"{skippedMeshRecords} geometry records were skipped: their vertex count is outside " +
                $"{MeshParser.MinMeshVertices}..{options.MaxMeshVertices} or the record is malformed."));
        }

        if (container.TrailingGap > 0)
        {
            diagnostics.Add(new NwcDiagnostic(
                NwcDiagnosticSeverity.Warning,
                "ContainerTrailingGap",
                $"Unrecognized {container.TrailingGap} byte tail after the last stream.",
                ByteOffset: container.FileLength - container.TrailingGap));
        }

        if (options.Strict)
        {
            var errors = diagnostics.Where(d => d.Severity == NwcDiagnosticSeverity.Error).ToList();
            if (errors.Count > 0)
            {
                throw new InvalidDataException(string.Join(" ", errors.Select(d => d.Message)));
            }
        }

        progress?.Report(new NwcProgress("open", 1, 1));
        var document = new NwcDocument(fileInfo, records, guids, transforms, meshes, materials, rootNode, xRefs, dbCache, savedViewpoints, selectionSets, timeLiner, container);
        document.Diagnostics = diagnostics;

        return document;
    }

    internal static NwcDocument CreateNative(
        NwcFileInfo? fileInfo = null,
        IEnumerable<NwcMesh>? meshes = null,
        IEnumerable<NwcTransform>? transforms = null,
        IEnumerable<NwcSavedViewpoint>? savedViewpoints = null,
        IEnumerable<Guid>? guids = null,
        IEnumerable<NwcPropertyRecord>? propertyRecords = null,
        IEnumerable<NwcMaterial>? materials = null,
        NwcNode? rootNode = null,
        NwcXRefTable? xRefs = null,
        NwcDbCacheDirectory? dbCache = null,
        IEnumerable<Model.Sets.NwcSetItem>? selectionSets = null,
        Model.TimeLiner.NwcTimeLinerSchedule? timeLiner = null)
    {
        var fi = fileInfo ?? new NwcFileInfo { SourcePath = "Model.rvt", LoaderPlugin = "LcOpRevitExport", SourceTimestampUtc = DateTime.UtcNow };
        if (fi.LengthUnit == NwcLengthUnit.Unknown)
        {
            fi.LengthUnit = InferLengthUnit(fi.LoaderPlugin);
        }
        var mList = meshes?.ToList() ?? [];
        var tList = transforms?.ToList() ?? [];
        var vList = savedViewpoints?.ToList() ?? [];
        var gList = guids?.ToList() ?? [];
        var pList = propertyRecords?.ToList() ?? [];
        var matList = materials?.ToList() ?? [];
        var sList = selectionSets?.ToList() ?? [];

        var container = new NwcContainer
        {
            Sections = [],
            Streams = [],
            FileLength = 0,
            TrailingGap = 0,
        };

        return new NwcDocument(fi, pList, gList, tList, mList, matList, rootNode, xRefs, dbCache, vList, sList, timeLiner, container);
    }

    /// <summary>
    /// Saves the document to a .nwc file in NwcIO's own layout, not verified to open in Autodesk Navisworks. When <see cref="PropertyRecords"/> is non-empty it is the
    /// source of truth for the scene tree; <see cref="RootNode"/> is serialized only when no records exist, so edits to the
    /// tree of an opened document are not persisted unless the records are cleared first.
    /// </summary>
    public void Save(string path, string? header = null)
        => Save(path, header, null, default);

    /// <summary>Saves the document to an .nwc file with cancellation and progress.</summary>
    public void Save(string path, string? header, IProgress<NwcProgress>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new NwcProgress("export-nwc", 0, 1));
        NwcWriter.Write(this, path, header, cancellationToken);
        progress?.Report(new NwcProgress("export-nwc", 1, 1));
    }

    /// <summary>Saves the document to an output stream in NwcIO's .nwc layout.</summary>
    public void Save(Stream stream, string? header = null)
        => Save(stream, header, null, default);

    /// <summary>Saves the document to an .nwc stream with cancellation and progress.</summary>
    public void Save(Stream stream, string? header, IProgress<NwcProgress>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new NwcProgress("export-nwc", 0, 1));
        NwcWriter.Write(this, stream, header, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new NwcProgress("export-nwc", 1, 1));
    }

    /// <summary>
    /// Serializes the document to a byte array in NwcIO's .nwc layout. See <see cref="Save(string, string?)"/>
    /// for the <see cref="PropertyRecords"/> / <see cref="RootNode"/> precedence.
    /// </summary>
    public byte[] ToByteArray(string? header = null)
    {
        return NwcWriter.WriteToBytes(this, header);
    }

    /// <summary>Exports the document to a JSON file.</summary>
    public void SaveJson(string path, NwcJsonExportOptions? options = null)
        => SaveJson(path, options, null, default);

    /// <summary>Exports the document to JSON with cancellation and progress.</summary>
    public void SaveJson(string path, NwcJsonExportOptions? options, IProgress<NwcProgress>? progress, CancellationToken cancellationToken)
    {
        options ??= NwcJsonExportOptions.Default;
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new NwcProgress("export-json", 0, 1));
        cancellationToken.ThrowIfCancellationRequested();
        Internal.Json.JsonExporter.WriteFile(this, path, options, cancellationToken);
        progress?.Report(new NwcProgress("export-json", 1, 1));
    }

    /// <summary>Exports the document to a JSON stream.</summary>
    public void SaveJson(Stream stream, NwcJsonExportOptions? options = null)
        => SaveJson(stream, options, null, default);

    /// <summary>Exports the document to a JSON stream with cancellation and progress.</summary>
    public void SaveJson(Stream stream, NwcJsonExportOptions? options, IProgress<NwcProgress>? progress, CancellationToken cancellationToken)
    {
        options ??= NwcJsonExportOptions.Default;
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new NwcProgress("export-json", 0, 1));
        cancellationToken.ThrowIfCancellationRequested();
        Internal.Json.JsonExporter.Write(this, stream, options, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new NwcProgress("export-json", 1, 1));
    }

    /// <summary>Serializes the document to a JSON string.</summary>
    public string ToJson(NwcJsonExportOptions? options = null)
    {
        using var ms = new MemoryStream();
        SaveJson(ms, options);
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Opens and parses a file using asynchronous I/O.</summary>
    public static async Task<NwcDocument> OpenAsync(
        string path,
        NwcReaderOptions? options = null,
        IProgress<NwcProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Navisworks file not found: {path}", path);
        }

        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            var document = await OpenAsyncCore(stream, options, Path.GetFileNameWithoutExtension(path), progress, cancellationToken).ConfigureAwait(false);
            document._loadedPath = Path.GetFullPath(path);
            return document;
        }
    }

    /// <summary>Opens and parses a stream using asynchronous I/O.</summary>
    public static Task<NwcDocument> OpenAsync(
        Stream stream,
        NwcReaderOptions? options = null,
        string? fallbackName = null,
        IProgress<NwcProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => OpenAsyncCore(stream, options, NwcFileInfo.GetPortablePathStem(fallbackName), progress, cancellationToken);

    private static async Task<NwcDocument> OpenAsyncCore(
        Stream stream,
        NwcReaderOptions? options,
        string? fallbackRootName,
        IProgress<NwcProgress>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(stream);
        options ??= NwcReaderOptions.Default;
        options.ValidateCallbacks();

        bool keepStreamCatalog = options.KeepStreamCatalog;
        var verdict = new StrongBox<bool>();
        return await NwcContainerReader.ReadAsync(stream, options.MaxDecompressedStreamBytes, options.MaxTotalDecompressedBytes,
            deferPayloads: !keepStreamCatalog,
            container => ParseContainer(container, options, keepStreamCatalog, fallbackRootName, progress, verdict, cancellationToken),
            cancellationToken, SourceCheck(options, verdict)).ConfigureAwait(false);
    }

    /// <summary>Saves the document to a file using asynchronous I/O.</summary>
    public Task SaveAsync(string path, string? header = null, CancellationToken cancellationToken = default)
        => NwcWriter.WriteAsync(this, path, header, cancellationToken);

    /// <summary>Saves the document to a stream asynchronously.</summary>
    public Task SaveAsync(Stream stream, string? header = null, CancellationToken cancellationToken = default)
        => NwcWriter.WriteAsync(this, stream, header, cancellationToken);

    /// <summary>Exports the document to a JSON file using asynchronous I/O.</summary>
    public async Task SaveJsonAsync(
        string path,
        NwcJsonExportOptions? options = null,
        IProgress<NwcProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new NwcProgress("export-json", 0, 1));
        await Internal.AtomicFileWriter.WriteAsync(path, output =>
            Internal.Json.JsonExporter.WriteAsync(this, output, options ?? NwcJsonExportOptions.Default, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        progress?.Report(new NwcProgress("export-json", 1, 1));
    }

    /// <summary>Exports the document to a JSON stream using asynchronous I/O.</summary>
    public async Task SaveJsonAsync(
        Stream stream,
        NwcJsonExportOptions? options = null,
        IProgress<NwcProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new NwcProgress("export-json", 0, 1));
        await Internal.Json.JsonExporter.WriteAsync(this, stream, options ?? NwcJsonExportOptions.Default, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new NwcProgress("export-json", 1, 1));
    }

    private static NwcLengthUnit InferLengthUnit(string? loaderPlugin) =>
        loaderPlugin is "LcNwcLoaderPlugin:lcldrevit" or "nwexportrevit"
            ? NwcLengthUnit.Feet
            : NwcLengthUnit.Unknown;
}
