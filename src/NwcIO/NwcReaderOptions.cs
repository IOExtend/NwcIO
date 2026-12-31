namespace NwcIO;

/// <summary>Options controlling what <see cref="NwcDocument.Open"/> reads and keeps.</summary>
public sealed class NwcReaderOptions
{
    private int _maxExpandedPropertyReferences = Internal.Parsing.HierarchyParser.DefaultMaxExpandedPropertyReferences;
    private string? _placementScratchDirectory;
    private long _placementCacheBytes = 64L * 1024 * 1024;

    public static NwcReaderOptions Default { get; } = new();

    /// <summary>Read properties into node property tabs and scan flat records (default: true). See also <see cref="ReadFlatPropertyRecords"/>.</summary>
    public bool ReadPropertyRecords { get; set; } = true;

    /// <summary>
    /// Scan flat <see cref="NwcDocument.PropertyRecords"/> on DbCache reads (default: true). Set to false to skip the scan
    /// without affecting node properties or hyperlinks, including those delivered by <see cref="OnNodeOccurrence"/>.
    /// On files read without a DbCache directory, <see cref="ReadPropertyRecords"/> still controls the scan used to build the tree.
    /// </summary>
    public bool ReadFlatPropertyRecords { get; set; } = true;

    /// <summary>
    /// Parse GUID tables into <see cref="NwcDocument.Guids"/> (default: true); on files read without a DbCache directory the scene
    /// tree takes its element GUIDs from them too. On a model file read through its DbCache directory, element GUIDs
    /// (<see cref="Model.NwcNode.ElementGuid"/>) are read from <c>LcOpGuidStore</c> whenever the scene tree is built, whatever this
    /// option says, so a malformed store throws <see cref="InvalidDataException"/> with it off as well.
    /// </summary>
    public bool ReadGuids { get; set; } = true;

    /// <summary>Parse 3D transformation streams (default: true).</summary>
    public bool ReadTransforms { get; set; } = true;

    /// <summary>Build the hierarchical scene graph tree (default: true).</summary>
    public bool BuildSceneTree { get; set; } = true;

    /// <summary>Parse 3D meshes from geometry streams (default: true).</summary>
    public bool ReadMeshes { get; set; } = true;

    /// <summary>
    /// Receive each placed mesh synchronously in fragment order instead of storing meshes and their transforms.
    /// The arguments are the leaf's preorder <see cref="Model.NwcNode.Id"/>, the mesh (without a node), and the
    /// document length unit. Applies to DbCache models with a hierarchy and fragments when <see cref="BuildSceneTree"/>
    /// and <see cref="ReadMeshes"/> are enabled. Otherwise the reader keeps its ordinary behaviour without calling this.
    /// </summary>
    /// <remarks>
    /// Open one document at a time. Leaf IDs are local to each document and the callback does not identify the file.
    /// Do not pass this handler to assembly loaders such as <c>NwcAssembly.LoadFromDirectory</c> or
    /// <c>NwcAssembly.OpenNwf</c>; open each model separately instead.
    /// The reader validates links before calling this and builds the scene tree after the callbacks. Treat shared
    /// geometry and materials as read-only. Callback exceptions abort the open; discard results if opening fails.
    /// Set <see cref="KeepStreamCatalog"/> to false to release stream payloads between phases.
    /// </remarks>
    public Action<int, Model.NwcMesh, NwcLengthUnit>? OnMeshPlacement { get; set; }

    /// <summary>
    /// Like <see cref="OnMeshPlacement"/>, but borrows geometry and pose for the duration of a synchronous callback
    /// instead of constructing a <see cref="Model.NwcMesh"/> and <see cref="Model.NwcTransform"/>.
    /// </summary>
    /// <remarks>
    /// The two callbacks are mutually exclusive. Open each model separately, treat the borrowed data as read-only,
    /// and copy what you need to keep. Discard partial results if opening fails or is cancelled.
    /// </remarks>
    public Model.NwcMeshPlacementHandler? OnBorrowedMeshPlacement { get; set; }

