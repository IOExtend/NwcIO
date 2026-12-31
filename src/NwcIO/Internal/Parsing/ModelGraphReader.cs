using System.Buffers.Binary;
using System.Collections;
using System.Runtime.ExceptionServices;
using NwcIO.Internal.Container;
using NwcIO.Model;

namespace NwcIO.Internal.Parsing;

/// <summary>
/// The model segments a DbCache directory locates (docs/format-notes.md §2.7); an absent segment is null or empty. PartitionProps
/// locates and checks the <c>LcOaPartitionProps</c> segment only when called, and returns null when the directory names none.
/// DocumentVisibility locates the document's <c>LcOpShadOverridesElement</c> the same way.
/// FormatVersion is the version a section header declares (docs/format-notes.md §1.1), or null.
/// </summary>
internal sealed record ModelSegments(
    NwcDbCacheDirectory Directory,
    LcRawStream? Hierarchy,
    LcRawStream? Fragments,
    IReadOnlyList<LcRawStream> GeometryChunks,
    LcRawStream? Toc,
    LcRawStream? GuidStore,
    LcRawStream? SharedNodes,
    Func<ValueTask<IReadOnlyList<byte[]>?>> PartitionProps,
    Func<LcRawStream?> DocumentVisibility,
    int? FormatVersion = null);

/// <summary>
/// The strictly read model: the tree root (null without a scene tree), one mesh and transform per fragment, the GUID table (empty when
/// not read), and the materials of the meshes in order of first use (empty without meshes, the tree or <c>ReadMaterials</c>).
/// PointCloudReferences counts the fragments left out because their geometry record has class 181; the Id of each other mesh and
/// transform is still its fragment's index in the file. VisibilityError says why the occurrence visitor got no document visibility
/// overrides; with a tree the caller applies them.
/// </summary>
internal sealed record ModelGraph(
    NwcNode? Root,
    IReadOnlyList<NwcMesh> Meshes,
    IReadOnlyList<NwcTransform> Transforms,
    IReadOnlyList<Guid> Guids,
    IReadOnlyList<NwcMaterial> Materials,
    int PointCloudReferences = 0,
    string? VisibilityError = null);

/// <summary>
/// Reads a Navisworks model file through its DbCache directory (docs/format-notes.md §2.7): the hierarchy, geometry and fragments
/// segments, linked as docs/format-notes.md §2.2 and §2.4 say. Every defect throws; nothing falls back to the lenient parsers.
/// </summary>
internal static class ModelGraphReader
{
    private const string HierarchySegment = "LcOpNwdLogicalHierarchy";
    private const string FragmentsSegment = "LcOpNwdFragments";
    private const string GeometrySegment = "LcOpNwdGeometry";
    private const string GuidStoreSegment = "LcOpGuidStore";
    private const string SharedNodesSegment = "LcOpSharedNodes";
    private const string PartitionPropsSegment = "LcOaPartitionProps";

