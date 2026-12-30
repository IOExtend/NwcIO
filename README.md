<p align="center">
  <img src="https://raw.githubusercontent.com/IOExtend/NwcIO/main/docs/images/nwcio-banner.png" alt="NwcIO" width="640">
</p>

# NwcIO

[![Docs](https://img.shields.io/badge/Docs-Online-3B82F6?style=flat-square&logo=github)](https://ioextend.github.io/NwcIO/)
[![NuGet](https://img.shields.io/nuget/v/NwcIO?style=flat-square&color=3B82F6&logo=nuget)](https://www.nuget.org/packages/NwcIO)
[![NuGet downloads for all NwcIO packages](https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fraw.githubusercontent.com%2FIOExtend%2F.github%2Fnuget-stats%2Fdownloads.json&query=%24.totals.NwcIO&label=NuGet%20downloads&style=flat-square&color=3B82F6&logo=nuget)](https://github.com/IOExtend/.github/blob/nuget-stats/README.md#nwcio)
[![Release](https://img.shields.io/github/v/release/IOExtend/NwcIO?style=flat-square&color=3B82F6)](https://github.com/IOExtend/NwcIO/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg?style=flat-square)](https://opensource.org/licenses/MIT)
[![Platform](https://img.shields.io/badge/.NET-8.0%20%7C%2010.0-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)

NwcIO is a fast, 100% managed .NET library and command line tool that reads Autodesk Navisworks cache and document files (`.nwc`, `.nwd`, `.nwf`) directly from disk without Navisworks or the Navisworks API, writes `.nwc` files, exports parsed data such as the scene tree and properties to JSON, and converts models into `IOScene` scene documents through the `NwcIO.Scene` adapter. Its export, coordination, and viewer extras (IFC, glTF, OBJ, clash, HTML viewer) are frozen: bug fixes only.

Built clean-room under the [IOExtend](https://github.com/IOExtend) organization alongside [RvtIO](https://github.com/IOExtend/RvtIO) and [IfcIO](https://github.com/IOExtend/IfcIO).

## What it does

- Reads scene hierarchy, geometry meshes, transforms, GUID tables, and property categories. Materials are decoded from the file on the strict path (name, colour, alpha) and for files not read through their DbCache directory only the names from property records are read: a colour comes from a `revit_Color` record, and a material without one (or a mesh without any) gets a neutral colour marked `IsInferred`. Element nodes of model files carry the element's export GUID and IFC GlobalId.
- Writes `.nwc` files from code (`NwcWriter`, `NwcDocumentBuilder`).
- Exports structured JSON (`NwcDocument.SaveJson`, `nwcio model.nwc model.json`) with the file information, property records, GUIDs, transforms, scene tree (each node with its id, name, class, value, element GUID, transform, properties, and hyperlinks), materials, XRefs, DbCache entries, and saved viewpoints, plus optional mesh summaries (id, name, owning node id when available, vertex and triangle counts, material, bounding box) and a catalog of the container's sections and streams. The JSON export is core: it grows with the reader.
- Links geometry to the scene tree when the file is read through its DbCache directory: every mesh points at its leaf (`NwcMesh.Node`), the leaf's `Element` points at the owning element, and IFC export uses that element's name and IFC GlobalId when present. Each mesh product gets its own mesh-scoped GlobalId.
- For large DbCache models, [stream mesh placements](https://github.com/IOExtend/NwcIO/blob/main/docs/public-api.md#streaming-mesh-placements) with `NwcReaderOptions.OnMeshPlacement` instead of keeping every placed mesh and transform. Match each placement to its leaf by node id after opening. Set `PlacementScratchDirectory` to keep the geometry records in a temporary file when their decoded form does not fit in memory. Set `OnNodeOccurrence` to [stream the scene tree and its properties](https://github.com/IOExtend/NwcIO/blob/main/docs/public-api.md#streaming-the-scene-tree) as well.
- To locate properties from a JSON mesh summary, match `meshes[].nodeId` to a node's `id` in the same document's nested `sceneTree`, then inspect that node's `properties` and its ancestors' properties (follow the nesting of `children`). Multiple meshes can share a node; unlinked meshes omit `nodeId`. Keep the scene tree enabled for this lookup. The optional `nodeId` does not replace the mesh's existing `id` or embed properties in GLB/IFC exports.
- Converts Navisworks models into `IOScene` scene documents for IOViewer and other consumers through the `NwcIO.Scene` adapter, a separate package.

Frozen extras (bug fixes only, see [Scope and frozen features](https://github.com/IOExtend/NwcIO#scope-and-frozen-features)):

- Exports to standard Industry Foundation Classes (IFC2X3 & compact IFC4), binary glTF 2.0 (`.glb`), and Wavefront OBJ.
- Coordinates multi-model federated assemblies with 3D geometric clash detection, proximity clustering, and clash matrix execution.
- Exchanges section planes, redlines, selection sets, and search sets, and exports saved viewpoints, with Navisworks XML and buildingSMART BCF 2.1.
- Supports 4D TimeLiner construction simulation with Microsoft Project XML (`.xml`) and Primavera P6 (`.xer`) exchange, appearance profiling, spatial grids, 3D measurement, and revision comparison.
- Generates standalone, zero-dependency interactive 3D WebGL HTML viewers (`.html`) with 6-sided section box, turntable orbit, and viewpoint walkthrough tours.

## Install

Install the command line tool:

```sh
dotnet tool install --global NwcIO.Cli
```

Add the library to a .NET project:

```sh
dotnet add package NwcIO
```

The library targets .NET 8 and .NET 10. It uses managed code with no third-party native dependencies and supports Windows, Linux, and macOS. Opening a federation (`.nwf`, `.nwl`) makes optional operating system calls to tell that two paths name one file; they are made only on the platform they belong to, and where one is not available the paths are compared as spelled.

## Command line

Export to IFC, glTF GLB, Wavefront OBJ, or JSON:

```sh
# Convert to IFC2X3 (default) or modern compact IFC4
nwcio model.nwc model.ifc --ifc-schema IFC4

# Convert to binary glTF 2.0 (with PBR materials and vertex normals)
nwcio model.nwc model.glb

# Export 3D meshes to Wavefront OBJ
nwcio model.nwc model.obj

# Export scene hierarchy and properties to JSON
nwcio model.nwc model.json
```

Coordinate models, detect clashes, and export BCF:

```sh
# Run clash detection across a folder of federated models and export buildingSMART BCF 2.1
nwcio ./models --clash-bcf clashes.bcfzip --clash-tolerance 0.01

# Group detected clashes into proximity clusters while exporting
nwcio ./models --clash-bcf clashes.bcfzip --clash-group proximity --clash-radius 1.0

# Execute multi-discipline clash matrix across a federated folder
nwcio ./models --clash-matrix matrix.json --clash-matrix-md matrix.md --clash-matrix-bcf matrix.bcfzip

# Export one compressed offline 3D WebGL HTML with sectioning and measure tools
nwcio model.nwd --html-viewer viewer.html
```

TimeLiner, viewpoints, search sets, and revision diff:

```sh
# Import a 4D schedule, link it to geometry and simulate a specific date
nwcio model.nwc --timeliner-xml schedule.xml --link-timeliner --timeliner-simulate 2026-06-01 --timeliner-csv sim.csv

# Export saved viewpoints and section planes to BCF 2.1 or Navisworks XML
nwcio model.nwc --viewpoints-bcf viewpoints.bcfzip --viewpoints-xml viewpoints.xml

# Compare two model revisions (added, deleted, modified geometry & properties)
nwcio revision.nwc --diff baseline.nwc --diff-json diff.json --diff-bcf diff.bcfzip
```

Diagnostics and progress go to standard error. Run `nwcio --help` for the full list of options.

The offline HTML restores saved section planes and boxes. It computes the camera's near and far projection planes from the model because stored distances alone do not identify the Navisworks clipping mode.

## Library

Open a Navisworks document, inspect elements, and export to GLB or IFC:

```csharp
using NwcIO;
using NwcIO.Model;
using NwcIO.Model.Sets;

// Open document directly from disk
var doc = NwcDocument.Open("model.nwc");

Console.WriteLine($"Source: {doc.FileInfo?.SourcePath}");
Console.WriteLine($"Meshes: {doc.Meshes.Count}, Transforms: {doc.Transforms.Count}");

// Query nodes with a search condition (category, property, operator, value)
foreach (var node in doc.FindNodes(new NwcSearchCondition("Item", "Type", NwcSearchOperator.Equals, "Wall")))
{
    Console.WriteLine($"Node: {node.Name} (Class: {node.Class})");
}

// Export to binary glTF 2.0 and IFC4
doc.SaveGlb("model.glb");
doc.SaveIfc("model.ifc", new NwcIfcExportOptions { SchemaVersion = NwcIfcSchemaVersion.Ifc4 });
```

Run 3D geometric clash detection between documents:

```csharp
using NwcIO;
using NwcIO.Model;
using NwcIO.Model.Clash;

var archDoc = NwcDocument.Open("Architecture.nwc");
var mepDoc = NwcDocument.Open("MEP.nwc");

// Federate the models, then run a hard clash test with broad-phase AABB
// and narrow-phase triangle intersection. Exclude pairs inside a single model.
var assembly = NwcAssembly.Create("Federated Model", archDoc, mepDoc);
var test = new NwcClashTest("Architecture vs MEP", NwcClashTestType.Hard, tolerance: 0.01);
test.Rules.Add(NwcClashRule.SameFile()); // Compare elements from different models only.
NwcClashDetector.Run(assembly, test);

Console.WriteLine($"{test.TotalClashCount} clashes detected");

// Group clashes by spatial 3D proximity and export BCF 2.1
NwcClashGrouper.GroupByProximity(test, clusterDistance: 1.5);
NwcClashBcfExporter.Save("Clashes.bcfzip", test);
```

See the [public API](https://github.com/IOExtend/NwcIO/blob/main/docs/public-api.md) for the supported surface and [getting started guide](https://github.com/IOExtend/NwcIO/blob/main/docs/getting-started.md) for detailed workflows.

`NwcIO.Scene` (a separate package released with `NwcIO`, from `IOScene` 0.1.0 on) converts Navisworks models into `IOScene` scene documents for viewers and coordination tools; see the [scene adapter](https://github.com/IOExtend/NwcIO/blob/main/docs/scene.md) page for usage and limits.

## Documentation

The documentation site with API references and guides is at <https://ioextend.github.io/NwcIO/>. [![Ask DeepWiki](https://deepwiki.com/badge.svg)](https://deepwiki.com/IOExtend/NwcIO) offers an automatically generated overview of the repository.

## Supported files

Reads binary Navisworks Cache (`.nwc`), Navisworks Document (`.nwd`), and Navisworks Federated (`.nwf`) files, and Navisworks list files (`.nwl`), one model per line. Tested against models saved across Navisworks 2016 through 2026. Scene trees of `.nwd` files are decoded, partition nodes included: each appended model is a top-level `LcOaPartition` node named after its source file. Linked Revit models (a tree that places one element under two parents) are read; the repeated placements are marked `NwcNode.IsLinkPlacement`.

## Limitations

- Version 0.13.0 is a preview. The API can evolve before 1.0.
- Geometry extraction decodes triangle strips, polylines (including two-vertex line records), point sets and stored normals from `.nwc`/`.nwd` geometry records, including quantised positions and geometry stores written without compression. On the lenient path, records above `NwcReaderOptions.MaxMeshVertices` (200,000 by default) are skipped; raise the option for exceptionally large records. Vertex positions are stored as 32-bit floats, so double-precision values are rounded on save, and the writer rejects coordinates with magnitude above 1e8 (the reader's limit) before writing.
- The `.nwc` writer stores vertex positions, triangle indices, mesh ids and names, and rotation/translation; it rejects scaled transforms, line meshes and indices outside the vertex buffer. Transform ids are preserved and each mesh keeps its own transform through a writer-side link stream; transforms referenced only by a mesh are written too. Saved viewpoints keep their camera parameters (including FOV, far distance and projection), comments, id, section planes and section box in a writer-specific trailer; redlines are not written. A tree passed as `RootNode` keeps its names, hierarchy and property value types through a writer-specific parent marker; node-level GUID, transform, material and mesh links are not written. When `PropertyRecords` is non-empty it is the source of truth for the scene tree.
- Scene trees of files without a DbCache directory come from the lenient tag 52/53 scan: the Category/Family/Type nesting is recognized by the stored marker names (the common localized spellings are covered), a repeated marker keeps its level, and other collection names are derived from record order. Node classes other than the observed `LcRevit*` names are recognized by suffix; `LcRevitElement` material definitions stay properties. Model files read through their DbCache hierarchy are not affected by these heuristics.
- NwcIO reads the declared length unit from supported root partitions, including Revit partitions and VUE partitions with legacy photometric light assets. Without a declaration it keeps the existing writer-cache and exact Revit loader/exporter defaults; otherwise the unit remains unknown. Set `NwcReaderOptions.LengthUnit` to override inference. Clash, grouping and diff tolerances are in **document units**. IFC export converts known coordinates to its selected output unit.
- The reader bounds crafted input: pointer nesting and tree height at most 256, at most 8,388,608 expanded tree nodes and 134,217,728 expanded property and property-tab references (properties from `LcOaPartitionProps` count toward the property cap), and at most one render vertex or corner per geometry-record byte. Decompressed container streams are capped at 512 MiB each and 2 GiB in total; raising `NwcReaderOptions.MaxDecompressedStreamBytes` or `MaxTotalDecompressedBytes` lifts the caps. Files beyond these limits fail with `InvalidDataException`.
- The container reader scans seekable inputs in blocks with 64-bit offsets. Non-seekable inputs are spooled to a temporary file. Set `NwcReaderOptions.KeepStreamCatalog = false` to inflate payloads on demand during parsing and release them as the parsers finish with them. Both geometry readers decode records directly from the current chunk, copying only records that cross a chunk boundary.
- Writing native `.nwd` files is not supported (export targets `.nwc`, open standards: IFC, GLB, OBJ, JSON, HTML, BCF, and Navisworks XML exchange).

For a disk or open cylinder side with a positive radius, `NwcMesh.RoundGeometry` exposes the source centers, radial basis vectors and radius in mesh-local coordinates. When the two cylinder centers coincide, the mesh keeps these parameters and its owner, with point bounds at the common center and no triangles. Instances sharing a geometry record share these parameters. Use each mesh's `Transform` for world placement.

### Writer limitations

`NwcWriter.WriteNative(document, stream)` writes an interoperable 448 cache without Autodesk software or an SDK.
It writes ordered triangles with face normals, line segments and point sets, along with diffuse colours, mesh ownership, the element hierarchy, GUIDs and property display text.
Set the input document's length unit and each mesh's owning node. Mesh placements can include rotation and nonzero uniform scale (including mirrors), or an explicit affine `Matrix`. The matrix takes precedence over the other pose fields; its linear part is stored as float32.
Use one topology per mesh. For points, set `IsPointSet = true`, leave both index lists empty and optionally supply one `PointColors` entry per vertex.
The cache stores local positions in float32 and translations in float64, in feet.

`NwcWriter.Write` and `NwcDocument.Save` produce NwcIO's original `#LcUStream` layout.

- A zero-subdivision disk or cylinder side has no vertices. The same applies to a disk stored with a zero basis and radius, and to a cylinder side with coincident centers. If a model contains one of these fragments, `NwcWriter.Write`, `NwcDocument.Save`, and CLI `.nwc` export reject the entire model, even when other meshes contain triangles.
- Geometry is written as one float32 vertex buffer per mesh in a single TOC chunk, with triangle indices, mesh id and name in a writer-specific trailer; normals, UVs and colors are not stored.
- `Materials`, `XRefs`, `DbCache`, `AppearanceProfiler`, `ClashTests` and `GridSystem` are not written, so they are empty or heuristic after reopening; `NwcNode.Hyperlinks` and `PropertyTabs` are not written either. Scene-tree and viewpoint details are covered by the `.nwc` writer item in the list above.
- The partition header preserves `FileInfo.SourceByteSize`, distinguishing an unknown size from a recorded zero. A missing source path becomes `Model.rvt` and a missing loader plugin becomes `LcOpRevitExport`. The container header defaults to `navisworks:448 lizlib` unless a header is passed to `NwcWriter`.
- Selection sets and TimeLiner schedules are written in NwcIO's own XML exchange layouts.

## Scope and frozen features

NwcIO reads and writes its own format. These extras are frozen: they receive bug fixes only, with no new features or options.

- HTML viewer, GLB and OBJ export, and IFC export.
- Clash detection (triangle-level and bounding-box engines), clash grouping, clash matrix, and the HTML clash report.
- Measure, grids, revision diff, and BCF.
- TimeLiner schedule import and export, selection and search sets, appearance profiler, mesh clipper, and Navisworks XML exchange. These stay in NwcIO.
- The BVH spatial index (`NwcSpatialIndex`, `NwcDocument.SpatialIndex`) with raycast (`nwcio --raycast`), section planes and boxes (`NwcSectionPlane`, `NwcSectionBox`), and the redline types (`NwcRedline` and its subtypes).

JSON export (`NwcDocument.SaveJson`, `nwcio model.nwc model.json`) is not frozen: it is core and grows with the reader.

For viewing through [IOViewer](https://github.com/IOExtend/IOViewer), use `NwcIO.Scene` in .NET or export the scene with
`nwcio model.nwc --scene model.scene.json`. Federated inputs (folders, NWF, NWF XML manifests, NWL lists, and repeated `-i`)
also support `--scene`, for example `nwcio -i arch.nwc -i structure.nwc --scene federation.scene.json`.
Without an explicit assembly output the scene is written without creating a default GLB. Components retain their own
source units unless `--scene-length-unit` overrides them all; scene coordinates are in metres. The [IOScene tool previews](https://github.com/IOExtend/IOScene/blob/main/docs/tools.md)
provide shared GLB and OBJ writers in `IOScene.Formats` and coordination queries and BCF export in `IOCoord`. The existing frozen
features stay in the regular `NwcIO` package and are removed no earlier than NwcIO 1.0, and only after a published replacement exists.

## Build from source and tests

Use the .NET SDK selected by `global.json` (currently 10.0.401, with `latestFeature` roll-forward within the `10.0.x` band).

From the repository root:

```sh
dotnet build NwcIO.slnx -c Release
dotnet test
```

## Contributing

See [CONTRIBUTING.md](https://github.com/IOExtend/NwcIO/blob/main/CONTRIBUTING.md). Release changes are recorded in [CHANGELOG.md](https://github.com/IOExtend/NwcIO/blob/main/CHANGELOG.md).

## Security

Report vulnerabilities through GitHub private vulnerability reporting in the repository's Security tab. Do not open public issues for security vulnerabilities. See [SECURITY.md](https://github.com/IOExtend/NwcIO/blob/main/SECURITY.md).

## License and trademarks

NwcIO is licensed under the [MIT License](https://github.com/IOExtend/NwcIO/blob/main/LICENSE). Copyright holder: mahach666.

NwcIO is not affiliated with, endorsed by or sponsored by Autodesk. Autodesk and Navisworks are trademarks of Autodesk, Inc.

The file format is read by analysing binary streams for interoperability. No Autodesk code or binaries are included.
