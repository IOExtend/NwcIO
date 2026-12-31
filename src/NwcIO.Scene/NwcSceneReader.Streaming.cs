using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using IOScene;
using NwcIO.Model;

namespace NwcIO.Scene;

public static partial class NwcSceneReader
{
    private const int PropertyBatch = 4096;   // elements

    /// <summary>
    /// Reads a model that is too large to hold in memory, for a viewer: the geometry stays in <paramref name="scratch"/>, and the
    /// property sets go to <paramref name="onProperties"/> while the tree is read.
    /// </summary>
    /// <remarks>
    /// The scene differs from the one of <see cref="Read(NwcDocument, NwcSceneOptions)"/>. It has only the elements with geometry and
    /// the elements that own them, with the same ids and without property sets (those go to <paramref name="onProperties"/>). A
    /// placed element's <see cref="SceneElement.ParentId"/> is its owner; the other elements have no parent. There are no grids, and
    /// one model also for a file with linked placements, whose elements get the level of the layer above the link and no source ID at a later placement. The result has no viewpoint reviews and no initially hidden elements.
    /// The lists of its geometries read from <paramref name="scratch"/>, so keep that stream open while the scene is used and
    /// do not use the scene from several threads. The diagnostics include those of the file reader.
    /// A file without a DbCache tree is not read in parts: it gives the scene of an ordinary read, which also goes to <paramref name="onProperties"/>.
    /// </remarks>
    /// <param name="stream">A seekable stream with a model file.</param>
    /// <param name="options">Conversion options with <see cref="NwcSceneOptions.ModelKey"/>.
    /// <see cref="NwcSceneOptions.PreserveGeometry"/> only keeps the source coordinates of an unknown unit.</param>
    /// <param name="scratch">An empty, readable, writable and seekable stream. The caller owns it.</param>
    /// <param name="onProperties">Receives documents with the next elements, their ids and names, and the property sets they refer to.
    /// The ids of the sets are local to one document.</param>
    /// <param name="progress">Receives the phases of <see cref="NwcDocument.Open(Stream, NwcReaderOptions?, string?, IProgress{NwcProgress}?, CancellationToken)"/>.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The scene with a report of the conversion.</returns>
    /// <exception cref="ArgumentException"><see cref="NwcSceneOptions.ModelKey"/> is null or empty, or the scratch stream cannot be used.</exception>
    /// <exception cref="InvalidDataException">The file is damaged, or its inflated streams exceed <see cref="NwcSceneOptions.MaxTotalDecompressedBytes"/>.</exception>
    public static NwcSceneResult ReadLarge(Stream stream, NwcSceneOptions options, Stream scratch, Action<SceneDocument> onProperties,
        IProgress<NwcProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(scratch);
        ArgumentNullException.ThrowIfNull(onProperties);
        if (string.IsNullOrEmpty(options.ModelKey))
        {
            throw new ArgumentException("A document read from a stream needs NwcSceneOptions.ModelKey.", nameof(options));
        }

        if (scratch == stream || !scratch.CanRead || !scratch.CanWrite || !scratch.CanSeek || scratch.Length != 0)
        {
            throw new ArgumentException("Use a separate, empty, readable, writable and seekable stream.", nameof(scratch));
        }

        var reader = new LargeModelReader(options, scratch, onProperties);
        var document = NwcDocument.Open(stream, new NwcReaderOptions
        {
            KeepStreamCatalog = false,
            // The occurrence reader needs only the tabs; the flat scan would hold every property record before the first placement.
            ReadFlatPropertyRecords = false,
            // Property-set streams stay inflated until they are delivered, so the cap bounds the memory they can take.
            MaxTotalDecompressedBytes = options.MaxTotalDecompressedBytes,
            ReadSelectionSets = false,
            ReadTimeLiner = false,
            LengthUnit = options.LengthUnit,
            PlacementScratch = scratch,
            OnMeshPlacement = reader.Place,
            OnNodeOccurrence = reader.Visit,
        }, options.ModelKey, progress, cancellationToken);
        return reader.Finish(document);
    }

    private sealed class LargeModelReader(NwcSceneOptions options, Stream scratch, Action<SceneDocument> onProperties)
    {
        // What the nodes below need of a node on the current path. Layer is the index of its depth-1 node in _layers, or -1.
        // Owner is the element's own row data when the node is an element, so a placed node below it can write that row.
        private readonly record struct Step(int Id, int? ElementId, int ElementDepth, string AtDepth2, string AtDepth4, int Layer,
            PendingOwner? Owner);