    /// <returns>The segments, or null when the container is not a model file (it then keeps the lenient path).</returns>
    /// <exception cref="InvalidDataException">The directory names a model segment more than once or in a wrong shape.</exception>
    public static async ValueTask<ModelSegments?> LocateAsync(NwcContainer container)
    {
        var section1 = container.Streams.Where(s => s.SectionIndex == 1).Take(2).ToList();

        // Not a directory means not a model file, so the parse error is not needed.
        if (section1.Count != 1 || !DbCacheParser.TryParse(await section1[0].GetDataAsync().ConfigureAwait(false), out var directory, out _))
        {
            return null;
        }

        NwcDbCacheEntry? hierarchy = null, fragments = null, geometry = null, guidStore = null, sharedNodes = null;
        var props = new List<NwcDbCacheEntry>();
        foreach (var entry in directory.Entries)
        {
            switch (entry.Name[(entry.Name.LastIndexOf('\\') + 1)..])
            {
                case HierarchySegment:
                    hierarchy = Once(hierarchy, entry, HierarchySegment);
                    break;
                case FragmentsSegment:
                    fragments = Once(fragments, entry, FragmentsSegment);
                    break;
                case GeometrySegment:
                    geometry = Once(geometry, entry, GeometrySegment);
                    break;
                case GuidStoreSegment:
                    guidStore = Once(guidStore, entry, GuidStoreSegment);
                    break;
                case SharedNodesSegment:
                    sharedNodes = Once(sharedNodes, entry, SharedNodesSegment);
                    break;
                case PartitionPropsSegment:
                    // Only recorded: the tree reader checks them when it needs them (docs/format-notes.md §2.2.1).
                    props.Add(entry);
                    break;
            }
        }

        if (hierarchy is null && fragments is null && geometry is null)
        {
            return null;
        }

        var streams = container.Streams;
        var hierarchyStream = hierarchy is null ? null : SingleStream(streams, hierarchy, HierarchySegment);
        var fragmentsStream = fragments is null ? null : SingleStream(streams, fragments, FragmentsSegment);
        var guidStoreStream = guidStore is null ? null : SingleStream(streams, guidStore, GuidStoreSegment);
        var sharedNodesStream = sharedNodes is null ? null : SingleStream(streams, sharedNodes, SharedNodesSegment);
        LcRawStream[] chunks = [];
        LcRawStream? toc = null;
        if (geometry is not null)
        {
            var segment = PrefixedStreams(streams, geometry, GeometrySegment);
            chunks = segment[..^1];
            toc = segment[^1];
        }

        if (fragmentsStream is not null)
        {
            fragmentsStream.Kind = NwcStreamKind.Transforms;
        }

        foreach (var chunk in chunks)
        {
            chunk.Kind = NwcStreamKind.Geometry;
        }

        if (toc is not null)
        {
            toc.Kind = NwcStreamKind.Toc;
        }

        return new ModelSegments(directory, hierarchyStream, fragmentsStream, chunks, toc, guidStoreStream,
            sharedNodesStream, () => PartitionRootStreams(streams, props),
            () => FindNamedStream(container, directory, "LcOpShadOverridesElement"),
            container.Sections.Select(s => s.InternalVersion).FirstOrDefault(v => v is not null));
    }

    internal static LcRawStream? FindNamedStream(NwcContainer container, NwcDbCacheDirectory? directory, string segment)
    {
        NwcDbCacheEntry? found = null;
        if (directory is not null)
        {
            foreach (var entry in directory.Entries)
            {
                if (entry.Name.AsSpan(entry.Name.LastIndexOf('\\') + 1).Equals(segment, StringComparison.OrdinalIgnoreCase))
                {
                    found = Once(found, entry, segment);
                }
            }
        }

        return found is null ? null : SingleStream(container.Streams, found, segment);
    }

    public static async ValueTask<NwcLengthUnit> ReadPartitionUnitAsync(NwcContainer container, ModelSegments segments)
    {
        const string name = "LcOpNwdPartition";
        NwcDbCacheEntry? partition = null;

        foreach (var entry in segments.Directory.Entries)
        {
            if (!entry.Name.AsSpan(entry.Name.LastIndexOf('\\') + 1).SequenceEqual(name))
            {
                continue;
            }

            if (partition is not null)
            {
                return NwcLengthUnit.Unknown;
            }

            partition = entry;
        }

        if (partition is null)
        {
            return NwcLengthUnit.Unknown;
        }

        try
        {
            var stream = SingleStream(container.Streams, partition, name);
            return HierarchyParser.ReadStandalonePartitionUnit(await stream.GetDataAsync().ConfigureAwait(false));
        }
        catch (InvalidDataException)
        {
            // This optional metadata must not turn readable geometry into an error or imply a unit.
            return NwcLengthUnit.Unknown;
        }
    }

