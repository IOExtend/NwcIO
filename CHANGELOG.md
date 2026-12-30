# Changelog

All notable changes to the `NwcIO` library, the CLI and the `NwcIO.Scene` adapter are documented in this file.

## [Unreleased]

### Added

- `NwcReaderOptions.OnNodeOccurrence` streams the expanded scene tree of a DbCache model in preorder, with node ids, element identity and property tabs, instead of building `NwcDocument.RootNode`. It runs after the placement callbacks and uses the same leaf ids. Properties are read just before the call that delivers them instead of being held for the whole tree. Stored meshes need the tree, so set a placement callback too or turn `ReadMeshes` off (#399).
- `NwcReaderOptions.PlacementScratch` keeps the geometry records of the placement callbacks in a stream of the caller instead of a temporary file, for hosts without a file system such as a browser.
- `NwcSceneReader.ReadLarge` reads a model that does not fit in memory for a viewer. The geometry of the scene stays in a scratch stream, and the property sets are delivered in parts.
- `NwcSceneOptions.MaxViewpointReviewEntries` caps the hidden element IDs and appearance overrides that all saved viewpoints of a scene hold together (default: 134,217,728). Views over the cap keep their camera and section state and are reported with `viewpoint-overrides-skipped`.

### Changed

- The CLI's --html-viewer option writes one compressed offline viewer with shared geometry and on-demand properties. It includes named NWD cameras, sectioning, visibility and supported color and opacity overrides, with no fixed vertex budget. An additional primary output requires an explicit path.

### Fixed

- Read anonymous single-child NWC/NWD hierarchy groups whose name and username are omitted, preserving their position and child geometry. Other missing required usernames remain invalid.
- Limit the memory that malformed or overlapping saved-view override lists can use. Views past the limit keep their cameras and are reported with `saved-view-overrides-unreadable`. The HTML viewer export no longer holds the color overrides of all views in memory.

## [0.23.0] - 2026-12-29

### Added

- `NwcTransform.CopyMatrixTo(Span<double>)` writes the same affine matrix as `ToMatrix4x4()` into a caller-provided buffer without allocating an array.
- `NwcReaderOptions.OnMeshPlacement` streams placed meshes with their leaf ids and document unit on DbCache models with a hierarchy and fragments. The returned document keeps the tree and properties without storing the placements. Set `RetainPlacementNormals = false` to omit normals on streamed meshes.
- `NwcReaderOptions.PlacementScratchDirectory` lets `OnMeshPlacement` keep geometry records in a temporary file and decode them on demand instead of holding every decoded record in memory. `PlacementCacheBytes` sets the budget for reused records (default: 64 MiB). The default without a directory is unchanged (#368).
- `NwcReaderOptions.OnBorrowedMeshPlacement` gives synchronous consumers a read-only placement view without creating a mesh or transform for each callback.

- `NwcAssembly.OpenNwf` reads a link to a native CAD file (`.rvt`, `.dwg`, `.ifc`, `.obj` and the other formats Navisworks converts; `docs/public-api.md` lists the extensions) through its Navisworks cache, the file with the same name and the `.nwc` extension, instead of listing it in `SkippedXRefs`. At each place the link may point to, longest path first, an existing native file is read through the cache in its own folder, and otherwise a cache with its name there is read. A cache older than its native file (by the source time recorded in the cache, or, when it records none, the time of the cache file as it was when read) is still read and reported as `NwfCacheOlderThanSource`; a cache whose recorded source file has another name than the link's (folders are ignored, so a moved project still works) is skipped and reported as `NwfCacheSourceMismatch`. The check is made for each link from the cache's header, as soon as that stream is inflated, before subsequent streams are inflated and before any geometry or placement callback (streams before the header are still validated and limited as usual, and a file found by name that fails there is passed over), and an explicit link to the same `.nwc` still loads it. A file that two links name by different spellings, such as a hard or symbolic link, a short 8.3 name or the volume's own name, is loaded once, as the file system tells one file from another. When a cache found only by name was made from another source, the lookup goes on to the next place the link may point to. A file found by name that cannot be read as far as the source its header records, such as an empty or cut-off `.nwc`, one whose header stops before the whole source record (also when an explicit link opened it first) or one that is locked or unreadable when it is opened, is passed over the same way, or skips the link when a native file beside it pins the lookup; an explicit link to it opens as before. Each file passed over this way is reported as `NwfCacheUnreadable` with its path and the reason, once per cache path for each link. A native file with no cache beside it is skipped and reported as `NwfCacheMissing` with the cache path it looked for, besides the `NwfSkippedXref` warning; the CLI and the error when no model loads give only that reason. `NwcAssembly.CacheExplainedXRefs` lists the skipped references that such a cache warning explains, so a caller can match the two without reading the warnings' text. Other references, such as textures, are never read through a cache.
- Stored external reference paths with Windows separators (`Arch\A.nwc`) resolve on Linux and macOS too; the recorded paths are unchanged.
- `NwcAssembly.OpenNwl` and `OpenNwlAsync` open a Navisworks list file (`.nwl`): one model file per line (LF, CRLF or CR), absolute or relative to the list, with blank lines ignored and `%NAME%` environment variables expanded to look an entry up (reports, the cache paths in cache warnings and the error when no model loads included, name the entry as the list writes it, not by the variable's value, and with its backslashes on Linux and macOS too, where they are read as separators). Each entry is read only at the path it states, absolute or within the list's folder (a Windows path such as `C:a.nwc` or `\models\a.nwc` is anchored to the list's folder or drive, never to the working directory, and `/`, `.` and `..` in an entry resolve as usual under a list opened by a `\\?\` path), not at the shorter suffixes an NWF link is also looked for at, so a missing model is reported rather than replaced by another file of the same name. When no entry loads, the `FileNotFoundException` says why for each entry. Native files are read through the `.nwc` cache beside them, checked as in `OpenNwf`; an entry with the same file spelled another way, such as `\\?\C:\...`, the volume's own name, a short 8.3 name or a link, is loaded once (by the file's identity where its file system gives a usable one, and by path on a volume whose file number is 0 for every file), while two named streams of one file on Windows, or two names that differ in case in a case-sensitive folder, are two models, and a drive-relative entry on the list's drive is read whether the list is opened by its drive or its volume; a line that names a `.nwf` or `.nwl` is skipped whether or not the file exists, and missing or skipped lines are reported in `UnresolvedXRefs`/`SkippedXRefs` with the `NwfUnresolvedXref`/`NwfSkippedXref` warnings. The CLI takes a `.nwl` input like a `.nwf.xml` manifest, prints why a cache was not read or is older than its source, and refuses an output that is the list or manifest itself (an output that does not exist yet is never the input, whatever the case rules of its folder, and the JSON output is compared with each entry a list opened through symbolic links goes through: the link it was opened by, every link after it and the entry it reads, with a link to a folder on the way followed before a `..`), the default GLB beside it included, also through a link, a junction, a verbatim spelling or the volume's own name, and through a hard link for every export but the positional JSON, which replaces the directory entry it names and so is refused only at the list's own entry, or at the file that holds the list in a named stream on Windows (an output flag given `-` writes a file of that name); a folder whose name ends in `.nwl` or `.nwf.xml` is read as a folder.

### Changed

- An error in an object stream such as `LcOpNwdLogicalHierarchy` names the objects whose bodies were being read, innermost first, for example `at byte 232, in class 185 object 106 (body from byte 172), inside class 200 object 105, ...: 1000 bytes pass the end of the data`. A report from a file that cannot be shared then says which object the reader was reading when it failed (#384).
- A rejected parametric geometry record is reported with its flags, for example `unsupported parametric geometry flags 00080008`. A primitive count that differs between a fragment and its record is reported with both numbers (#310).

### Fixed

- Clash report XML `Save` and `Write` reject illegal XML characters in test values and the batch name before creating or replacing the output or writing to a caller-provided stream; `WriteDocument` leaves them to the caller's `XmlWriter`, which keeps its own character policy.
- A search set condition whose `test` NwcIO does not know no longer makes `NwcDocument.Open` and `NwcXmlSetSerializer.Read` throw `FormatException`, which `Open` does not document. Navisworks offers conditions NwcIO has no operator for, such as Defined and Undefined, so one such set made the whole file fail to open. The condition is kept with its `test` in the new `NwcSearchCondition.UnrecognizedTest`, matches no node, and is written back with the same `test` (and without a value when it had none); setting `Operator` replaces it. `Open` reports it as a `selection-set-condition-unrecognized` warning naming the set and the test, so a strict open still opens the file. The appearance profiler and clash report XML writers reject such a condition with `NotSupportedException` before writing output, because those formats store only the operator and the condition would then match nodes it did not match in memory.
- BCF archives give `DetailedVersion` in `bcf.version` as a child element, as the BCF 2.1 `version.xsd` declares it, instead of as an attribute the schema does not allow. The tests now validate `bcf.version` too.
- Type an exported IFC4 stair with `IFCSTAIRTYPE` instead of `IFCSTAIRFLIGHTTYPE`, which types a stair flight; IFC4 requires an `IfcStair` to be typed by an `IfcStairType`, and IfcOpenShell's validator rejected the file for it. IFC2x3 has no stair type, so a stair there gets a building element proxy type, as roofs and footings do.
- TimeLiner schedules and selection sets nested up to the 256-level limit read and write on a thread with a small stack too. The TimeLiner XML reader and writer, the Microsoft Project XML and Primavera XER writers, `NwcTimeLinerSchedule.FlattenTasks` and the selection-set XML reader and writer walk the tree with a stack of their own instead of a call per level; before, a schedule or set file at the limit overflowed the 512 KB stack that macOS gives a secondary thread and ended the process. Output and the depth checks are unchanged.
- A TimeLiner schedule or selection-set file whose tasks or folders nest deeper than 256 levels is rejected with `InvalidDataException` instead of overflowing the stack and ending the process. In `NwcDocument.Open` the sets of such a stream are not read and reported as the error `selection-sets-unreadable`, and such a schedule is reported as `timeliner-unreadable` like XML that does not parse (so `Strict` rejects either file; set data that is no XML is still skipped quietly, and streams are taken for set data and read as before; for a stream that the catalog puts inside a geometry record, which may be the rest of a record whose mesh name reads as set XML, the diagnostic is a warning); 6000 nested tasks (574 bytes compressed) or 20000 nested folders took down the host before. The writers (`Save`, `Write` and saving a document with such sets or schedule) refuse deeper trees with `ArgumentException` before they create or replace anything, so a saved file always reopens; this includes `NwcNwfManifest.Save` and `NwcAssembly.SaveNwf`, which now build the sections that can be refused before replacing the file and stream the rest as before. The selection-set writers enumerate their input once. `NwcAssembly.OpenManifest` reads only the manifest's model list, so too-deep selection sets it never used do not stop it from loading the models, and `NwcNwfManifest.Read` hands the set and appearance sections to their readers without re-indenting them, so a manifest with 16,000 nested folders is refused without allocating gigabytes first.
- `NwcSpatialIndex.Raycast` and `RaycastAll` find meshes when an axis-aligned ray runs in a face of a bounding box; the slab test computed 0 × ∞ there and skipped the box.
- `NwcClashGrouper.GroupByProximity` writes the cluster distance in group descriptions with a decimal point under every regional setting, like the clash XML and BCF output.
- The HTML clash report writes volumes, clash centres and bounding boxes with a decimal point under every regional setting; under a culture such as ru-RU a centre read `(1,500, 2,000, 3,000)`, which could not be told apart from six numbers.
- A TimeLiner candidate stream with a binary header and a payload that fails to parse as XML no longer makes `NwcDocument.Open` throw `XmlException`; the document opens with no schedule from it and reports a `timeliner-unreadable` error diagnostic with the stream index, so `Strict` still rejects the file. The header does not prove that the stream holds a schedule: a split geometry chunk can start with the same words. The first TimeLiner stream is still the only candidate, as before. Other TimeLiner payloads are read as before.
- Read the declared length unit from Revit root partitions (#366).
- Read parametric disks and cylinder sides with subdivision codes 1 to 7 instead of only 3. Codes 1 to 3 give 8, 16 and 32 segments, and codes 4 to 7 give 32, 64, 128 and 256. A different count in the file is still rejected (#310).
- Read cylinder sides whose stored box follows the line between their two centers instead of the stored cross-section basis, instead of rejecting them as `bounding box differs from the record's` (#310).
- Read declared length units from root partitions written by the SketchUp loader (`lcldskp`) and the `nwexportdbx` and `nwexportrevit` exporters.
- Preserve the declared root partition unit when a light omits its last value before a new class-27 light.
- Read NWD partition lights that end one value early before any other light or before the source metadata of any loader, not only DWG, RVM and VUE (#310).
- Read partition lights of classes 28 and 29 in NWD hierarchies (#310).
- Keep 64-bit MicroStation element ids, including negative ones, instead of rejecting them as `class-66 value ... is outside 1..2147483647` (#310).
- Read packed point records with normals so they no longer prevent the rest of the geometry from loading.
- Read class-97 appearance attributes and class-180 attributes in NWD partition property streams. Neither adds node properties (#310).
- Read `.nwc` files whose fragment appearances or class-200 materials use shared material index 1, instead of rejecting the index as `back-reference to unknown id`.

### Performance

- Avoid allocating unused child, property, hyperlink and mesh lists when reading large scene trees.
- `OnMeshPlacement` no longer keeps a table of all fragments or the parsed objects behind it. On generated files with 1,000,000 placements the smallest managed heap that opens the file with a scratch directory and `KeepStreamCatalog = false` fell from 574-1084 MiB to 160-478 MiB (#368).

## [0.22.0] - 2026-12-19

### Changed

- **Breaking:** IFC spatial objects, types and their aggregation, containment and type relationships now use the source model key (the ordered model keys for an assembly) in their GlobalIds. This prevents unrelated exports with different source keys from sharing these ids. These ids change once when re-exporting older files; mesh product ids are unchanged (#353).
- A rejected NWD geometry record is reported with its length from the table of contents, and a rejected corner count with both numbers, for example `corner count 3 is below p1 4` (#310).

### Fixed

- Keep IFC and BCF element IDs distinct when a literal source key matches the generated key of a repeated source. Unaffected assembly model keys stay unchanged.
- Read NWC and NWD hierarchies where a named group omits its class-52 username, preserving the group name and its children.
- IFC export of a document or assembly now throws `InvalidDataException` if applying a mesh placement produces a non-finite vertex. With `WorldCoordinates` enabled (the default), earlier versions silently wrote local vertices at the wrong location. Local-coordinate export is unchanged (#352).
- Read triangle records whose corner count equals the render vertex count, as some `.nwd` files write them, instead of rejecting them as `corner count 4 is not above p1 4` (#310).
- Skip class-181 geometry records, which are reported to be point-cloud voxel references, instead of failing the whole file with `class 181 is not 94, 95, 96, 103, 104 or 105`. Fragments that refer to them leave `Meshes` and `Transforms`, and the ids of the others stay their fragment indices. The new `pointcloud-reference-skipped` warning in `NwcDocument.Diagnostics` counts the fragments left out. The records are not read, so no point data is (#310).
- Read the progress column of TimeLiner CSV, both from `NwcTimeLinerCsvSerializer` and from legacy CSV schedules embedded in `.nwc` files, instead of leaving every task at 0 %.
- Read TimeLiner CSV fields that `NwcTimeLinerCsvSerializer` writes: quoted text keeps its commas, quotes, line breaks and surrounding spaces instead of splitting the task across rows. A quoted field that is never closed no longer swallows the rows after it, and the reader warns about it.
- Write characters outside the Basic Multilingual Plane (emoji, rare CJK ideographs) in IFC strings as `\X4\` codes instead of splitting their surrogate pairs into two `\X2\` codes that readers decode as broken text.
- Read class-92 publish attributes in NWD partition property streams (#310).
- Read nested partitions in federated NWD hierarchies (#310).
- Read legacy material and light selectors in NWD hierarchies, including `-1` and a material selector followed by a new group (#310).
- Name the slot in "null pointer" errors of the NWD hierarchy, such as `null pointer in class-53 node username`, instead of one message for every slot (#310).

## [0.21.0] - 2026-12-14

### Added

- Export IOScene scenes from federated CLI inputs, including folders, NWF files, XML manifests and repeated input flags (#321).
- Expose disk and cylinder-side source parameters through `NwcMesh.RoundGeometry` when available (#331).
- Include the owning scene node ID in JSON mesh summaries when a mesh is linked to the scene tree (#333).
- Keep the original element GUID, Revit IFC override and imported IFC ID separate in `NwcWriter.WriteNative`, even when property tabs have the same localized label.
- Override the CLI decompression limits per stream and per file with `--max-decompressed-stream-bytes` and `--max-total-decompressed-bytes` (#310).
- Include model units and source byte size, line segment counts, property types and internal names in JSON when available. Export numeric properties supplied without display text.
- Read quantised positions in geometry records, and geometry stores written without compression: plain positions, one attribute entry per vertex, and plain strip and corner arrays whose width follows the format version (#310).
- `NwcWriter.WriteNative` writes point sets with optional per-point colours alongside triangle and line meshes.
- `NwcWriter.WriteNative` keeps rotations, signed uniform scales and explicit affine mesh placements instead of rejecting them or dropping the matrix.

### Fixed

- Read embedded partition lights with class-182 assets, including short light records before another light or the partition source metadata.
- `NwcAssembly.ToDocument()` keeps property tabs, element links and a common length unit, and no longer confuses identically numbered geometry from different files in the scene adapter.
- Read zero-valued type-16 properties in class-182 appearance assets in both fragments and hierarchy attributes (#310).
- Preserve signed 64-bit property values (type 15) in `.nwc` saves and in flat property records.
- Read class-55 appearance override words from the appearance flags (bits 64, 2, 4, and 8 from format version 405) instead of the `0x71`/`0x61` special cases, and accept appearances without a class-54 material, which get an inferred neutral material. Streams that only read under the earlier rules still do (#310).
- Reopen native caches written from a single root node that owns geometry directly.
- Read zero-subdivision disks and cylinder sides without losing their fragment links. Validate round fragment bounds against the section and retain an envelope that contains the reconstructed vertices.
- Preserve known length units when saving and reopening `.nwc` files, including units set with `NwcReaderOptions.LengthUnit`.
- Read declared units from VUE root partitions with legacy lights (#332).
- Keep revision suffixes in model root labels and recognize Windows source paths on Unix (#342).

### Performance

- Reduce memory use by deferring stream decompression and using smaller buffers for decoded geometry (#312, #313, #340).
- Compute exact mesh world bounds without a temporary array of transformed vertices (#338).
- Avoid full-size temporary vertex and normal arrays when converting scenes (#343).
- Compress native geometry in chunks without buffering the full raw segment (#344).

## [0.20.0] - 2026-12-08

### Added

- Read the declared length unit from supported NWD root partition metadata. Explicit `NwcReaderOptions.LengthUnit` overrides still take precedence (#307).
- Read packed geometry tables and four-byte-aligned triangle records in geometry-only NWD caches (#303).

### Fixed

- Read legacy DWG partitions with empty GUID stores, inline entity handles, DWG insert and pose transforms, and short partition trailers with back-references (#301, #302, #305).
- Read legacy typed appearance assets in fragments and hierarchy attributes, and retain arbitrary-plane vectors and origins as properties (#304, #306, #308).
- Open legacy partition hierarchies whose property stream table is absent or empty (#308).
- Accept single-precision rounding at individual triangle bounds and planar meshes on one face of a symmetric stored extent (#309).

## [0.19.0] - 2026-12-06

### Added

- Read parametric disks and cylinder sides as triangle geometry, and preserve non-uniform scaling and mirrored placements in affine fragment poses (#291).
- Expose the original IFC element identifier as `NwcNode.SourceIfcGlobalId` and `sourceIfcGlobalId` in scene-tree JSON (#291).

### Fixed

- Read IFC string properties, 64-bit property values and class-76 text properties in Navisworks model files (#291).
- Preserve line normals and class-96 point geometry. The scene adapter retains point geometry (#291).
- Open mixed IFC/DWG models with named materials, shared assets, material selectors and additional fragment appearance records. Preserve CAD annotation text, bounds and placement (#291).
- Read partition lights and references to shared lights in NWD scene trees (#291).
- Replace encoded surrogate code units in object-graph strings with U+FFFD while validating the remaining UTF-8 bytes (#291).

## [0.18.0] - 2026-11-23

### Added

- `--max-property-refs` and `NwcReaderOptions.MaxExpandedPropertyReferences` let callers raise the expanded scene tree property reference limit for large models (#288).

### Fixed

- `NwcAssembly.ToDocument()` preserves explicit node visibility when copying the assembly tree (#286).

## [0.17.0] - 2026-11-20

### Added

- `NwcNode.IsHidden` reads the node visibility flag, and `NwcWriter.WriteNative` preserves hidden nodes, their geometry and the visibility overrides used by Navisworks (#282).
- Federated assembly reads and compatibility exports offer cancellable asynchronous entry points. Clash detection also accepts cancellation and reports progress (#272, #276, #277).
- `NwcGlbExportOptions` supports Y-up conversion, unit scaling, precision-preserving recentering and optional saved cameras in GLB exports (#45).

### Fixed

- Path-based Wavefront OBJ export writes a sibling `.mtl` with diffuse colors and opacity from mesh materials (#93).
- Read raw and quantised mesh UVs and Generic diffuse image references with XRef remapping. OBJ/MTL and GLB exports preserve the UVs and link to external diffuse images (#93).

- The HTML viewer exposes keyboard access to its controls (#278).
- Measurements and camera exports apply the model length unit (#279).

### Performance

- Clash detection and grouping use spatial pruning (#280).

## [0.16.0] - 2026-11-19

### Added

- `NwcWriter.WriteNative` preserves line segments and their vertex colours in interoperable NWC caches.

## [0.15.1] - 2026-11-19

### Fixed

- Revit-exported NWC files can use class-66 element ID flags `0x00020000` and share a pose across fragments. The reader accepts both encodings and preserves the element IDs and mesh placement (#261).

## [0.15.0] - 2026-11-19

### Added

- `NwcWriter.WriteNative` writes interoperable 448 NWC caches without Autodesk software. It preserves triangle
  geometry, mesh ownership, the element tree, IFC GlobalIds, colours and property display text.
  `NwcWriter.Write` and `NwcDocument.Save` retain their existing output layout.
- NWC writer caches that carry the explicit `IOExtend.NwcWriter.Scene/1` option reopen in metres with their recorded
  mesh owners and property tabs. This lets the scene adapter show converted RVT geometry and element properties.
- `NwcDocument.SaveJsonAsync` exports to a path or stream on a thread-pool thread and accepts cancellation and progress.

### Fixed
- The container reader rejects zlib data that ends before the trailer is validated, even when the payload ends with bytes matching its own checksum.
- Eager container reads of mixed DEFLATE streams with a large stored prefix and a short coded tail inflate directly into the final payload on replay, reducing buffer copies.
- Document saves to an NWC or JSON path replace the destination only after the write succeeds. The container reader and both document exporters check cancellation during processing.
- GLB identifies NwcIO as the generator when exporting a document.
- GLB geometry export packs the BIN chunk in bounded batches into a temporary file. It checks the
  aligned chunk and container sizes, and a failed path-based export preserves the destination.
- GLB packing reserves space for a batch of vertices or indices at a time and normalizes triangle normals as it writes them.

### Changed
- The container reader scans seekable inputs in blocks with 64-bit offsets. Non-seekable inputs are spooled to a temporary file. With `KeepStreamCatalog = false`, parsers inflate payloads on demand.
- The container reader usually inflates each candidate once during scanning. It uses the location of the validated zlib trailer to find exact stream lengths and repeats inflation when that location is ambiguous.

## [0.14.0] - 2026-11-18

### Added
- `.nwd` scene trees with partition nodes (class 32) are decoded: each appended model is a top-level `LcOaPartition` node named after its source file, with its children, and its trailer is read for length (docs/format-notes.md §2.2). `NwcDocument.Open`, `NwcAssembly` and `NwcIO.Scene` no longer throw `NotSupportedException` for them, and the CLI no longer needs `--no-tree` to open such a file.

### Fixed
- Files saved by Navisworks 2026 that broke the strict geometry and fragment readers now open: a fragment without a pose sits at its class-93 centre `c`; triangle records may carry a colour slot (read for length and dropped) and line records may come without one; one of the two quantised UV bit widths may be 0.

### Changed
- The native Navisworks engine and scene adapter build independently of the frozen viewer, exporters, spatial queries,
  appearance profiler and external schedule adapters. The regular packages retain their public APIs and CLI commands.

## [0.13.0] - 2026-11-17

### Added
- Cancellation and progress overloads for `.nwc` and JSON export: `NwcDocument.Save`, `NwcDocument.SaveJson` and `NwcAssembly.SaveJson` (path and stream). Existing signatures are unchanged; the new overloads report `export-nwc` and `export-json` phases and check the token before and after the exporter. `NwcDocument.SaveAsync` passes the token into the `.nwc` overloads. `NwcAssembly.SaveJson(path, ...)` writes a temporary file and moves it over the target, so a cancelled export keeps an existing file.
- Cancellation and progress overloads for `NwcDocument.Open`, `NwcAssembly.LoadFromDirectory` (also with several patterns and recursion) and `NwcAssembly.OpenNwf` and `NwcAssembly.OpenManifest`, plus `OpenAsync`, `LoadFromDirectoryAsync`, `OpenNwfAsync` and `SaveAsync` (`.nwc`) wrappers on `Task.Run`. `NwcProgress` reports `read-container`, `read-geometry`, `open` and per-model `load-models` counts (`OpenNwf` counts every reference, so `Completed` reaches `Total`). The token is checked between phases and models; a running container read is not interrupted.
- `meshes-skipped` reader diagnostic: `NwcDocument.Diagnostics` reports geometry records that the lenient reader path skipped (vertex count out of range, truncated or malformed record). `nwcio --report` prints `NwcDocument.Diagnostics` and `NwcAssembly.Diagnostics` for a single file, a folder and an `.nwf`.
- Reader diagnostics also cover property-scanner failures (`property-scan-failed`, Warning: the first malformed string a property scan met, with its stream index and byte offset; not raised on the strict DbCache path) and are written to document and assembly JSON as a `diagnostics` array. `NwcReaderOptions.Strict` throws `InvalidDataException` when an error-level diagnostic is recorded.
- `HierarchyParser` keeps linked Revit placements instead of throwing: a repeated element under another parent is marked `NwcNode.IsLinkPlacement` and points at the first placement. `NwcSceneReader` writes each placement as its own `SceneModel`, so its geometry and `SourceId` are preserved without duplicate ids inside one model.
- `NwcIO.Scene` converts an `NwcAssembly` into one scene with one `SceneModel` per component document, unique keys from file names, and scene-wide element, geometry and material ids. The `.nwf` document itself is skipped when components exist.
- `NwcIO.Scene` writes Revit level elevations in metres from the level's `LcRevitData_Parameter` length property; a missing, non-finite or unknown-unit value stays null.
- `NwcIO.Scene` converts saved viewpoints to `SceneViewpoint`s (camera position, target, up, field of view in radians, near/far in metres and projection).
- CLI `--scene <file.json>` writes the opened `.nwc`/`.nwd` document as an `IOScene` document through `NwcIO.Scene` (diagnostics go to stderr as `Scene <Severity>: <Code>: ...`); `--scene-length-unit ft|m|cm|mm` sets the unit when the file does not declare one. It is rejected for folder, `.nwf`, `.nwf.xml` and multi-`-i` input and together with `--no-meshes`, `--no-materials`, `--no-transforms` or `--no-tree`.
- `NwcDiagnostic` and `NwcDiagnosticSeverity`, with `NwcDocument.Diagnostics` and `NwcAssembly.Diagnostics`: reader warnings for data that was skipped or substituted. `ContainerTrailingGap` reports bytes after the last container stream (including a zlib stream dropped for a bad or missing Adler-32 trailer, #159), and `NwfUnresolvedXref` and `NwfSkippedXref` report the external references of a `.nwf` file that `NwcAssembly.OpenNwf` could not load. An assembly carries the diagnostics of its documents.
- `NwcIO.Scene` diagnostics for document content the conversion leaves out: `xrefs-skipped` (Warning, with the number of external references, for example the models of a `.nwf` file), `selection-sets-skipped`, `timeliner-skipped` and `clash-tests-skipped` (Warning, each only when the document has that content), and `properties-skipped` (Info, the number of property values left out for a reason other than an unknown unit). A document with none of this content gets none of them.
- `NwcAssembly.GetModelIndex` and `GetModelOf` return the source model of a mesh (-1 or `null` for a mesh outside the assembly). The assembly root and the synthetic model nodes get negative node ids, so they no longer share an id with a document root (0).
- `NwcAssembly.ToDocument()` and `SaveNwc(path)` write the federated assembly as one `.nwc` with a neutral file info (`<Name>.nwc`, loader `LcOpNwcIOAssembly`, no `.rvt` origin or `LcOpRevitExport`). The file keeps the meshes with their transforms, GUIDs, viewpoints, the assembly scene tree (copied and numbered depth-first from 0, so the node ids of different models no longer collide), the assembly `SelectionSets` and `TimeLiner`. Selection sets and TimeLiner tasks stored in the source models bind to the ids of their own tree and are not carried over. The CLI `.nwc` output (`-o` and `--nwc` for a folder or `.nwf`) uses it instead of writing only the meshes under a `.rvt` name.
- CLI input forms: repeat `-i/--input` (with `-o/--output`) to build one assembly from several `.nwc`/`.nwd` files, pass a `.nwf.xml` manifest as input, and add `--recursive` and `--pattern "*.nwc;*.nwd"` for a folder. New `NwcAssembly.OpenManifest(path)` loads the models a `.nwf.xml` lists (missing and unsupported entries land in `UnresolvedXRefs`/`SkippedXRefs`, the CLI warns about them) and `NwcAssembly.LoadFromDirectory(dir, patterns, recursive)` takes several patterns and recursion, with duplicates removed and a deterministic order. `--recursive` and `--pattern` are rejected for inputs other than a folder.

- `NwcPropertyRecord` carries the typed value of a property next to the text `Value`: `IntValue` (types 0, 2, 3 and 5), `DoubleValue` (types 1, 6, 7, 10, 11) and, for reference properties (type 8), `ReferenceId`, `ReferenceTag` and `ReferenceClass`. The scanner fills them and the `.nwc` writer writes them in preference to the text, for flat records and for node properties, so a reference no longer loses its target on a read and write.

### Breaking
- `NwcIO.Internal.*` types are now `internal`; only the documented public surface ships in the package. `NwcJsonExportOptions` remains public. Package validation runs on `dotnet pack` against the 0.12.1 baseline, with `CompatibilitySuppressions.xml` recording the intentional type removals.

### Changed
- The CLI folder and `.nwf` assembly paths now share one `ProcessAssembly(NwcAssembly, …)` pipeline. Default output paths and the `NwcIO Assembly Report` / `NwcIO NWF Assembly Report` labels are unchanged; the folder path only loads the assembly and the `.nwf` path only loads the native file before delegating.
- **Breaking:** for files read without the DbCache directory, `MaterialParser` no longer adds the Concrete and Rebar presets, no longer picks a mesh's material by its name or size (bounding box above 2000) or falls back to the first material, and no longer guesses a material colour from its name. A material named in property records keeps its colour from a `revit_Color` record, otherwise a neutral grey. Every mesh without a material shares one `Default Material` (a fresh instance per document, listed in `NwcDocument.Materials`, so JSON `meshes[].material` always resolves). New `NwcMaterial.IsInferred` is `true` for a fallback material or colour; it is now settable. The strict (DbCache) path is unchanged.
- `NwcReaderOptions.MaxMeshVertices` (default 200,000) sets the vertex cap of one geometry record on the lenient reader path. Class 95 records and two-vertex records now read as line meshes (`LineIndices`) instead of triangle strips or being dropped.
- The `NwcIO` and `NwcIO.Cli` package tags no longer name the frozen viewer and coordination extras (`clash-detection`, `clash-matrix`, `clash-grouping`, `model-diff`, `diff`, `grid-system`, `grids`, `measure`, `measurement`, `bcf`, `bcfzip`, `html-viewer`, `webgl`, `spatial-index`, `bvh`), and the `NwcIO.Scene` package has its own tags (`navisworks`, `nwc`, `ioscene`, `scene`, `bim`).

### Fixed
- Duplicate mesh ids on the lenient TOC reader path resume the free-id search from the last fallback, keeping probing linear for files with many duplicates. A deterministic probe-count test guards against quadratic regression. (#248)
- The saved-view reader now accepts perspective records (`projection = 0`) as well as orthographic ones and sets `NwcCamera.Projection` from the stored flag.
- The CLI `--report` for a `.nwf` input prints `Total Materials:`, and the one-line `.nwf` summary counts the materials, as the folder report already did.
- `NwcDocument.Save` throws `ArgumentException` naming the property when a property record has a value type outside 0..13 (it used to write a 4-byte zero that corrupted the stream) or an `IntValue` outside the 32-bit range for types 0, 2 and 3.
- Assembly OBJ export prefixes every object name with its source model (`M2_Arch/Mesh_0`), and the CLI `--raycast` hit on a folder or `.nwf` assembly prints the same label as `Model=M2_Arch`, so meshes with equal ids from different models can be told apart.
- The CLI passes `--no-meshes`, `--no-materials`, `--no-transforms`, `--no-tree` and `--catalog` to folder and `.nwf` inputs (they were ignored there), adds the BVH line to the `.nwf` report with `--bvh-stats`, and rejects options it would silently ignore with exit code 1: `--nwf-xml` and `--clashes` for a single file, and `--sets-xml`, `--timeliner-csv`, `--grids` and `--export-grids` for a folder or `.nwf`.
- The Primavera XER writer no longer writes a byte-order mark, writes one `PROJWBS` row per task with `parent_wbs_id`, ends the file with a `%E` record and adds an `nwcio_task_type` column (the standard `task_type` stays `TT_Task`), so task hierarchy and `TaskType` survive a write and read. The reader rebuilds `Children` only for files that have the `nwcio_task_type` column and only while `wbs_id` is unique among tasks; otherwise the tasks stay flat and `NwcTimeLinerSchedule.Warnings` says why, as it does for a `parent_wbs_id` cycle. `Open`, `Read` and `Write` take an `Encoding`; the reader warns when text could not be decoded, and the writer throws `EncoderFallbackException` for a character the encoding cannot represent instead of writing `?`.
- The CSV, TimeLiner XML, Microsoft Project XML and Primavera XER readers no longer take the task id, start or end from the clock or a random GUID. A task without an id gets `row-N` or `task-N`; a task whose planned start is missing or invalid starts at its valid end minus the default length (7 days for CSV and TimeLiner XML, 1 day for MS Project and XER), and only a task with neither date keeps the `1970-01-01` placeholder, which `OverallStart` and `OverallEnd` ignore. Each substitution is listed in `NwcTimeLinerSchedule.Warnings`.
- The HTML viewer no longer drops geometry silently or corrupts meshes above 65,535 vertices: geometry is embedded as base64 `Float32` positions (relative to the chunk centre) and 16-bit indices instead of JSON number arrays (the `nwc-data` mesh chunks now carry `positions`, `offset`, `indices` and `indexBits`), and `NwcHtmlViewerOptions.MaxMeshVertices` is a budget on the vertices written: a mesh that does not fit is skipped (the first mesh too) and later smaller ones still export. The skipped count shows in the HUD, `NwcHtmlViewerExporter.SaveWithResult`/`WriteWithResult` return it as `NwcHtmlViewerExportResult`, and the CLI warns on stderr. Triangles with indices outside the vertex buffer are left out of small meshes as they already were for large ones.
- The selection-set XML exchange (`NwcXmlSetSerializer`) keeps the `flags` attribute, the internal category and property names and the value data type of search conditions (`NwcSearchCondition.Flags`, `InternalCategory`, `InternalProperty`, `ValueType`) through a read and write instead of dropping them.
- IFC export converts coordinates with the document length unit when it is known: a document in metres exported with `NwcIfcLengthUnit.Metre` keeps its coordinates (before, `ConvertMmToMetres` scaled them by 0.001), and a document in feet is converted to the output unit. A document with an unknown unit keeps the `ConvertMmToMetres` behaviour.
- The HTML viewer's 4D playback follows `NwcTimeLinerSchedule.GetNodeStateAt`: a node with several tasks is in progress while any of them runs, the end of a task is inclusive, the last slider position shows the work after the last task, the node looks as the task that drives it at that time says (a node built and then demolished is shown and hidden accordingly), and the date label uses the schedule's UTC offset (`timeliner.offsetMinutes` in the embedded JSON).
- Clash ignore rules are evaluated by one shared `NwcClashRule.ShouldIgnore` in the single-model detector, the federation detector and the clash matrix. `IgnoreSameGroup` and `IgnoreSpecifiedProperty` now take effect, two elements without a layer are no longer treated as sharing one (`Layer` is `null` instead of `"Default"`), and the matrix fills `Node` and `Layer` on its results. `NwcClashDiscipline.SetName` filters the matrix by selection set (also sets inside folders) and a set no model contains throws `ArgumentException`, as in the detector.
- The appearance profiler creates one material per rule and every element the rule matches shares it, with a distinct `Id` per rule, instead of one material with a repeated `Id` for each matched node. GLB export writes a single material entry per rule. (#210)
- Clash tolerance is applied. `NwcClashTest.Tolerance` filters shallow penetrations for Hard tests (also in the clash matrix) and, for Clearance tests, reports meshes whose shortest distance is within the tolerance (positive `Distance`; meshes without triangles are skipped), and `NwcAssembly.FindClashes(tolerance)` and the CLI `--clash-tolerance` option report boxes closer than the tolerance, with the clash point at the middle of the gap. The tolerance is in document length units. (#208)
- `NwcClashTestType.Duplicates` and `Conservative` are implemented instead of running as Hard, in `NwcClashDetector` and in the clash matrix. Duplicates reports meshes with the same world vertices (within the tolerance) and the same triangle and line indices, whatever their transform, name or material, and skips empty meshes; Conservative reports world bounding box overlap. (#211)
- IFC and JSON export stream their output while writing instead of building it in memory (the JSON writer flushes after every 64 KiB in all large sections), and GLB export holds the binary payload in a temporary file (memory if TEMP is not writable) with 64-bit buffer offsets, so a model whose payload does not fit one managed array no longer fails; a payload over the 4 GiB GLB limit throws `InvalidOperationException`. A failure part-way through `SaveIfc`, `SaveJson` or `SaveGlb` to a path removes the partial file; with a caller-supplied stream or writer the output may be incomplete. (#207)
- **Breaking:** IFC GlobalIds and the clash and BCF component ids are deterministic and no longer random or derived from STEP numbering: the same input gives the same ids on every export. An element id hashes the model source path (the position in the assembly is added when models share one), the authoring IFC GlobalId or `ElementGuid` of the element the mesh belongs to when it has one, and the mesh id, so every mesh of an element keeps its own id. Spatial, relationship, property-set and type ids hash fixed role keys. Ids written by earlier versions change once.
- IFC export skips meshes without a valid triangle instead of writing an empty `IfcClosedShell`, and writes a mesh whose triangles are not a closed surface (vertices welded by position) as `IfcOpenShell` in an `IfcShellBasedSurfaceModel` (IFC2x3) or an `IfcTriangulatedFaceSet` with `Closed` unknown (IFC4), instead of declaring it a solid.
- The mesh reader numbers geometry records by their position in the table of contents: a record it skips (malformed, or with a coordinate beyond the 1e8 limit) no longer shifts the fallback `Id` and `Name` (`Mesh_<n>`) or the positional transform of the records after it, so those meshes keep their file placement and the `Id`-derived IFC and BCF GUIDs follow the record number. Files read without a table of contents keep numbering by accepted mesh.
- The `.nwc` writer keeps the names, hierarchy and property value types of a tree passed as `RootNode`: the model root is written as the root record and each node record carries a writer-specific parent marker that the lenient scene-tree builder reads, including after `Open` and `Save`. The explicit-parent chain obeys the same 256-level limit as the strict reader, and the limit is checked before the recursive transform and GUID passes. (#199)
- The `.nwc` writer stores the camera field of view, far distance and projection, comments, id, section planes and section box of saved viewpoints in a trailer after each viewpoint record, and the reader restores them (several viewpoints that differ only by their sectioning are all kept). Files without the trailer, including every Navisworks file, keep the 60° default field of view; the double at record offset +84 is not read as degrees. The writer rejects viewpoints with more than 1,024 comments, comments over 65,536 bytes or more than 64 section planes, which the reader would not accept.
- The container reader caps the decompressed size of each zlib stream (512 MiB) and of all streams together (2 GiB; `NwcReaderOptions.MaxDecompressedStreamBytes` and `MaxTotalDecompressedBytes`), so a crafted file fails with `InvalidDataException` instead of exhausting memory. Streams rejected for a bad trailer count toward the total and a rejected stream after a gap is no longer inflated twice. (#194)
- IFC export writes the attribute list the selected schema defines for every entity it emits (`IfcBuilding`, the classified products, door, window and reinforcing-bar types, `IfcSurfaceStyleShading`), and in IFC2x3 `IfcStyledItem` refers to an `IfcPresentationStyleAssignment`. IFC2x3 requires `NominalDiameter` and `CrossSectionArea` on `IfcReinforcingBar`; the file has no such data, so `1.` and `0.` are written as placeholders there (IFC4 writes `$`).
- The `.nwc` writer stores the triangle indices, mesh id and name of every mesh in a trailer after the positions, and the reader restores them, so meshes whose triangles are not one strip round-trip exactly instead of being rejected. `NwcWriter` now rejects only indices outside the vertex buffer. Mesh names read from a file are stripped of control characters, and `ObjExporter` sanitizes names (including U+2028/U+2029) and falls back to `Mesh_{Id}` for blank names. (#191)
- The scene tree built without a `DbCache` stream no longer depends on Russian Category/Family/Type markers: the marker table covers more languages (including Italian and Portuguese), unknown markers are placed by first appearance below the levels already taken in the layer, and material definitions stay properties instead of becoming nodes that shift element GUIDs.
- IFC export takes the element name and IFC GlobalId from the scene-tree node a mesh is linked to (the owning element of a leaf when it has one) instead of the mesh name and a mesh-id hash. The product GlobalId is derived from that id plus the mesh id and the model key, so several fragments of one element and copies across assembly models keep distinct ids. (#193)
- The `.nwc` writer keeps `NwcTransform.Id` as it is (the first transform no longer gets id 100) and writes duplicate ids as separate records instead of throwing, which lets merged documents be exported. Each mesh keeps its own transform through a writer-side link stream (`NWTL`, an index into the written transform list, -1 for none), and transforms referenced only by a mesh are written too. The transform stream carries a new `NWTR` marker. Files without these streams bind transforms to meshes by position as before. Reading a transform stream that carries the `NWTR` marker throws `InvalidDataException` when it holds fewer or more records than it declares, because the link indices would otherwise point at the wrong transforms. (#200)
- The TimeLiner CSV, Primavera XER and Microsoft Project XML writers write every date as a UTC instant (`UtcDateTime`). These formats have no UTC offset field and the readers parse their dates as UTC, so a schedule with a non-zero offset used to come back shifted by that offset. The files of such schedules now contain UTC times instead of the local wall-clock time; schedules at offset zero are unchanged. Instants round-trip to the precision of the format (minutes in XER, seconds in CSV and Project XML).
- Microsoft Project XML import skips the project summary task (`UID 0` / `OutlineLevel 0`) instead of adding it as an extra root, and export writes the full elapsed `Duration` (`PT#H#M#S`) instead of truncating to whole hours. Task `Notes` now carry the selection set and task type on separate escaped lines, so a set name may contain `|`; files written by earlier versions (`Set: X | Type: Y`) are still read, but earlier readers do not understand the new multi-line form.
- `NwcSceneResult.Diagnostics` and `docs/scene.md` say what the conversion reports: what it left out of the document and could detect, not what a document read with `ReadPropertyRecords`, `ReadMeshes` or `ReadMaterials` off already lacked. `docs/scene.md` names `.nwf` under Limits and says that length, area, volume and angle values are left out while the unit is unknown, not while it is not feet.
- The release workflow runs on tag pushes only and fails before anything is built or pushed unless the tag equals `v<Version>`. It can no longer be started by hand from a branch, and its release step runs `gh release create --verify-tag`, so it never creates a tag and the release tag is always the commit the packages were built from.

- The container reader inflates zlib streams in blocks instead of one byte per read and still measures each stream's exact compressed length (a second pass serves single bytes only from the last block), so streams whose trailer crosses a read boundary or that repeat identically are kept. `Read(Stream)` reads a seekable stream from its current position without a second copy and rejects inputs above 2 GiB with `IOException`. `LcRawStream.CompressedLength`, `NwcContainer.TrailingGap` and `LcUStreamHeader.FileOffset` are `long`.

### Documentation
- The README "Scope and frozen features" section states that JSON export is core and grows with the reader, and that the spatial index with raycast, section planes and boxes, and the redline types are frozen: bug fixes only. The README and the docs landing page lead with reading, writing `.nwc`, JSON export and `NwcIO.Scene`; the README, the landing page, the getting started page and the public API page mark the frozen features, and the last three link the scene adapter page.
- IFC export picks the entity class and the type name from the owning element's `Category`/`Family`/`Type`, `IfcEntity`/`IFC Type` properties, then the node class and name and the mesh name, and no longer from the material name. Keywords match at word starts only (`Drywall` is not a wall, `Outdoor` is not a door), and `Балкон`, `Крышк`, `Плитк` words are not read as beam, roof or slab.

## [0.12.1] - 2026-11-15

### Added
- `NwcDocument.IsRevitSource`: true for the Revit loader (`LcNwcLoaderPlugin:lcldrevit`) and the Revit NWC exporter (`nwexportrevit`), compared exactly.

### Fixed
- NwcIO.Scene treats `.nwc` files from the Revit NWC exporter as Revit files (levels, categories, types, grids, metres).
- `.nwc` files written by the Revit NWC exporter (loader `nwexportrevit`) read in feet (`LengthUnit`, `MetresPerUnit`).
- A partition header with a null source path (length -1) is read: `SourcePath` is null and the timestamp, size and loader plugin are read as for a header with a path.
- Translation-only fragment poses (class 14, `[3 x f64 t]`) are read instead of failing the file.

## [0.12.0] - 2026-11-14

### Added
- `NwcLengthUnit`, `NwcDocument.LengthUnit` and `NwcDocument.MetresPerUnit`: feet for caches written by the Revit loader (`LcNwcLoaderPlugin:lcldrevit`), `Unknown` otherwise.
- `NwcNode.IsElement` and `NwcNode.Element`.
- `NwcPropertyTab` and `NwcNode.PropertyTabs`; `NwcPropertyRecord.TabInternalName` and `InternalName`.
- `NwcNode.IfcGlobalId`: the element's IFC GlobalId, the same as `RvtIO.Scene` gives the element from the `.rvt`.
- `NwcMesh.GeometryIndex` and `NwcMesh.LineColors` (decoded line colour palettes).
- **`NwcIO.Scene`**: `NwcSceneReader` converts a Navisworks model file or `NwcDocument` into an `IOScene` `SceneDocument` in metres: the selection tree with element GUIDs and IFC GlobalIds, property tabs as sets with `nwc:` keys, shared geometry, file materials and line colours, Revit levels and grid lines. See `docs/scene.md`.
- **`NwcIO.Scene` NuGet package**: published on the `NwcIO` release tag and depends on exactly the same `NwcIO` version (`[X.Y.Z]`) and on `IOScene` `[0.1.0, 0.2.0-0.0)`; the release fails while it would depend on an `IOScene` preview.

### Changed
- **Breaking:** The partition header is read with its zero pads after the source path (to 4 bytes) and before the timestamp (to 8 bytes): `NwcFileInfo.SourceTimestampUtc` and `LoaderPlugin` are now read from every Navisworks model file, where 0.11 read them only when the path length was a multiple of 4 and no pad was needed. `NwcWriter` writes the same layout, so a file written by NwcIO 0.11 whose source path needed either pad opens without timestamp, loader plugin and export options (`NwcFileInfo.Options`), and one whose loader plugin name needed a pad (the default `LcOpRevitExport` does) opens without export options.
- **Breaking:** `NwcNode.ElementGuid` is the element's export GUID on Revit element nodes of the strict path (read from `LcOpGuidStore` by its element index), where 0.11 left it null; diff and set matching by `ElementGuid` now match these elements. On the strict path `NwcDocument.Guids` is the `LcOpGuidStore` table.
- **Breaking:** Opening a model whose tree places one element under two different parents (a linked Revit model) throws `NotSupportedException` unless `BuildSceneTree` is false; a malformed `LcOpGuidStore` or an element index outside it throws `InvalidDataException`.
- Property value type 9 is read as a string instead of failing the file.
- The expanded-property cap (134,217,728) counts each property tab reference as well as the records.
- **Breaking:** Strict-path node properties include the tabs and element id stored in `LcOaPartitionProps` (about a third of a Revit export's properties), in stored slot order; the element id is a one-property tab named by its key (`LcRevitId`). A file whose null attribute slots and `LcOaPartitionProps` roots or table of contents disagree throws `InvalidDataException`.
- **Breaking:** On the strict path each mesh's `Material` is decoded from the file (diffuse colour, alpha `1 - transparency`, the name of the nearest class-31 material or `Default`; `Roughness` and `Metallic` keep their defaults) and `NwcDocument.Materials` lists those materials; the name and colour heuristics and the Concrete/Rebar presets apply only to files read without the DbCache directory, so a model file opened with `BuildSceneTree = false` now has no materials (0.11 applied the heuristics; names need the tree). `NwcNode.Material` is null on the strict path. A non-finite value in any of a class-54 material's 14 floats makes a model file fail with `InvalidDataException` whenever meshes or transforms are read, with or without the scene tree and `ReadMaterials` (0.11 skipped those bytes).
- **Breaking:** `NwcSavedViewpoint.Id` is `Guid?`: null for viewpoints read from a file, which store no id (0.11 gave them a new random GUID on every read), and for Navisworks XML viewpoints without a valid `guid`; viewpoints made in code still get a generated id. BCF export gives a viewpoint without id a new GUID; JSON writes `null`; Navisworks XML omits `guid`. The field of view of a stored viewpoint is still the 60° default.

## [0.11.0] - 2026-11-14

### Changed
- **Breaking:** `NwcDocument.Open` (and `.nwf`/folder loading) reads Navisworks model files through the strict reader and throws `InvalidDataException` naming the segment when a file breaks the DbCache, hierarchy, fragment or geometry grammar, the record links or the input limits, where 0.10.0 returned a partial document. (#166)
- **Breaking:** Appearance-profiler XML now writes `greater_or_equal` and `less_or_equal` for the inclusive comparisons instead of `greater_equal` and `less_equal` (both XML formats read both spellings), and an unknown operator string throws `FormatException` instead of becoming `Equals`; a missing or empty operator still means `Equals`. Opening a file whose set XML holds an unknown operator now throws `FormatException` instead of loading the condition as `Equals`. (#114)
- **Breaking:** `NwcAssembly.OpenNwf` resolves relative references only under the `.nwf` directory (trailing subfolders first, then the bare file name); 0.10.0 checked the process working directory first. `NwcXRef.Exists(baseDirectory)` follows the same rule. References that resolve nowhere are reported in `UnresolvedXRefs` and the model is skipped. Models loaded from a `.nwf` can therefore differ from 0.10.0 (fewer duplicates, no unrelated working-directory files). (#124)
- **Breaking:** `NwcIfcExportOptions.Schema` now accepts only `"IFC2X3"` and `"IFC4"` (case-insensitive) and throws `ArgumentException` for anything else, including `null`, instead of silently selecting IFC2X3. (#125)
- **Breaking:** Write `NwcIfcExportOptions.Author` into the IFC `FILE_NAME` author list, which repeated `Organization` before. The `Author` default is now an empty string, so default exports have an empty author in the header and in the owner history's `IfcPerson`. (#128)
- **Breaking:** Both `NwcClashDetector.Run` overloads and `NwcDocument.RunClashDetection` throw `ArgumentException` naming the test and the set, for selections that use set names and no node ids or filter, when a named set exists in none of the models; a set present in only some models of an assembly does not throw. (#144)
- **Breaking:** Embed TimeLiner schedules in `.nwc` files as TimeLiner XML instead of CSV, which keeps the schedule name, task hierarchy, progress, node links and multi-line task names; files with the old CSV payload still open. Earlier NwcIO versions cannot read a schedule embedded by this version. Standalone CSV import and export are unchanged. (#150)
- **Breaking:** The container reader now checks the Adler-32 trailer of every zlib stream. A stream with a missing or mismatched trailer, such as one cut off at the end of the file, is dropped and its bytes are counted as a gap (`TrailingGap` at the end of the file); `Read` still does not throw. (#159)
- **Breaking:** `NwcWriter` validates the document before writing and throws `ArgumentException`, leaving the destination untouched, for input the reader would drop or change: an unrecognised header, meshes with a vertex count or coordinates outside the reader's limits, property records or scene-tree nodes with an empty name or class, and viewpoint names with unrecognised characters, an out-of-range UTF-8 length or leading/trailing spaces. A null or blank viewpoint name is still written with the `Viewpoint N` fallback. (#163)
- **Breaking:** NWF manifests now store `<Viewpoints>` and `<AppearanceRules>` as nested exchange XML and write the date in UTC; older files still load, but external consumers of the old flat `<Viewpoint>`/`<Rule>` elements must read the nested exchange XML. (#164)
- **Breaking:** BCF 2.1 exports from `NwcClashBcfExporter`, `NwcViewpointBcfExporter` and `BcfExporter` now validate against the official buildingSMART `markup.xsd` and `visinfo.xsd`: BCF namespaces and the placeholder `IfcProject` values are removed, elements are in schema order, `File/Date` is an element, `Components` are written before the camera, and `Lines` before the clipping planes. `NwcViewpointBcfExporter` keeps its `projectName` parameter but BCF 2.1 markup no longer stores it. (#165)
- **Breaking:** Model files now produce one `NwcMesh` and one `NwcTransform` per fragment. `Id` of both is the fragment index; node ids are depth-first preorder indices; `NwcMesh.Node` is its leaf, `NwcNode.Meshes` holds every placed mesh and `NwcNode.Mesh` the first. Records shared between fragments share arrays. Persisted ids and IFC/BCF GUIDs derived from them change for these files. (#166)
- **Breaking:** `NwcNode.Transform` and `NwcNode.ElementGuid` are null on the strict path. (#166)
- **Breaking:** Opening a `.nwd` whose hierarchy holds partition nodes (class 32) throws `NotSupportedException` unless `BuildSceneTree` is false. The CLI appends a `--no-tree` hint and still exits with code 3. `--no-tree` (which skips reading the scene tree and is required to open a `.nwd` with partition nodes) now also applies to `.nwf` input, folder input and the `--diff` baseline. (#166)
- **Breaking:** `NwcWriter` rejects, before writing, transforms with a scale other than 1, meshes that hold line segments and meshes whose triangles differ from the single strip the reader rebuilds over the positions, with `ArgumentException`. (#166)
- **Breaking:** Clash detection skips pairs of fragments that belong to the same element, with or without the scene tree, and so does the box-only clash matrix; federated clash items take the parent layer name as `Layer`, as single-document runs do; `ExplicitNodeIds` match node ids (mesh ids for meshes without a node). (#166)
- **Breaking:** `NwcDbCacheEntry.Offset` is an absolute file offset, `Extra` is `a + b*2^32`, and `NwcDbCacheDirectory.DatabaseName` is the name of the `LcOpDBCache` entry or `""`. The directory is parsed only when its head is -1 and its entries fill the stream exactly; other `LcOpDBCache` streams leave `NwcDocument.DbCache` null. (#166)
- **Breaking:** Clash XML written by `NwcXmlClashSerializer` now contains elements and attributes that are not in the Navisworks clash report schema (`selectiona`/`selectionb` in every test, `guid`, rule attributes, comment `status` and `date`, an `O`-format date `value`), so a consumer that validates it against that schema can reject it. (#161)
- GLB, OBJ and IFC export reverse triangles of mirrored placements, only when baking world coordinates. The triangle clash detector never tests line-only meshes as triangles; diff and appearance rules use every mesh of a node; grids take the first line mesh of a node. (#166)
- The JSON `transforms` block writes `"scale"` when the pose scale is not 1; unscaled output is unchanged. HTML viewer selection-set clicks match meshes by node id, and diff geometry counts cover every fragment of a node. (#166)
- `NwcReaderOptions.ReadPropertyRecords = false` leaves node properties empty on the strict path as well. (#166)
- Non-finite position floats and non-finite geometry box floats make a model file fail with `InvalidDataException`. (#166)
- The reader bounds crafted input: pointer nesting and tree height at most 256, at most 8,388,608 expanded tree nodes and 134,217,728 expanded property references, and at most one render vertex or corner per geometry-record byte. Input beyond these limits fails with `InvalidDataException`. (#166)

### Added
- Add `Quaterniond.Normalized()`, which returns a unit-length quaternion and falls back to `Identity` for a zero, near-zero or non-finite quaternion. (#113)
- Add `NwcAssembly.UnresolvedXRefs` and `NwcAssembly.SkippedXRefs` (references that are missing, or that resolve to files other than `.nwc`/`.nwd`) and `NwcXRef.TryResolve`. The CLI prints a warning for each of them and reports the component-file count next to `Loaded Models`. (#124)
- Strict geometry reader for Navisworks model files. It runs when section 1 of the container holds exactly one stream that parses as a DbCache directory naming `LcOpNwdLogicalHierarchy`, `LcOpNwdFragments` or `LcOpNwdGeometry`; every other container, including files written by NwcIO, keeps the previous reader. (#166)
- Triangle strips, polylines and stored normals are decoded from geometry records; node links, scaled poses and mirrored placements are read from the hierarchy and fragments. (#166)
- New public members: `NwcTransform.Scale`, `NwcMesh.Normals`, `NwcMesh.LineIndices` and `NwcNode.Meshes`. (#166)
- Node properties are read on the strict path: `Class` is the property tab name (category, for example `Element`), `Name` the property name and `FirstInt` the key object id. (#166)

### Fixed
- Normalize `Rotation` in `NwcTransform.ToMatrix4x4()` and `NwcCamera.Rotate()`, so non-unit quaternions give a pure rotation matrix and unit-length `Direction` and `Up`. (#113)
- Keep the `Wildcard` search operator through the appearance-profiler XML round-trip; it was written as `equals` and read back as `Equals`, so rules matched a different set of items. (#114)
- Stop `NwcHtmlViewerExporter.Save` (and `NwcDocument.SaveHtmlViewer` / `NwcAssembly.SaveHtmlViewer`) from writing document defaults into the caller's `NwcHtmlViewerOptions`, so reusing one options object no longer leaks the first document's grids, TimeLiner and selection sets into later exports. (#115)
- `NwcTimeLinerLinker.LinkByNodeName` skips tasks with null, empty or whitespace names instead of linking them to every node, which also affected the CLI `--link-timeliner` fallback. (#116)
- Write `ActualStart`, `ActualEnd` and `ActualCost` of a TimeLiner task to XML independently, so an in-progress task with a start or cost but no end is no longer dropped on save. (#116)
- Keep the winding of triangles that `NwcMeshClipper.Clip` cuts with two vertices kept; the output triangles were reversed, so they faced the wrong way. (#119)
- Accept a `SourceTimestampUtc` with `DateTimeKind.Local` when saving; it is converted to UTC instead of throwing `ArgumentException` on machines with a non-zero UTC offset. (#120)
- `NwcWriter.Write(document, path)` serializes the document before creating the file, so a failed save no longer creates or truncates the file. (#120)
- Stop the exported HTML viewer's properties pane from rendering model strings (element name, layer, property category, name and value) as HTML; the pane is now built with text nodes, so markup in an untrusted source model can no longer run script in the viewer. (#121)
- Resolve relative `.nwf` component references only under the federation directory, trailing subfolders first and then the bare file name, so a same-named file in the working directory no longer takes the place of the component. Load each resolved component once even when several references point to the same file. (#124)
- Import and link TimeLiner schedules before single-document CLI exports, including primary CSV output and `--timeliner-csv`. (#126)
- Count each mesh pair once when a federated clash test uses identical selections on both sides. (#126)
- Fail on invalid TimeLiner XML before an existing output file is overwritten. (#126)
- Read the XRef table of `.nwf` files whose binary prefix before the JSON contains a `{` byte; the parser now retries from each following `{` until the root object parses, instead of losing the table. (#127)
- Write `.ifc` and `.obj` files without a UTF-8 byte order mark, so IFC files start with `ISO-10303-21;`. (#128)
- Keep model names out of the HTML clash report matrix's `onclick` script: cells carry HTML-encoded `data-model-a`/`data-model-b` attributes, so names containing quotes, `<` or `&` can no longer break or inject script. (#129)
- Read back saved viewpoints whose camera rotation has W = 0 (for example a 180 degree camera), and classify streams that hold only such viewpoints as saved views. (#130)
- Fix `Raycast` when the ray origin lies inside a spatial index node: BVH nodes are now ordered and pruned by entry distance clamped to 0, so hits within a finite `maxDistance` are no longer missed and the closest hit is returned. (#131)
- Stop non-finite numbers from aborting GLB, JSON and HTML viewer exports. GLB leaves out viewpoints with a non-finite position or rotation and uses default camera parameters when they are not finite; JSON writes non-finite viewpoint camera fields as `null`; the HTML viewer omits a non-finite bounding box, writes non-finite vertex coordinates as 0 and drops the camera of a viewpoint with a non-finite position or target. (#132)
- Write an enabled section box in viewpoint XML only as `<section_box>`, not also as six `<clip_planes>`, so each save and reload no longer adds six section planes to `NwcXmlViewpointSerializer` round trips. XML written by 0.10.0 still reads back with the six extra planes until it is saved again. (#133)
- Keep same-named materials of different models distinct in federated GLB export: `NwcAssembly.AllMaterials` no longer drops later materials that share a name (for example `Concrete`) with an earlier one, and GLB export adds a material the caller did not list instead of falling back to material index 0; meshes without a material are written without one instead of taking material 0. (#134)
- Map folder, `.nwf` and `--profiler` failures to the documented CLI exit codes: a missing or empty folder exits with code 2, and a corrupt model in a folder, a corrupt `.nwf` or a malformed appearance profiler XML exits with code 3, each with a plain `Error: <message>` line instead of an unhandled exception and stack trace. (#135)
- Select only the meshes of the named sets in `NwcClashSelection`: a set name that resolves to no meshes, or an assembly model that lacks the set, now adds nothing instead of selecting every mesh, and only a selection with no sets, node ids or filter (such as `All()`) selects everything. (#144)
- Include grouped clashes in BCF exports (`ExportClashBcf`, `NwcClashMatrix.SaveBcf`, CLI `--clash-bcf` with `--clash-group`), with one topic per group and one per ungrouped clash, and in the clash matrix: `NwcClashMatrixCell.Clashes` and the `SaveJson` `clashes` array now cover every clash, matching `clashesCount`. (#145)
- Fix `NwcDiffEngine` reporting false `Deleted` items when several elements share a GUID, or when assembly models share a mesh name or GUID: each baseline item is now matched at most once, preferring the same model. (#146)
- Clip transformed meshes against section planes in world space; translated or rotated meshes were cut in the wrong place, which affected IFC export with `SectionPlanes`, `SectionBox` and `ClipGeometryWithSectionPlanes`. The result keeps its local vertices and `Transform`. (#147)
- `NwcMesh.GetWorldBoundingBox()` now reflects a replaced or removed `Transform`, and `NwcGridSystem.GetIntersections()` and `FormatLocation` reflect edits to grid line `Start`/`End` or to `Lines`, instead of returning stale cached values. (#148)
- Classify TOC and geometry streams before the GUID-table heuristic, so `.nwc` files written by NwcIO with three meshes or similar sizes no longer gain spurious GUIDs when reopened. (#149)
- IFC export computes `Length_X`/`Width_Y`/`Height_Z` from the exported geometry, so they follow the length unit, mesh transform, coordinate space and section clipping (clipped meshes no longer lose them), and are written as `IFCLENGTHMEASURE` instead of `IFCREAL`. (#151)
- Clash detection visits each pair of overlapping selections once: fix missed clashes for partially overlapping selections (for example A={1,2} against B={1,3}) and duplicate pairs in overlapping and federated runs. (#152)
- Container reader keeps scanning past gaps larger than 4096 bytes, so later streams and sections are no longer silently dropped. (#153)
- Triangle intersection test in clash detection uses scale-relative tolerances (small triangles no longer snap onto planes they miss), rejects zero-area triangles, and tests coplanar pairs by projected 2D overlap instead of bounding boxes. (#154)
- Fix `NwcSearchCondition.Evaluate`: the `Item` category no longer matches every property class, other categories match exactly (ignoring case) instead of by substring, and `NotEquals` matches only when a value exists and none equals the target, so a missing property no longer satisfies it. (#155)
- Write valid glTF from the GLB exporter for empty scenes: empty top-level arrays and the empty buffer and BIN chunk are omitted. Meshes with out-of-range indices keep only their whole valid triangles, and meshes with no valid triangle or with a non-finite position are skipped instead of being written as invalid data. (#156)
- Draw large meshes correctly in the HTML viewer: meshes with more than 65,535 vertices are split into 16-bit-index chunks inside one viewer entry per mesh, so hierarchy, selection and Fit Selection still treat it as one mesh, and wireframe mode draws real triangle edges instead of pairing consecutive indices. Invalid and incomplete triangles are skipped in split meshes. (#157)
- IFC2X3 export no longer writes IFC4-only entities: pipes and ducts are written as `IFCFLOWSEGMENT` and the roof type falls back to `IFCBUILDINGELEMENTPROXYTYPE`. IFC4 output is unchanged. (#158)
- `MeasureMeshToMesh` computes the real triangle-to-triangle distance instead of sampling vertices. Crossing meshes report distance 0 with the shared point, and the closest points between edges are found. (#160)
- `NwcXmlClashSerializer` keeps test, group and result GUIDs, rule types and parameters, comment ids and statuses, group metadata (assigned to, approved by, grid location, comments, created date) and `SelectionA`/`SelectionB` on a save/load round trip. Created dates keep their offset and fractional seconds instead of being read as the load time, and unknown or out-of-range rule types fall back to `Custom`. (#161)
- Malformed stream fields no longer make `NwcDocument.Open` throw framework exceptions. An out-of-range partition timestamp is ignored, overflowing DbCache name lengths skip the directory, malformed or overflowing geometry TOC records are bounded to the available bytes or stop mesh reading, and malformed binary-wrapped selection set XML skips the sets. (#162)
- `ToNwfManifest` links each model to the cache file it was loaded from (falling back to `SourcePath` for documents opened from a stream), and `SaveNwf` writes the links relative to the manifest folder. The NWF manifest also keeps assembly selection sets, appearance rules, viewpoints, the clash test type and the UTC date on a write/read round trip. (#164)
- Read every DbCache directory entry; the parser stopped at the first entry that was not 8-byte aligned. (#166)
- Read `.nwd` geometry with more than 5000 chunks. (#166)

### Documentation
- Correct the SDK version stated in the README (`global.json` pins 10.0.401) and remove the dead Code of Conduct link. (#122)
- Use one copyright holder, `mahach666`, in `LICENSE`, the package metadata and the README. Describe all CLI outputs (IFC, GLB, OBJ, JSON, BCF, HTML, NWC) in the `NwcIO.Cli` package description, and make the NuGet readme self-contained with absolute links. (#123)
- Fix the README and getting-started IFC samples to use `SchemaVersion = NwcIfcSchemaVersion.Ifc4`, and correct the glTF camera (`yfov`) and IFC2x3 Brep vertex-sharing descriptions in the format notes. (#125)
- Correct the README and getting-started API/CLI examples and the discipline-pair tolerance assignments. (#126)
- Rebuild `docs/public-api.md` from the actual public surface: remove types that do not exist, replace `NwcProperty`/`NwcPropertyCategory` with `NwcPropertyRecord`, add the missing federation, clash, TimeLiner, sets, diff, sectioning and other types, and state that `NwcIO.Internal.*` types are public but unsupported implementation surface. (#136)
- Add a "Scope and frozen features" section to the README listing the extras that now receive bug fixes only and their planned replacements. (#137)
- Rewrite the format notes for the logical hierarchy, fragments, table of contents, geometry records and DbCache directory, and update the README and public API notes for the new reader and the `.nwd` scene-tree limitation. (#166)

### Dependencies
- Bump `actions/setup-dotnet` from 4 to 6 in the CI and release workflows. (#138)
- Bump `actions/checkout` from 4 to 7 in the CI and release workflows. (#139)
- Bump `actions/upload-artifact` from 4 to 7 in the CI and release workflows. (#140)
- Bump the `IfcIO` test dependency from 0.3.0 to 0.10.0. (#141)
- Bump `Microsoft.NET.Test.Sdk` from 18.0.1 to 18.12.0 (test tooling only). (#142)
- Bump `xunit.runner.visualstudio` from 3.1.4 to 4.0.1 (test tooling only). (#143)

## [0.10.0] - 2026-11-11

### Major Additions & Capabilities
- **Microsoft Project XML 4D Schedule Serialization (`NwcTimeLinerMsProjectXmlSerializer`)**:
  - Full reading and writing of Microsoft Project XML schedule schema (`http://schemas.microsoft.com/project`).
  - Preserves hierarchical WBS outlines (`OutlineLevel`, `OutlineNumber`, `WBS`), planned and actual dates, ISO 8601 duration (`PT#H0M0S`), percent complete, and costs.
  - Roundtrips attached Selection Set names and `TaskType` through task `Notes`.
  - Direct integration into `NwcDocument` and `NwcAssembly` via `ExportTimeLinerMsProject` and `ImportTimeLinerMsProject`.
- **Primavera P6 XER 4D Schedule Serialization (`NwcTimeLinerPrimaveraXerSerializer`)**:
  - Full reading and writing of Primavera P6 tab-delimited XER exchange format (`ERMHDR`, `%T PROJECT`, `%T PROJWBS`, `%T TASK`).
  - Serializes task codes, activity names, target and actual start/finish timestamps, durations in hours, physical completion percentages, and planned/actual costs.
  - Direct integration into `NwcDocument` and `NwcAssembly` via `ExportTimeLinerPrimavera` and `ImportTimeLinerPrimavera`.
- **Interactive 3D WebGL Viewer Enhancements (`NwcHtmlViewerExporter`)**:
  - **6-Sided Section Box Volume**: Switchable sectioning mode between 3-axis cutting planes and a 6-sided clipping box. Includes interactive box scaling, invert mode (inside vs outside clipping volume), visual 3D wireframe bounding box overlay projection, and instant "Fit Selection" bounding box fitting.
  - **Smooth Camera Animations**: Cubic ease-in-out animated camera transitions when focusing saved viewpoints or clash detection conflict items.
  - **Turntable Presentation Mode**: 360° continuous turntable orbit animation for interactive model review and project presentations.
  - **Saved Viewpoints Walkthrough Tour**: Automated tour player (`Play Tour` / `Pause Tour`) cycling through all saved viewpoints with smooth camera transitions and pauses.
- **CLI Commands (`nwcio`)**:
  - Added `--timeliner-msproject <file.xml>`: Export or import 4D TimeLiner schedule in Microsoft Project XML format.
  - Added `--timeliner-primavera <file.xer>`: Export or import 4D TimeLiner schedule in Primavera P6 XER format.

## [0.9.0] - 2026-11-11

### Major Additions & Capabilities
- **4D TimeLiner XML Serialization & Exchange (`NwcTimeLinerXmlSerializer`)**:
  - Full reading and writing of Autodesk Navisworks TimeLiner Exchange XML format (`<exchange>` schema).
  - WBS task hierarchies with nested subtasks, planned/actual dates, duration tracking, planned and actual costs, and percentage progress.
  - Roundtrip persistence of attached Selection Set names and explicit attached node IDs.
  - Direct integration into `NwcDocument` (`ExportTimeLinerXml`, `ImportTimeLinerXml`) and `NwcAssembly` (`ExportTimeLinerXml`, `ImportTimeLinerXml`).
- **Automated Rule-Based Schedule Linking (`NwcTimeLinerLinker`)**:
  - `AutoLink`: Automated binding of 4D TimeLiner tasks to model geometry using matching Selection Set or Search Set names (`task.AttachedSelectionSetName` or `task.Name`).
  - Resolves explicit node IDs from `NwcSelectionSet` and evaluates dynamic condition queries from `NwcSearchSet`.
  - `LinkByNodeName`: Direct fuzzy or exact name matching against scene graph elements.
- **Multi-Discipline Coordination Clash Matrix (`NwcClashMatrix`, `NwcClashDiscipline`, `NwcClashMatrixCell`)**:
  - Execution of comprehensive $N \times M$ BIM clash coordination matrices across discipline models (Architecture, Structure, MEP, etc.).
  - Automated matrix population from federated assembly models (`NwcClashMatrix.CreateFromAssembly`).
  - Spatial pruning and double-precision AABB intersection penetration calculation.
  - Ignore rules evaluation (same layer, same file, tolerance thresholds).
  - Formatted Markdown coordination summary table generation (`ToMarkdownTable`).
  - Structured JSON report export (`SaveJson`, `ExportClashMatrixJson`).
  - Unified buildingSMART BCF 2.1 zip archive export (`SaveBcf`, `ExportClashMatrixBcf`), creating issue topics with 3D camera viewpoints and highlighted IFC components for coordination in Revit, Solibri, and BIMcollab.
- **Interactive 4D TimeLiner & Selection Sets HTML WebGL Viewer (`NwcHtmlViewerExporter`)**:
  - Integrated 4D TimeLiner playback controller with Play/Pause button, timeline slider scrubber, dynamic date label, and speed multiplier (1x, 5x, 15x, 60x).
  - Dynamic 3D simulation color coding: active construction glowing green (`[0.2, 0.95, 0.2]`), demolition highlighted red (`[0.95, 0.2, 0.2]`), temporary elements yellow, and unstarted elements hidden from the render loop.
  - Interactive Selection Sets sidebar tab (`#tab-sets`) rendering hierarchical folder trees and selection items with instant 3D model highlighting on click.
- **CLI Enhancements (`nwcio`)**:
  - Added `--timeliner-xml <file.xml>`: Export or import 4D TimeLiner schedule exchange XML.
  - Added `--link-timeliner`: Automatically links schedule tasks to Selection Sets, Search Sets, or element names.
  - Added `--clash-matrix <file.json>`: Executes multi-discipline coordination matrix and exports JSON report.
  - Added `--clash-matrix-md <file.md>`: Exports clash matrix coordination report as Markdown table.
  - Added `--clash-matrix-bcf <file.bcfzip>`: Exports clash matrix conflicts to buildingSMART BCF 2.1 zip archive.

## [0.8.0] - 2026-11-11

### Major Additions & Capabilities
- **Model Revision Comparison & Diff Engine (`NwcDiffEngine`, `NwcDiffTypes`)**:
  - Full revision comparison of Navisworks documents and federated assemblies (`baseline.Compare(revision, options)`).
  - Identification of added, deleted, modified, and unchanged BIM elements and scene nodes by GUID and composite hierarchy matching.
  - Double-precision 3D geometric deviation detection, measuring translation shift vectors and bounding box alterations beyond configurable tolerance (default 5mm).
  - Deep property record delta inspection, tracking added, removed, and modified parameter values across categories.
  - JSON revision delta report export (`report.SaveJson`, `report.ToJson`).
  - buildingSMART BCF 2.1 zip export (`report.SaveBcf`), generating issue topics with framed 3D viewpoints and highlighted IFC component GUIDs.
- **Spatial Grid System & Axis Management (`NwcGridSystem`, `NwcGridLine`, `NwcGridIntersection`)**:
  - Strongly typed object model for building axes and coordination grids (`NwcGridSystem`, `NwcGridLine`, `NwcGridIntersection`).
  - Automatic 2D/3D intersection calculation between crossing grid lines (e.g. "A / 1", "B / 4").
  - Point-to-grid spatial querying: `FindNearestGrid` and `FindNearestIntersection`.
  - Human-readable grid location formatting (`FormatLocation`), displaying exact grid intersection tags or signed perpendicular offsets with direction awareness (e.g. "A (+0.50m) / 1 (-0.20m)").
  - Automatic population of `clash.GridLocation` on `NwcClashResult` and `NwcClashGroup` (`doc.AssignGridLocations`, `assembly.AssignGridLocations`), seamlessly integrating with `NwcClashGrouper.GroupByGrid`.
  - Automatic extraction of grid systems from document hierarchy and metadata (`doc.ExtractGridSystem()`).
  - Full XML exchange serialization and deserialization (`SaveXml` / `LoadXml`).
- **High-Precision 3D Measure Engine (`NwcMeasureEngine`)**:
  - Point-to-point 3D Euclidean distance, coordinate deltas ($\Delta X, \Delta Y, \Delta Z$), horizontal distance, vertical height difference, pitch angle, and azimuth direction.
  - Point-to-mesh shortest distance with Christer Ericson's exact Voronoi-region closest point on triangle algorithm.
  - Mesh-to-mesh clearance measurement and closest vertex pair identification.
  - Cumulative polyline path length measurement.
  - Triangle surface area and unit normal vector calculation.
  - Mesh total surface area, closed manifold solid volume calculation ($\sum \frac{1}{6}(v_0 \cdot (v_1 \times v_2))$), and 3D centroid calculation.
  - Angle measurement between direction vectors and 3-point vertices.
- **Interactive HTML 3D Viewer Enhancements**:
  - Interactive 3D measurement tool: measure distances directly in the browser by clicking two points on the model, displaying dimension lines, distance badges, and coordinate deltas.
  - Spatial grid lines overlay: rendering grid lines with coordinate bubble labels directly over the 3D scene.
- **CLI Enhancements (`nwcio`)**:
  - Added `--diff <baseline.nwc>`: Compares current model against a baseline revision.
  - Added `--diff-json <file.json>`: Exports revision comparison report to JSON.
  - Added `--diff-bcf <file.bcfzip>`: Exports revision comparison issues to buildingSMART BCF 2.1 archive.
  - Added `--diff-tolerance <m>`: Sets geometric displacement tolerance for diff (default: 0.005m).
  - Added `--grids <file.xml>`: Loads a spatial grid system from XML and assigns grid locations.
  - Added `--export-grids <file.xml>`: Exports extracted or configured grid systems to XML.

## [0.7.0] - 2026-11-10
### Major Additions & Capabilities
- **Intelligent Clash Grouping & Clustering Engine (`NwcClashGrouper`)**:
  - Spatial 3D proximity clustering (`GroupByProximity`) using Disjoint-Set (Union-Find) algorithm, grouping thousands of raw collisions into manageable spatial clusters with auto-calculated cluster centroids and optimal framing viewpoints.
  - Element-based grouping (`GroupByPrimaryElement`) bundling all collisions involving the same continuous MEP run (pipe, duct, cable tray) or structural beam into a single issue.
  - Structural grid grouping (`GroupByGrid`) clustering collisions by architectural and structural grid intersections.
  - Discipline & layer grouping (`GroupByLayer`) bundling clashes by layer or discipline pairs.
  - Reversible grouping lifecycle (`UngroupAll`) dissolving groups back into individual results when needed.
  - Full reading and writing of `<clashgroup>` elements in Autodesk Navisworks Clash Report XML (`NwcXmlClashSerializer`).
  - Grouped buildingSMART BCF 2.1 export (`NwcClashBcfExporter`), exporting clash groups as unified topics with consolidated viewpoints, descriptions, and participating IFC component GUID selections.
- **Standalone 3D WebGL HTML Viewer Export (`NwcHtmlViewerExporter`)**:
  - Direct export of Navisworks documents and federated assemblies to self-contained, interactive single-file 3D HTML viewers (`.html`) with zero external script, CDN, or server dependencies.
  - High-performance WebGL rendering with smooth orbit controls (rotate, pan, zoom), mesh instancing, material colors, and HUD scene statistics.
  - Dynamic multi-axis section clipping planes (Cut X, Cut Y, Cut Z sliders) running directly in WebGL fragment shaders.
  - Embedded saved viewpoints palette with instant camera fly-to transitions.
  - Integrated Clash Navigator allowing review of clash groups and collision points in interactive 3D.
  - Property Inspector panel displaying full hierarchical BIM properties of selected elements.
  - Added `NwcDocument.SaveHtmlViewer(...)` and `NwcAssembly.SaveHtmlViewer(...)`.
- **Quick Properties & Tooltip Rules (`NwcQuickProperties`)**:
  - Strongly typed object model for configuring Navisworks Quick Properties tooltips (`NwcQuickProperties`, `NwcQuickPropertyDefinition`).
  - Built-in standard BIM presets for element names, types, materials, layers, areas, and volumes.
  - Smart node extraction and full roundtrip Navisworks XML serialization (`ToXml` / `FromXml`).
- **CLI Enhancements (`nwcio`)**:
  - Added `--html-viewer <file.html>` / `--viewer <file.html>`: Exports models and assemblies to self-contained 3D WebGL HTML viewers.
  - Added `--clash-group <proximity|element|grid|layer>`: Automatically clusters raw clashes before exporting XML reports or BCF archives.
  - Added `--clash-radius <meters>`: Configurable spatial radius for proximity clustering (default: 1.0 m).

## [0.6.0] - 2026-11-10

### Major Additions & Capabilities
- **Dynamic 3D Sectioning & Mesh Clipping Engine**:
  - Strongly typed sectioning model (`NwcIO.Model.Sectioning`): `NwcSectionPlane`, `NwcSectionBox`, and `NwcSectionAlignment`.
  - Up to 6 simultaneous dynamic clipping planes conforming to Autodesk Navisworks sectioning modes (`Top`, `Bottom`, `Front`, `Back`, `Left`, `Right`, `View`, `Custom`).
  - High-performance 3D polygon clipping engine (`NwcMeshClipper`) based on Sutherland-Hodgman polygon clipping, splitting triangle meshes against arbitrary section planes and oriented section boxes in pure managed C#.
- **Redline Markup Annotations**:
  - Comprehensive redline markup object model (`NwcIO.Model.Redline`): `NwcRedline`, `NwcRedlineText`, `NwcRedlineLine`, `NwcRedlineArrow`, `NwcRedlineCloud`, `NwcRedlineEllipse`, `NwcRedlineTag`, `NwcRedlineStatus`.
  - Support for 2D/3D markup positions, custom RGBA colors, font size, stroke thickness, revision authors, timestamps, and review status workflows.
  - Linked to `NwcSavedViewpoint.Redlines` collection.
- **Autodesk Navisworks XML Viewpoint Exchange (`NwcXmlViewpointSerializer`)**:
  - Full reading and writing of Autodesk Navisworks saved viewpoints exchange XML (`viewpoints.xml`) conforming to `nw-exchange-12.0.xsd`.
  - Preserves camera projection, positions, orientation quaternions, active clipping section planes, and all redline markup annotations.
- **buildingSMART BCF 2.1 Viewpoint & Redline Bridge (`NwcViewpointBcfExporter`)**:
  - Exports saved viewpoints, clipping planes (`<ClippingPlanes>`), and redline line/markup annotations (`<Lines>`) directly to BCF 2.1 zip archives (`.bcfzip`).
  - Cross-platform BIM collaboration bridge enabling Navisworks markups and sections to be viewed directly in Revit, Solibri, Archicad, and BIMcollab.
- **Section-Aware IFC Export**:
  - Extended `NwcIfcExportOptions` with `SectionBox`, `SectionPlanes`, and `ClipGeometryWithSectionPlanes`.
  - Automatically clips 3D geometry during IFC export (`Ifc2x3` and `Ifc4`), generating clean cropped IFC models.
- **Document & Assembly API Integration**:
  - Added `NwcDocument.SaveViewpointsXml(...)` and `NwcDocument.ToViewpointsXml()`.
  - Added `NwcAssembly.SaveViewpointsXml(...)` and `NwcAssembly.ToViewpointsXml()`.
- **CLI Enhancements (`nwcio`)**:
  - Added `--viewpoints-xml <file.xml>`: exports saved viewpoints, active section planes, and redlines to Autodesk Navisworks XML format.

## [0.5.0] - 2026-11-10

### Major Additions & Capabilities
- **Navisworks Clash Detective & 3D Triangle Collision Engine**:
  - High-performance, clean-room 3D clash detection engine (`NwcClashDetector`):
    - Broad-phase collision pruning using bounding volume hierarchy (BVH) and axis-aligned bounding boxes (AABB).
    - Narrow-phase exact triangle-to-triangle intersection testing using Möller's algorithm in pure managed C#.
    - Exact clash point calculation and penetration distance / clearance computation.
    - Automatic creation of isometric perspective viewpoints focused on each collision volume.
  - Strongly typed object model (`NwcIO.Model.Clash`): `NwcClashTest`, `NwcClashResult`, `NwcClashObject`, `NwcClashComment`, `NwcClashRule`, `NwcClashSelection`, `NwcClashBatch`.
  - Clash status lifecycle: `New`, `Active`, `Reviewed`, `Approved`, `Resolved`.
  - Test types: `Hard`, `Clearance`, `Duplicates`, `Conservative`.
  - Configurable exclusion rules: `IgnoreSameLayer`, `IgnoreSameGroup`, `IgnoreSameFile`.
- **Autodesk Navisworks Clash Report XML Exchange (`NwcXmlClashSerializer`)**:
  - Full reading and writing of Autodesk Navisworks Clash Report XML files (`nw-clashreport-11.0.xsd`).
  - Serializes `<batchtest>`, `<classtests>`, `<classtest>`, `<rules>`, `<summary>`, `<clashresults>`, `<clashresult>`, `<clashpoint>`, `<gridlocation>`, `<clashobjects>`, `<comments>`.
- **buildingSMART BCF 2.1 Issue Management (`NwcClashBcfExporter`)**:
  - Direct export of clash detection results to buildingSMART BCF 2.1 zip archives (`.bcfzip`) without external dependencies.
  - Each clash result is mapped to a `BcfTopic` with perspective camera parameters, visual framing, and component selections referencing 22-character IFC GUIDs.
  - Direct bridge between Navisworks clash results and open-standard BIM coordination tools (Revit, Solibri, Archicad, BIMcollab).
- **Navisworks Federated Project Manifest (NWF) (`NwcNwfManifest`)**:
  - Model coordination manifest representing federated NWF projects: external model links, saved viewpoints, selection/search sets, appearance profiler rules, and clash detective tests.
  - `assembly.SaveNwf("project.nwf.xml")` and `NwcAssembly.ToNwfManifest()`.
- **Document & Assembly API Integration**:
  - `NwcDocument.RunClashDetection(test)` and `NwcAssembly.RunClashDetection(testName, tolerance)`.
  - `NwcDocument.ExportClashReportXml(path)` and `NwcDocument.ExportClashBcf(path)`.
  - `NwcDocument.LoadClashReportXml(path)`.
  - `NwcDocument.FindSet(name)` and `NwcDocument.FindNodes(condition)`.
  - `NwcDocumentBuilder.AddClashTest(test)`.
- **CLI Enhancements (`nwcio`)**:
  - Added `--clash-xml <report.xml>`: runs clash detection and exports Navisworks Clash Report XML.
  - Added `--clash-bcf <issues.bcfzip>`: runs clash detection and exports buildingSMART BCF 2.1 archive.
  - Added `--clash-tolerance <meters>`: sets clash detection tolerance (default: 0.001 m).
  - Added `--nwf-xml <manifest.xml>`: exports federated coordination manifest in NWF XML format.

## [0.4.0] - 2026-11-10

### Major Additions & Capabilities
- **Autodesk Navisworks Appearance Profiler**:
  - Strongly typed appearance rule and profiler model: `NwcAppearanceRule` and `NwcAppearanceProfiler`.
  - Color overrides (RGB) and transparency levels (0.0 to 1.0) dynamically mapped to scene graph nodes and geometry meshes using `NwcSearchCondition` criteria.
  - Scene traversal engine: `NwcAppearanceProfiler.Apply(NwcDocument)` applies rules across the full scene tree and geometry meshes, updating element materials.
  - Multi-model assembly support: `NwcAssembly.ApplyAppearanceProfiler(NwcAppearanceProfiler)` applies rules across all contributing federated models.
  - XML exchange: `NwcXmlAppearanceProfilerSerializer` reading and writing Autodesk Navisworks Appearance Profiler rule files (`.xml`) adhering to the official `nw-exchange-12.0.xsd` schema.
- **Fluent Builder & Document Integration**:
  - Added `NwcDocument.ApplyAppearanceProfiler(...)` and `NwcDocument.ExportAppearanceProfilerXml(...)`.
  - Added `NwcDocumentBuilder.SetAppearanceProfiler(...)` and `NwcDocumentBuilder.AddAppearanceRule(...)`.
- **CLI Enhancements (`nwcio`)**:
  - Added `--profiler <rules.xml>`: loads appearance profiler XML rules and applies color/transparency overrides before exporting to GLB, IFC, OBJ, JSON, or NWC.
  - Added `--export-profiler <rules.xml>`: exports the document's appearance profiler rules to an XML file.
- **Cross-Ecosystem Interoperability (NwcIO &harr; IfcIO)**:
  - Integration testing between NwcIO and IfcIO verifying end-to-end NWC &rarr; IFC STEP physical file generation &rarr; `IfcModel.Open` deserialization of meshes, vertices, triangles, and property sets.

## [0.3.0] - 2026-11-10

### Major Additions & Capabilities
- **Selection Sets & Dynamic Search Sets**:
  - Strongly typed selection set object model: `NwcSelectionSet`, `NwcSearchSet`, `NwcSelectionSetFolder`, and base `NwcSetItem`.
  - Dynamic query evaluator: `NwcSearchCondition` with rich comparison operators (`Equals`, `NotEquals`, `Contains`, `StartsWith`, `EndsWith`, `Wildcard`, `GreaterThan`, `LessThan`, etc.) evaluating against node properties, categories, classes, names, and element GUIDs.
  - `NwcSearchSet.Evaluate(NwcDocument)` recurses through the full scene graph hierarchy to resolve matching nodes at runtime.
  - Standard Autodesk Navisworks Selection Sets XML (`.xml`) reader and writer (`NwcXmlSetSerializer`) for importing and exporting set exchange definitions (`<exchange><selectionsets>`).
- **4D TimeLiner Construction Schedules**:
  - Strongly typed schedule and task model: `NwcTimeLinerSchedule`, `NwcTimeLinerTask`, task types (`Construct`, `Demolish`, `Temporary`), and simulation states (`NotStarted`, `InProgress`, `Completed`).
  - Hierarchical WBS (Work Breakdown Structure) task trees with planned/actual start/end dates, planned/actual costs, and selection set bindings.
  - 4D Construction Simulation Engine: query temporal progress via `GetActiveTasksAt(DateTimeOffset)`, `GetSimulationProgressAt(DateTimeOffset)`, and `GetNodeStateAt(int nodeId, DateTimeOffset)`.
  - Standard TimeLiner CSV exchange (`NwcTimeLinerCsvSerializer`) supporting standard task schedule spreadsheet import and export.
- **Binary Partition Stream Serialization & Ingestion**:
  - Stream classifiers and binary raw stream handlers for Selection Sets (`tag 100 + 105` / XML payload) and TimeLiner (`tag 100 + 106` / CSV payload).
  - Roundtrip persistence of sets and schedules inside `#LcUStream` containers via `NwcStreamSerializer`.
- **CLI Enhancements (`nwcio`)**:
  - Added `--sets-xml <output.xml>` option and automatic `.xml` extension routing for exporting Navisworks Selection Sets.
  - Added `--timeliner-csv <output.csv>` option and automatic `.csv` extension routing for exporting 4D TimeLiner schedules.
  - Added `--timeliner-simulate <YYYY-MM-DD>` option for querying construction progress, active tasks, and element states at a specific milestone date.
  - Extended `--report` output with Selection Sets hierarchy counts and TimeLiner schedule/budget summary metrics.

## [0.2.0] - 2026-11-10

### Major Additions & Capabilities
- **Programmatic NWC Generation & Serializer (`NwcWriter`)**:
  - Full reverse-engineered serialization of `#LcUStream` containers (the container family Navisworks uses) and stream partitions from pure managed C#.
  - Binary partition serialization: `PartitionHeader` (source metadata, loader plugin, timestamp, options), `SceneTree` (hierarchy nodes, tags 52/53, property types), `Transforms` (poses, quaternion rotations, bounding boxes), `Guids` (16-byte raw identifier tables), `Geometry` chunk records (IEEE 754 float vertices, record tags), and `Toc` (Table of Contents record lengths and chunk sizes).
  - Built-in compression using managed `ZLibStream` producing an `#LcUStream` container with back-to-back zlib streams that NwcIO can read back. Compatibility with Autodesk Navisworks has not been verified.
  - Saved viewpoint and 3D camera serialization (tag 517).
- **Document Save & Fluent Builder API**:
  - `NwcDocument.Save(string path)` and `NwcDocument.Save(Stream stream)` methods for direct file output.
  - `NwcDocument.Create(...)` factory method for creating documents from in-memory objects.
  - `NwcDocumentBuilder` fluent builder pattern for easily creating `.nwc` documents from code.
  - `NwcDocument.Open(Stream stream)` for loading Navisworks documents directly from arbitrary streams.
- **CLI Enhancement (`nwcio`)**:
  - Added `--nwc <output.nwc>` option and automatic `.nwc` extension routing for converting, saving, and merging models and assemblies into `.nwc` files.
- **Full Verification**:
  - Unit and integration tests verify that NwcIO reopens what it writes (`Create -> Save -> Open -> Verify`) across synthetic models and, for counts and source metadata, real-world multi-discipline fixtures. The output is not opened or validated in Autodesk Navisworks, and the round trip is not byte-exact at the document level.

## [0.1.1] - 2026-11-10

### Security & Clean-Room Governance
- **Strict Clean-Room Policy**: Full abstraction of external test fixtures via `NWCIO_TEST_FILES` environment variable and optional uncommitted `test_files/` directory, mirroring the RvtIO standard.
- **Fixture Resolution Helper**: Introduced `TestFiles` helper class in `NwcIO.Tests` with zero hardcoded filesystem paths or machine-specific fallback directories.
- **Documentation**: Added `docs/test-fixtures.md` documenting clean-room testing principles, test skipping rules, and fixture expectations.
- **Anonymized Benchmarks**: Scrubbed all specific project references, real industrial facility names, and local test model filenames from README, format notes, and tests.

## [0.1.0] - 2026-11-10

### Initial Public Release

- **Pure Managed Navisworks Binary Engine**:
  - Full clean-room parser for Autodesk Navisworks binary streams (`.nwc`, `.nwd`, `.nwf`): `LcOStream`, `LcRawStream`, and compressed chunk hierarchies via internal Deflate decompression.
  - Complete hierarchical scene graph extraction (models, layers, partition nodes, composite instances, geometries).
  - Comprehensive parameter and property set extraction (`NwcPropertySet`, `NwcProperty`).
  - Target modern **.NET 8.0** and **.NET 10.0** with zero native dependencies or external libraries.
- **Advanced Multi-Format Exporters**:
  - **buildingSMART IFC (IFC2x3 & IFC4)**:
    - IFC2x3 via `IfcFacetedBrep` geometry representation.
    - IFC4 via compact modern tessellation: `IfcTriangulatedFaceSet` and `IfcCartesianPointList3D` under representation type `'Tessellation'` (>60% smaller file sizes, sub-second export).
    - IFC Type Products: automatic generation and association of `IfcTypeProduct` entities (`IfcWallType`, `IfcSlabType`, `IfcColumnType`, `IfcBeamType`, `IfcPipeSegmentType`, etc.) via `IfcRelDefinesByType`.
    - Semantic entity classification mapping Navisworks objects to standard IFC classes.
  - **glTF 2.0 Binary (GLB)**:
    - Interleaved binary buffers with PBR material definitions, per-element metadata, and embedded viewpoints / cameras.
  - **Wavefront OBJ**:
    - Direct export of mesh geometry to `.obj`.
  - **Structured JSON**:
    - Export of complete scene hierarchy, bounding boxes, property sets, clash test results, and camera definitions.
- **BCF 2.1 & Clash Reports**:
  - BuildingSMART compliant BIM Collaboration Format 2.1 zip export (`.bcfzip` / `.bcf`).
  - Interactive offline standalone single-file HTML clash matrix reports with responsive tables, severity badges, and 3D preview metadata.
- **Saved Viewpoints & 3D Cameras**:
  - Reverse-engineered Navisworks viewpoint stream format (stream tag 517).
  - Perspective and Orthographic camera models, focal distance, field of view, aspect ratio, camera look rotation math.
  - Automatic translation of viewpoints into glTF camera nodes, BCF viewpoints, and JSON.
- **Spatial Indexing & Clash Detection**:
  - Surface Area Heuristic (SAH) Bounding Volume Hierarchy (BVH) spatial index.
  - Fast AABB vs AABB, triangle-triangle, and raycasting acceleration for clash detection between federated models (`NwcAssembly`).
- **Cross-Platform CLI Tool (`nwcio`)**:
  - Available as a .NET Tool and executable CLI taking an input file or federated folder plus an optional output path and long options (IFC/GLB/OBJ/JSON/BCF/HTML/NWC export, clash detection, clash matrix, TimeLiner, viewpoints, revision diff).
