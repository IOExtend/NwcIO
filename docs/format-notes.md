# Navisworks File Format Notes (.nwc / .nwd)

This document records reverse-engineering findings obtained from hex and stream analysis of real Autodesk Navisworks cache files (`.nwc`, version 448 / Navisworks 2016–2025 era) and clean-room study of format specifications.

## 1. High-Level Container: `#LcUStream`

Navisworks cache (`.nwc`) and document (`.nwd`) files are containerized streams introduced by ASCII header lines.

### 1.1 Section Header Syntax

Each section begins at an offset with an ASCII text line terminated by `\n` (`0x0A`):

```text
#LcUStream-V1.1 binary double release C lichunk-008
#LcUStream-V1.1 binary double release utf8 navisworks:448 lizlib
```

Key tokens:
- **Format identifier**: `#LcUStream-V1.1`
- **Double precision**: `double` (floating-point numbers in geometry and matrices are 64-bit doubles)
- **Character encoding**: `C` (8-bit locale-dependent ASCII) or `utf8`
- **Internal version**: `navisworks:448` (format version identifier, e.g. 448 in Navisworks 2016–2025, corresponding to Autodesk's `DocumentFileVersion` 448)
- **Chunk marker**: `lichunk-008` (chunked container layout) or `lizlib` (raw zlib stream block)

A single `.nwc` file often contains multiple `#LcUStream` sections (e.g. partition 0 for model data, partition 1 for xrefs/caches).

### 1.2 Stream Structure

Following each section header is a series of back-to-back zlib compressed streams (RFC 1950, magic `0x78 0x01`, `0x78 0x5E`, `0x78 0x9C`, or `0x78 0xDA`).

Between some streams are framing blocks:
- The Revit NWC caches examined use the `lichunk-008` header for section 0 and the `lizlib` header for section 1. The section-1 header is followed by seven zero bytes and the compressed DbCache directory.
- Immediately after that zlib stream, the footer stores an eight-byte directory checksum, the little-endian 64-bit absolute offset of the section-1 header, and another copy of the section-0 header line, including its newline.
- The directory checksum starts with Adler-32 over the entries in directory order. For each entry, append its UTF-8 name bytes without the length prefix or padding, then `flags`, `offset`, `length`, `a` and `b` in little-endian order. Put that 32-bit Adler value in both words of one Blowfish block. Encrypt it with the fixed format key in `NativeCacheChecksum` and write the two result words in little-endian order.
- The directory identifies a 40-byte raw `LcOpNwdGeometryCompress` segment before the geometry segment. The native writer uses the same fixed compression descriptor observed for the 448 triangle records.

## 2. Decompressed Stream Classification

Once inflated, streams serve dedicated roles identified by their signature prefixes.

### 2.1 Partition Header (`PartitionHeader`)
- **Signature**: `[int64 7]` followed by length-prefixed strings, or by a null source path `[int32 -1]` and the `-1` marker.
- **Fields**:
  - `int64`: marker `7`
  - `int32 len` + UTF-8 string: full path of originating source document (e.g., `C:\Projects\Building_Structural.rvt`), then zero pad to 4; a length of `-1` is a null path (no bytes, no pad), as a null string elsewhere in the format
  - `int32 -1`, then zero pad to 8 from the stream start
  - `int64`: modification timestamp as Unix epoch seconds
  - `int64`: source file size in bytes; a negative value means unknown. Both NwcIO writers use `-1` for an unknown size.
  - `int32 len` + UTF-8 string: loader plugin ID (e.g., `LcNwcLoaderPlugin:lcldrevit`), then zero pad to 4
  - Subsequent length-prefixed UTF-8 strings: loader export configuration options.
- The Revit NWC exporter (loader `nwexportrevit`) writes a null path and a timestamp and size of 0: `[int64 7][int32 -1][int32 -1][int64 0][int64 0][int32 13]"nwexportrevit"` plus pad. A timestamp of 0 is outside the accepted range, so the file has no source timestamp. Any other negative path length is not a partition header.
- The pads are zero; 0.11 skipped them and read the timestamp only when the path length was a multiple of 4 and no 8-byte pad was needed. The parser stops at the first unexpected field (a non-zero pad, an int after the path other than -1).
- NwcIO's own `.nwc` layout stores a known length unit as the first option, `IOExtend.NwcWriter.LengthUnit/1:` followed by the exact `NwcLengthUnit` name (for example `Millimeters`). The reader consumes this declaration separately from the export options, only on the path without model segments. Older files without it keep their linked-cache and loader defaults.
- Native model files can declare the unit in the root `LcOpNwdPartition`. Without a declaration the Revit loader (`LcNwcLoaderPlugin:lcldrevit`, Navisworks reading a `.rvt`) and the Revit NWC exporter (`nwexportrevit`) imply feet for coordinates and lengths, ft² for areas and ft³ for volumes.

### 2.2 Logical Hierarchy (`LcOpNwdLogicalHierarchy`)
- **Location**: the DbCache entry whose final segment is `LcOpNwdLogicalHierarchy` (one zlib stream). Older notes called it the scene tree and scanned it for tags 52/53; that scan misses every node that is only back-referenced. Files without a DbCache directory still use that lenient scan (see §2.2.2).
- **Writer tree records**: `NwcWriter` writes flat tag-53 name and tag-52 identity pairs. A tag-53 record may carry a parent marker `[int32 -2][int32 parentNodeId]` after the name (`0` is the model root), which makes the lenient builder attach the following node exactly; real Navisworks streams do not contain it.
- **Linked writer cache**: the partition header option `IOExtend.NwcWriter.Scene/1` identifies a writer cache with metre coordinates. A node's tag-52 record with class `IOExtend.NwcWriter.Link`, name `Mesh ID` and a type-2 int32 value links the mesh with that ID from the `NWCI` trailer to the node. Mesh IDs must be unique and each link must name an existing mesh once. Other node properties become tabs grouped by record class. This metadata is for writer caches without a DbCache directory.
- **Stream framing**: `[int32 k][k x int32] [int32 100] [int32 n] n x pointer [int32 1]`, zero-padded to a multiple of 8. `k` is the number of `LcOaPartitionProps` root streams; the `k` ints are their root counts (§2.2.1). Id 100 is the implicit root and has no class or body. RVM-derived models with no partition property streams use `k = 0` and can have a class-22 leaf directly under the implicit root.
- **Pointer rule**: a pointer is `0` (null), `[1][id]` (back-reference to an object whose body is complete) or `[nextId][classId][body]` (new object). `nextId` starts at 100; an object takes its id before its body is read, so nested new objects take the following ids in depth-first order. Any other first value, an unknown class, or a back-reference to an unfinished object is invalid. Ids are per stream: equal ids in different streams mean nothing.
- **Primitives**: strings are `[int32 len][UTF-8][zero pad to 4]` with `-1` for null. Three-byte encodings of UTF-16 surrogate code units become U+FFFD. The remaining bytes must be valid UTF-8. `f64` and `i64` values are aligned to 8 bytes from the stream start, with one zero `int32` of padding when needed.
- **Classes**:
  - `53` group: `[str name][ptr 52 username][i32 flags][i32 X][i32 Y][Y x attribute ptr][i32 c][c x child ptr]`. A group with a nonempty name may store a null username pointer. The reader keeps the name and leaves `NwcNode.Class` empty. A group may also omit both its name (length −1) and username when it is an anonymous wrapper with X=0, Y=0 and a single child. The reader keeps that wrapper as a node with empty name and class, not a flattened child. Children are class 22 or 53 and are never null.
  - `22` leaf: the same layout without `c` and children. Leaves and class-32 partitions require a username.
  - `X` (element index): 0 on every node that is not a Revit element; on an element node, `X - 1` indexes the GUID table (§2.3). The exporter writes some elements (for example grids) as two sibling nodes with the same `X`, not always adjacent; NwcIO makes the first the element and points the second to it. Such a pair takes two equal GUID table entries (`X - 1` and `X`), so the table size is the number of stored nodes with `X > 0` and the next element's index is `X + 2`. The same `X` under different parents, including a node and its descendant, is a linked placement: NwcIO keeps it with `NwcNode.IsLinkPlacement`, points `Element` at the first placement, and `NwcIO.Scene` writes it as its own `SceneModel`.
  - `32` (`LcOaPartition`): `[str]` (empty in every file seen), a class-53 body whose name is the partition's source file name, then a trailer. Class 32 nodes can occur at the top level of a `.nwd` or as children of another partition alongside classes 22 and 53. A nested partition ends before its next sibling or the enclosing partition's trailer; class 53 nodes are the top-level children of a `.nwc`. The cache's separate `LcOpNwdPartition` stream starts directly with a class-32 pointer and omits the children's count and slots. Its trailer starts with the light count and light objects, followed by source metadata. Its grammar is `[i32 2][i32 n] n x ptr27 3 x f64 [i32][str loader plugin][i32 format version][i32][i32] 6 x f64 [i32][str][i32][str source path] 3 x f64 4 x f64 [i32][i32]`. A light pointer (`ptr27`) can define a new object of class 27, 28 or 29 or refer to one read earlier. A short DWG trailer ends after the first of its two last words, which is then zero. For the last child of a partition the reader accepts that form only when the parent's whole trailer header follows (`2`, the light count and, for a positive count, a light pointer), because the second word of a full trailer can also be 2. The last four doubles describe a plan box.
  - `27` partition light: `[i32 1][i32 selector (-1, 0 or 1), new ptr182, new ptr185 or shared asset index][13 x f64]`. Class 182 carries a typed asset and class 185 uses the material JSON layout. In a hierarchy a shared index may equal the next object ID and the first aligned double may start with the word 182. When the table contains that index, the reader tries the inline asset first. It accepts a layout only if all declared lights and the source metadata reach the next sibling, enclosing partition trailer or hierarchy tail. Otherwise it restores the light's starting position and object table and retries the shared index. To bound the search when many records overlap, the reader can restart once with shared indices preferred. Both passes enforce the same list and metadata boundaries. In a hierarchy a light ends after 12 doubles if a pointer to a new light or to one before this light starts there or, for the last light, if the next three doubles and one word are followed by a loader name: `LcNwcLoaderPlugin:`, `lcodp` or `nwexport` and then letters, digits or `_`. The separate `LcOpNwdPartition` stream keeps narrower rules. The reader validates the light records and skips their lighting parameters.
  - `28`, `29` partition lights: `[i32 0 or 1][new ptr182, new ptr185 or shared asset index][n x f64]`, with `n` 16 or 17 for class 28 and 21 or 22 for class 29. The layout and the counts were measured by a reporter on a file that is not available here (#310). The record does not show how many values it holds, so the reader takes the smaller count after which a light pointer or, for the last light, the partition metadata starts, and rejects the light if there is none. The values are skipped. The `LcOpNwdPartition` stream does not support these classes, so its length unit stays unknown.
  - `52` display/internal name pair: `[str name][str internal]`. It is the node username, the property tab username and every property key.
- **Attributes** (slots may be null): `86` property tab `[str name][ptr 52][i32 flags][i32 n] n x ([ptr 52 key][i32 type][value])` with value by type `0` none, `1,6,7,10,11` `f64`, `5,15` `i64` (Unix seconds and signed integer, respectively), `2,3` `i32`, `4` and `9` string (type 9 was never seen; it is read as a string), `8` class-52 pointer, `12,13` three or two `f64` coordinates; `31` material; `40` translation; `41` translation and quaternion (`x -> R(q)x + t`); `39` 3x3 column-major matrix and translation; `79` hyperlinks; `200` wraps an inline or shared class-185 material asset, with shared index 1 told from a back-reference as in §2.4.
- **Class 31 material**: `[str name][15 x f64]`. The DWG variant is `[str name][ptr 52 username][i32 zero][14 x f64]`. Its username can be a new object or a back-reference.
- **Class 200 material**: `[str name][i32 X][i32 Y]` followed by an inline or shared asset. When X and Y are zero, the asset slot can instead hold a single word 0 or -1. The observed selector 1 is followed by a zero belonging to the enclosing object or a new class-53 sibling pointer. A class-185 asset back-reference starts with 1 and uses an earlier nonzero id. Before any other word, 1 is shared index 1; the selectors 0 and 1 match shared indices 0 and 1 in the version-455 `.nwc` files seen.
- **Imported IFC element IDs**: The class-86 tab with internal name `lcatfconsumer_Element_tab` can hold `lcatfconsumer_parameter_GlobalId` and `lcatfconsumer_parameter_IfcGUID`. The reader exposes their valid 22-character IFC ID as `NwcNode.SourceIfcGlobalId` when all valid values agree. The ID belongs to the node carrying the tab.
  `WriteNative` keeps the imported ID separate from the element's export GUID and its Revit `IFC_GUID` override. It preserves tab internal names and identifier strings (type 9). If properties were not loaded, it writes the missing ID parameters from the node fields. Contradictory IDs are rejected before writing to the destination.
- **Shared subtrees**: a child pointer may back-reference an earlier node, so the hierarchy is a directed acyclic graph. A node reached through several parents appears once per path when the tree is expanded.
- **Preorder index (`seq`)**: walk from the implicit root in stored order, counting groups, with a shared subtree walked again at every place it occurs. The root has index 0. Every fragment's `seq` indexes this expanded sequence and lands on a leaf; `seq` never decreases along the fragments stream, and a leaf owns one contiguous run of fragments.

### 2.2.1 `LcOaPartitionProps`

```text
ENTRY     LcOaPartitionProps : flags 1, (a, b) = (4, b)
SEGMENT := [int32 0]  ZSTREAM{k}  ZTOC          contiguous zlib streams from offset+4 to offset+length; b = compressed length of ZTOC
ZTOC    := [int32 k] [k x int32 compressed length of ZSTREAM i] zero pad to 8      (length roundup8(4 + 4k))
HIERARCHY HEADER := [int32 k >= 0] [k x int32 n_i]          n_i = number of roots in ZSTREAM i
ZSTREAM i := ROOT{n_i} zero pad to 8                          ids from 100 per stream, no implicit root
ROOT      := a new object (never null, never a back-reference) of class 66, 70, 76, 79, 86, 92, 97, 98 or 180; nested objects are class 52
66        := [str name = null] [ptr 52 key] [i32 flags] PAD8 [i64 value]
70        := [str value] [ptr 52 key] [i32 flags]
76        := [str label] [ptr 52 key] [i32 flags] [str value]
92        := [str name] [ptr 52 key or null] [i32 attribute flags] [i32 publish flags] [4 x str] PAD8 [2 x i64] [4 x str]
97        := the class-97 attribute body of a hierarchy slot
180       := [str name] [i32 0] [i32 0] [16 bytes]
LINK      := the n-th null attribute slot of a hierarchy node, in byte order, takes the n-th root of ZSTREAM 0 ‖ ZSTREAM 1 ‖ ...
```

The roots are the tabs a node uses once (element, parameter, type, material and room tabs) and its element id; tabs shared by two or more nodes stay in the hierarchy. A class-66 root becomes a one-property tab named by its key. A class-76 root becomes one text property, using the key's display name when no label is stored. A class-92 publish attribute (`LcOaExPublishAttribute`) fills its slot without adding node properties. Revit IDs use flags `0x01000000` or `0x00020000` and values in `1..2^31-1`. DWG handles (`LcOpDwgEntityAttrib`) accept flags `0`, `0x02000000` and `0x03000000` as well and retain their 64-bit value. Handles already accepted under the legacy flags and range keep their existing type-2 representation. For MicroStation keys (`LcDgnElementId`, `LcDgnDMRSAttribute`) the reader expects the Revit flags and accepts any 64-bit integer, also zero or negative; outside `1..2^31-1` the value has type 15. The wide positive and negative values come from a report on a file that is not available for checking (#310). Class-97 and class-180 roots fill their slot without adding node properties; the meaning of the 16 bytes of class 180 is not known. The class-180 layout comes from the same report; the 16 bytes are not aligned to 8. The per-node order the exporter writes (`86* 79? 66?`, the 66 last) is not enforced.

### 2.2.2 Lenient fallback scene tree

Containers without a DbCache directory (no `LcOpNwdLogicalHierarchy`, fragments or geometry segment) fall back to a tag 52/53 scan of the streams that look like scene trees, built by `SceneTreeBuilder`:

- A tag-53 record supplies the display name of the next tag-52 node. The class stored on the tag-52 record decides the role: `*Layer` starts a layer, `*Collection`/`*Group` a collection, `*Element`/`*Composite`/`*Instance`/`*Node`/`*Object` an element, and the observed `LcRevit*` names are always recognized. `LcRevitElement` records whose name starts with `Material "` are material definitions and stay properties.
- Collections nest as Category -> Family -> Type. The level is taken from the stored marker name (the localized Category/Family/Type spellings); a marker seen earlier in the same layer keeps its level. For names outside the table, the first three distinct markers of a layer take the three levels, and a new marker after an element starts a new Category.
- Tag-52 records with a property class or a value are attached as properties to the current node.
- GUIDs are assigned in scan order to element nodes; this mapping is only valid when the stream stores exactly one GUID per element.

The nesting is therefore independent of the exporter UI language for the marker names in the table, and repeated markers outside it keep their level; otherwise the first distinct markers and record order decide, and parent links lost by the tag scan cannot be recovered.

### 2.3 GUID Table (`Guids`)
- **Location**: the DbCache entry `LcOpGuidStore`, one zlib stream `[i32 a = 1][i32 n][n x 16-byte GUID]` in Windows layout. The GUID of element `X` is the Revit export GUID of the element (its UniqueId's session GUID with the last 32 bits XORed with the element id).
- **IFC GlobalId**: the 128 bits of the GUID in big-endian (canonical) byte order, written as 22 characters of `0-9A-Za-z_$`, 2 bits then 6 per character, the first character being `0`-`3`.
- **Other containers**: files not read through a DbCache directory are scanned for streams `[int32 ?][int32 count]` where `(streamLength - 8) == count * 16`, followed by the 16-byte GUIDs.

### 2.4 Fragments (`LcOpNwdFragments`)
- **Location**: the DbCache entry whose final segment is `LcOpNwdFragments` (one zlib stream). Framing: `[int32 n] n x pointer`, zero-padded to a multiple of 8. Some writers insert one zero word between `n` and the first `[100][13]`. Pointers follow the rule in §2.2; every root pointer is a new class-13 object.
- **Classes**:
  - `13` fragment: `[f64 D][i32 a][i32 b][i32 c][i32 seq][ptr pose][ptr appearance][ptr geometry]`.
    - `seq`: preorder index of the owning leaf (§2.2).
    - `a`: triangle count Σ(L − 2) over the strip lengths `L` for a triangle record, segment count Σ(L − 1) over the polyline lengths `L` for a line record, or vertex count for a point set.
    - `D`, `b`, `c`: not decoded.
    - `pose` may be null (seen in `.nwd` files saved by Navisworks 2026, in partitions loaded from MicroStation): the record is then placed at its class-93 `c`, unrotated and unscaled.
  - `14` pose: `[3 x f64 t]`, a translation (identity rotation, scale 1). The Revit NWC exporter writes it for unrotated poses.
  - `15` pose: `[3 x f64 t][4 x f64 q]`, `q = (x, y, z, w)` a unit quaternion.
  - `16` pose with scale: class 15 plus `[f64 s]`. The scale is a uniform factor and can be negative.
  - `17` affine pose: three basis rows `[3 x f32][f32 zero]`, then `[f32 one]` and `[3 x f64 t]` aligned to 8. The rows are the images of the local X, Y and Z axes. DWG block insertions with different scale factors per axis can use this pose.
  - `55` appearance: `[i32 flags]`, then `[ptr 54]` when `flags & 1`, a material-asset slot when `flags & 32`, and one `i32` override word for each of the bits `64`, `2` and `4`, plus one more for bit `8` from format version 405 (for bit `2` before 405; the version comes from the section header, §1.1). The override values are consumed without being interpreted. An appearance without bit `1` has no class-54 material; the reader gives its meshes the neutral fallback colour as an inferred material. The slot is null, a class-185 object pointer, or a single shared index into `LcOpSharedNodes`. A slot word of `1` is a back-reference when the next word is the id of a finished class-182 or class-185 object, and otherwise shared index 1 when the table has that entry; the next word then belongs to what follows the slot, for example a new class-93 pointer. In the version-455 `.nwc` files seen, every asset slot holds one shared index, class-200 names match the asset names of the entries they index, and index 0 refers to entry 0. The reader consumes a zero slot as null, so it does not take a texture path from entry 0. The shared stream starts with a count followed by zero-based indexed pointers to class-185 assets or class-102 fonts. A class-102 font stores `[str name][f64][4 x i32]`. A valid new class-185 pointer takes precedence over a shared index with the same lead word. When a stream does not read under the flag rule, the reader retries it with the rules it used before: a class-54 material always, a zero word after the slot for flag `0x71`, an optional zero or 1 for flag `0x61`, and an optional zero word after a new inline asset, each immediately before a new class-93 geometry pointer. When both fail, the error comes from the attempt that read further.
  - `185` material asset: `[str JSON][str metadata][i32 count]`, then `count` items `[str name][i32 embedded][str path]`; an embedded item adds `[str name][i64 length][payload padded to 4]`. For the Generic diffuse image, `userassets` identifies the root key in `materials`. Its enabled `properties.colors.generic_diffuse.connections` identifies the `UnifiedBitmap` entry. `properties.uris.unifiedbitmap_Bitmap.values` supplies the path. The reader looks up that path in the XRef table and prefers the matching record's `RemappedPath` when present. Thumbnail URIs and unrelated bitmap nodes are ignored.
  - `54` material: 14 `f32`: ambient 0–2, diffuse 3–5, specular 6–8 (always 0), emissive 9–11 (always 0), shininess 12 (Revit Shininess / 128), transparency 13 (Revit Transparency / 100, values below 0.1 stored as 0). Channels are quantised to bytes. `31` (hierarchy) uses `f64` fields and names the material (§2.2).
  - `93` geometry reference: `[6 x f32 bbox][3 x f64 c][f32][i32 key][i32 rec]`. `rec` is the 1-based index of a geometry record (§2.5). The box equals the bounding box of the record's positions (a class-181 record has none to compare), and `c` is the offset of those positions: for a posed fragment it is the pose translation in the partition's frame, and it places a fragment without a pose.
- **Placement**: for classes 14–16 the fragment pose places positions as `world = s·R(q)·v + t`, with `s = 1` for classes 14 and 15 and `R(q)` the identity for class 14. `R(q)` is the rotation matrix of the normalised quaternion. For class 17, multiply each basis row by the corresponding local coordinate and add the three results to the translation. No unit conversion is applied.
- **Mirroring**: a negative uniform scale or a negative determinant of the linear basis reverses triangle winding in world-space output.
- **Sharing**: several fragments may reference one geometry record, directly or through back-referenced class 93 objects. A pose slot may reference an earlier class-14, class-15, class-16 or class-17 pose in the stream.

#### Spatial hierarchy (`LcOpNwdSpatialHierarchy`)

In Revit NWC caches this is a single zlib stream holding a tree in preorder. Each node begins with two little-endian int32 values. A tag of 2 or 5 is followed by its child count and then the children. A tag of 1 is followed by the zero-based ordinal of a fragment in the fragments stream. Every fragment ordinal occurs once. The distinction between tags 2 and 5 is unknown.

### 2.5 Table of Contents (`Toc`) and Geometry Chunks
- **Layout**: `[int32 N][int32 ch][ch x int32 compressed chunk size][N x int32 record length]`, zero-padded to a multiple of 8. The padded length is `roundup8(8 + 4*ch + 4*N)`.
- **Chunk sizes** are compressed lengths: they equal the compressed lengths of the `ch` chunk streams.
- **Record cutting**: concatenate the inflated chunk streams. Record `k` starts at the sum of the preceding lengths and has length `len[k]`; the lengths sum to the block length, every start is a multiple of 8, and records may cross chunk boundaries. Fragments index records globally, 1-based.
- **Position of the chunk streams**: in a `.nwc` the chunks are container streams `1..ch` (stream 0 is the partition header). In a `.nwd` they are streams `0..ch-1` and the TOC is stream `ch`.
- **No chunk cap**: large `.nwd` files carry thousands of chunks, so the chunk count is bounded only by the stream length.
- **Segment**: the DbCache entry `LcOpNwdGeometry` is a 4-byte prefix (`int32 65536`), the chunk streams, then the TOC stream as the last stream of the segment.
- **Function**: the master index of the geometry block, giving random access to records.

### 2.6 Geometry Records
Each record is a strict grammar that ends exactly at its TOC length, except a class-181 record, whose body is not read (see below). `int` is a little-endian `int32`; every pad byte and unused packed bit is 0.

```text
RECORD := [100][cls] V UVSLOT NSLOT CSLOT (P SFIELD? | [0 or 1] for points) pad8
V      := [101][60][p1][p2][p2 x f32 xyz] VMAP?      (npos = p2/3; VMAP iff p1 != npos)
        | [101][60][-p1] QV                           (quantised positions)
QV     := [f32 precision][3 x f32 min][3 x f32 max][3 x u8 widths] pad4 [m]
          [ceil(m*(wx+wy+wz)/32) words] VMAP?        (m in 1..p1; VMAP iff m != p1)
UVSLOT := 0 | [id][61] UVBODY
NSLOT  := 0 | [id][100][-p1][pal] PACKED(3*pal, B) NTOK?   (NTOK iff pal != p1)
CSLOT  := 0 | [id][58][5634][-p1][pal][pal x 4 bytes] CTOK?  (CTOK iff pal != p1)
P      := [n][bits][n][ceil(n*bits/32) words]         (strip or polyline lengths L)
SFIELD := [S] TOKENS(S, p1)?                          (class 94 only; tokens iff S > 0)
UVBODY := [p1][fc][fc x f32] TOKENS(p1, fc/2)?        (raw; tokens iff fc/2 != p1)
        | [-p1][f32 minU][f32 minV][f32 maxU][f32 maxV][w][m]
          [ceil(m*(bu+bv)/32) words] TOKENS(p1, m)?  (quantised; tokens iff m != p1)
```

- **Colour palette**: entries are `[A=0xFF][B][G][R]` (a little-endian `uint32` `0xRRGGBBAA`). Evidence: a level's line colour equals its type's colour parameter (a Revit colour int, red in the low byte) in 218 of 218 level lines that are not black; the 95 whose colour tells the orders apart all match this order. A line record can carry several colours, per vertex.
- **Class**: `94` triangles, `95` lines, `96` points, `103` text, `104` disks, `105` cylinder sides, `181` point-cloud voxel reference (below). Class 94 requires normals and allows UVs. Packed lines and points (classes 95 and 96) allow normals and require a null UV slot. The reader validates point normals and discards them. The colour slot is optional (`.nwd` files saved by Navisworks 2026 have triangle records with one and line records without one): a triangle record's colours are read for length and dropped, and a line record without colours falls back to its material colour. Object ids run 100, 101, then 102, 103 over the slots present.
- **`p1` is the render-vertex count**, not the position count. `p2/3` positions are stored; `VMAP` maps each render vertex to a position and is the identity when absent.
- **Quantised positions** (negative first count): `m` points follow as `PACKED` codes `[x bits][y bits][z bits]` per point, with widths of 0 to 32 bits per axis. For an axis with extent `e = max - min`, the step is `e / trunc(e / precision)`. With width 1 the step is `e`, and with width 0 every point takes the minimum. A code `q` decodes to `min + q × step` in single precision. For a nonzero extent, codes beyond the last step are invalid. A zero extent decodes to the minimum at any width. The packed codes and the precision are documented by an independent open-source reader; no Navisworks file that NwcIO was checked against stores them. The compact encoding (§2.5) never uses them.
- **PACKED(count, w)**: bit `j` of the stream is bit `31 - j%32` of little-endian word `j/32`; value `k` occupies bits `k*w` to `k*w+w-1`, most significant first.
- **TOKENS(count, fresh)**: one byte code for every map. State: `out = []`, `next = 0`; read lead bytes until `count` values exist.

  | Lead | Bytes | Meaning |
  | --- | --- | --- |
  | `00-3F` | 1 | run: append `next .. next+b`, then `next += b+1` |
  | `40-7F` | 1 | copy `out[n-d]` with `d = b-0x40` |
  | `80-BF` | 1 | repeat the previous value `b-0x7F` times |
  | `D0-D5` | 1 | normal streams only: axis code (`-1` to `-6`) |
  | `E0-EF xx` | 2 | copy `out[n-d]` with `d = ((b&15)<<8)\|xx` |
  | `F0 hh ll` | 3 | literal `(hh<<8)\|ll`, below `next` |

  At the end `next == fresh`, and the stream is padded to 4 bytes.
- **Normals** (class 94): a palette entry is three two's-complement values of width `B`, divided by `2^(B-1)-1` and normalised; a zero vector means no normal. `B` is not stored in the record: it is the width under which every record of the file parses (16 for `.nwc`, 8 for `.nwd`). Render vertex `r` takes `palette[NIdx[r]]`, or an axis vector for an axis code (`D0` +X, `D1` -X, `D2` +Y, `D3` -Y, `D4` +Z, `D5` -Z).
- **Triangles** (class 94): corners are `0..p1-1` when `S = 0`, otherwise `TOKENS(S, p1)`. `S` is either 0 or at least `p1`: `S = p1` appears in `.nwd` files, where its tokens must introduce each of the `p1` render vertices once, in order, so the corners are the same identity as for `S = 0`. A smaller `S` cannot introduce every render vertex and is rejected. The corners are split by `L` into consecutive strips; in each strip, triangle `i` is `(c[i], c[i+1], c[i+2])` for even `i` and `(c[i+1], c[i], c[i+2])` for odd `i`. Parity restarts in every strip. The triangle count is the sum of `L-2`. Front faces are counter-clockwise.
- **Polylines** (class 95): render vertices `0..p1-1` are split by `L` into open polylines; the segment count is the sum of `L-1`. There is no implicit closing segment.
- **Points** (class 96): each render vertex is one point. An `i32` flag of 0 or 1 follows the attribute slots and precedes the pad to 8.
- **UVBODY**: the raw form stores interleaved `f32` U/V pairs. The quantised form stores `[U0 bits][V0 bits][U1 bits][V1 bits]…` using `PACKED`. The widths are `bu = w & 0xFF` and `bv = (w >> 8) & 0xFF`. A nonzero-width code `q` represents `min + q/(2^bits - 1) × (max - min)`; width zero takes that axis's minimum. Both widths may be zero for a constant pair. The token stream maps each of the `p1` render vertices to a stored pair, independently of the position map. U/V use the lower-left origin, as confirmed by converting a synthetic OBJ with asymmetric coordinates in Navisworks.
- **Text** (class 103): `[100][103][str text][6 x f32][6 x f32 bounds (min then max)][i32 style index][pad8]`. The reader preserves the text, style index, bounds and fragment placement. The glyph triangles counted by the fragment are absent from the geometry record.

- **Class-181 records** start `[100][181]`. They were reported, for a `.nwd` that links point-cloud scans, to refer to external point-cloud voxels instead of holding mesh data; the description comes from the report alone and is not checked against a file. The rest of the record is not documented here: the reader checks only the class, does not decode or validate the body, and cuts the record by its TOC length. A fragment that points at such a record is left out of `Meshes` and `Transforms`. The reader does not compare its bounding box or primitive count with the record, and reports `pointcloud-reference-skipped` with the number of fragments left out. Its other link rules (`seq`, class-22 leaf, record range) still apply. The other meshes keep their fragment index as `Id` and their record index as `GeometryIndex`.

- **Parametric disks and cylinder sides** use class 104 for a disk or cap, `[100][104][flags][center xyz][u xyz][v xyz][radius][pad8]`, and class 105 for a cylinder side, `[100][105][flags][start xyz][end xyz][u xyz][v xyz][radius]`. The centers, cross-section basis vectors and radius are `f32`.
  - Nonzero flags hold a subdivision code `s` from 1 to 7: `s` for a disk and `s << 16 | s` for a side. The circle has 8, 16 and 32 segments for codes 1 to 3 and 32, 64, 128 and 256 for codes 4 to 7. The counts for codes 4 to 7 were measured by a reporter over all parametric records of a file that is not available here, and those for codes 1 and 2 come from another report (#310). One disk with code 1 in that file has an all-zero basis and radius and declares 4 primitives; the reader treats such a disk like flags `0`. The reader checks the basis and positive radius. The fragment counts one triangle per segment for a disk and two for a side, and a different stored count is rejected. A side with coincident centers still declares two primitives per segment. Its mesh retains the owner and round parameters with a point box at the center and no vertices or triangles.
  - With flags `0`, the radius is zero and a side has coincident centers. The fragment declares 4 primitives for a disk or 8 for a side. Its mesh retains the owner and a point bounding box at the center, with zero vertices and triangles.
  - A disk's stored box can match the circle's tight box or the box of its frame-aligned enclosing square. For a side with distinct centers, the box must enclose the surface and fit within the possible projection of a square rotated about the axis, allowing for single-precision rounding. The axis for that projection is either the normal of the stored basis or the line between the two centers, which can differ slightly because the centers are `f32`. When the section projects to nearly zero on an axis, the side's rounding allowance on that axis is at least the radius times 2⁻⁴². The local mesh box includes both the stored box and the reconstructed surface.

- **Raw layout**: a store can also be written without compression. Its triangle, line and point records follow a second grammar, and every record of the store uses it. The reader tries this layout only after the packed widths (and the compact encoding, when allowed) fail somewhere in the store, so a store that parses packed is never read as raw.

  ```text
  RAW    := [100][cls] [101][60][n][n x f32 xyz] RUV RN RC (RP RS? | RF for points) pad8
  RUV    := 0 | [id][61][n][n x 2 f32]
  RN     := 0 | [id][100][n][n x 3 i16] pad4 | [id][59][n][n x 3 f32]
  RC     := 0 | [id][58][flag][n][n x 4 bytes]
  RP     := [count > 0] ARRAY(count)                  (strip or polyline lengths)
  RS     := [S] ARRAY(S)?                             (class 94 from version 20; corners 0..n-1 when S = 0)
  RF     := [0 or 1]                                  (from version 14)
  ARRAY  := entries of u16 from version 75, of i32 before, then pad4
  ```

  `n` is both the position and the render-vertex count, so positions need no map. Class-100 normals are divided by 32767 and normalised; class-59 normals are normalised floats. The four colour bytes are read as R, G, B and A, and the colour flag is not checked. The version is the `navisworks:N` value of a section header (§1.1); without one the current widths apply. Triangles, polylines and the slot rules per class are as in the packed layout, except that a raw point record (class 96) requires a null normal slot. Text and parametric records are read the same way in both layouts. This grammar comes from an independent open-source reader and synthetic tests; no Navisworks file that NwcIO was checked against uses it.

- **Writer records**: `NwcWriter` emits its own simplified record, `[id][94][0][60][p1][p2][p2 x f32 xyz]`, followed by the trailer `["NWCI"][indexCount][indexCount x i32][Id i32][nameLength][UTF-8 name][pad4]`. The fallback mesh parser (§2.5) restores the exact triangle indices, `Id` and `Name` from the trailer; records without it keep the rebuilt strip and the synthesized `Mesh_{index}` identity. The trailer is writer-specific: it is not part of the documented Navisworks grammar.

### 2.7 DB Cache Directory (`DbCache` / `LcOpDBCache`)
The directory is the only stream of section 1. It lists every other segment and tiles section 0 exactly.

```text
DIRECTORY := [int32 head = -1][int32 n] ENTRY{n}      (ends exactly at the stream end)
ENTRY     := [str name] [int32 flags] PAD8 [int64 offset] [int64 length] [int32 a] [int32 b]
PAD8      := one zero int32 if the cursor (from stream start) is 4 mod 8, else nothing
```

- **Names**: `[int32 len][ASCII or UTF-8][zero pad to 4]`. Match a segment by the text after the last `\` (exact, ordinal), for example `LcOpNwdGeometry`. A `.nwc` uses `cache\<Name>` or a bare name; a `.nwd` uses a path-like prefix. A `.nwd` has no `LcOpDBCache` entry.
- **`offset`** is an absolute file offset and **`length`** the byte length in the file. Entries are listed in file order: the first starts right after the section-0 header line and each next one starts where the previous ends.
- **`flags`**: `1` zlib streams, `3` raw bytes.
- **`(a, b)` shapes**:
  - `(0, 0)`: one zlib stream starts at `offset` and its compressed length is `length`;
  - `(4, b)`: a 4-byte prefix sits at `offset`, then consecutive zlib streams follow with no gaps; the last stream's compressed length is `b`, and the segment ends at `offset + length`.
- **Segments the reader uses**: `LcOpNwdLogicalHierarchy` (§2.2), `LcOpGuidStore` (§2.3) and `LcOpNwdFragments` (§2.4) are `(0, 0)`; `LcOpNwdGeometry` (§2.5) and `LcOaPartitionProps` (§2.2.1) are `(4, b)`. `LcOpNwdGeometryCompress` is 40 raw bytes and is not decoded. Other entries are listed but not parsed.
- **Strict path**: a container is read through these segments when section 1 holds exactly one stream, the stream parses as this directory and it names `LcOpNwdLogicalHierarchy`, `LcOpNwdFragments` or `LcOpNwdGeometry`. The original writer's single-section layout uses the lenient path.
- **Native writer**. `NwcWriter.WriteNative` writes the strict tree, fragments, geometry, GUID and property streams. It writes the standalone partition and file info segments for Navisworks. Its optional `IOExtendNwcSource` stream uses the partition header grammar to carry the source metadata and declare the Revit cache's feet to NwcIO.
  Mesh placements use class 14 for translation, 15 for rotation, 16 for non-unit uniform scale, and 17 for explicit affine matrices. The writer converts the local vertices and the translation to feet, not the linear basis or scale.
- **Model API**: `NwcDbCacheEntry.Offset` is the absolute file offset, `Extra` equals `a + b * 2^32`, and `DatabaseName` is the name of the `LcOpDBCache` entry, or `""` when there is none.

### 2.8 External Reference Table (`XRefJson` / `XRefTable`)
- **Signature**: Stream beginning with or containing `{"Type":"XRefTable", ...}`.
- **JSON Structure**:
  ```json
  {
    "Type": "XRefTable",
    "Version": 1,
    "SavedFilename": "C:\\Projects\\Building_Structural.nwc",
    "Table": [
      {
        "OriginalPath": "C:/Program Files/Autodesk/Materials/Textures/1/Mats/124.png",
        "RemappedPath": "C:/Program Files/Autodesk/Materials/Textures/1/Mats/124.png"
      }
    ]
  }
  ```
- **Fields**:
  - `Type`: `"XRefTable"`
  - `Version`: schema version (integer 1)
  - `SavedFilename`: canonical original document path
  - `Table`: array of external file references (textures, linked `.nwc`/`.nwd` files) with `OriginalPath` and `RemappedPath`.

### 2.9 Materials, RGBA Colors & glTF 2.0 (GLB)
- **Strict path**: one material per distinct (class-31 name, diffuse and alpha bytes); shininess is not mapped; see `NwcMesh.Material`. Files read without the DbCache directory take material names and `revit_Color` colours from property records only; materials and meshes without data get a neutral colour marked `NwcMaterial.IsInferred`.
- **Material Records**:
  - `LcRevitElement` with prefix `Material "Name", #ElementId`: defines material instances.
  - `revit_Color` with property `Color`: stores comma-separated `"R, G, B"` integer triples in $0..255$ range (e.g. `"255, 128, 0"`, `"0, 255, 255"`).
  - Material parameters in elements (`ADSK_Материал`, `Материал`, `ADSK_Основной материал элемента`): link elements to material names.
- **glTF 2.0 Binary Container (`.glb`)**:
  - 12-byte header: magic `0x46546C67` (`glTF`), version 2, total byte length.
  - Chunk 0: JSON metadata padded with `0x20` space bytes to 4-byte alignment.
  - Chunk 1: Binary buffer (`BIN\0`, `0x004E4942`) padded with `0x00` bytes to 4-byte alignment.
  - Packed buffers include `POSITION` (VEC3 float), `NORMAL` (VEC3 computed smooth/flat normals), `indices` (SCALAR uint16/uint32), and PBR materials with `baseColorFactor`, `metallicFactor`, `roughnessFactor`.

### 2.10 Federated Multi-Model Assemblies (.nwf) & 3D Spatial Indexing (BVH)
- **NWF Assemblies**:
  - Navisworks files (`.nwf`) reference component models (`.nwc`, `.nwd`) without duplicating geometry.
  - `NwcAssembly` composites multiple documents into a unified coordinate system with hierarchical scene aggregation (`RootNode` -> contributing models -> categories -> families -> elements).
  - Merges meshes, materials, properties, and bounding boxes into a federated model with unified export to GLB, OBJ, and JSON.
- **Bounding Volume Hierarchy (BVH)**:
  - Balanced binary AABB tree constructed using centroid median splits along maximal extent axes ($X, Y, Z$).
  - Sub-millisecond spatial range queries (`QueryBox`) and frustum testing.
  - High-performance raycasting using branch-and-bound AABB traversal followed by double-precision Möller–Trumbore ray-triangle intersection tests with surface normal determination.
  - Multi-model clash detection (`FindClashes`) detecting spatial bounding box collisions across models.

### 2.11 Industry Foundation Classes (IFC2x3 & IFC4 Export)
- **Schema & Format**:
  - Implements buildingSMART ISO 10303-21 STEP physical file exchange format for both **IFC2x3 Coordination View V2.0** and **IFC4 Design Transfer View / Reference View**.
  - Header: `FILE_DESCRIPTION(('ViewDefinition [CoordinationView_V2.0]'),'2;1');`, `FILE_SCHEMA(('IFC2X3'));` or `FILE_DESCRIPTION(('ViewDefinition [DesignTransferView_1.0]'),'2;1');`, `FILE_SCHEMA(('IFC4'));`.
- **Character Encoding**:
  - Full Unicode support with ISO 10303-21 `\X2\HHHH...\X0\` escaping for Cyrillic and international characters (e.g., Russian BIM category and parameter names).
- **Geometric Representations**:
  - **IFC2x3 (Boundary Representation)**: Serialized as `IfcFacetedBrep` composed of `IfcClosedShell` containing `IfcFace` &rarr; `IfcFaceOuterBound` &rarr; `IfcPolyLoop` referencing `IfcCartesianPoint` coordinates, with one point shared per mesh vertex index when `SharedVertices` is enabled (the default); coincident coordinates at different vertex indices are not merged. A mesh whose triangles do not form a closed surface (checked after welding vertices by position) is written as `IfcOpenShell` in an `IfcShellBasedSurfaceModel` with representation type `'SurfaceModel'`; a mesh without a valid triangle gets no body representation.
  - **IFC4 (Modern Tessellation)**: Serialized as `IfcTriangulatedFaceSet` referencing `IfcCartesianPointList3D` with representation type `'Tessellation'`. Reduces entity count and file size by over 60%, delivering sub-120 ms export times for full buildings. `Closed` is `.T.` for a closed surface and `$` (unknown) otherwise.
- **Type Products & Occurrence Relations (`IfcRelDefinesByType`)**:
  - Generates type definition objects (`IfcTypeProduct` subtypes): `IFCWALLTYPE`, `IFCSLABTYPE`, `IFCCOLUMNTYPE`, `IFCBEAMTYPE`, `IFCREINFORCINGBARTYPE`, `IFCFOOTINGTYPE`, `IFCRAILINGTYPE`, `IFCROOFTYPE`, `IFCSTAIRTYPE` (IFC4; IFC2x3 stairs get a proxy type), `IFCPIPESEGMENTTYPE`, `IFCDUCTSEGMENTTYPE`, `IFCWINDOWTYPE`/`IFCWINDOWSTYLE`, `IFCDOORTYPE`/`IFCDOORSTYLE`, and `IFCBUILDINGELEMENTPROXYTYPE`.
  - Links occurrence instances to their corresponding type object using `IfcRelDefinesByType`.
- **Spatial Structure & Containment**:
  - Full IFC spatial containment graph: `IfcProject` &rarr; `IfcSite` &rarr; `IfcBuilding` &rarr; `IfcBuildingStorey`, linked via `IfcRelAggregates`.
  - Geometric elements are assigned to storeys via `IfcRelContainedInSpatialStructure`.
  - In federated assemblies (`NwcAssembly`), each sub-model forms an independent building storey.
- **Semantic Classification**:
  - Mapping of Navisworks elements to standard IFC entities:
    - Priority: the node's `Category`, `Family`, `Type`/`Тип`, `Element Type`, `IFC Type` or `IfcEntity` property, then the node class and name, then the mesh name. Material names never decide the class.
    - Keywords match at word-token starts only (`Drywall` is not a wall, `Outdoor` is not a door), so Russian stems such as `стен`, `перекрыт`, `колонн`, `арматур` and English words such as `wall`, `slab`, `column`, `rebar`, `pipe`, `duct` are recognized. Nothing matching falls back to `IFCBUILDINGELEMENTPROXY` (or `IFCFLOWSEGMENT` for pipes/ducts in IFC2X3).
    - Type objects are named from the node's `Family`/`Type` property, then the element name; the material name is not used.
    - Attribute lists follow the selected schema (IFC2x3 or IFC4). IFC2x3 requires `NominalDiameter` and `CrossSectionArea` on `IFCREINFORCINGBAR`, which an NWC file does not carry, so the placeholders `1.` and `0.` are written there; IFC4 writes `$`.
- **Materials & Properties**:
  - Shading styles serialized via `IfcSurfaceStyle`, `IfcSurfaceStyleShading`, and `IfcColourRgb`, assigned to geometry via `IfcStyledItem`.
  - Element metadata and dimensional bounding parameters exported as `IfcPropertySet` containing `IfcPropertySingleValue` linked to elements via `IfcRelDefinesByProperties`.
- **Global Identifiers**:
  - `IfcGuid` produces deterministic 22-character buildingSMART base64 GUIDs via UUID/SHA-256 namespace hashing. Repeated exports of the same input produce the same GlobalIds.
  - A model key is its source path, or `Model` when absent. In an assembly, repeated keys include the model position. If that generated key matches a unique source key, only the generated key gets an additional suffix. Re-export affected IFC and BCF files together so their IDs still match. Element ids hash the model key, the authoring element id (`NwcNode.IfcGlobalId`, else `NwcNode.ElementGuid`) when present, and the mesh id. Clash and BCF component ids use the same derivation. Property sets and their assignments use the element id.
  - The project, site, building, storeys, aggregation and containment relationships, type objects and type assignments use the source model key for a document or the ordered sequence of model keys for an assembly. Their keys also identify the role, storey position or type as appropriate. Equal types still share one type object within an export. Unrelated exports with identical model keys cannot be distinguished by source.

### 2.12 BIM Collaboration Format (BCF 2.1) & Interactive Clash Reports
- **BCF 2.1 Container Specification**:
  - Formatted as a `.bcfzip` PKZip archive complying with buildingSMART BCF 2.1 specification.
  - Root entry `bcf.version` contains XML version declaration: `<Version VersionId="2.1"><DetailedVersion>2.1</DetailedVersion></Version>`.
  - For each detected spatial clash, a GUID folder `{TopicGuid}/` contains:
    - `markup.bcf`: XML metadata including `<Topic Guid="..." TopicType="Clash" TopicStatus="Active">`, `<Title>`, `<Priority>`, `<CreationAuthor>NwcIO</CreationAuthor>`, `<CreationDate>`, `<Description>` detailing intersecting models and overlap volumes, and link to `<Viewpoints>`.
    - `viewpoint.bcfv`: XML visualization info including `<Components><Selection>` and `<Coloring>` highlighting element A in rose (`#E11D48`) and element B in azure (`#2563EB`) via buildingSMART 22-character `IfcGuid`, and `<PerspectiveCamera>` automatically aimed at the 3D clash intersection center.
- **Interactive Offline HTML Clash Reports**:
  - Standalone HTML document with zero external dependencies (no CDNs, works completely offline in air-gapped environments).
  - Responsive dark-theme BIM UI with Emerald (`#22C55E`) and Azure (`#3B82F6`) accent branding.
  - Discipline cross-clash matrix table ($M_i \times M_j$) showing pairwise conflict density across all contributing models, with clickable cell filtering.
  - Interactive table featuring live search filtering and client-side column sorting by clash index, model names, volumes, and bounding boxes.

### 2.13 Saved Viewpoints & 3D Camera Reverse Engineering
- **Container Identification**:
- **Named `LcOpSavedViewsElement`**: a top-level entry count is followed by named entries. A supported view header is `[i32 0][str name][i32 0][16-byte GUID][i32 0]`, then `[i32 517][i32 projection]` and an 8-aligned camera. The eleven doubles are eye XYZ, quaternion XYZW, aspect, lens, near and far. The lens is vertical height for orthographic projection and vertical angle in radians for perspective. Zero GUIDs are absent IDs. The reader keeps distinct entries in stream order, including repeated names. The camera does not store an orbit target, so the viewer derives a point along the stored viewing direction.
  Tags 847, 887, 895 and 1919 use the same camera prefix. With the default avatar their extensions add 144, 152, 160 and 168 bytes respectively before the common section layout. For tag 1919 the first double of that layout is the saved focal distance. In the common layout the plane count at byte 104 is six. Each plane is `[i32 state][i32 alignment][8-aligned point XYZ][normal XYZ][3 auxiliary f64]`. State 1 is enabled. The set mode and enabled flag are at 648 and 652. Box bounds and rotation quaternion begin at 656. Plane equations retain `normal · position >= normal · point`. An oriented box can be represented as six planes.
  At byte 736 after the start of this layout are the review lists. The supported class-89 entries `LcOpShadOverridesElement` and `LcOpShadFragMaterialElement` store hidden and required node indices, and a class-55/class-54 diffuse and transparency palette addressed by leaf index. Indices use the expanded hierarchy's preorder. The separate document-level `LcOpShadOverridesElement` stores `[count][node, flags]…[0]`, with hidden-mask bit 0 and hidden-value bit 8.

  - Legacy saved viewpoint streams are identified by the presence of marker Tag `517` (`0x0205`), accompanied by consecutive IEEE 754 double sequences representing 3D coordinates and rotation quaternions.
- **Binary Layout of Viewpoint Records**:
  - String record prefix: Length-prefixed 32-bit integer followed by UTF-8 (or CP866 / CP1251 in localized releases) display name string (e.g., `"Общий вид здания"`, `"Navisworks коллизии"`).
  - Legacy names: the reader accepts strict UTF-8 first, then decodes the bytes as both CP866 and CP1251 and keeps the more plausible Russian text (letter-frequency score, with penalties for box-drawing and symbol noise), so a CP1251 name is no longer shown as CP866 mojibake.
  - Header tag: `517` (`0x00000205`), followed by `int32` projection (`0` perspective, `1` orthographic), `int32 0`.
  - Eye position: 3 consecutive 64-bit IEEE 754 doubles at `offset + 12, +20, +28` ($X, Y, Z$ in model world coordinates).
  - Orientation quaternion: 4 consecutive 64-bit IEEE 754 doubles at `offset + 36, +44, +52, +60` ($Q_X, Q_Y, Q_Z, Q_W$), where $Q_X^2 + Q_Y^2 + Q_Z^2 + Q_W^2 \approx 1.0$.
  - Optical parameters:
    - `offset + 68`: Viewport aspect ratio (width / height, double).
    - `offset + 76`: Focal distance to target / look-at center point (double).
    - `offset + 84`: View height / frustum vertical extent (double).
    - `offset + 92`: Near clipping plane distance (double).
  - Writer trailer (not present in Navisworks files): immediately after `offset + 100`, `[int32 "NWVP"][int32 payloadLength]` then a payload starting with `[int32 "NWVP"][int32 version]` and holding field of view in degrees, far distance, projection, viewpoint id, comment count and strings, section planes and the section box. The reader takes the field of view only from the trailer (the `offset + 84` slot is not read as degrees) and prefers the trailer over the heuristic comment scan; records with a trailer are not de-duplicated; `NwcWriter` writes it, other producers do not.
- **Coordinate Frame & Vector Algebra**:
  - Canonical view direction vector in camera local space is along $-Z$ (`(0, 0, -1)`).
  - Canonical up vector in camera local space is along $+Y$ (`(0, 1, 0)`).
  - World viewing direction: $\vec{D} = Q \cdot (0, 0, -1) \cdot Q^*$.
  - World up vector: $\vec{U} = Q \cdot (0, 1, 0) \cdot Q^*$.
  - 3D target / look-at point: $\vec{T} = \vec{P} + \vec{D} \times d_{\text{focal}}$.
- **glTF 2.0 & BCF Integration**:
  - Serialized into glTF 2.0 `cameras` array with perspective projection and vertical field of view (`yfov = FieldOfView * π / 180`, i.e. the camera's vertical FOV in degrees converted straight to radians, falling back to 1.04719755 rad ≈ 60° when not positive; no horizontal-to-vertical conversion is applied — `aspectRatio` is written separately).
  - Placed as camera scene nodes with `translation` ($\vec{P}$) and `rotation` ($Q$).
  - Exported to buildingSMART BCF 2.1 archives with `PerspectiveCamera` and `OrthogonalCamera` visualization blocks.
- **Viewpoint id and unparsed fields**: Records store no viewpoint id: the 24 bytes before every tag are zero. The int after tag 517 is the projection and is decoded (`1` orthographic, `0` perspective). The double 64 bytes after the 8-aligned start of the camera block is the field of view in radians for perspective views and the view height for orthographic ones; NwcIO still does not decode it and defaults to 60°.