    /// <summary>Check the hierarchy before geometry. When streaming placements or nodes, defer tree expansion until after the placements.</summary>
    /// <exception cref="InvalidDataException">A segment breaks its grammar or a fragment breaks a link rule.</exception>
    public static async ValueTask<ModelGraph> ReadAsync(ModelSegments segments, NwcReaderOptions options, string rootName,
        NwcXRefTable? xRefs, NwcLengthUnit unit, CancellationToken cancellationToken)
    {
        // The tree needs the table for element GUIDs whatever ReadGuids says.
        Guid[] guids = segments.GuidStore is not null && (options.ReadGuids || (options.BuildSceneTree && segments.Hierarchy is not null))
            ? ReadGuidStore(await segments.GuidStore.GetDataAsync().ConfigureAwait(false))
            : [];
        bool readGeometry = (options.ReadMeshes || options.ReadTransforms) && (segments.Toc is not null || segments.Fragments is not null);
        bool readTextures = options.ReadMeshes && options.ReadMaterials;
        var sharedNodes = segments.SharedNodes is not null && ((options.BuildSceneTree && segments.Hierarchy is not null) || readGeometry)
            ? new SharedNodeTable(await segments.SharedNodes.GetDataAsync().ConfigureAwait(false), readTextures)
            : null;
        bool canStream = options.BuildSceneTree && options.ReadMeshes && segments.Hierarchy is not null && segments.Fragments is not null;
        var emit = canStream ? options.OnMeshPlacement : null;
        var borrow = canStream ? options.OnBorrowedMeshPlacement : null;
        bool streaming = emit is not null || borrow is not null;
        var visit = options.BuildSceneTree && segments.Hierarchy is not null ? options.OnNodeOccurrence : null;
        bool cannotStoreMeshes = visit is not null && options.ReadMeshes && !streaming;

        bool deferTree = streaming || visit is not null;
        IReadOnlyList<NwcNode>? preorder = null;
        string? visibilityError = null;
        if (options.BuildSceneTree && !deferTree)
        {
            preorder = segments.Hierarchy is null
                ? [new NwcNode { Id = 0, Name = rootName, Class = "Model", Tag = 0 }]
                : await ReadTree().ConfigureAwait(false);
        }

        var meshes = new List<NwcMesh>();
        var transforms = new List<NwcTransform>();
        var materials = new List<NwcMaterial>();
        int pointCloudReferences = 0;
        if (readGeometry)
        {
            await ReadPlacements().ConfigureAwait(false);
        }

        if (deferTree)
        {
            cancellationToken.ThrowIfCancellationRequested();
            preorder = visit is null ? await ReadTree().ConfigureAwait(false) : await VisitTree().ConfigureAwait(false);
        }

        return new ModelGraph(preorder?[0], meshes, transforms, guids, materials, pointCloudReferences, visibilityError);

        ValueTask<IReadOnlyList<NwcNode>> ReadTree() => ReadHierarchy(segments.Hierarchy!, segments.PartitionProps,
            (data, props) => HierarchyParser.Read(data, rootName, options.ReadPropertyRecords, guids, props,
                options.MaxExpandedPropertyReferences, sharedNodes));

        // The visitor builds no tree to apply the document's visibility overrides to afterwards, so it delivers them.
        async ValueTask<IReadOnlyList<NwcNode>?> VisitTree()
        {
            byte[]? visibility = null;
            try
            {
                var stream = segments.DocumentVisibility();
                visibility = stream is null ? null : await stream.GetDataAsync().ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                visibilityError = ex.Message;
            }

            return await ReadHierarchy<IReadOnlyList<NwcNode>?>(segments.Hierarchy!, segments.PartitionProps,
                (data, props) =>
                {
                    HierarchyParser.Visit(data, rootName, options.ReadPropertyRecords, guids, props,
                        options.MaxExpandedPropertyReferences, sharedNodes, visit!, cancellationToken, Visibility);
                    return null;
                }).ConfigureAwait(false);

            IReadOnlyDictionary<int, bool>? Visibility(long nodeCount)
            {
                try
                {
                    return visibility is null ? null : NativeViewReview.ReadDocumentVisibility(visibility, nodeCount);
                }
                catch (InvalidDataException ex)
                {
                    visibilityError = ex.Message;
                    return null;
                }
            }
        }

        // A separate frame, so data that was inflated only for this call (KeepStreamCatalog = false) is released before the geometry is read.
        async ValueTask<bool> CheckFragments() => FragmentParser.Check(await segments.Fragments!.GetDataAsync().ConfigureAwait(false),
            sharedNodes, readTextures, segments.FormatVersion);

        // Keep the decoded records and fragments in a separate frame, released before the full tree is built.
        async ValueTask ReadPlacements()
        {
            var leafMaterials = !deferTree ? null : await ReadHierarchy(segments.Hierarchy!, segments.PartitionProps,
                (data, props) => HierarchyParser.ReadLeafMaterials(data, guids.Length, props,
                    options.MaxExpandedPropertyReferences, sharedNodes, cancellationToken)).ConfigureAwait(false);
            if (segments.Toc is null)
            {
                throw new InvalidDataException($"{FragmentsSegment}: fragments without geometry");
            }

            // Streaming keeps no fragment table: this pass checks the stream before the vertices are decoded, and the link checks and the
            // delivery each read it again. With a hierarchy the layout cannot be compact.
            bool legacyTrailers = streaming && await CheckFragments().ConfigureAwait(false);
            if (streaming && options.PlacementScratchDirectory is null && options.PlacementScratch is { } callerScratch)
            {
                ValidateCallerScratch(callerScratch);
            }

            var storage = !streaming ? null
                : options.PlacementScratchDirectory is { } directory ? GeometryScratch.CreateFile(directory) : options.PlacementScratch;
            using var scratch = storage is null ? null
                : new GeometryScratch(storage, options.PlacementCacheBytes, options.RetainPlacementNormals, segments.FormatVersion,
                    leaveOpen: storage == options.PlacementScratch);
            // Some geometry-only caches have a packed TOC, four-byte-aligned records and literal triangle indices.
            var (records, compact) = await GeometrySegmentReader.ReadAsync(segments.GeometryChunks, segments.Toc, cancellationToken,
                allowCompact: segments.Hierarchy is null && segments.Fragments is not null, segments.FormatVersion,
                retainNormals: !streaming || options.RetainPlacementNormals, scratch).ConfigureAwait(false);
            byte[]? fragmentData = segments.Fragments is null ? null : await segments.Fragments.GetDataAsync().ConfigureAwait(false);
            IEnumerable<Fragment> fragments = fragmentData is null ? []
                : !streaming ? FragmentParser.Read(fragmentData, sharedNodes, readTextures, compact, segments.FormatVersion)
                : FragmentParser.Replay(fragmentData, sharedNodes, readTextures, segments.FormatVersion, legacyTrailers);
            fragmentData = null;
            Func<int, GeometryLink> link = scratch is null ? index => records[index].Link : scratch.Link;
            CheckLinks(fragments, scratch?.Count ?? records.Length, link, compact ? null : preorder, leafMaterials, compact, cancellationToken);
            var materialsByKey = new Dictionary<(string, byte, byte, byte, byte, NwcXRef?, bool), NwcMaterial>();
            var references = MaterialTextureParser.Index(xRefs);
            object? elementKey = null;
            int? keptSeq = null;
            int k = -1;
            foreach (var fragment in fragments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                k++;

                // A class-181 record has no mesh or placement to read, so its fragment leaves the model. Ids stay the fragment
                // indices and GeometryIndex stays the record index, so the others keep them whether or not a reference sits between.
                if (link(fragment.Record - 1).IsPointCloudReference)
                {
                    pointCloudReferences++;
                    continue;
                }

                // Only a validated fragment that produces a mesh requires the tree the visitor leaves unbuilt.
                if (cannotStoreMeshes)
                    throw new ArgumentException("OnNodeOccurrence builds no tree for stored meshes to refer to: set a mesh placement callback or ReadMeshes = false.");

                var record = scratch is null ? records[fragment.Record - 1] : scratch.Read(fragment.Record - 1);

                // Keep the source envelope and include vertices beyond its rounded float endpoints.
                var parametricBounds = record.Parametric is null ? (BoundingBox3d?)null : fragment.Bounds.Union(record.Bounds);
                var leaf = compact || !options.ReadMeshes ? null : preorder?[fragment.Seq];
                var material = options.ReadMeshes && options.ReadMaterials && (compact || leaf is not null || leafMaterials is not null
                    || fragment.Look.NoMaterial || fragment.Look.DiffuseTexturePath is not null)
                    ? MaterialOf(leaf?.MaterialName ?? leafMaterials?[fragment.Seq], fragment.Look, references, materialsByKey, materials) : null;
                if (borrow is not null)
                {
                    borrow(fragment.Seq, new NwcMeshPlacement(k, record, in fragment, options.ReadTransforms, parametricBounds, material), unit);
                    continue;
                }

                NwcTransform? transform = null;
                if (options.ReadTransforms)
                {
                    transform = new NwcTransform
                    {
                        Id = k,
                        Translation = fragment.Translation,
                        Rotation = fragment.Rotation,
                        Scale = fragment.Scale,
                        Matrix = fragment.Matrix,
                        BoundingBox = parametricBounds ?? fragment.Bounds,
                    };
                    if (emit is null)
                        transforms.Add(transform);
                }

                if (options.ReadMeshes)
                {
                    // Meshes of one record share its arrays: it is decoded once, unless a scratch file replays it.
                    // Seq never decreases, so the fragments of one leaf are consecutive among the kept ones; a new object keeps keys apart across documents.
                    elementKey = fragment.Seq == keptSeq ? elementKey : new object();
                    keptSeq = fragment.Seq;
                    var mesh = new NwcMesh
                    {
                        Id = k,
                        Name = $"Mesh_{k}",
                        Vertices = record.Vertices,
                        Indices = record.Indices,
                        Normals = record.Normals,
                        TexCoords = record.TexCoords,
                        LineIndices = record.LineIndices,
                        LineColors = record.LineColors,
                        IsPointSet = record.IsPoints,
                        PointColors = record.PointColors,
                        Text = record.Text,
                        TextStyleIndex = record.TextStyleIndex,
                        GeometryIndex = fragment.Record - 1,
                        BoundingBox = parametricBounds ?? record.Bounds,
                        Parametric = record.Parametric,
                        Transform = transform,
                        Node = leaf,
                        ElementKey = elementKey,
                        Material = material,
                    };
                    if (emit is not null)
                    {
                        emit(fragment.Seq, mesh, unit);
                        continue;
                    }

                    meshes.Add(mesh);
                    if (leaf is not null)
                    {
                        leaf.Meshes.Add(mesh);
                        leaf.Mesh ??= mesh;
                    }
                }
            }
        }
    }

