using System.Globalization;
using System.Reflection;
using IOScene;
using NwcIO.Model;
using Vector3d = IOScene.Vector3d;
using RgbaColor = IOScene.RgbaColor;
using BoundingBox3d = IOScene.BoundingBox3d;

namespace NwcIO.Scene;

/// <summary>Converts a Navisworks model file, or an <see cref="NwcDocument"/> read by NwcIO, into a <see cref="SceneDocument"/>.</summary>
/// <remarks>
/// The scene has one <see cref="SceneModel"/>: <c>Key</c> and <c>Name</c> are <see cref="NwcSceneOptions.ModelKey"/>, else the file
/// name; <c>SourceFormat</c> is <c>nwc</c>; <c>Application</c> is the loader plugin after its last <c>:</c> (for example
/// <c>lcldrevit</c>, or <c>nwexportrevit</c> for the Revit NWC exporter); <c>CreatedAt</c> is the source timestamp in UTC; <c>SourceLengthUnit</c> is <c>ft</c> when the unit used is feet.
/// </remarks>
public static partial class NwcSceneReader
{
    private static readonly string Producer = "NwcIO.Scene "
        + typeof(NwcSceneReader).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    private const int MaxModels = 100_000;   // models in one scene, linked placements included

    /// <summary>Reads the model file at <paramref name="path"/> with <see cref="NwcDocument.Open(string, NwcReaderOptions?)"/> and converts it.</summary>
    /// <param name="path">The model file.</param>
    /// <param name="options">Conversion options; null uses the defaults.</param>
    /// <returns>The scene with a report of the conversion.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> or <see cref="NwcSceneOptions.ModelKey"/> is empty.</exception>
    public static NwcSceneResult Read(string path, NwcSceneOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string key = options?.ModelKey ?? Path.GetFileName(path);
        if (key.Length == 0)
        {
            throw new ArgumentException("NwcSceneOptions.ModelKey must not be empty; leave it null to use the file name.", nameof(options));
        }

        return Convert(NwcDocument.Open(path), key, path, options);
    }

