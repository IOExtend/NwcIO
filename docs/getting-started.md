---
title: Getting started
---

# Getting Started with NwcIO

## Installation

### NuGet Package

Install the `NwcIO` library package in your .NET project:

```bash
dotnet add package NwcIO
```

### Scene Adapter

Install the `NwcIO.Scene` package to turn a Navisworks model into an `IOScene` document for IOViewer and other consumers. It is released on the same tag as `NwcIO` and needs the same `NwcIO` version; see the [scene adapter](scene.md) page for usage and limits:

```bash
dotnet add package NwcIO.Scene
```

### Global CLI Tool

Install the `nwcio` command line tool globally:

```bash
dotnet tool install --global NwcIO.Cli
```

---

## Quick Examples

### Reading a Navisworks File

```csharp
using NwcIO;

// Open a .nwc file directly from disk. A .nwd opens the same way: each appended model is a
// top-level partition node named after its source file.
// A linked Revit model (a tree that places one element under two parents) is kept and
// converted into separate scene models.
var doc = NwcDocument.Open("model.nwc");

Console.WriteLine($"Source: {doc.FileInfo?.SourcePath}");
Console.WriteLine($"Total 3D meshes: {doc.Meshes.Count}");

foreach (var node in doc.RootNode.Children)
{
    Console.WriteLine($"Node: {node.Name} (Class: {node.Class})");
}
```

### Exporting to IFC4, glTF 2.0 (GLB), and OBJ

This feature is frozen (bug fixes only).

```csharp
using NwcIO;

var doc = NwcDocument.Open("federated_model.nwc");

// Modern IFC4 with compact IfcTriangulatedFaceSet mesh tessellation
doc.SaveIfc("output.ifc", new NwcIfcExportOptions
{
    SchemaVersion = NwcIfcSchemaVersion.Ifc4,
    ProjectName = "Coordination Project"
});

// Binary glTF 2.0 for 3D web engines (Three.js, Babylon.js, Cesium)
doc.SaveGlb("output.glb");

// Wavefront OBJ
doc.SaveObj("output.obj");
```

### Multi-Discipline Clash Matrix

This feature is frozen (bug fixes only).

```csharp
using System.Linq;
using NwcIO;
using NwcIO.Model;
using NwcIO.Model.Clash;

// Federate every model of the site folder into one assembly
var assembly = NwcAssembly.LoadFromDirectory("./site");

// Create a coordination clash matrix; disciplines separate meshes by model name
var matrix = new NwcClashMatrix("Coordination Matrix");
matrix.AddDiscipline("Architecture", "ARCH");
matrix.AddDiscipline("Structure", "STRUCT");
matrix.AddDiscipline("MEP", "MEP");
matrix.PopulateStandardMatrix(defaultTolerance: 0.002);

// Configure tolerance per cell in document units; PopulateStandardMatrix fills cells in
// discipline order: [0]=Architecture-Structure, [1]=Architecture-MEP, [2]=Structure-MEP
matrix.Cells.Single(c => c.DisciplineA == "Architecture" && c.DisciplineB == "Structure").Tolerance = 0.005;
matrix.Cells.Single(c => c.DisciplineA == "Structure" && c.DisciplineB == "MEP").Tolerance = 0.010;

// Execute the entire coordination matrix
matrix.Execute(assembly);

Console.WriteLine($"Total coordination clashes: {matrix.TotalClashesCount}");
Console.WriteLine(matrix.ToMarkdownTable());

// Save to buildingSMART BCF 2.1 zip package for issue tracking
matrix.SaveBcf("CoordinationIssues.bcfzip");
```

### 4D TimeLiner & Interactive 3D Viewer

This feature is frozen (bug fixes only).

```csharp
using NwcIO;
using NwcIO.Model.Viewer;

// A .nwd opened without its scene tree, when only geometry and placement are needed.
var doc = NwcDocument.Open("construction_site.nwd", new NwcReaderOptions { BuildSceneTree = false });

// Export self-contained single-file HTML WebGL viewer with 4D schedule playback
doc.SaveHtmlViewer("interactive_site.html", new NwcHtmlViewerOptions
{
    IncludeTimeLiner = true,
    IncludeSelectionSets = true
});
```

`NwcHtmlViewerOptions.MaxMeshVertices` (default 500,000) bounds the geometry written by this library API. `NwcHtmlViewerExporter.SaveWithResult` reports meshes that exceed that budget. Set the budget to `0` to export a viewer without geometry. The CLI command below uses a separate compressed viewer export.

---

## CLI Usage

The DbCache scene tree reader allows 134,217,728 property and property tab references by default.
Each occurrence of a shared node contributes its references to the total. Use `--max-property-refs` with a positive
32-bit integer to change the limit for a run. A higher limit can increase memory use.

```bash
nwcio model.nwd model.json --no-meshes --no-materials --no-transforms --max-property-refs 268435456 --report
```

The decompression defaults are 512 MiB per stream and 2 GiB per file. Use
`--max-decompressed-stream-bytes` and `--max-total-decompressed-bytes` with positive
64-bit byte counts to override the respective limits. The limits apply separately
to each input file, including the `--diff` baseline. A higher limit can increase memory use.
Each stream is also bounded by the maximum .NET array length.

```bash
nwcio model.nwd model.json --max-decompressed-stream-bytes 1073741824 --max-total-decompressed-bytes 4294967296
```

Run coordination and export tasks from your terminal or CI/CD pipelines. The legacy coordination and interchange exporters are frozen (bug fixes only).

```bash
# Inspect scene graph and metadata (diagnostic report goes to stderr)
nwcio model.nwc --report

# Convert to IFC4 and glTF
nwcio model.nwc model.ifc --ifc-schema IFC4
nwcio model.nwc model.glb

# Multi-discipline clash matrix across a folder of federated models
nwcio ./site --clash-matrix matrix.json --clash-matrix-md matrix.md --clash-matrix-bcf matrix.bcfzip

# 4D TimeLiner: import schedule.xml (when it exists), link it and simulate a date
nwcio model.nwc --timeliner-xml schedule.xml --link-timeliner --timeliner-simulate 2026-06-01 --timeliner-csv sim.csv

# Compressed standalone 3D HTML WebGL viewer
nwcio model.nwd --html-viewer viewer.html
```

`--html-viewer` embeds compressed shared geometry, placements and element properties inside one HTML that runs
offline in a browser with WebGL 2 and gzip decompression support. It writes only the viewer unless you also pass a
primary output path. If a script previously relied on the implicit primary export alongside the viewer, pass
that path explicitly, for example `nwcio model.nwd model.glb --html-viewer viewer.html`. A positional `.html`
path still exports an HTML clash report. There is no 500,000-vertex
export budget. Large models open with automatic rendering detail and let you switch to full detail. Automatic detail
changes what is drawn in a frame, while the file retains the drawable geometry.

Viewer input defaults to a 4 GiB total decompression limit and the ordinary per-stream limit. The CLI decompression options above can override both limits.
If the reader cannot determine
the model length unit, you can supply `--scene-length-unit ft|m|cm|mm` for correct viewer measurements. This
override does not change the source units in a primary JSON export. Named NWD
saved views are available in the Views panel with their stored projection, framing and sectioning. The viewer applies
stored hidden items and supported diffuse color and transparency overrides when present. It starts with the source's
document visibility. The CLI reports unsupported view records and other source data it cannot convert.