    // The reader writes the caller's stream from its start, so a populated one would lose its data: it must be empty.
    private static void ValidateCallerScratch(Stream scratch)
    {
        if (!scratch.CanRead || !scratch.CanWrite || !scratch.CanSeek || scratch.Length != 0)
        {
            throw new ArgumentException("NwcReaderOptions.PlacementScratch must be an empty, readable, writable and seekable stream.",
                nameof(scratch));
        }
    }

    // One material per distinct (name, RGBA bytes, texture, inferred), its id the order of first use. Shininess has no defined
    // PBR equivalent, so Roughness and Metallic keep their defaults. An appearance without a class-54 material takes the
    // neutral fallback colour, marked as inferred.
    private static NwcMaterial MaterialOf(
        string? name, FragmentLook look, Dictionary<string, NwcXRef> references,
        Dictionary<(string, byte, byte, byte, byte, NwcXRef?, bool), NwcMaterial> byKey, List<NwcMaterial> materials)
    {
        var neutral = MaterialParser.NeutralColor;
        var (r, g, b, a) = look.NoMaterial
            ? (Byte(neutral.R), Byte(neutral.G), Byte(neutral.B), Byte(neutral.A))
            : (Byte(look.R), Byte(look.G), Byte(look.B), Byte(1.0 - look.Transparency));
        (string Name, byte R, byte G, byte B, byte A, NwcXRef? Texture, bool Inferred) key =
            (string.IsNullOrEmpty(name) ? "Default" : name, r, g, b, a,
                MaterialTextureParser.Resolve(look.DiffuseTexturePath, references), look.NoMaterial);
        if (!byKey.TryGetValue(key, out var material))
        {
            material = new NwcMaterial
            {
                Id = materials.Count,
                Name = key.Name,
                Color = new RgbaColor(key.R / 255f, key.G / 255f, key.B / 255f, key.A / 255f),
                DiffuseTexture = key.Texture,
                IsInferred = key.Inferred,
            };
            byKey.Add(key, material);
            materials.Add(material);
        }

        return material;
    }