        // An element's row, written only when a placed node below it refers to it. Its property tabs stay referenced
        // only while the element is on the path.
        private sealed class PendingOwner(int id, string name, string? sourceId, string? ifcGuid, string category, string typeName,
            int? levelId, IReadOnlyList<NwcPropertyTab> tabs)
        {
            public int Id { get; } = id;
            public string Name { get; } = name;
            public string? SourceId { get; } = sourceId;
            public string? IfcGuid { get; } = ifcGuid;
            public string Category { get; } = category;
            public string TypeName { get; } = typeName;
            public int? LevelId { get; } = levelId;
            public IReadOnlyList<NwcPropertyTab> Tabs { get; } = tabs;
            public bool Emitted { get; set; }
        }

        private readonly SceneDocument _scene = new() { Title = options.ModelKey! };
        private readonly List<SceneDiagnostic> _diagnostics = [];
        private readonly HashSet<int> _placed = [];
        private readonly List<Step> _path = [];
        private readonly List<(string Name, List<string> Ids)> _layers = [];
        private readonly Dictionary<int, (string Name, string? IfcGuid)> _elements = [];   // for their later placements
        private readonly HashSet<string> _levelElementIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, double> _levelElevations = new(StringComparer.Ordinal);   // in the unit of the file
        private readonly Dictionary<NwcPropertyTab, int?> _tabSets = new(ReferenceEqualityComparer.Instance);
        private SceneDocument _batch = new();
        private PlacementWriter? _placements;
        private NwcLengthUnit _unit;
        private double? _metresPerUnit;
        private int _valuesSkipped;
        private bool _hasTree;

        public void Place(int leafId, NwcMesh mesh, NwcLengthUnit unit)
        {
            if (_placements is null)
            {
                _unit = unit;
                _metresPerUnit = unit.GetMetresPerUnit();
                _placements = new PlacementWriter(_scene, _metresPerUnit ?? 1.0, _diagnostics);
            }

            if (_metresPerUnit is null && !options.PreserveGeometry)
            {
                return;
            }

            int stored = _scene.Geometries.Count;
            if (_placements.Geometries(mesh, null) is not { } groups)
            {
                return;
            }

            for (; stored < _scene.Geometries.Count; stored++)
            {
                var geometry = _scene.Geometries[stored];
                geometry.Vertices = Store(geometry.Vertices);
                geometry.Indices = Store(geometry.Indices);
                geometry.Normals = geometry.Normals is { } normals ? Store(normals) : null;
            }

            _placements.Place(mesh, groups, leafId);
            _placed.Add(leafId);
        }

