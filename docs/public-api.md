---
title: Public API
---

# Public API Surface

The supported surface is the `NwcIO` and `NwcIO.Model.*` namespaces listed here and the `NwcIO.Scene` package. The `NwcIO.Scene` package (`NwcSceneReader`, `NwcSceneOptions`, `NwcSceneResult`) is documented on the [scene adapter](scene.md) page. The `NwcIO.Internal.*` types (chunk decoders, byte streamers, container reader/writer, JSON/GLB/OBJ/IFC exporters) are `internal` implementation details: they are not part of the package API and are not covered by compatibility guarantees.

## Core Document & Hierarchy (`NwcIO`, `NwcIO.Model`)

| Type | Description |
|---|---|
| `NwcDocument` | Primary document container holding the root scene graph node, meshes, materials, viewpoints, selection sets, and TimeLiner schedules. Opens `.nwc`, `.nwd`, and `.nwf` files via `NwcDocument.Open`. `.nwd` scene trees are decoded: each appended model is a top-level partition node (class `LcOaPartition`) named after its source file. Trees that place one Revit element under two parents (linked models) are decoded: the repeated node is marked `IsLinkPlacement`. `IsRevitSource` is true when the loader plugin is exactly the Revit loader `LcNwcLoaderPlugin:lcldrevit` (Navisworks reading a `.rvt`) or the Revit NWC exporter `nwexportrevit`. `LengthUnit` and `MetresPerUnit` give the length unit of coordinates and length values, or `Unknown` and null when unavailable. |
| `NwcProgress` | Progress payload for the cancellation-aware reader overloads and the `.nwc` and JSON export overloads (`export-nwc`, `export-json`): a phase name, completed units, and total units (0 when unknown). |
| `NwcDocumentBuilder` | Fluent builder API for creating Navisworks documents and geometry programmatically from code. |
| `NwcWriter` | Direct `#LcUStream-V1.1` binary container serializer and continuous zlib chunk writer. Throws `ArgumentException` before writing for input it cannot store faithfully: an unrecognised header, scaled transforms, line or point meshes, triangle indices outside the vertex buffer, out-of-range vertex counts or coordinates, records or nodes without a name/class, and viewpoint names the reader would rename. Mesh ids, names and triangle indices are stored; normals and materials are not. `Materials`, `XRefs`, `DbCache`, `AppearanceProfiler`, `ClashTests` and `GridSystem` are not written; the output is read back by NwcIO but has not been verified in Autodesk Navisworks. `WriteNative` writes an interoperable cache with independently owned triangles, line segments or unindexed point sets. Line and point meshes may include one colour per vertex. A mesh must use a single topology. |
| `NwcNodeOccurrence` | Read-only view of one scene-tree node passed to `NwcReaderOptions.OnNodeOccurrence`; see [Streaming the scene tree](#streaming-the-scene-tree). |
| `NwcReaderOptions` | Per-open options: which streams to read (property records, GUIDs, transforms, meshes, viewpoints, selection sets, TimeLiner), whether to read materials (`ReadMaterials`: decoded from the file on the strict path, named in property records elsewhere, with a neutral inferred colour unless a `revit_Color` record gives one), whether to build the scene tree (`BuildSceneTree`), catalog retention, and `Strict` (throw `InvalidDataException` when an error-level diagnostic is recorded). |
| `NwcAssembly` | Federated multi-model assembly: `Create`, `LoadFromDirectory` (several patterns, recursion), `OpenManifest` (`.nwf.xml`), `OpenNwf` (with `UnresolvedXRefs`/`SkippedXRefs` reporting, and `CacheExplainedXRefs` for the skipped references whose cache warning says why; a link to a native file (extensions `.rvt`, `.rfa`, `.rte`, `.dwg`, `.dxf`, `.dwf`, `.dwfx`, `.dgn`, `.prp`, `.prw`, `.ifc`, `.skp`, `.3ds`, `.prj`, `.fbx`, `.rvm`, `.stp`, `.step`, `.igs`, `.iges`, `.ipt`, `.iam`, `.ipj`, `.jt`, `.sat`, `.sab`, `.prt`, `.asm`, `.sldprt`, `.sldasm`, `.catpart`, `.catproduct`, `.cgr`, `.model`, `.session`, `.exp`, `.3dm`, `.stl`, `.wrl`, `.wrz`, `.x_t`, `.x_b`, `.xpr`, `.xas`, `.neu`, `.g`, `.dri`, `.man`, `.zfc`, `.zfs`, `.vue`, `.obj`) is read through the Navisworks cache with the same name and the `.nwc` extension, in the native file's folder when that file exists, unless the cache records another source), `OpenNwl`/`OpenNwlAsync` (`.nwl` lists: one model per line, relative to the list or absolute, `%NAME%` variables expanded only to look an entry up, so reports name it as written, the same cache lookup; `.nwf` and `.nwl` lines are skipped), combined meshes/materials/bounds, per-assembly exports and clash runs. |
| `NwcDiagnostic` / `NwcDiagnosticSeverity` | Reader warning for skipped or substituted data (`Severity`, stable `Code`, `Message`, optional `StreamIndex` and `ByteOffset`), listed in `NwcDocument.Diagnostics` and `NwcAssembly.Diagnostics`. Codes: `meshes-skipped` (geometry records dropped because their vertex count is out of range or they are truncated or malformed; not raised on the strict DbCache path), `property-scan-failed` (the first malformed string met by the lenient property scan, with its stream index and byte offset; not raised on the strict DbCache path), `pointcloud-reference-skipped` (fragments left out of the meshes and transforms because their geometry record has class 181, reported as a point-cloud voxel reference; the record is not read and the message gives how many fragments; raised on the strict DbCache path only), `timeliner-unreadable` (an error: XML parsing failed for an unverified TimeLiner candidate stream, so no schedule was read from it; a split geometry chunk can be taken for such a stream), `selection-sets-unreadable` (an error: a selection-set stream holds folders nested deeper than 256 levels, so none of its sets were read; a warning for a stream that the catalog puts inside a geometry record), `ContainerTrailingGap` (bytes after the last container stream, including a truncated zlib stream), `NwfUnresolvedXref`, `NwfSkippedXref` and `NwfCacheOlderThanSource` (a native file's `.nwc` cache was read although the native file is newer; Navisworks would convert it again), `NwfCacheSourceMismatch` (a cache with the link's name records a source file with another name and was skipped; checked from the header, before its geometry is read), `NwfCacheMissing` (a native file has no `.nwc` cache beside it, so the link was skipped; the message gives the cache path), `NwfCacheUnreadable` (a file with the link's name could not be read as a cache, for example an empty or cut-off `.nwc` or a locked one, and was passed over; the message gives its path and the reason) (from `NwcAssembly.OpenNwf` and `OpenNwl`). They are included in JSON export (`diagnostics`) and printed by `nwcio --report`. |
| `NwcNode` | Scene graph tree node representing layers, categories, composite elements, and geometry instances with optional transformations and properties. For Navisworks model files read through their DbCache directory (the strict path), `Meshes` lists every mesh placed on a leaf and `Mesh` the first, ids are depth-first preorder indices, `Transform` is null; `IsElement` marks Revit element nodes, `ElementGuid` is their export GUID from `LcOpGuidStore`, `IfcGlobalId` is the GlobalId the Revit IFC export gives the element: its valid `IFC_GUID` parameter, else its export GUID in the IFC base-64 form (the rule of `RvtIO.Scene`), and `Element` points every node inside an element (and the second node of a sibling pair that repeats one element) to its element node; properties include the tabs stored in `LcOaPartitionProps`; other files leave `Meshes` empty and `Mesh` null. `SourceIfcGlobalId` is the ID of the IFC object imported into this node. It is available with `ReadPropertyRecords = false` when the hierarchy is built. Scene-tree JSON writes it as `sourceIfcGlobalId` when present. |
| `NwcPropertyRecord` | Property record (`Class`, `Name`, `Value`, `ValueType`, `Tag`, `FirstInt`; typed `IntValue`, `DoubleValue`, `ReferenceId`, `ReferenceTag`, `ReferenceClass`). On node properties of the strict path, `Class` is the property tab name (category, for example `Element`), `Name` the property name and `FirstInt` the key object id. Records scanned from property streams (`NwcDocument.PropertyRecords`, and node properties of other files) keep their internal class names. `TabInternalName` and `InternalName` are the internal names of the tab and the key on strict-path node properties, null on scanned records. |
| `NwcPropertyTab` | One property tab of a strict-path node (`NwcNode.PropertyTabs`, in stored slot order): display `Name`, `InternalName`, `Properties`. A tab object shared by several nodes is one instance. |
| `NwcMesh` | Geometry with vertices, triangle indices, `Normals` aligned with vertices, and `LineIndices` for polylines. For `IsPointSet` meshes, each vertex is a point, with optional `PointColors` and no triangle or line indices. JSON mesh summaries include `pointCount` for these meshes. CAD text meshes carry `Text`, `TextStyleIndex`, bounds and a placement. Their vertex and index lists are empty. JSON mesh summaries include `text` and `textStyleIndex`. Meshes also carry a world-space transform, bounding box, and material. Model files hold one mesh per placed fragment; `Id` is the fragment index. Fragments whose geometry record has class 181 (see `pointcloud-reference-skipped` below) have no mesh, so their indices are missing from the ids. Meshes of fragments that share a geometry record share their `Vertices`, `Indices`, `Normals`, `LineIndices`, `LineColors` and `PointColors` arrays; do not mutate them. `GeometryIndex` (the geometry record; −1 outside model files) and `LineColors` (per vertex, line meshes of model files). |
| `NwcMaterial` | Colour and PBR material. On the strict path, `Name` comes from the nearest class-31 material on the mesh's leaf or an ancestor (`Default` when absent or empty), `Color` comes from the fragment's diffuse appearance with alpha `1 - transparency` (an appearance without a class-54 material gets the neutral grey and `IsInferred = true`), and `DiffuseTexture` comes from its Generic diffuse map. Each colour channel is rounded to a byte (halves away from zero). `Roughness` and `Metallic` keep their defaults. `NwcDocument.Materials` lists distinct name, RGBA, texture and `IsInferred` combinations in order of first use. With `BuildSceneTree = false` and `ReadMaterials = true`, appearances with a diffuse image or without a class-54 material still supply a material named `Default`. Elsewhere names come from material references in property records and the colour from a `revit_Color` record that follows the definition. A material without that record gets a neutral grey and `IsInferred = true`. Meshes without a material share one neutral `Default Material` per document with `IsInferred = true`. |
| `NwcTransform` | Parsed pose/transform records with quaternion rotation, uniform `Scale` (negative for a mirrored placement) and affine 4×4 matrix conversion. `ToMatrix4x4()` returns a new array; `CopyMatrixTo(Span<double>)` writes the same row-major matrix into the first 16 elements of a caller-provided buffer. Model files hold one transform per fragment, with the same `Id` as its mesh, except for the class-181 fragments that have neither. |
| `NwcFileInfo` | Source path, loader plugin, export timestamp from partition header, format version, text encoding, and chunk marker from section headers. |
| `NwcDbCacheDirectory` & `NwcDbCacheEntry` | The `LcOpDBCache` directory (`NwcDocument.DbCache`, null when the file has none or it cannot be parsed). `DatabaseName` is the name of the `LcOpDBCache` entry or `""`; `Entries` lists every entry in file order and `Find` looks one up by segment name (exact or suffix, case-insensitive). Each entry has `Name`, `Flags`, `Offset` (an absolute file offset), `Length` and `Extra` (`a + b*2^32` of its two trailing 32-bit fields). |
| `NwcXRef` & `NwcXRefTable` | External references with suffix-based resolution (`TryResolve`, `Exists`) and the parsed XRef table. |
| `NwcCamera`, `NwcSavedViewpoint`, `NwcCameraProjection` | Camera model (position, unit rotation quaternion, computed direction/up/target) and saved viewpoints. `Id` is null for viewpoints read from Navisworks files (none is stored). The camera's field of view of a viewpoint read from a Navisworks `.nwc`/`.nwd` is the 60° default, not the stored value, and only some real saved-view streams are recognised. Files written by `NwcWriter` carry a trailer that restores id, field of view, far distance, projection, comments and sectioning. |
| `Vector3d`, `Quaterniond`, `BoundingBox3d`, `RgbaColor` | Double-precision geometry primitives and RGBA colour. |
| `NwcClash` | Simple pairwise clash check between two meshes. Frozen: bug fixes only. |

`NwcDocument.GetLoadedPath()` returns the full path of a document opened by filename. It returns `null` for
documents opened from a stream or created in memory. `NwcFileInfo.SourcePath` is the source path stored in the file.
When a tree root needs a display name, the reader uses the stored source filename, falling back to the opened
filename or the stream's `fallbackName`. The stored path and stream fallback recognize both `/` and `\`.
Local paths follow the host's filename rules, including when labeling assembly components without a tree.
Only the final extension is removed, so `Tower.rev2.nwc` gives `Tower.rev2`. Explicitly stored tree names are unchanged.

`NwcReaderOptions.MaxExpandedPropertyReferences` caps the total references to property records and tabs across
all node occurrences in a DbCache scene tree. The default is 134,217,728. Set a positive `int` to change the limit.
Exceeding it throws `InvalidDataException` before the reader expands the tree. A higher limit can increase memory use.

`NwcDocument.Open` overloads for paths and streams accept an `IProgress<NwcProgress>` and
`CancellationToken`. Cancellation is checked during container scanning and between parsing phases.
A non-seekable input uses a temporary file. With `KeepStreamCatalog = false`, stream payloads
are inflated on demand during parsing. The initial validation pass also classifies streams whose
headers identify their type. A table of contents that needs more bytes is checked when its payload is read.
Synchronous opens also inflate deferred hierarchy property streams one at a time as the parser needs them.

`NwcDocument.Save` and `SaveJson` accept cancellation and progress for paths and streams.
Path saves replace the destination after the output has been written successfully. A cancelled stream
save can leave partial output in the caller's stream. `OpenAsync`, `SaveAsync` and `SaveJsonAsync`
use asynchronous reads and writes for file and stream overloads and pass the cancellation token
to the underlying I/O. Parsing, serialization and compression perform synchronous CPU work between I/O operations.
Stream overloads leave the supplied stream open.

The document's `SaveObjAsync`, `SaveGlbAsync`, `SaveIfcAsync`, `SaveViewpointsBcfAsync`,
`SaveViewpointsXmlAsync` and `SaveHtmlViewerAsync` accept file paths or streams and a
`CancellationToken`. OBJ and IFC also accept a `TextWriter`. The compatibility formatters
run on a worker thread and forward writes and flushes to the destination's async methods with
the token. Successful path exports replace the destination atomically. Cancellation may leave
partial output in a caller-owned stream or writer, which remains open.

`NwcAssembly.LoadFromDirectoryAsync` and `NwcAssembly.OpenNwfAsync` read model files asynchronously
and pass cancellation through to each read. They load models sequentially in the same order as their
synchronous counterparts. Directory discovery and reference resolution use synchronous filesystem metadata.
The `load-models` phase reports each folder model, or the primary NWF and each of its reference entries,
including missing, duplicate and unsupported references.

`NwcDocument.LengthUnit` and `MetresPerUnit` describe the original coordinates. `Save` and
`SaveAsync` preserve known units without rescaling the coordinates. `NwcReaderOptions.LengthUnit`
overrides the stored unit or loader inference. Clash detection, proximity grouping,
clash matrix cells and revision diff all interpret tolerances in the input coordinate units.
Grid locations and length measurements keep these values and display the corresponding unit
symbol. The measurement overloads accept a unit when their input is a standalone point or mesh.
IFC converts known coordinates to its selected output unit. BCF camera positions and orthogonal
view scales are exported in metres, using the original coordinates when the unit is unknown.
Viewpoint XML labels default to the document's unit when known and accept an explicit label.
`NwcAssembly.HasMixedLengthUnits` and the `MixedLengthUnits` diagnostic report mixed units.
Assembly geometry retains its original coordinates. `NwcAssembly.ToDocument()` keeps the length unit
when all components agree, otherwise the flattened document has an unknown unit. It remaps file-local
`GeometryIndex` values so that two files' first geometry records stay distinct. Instances of the same
source record still share the geometry, even when the same document is added more than once.
The copied tree keeps property tabs and element identities. Linked placements point to the element
in their own copy of the tree, not to the source document or another copy.

### Streaming mesh placements

Set `NwcReaderOptions.OnMeshPlacement` to process geometry without keeping a mesh and transform
for every placement. For example, count triangles by leaf and also handle files without an indexed tree:

```csharp
using NwcIO;

var counts = new Dictionary<int, long>();
var doc = NwcDocument.Open("model.nwd", new NwcReaderOptions
{
    KeepStreamCatalog = false,
    RetainPlacementNormals = false,
    OnMeshPlacement = (leafId, mesh, unit) =>
        counts[leafId] = counts.GetValueOrDefault(leafId) + mesh.TriangleCount,
});

foreach (var mesh in doc.Meshes) // ordinary read; -1 groups meshes without an owner
{
    int id = mesh.Node?.Id ?? -1;
    counts[id] = counts.GetValueOrDefault(id) + mesh.TriangleCount;
}
```

`Open` and `OpenAsync` call the handler synchronously in fragment order on DbCache models
with a hierarchy and fragments, when `ReadMeshes` and `BuildSceneTree` are both enabled.
Otherwise the handler is not called and the usual document is returned. The default handler is null.

Open each model separately when streaming placements. Do not pass the handler to assembly loaders
such as `NwcAssembly.LoadFromDirectory` or `NwcAssembly.OpenNwf`, including their async variants.
They reuse the same options for every model, but the callback does not identify the file and leaf IDs
can repeat across documents. `ToDocument()` cannot recover meshes that were streamed rather than stored.

The first argument is the leaf's preorder index (`NwcNode.Id`), not the fragment index (`mesh.Id`).
Several fragments can share a leaf. `mesh.Node` is null; match the index to the returned tree for
properties and element identity. The third argument is `doc.LengthUnit`, including any override.
`ReadTransforms` and `ReadMaterials` still control `mesh.Transform` and `mesh.Material`, including
inherited material names. Treat shared geometry and materials as read-only. `RetainPlacementNormals`
defaults to true; false validates the normal data but leaves `mesh.Normals` null on streamed meshes only.

The reader checks the hierarchy and all fragment links before the first callback. By default it keeps the
shared geometry records during delivery. It keeps no table of the fragments: it reads their inflated stream once
to check it, once to check the links and once to deliver the placements. It then reads the hierarchy again to build
the tree and properties without the records. Set `KeepStreamCatalog = false` to release stream
payloads between phases. The document retains its materials but `Meshes`, `Transforms` and each
node's `Meshes` are empty; operations that need stored geometry, including document bounds and
mesh exports, require an ordinary open.

Cancellation is checked between placements. A callback exception aborts the open and propagates
to the caller. Discard partial results if opening fails or is cancelled, even after the last callback.

#### Borrowing placement data

Set `OnBorrowedMeshPlacement` instead of `OnMeshPlacement` when a synchronous consumer does not
need a `NwcMesh`. It receives the same leaf ID and document unit, plus a stack-only `NwcMeshPlacement`
with geometry, material and pose. The reader does not create per-placement mesh or transform objects.
Treat the data as read-only and copy anything you want to keep after the callback. Use `GeometryIndex`
to identify instances of the same record; a nonempty `Matrix` takes precedence over the uniform pose.

Both callbacks use the same eligibility, ordering, validation and scratch-file options. Setting both
is an error. When `ReadTransforms` is false, `HasTransform` is false and the pose is identity.

#### Limiting memory with a scratch directory

When the decoded geometry does not fit in memory, name an existing directory for a temporary file:

```csharp
var doc = NwcDocument.Open("model.nwd", new NwcReaderOptions
{
    KeepStreamCatalog = false,
    PlacementScratchDirectory = Path.GetTempPath(),
    PlacementCacheBytes = 256L * 1024 * 1024,
    OnMeshPlacement = (leafId, mesh, unit) => { /* ... */ },
});
```

The reader first decodes and checks all records, as it does without the directory, but writes their bytes to the
file and keeps only the values that the link checks need. After all links pass, each placement decodes its record from the file.
Records used most recently stay decoded within `PlacementCacheBytes` (default: 64 MiB); the current
record is kept even when it is larger. Placement order, ids, units, values and validation errors are the
same as without the directory. Meshes that share a record do not always share its arrays, so
compare `GeometryIndex` to find instances.

This exchanges disk I/O and decoding time for memory, and memory still grows with the input. The scene tree,
the inflated fragment stream with a few bytes for each of its objects, one entry for each distinct appearance, a small
entry for each record and the largest single record must fit. The scratch directory does not reduce the fragment stream, which is the peak for models with
few records and very many placements. If placements keep returning to more records than the budget holds, each one is decoded
again and opening can take many times longer; raise `PlacementCacheBytes` for such models.

The file holds unencrypted model geometry, up to the inflated size of the geometry records, which
`MaxTotalDecompressedBytes` limits. On Unix only the current user can read it; on Windows it takes the
directory's permissions. It is deleted before the scene tree is built, and also when opening fails
or is cancelled. A process that is killed can leave it behind on Unix. A missing directory or a full disk throws
an `IOException`, and a directory without write access an `UnauthorizedAccessException`, before the first callback.
The file is created before the geometry is read, so such an error can come before an error in the geometry.
A later read failure is thrown as an `IOException` between callbacks.
The file is accessed synchronously, also by `OpenAsync`. The directory is ignored when the handler is not called.

A host without a file system, such as a browser, sets `PlacementScratch` to an empty, readable, writable and seekable stream
instead of the directory. The caller owns the stream, so the reader neither clears nor disposes it. From the first placement on,
the reader only reads it and sets its position before each read, so a handler may append its own data at the end.

### Streaming the scene tree

Set `NwcReaderOptions.OnNodeOccurrence` to receive the nodes and their properties without keeping an `NwcNode` and
its property lists for every occurrence:

```csharp
var names = new Dictionary<int, string>();
var marks = new Dictionary<int, string?>();
var doc = NwcDocument.Open("model.nwd", new NwcReaderOptions
{
    KeepStreamCatalog = false,
    ReadFlatPropertyRecords = false,
    OnMeshPlacement = (leafId, mesh, unit) => { /* store the geometry by leafId */ },
    OnNodeOccurrence = node =>
    {
        names[node.Id] = node.Name;
        foreach (var tab in node.PropertyTabs)
        foreach (var property in tab.Properties)
            if (property.InternalName == "mark") marks[node.Id] = property.Value;
    },
});
```

`Open` and `OpenAsync` call the handler synchronously on DbCache models with a hierarchy when `BuildSceneTree` is
enabled, after all placement callbacks. `doc.RootNode` is then null. On other files the handler is not called
and `RootNode` is built as usual, so check it after opening.

The handler receives every node an ordinary read creates, in preorder, starting with the synthetic root (`Id` 0, no
`ParentId`). `Id` equals `NwcNode.Id` and the leaf ID of the placement callbacks; a repeated subtree is delivered
again with new ids. `ParentId` and `ElementId` refer to this node or an earlier one. `ReadPropertyRecords = false`
leaves `PropertyTabs` and `Hyperlinks` empty. `IsLinkRoot` is not available, because a later linked placement can set
it on a node that was already delivered; `IsLinkPlacement` is.

Stored meshes refer to tree nodes. If the model would retain any meshes, set `OnMeshPlacement` or
`OnBorrowedMeshPlacement` too, or `ReadMeshes = false`; otherwise opening throws an `ArgumentException`.
Operations that need the tree, including the scene-tree JSON,
saving and the `NwcIO.Scene` conversion, require an ordinary open.

The reader validates the hierarchy and the expansion limits before the first call, and the fragment links too when
`ReadMeshes` or `ReadTransforms` is enabled. This check does not keep the properties: they are read again just before
the call that delivers them. The inflated hierarchy and property streams and the stored nodes stay in memory until the
last call, and so do shared tabs and the properties of repeated subtrees, each of which is delivered as one instance.
Other callback properties can be collected after the callback returns if you don't keep them.

By default the reader also scans the property streams separately and retains the flat results in `doc.PropertyRecords`.
Set `ReadFlatPropertyRecords = false` to skip that scan and leave `doc.PropertyRecords` empty on DbCache reads while
still receiving `PropertyTabs` and `Hyperlinks` in the callback. This option does not affect non-DbCache reads, which
use the flat records to build their tree. `ReadPropertyRecords = false` turns off both kinds of property output.

Treat the data as read-only and copy what you need to keep. Cancellation is checked before each node. A callback
exception aborts the open and propagates to the caller. Discard partial results if opening fails or is cancelled.
Open each model separately, as for placements: ids are local to one document and the handler does not identify the file.

## Coordination & Clash Detection (`NwcIO.Model.Clash`)

| Type | Description |
|---|---|
| `NwcClashDetector` | Broad-phase bounding-box checks and narrow-phase 3D triangle-to-triangle collision detection (`Run` over a document or federated assembly, driven by an `NwcClashTest`). Frozen: bug fixes only. |
| `NwcClashTest`, `NwcClashSelection`, `NwcClashResult`, `NwcClashObject` | Clash test definition (type, tolerance, per-side selections), results, and the involved elements. Frozen: bug fixes only. |
| `NwcClashBatch`, `NwcClashRule`, `NwcClashComment` | Batch test container, filtering rules (ignore thresholds, custom predicates), and review comments. Frozen: bug fixes only. |
| `NwcClashGroup` | Grouped clash clusters produced by `NwcClashGrouper`. Frozen: bug fixes only. |
| `NwcClashGrouper` | Automated clustering of clashes by proximity, element, grid line, or layer. Frozen: bug fixes only. |
| `NwcClashMatrix`, `NwcClashDiscipline`, `NwcClashMatrixCell` | $N \times M$ multi-discipline coordination matrix with per-cell tolerance/type, automated execution, Markdown generation, and BCF 2.1 export. Frozen: bug fixes only. |
| `NwcClashBcfExporter` | buildingSMART BCF 2.1 export of clash tests and results. Frozen: bug fixes only. |
| `NwcXmlClashSerializer` | Roundtrip Navisworks Clash Report XML (`nw-clashreport-11.0.xsd`) reader and writer. Writes throw `NotSupportedException` before writing output for a selection filter condition whose test is unrecognized, since the format stores only the operator. `Save` and `Write` throw `ArgumentException` before writing any output for invalid XML characters in test values or the batch name; `WriteDocument` does not check them in advance but leaves them to the supplied writer's character policy, so a writer that rejects one can already hold part of the report. Large reports are staged on disk when a temporary file can be opened and in memory otherwise. Frozen: bug fixes only. |
| `NwcNwfManifest` | Federation manifest used by `NwcAssembly` tooling. |

`NwcClashDetector.Run` and the `RunClashDetection` methods on `NwcDocument` and `NwcAssembly`
offer overloads with `IProgress<NwcProgress>` and `CancellationToken`. The `clash-detection` phase
reports the number of meshes processed in the first selection, starting at zero and reaching the
total on completion. An empty selection reports `0/0` once. Cancellation is checked between meshes
and during triangle comparisons, including clearance tests. If cancelled, the run throws
`OperationCanceledException` and discards the results it added, preserving prior results and groups.
The convenience methods register a test only after it completes.

Clash tests and matrix cells use a spatial index to find candidate pairs in selection order.
Each run reuses transformed vertices, and hard clash tests cull triangles outside the shared
region before testing for intersection. Proximity grouping finds nearby clashes with a spatial grid.

## 4D TimeLiner, Selection Sets & Appearance (`NwcIO.Model.TimeLiner`, `.Sets`, `.Appearance`)

| Type | Description |
|---|---|
| `NwcTimeLinerSchedule` & `NwcTimeLinerTask` | WBS task hierarchy, planned/actual dates, costs, progress, and simulation queries. Frozen: bug fixes only. |
| `NwcTimeLinerXmlSerializer` | Full roundtrip serialization of Navisworks TimeLiner Exchange XML. Frozen: bug fixes only. |
| `NwcTimeLinerMsProjectXmlSerializer` | Microsoft Project XML schedule import/export. Project XML has no UTC offset field, so dates are written as UTC and read back as UTC. Frozen: bug fixes only. |
| `NwcTimeLinerPrimaveraXerSerializer` | Primavera P6 XER schedule import/export. XER has no UTC offset field, so dates are written as UTC and read back as UTC. Frozen: bug fixes only. |
| `NwcTimeLinerCsvSerializer` | CSV schedule export. CSV has no UTC offset field, so dates are written as UTC and read back as UTC. Frozen: bug fixes only. |
| `NwcTimeLinerLinker` | Rule-based automated linking of schedule tasks to geometry. Frozen: bug fixes only. |
| `NwcSelectionSet`, `NwcSearchSet`, `NwcSelectionSetFolder`, `NwcSetItem` | Manual selection sets, dynamic query search sets, and set folders. Frozen: bug fixes only. |
| `NwcSearchCondition` & `NwcSearchOperator` | Search criteria over node built-ins and property records (equals, contains, wildcard, comparisons). A condition read with a `test` NwcIO does not know keeps it in `UnrecognizedTest` and matches no node. Set XML, including sets embedded in an XML federation manifest, retains the test and preserves the value subtree, its whitespace and its namespace bindings when the value and its type have not been edited. `NwcDocument.Open` reports an unrecognized test as `selection-set-condition-unrecognized`. |
| `NwcXmlSetSerializer` | Navisworks selection-set XML exchange. The reader accepts internal XML entities within an expansion limit and does not resolve external entities. The writer preserves whitespace-only search operands, including ones inherited from `xml:space` in a federation manifest. Frozen: bug fixes only. |
| `NwcQuickProperties` | Curated quick-properties view over property records. |
| `NwcAppearanceProfiler`, `NwcAppearanceRule`, `NwcXmlAppearanceProfilerSerializer` | Rule-based colouring by search conditions and its XML exchange format. Writes throw `NotSupportedException` before writing output for a rule condition whose test is unrecognized, since the format stores only the operator. Frozen: bug fixes only. |

## 3D Geometry & Spatial Analysis (`NwcIO.Model.Grids`, `.Measure`, `.Diff`, `.Spatial`, `.Sectioning`, `.Redline`)

| Type | Description |
|---|---|
| `NwcGridSystem`, `NwcGridLine`, `NwcGridIntersection` | Building grid lines and axes with 2D/3D intersection calculations and spatial clash labelling. Frozen: bug fixes only. |
| `NwcMeasureEngine` | Double-precision 3D point-to-point, point-to-mesh and mesh-to-mesh distance, clearance, and area/volume calculations. Frozen: bug fixes only. |
| `NwcDiffEngine` (with `NwcDiffReport`, `NwcDiffOptions`, `NwcElementDiff`) | Revision comparison and differential geometry/property analysis. Frozen: bug fixes only. |
| `NwcSpatialIndex` | SAH bounding-volume hierarchy for raycasts and accelerated proximity queries (`RaycastHit`). Frozen: bug fixes only. |
| `NwcSectionPlane`, `NwcSectionBox`, `NwcSectionAlignment`, `NwcMeshClipper` | Section planes and six-sided section boxes with mesh clipping. Frozen: bug fixes only. |
| `NwcXmlViewpointSerializer`, `NwcViewpointBcfExporter` | Navisworks viewpoint XML exchange and BCF viewpoint export. Frozen: bug fixes only. |
| `NwcRedline*` (`NwcRedline`, `Arrow`, `Cloud`, `Ellipse`, `Line`, `Tag`, `Text`, `NwcRedlineStatus`) | Redline annotation records. Frozen: bug fixes only. |

## Export (`NwcIO`, `NwcIO.Model.Viewer`)

| Type | Description |
|---|---|
| `NwcDocument.SaveIfc` / `NwcAssembly.SaveIfc` | ISO 10303-21 STEP export supporting IFC2x3 Coordination View and modern IFC4 mesh tessellation (`IfcTriangulatedFaceSet`), configured via `NwcIfcExportOptions` (`NwcIfcSchemaVersion`, `NwcIfcLengthUnit`). Frozen: bug fixes only. |
| `NwcIfcExportOptions.WorldCoordinates` | With `true` (the default), both document and assembly exports bake mesh placements into the vertices and throw `InvalidDataException` if a transformed vertex is not finite. Set to `false` to export local vertices without applying placements. |
| `NwcDocument.SaveGlb` / `SaveObj`, `NwcAssembly.SaveGlb` / `SaveObj` | Binary glTF 2.0 and Wavefront OBJ geometry export entry points. `NwcGlbExportOptions` configures GLB path and stream exports, including `NwcDocument.SaveGlbAsync`. |
| `NwcDocument.SaveHtmlViewer` / `NwcAssembly.SaveHtmlViewer` | Interactive single-file 3D WebGL viewer exporter with 4D schedule playback (`NwcHtmlViewerExporter`, `NwcHtmlViewerOptions`). Frozen: bug fixes only. |
| `NwcJsonExportOptions` | Indentation and content toggles for JSON export (`NwcDocument` and the CLI). For linked meshes, `meshes[].nodeId` matches the owning node in the scene tree of the same document. Follow the tree nesting to inspect that node and its ancestors. Unlinked meshes omit `nodeId`. Mesh IDs are preserved. |

JSON `file` and assembly `models[]` entries include `sourceByteSize` when recorded. When the document unit is
known (including an override or an inferred unit), `lengthUnit` is its symbol and `metresPerUnit` converts
one coordinate unit to metres. Coordinates are not rescaled. Mesh summaries include `lineSegmentCount` for lines.

Both `records[]` and scene-tree `properties[]` carry the property `valueType` and, when available, the
locale-independent `tabInternalName` and `internalName`. `value` remains a string, including for 64-bit integers.
An unset value is omitted; the type of the property is still available.

In the HTML viewer, use Tab to reach the viewpoint, clash, hierarchy and set buttons, then Enter or
Space to activate them. With focus on the 3D model view, the arrow keys orbit, + and - zoom, and
Home resets the camera. Escape clears the current measurement while Measure is active.

OBJ saves to a path, including `SaveObjAsync`, write a sibling `<name>.mtl` when exported geometry
has materials. `NwcMesh.TexCoords` holds optional per-vertex UVs with a lower-left origin. OBJ
writes `vt` and indexes it from faces, including when writing to a stream or `TextWriter`.
The material library stores diffuse RGB (`Kd`), opacity (`d`), and `map_Kd` for a diffuse image.
GLB writes `TEXCOORD_0` with a top-left origin, and `baseColorTexture` for external PNG or JPEG images.
`NwcMaterial.DiffuseTexture` holds the image reference, including any XRef remapping. Exporters
emit references to local paths. Keep the referenced images available at those paths. Relative
references are interpreted relative to the exported asset. Embedded image payloads and other
material channels remain outside this support.
An OBJ save with materials requires a sibling filename that can be used in an `mtllib` directive.
The export rejects a symbolic link at the material library path.

Use `NwcGlbExportOptions` to set the GLB coordinate system and camera options.

| Option | Default | Effect |
|---|---|---|
| `WorldCoordinates` | `true` | Bake mesh placements into the exported vertices. Set to `false` to export local mesh vertices. Saved cameras start in document coordinates in either mode. |
| `ConvertZUpToYUp` | `false` | Rotate mesh positions, normals and cameras via `(x, y, z) → (x, z, -y)`. |
| `UnitScale` | `1.0` | Multiply positions and camera lengths by a positive finite factor. Use `0.001` for millimetres to metres, or use `NwcDocument.MetresPerUnit` when the source unit is known. |
| `RecenterToOrigin` | `false` | Subtract the exported mesh bounds' center in double precision before packing vertices as float32. A shared root node restores the offset in exported axes and units, including for saved cameras. |
| `ExportCameras` | `true` | Include cameras from saved viewpoints. |

GLB geometry export requires a writable system temporary directory for its BIN chunk. The
exporter removes the temporary file when it closes. A path-based save replaces the destination
after the export succeeds. The complete GLB is limited to 4,294,967,292 bytes, including its
headers and 4-byte padding. [glTF 2.0 binary layout](https://registry.khronos.org/glTF/specs/2.0/glTF-2.0.html#binary-gltf-layout)