    // The float is widened before scaling, and a half rounds away from zero.
    private static byte Byte(double value) => (byte)Math.Clamp(Math.Round(value * 255, MidpointRounding.AwayFromZero), 0, 255);

    // [i32 a = 1][i32 n][n x 16-byte GUID] in Windows layout (docs/format-notes.md §2.3).
    private static Guid[] ReadGuidStore(byte[] data)
    {
        if (data.Length < 8)
        {
            throw new InvalidDataException($"{GuidStoreSegment}: shorter than its 8-byte head");
        }

        int a = BinaryPrimitives.ReadInt32LittleEndian(data);
        int n = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
        if (a == 0 && n == 0 && data.Length == 8)
        {
            return [];
        }

        if (a != 1)
        {
            throw new InvalidDataException($"{GuidStoreSegment}: head a is {a}, not 1");
        }

        if (n < 0 || data.Length != 8 + (16L * n))
        {
            throw new InvalidDataException($"{GuidStoreSegment}: {n} GUIDs do not fill {data.Length} bytes");
        }

        var guids = new Guid[n];
        for (int i = 0; i < n; i++)
        {
            guids[i] = new Guid(data.AsSpan(8 + (16 * i), 16));
        }

        return guids;
    }

    private static async ValueTask<T> ReadHierarchy<T>(LcRawStream hierarchy, Func<ValueTask<IReadOnlyList<byte[]>?>> partitionProps,
        Func<byte[], Func<IReadOnlyList<byte[]>?>, T> parse)
    {
        byte[] data = await hierarchy.GetDataAsync().ConfigureAwait(false);
        if (!hierarchy.RequiresAsyncRead)
        {
            return parse(data, () => partitionProps().GetSynchronousResult());
        }

        // The hierarchy always checks the roots on a successful parse. Defer validation failures to that same point.
        IReadOnlyList<byte[]>? roots = null;
        ExceptionDispatchInfo? failure = null;
        try
        {
            roots = await partitionProps().ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            failure = ExceptionDispatchInfo.Capture(ex);
        }

        return parse(data, () =>
        {
            failure?.Throw();
            return roots;
        });
    }