    /// <summary>
    /// Receive each node of the expanded scene tree synchronously in preorder, the synthetic root (ID 0) first, instead of building
    /// <see cref="NwcDocument.RootNode"/>, which is then null. IDs equal <see cref="Model.NwcNode.Id"/> of an ordinary read and the
    /// leaf IDs of the placement callbacks, which run first. Applies to DbCache models with a hierarchy when
    /// <see cref="BuildSceneTree"/> is enabled. Otherwise the reader keeps its ordinary behaviour without calling this.
    /// </summary>
    /// <remarks>
    /// If the model would retain any meshes, set a placement callback too or turn <see cref="ReadMeshes"/> off; opening throws
    /// <see cref="ArgumentException"/> otherwise. The reader validates the hierarchy and checks the expansion limits before the
    /// first call. Stored nodes, shared tabs and properties of repeated subtrees stay in memory until the last call.
    /// Set <see cref="ReadFlatPropertyRecords"/> to false to skip the separate flat scan into <see cref="NwcDocument.PropertyRecords"/>.
    /// <see cref="Model.NwcNode.IsLinkRoot"/> is not available, because a later occurrence can set it on an earlier one.
    /// Open one document at a time and do not pass this handler to assembly loaders: IDs are local to each document.
    /// Treat the borrowed data as read-only and copy what you need to keep. Callback exceptions abort the open; discard partial
    /// results if opening fails or is cancelled.
    /// </remarks>
    public Model.NwcNodeOccurrenceHandler? OnNodeOccurrence { get; set; }

    /// <summary>
    /// Called with the source path recorded in the file header before any geometry is decoded; returning false stops
    /// the open with <see cref="Internal.NwcSourceRejectedException"/>. Used by the NWF loader to check a cache found by name.
    /// </summary>
    internal Func<string?, bool>? AcceptSourcePath { get; private set; }

    internal NwcReaderOptions WithSourceCheck(Func<string?, bool> accept)
    {
        var copy = (NwcReaderOptions)MemberwiseClone();
        copy.AcceptSourcePath = accept;
        return copy;
    }

    internal void ValidateCallbacks()
    {
        if (OnMeshPlacement is not null && OnBorrowedMeshPlacement is not null)
        {
            throw new ArgumentException("Only one mesh placement callback can be set.");
        }

        if (PlacementScratchDirectory is not null && PlacementScratch is not null)
        {
            throw new ArgumentException("Only one of PlacementScratchDirectory and PlacementScratch can be set.");
        }
    }

    /// <summary>Keep vertex normals in streamed placements (default: true).
    /// False still validates the normal data but leaves the delivered normals null.</summary>
    public bool RetainPlacementNormals { get; set; } = true;

    /// <summary>
    /// An existing directory for a temporary copy of the geometry records while placements are streamed
    /// (default: null, which keeps every decoded record in memory). Placements then decode their record from that file on demand.
    /// Ignored when the reader does not call either placement callback.
    /// </summary>
    /// <remarks>
    /// This trades disk I/O and repeated decoding for memory. The file holds unencrypted model geometry and can reach the inflated size
    /// of the geometry records. It is deleted before the scene tree is built and when opening fails or is cancelled, but a process that
    /// is killed can leave it behind on Unix. File errors such as a full disk are thrown as <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/>. The file is read and written synchronously, also by <c>OpenAsync</c>.
    /// Meshes that share a record do not always share its arrays; compare <see cref="Model.NwcMesh.GeometryIndex"/> instead.
    /// Combine this with <see cref="KeepStreamCatalog"/> set to false, or the stream payloads stay in memory.
    /// </remarks>
    /// <exception cref="ArgumentException">The assigned value is empty or white space.</exception>
    public string? PlacementScratchDirectory
    {
        get => _placementScratchDirectory;
        set
        {
            if (value is not null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(value);
            }

            _placementScratchDirectory = value;
        }
    }

