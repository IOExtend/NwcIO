---
title: Scene adapter
---

# NwcIO.Scene: Navisworks to IOScene

`NwcIO.Scene` converts a Navisworks model file (`.nwc` written by a Navisworks exporter) into an `IOScene` `SceneDocument` for viewers and coordination tools. The scene follows the [IOScene contract](https://github.com/IOExtend/IOScene/blob/main/docs/contract.md) and its [key rules](https://github.com/IOExtend/IOScene/blob/main/docs/keys.md): `SceneModel.Key` plus `SceneElement.SourceId` is the identity that may be stored outside the scene, and the numeric ids are local to it.

**Status:** preview. `NwcIO.Scene` is released on the `NwcIO` release tag with exactly the same version as `NwcIO`, and needs `IOScene` 0.1.0 or a later 0.1 version.

## Usage

```csharp
using IOScene;
using NwcIO.Scene;

NwcSceneResult result = NwcSceneReader.Read("Tower.nwc");

foreach (SceneDiagnostic d in result.Diagnostics)
{
    Console.WriteLine($"{d.Severity} {d.Code}: {d.Message}");
}

SceneJson.Save(result.Document, "Tower.scene.json");
```

`NwcSceneReader.Read(NwcDocument, NwcSceneOptions)` converts a document that is already open. It needs `NwcSceneOptions.ModelKey`, because a document has no file name, and a document opened from a model file with the default `NwcReaderOptions`. It throws `ArgumentException` for a document without a scene tree. `NwcSceneOptions.LengthUnit` replaces the unit of the document (see [Limits](#limits)).

`NwcSceneReader.Read(NwcAssembly, NwcSceneOptions)` converts an assembly loaded by NwcIO (a folder or a `.nwf`) into one scene with one model per component document. Model keys come from the source file name and are made unique with `#2`, `#3`; the `.nwf` document itself is skipped when component models exist. Each document keeps its own source unit. If the units differ, `NwcSceneResult.LengthUnit` is `Unknown` and `MetresPerUnit` is null.

Saved cameras from a skipped `.nwf` use the explicit length-unit override or the `.nwf`'s own unit. If the unit is unknown, a common component unit can supply the scale. The `.nwf`'s visibility, section and appearance state is not applied to the components.

### Models that do not fit in memory

`NwcSceneReader.ReadLarge` reads a large DbCache model for a viewer:

```csharp
using var file = File.OpenRead("Site.nwd");
using var scratch = new FileStream(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
NwcSceneResult result = NwcSceneReader.ReadLarge(file, new NwcSceneOptions { ModelKey = "Site.nwd" }, scratch,
    part => { /* store the property sets of part.Elements */ });
```

The vertices, indices and normals stay in `scratch` and are read when the scene's lists are used, so keep the stream open for
as long as the scene. The property sets arrive while the tree is read, in documents of up to 4,096 elements.
The scene has only the elements with geometry and the elements that own them. They keep the ids and identity of an ordinary
read, but have no property sets (those go to the callback) and no grids. A placed element's `ParentId` is its owner, the other
elements have no parent, and `ElementCount` and `ElementsWithGeometry` count an owner and its parts as one element. A file with
linked placements gives one model, where linked elements get the level of the layer above the link and have no `SourceId` at a
later placement. A file without a DbCache tree gives the scene of an ordinary read, which is also passed to the callback.

`NwcSceneOptions.MaxTotalDecompressedBytes` caps the decompressed size of all streams of the file together, 2 GiB by default.
A file with more data fails with `InvalidDataException`; raise the cap to read it (one stream stays limited to 512 MiB):

```csharp
var options = new NwcSceneOptions { ModelKey = "Site.nwd", MaxTotalDecompressedBytes = 8L << 30 };
```

The geometry of the scene goes to `scratch`, but the property data of the partitions stays decompressed in memory until the
tree is read, so a higher cap also lets the read take more memory.

## What the scene holds

The scene has one model per input document. Geometry and instance positions are in metres.

| Scene part | Content |
| --- | --- |
| `SceneModel.Key`, `Name` | `NwcSceneOptions.ModelKey`, else the file name with its extension. |
| `SceneModel` fields | `SourceFormat` is `nwc`; `Path` is set only when the scene is read from a path; `CreatedAt` is the source timestamp as `yyyy-MM-ddTHH:mm:ssZ`; `Application` is the loader plugin after its last `:` (for example `lcldrevit`, or `nwexportrevit` for the Revit NWC exporter); `SourceLengthUnit` is `ft` when the unit used is feet. |
| Elements | One `SceneElement` per tree node, `Id` = the node's preorder index with the root as 0, `Name` = the node name. Kind: the root is `Model`; on Revit files a depth-1 node holding a Revit level is `Level`; every node that is a Revit element or lies inside one (its parts, and the second node of a sibling pair) is `Element`; a leaf outside elements (no children, tag other than 53) is `Element` too; every other node is `Group`. |
| Sibling pair | A Revit export may write one element twice under one parent. The first in stored order is the element; the second maps as a part: its `ParentId` is the first, and it has no `SourceId`. The same element under different parents is a linked placement: it becomes its own `SceneModel`, rooted at the placement or, for a shared subtree, at the highest group below the linking element or the root, with the same `SourceId` in that model. |
| `SourceId` | The element's export GUID (`NwcNode.ElementGuid`) in format `D`, on element nodes only. This derivation does not change; a golden test pins it. |
| `IfcGuid` | The element's IFC GlobalId (`NwcNode.IfcGlobalId`), on element nodes only. This derivation does not change; a golden test pins it. |
| `Category`, `TypeName` | Revit files only, on `Element`-kind nodes only, by tree position: the category is the name at depth 2 on the path from the root, the type name the name at depth 4 when the element is at depth 5; otherwise empty. |
| Levels | Revit files only. A depth-1 node whose `LcRevitId` tab holds the element id of a level (an `OST_Levels` reference tab) becomes a `SceneLevel` named like the node, and the node and all its descendants carry its `LevelId`. `Elevation` is written in metres from the level's `LcRevitData_Parameter` length property (`lcldrevit_parameter_-1007102`); it is null when that value is absent, not a length, not finite, or the unit is unknown. |
| Property sets | One `ScenePropertySet` per property tab object, listed once for every element that refers to the tab (also when one element refers to it twice). A tab whose properties are all left out has no set. |
| Keys | Set key `nwc:<tab internal name>` for the tabs `LcRevitData_Element`, `LcRevitData_Type`, `LcRevitMaterialProperties` and `LcRevitId`; property key `<set key>.<property internal name>` for the Revit element properties (category, category id, family, element id, name, type, `LcRevitId`) and for the names `lcldrevit_parameter_-<n>` and `revit_<name>`, except `revit_mat_cust_prop_*`. Other tabs and properties have no key. This derivation does not change; a golden test pins it. |
| Geometry, instances | Shared geometry is written once per geometry record and instanced by each mesh with its transform (translation in metres). Triangles carry the stored normals, with a zero normal replaced by the area-weighted average of its triangles. Line meshes become `Lines` geometries (see [Limits](#limits)). Point sets become unindexed `Points` geometries and use the placement's material colour. |
| Materials | Decoded from the file on the strict path: name, colour and alpha, one `SceneMaterial` per distinct name and colour, in order of first use. `Roughness` and `Metalness` keep IOScene's defaults. |
| Grids | A Revit grid (category `OST_Grids`) with exactly one single-segment line mesh that is horizontal within 1e-6 m becomes a line of one grid system named `Grids`, with `Elevation` = the start Z. Other grids stay elements. |
| Viewpoints | Saved viewpoints become `SceneViewpoint`s with camera position, target and up in metres, `FieldOfView` in radians, near/far distances in metres and perspective or orthographic projection. Views whose camera is not finite or whose document unit is unknown are left out with `viewpoints-skipped`. |

### Property text

A value is written as text under its key by the stored value type:

| Value type | Text |
| --- | --- |
| 1 (number) | The number, invariant culture, six significant digits. |
| 2, 4, 8, 9, 15 (integer, string, other text types) | The stored text unchanged. |
| 3 (boolean) | `0` for a stored 0, otherwise `1`. |
| 6 (length) | Feet converted to millimetres, six significant digits, suffix ` mm`. |
| 10 (area) | Square feet converted to square metres, suffix ` m²`. |
| 11 (volume) | Cubic feet converted to cubic metres, suffix ` m³`. |
| 7 (angle) | Radians converted to degrees (`180 / π`), suffix ` °`. |

A property with no text, a non-finite number, numeric text that does not parse, or an unknown value type is left out (`properties-skipped`). Lengths, areas, volumes and angles are left out too while the unit is unknown (`unit-unknown`). The text a value is written with under a key is frozen with the key: changing it is a breaking release.

## Diagnostics

`NwcSceneResult.Diagnostics` lists what the conversion left out of the document it was given and could detect; it is empty when it detected nothing. It cannot report what the document already lacked (see the point on reader options under [Limits](#limits)).

| Code | Severity | Meaning |
| --- | --- | --- |
| `no-source-id` | Info | Leaf nodes outside any Revit element have no `SourceId` (one aggregated entry with the count). |
| `empty-mesh` | Info | A mesh has no triangles, line segments or points. The entry includes the element's GUID when available. |
| `text-not-rendered` | Info | CAD text annotations are retained in the source document. Their glyphs do not appear in scene geometry. One entry gives the number of affected placements. |
| `unit-unknown` | Warning | The length unit is unknown (the file does not name it and `LengthUnit` is not set, or `LengthUnit` is `Unknown`): geometry, grid lines and length, area, volume and angle values are left out. |
| `line-colour-mixed` | Warning | Per geometry record: line segments join vertices of different colours and are drawn with the material colour. |
| `line-colours-capped` | Warning | Per geometry record: the record has more than 64 line colours; segments of the further colours are drawn with the material colour. |
| `viewpoints-skipped` | Warning | Saved viewpoints could not be converted: the document unit is unknown, a camera value is not finite, or a saved-views entry could not be read. Converted views are written as `SceneViewpoint`s. |
| `viewpoint-camera-approximated` | Info | Saved viewpoints read from a file carry an approximated projection, field of view and far distance: the file's stored values are not decoded yet (one aggregated entry with the count). |
| `viewpoint-content-skipped` | Info | Saved viewpoints contain redlines or comments that the adapter does not convert (one aggregated entry with the count). |
| `viewpoint-overrides-skipped` | Warning | Saved viewpoints are without their hidden elements and appearance overrides, because all views together would exceed `NwcSceneOptions.MaxViewpointReviewEntries` (one aggregated entry with the count). Their cameras and section state are kept. |
| `document-visibility-unreadable`, `saved-view-overrides-unreadable` | Warning | The reader encountered a document visibility or saved-view override layout that it could not fully decode. |
| `xrefs-skipped` | Warning | The document lists external references (the models a `.nwf` file refers to): they are not loaded, so the scene holds none of their content (one entry with the count). |
| `selection-sets-skipped` | Warning | The document has selection sets or search sets; they are not converted. |
| `timeliner-skipped` | Warning | The document has a TimeLiner schedule; it is not converted. |
| `clash-tests-skipped` | Warning | The document has clash tests; they are not converted. `NwcDocument.Open` reads none, so only a document that a caller gave clash tests has this entry. |
| `unplaced-mesh` | Warning | Meshes without a node in the scene tree (for example, the file was not read through its DbCache directory) are left out. |
| `properties-outside-tabs` | Warning | Nodes carry properties that no property tab holds (same cause); they are left out. |
| `properties-skipped` | Info | Property values are left out for a reason other than the unit: no text, an unknown value type, or numeric text that is not a finite number (one aggregated entry with the count, each property tab counted once). Dimensioned values left out because the unit is unknown are in `unit-unknown`. |

## Limits

- `.nwd` partition trees (class 32) are read: each partition is a group named after its source file. Linked Revit placements are supported: each placement becomes its own `SceneModel`.
- A `.nwf` file is read like a `.nwc` by `Read(string)`: the models it refers to are not loaded, so the scene holds only the content of the file itself (`xrefs-skipped`), and its `SourceFormat` is still `nwc`. Use `Read(NwcAssembly, ...)` with `NwcAssembly.OpenNwf` to convert the component models into one scene.
- Level elevations are written in metres when the level carries its length parameter and the unit is known; otherwise they stay null. Saved viewpoints are written when their camera is finite and the document unit is known; otherwise they are reported with `viewpoints-skipped`. Named NWD cameras retain their recorded projection, lens, clip distances and orientation. The legacy camera scan may use approximated optics (`viewpoint-camera-approximated`). `NwcSceneResult.ViewpointReviews` provides the native section state and the mapped scene element IDs for visibility and appearance. `InitiallyHiddenElementIds` provides the source visibility used at HTML startup.
- Selection sets and search sets, the TimeLiner schedule and clash tests are not converted (`selection-sets-skipped`, `timeliner-skipped`, `clash-tests-skipped`).
- A Revit file is one read by Navisworks from a `.rvt` (loader `LcNwcLoaderPlugin:lcldrevit`) or written by the Revit NWC exporter (loader `nwexportrevit`); the loader plugin is compared exactly, so any other loader is a non-Revit file. Files from a non-Revit loader name no unit: geometry, grid lines and dimensioned values are left out with a `unit-unknown` warning, and there are no categories or levels. Set `NwcSceneOptions.LengthUnit` to bring the geometry back in metres; the option always wins over the unit of the document.
- A document not read through the file's DbCache directory has no geometry and no properties in the scene; both are reported (`unplaced-mesh`, `properties-outside-tabs`).
- A document opened with `ReadPropertyRecords`, `ReadMeshes` or `ReadMaterials` off lacks those parts before the conversion starts, and `Diagnostics` cannot report it: the document does not record its options.
- A line geometry carries only the vertices its own segments use, grouped by segment colour, one geometry per colour. Segments joining two colours go to one more group drawn with the material colour, and each geometry record with such segments adds one `line-colour-mixed` warning. A geometry record keeps at most 64 colour groups, because every mesh of the record places one instance per group: segments of further colours join the material-colour group, and the record adds one `line-colours-capped` warning.
- Materials carry IOScene's default `Roughness` and `Metalness`, as `RvtIO.Scene` does: the file's shininess is not mapped, so the same element looks the same from a `.rvt` and a `.nwc`.