    // The LcOaPartitionProps root streams, once the last stream, the table of contents [i32 k][k x i32 compressed length] zero-padded
    // to 8, matches them (docs/format-notes.md §2.2.1); null when the directory names no such segment, empty for a TOC alone (k = 0).
    private static async ValueTask<IReadOnlyList<byte[]>?> PartitionRootStreams(IReadOnlyList<LcRawStream> streams, List<NwcDbCacheEntry> entries)
    {
        NwcDbCacheEntry? entry = null;
        foreach (var named in entries)
        {
            entry = Once(entry, named, PartitionPropsSegment);
        }

        if (entry is null)
        {
            return null;
        }

        var segment = PrefixedStreams(streams, entry, PartitionPropsSegment);
        byte[] toc = await segment[^1].GetDataAsync().ConfigureAwait(false);
        int k = segment.Length - 1;
        int expected = (4 + (4 * k) + 7) & ~7;
        if (toc.Length != expected)
        {
            throw new InvalidDataException($"{PartitionPropsSegment}: the table of contents is {toc.Length} bytes, not {expected}");
        }

        int count = BinaryPrimitives.ReadInt32LittleEndian(toc);
        if (count != k)
        {
            throw new InvalidDataException($"{PartitionPropsSegment}: the table of contents names {count} streams, not {k}");
        }

        for (int i = 0; i < k; i++)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(toc.AsSpan(4 + (4 * i)));
            if (length != segment[i].CompressedLength)
            {
                throw new InvalidDataException($"{PartitionPropsSegment}: the table of contents gives stream {i} {length} bytes, not {segment[i].CompressedLength}");
            }
        }

        if (toc.AsSpan(4 + (4 * k)).IndexOfAnyExcept((byte)0) >= 0)
        {
            throw new InvalidDataException($"{PartitionPropsSegment}: the table of contents pad is not zero");
        }

        if (!segment.Any(stream => stream.RequiresAsyncRead))
            return new SynchronousPropertyStreams(segment, k);

        var roots = new byte[k][];
        for (int i = 0; i < roots.Length; i++)
        {
            roots[i] = await segment[i].GetDataAsync().ConfigureAwait(false);
        }