    /// <summary>
    /// An empty, readable, writable and seekable stream that takes the place of the file in <see cref="PlacementScratchDirectory"/>,
    /// for hosts without a file system (default: null). The caller owns it: the reader neither clears nor disposes it.
    /// </summary>
    /// <remarks>
    /// From the first placement on the reader only reads the stream and sets its position before each read, so a handler may append
    /// its own data at the end.
    /// </remarks>
    public Stream? PlacementScratch { get; set; }

    /// <summary>
    /// Approximate budget for decoded records kept for reuse with a placement scratch (default: 64 MiB).
    /// The most recent record is kept even when it is larger, so zero keeps one record.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The assigned value is negative.</exception>
    public long PlacementCacheBytes
    {
        get => _placementCacheBytes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _placementCacheBytes = value;
        }
    }

    /// <summary>Extract materials, RGBA colors, and surface parameters (default: true).</summary>
    public bool ReadMaterials { get; set; } = true;

    /// <summary>Parse saved viewpoints and camera orientation records (default: true).</summary>
    public bool ReadSavedViewpoints { get; set; } = true;

    /// <summary>Parse selection sets and search sets (default: true).</summary>
    public bool ReadSelectionSets { get; set; } = true;

    /// <summary>Parse 4D TimeLiner construction schedule (default: true).</summary>
    public bool ReadTimeLiner { get; set; } = true;

    /// <summary>Keep the stream catalog (offsets, sizes, kinds) in the document (default: true).</summary>
    public bool KeepStreamCatalog { get; set; } = true;

    /// <summary>
    /// Override the document length unit. Null (default) uses a known root partition unit when present,
    /// then applies the existing writer-cache and Revit defaults. Exposed as <see cref="NwcDocument.LengthUnit"/>.
    /// </summary>
    public NwcLengthUnit? LengthUnit { get; set; }

    /// <summary>
    /// Cap on the decompressed size of one container stream (default: 512 MiB). Exceeding it makes
    /// <see cref="NwcDocument.Open(string, NwcReaderOptions?)"/> throw <see cref="InvalidDataException"/>.
    /// </summary>
    public long MaxDecompressedStreamBytes { get; set; } = Internal.Container.NwcContainerReader.DefaultMaxDecompressedStreamBytes;

    /// <summary>
    /// Cap on the decompressed size of all container streams together (default: 2 GiB). Exceeding it makes
    /// <see cref="NwcDocument.Open(string, NwcReaderOptions?)"/> throw <see cref="InvalidDataException"/>.
    /// </summary>
    public long MaxTotalDecompressedBytes { get; set; } = Internal.Container.NwcContainerReader.DefaultMaxTotalDecompressedBytes;

    /// <summary>
    /// Positive cap on the total property records and property tabs referenced by nodes in the expanded DbCache
    /// scene tree (default: 134,217,728). Exceeding it throws <see cref="InvalidDataException"/> before expansion.
    /// Raising the cap can increase memory use.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The assigned value is zero or negative.</exception>
    public int MaxExpandedPropertyReferences
    {
        get => _maxExpandedPropertyReferences;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxExpandedPropertyReferences = value;
        }
    }

    /// <summary>
    /// Cap on the vertices of one geometry record on the lenient reader path (default: 200,000). Larger records are skipped.
    /// Model files read through their DbCache directory use the strict geometry parser and its own bounds.
    /// </summary>
    public int MaxMeshVertices { get; set; } = Internal.Parsing.MeshParser.MaxPlausibleVertices;

    /// <summary>
    /// Throw <see cref="InvalidDataException"/> when the reader records an error-level diagnostic
    /// (default: false, diagnostics are only recorded).
    /// </summary>
    public bool Strict { get; set; }
}