        public void Visit(NwcNodeOccurrence node)
        {
            _hasTree = true;
            while (_path.Count > 0 && _path[^1].Id != node.ParentId)
            {
                _path.RemoveAt(_path.Count - 1);
            }

            int depth = _path.Count;
            var parent = depth > 0 ? _path[^1] : new Step(-1, null, 0, "", "", -1, null);
            foreach (var tab in node.PropertyTabs)
            {
                AddLevelElementIds(tab, _levelElementIds);
                AddLevelElevation(tab, 1.0, _levelElevations);   // Finish converts them: without a placement the unit is not known here
            }

            int layer = parent.Layer;
            if (depth == 1)
            {
                layer = _layers.Count;
                _layers.Add((node.Name, [.. node.PropertyTabs.Where(t => t.InternalName == "LcRevitId")
                    .SelectMany(t => t.Properties).Select(p => p.Value).OfType<string>()]));
            }

            // The same positions as in ConvertInto.
            int elementDepth = node.ElementId is null || node.IsElement || node.ElementId != parent.ElementId ? depth : parent.ElementDepth;
            string atDepth2 = depth == 2 ? node.Name : parent.AtDepth2;
            string atDepth4 = depth == 4 ? node.Name : parent.AtDepth4;

            // An element's row is written only if a placed node below it needs it as the owner: its category and type are
            // the ones of an element at this depth, as in ConvertInto.
            var self = node.IsElement
                ? new PendingOwner(node.Id, node.Name, node.ElementGuid?.ToString("D"), node.IfcGlobalId,
                    elementDepth == 2 ? node.Name : elementDepth > 2 ? atDepth2 : "", elementDepth == 5 ? atDepth4 : "",
                    layer >= 0 ? layer : null, [.. node.PropertyTabs])
                : null;
            _path.Add(new Step(node.Id, node.ElementId, elementDepth, atDepth2, atDepth4, layer, self));
            if (node.IsElement)
            {
                _elements.Add(node.Id, (node.Name, node.IfcGlobalId));
            }

            if (!_placed.Contains(node.Id))
            {
                return;
            }

            bool element = node.ElementId is not null || node.Tag != 53;   // a node with geometry has no children
            bool identified = node.IsElement || node.IsLinkPlacement;
            var identity = node.ElementId is int owner ? _elements[owner] : (node.Name, null);

            // The owner is an element on the path above, so its row (with its properties) comes first, as in ConvertInto.
            long? parentId = null;
            if (node.ElementId is int ownerId && ownerId != node.Id && FindOwner(ownerId) is { } ownerRow)
            {
                EmitOwner(ownerRow);
                parentId = ownerRow.Id;
            }

            if (self is not null)
            {
                self.Emitted = true;
            }

            _scene.Elements.Add(new SceneElement
            {
                Id = node.Id,
                ModelId = 1,
                ParentId = parentId,
                Kind = element ? SceneNodeKind.Element : SceneNodeKind.Group,
                Name = node.Name,
                SourceId = identified ? node.ElementGuid?.ToString("D") : null,   // one model cannot hold it twice
                IfcGuid = identified ? identity.IfcGuid : null,
                Category = !element ? "" : elementDepth == 2 ? identity.Name : elementDepth > 2 ? atDepth2 : "",
                TypeName = element && elementDepth == 5 ? atDepth4 : "",
                LevelId = layer >= 0 ? layer : null,
            });
            _batch.Elements.Add(new SceneElement
            {
                Id = node.Id,
                Name = node.Name,
                PropertySetIds = PropertySetIds(node.PropertyTabs, _batch, _tabSets, _unit, ref _valuesSkipped),
            });
            if (_batch.Elements.Count == PropertyBatch)
            {
                DeliverProperties();
            }
        }

        public NwcSceneResult Finish(NwcDocument document)
        {
            if (!_hasTree)
            {
                var whole = Read(document, options);
                onProperties(whole.Document);
                return new NwcSceneResult
                {
                    Document = whole.Document,
                    Diagnostics = [.. FileDiagnostics(document), .. whole.Diagnostics],
                    ViewpointReviews = whole.ViewpointReviews,
                    InitiallyHiddenElementIds = whole.InitiallyHiddenElementIds,
                    ElementCount = whole.ElementCount,
                    ElementsWithGeometry = whole.ElementsWithGeometry,
                    GeometryCount = whole.GeometryCount,
                    InstanceCount = whole.InstanceCount,
                    LengthUnit = whole.LengthUnit,
                    MetresPerUnit = whole.MetresPerUnit,
                };
            }

            DeliverProperties();
            _scene.Models.Add(Model(document, 1, options.ModelKey!, null, document.LengthUnit));
            _placements?.ReportText();
            bool revit = document.IsRevitSource;
            double? metresPerUnit = document.LengthUnit.GetMetresPerUnit();
            var levels = new int?[_layers.Count];
            for (int i = 0; revit && i < levels.Length; i++)
            {
                if (_layers[i].Ids.Find(_levelElementIds.Contains) is { } id)
                {
                    levels[i] = _scene.Levels.Count + 1;
                    _scene.Levels.Add(new SceneLevel
                    {
                        Id = _scene.Levels.Count + 1,
                        ModelId = 1,
                        Name = _layers[i].Name,
                        Elevation = metresPerUnit is double metresInUnit && _levelElevations.TryGetValue(id, out double elevation)
                            && double.IsFinite(elevation * metresInUnit) ? elevation * metresInUnit : null,
                    });
                }
            }

            foreach (var element in _scene.Elements)
            {
                element.LevelId = element.LevelId is int layer ? levels[layer] : null;
                if (!revit)
                {
                    element.Category = element.TypeName = "";
                }
            }

            double? scale = metresPerUnit;
            if (scale is null)
            {
                _diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "unit-unknown", options.PreserveGeometry
                    ? "The length unit is unknown. Geometry uses unscaled source coordinates; drawing measurements are in source units."
                    : "The length unit is unknown: geometry is left out. Set NwcSceneOptions.LengthUnit to convert it."));
                scale = options.PreserveGeometry ? 1.0 : null;
            }