        return roots;
    }

    // PartitionRoots consumes streams in order and drops its parser after each stream. Holding only the
    // descriptors here lets the reader release that stream's bytes before inflating the next one.
    private sealed class SynchronousPropertyStreams(LcRawStream[] streams, int count) : IReadOnlyList<byte[]>
    {
        public int Count => count;

        public byte[] this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count);
                return streams[index].GetDataAsync().GetSynchronousResult();
            }
        }

        public IEnumerator<byte[]> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static NwcDbCacheEntry Once(NwcDbCacheEntry? found, NwcDbCacheEntry entry, string segment) =>
        found is null ? entry : throw Entry(segment, entry, "named more than once in the directory");

    // (a, b) = (0, 0): one zlib stream at exactly the entry's offset and length.
    private static LcRawStream SingleStream(IReadOnlyList<LcRawStream> streams, NwcDbCacheEntry entry, string segment)
    {
        CheckFlags(entry, segment);
        if (entry.Extra != 0)
        {
            throw Entry(segment, entry, "a and b are not 0");
        }

        int i = IndexAt(streams, entry.Offset);
        if (i < 0 || streams[i].CompressedLength != entry.Length)
        {
            throw Entry(segment, entry, "no stream spans exactly the entry's offset and length");
        }

        return streams[i];
    }

    // (4, b): a 4-byte prefix, then contiguous streams up to offset + length, the last of compressed length b. The prefix lies outside
    // every stream, which the container does not keep, so it is not checked.
    private static LcRawStream[] PrefixedStreams(IReadOnlyList<LcRawStream> streams, NwcDbCacheEntry entry, string segment)
    {
        CheckFlags(entry, segment);
        if ((int)entry.Extra != 4)
        {
            throw Entry(segment, entry, "a is not 4");
        }

        int first = IndexAt(streams, entry.Offset + 4);
        if (first < 0)
        {
            throw Entry(segment, entry, "no stream starts after the 4-byte prefix");
        }

        long end = entry.Offset + entry.Length;
        int last = first;
        while (EndOf(streams[last]) < end)
        {
            if (last + 1 == streams.Count || streams[last + 1].FileOffset != EndOf(streams[last]))
            {
                throw Entry(segment, entry, "streams are not contiguous up to the entry's end");
            }

            last++;
        }

        if (EndOf(streams[last]) != end)
        {
            throw Entry(segment, entry, "streams do not end at the entry's end");
        }

        if (streams[last].CompressedLength != (int)(entry.Extra >> 32))
        {
            throw Entry(segment, entry, "b is not the last stream's compressed length");
        }

        return [.. streams.Skip(first).Take(last - first + 1)];
    }

    private static void CheckFlags(NwcDbCacheEntry entry, string segment)
    {
        if (entry.Flags != 1)
        {
            throw Entry(segment, entry, "flags are not 1");
        }
    }

    // The container lists streams in file order; chunk positions differ between .nwc and .nwd, so streams are found by offset.
    private static int IndexAt(IReadOnlyList<LcRawStream> streams, long offset)
    {
        for (int i = 0; i < streams.Count; i++)
        {
            if (streams[i].FileOffset == offset)
            {
                return i;
            }
        }

        return -1;
    }

    private static long EndOf(LcRawStream stream) => stream.FileOffset + stream.CompressedLength;

    // The links of docs/format-notes.md §2.2, §2.4 and §2.5, all checked before any mesh or transform is built.
    private static void CheckLinks(IEnumerable<Fragment> fragments, int recordCount, Func<int, GeometryLink> link, IReadOnlyList<NwcNode>? preorder,
        string?[]? leafMaterials, bool compact, CancellationToken cancellationToken)
    {
        if (compact && fragments.Count() != recordCount)
        {
            throw new InvalidDataException($"{FragmentsSegment}: compact fragment count differs from the geometry record count");
        }

        int? nodeCount = preorder?.Count ?? leafMaterials?.Length;
        int k = -1;
        int previousSeq = int.MinValue;
        foreach (var fragment in fragments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            k++;
            if (compact && (fragment.Seq != k || fragment.Record != k + 1 || fragment.PrimitiveCount != 0))
            {
                throw Link(k, "compact fragment does not match the record order or has a stored primitive count");
            }

            if (fragment.Seq < previousSeq)
            {
                throw Link(k, "seq is less than the previous fragment's");
            }

            previousSeq = fragment.Seq;

            if (nodeCount is int count)
            {
                if ((uint)fragment.Seq >= (uint)count)
                {
                    throw Link(k, "seq is outside the hierarchy preorder");
                }

                if (preorder is null ? leafMaterials![fragment.Seq] is null : preorder[fragment.Seq].Tag != 22)
                {
                    throw Link(k, "seq does not name a class-22 leaf");
                }
            }

            if (fragment.Record < 1 || fragment.Record > recordCount)
            {
                throw Link(k, $"record {fragment.Record} is outside 1..{recordCount}");
            }

            var record = link(fragment.Record - 1);

            // A point-cloud voxel reference stores no bounds or primitives to compare with the fragment.
            if (record.IsPointCloudReference)
            {
                continue;
            }

            if (fragment.Bounds != record.Bounds)
            {
                bool matches = record.Parametric is { } parametric
                    ? parametric.MatchesBounds(fragment.Bounds)
                    : record.HasTriangles && MatchesTriangleBounds(fragment.Bounds, record.Bounds);
                if (!matches)
                {
                    throw Link(k, "bounding box differs from the record's");
                }
            }

            // Text records carry the annotation and its bounds. Their glyph triangles are not in the record.
            int recordPrimitives = record.Parametric?.StoredPrimitiveCount ?? record.PrimitiveCount;
            if (!compact && !record.HasText && fragment.PrimitiveCount != recordPrimitives)
            {
                throw Link(k, $"primitive count {fragment.PrimitiveCount} differs from the record's {recordPrimitives}");
            }
        }
    }

    private static bool MatchesTriangleBounds(BoundingBox3d stored, BoundingBox3d actual) =>
        MatchesAxis(stored.Min.X, stored.Max.X, actual.Min.X, actual.Max.X)
        && MatchesAxis(stored.Min.Y, stored.Max.Y, actual.Min.Y, actual.Max.Y)
        && MatchesAxis(stored.Min.Z, stored.Max.Z, actual.Min.Z, actual.Max.Z);

    private static bool MatchesAxis(double storedMin, double storedMax, double actualMin, double actualMax)
    {
        if (storedMin == actualMin && storedMax == actualMax)
        {
            return true;
        }

        // A stored symmetric extent may include both faces even when the mesh is flat on only one face.
        if (actualMin == actualMax && storedMin == -storedMax && (actualMin == storedMin || actualMax == storedMax))
        {
            return true;
        }

        if (WithinFloatSteps((float)storedMin, (float)actualMin, 4)
            && WithinFloatSteps((float)storedMax, (float)actualMax, 4))
        {
            return true;
        }

        // A small positive residual can lose precision when an axis crossing zero is
        // rounded as a span. Require the exact negative anchor and cap the drift as
        // well as the rounded span distance; a very large span cannot mask a bad box.
        const double singleStepAtOne = 1.0 / (1 << 23);
        float actualSpan = (float)(actualMax - actualMin);
        return storedMin == actualMin && actualMin < 0 && storedMax > 0 && actualMax > 0
            && Math.Abs(storedMax - actualMax) <= singleStepAtOne
            && float.IsFinite(actualSpan)
            && WithinFloatSteps((float)(storedMax - storedMin), actualSpan, 1);
    }

    private static bool WithinFloatSteps(float stored, float actual, int steps) =>
        Math.Abs(OrderedFloatBits(stored) - OrderedFloatBits(actual)) <= steps;

    private static long OrderedFloatBits(float value)
    {
        int bits = BitConverter.SingleToInt32Bits(value);
        // The signed encodings are reverse-ordered on the negative side of zero.
        return bits < 0 ? (long)int.MinValue - bits : bits;
    }

    private static InvalidDataException Entry(string segment, NwcDbCacheEntry entry, string rule) =>
        new($"{segment} DbCache entry at file byte {entry.Offset}: {rule}");

    private static InvalidDataException Link(int fragment, string rule) => new($"{FragmentsSegment} fragment {fragment}: {rule}");
}