    /// <summary>
    /// Converts <paramref name="document"/>, which has no file name, so <see cref="NwcSceneOptions.ModelKey"/> is required.
    /// Give a document opened from a model file with the default <see cref="NwcReaderOptions"/>. With
    /// <see cref="NwcReaderOptions.ReadPropertyRecords"/>, <see cref="NwcReaderOptions.ReadMeshes"/> or
    /// <see cref="NwcReaderOptions.ReadMaterials"/> off the scene lacks property sets and levels, geometry, or materials, without a
    /// diagnostic (the document does not record its options, so the loss happened before the conversion and cannot be reported);
    /// a document not read through the file's DbCache directory has meshes without tree nodes and properties outside tabs, both
    /// reported and left out.
    /// </summary>
    /// <param name="document">The document, for example from <see cref="NwcDocument.Open(Stream, NwcReaderOptions?, string?)"/>.</param>
    /// <param name="options">Conversion options with <see cref="NwcSceneOptions.ModelKey"/>.</param>
    /// <returns>The scene with a report of the conversion.</returns>
    /// <exception cref="ArgumentException">
    /// <see cref="NwcSceneOptions.ModelKey"/> is null or empty, or the document has no scene tree and
    /// <see cref="NwcSceneOptions.PreserveGeometry"/> is disabled.
    /// </exception>
    /// <exception cref="InvalidDataException">The linked placements would make the scene hold more than 100,000 models.</exception>
    public static NwcSceneResult Read(NwcDocument document, NwcSceneOptions options)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrEmpty(options.ModelKey))
        {
            throw new ArgumentException("A document converted from memory needs NwcSceneOptions.ModelKey.", nameof(options));
        }

        if (document.RootNode is null && !options.PreserveGeometry)
        {
            throw new ArgumentException("The document has no scene tree: open it with NwcReaderOptions.BuildSceneTree on.", nameof(document));
        }

        return Convert(document, options.ModelKey, null, options);
    }

    /// <summary>
    /// Converts every model file of an assembly into one scene, with one <see cref="SceneModel"/> per document.
    /// Keys come from the source file name and are de-duplicated with a numeric suffix. The .nwf document itself
    /// is skipped when the assembly has component models; its saved cameras are kept in the scene, without its
    /// visibility, section or appearance state.
    /// </summary>
    /// <param name="assembly">The federated assembly or opened .nwf file.</param>
    /// <param name="options">Conversion options; <see cref="NwcSceneOptions.ModelKey"/> names the first converted model.</param>
    /// <returns>The scene with a report of the conversion.</returns>
    /// <exception cref="ArgumentException">The assembly has no models, or a model has no scene tree.</exception>
    /// <exception cref="InvalidDataException">The documents and their linked placements together would make the scene hold more than 100,000 models.</exception>
    public static NwcSceneResult Read(NwcAssembly assembly, NwcSceneOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        if (assembly.Models.Count == 0)
        {
            throw new ArgumentException("The assembly has no models.", nameof(assembly));
        }

        var documents = assembly.Models.Count > 1
            ? assembly.Models
                .Where(d => !string.Equals(Path.GetExtension(DocumentPath(d) ?? string.Empty), ".nwf", StringComparison.OrdinalIgnoreCase))
                .ToList()
            : assembly.Models.ToList();
        if (documents.Count == 0)
        {
            documents = assembly.Models.ToList();
        }

        // Shells left out of the drawable models: they keep their saved cameras, but no other state.
        var shells = assembly.Models.Except(documents).ToList();

        var scene = new SceneDocument { Title = assembly.Name };
        var diagnostics = new List<SceneDiagnostic>();
        var reviews = new Dictionary<SceneViewpoint, NwcSceneViewpointReview>();
        var initiallyHidden = new List<long>();
        int remainingReviewEntries = options?.MaxViewpointReviewEntries ?? NwcSceneOptions.DefaultMaxViewpointReviewEntries;
        int elementCount = 0;
        int elementsWithGeometry = 0;
        NwcLengthUnit? commonUnit = null;
        bool mixedUnits = false;
        var usedKeys = new HashSet<string>(StringComparer.Ordinal);
        var nextSuffix = new Dictionary<string, int>(StringComparer.Ordinal);

        for (int i = 0; i < documents.Count; i++)
        {
            var document = documents[i];
            string key = ModelKey(document, i, options, usedKeys, nextSuffix);
            if (document.RootNode is null && options?.PreserveGeometry != true)
            {
                throw new ArgumentException(
                    $"Model '{key}' has no scene tree: open it with NwcReaderOptions.BuildSceneTree on.",
                    nameof(assembly));
            }

            var result = ConvertInto(scene, document, key, document.GetLoadedPath(), options, modelId: scene.Models.Count + 1, usedKeys, nextSuffix, ref remainingReviewEntries);
            foreach (var (view, review) in result.ViewpointReviews) reviews.Add(view, review);
            initiallyHidden.AddRange(result.InitiallyHiddenElementIds);
            diagnostics.AddRange(result.Diagnostics.Select(d => new SceneDiagnostic(
                d.Severity,
                d.Code,
                $"{key}: {d.Message}",
                d.SourceId)));
            elementCount += result.ElementCount;
            elementsWithGeometry += result.ElementsWithGeometry;

            var unit = options?.LengthUnit ?? document.LengthUnit;
            if (commonUnit is null)
            {
                commonUnit = unit;
            }
            else if (commonUnit != unit)
            {
                mixedUnits = true;
            }
        }

        double? fallbackViewScale = mixedUnits ? null
            : (commonUnit ?? NwcLengthUnit.Unknown).GetMetresPerUnit() ?? (options?.PreserveGeometry == true ? 1.0 : null);
        AddFederationViewpoints(scene, shells, options?.LengthUnit, fallbackViewScale, diagnostics);

        // References OpenNwf could not load: the scene holds nothing of them (the .nwf shell's own xrefs-skipped is not reported).
        if (assembly.UnresolvedXRefs.Count > 0)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "xrefs-unresolved",
                $"{assembly.UnresolvedXRefs.Count} external references were not found on disk, so their models are missing from the scene: {XRefNames(assembly.UnresolvedXRefs)}."));
        }

        if (assembly.SkippedXRefs.Count > 0)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "xrefs-not-loaded",
                $"{assembly.SkippedXRefs.Count} external references are files other than .nwc and .nwd and were not loaded, so the scene holds none of their content: {XRefNames(assembly.SkippedXRefs)}."));
        }

        return new NwcSceneResult
        {
            Document = scene,
            Diagnostics = diagnostics,
            ViewpointReviews = reviews,
            InitiallyHiddenElementIds = initiallyHidden,
            ElementCount = elementCount,
            ElementsWithGeometry = elementsWithGeometry,
            GeometryCount = scene.Geometries.Count,
            InstanceCount = scene.Instances.Count,
            LengthUnit = mixedUnits ? NwcLengthUnit.Unknown : commonUnit ?? NwcLengthUnit.Unknown,
            MetresPerUnit = mixedUnits ? null : (commonUnit ?? NwcLengthUnit.Unknown).GetMetresPerUnit(),
        };
    }

    // The first five effective paths, then the count of the rest.
    private static string XRefNames(IReadOnlyList<NwcXRef> references) =>
        string.Join(", ", references.Take(5).Select(r => r.EffectivePath)) + (references.Count > 5 ? $" and {references.Count - 5} more" : "");

    // A federation's .nwf shell draws nothing, but its saved cameras belong to the federation. Its visibility, section and
    // appearance state is not applied to the component models, so those views carry no review state.
    private static void AddFederationViewpoints(
        SceneDocument scene,
        IReadOnlyList<NwcDocument> shells,
        NwcLengthUnit? lengthUnitOverride,
        double? fallbackViewScale,
        List<SceneDiagnostic> diagnostics)
    {
        int kept = 0;
        int skipped = 0;
        foreach (var shell in shells)
        {
            var metresPerUnit = (lengthUnitOverride ?? shell.LengthUnit).GetMetresPerUnit() ?? fallbackViewScale;
            foreach (var saved in shell.SavedViewpoints)
            {
                if (metresPerUnit is double metres && TryMapViewpoint(saved, metres, out var viewpoint))
                {
                    scene.Viewpoints.Add(viewpoint);
                    kept++;
                }
                else
                {
                    skipped++;
                }
            }
        }

        if (skipped > 0)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "viewpoints-skipped",
                FormattableString.Invariant($"{skipped} saved viewpoints of the federation document could not be converted.")));
        }

        if (kept > 0)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Info, "federation-viewpoints-cameras-only",
                FormattableString.Invariant($"{kept} saved viewpoints of the federation document keep their cameras only; its visibility, section and appearance state is not applied.")));
        }
    }

    private static string? DocumentPath(NwcDocument document) =>
        document.GetLoadedPath() ?? document.FileInfo.SourcePath;

    private static string ModelKey(
        NwcDocument document,
        int index,
        NwcSceneOptions? options,
        HashSet<string> used,
        Dictionary<string, int> nextSuffix)
    {
        string candidate = options?.ModelKey is { Length: > 0 } key && index == 0
            ? key
            : Path.GetFileName(DocumentPath(document) ?? string.Empty);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = $"Model_{index + 1}";
        }

        return UniqueModelKey(candidate, used, nextSuffix);
    }

    private static string UniqueModelKey(
        string candidate,
        HashSet<string> used,
        Dictionary<string, int> nextSuffix)
    {
        if (used.Add(candidate))
        {
            return candidate;
        }

        int suffix = nextSuffix.TryGetValue(candidate, out int next) ? next : 2;
        string unique;
        do
        {
            unique = $"{candidate}#{suffix++}";
        }
        while (!used.Add(unique));

        nextSuffix[candidate] = suffix;
        return unique;
    }

    private static NwcSceneResult Convert(NwcDocument document, string key, string? path, NwcSceneOptions? options)
    {
        var scene = new SceneDocument { Title = key };
        int remainingReviewEntries = options?.MaxViewpointReviewEntries ?? NwcSceneOptions.DefaultMaxViewpointReviewEntries;
        return ConvertInto(scene, document, key, path, options, modelId: 1,
            new HashSet<string>(StringComparer.Ordinal), new Dictionary<string, int>(StringComparer.Ordinal), ref remainingReviewEntries);
    }

    private static NwcSceneResult ConvertInto(
        SceneDocument scene,
        NwcDocument document,
        string key,
        string? path,
        NwcSceneOptions? options,
        int modelId,
        HashSet<string> usedKeys,
        Dictionary<string, int> nextSuffix,
        ref int remainingReviewEntries)
    {
        var unit = options?.LengthUnit ?? document.LengthUnit;
        string? loader = document.FileInfo.LoaderPlugin;
        usedKeys.Add(key);
        scene.Models.Add(new SceneModel
        {
            Id = modelId,
            Key = key,
            Name = key,
            Path = path,
            SourceFormat = "nwc",
            Producer = Producer,
            SourceLengthUnit = unit.GetSymbol(),
            Application = loader?[(loader.LastIndexOf(':') + 1)..],
            CreatedAt = document.FileInfo.SourceTimestampUtc?.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        });

        var root = document.RootNode ?? new NwcNode { Id = 0, Name = key, Class = "Model" };

        // Element ids are preorder indices in the order of the walk below; NwcNode.Id is one only on the strict path (a file read
        // without its DbCache directory keeps stored ints, which can repeat).
        var ids = new Dictionary<NwcNode, long>(ReferenceEqualityComparer.Instance);
        long elementIdBase = scene.Elements.Count;
        var order = new Stack<NwcNode>();
        order.Push(root);
        while (order.TryPop(out var next))
        {
            ids[next] = elementIdBase + ids.Count;
            for (int i = next.Children.Count - 1; i >= 0; i--)
            {
                order.Push(next.Children[i]);
            }
        }

        double? metresPerUnit = unit.GetMetresPerUnit();
        var diagnostics = new List<SceneDiagnostic>();
        List<SceneElement>? unbound = options?.PreserveGeometry == true ? [] : null;
        // PreserveGeometry keeps source coordinates when the unit is unknown: use the same scale for geometry and saved views.
        double? scale = metresPerUnit ?? (unbound is null ? null : 1.0);
        HashSet<NwcNode> placed;
        if (scale is double metres)
        {
            placed = AddGeometry(document, scene, metres, ids, diagnostics, unbound, modelId);
            if (metresPerUnit is null)
            {
                diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "unit-unknown",
                    "The length unit is unknown. Geometry uses unscaled source coordinates; drawing measurements are in source units."));
            }
        }
        else
        {
            placed = [];
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "unit-unknown",
                $"The length unit is unknown (loader {loader ?? "none"}): geometry, grid lines and length, area, volume and angle values are left out. Set NwcSceneOptions.LengthUnit to convert them."));
        }

        bool revit = document.IsRevitSource;
        var levelElementIds = revit ? LevelElementIds(root) : [];
        var levelElevations = revit ? LevelElevations(root, metresPerUnit) : new Dictionary<string, double>(StringComparer.Ordinal);
        int elementCount = 0;
        int leavesOutsideElements = 0;
        int elementsWithGeometry = 0;
        int nodesWithPropertiesOutsideTabs = 0;
        int propertyValuesSkipped = 0;
        var tabSets = new Dictionary<NwcPropertyTab, int?>(ReferenceEqualityComparer.Instance);
        var lineMeshes = new Dictionary<NwcNode, List<NwcMesh>>(ReferenceEqualityComparer.Instance);   // by element
        if (revit && metresPerUnit is not null)
        {
            foreach (var mesh in document.Meshes)
            {
                if (mesh.LineIndices.Count > 0 && mesh.Node?.Element is { } owner)
                {
                    (lineMeshes.TryGetValue(owner, out var list) ? list : lineMeshes[owner] = []).Add(mesh);
                }
            }
        }

        // Each item carries the names at depth 2 and 4 on its path and the depth of the node's element, for Category and TypeName.
        var pending = new Stack<(NwcNode Node, NwcNode? Parent, int Depth, int? LevelId, int ElementDepth, string AtDepth2, string AtDepth4, int ModelId, int? LinkModelId)>();
        pending.Push((root, null, 0, null, 0, "", "", modelId, null));
        while (pending.TryPop(out var item))
        {
            var (node, parent, depth, levelId, elementDepth, atDepth2, atDepth4, nodeModelId, linkModelId) = item;
            atDepth2 = depth == 2 ? node.Name : atDepth2;
            atDepth4 = depth == 4 ? node.Name : atDepth4;

            // A part keeps the depth of its element (an ancestor); an element, the second node of a pair (a sibling of its element)
            // and a node outside elements take their own.
            if (node.Element is null || node.Element == node || node.Element != parent?.Element)
            {
                elementDepth = depth;
            }

            bool isLinkRoot = false;
            if ((node.IsLinkRoot || node.IsLinkPlacement) && parent is not null && linkModelId is null)
            {
                if (scene.Models.Count >= MaxModels)
                {
                    throw new InvalidDataException($"The scene would need more than {MaxModels} models.");
                }

                nodeModelId = scene.Models.Count + 1;
                string linkKey = UniqueModelKey(
                    string.IsNullOrWhiteSpace(node.Name) ? $"Link_{nodeModelId}" : node.Name,
                    usedKeys,
                    nextSuffix);
                linkModelId = nodeModelId;
                isLinkRoot = true;
                scene.Models.Add(new SceneModel
                {
                    Id = nodeModelId,
                    Key = linkKey,
                    Name = linkKey,
                    Path = null,
                    SourceFormat = "nwc",
                    Producer = Producer,
                    SourceLengthUnit = unit.GetSymbol(),
                    Application = loader?[(loader.LastIndexOf(':') + 1)..],
                    CreatedAt = document.FileInfo.SourceTimestampUtc?.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                });
                levelId = null;
            }
            else if (linkModelId is int enclosingLink)
            {
                nodeModelId = enclosingLink;
            }

            SceneNodeKind kind;
            if (isLinkRoot)
            {
                kind = SceneNodeKind.Model;
            }
            else if (parent is null)
            {
                kind = SceneNodeKind.Model;
            }
            else if (depth == 1 && IsLevel(node, levelElementIds))
            {
                kind = SceneNodeKind.Level;
                levelId = scene.Levels.Count + 1;
                string? levelElementId = LevelElementId(node, levelElementIds);
                scene.Levels.Add(new SceneLevel
                {
                    Id = levelId.Value,
                    ModelId = nodeModelId,
                    Name = node.Name,
                    Elevation = levelElementId is not null && levelElevations.TryGetValue(levelElementId, out double elevation)
                        ? elevation
                        : null,
                });
            }
            else if (node.IsElement || node.Element is not null)
            {
                kind = SceneNodeKind.Element;
            }
            else if (node.Children.Count == 0 && node.Tag != 53)
            {
                kind = SceneNodeKind.Element;
                leavesOutsideElements++;
                elementsWithGeometry += placed.Contains(node) ? 1 : 0;
            }
            else
            {
                kind = SceneNodeKind.Group;
            }

            if (node.IsElement)
            {
                if (metresPerUnit is double m && lineMeshes.TryGetValue(node, out var meshes) && IsGrid(node) && GridLine(node, meshes, m) is { } gridLine)
                {
                    var gridSystem = scene.Grids.FirstOrDefault(g => g.ModelId == nodeModelId);
                    if (gridSystem is null)
                    {
                        gridSystem = new SceneGridSystem { ModelId = nodeModelId, Name = "Grids" };
                        scene.Grids.Add(gridSystem);
                    }

                    gridSystem.Lines.Add(gridLine);
                }
            }

            if (node.IsElement || node.IsLinkPlacement)
            {
                elementCount++;
                elementsWithGeometry += placed.Contains(node) ? 1 : 0;
            }

            if (node.PropertyTabs.Count == 0 && node.Properties.Count > 0)
            {
                nodesWithPropertiesOutsideTabs++;
            }

            // Category is the name at depth 2 on the path from the root (depth 0) to the element; TypeName the name at depth 4 when
            // the element is at depth 5. The element's path shares the node's names except its own, at depth 2 for a pair's second node.
            var (category, typeName) = !revit || kind != SceneNodeKind.Element ? ("", "")
                : (elementDepth == 2 ? (node.Element ?? node).Name : elementDepth > 2 ? atDepth2 : "", elementDepth == 5 ? atDepth4 : "");

            // The second node of a sibling pair is a part of the first. A linked placement is a model root.
            long? parentId = node.IsLinkPlacement ? null
                : parent is null ? null
                : node.Element is { } owner && owner != node && owner != parent.Element ? ids.TryGetValue(owner, out long o) ? o : ids[parent] : ids[parent];
            scene.Elements.Add(new SceneElement
            {
                Id = ids[node],
                ModelId = nodeModelId,
                ParentId = parentId,
                Kind = kind,
                Name = node.Name,
                SourceId = node.IsElement || node.IsLinkPlacement ? (node.Element ?? node).ElementGuid?.ToString("D") : null,
                IfcGuid = node.IsElement || node.IsLinkPlacement ? (node.Element ?? node).IfcGlobalId : null,
                Category = category,
                TypeName = typeName,
                LevelId = levelId,
                PropertySetIds = PropertySetIds(node, scene, tabSets, unit, ref propertyValuesSkipped),
            });

            for (int i = node.Children.Count - 1; i >= 0; i--)
            {
                pending.Push((node.Children[i], node, depth + 1, levelId, elementDepth, atDepth2, atDepth4, nodeModelId, linkModelId));
            }
        }

        if (leavesOutsideElements > 0)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Info, "no-source-id",
                $"{leavesOutsideElements} leaf nodes outside any Revit element have no SourceId: they cannot be identified outside this scene."));
        }

        if (nodesWithPropertiesOutsideTabs > 0)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "properties-outside-tabs",
                $"{nodesWithPropertiesOutsideTabs} nodes carry properties outside property tabs (the file was not read through its DbCache directory); they are not in the scene."));
        }

        if (unbound is { Count: > 0 })
        {
            scene.Elements.AddRange(unbound);
            elementCount += unbound.Count;
            elementsWithGeometry += unbound.Count;
        }

        int skippedViewpoints = 0;
        int approximatedViewpoints = 0;
        int viewpointContentSkipped = 0;
        int overridesSkipped = 0;
        var reviews = new Dictionary<SceneViewpoint, NwcSceneViewpointReview>();
        var initiallyHidden = HiddenElements(document.RootNode, ids, null, int.MaxValue)!;
        if (scale is double viewpointMetres)
        {
            foreach (var saved in document.SavedViewpoints)
            {
                if (TryMapViewpoint(saved, viewpointMetres, out var viewpoint))
                {
                    scene.Viewpoints.Add(viewpoint);
                    if (saved.HasSectionState || saved.SectionPlanes.Count > 0 || saved.SectionBox is not null ||
                        saved.HiddenNodeIds is not null || saved.AppearanceOverrides is not null)
                    {
                        var hidden = saved.HiddenNodeIds is { } hiddenNodes
                            ? HiddenElements(document.RootNode, ids, hiddenNodes.ToHashSet(), remainingReviewEntries) : null;
                        var appearance = saved.AppearanceOverrides is { } look
                            ? ids.Where(pair => look.ContainsKey(pair.Key.Id)).ToDictionary(pair => pair.Value, pair => look[pair.Key.Id]) : null;
                        int entries = (hidden?.Count ?? 0) + (appearance?.Count ?? 0);
                        if ((hidden is null && saved.HiddenNodeIds is not null) || entries > remainingReviewEntries)
                        {
                            // Half of the overrides would show a state the file does not have.
                            (hidden, appearance) = (null, null);
                            overridesSkipped++;
                        }
                        else
                        {
                            remainingReviewEntries -= entries;
                        }

                        reviews.Add(viewpoint, new(saved, viewpointMetres, hidden, appearance)
                        {
                            SourceModelId = modelId,
                            LastSourceModelId = scene.Models[^1].Id,
                        });
                    }
                    if (saved.IsCameraApproximated)
                    {
                        approximatedViewpoints++;
                    }

                    if (saved.Redlines.Count > 0 || saved.Comments.Count > 0)
                    {
                        viewpointContentSkipped++;
                    }
                }
                else
                {
                    skippedViewpoints++;
                }
            }
        }
        else
        {
            skippedViewpoints = document.SavedViewpoints.Count;
        }

        bool unreadSavedViews = document.Diagnostics.Any(diagnostic => diagnostic.Code == "saved-views-unreadable");
        if (skippedViewpoints > 0 || unreadSavedViews)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "viewpoints-skipped",
                skippedViewpoints > 0
                    ? FormattableString.Invariant($"{skippedViewpoints} saved viewpoints could not be converted.")
                    : "Saved viewpoints could not be read from this file."));
        }

        if (approximatedViewpoints > 0)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Info, "viewpoint-camera-approximated",
                FormattableString.Invariant($"{approximatedViewpoints} saved viewpoints have approximated camera parameters: the file does not store a decoded field of view, projection and far distance.")));
        }

        if (viewpointContentSkipped > 0)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Info, "viewpoint-content-skipped",
                FormattableString.Invariant($"{viewpointContentSkipped} saved viewpoints carry redlines or comments that are not converted.")));
        }

        if (overridesSkipped > 0)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "viewpoint-overrides-skipped",
                FormattableString.Invariant($"{overridesSkipped} saved viewpoints are without their visibility and appearance overrides: the scene would exceed NwcSceneOptions.MaxViewpointReviewEntries.")));
        }

        foreach (var reviewDiagnostic in document.Diagnostics.Where(d => d.Code is "document-visibility-unreadable" or "saved-view-overrides-unreadable" or "saved-view-section-unreadable"))
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, reviewDiagnostic.Code, reviewDiagnostic.Message));
        }

        if (document.XRefs is { References.Count: > 0 } xRefs)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "xrefs-skipped",
                $"The document lists {xRefs.References.Count} external references (the models a .nwf file refers to): they are not loaded, so the scene holds none of their content."));
        }

        if (document.SelectionSets.Count > 0)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "selection-sets-skipped", "Selection sets and search sets are not converted."));
        }

        if (document.TimeLiner is not null)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "timeliner-skipped", "The TimeLiner schedule is not converted."));
        }

        ReportLegacyClashTests(document, diagnostics);

        if (propertyValuesSkipped > 0)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Info, "properties-skipped",
                $"{propertyValuesSkipped} property values are not in the scene: they have no text, an unknown value type, or numeric text that is not a finite number."));
        }

        return new NwcSceneResult
        {
            Document = scene,
            Diagnostics = diagnostics,
            ViewpointReviews = reviews,
            InitiallyHiddenElementIds = initiallyHidden,
            ElementCount = elementCount + leavesOutsideElements,
            ElementsWithGeometry = elementsWithGeometry,
            GeometryCount = scene.Geometries.Count,
            InstanceCount = scene.Instances.Count,
            LengthUnit = unit,
            MetresPerUnit = metresPerUnit,
        };
    }

    static partial void ReportLegacyClashTests(NwcDocument document, List<SceneDiagnostic> diagnostics);

    // Null when more than limit elements are hidden.
    private static List<long>? HiddenElements(NwcNode? root, Dictionary<NwcNode, long> ids, HashSet<int>? saved, int limit)
    {
        var hidden = new List<long>();
        if (root is null || saved is { Count: 0 }) return hidden;
        var pending = new Stack<(NwcNode Node, bool Hidden)>([(root, false)]);
        while (pending.TryPop(out var entry))
        {
            var (node, ancestorHidden) = entry;
            bool isHidden = ancestorHidden || (saved?.Contains(node.Id) ?? node.IsHidden);
            if (isHidden && ids.TryGetValue(node, out long id))
            {
                if (hidden.Count == limit) return null;
                hidden.Add(id);
            }

            foreach (var child in node.Children) pending.Push((child, isHidden));
        }
        return hidden;
    }

    // OST_Grids (-2000220) in the element's own LcRevitData_Element tab.
    private static bool IsGrid(NwcNode node) =>
        node.PropertyTabs.Any(t => t.InternalName == "LcRevitData_Element"
            && t.Properties.Any(p => p.InternalName == "LcRevitPropertyElementCategoryId" && p.Value == "-2000220"));

    private static bool TryMapViewpoint(
        NwcSavedViewpoint saved,
        double metresPerUnit,
        out SceneViewpoint viewpoint)
    {
        var camera = saved.Camera;
        if (!IsFinite(camera.Position) || !IsFinite(camera.Target) || !IsFinite(camera.Up) ||
            !double.IsFinite(camera.FieldOfView) || camera.FieldOfView <= 0 || camera.FieldOfView >= 180 ||
            !double.IsFinite(camera.AspectRatio) || camera.AspectRatio <= 0 ||
            !double.IsFinite(camera.NearDistance) || !double.IsFinite(camera.FarDistance))
        {
            viewpoint = null!;
            return false;
        }

        viewpoint = new SceneViewpoint
        {
            Id = saved.Id?.ToString(),
            Name = saved.Name,
            Camera = new SceneCamera
            {
                Position = ToScene(camera.Position, metresPerUnit),
                Target = ToScene(camera.Target, metresPerUnit),
                // Up is a direction, not a length: only position, target and clip distances scale.
                Up = new IOScene.Vector3d(camera.Up.X, camera.Up.Y, camera.Up.Z),
                FieldOfView = camera.FieldOfView * Math.PI / 180.0,
                AspectRatio = camera.AspectRatio,
                NearDistance = camera.NearDistance * metresPerUnit,
                FarDistance = camera.FarDistance * metresPerUnit,
                Projection = camera.Projection == NwcCameraProjection.Orthographic
                    ? SceneProjection.Orthographic
                    : SceneProjection.Perspective,
            },
        };
        return true;
    }

    private static IOScene.Vector3d ToScene(NwcIO.Model.Vector3d value, double metresPerUnit) =>
        new(value.X * metresPerUnit, value.Y * metresPerUnit, value.Z * metresPerUnit);

    private static bool IsFinite(NwcIO.Model.Vector3d value) =>
        double.IsFinite(value.X) && double.IsFinite(value.Y) && double.IsFinite(value.Z);

    // The level's LcRevitId tab names its element id; the matching LcRevitData_Parameter tab holds the elevation.
    private static string? LevelElementId(NwcNode node, HashSet<string> levelElementIds) =>
        node.PropertyTabs
            .Where(t => t.InternalName == "LcRevitId")
            .SelectMany(t => t.Properties)
            .Select(p => p.Value)
            .FirstOrDefault(v => v is not null && levelElementIds.Contains(v));

    private static Dictionary<string, double> LevelElevations(NwcNode root, double? metresPerUnit)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (metresPerUnit is not double metres)
        {
            return result;
        }

        var pending = new Stack<NwcNode>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            foreach (var tab in node.PropertyTabs)
            {
                if (tab.InternalName != "LcRevitData_Parameter")
                {
                    continue;
                }

                string? id = null;
                double? elevation = null;
                foreach (var property in tab.Properties)
                {
                    if (property.InternalName == "LcRevitPropertyElementId" && property.Value is { } value)
                    {
                        id = value;
                    }
                    else if (property.InternalName == "lcldrevit_parameter_-1007102" &&
                             property.ValueType == 6 &&
                             double.TryParse(property.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                    {
                        elevation = parsed;
                    }
                }

                if (id is not null && elevation is double e && double.IsFinite(e * metres))
                {
                    result[id] = e * metres;
                }
            }

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }
        return result;
    }

    // A grid is a line only when it has one line mesh of one segment that is horizontal within 1e-6 m; otherwise it stays an element.
    private static SceneGridLine? GridLine(NwcNode node, List<NwcMesh> meshes, double metresPerUnit)
    {
        if (meshes.Count != 1 || meshes[0].LineIndices.Count != 2)
        {
            return null;
        }

        var world = meshes[0].GetWorldVertices();
        var a = world[meshes[0].LineIndices[0]];
        var b = world[meshes[0].LineIndices[1]];
        var start = new Vector3d(a.X, a.Y, a.Z) * metresPerUnit;
        var end = new Vector3d(b.X, b.Y, b.Z) * metresPerUnit;
        return Math.Abs(start.Z - end.Z) <= 1e-6
            ? new SceneGridLine { Name = node.Name, Start = start, End = end, Elevation = start.Z }
            : null;
    }

    // The LcRevitPropertyElementId values of every LcRevitData_Parameter tab of category OST_Levels (-2000240): the element ids of the levels.
    private static HashSet<string> LevelElementIds(NwcNode root)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<NwcNode>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            foreach (var tab in node.PropertyTabs)
            {
                if (tab.InternalName == "LcRevitData_Parameter"
                    && tab.Properties.Any(p => p.InternalName == "LcRevitPropertyElementCategoryId" && p.Value == "-2000240"))
                {
                    foreach (var p in tab.Properties)
                    {
                        if (p.InternalName == "LcRevitPropertyElementId" && p.Value is { } id)
                        {
                            ids.Add(id);
                        }
                    }
                }
            }

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }

        return ids;
    }

    // A layer is a level when its LcRevitId tab holds the element id of a level.
    private static bool IsLevel(NwcNode node, HashSet<string> levelElementIds) =>
        node.PropertyTabs.Any(t => t.InternalName == "LcRevitId" && t.Properties.Any(p => p.Value is { } id && levelElementIds.Contains(id)));
}