            int skipped = 0;
            foreach (var saved in document.SavedViewpoints)
            {
                if (scale is double metres && TryMapViewpoint(saved, metres, out var viewpoint))
                {
                    _scene.Viewpoints.Add(viewpoint);
                }
                else
                {
                    skipped++;
                }
            }

            if (skipped > 0)
            {
                _diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "viewpoints-skipped",
                    FormattableString.Invariant($"{skipped} saved viewpoints could not be converted.")));
            }

            if (_valuesSkipped > 0)
            {
                _diagnostics.Add(new SceneDiagnostic(SceneSeverity.Info, "properties-skipped",
                    "Property values without text, of an unknown value type, or with numeric text that is not a finite number are left out."));
            }

            _diagnostics.InsertRange(0, FileDiagnostics(document));
            return new NwcSceneResult
            {
                Document = _scene,
                Diagnostics = _diagnostics,
                ElementCount = _scene.Elements.Count,
                ElementsWithGeometry = _scene.Elements.Count,
                GeometryCount = _scene.Geometries.Count,
                InstanceCount = _scene.Instances.Count,
                LengthUnit = document.LengthUnit,
                MetresPerUnit = metresPerUnit,
            };
        }

        private static IEnumerable<SceneDiagnostic> FileDiagnostics(NwcDocument document) =>
            document.Diagnostics.Select(d => new SceneDiagnostic(d.Severity switch
            {
                NwcDiagnosticSeverity.Error => SceneSeverity.Error,
                NwcDiagnosticSeverity.Warning => SceneSeverity.Warning,
                _ => SceneSeverity.Info,
            }, d.Code, d.Message));

        private void DeliverProperties()
        {
            if (_batch.Elements.Count > 0)
            {
                onProperties(_batch);
                _batch = new SceneDocument();
                _tabSets.Clear();
            }
        }

        private PendingOwner? FindOwner(int id)
        {
            for (int i = _path.Count - 1; i >= 0; i--)
            {
                if (_path[i].Id == id)
                {
                    return _path[i].Owner;
                }
            }

            return null;
        }

        private void EmitOwner(PendingOwner owner)
        {
            if (owner.Emitted)
            {
                return;
            }

            owner.Emitted = true;
            _scene.Elements.Add(new SceneElement
            {
                Id = owner.Id,
                ModelId = 1,
                Kind = SceneNodeKind.Element,
                Name = owner.Name,
                SourceId = owner.SourceId,
                IfcGuid = owner.IfcGuid,
                Category = owner.Category,
                TypeName = owner.TypeName,
                LevelId = owner.LevelId,
            });
            _batch.Elements.Add(new SceneElement
            {
                Id = owner.Id,
                Name = owner.Name,
                PropertySetIds = PropertySetIds(owner.Tabs, _batch, _tabSets, _unit, ref _valuesSkipped),
            });
            if (_batch.Elements.Count == PropertyBatch)
            {
                DeliverProperties();
            }
        }

        private StoredList<T> Store<T>(IReadOnlyList<T> list) where T : unmanaged
        {
            var array = list as T[] ?? [.. list];
            long offset = scratch.Length;
            scratch.Position = offset;
            scratch.Write(MemoryMarshal.AsBytes(array.AsSpan()));
            return new StoredList<T>(scratch, offset, array.Length);
        }
    }

    // A list in the scratch stream. CopyTo reads it at once; an element access or an enumeration is for occasional use.
    private sealed class StoredList<T>(Stream stream, long offset, int count) : IReadOnlyList<T>, ICollection<T> where T : unmanaged
    {
        public int Count => count;

        bool ICollection<T>.IsReadOnly => true;

        public T this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfNegative(index);
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, count);
                var item = default(T);
                Read(index, new Span<T>(ref item));
                return item;
            }
        }

        public void CopyTo(T[] array, int arrayIndex) => Read(0, array.AsSpan(arrayIndex, count));

        public IEnumerator<T> GetEnumerator()
        {
            var items = new T[count];
            Read(0, items);
            return ((IEnumerable<T>)items).GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        bool ICollection<T>.Contains(T item) => Enumerable.Contains(this.ToArray(), item);

        void ICollection<T>.Add(T item) => throw new NotSupportedException();

        void ICollection<T>.Clear() => throw new NotSupportedException();

        bool ICollection<T>.Remove(T item) => throw new NotSupportedException();

        private void Read(int start, Span<T> target)
        {
            stream.Position = offset + ((long)start * Unsafe.SizeOf<T>());
            stream.ReadExactly(MemoryMarshal.AsBytes(target));
        }
    }
}
