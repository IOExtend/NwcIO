using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using NwcIO.Internal.Parsing;
using NwcIO.Model;

namespace NwcIO.Internal.Container;

/// <summary>
/// Serializes high-level <see cref="NwcDocument"/> components into binary byte streams
/// matching the reverse-engineered Navisworks partition stream layouts.
/// </summary>
internal static class NwcStreamSerializer
{
    public static List<byte[]> SerializeDocument(NwcDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);

        ValidateDocument(doc);

        var streams = new List<byte[]>();

        // 1. PartitionHeader stream
        streams.Add(BuildPartitionHeaderStream(doc.FileInfo));

        // 2. SceneTree & Properties stream
        var sceneTree = BuildSceneTreeStream(doc.PropertyRecords, doc.RootNode);
        if (sceneTree.Length > 0)
        {
            streams.Add(sceneTree);
        }

        // 3. Transforms stream and the writer-side mesh-to-transform links. Links use the index in
        // this list, not NwcTransform.Id: ids repeat across merged documents and are not unique.
        var transforms = CollectTransforms(doc);
        var transformIndices = new Dictionary<NwcTransform, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < transforms.Count; i++)
        {
            transformIndices[transforms[i]] = i;
        }

        if (transforms.Count > 0)
        {
            streams.Add(BuildTransformsStream(transforms));
        }

        if (doc.Meshes.Count > 0)
        {
            streams.Add(BuildTransformLinksStream(doc.Meshes, transformIndices));
        }

        // 4. Guids stream
        if (doc.Guids.Count > 0)
        {
            streams.Add(BuildGuidsStream(doc.Guids));
        }

        // 5 & 6. Geometry and TOC streams
        if (doc.Meshes.Count > 0)
        {
            BuildGeometryAndTocStreams(doc.Meshes, out var geomData, out var tocData);
            streams.Add(geomData);
            streams.Add(tocData);
        }

        // 7. Saved viewpoints stream
        if (doc.SavedViewpoints.Count > 0)
        {
            streams.Add(BuildSavedViewsStream(doc.SavedViewpoints));
        }

        // 8. Selection Sets and Search Sets stream
        if (doc.SelectionSets.Count > 0)
        {
            streams.Add(BuildSelectionSetsStream(doc.SelectionSets));
        }

        // 9. 4D TimeLiner schedule stream
        if (doc.TimeLiner is not null && doc.TimeLiner.Tasks.Count > 0)
        {
            streams.Add(BuildTimeLinerStream(doc.TimeLiner));
        }

        return streams;
    }

    private static void ValidateDocument(NwcDocument doc)
    {
        foreach (var transform in doc.Transforms)
        {
            if (transform.Scale != 1.0)
            {
                throw new ArgumentException($"Transform {transform.Id.ToString(CultureInfo.InvariantCulture)} has scale {transform.Scale.ToString(CultureInfo.InvariantCulture)}; the .nwc writer stores only rotation and translation.", nameof(doc));
            }

            if (transform.Matrix is not null)
            {
                throw new ArgumentException($"Transform {transform.Id.ToString(CultureInfo.InvariantCulture)} has explicit matrix; the .nwc writer stores only rotation and translation.", nameof(doc));
            }
        }

        foreach (var mesh in doc.Meshes)
        {
            if (mesh.Transform is { } mt)
            {
                if (mt.Scale != 1.0)
                {
                    throw new ArgumentException($"Transform {mt.Id.ToString(CultureInfo.InvariantCulture)} has scale {mt.Scale.ToString(CultureInfo.InvariantCulture)}; the .nwc writer stores only rotation and translation.", nameof(doc));
                }

                if (mt.Matrix is not null)
                {
                    throw new ArgumentException($"Transform {mt.Id.ToString(CultureInfo.InvariantCulture)} has explicit matrix; the .nwc writer stores only rotation and translation.", nameof(doc));
                }
            }

            if (mesh.IsPointSet)
            {
                throw new ArgumentException($"Mesh {mesh.Id.ToString(CultureInfo.InvariantCulture)} holds point primitives, which the .nwc writer cannot store.", nameof(doc));
            }

            if (mesh.LineIndices.Count > 0)
            {
                throw new ArgumentException($"Mesh {mesh.Id.ToString(CultureInfo.InvariantCulture)} holds line segments, which the .nwc writer cannot store.", nameof(doc));
            }

            if (mesh.Indices.Count % 3 != 0)
            {
                throw new ArgumentException($"Mesh {mesh.Id.ToString(CultureInfo.InvariantCulture)} has {mesh.Indices.Count.ToString(CultureInfo.InvariantCulture)} indices; expected a multiple of 3.", nameof(doc));
            }

            for (var i = 0; i < mesh.Indices.Count; i++)
            {
                var index = mesh.Indices[i];
                if (index < 0 || index >= mesh.Vertices.Count)
                {
                    throw new ArgumentException($"Mesh {mesh.Id.ToString(CultureInfo.InvariantCulture)}, index {i.ToString(CultureInfo.InvariantCulture)} is {index.ToString(CultureInfo.InvariantCulture)}; expected 0..{(mesh.Vertices.Count - 1).ToString(CultureInfo.InvariantCulture)}.", nameof(doc));
                }
            }

            if (mesh.Vertices.Count < MeshParser.MinMeshVertices ||
                mesh.Vertices.Count > MeshParser.MaxPlausibleVertices)
            {
                throw new ArgumentException($"Mesh {mesh.Id} has {mesh.Vertices.Count} vertices; expected {MeshParser.MinMeshVertices}..{MeshParser.MaxPlausibleVertices}.", nameof(doc));
            }

            for (var i = 0; i < mesh.Vertices.Count; i++)
            {
                var vertex = mesh.Vertices[i];
                if (!IsValidCoordinate(vertex.X) || !IsValidCoordinate(vertex.Y) || !IsValidCoordinate(vertex.Z))
                {
                    throw new ArgumentException($"Mesh {mesh.Id}, vertex {i} has a non-finite coordinate or magnitude greater than {MeshParser.MaxCoordinateMagnitude}.", nameof(doc));
                }
            }
        }

        foreach (var record in doc.PropertyRecords)
        {
            if (record.Tag is 52 or 53)
            {
                ValidateRecord(record.FirstInt, record.Name, record.Class, record.Tag == 52);
                if (record.Tag == 52)
                {
                    ValidatePropertyValue(record, record.ValueType);
                }
            }
        }

        // The serializer uses the node tree only when no flat records are supplied.
        if (doc.PropertyRecords.Count == 0 && doc.RootNode is not null)
        {
            ValidateNode(doc.RootNode);
        }

        for (var i = 0; i < doc.SavedViewpoints.Count; i++)
        {
            var name = doc.SavedViewpoints[i].Name;
            // Blank names are serialized as "Viewpoint {i + 1}" by BuildSavedViewsStream.
            if (!string.IsNullOrWhiteSpace(name) && !ViewpointParser.IsWritableName(name))
            {
                throw new ArgumentException($"Viewpoint at index {i} has a name the reader would rename.", nameof(doc));
            }

            var viewpoint = doc.SavedViewpoints[i];
            if (viewpoint.Comments.Count > ViewpointExtensionFormat.MaxComments ||
                viewpoint.Comments.Any(c => Encoding.UTF8.GetByteCount(c) > ViewpointExtensionFormat.MaxCommentBytes) ||
                viewpoint.SectionPlanes.Count > ViewpointExtensionFormat.MaxSectionPlanes)
            {
                throw new ArgumentException($"Viewpoint at index {i} has more comments, longer comments or more section planes than the reader accepts.", nameof(doc));
            }
        }
    }

    private static bool IsValidCoordinate(double value) =>
        double.IsFinite(value) && Math.Abs(value) <= MeshParser.MaxCoordinateMagnitude;

    private static void ValidateRecord(int id, string name, string className, bool requireClass)
    {
        if (string.IsNullOrEmpty(name) || (requireClass && string.IsNullOrEmpty(className)))
        {
            throw new ArgumentException($"Record {id} must have a non-empty Name{(requireClass ? " and Class" : "")}.");
        }
    }

    private static void ValidatePropertyValue(NwcPropertyRecord record, int valueType)
    {
        if (valueType is < 0 or 14 or > 15)
        {
            throw new ArgumentException($"Property '{record.Name}' (record {record.FirstInt}) has unsupported value type {valueType}; the .nwc writer stores types 0..13 and 15.");
        }

        if (valueType is 0 or 2 or 3 && record.IntValue is < int.MinValue or > int.MaxValue)
        {
            throw new ArgumentException($"Property '{record.Name}' (record {record.FirstInt}) has IntValue {record.IntValue}, outside the 32-bit range of value type {valueType}.");
        }
    }

    private static void ValidateNode(NwcNode node)
    {
        ValidateRecord(node.Id, node.Name, node.Class, true);
        foreach (var property in node.Properties)
        {
            ValidateRecord(property.FirstInt, property.Name, property.Class, true);
            ValidatePropertyValue(property, property.ValueType != 0 ? property.ValueType : 4);
        }

        foreach (var child in node.Children)
        {
            ValidateNode(child);
        }
    }

    public static byte[] BuildSelectionSetsStream(IReadOnlyList<Model.Sets.NwcSetItem> sets)
    {
        using var xmlMs = new MemoryStream();
        Model.Sets.NwcXmlSetSerializer.Write(sets, xmlMs);
        byte[] xmlBytes = xmlMs.ToArray();

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);

        w.Write(100); // tag category
        w.Write(105); // tag SelectionSets
        w.Write(sets.Count);
        w.Write(xmlBytes.Length);
        w.Write(xmlBytes);

        return ms.ToArray();
    }

    public static byte[] BuildTimeLinerStream(Model.TimeLiner.NwcTimeLinerSchedule schedule)
    {
        using var xmlMs = new MemoryStream();
        Model.TimeLiner.NwcTimeLinerXmlSerializer.Write(schedule, xmlMs);
        var xmlBytes = xmlMs.ToArray();

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);

        w.Write(100); // tag category
        w.Write(106); // tag TimeLiner
        w.Write(schedule.Tasks.Count);
        w.Write(xmlBytes.Length);
        w.Write(xmlBytes);

        return ms.ToArray();
    }

    public static byte[] BuildPartitionHeaderStream(NwcFileInfo fileInfo)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);

        // Marker [int64 7]
        w.Write(7L);

        // Length-prefixed source path (int32 len, utf8 bytes)
        string path = !string.IsNullOrWhiteSpace(fileInfo.SourcePath) ? fileInfo.SourcePath : "Model.rvt";
        byte[] pathBytes = Encoding.UTF8.GetBytes(path);
        w.Write(pathBytes.Length);
        w.Write(pathBytes);
        w.Write(new byte[(4 - (pathBytes.Length % 4)) % 4]);

        // [int32 -1], then the timestamp aligned to 8 from the stream start
        w.Write(-1);
        if (ms.Position % 8 == 4)
        {
            w.Write(0);
        }

        // [int64 timestamp in unix seconds]
        // A Local value (DateTime.Now, File.GetLastWriteTime) is converted; an Unspecified one is taken as UTC
        long timestamp = fileInfo.SourceTimestampUtc is { } sourceTimestamp
            ? new DateTimeOffset(sourceTimestamp.Kind == DateTimeKind.Local
                ? sourceTimestamp.ToUniversalTime()
                : DateTime.SpecifyKind(sourceTimestamp, DateTimeKind.Utc)).ToUnixTimeSeconds()
            : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        w.Write(timestamp);

        // [int64 source file size], negative when unknown
        w.Write(fileInfo.SourceByteSize ?? -1L);

        // Length-prefixed loader plugin
        string plugin = !string.IsNullOrWhiteSpace(fileInfo.LoaderPlugin) ? fileInfo.LoaderPlugin : "LcOpRevitExport";
        byte[] pluginBytes = Encoding.UTF8.GetBytes(plugin);
        w.Write(pluginBytes.Length);
        w.Write(pluginBytes);
        w.Write(new byte[(4 - (pluginBytes.Length % 4)) % 4]);

        // Put the declaration before the partially decoded export options. Older readers see one more option.
        if (fileInfo.LengthUnit != NwcLengthUnit.Unknown)
        {
            WriteOption(PartitionHeaderParser.WriterUnitPrefix + fileInfo.LengthUnit);
        }

        foreach (var option in fileInfo.Options)
        {
            WriteOption(option);
        }

        return ms.ToArray();

        void WriteOption(string option)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(option);
            w.Write(bytes.Length);
            w.Write(bytes);
        }
    }

    public static byte[] BuildSceneTreeStream(IReadOnlyList<NwcPropertyRecord> records, NwcNode? rootNode)
    {
        if (records.Count == 0 && rootNode is null)
        {
            return Array.Empty<byte>();
        }

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);

        // SceneTree signature: [100][86]
        w.Write(100);
        w.Write(86);

        if (records.Count > 0)
        {
            foreach (var r in records)
            {
                if (r.Tag == 53)
                {
                    w.Write(r.FirstInt);
                    w.Write(53);
                    WritePaddedString(w, r.Name);
                    if (r.ParentId is { } parentId)
                    {
                        w.Write(-2);
                        w.Write(parentId);
                    }
                }
                else if (r.Tag == 52)
                {
                    w.Write(r.FirstInt);
                    w.Write(52);
                    WritePaddedString(w, r.Name);
                    WritePaddedString(w, r.Class);
                    w.Write(r.ValueType);
                    WritePropertyValue(w, r.ValueType, r.Value, r.IntValue, r.DoubleValue, r.ReferenceId, r.ReferenceTag, r.ReferenceClass);
                }
            }
        }
        else if (rootNode is not null)
        {
            FlattenRoot(w, rootNode);
        }

        return ms.ToArray();
    }

    private static void WritePropertyValue(
        BinaryWriter w,
        int valueType,
        string? value,
        long? intValue = null,
        double? doubleValue = null,
        int? referenceId = null,
        int? referenceTag = null,
        string? referenceClass = null)
    {
        switch (valueType)
        {
            case 4:
            case 9:
                WritePaddedString(w, value ?? string.Empty);
                break;
            case 0:
            case 2:
            case 3:
                w.Write(checked((int)(intValue
                    ?? (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var iv) ? iv : 0))));
                break;
            case 1:
            case 6:
            case 7:
            case 10:
            case 11:
                w.Write(doubleValue
                    ?? (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var dv) ? dv : 0.0));
                break;
            case 15:
                w.Write(intValue ?? (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)
                    ? integer : throw new ArgumentException("A type-15 property requires a signed 64-bit integer.", nameof(value))));
                break;
            case 5:
                long unixSec = intValue ?? 0L;
                if (intValue is null && value is not null)
                {
                    if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
                    {
                        unixSec = dto.ToUnixTimeSeconds();
                    }
                    else
                    {
                        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out unixSec);
                    }
                }
                w.Write(unixSec);
                break;
            case 8:
                w.Write(referenceId ?? 0);
                w.Write(referenceTag ?? 0);
                WritePaddedString(w, value ?? string.Empty);
                WritePaddedString(w, referenceClass ?? string.Empty);
                break;
            case 12:
                WritePointDoubles(w, value, 3);
                break;
            case 13:
                WritePointDoubles(w, value, 2);
                break;
            default:
                throw new NotSupportedException($"Unsupported property value type {valueType}.");
        }
    }

    private static void WritePointDoubles(BinaryWriter w, string? value, int count)
    {
        var doubles = new double[count];
        if (!string.IsNullOrWhiteSpace(value))
        {
            var parts = value.Trim('(', ')').Split(',', StringSplitOptions.TrimEntries);
            for (int i = 0; i < Math.Min(parts.Length, count); i++)
            {
                if (double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                {
                    doubles[i] = d;
                }
            }
        }
        for (int i = 0; i < count; i++)
        {
            w.Write(doubles[i]);
        }
    }

    private static void FlattenRoot(BinaryWriter w, NwcNode rootNode)
    {
        // The root becomes the model root itself: its name and properties are written as records for id 0,
        // children follow with parent marker 0.
        w.Write(0);
        w.Write(53);
        WritePaddedString(w, rootNode.Name);
        w.Write(-2);
        w.Write(0);

        w.Write(0);
        w.Write(52);
        WritePaddedString(w, rootNode.Name);
        WritePaddedString(w, !string.IsNullOrEmpty(rootNode.Class) ? rootNode.Class : "Model");
        w.Write(0);
        w.Write(0);

        foreach (var prop in rootNode.Properties)
        {
            w.Write(0);
            w.Write(52);
            WritePaddedString(w, prop.Name);
            WritePaddedString(w, prop.Class);
            int vType = prop.ValueType != 0 ? prop.ValueType : 4;
            w.Write(vType);
            WritePropertyValue(w, vType, prop.Value, prop.IntValue, prop.DoubleValue, prop.ReferenceId, prop.ReferenceTag, prop.ReferenceClass);
        }

        foreach (var child in rootNode.Children)
        {
            FlattenNode(w, child, 0);
        }
    }

    private static void FlattenNode(BinaryWriter w, NwcNode node, int? parentId)
    {
        // Emit Tag 53 (node name). A -2 marker followed by the parent id keeps the hierarchy;
        // readers without parent support still consume just the name.
        w.Write(node.Id);
        w.Write(53);
        WritePaddedString(w, node.Name);
        if (parentId.HasValue)
        {
            w.Write(-2);
            w.Write(parentId.Value);
        }

        // Emit Tag 52 (identity record)
        w.Write(node.Id);
        w.Write(52);
        WritePaddedString(w, node.Name);
        WritePaddedString(w, !string.IsNullOrEmpty(node.Class) ? node.Class : "LcRevitData_Element");
        w.Write(0); // valueType 0
        w.Write(node.Id);

        // Emit properties if any
        foreach (var prop in node.Properties)
        {
            w.Write(node.Id);
            w.Write(52);
            WritePaddedString(w, prop.Name);
            WritePaddedString(w, prop.Class);
            int vType = prop.ValueType != 0 ? prop.ValueType : 4;
            w.Write(vType);
            WritePropertyValue(w, vType, prop.Value, prop.IntValue, prop.DoubleValue, prop.ReferenceId, prop.ReferenceTag, prop.ReferenceClass);
        }

        foreach (var child in node.Children)
        {
            FlattenNode(w, child, node.Id);
        }
    }

    public static byte[] BuildTransformsStream(IReadOnlyList<NwcTransform> transforms)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);

        w.Write(TransformStreamFormat.TransformsMagic);
        w.Write(transforms.Count);

        for (int i = 0; i < transforms.Count; i++)
        {
            var t = transforms[i];
            w.Write(t.Id);
            w.Write(13); // TagTransform

            w.Write(1);  // inner id
            w.Write(15); // TagPose
            w.Write(t.Translation.X);
            w.Write(t.Translation.Y);
            w.Write(t.Translation.Z);
            w.Write(t.Rotation.X);
            w.Write(t.Rotation.Y);
            w.Write(t.Rotation.Z);
            w.Write(t.Rotation.W);

            if (t.BoundingBox is { IsEmpty: false } bbox)
            {
                w.Write(2);  // inner id
                w.Write(93); // TagBoundingBox
                w.Write((float)bbox.Min.X);
                w.Write((float)bbox.Min.Y);
                w.Write((float)bbox.Min.Z);
                w.Write((float)bbox.Max.X);
                w.Write((float)bbox.Max.Y);
                w.Write((float)bbox.Max.Z);
            }
        }

        return ms.ToArray();
    }

    public static byte[] BuildTransformLinksStream(
        IReadOnlyList<NwcMesh> meshes,
        IReadOnlyDictionary<NwcTransform, int> transformIndices)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(TransformStreamFormat.LinksMagic);
        w.Write(meshes.Count);
        foreach (var mesh in meshes)
        {
            w.Write(mesh.Transform is { } transform && transformIndices.TryGetValue(transform, out int index)
                ? index
                : -1);
        }

        return ms.ToArray();
    }

    private static List<NwcTransform> CollectTransforms(NwcDocument doc)
    {
        var result = new List<NwcTransform>();
        var seen = new HashSet<NwcTransform>(ReferenceEqualityComparer.Instance);

        void Add(NwcTransform transform)
        {
            if (seen.Add(transform))
            {
                result.Add(transform);
            }
        }

        foreach (var transform in doc.Transforms)
        {
            Add(transform);
        }

        foreach (var mesh in doc.Meshes)
        {
            if (mesh.Transform is { } transform)
            {
                Add(transform);
            }
        }

        return result;
    }

    public static byte[] BuildGuidsStream(IReadOnlyList<Guid> guids)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);

        w.Write(0);
        w.Write(guids.Count);
        foreach (var g in guids)
        {
            w.Write(g.ToByteArray());
        }

        return ms.ToArray();
    }

    // Marks the writer's own mesh trailer: mesh Id, triangle indices and Name follow the positions.
    // "NWCI" in little-endian byte order; real geometries keep their documented grammar and never carry it.
    internal const int MeshTrailerMagic = 0x4943574E;

    public static void BuildGeometryAndTocStreams(
        IReadOnlyList<NwcMesh> meshes,
        out byte[] geomData,
        out byte[] tocData)
    {
        using var geomMs = new MemoryStream();
        using var geomWriter = new BinaryWriter(geomMs);
        var recordLengths = new int[meshes.Count];

        for (int r = 0; r < meshes.Count; r++)
        {
            var mesh = meshes[r];
            var verts = mesh.Vertices;
            int vCount = verts.Count;
            var nameBytes = Encoding.UTF8.GetBytes(mesh.Name ?? string.Empty);
            int namePad = (4 - (nameBytes.Length & 3)) & 3;
            int rLen = 24 + vCount * 12 + 16 + mesh.Indices.Count * 4 + nameBytes.Length + namePad;
            recordLengths[r] = rLen;

            // The record id stays a unique parse index; the mesh id is stored in the trailer, so Id 0
            // is preserved instead of being replaced by the record position.
            geomWriter.Write(r); // recId
            geomWriter.Write(94);                         // recTag (94)
            geomWriter.Write(0);                          // flags
            geomWriter.Write(60);                         // subTag (60)
            geomWriter.Write(vCount);                     // p1
            geomWriter.Write(vCount * 3);                 // p2

            for (int v = 0; v < vCount; v++)
            {
                geomWriter.Write((float)verts[v].X);
                geomWriter.Write((float)verts[v].Y);
                geomWriter.Write((float)verts[v].Z);
            }

            // Writer extension: exact triangle indices and the mesh name, which the record header has no room for.
            geomWriter.Write(MeshTrailerMagic);
            geomWriter.Write(mesh.Indices.Count);
            for (int i = 0; i < mesh.Indices.Count; i++)
            {
                geomWriter.Write(mesh.Indices[i]);
            }

            geomWriter.Write(mesh.Id);
            geomWriter.Write(nameBytes.Length);
            geomWriter.Write(nameBytes);
            for (int p = 0; p < namePad; p++)
            {
                geomWriter.Write((byte)0);
            }
        }

        geomData = geomMs.ToArray();

        using var tocMs = new MemoryStream();
        using var tocWriter = new BinaryWriter(tocMs);
        tocWriter.Write(meshes.Count);    // recordCount
        tocWriter.Write(1);               // chunkCount = 1
        tocWriter.Write(geomData.Length); // chunkSizes[0]
        for (int r = 0; r < meshes.Count; r++)
        {
            tocWriter.Write(recordLengths[r]);
        }

        tocData = tocMs.ToArray();
    }

    public static byte[] BuildSavedViewsStream(IReadOnlyList<NwcSavedViewpoint> viewpoints)
    {
        using var vpMs = new MemoryStream();
        using var vpWriter = new BinaryWriter(vpMs);

        for (int i = 0; i < viewpoints.Count; i++)
        {
            var vp = viewpoints[i];
            var cam = vp.Camera ?? new NwcCamera();

            // Name preamble before tag 517 so ViewpointParser.ExtractViewName finds it
            string viewName = !string.IsNullOrWhiteSpace(vp.Name) ? vp.Name : $"Viewpoint {i + 1}";
            byte[] nameBytes = Encoding.UTF8.GetBytes(viewName);
            vpWriter.Write(nameBytes.Length);
            vpWriter.Write(nameBytes);
            int pad = (4 - (nameBytes.Length & 3)) & 3;
            for (int p = 0; p < pad; p++)
            {
                vpWriter.Write((byte)0);
            }

            // Tag 517 record
            vpWriter.Write(517); // tag
            vpWriter.Write(cam.Projection == NwcCameraProjection.Orthographic ? 1 : 0); // projection
            vpWriter.Write(0);   // flags
            vpWriter.Write(cam.Position.X);
            vpWriter.Write(cam.Position.Y);
            vpWriter.Write(cam.Position.Z);

            var rot = cam.Rotation.Normalized();

            vpWriter.Write(rot.X);
            vpWriter.Write(rot.Y);
            vpWriter.Write(rot.Z);
            vpWriter.Write(rot.W);
            vpWriter.Write(cam.AspectRatio > 0 ? cam.AspectRatio : 1.7777777777777777);
            vpWriter.Write(cam.FocalDistance > 0 ? cam.FocalDistance : 10.0);
            vpWriter.Write(cam.FieldOfView > 0 ? cam.FieldOfView : 60.0);
            vpWriter.Write(cam.NearDistance > 0 ? cam.NearDistance : 0.1);

            WriteViewpointExtension(vpWriter, vp, cam);

            // Comments
            if (vp.Comments.Count > 0)
            {
                foreach (var c in vp.Comments)
                {
                    byte[] cBytes = Encoding.UTF8.GetBytes(c);
                    vpWriter.Write(cBytes.Length);
                    vpWriter.Write(cBytes);
                    int cPad = (4 - (cBytes.Length & 3)) & 3;
                    for (int p = 0; p < cPad; p++)
                    {
                        vpWriter.Write((byte)0);
                    }
                }
            }
        }

        // Pad stream to at least 120 bytes so StreamClassifier.IsSavedViewsStream runs
        while (vpMs.Length < 128)
        {
            vpWriter.Write(0);
        }

        return vpMs.ToArray();
    }

    private static void WriteViewpointExtension(BinaryWriter w, NwcSavedViewpoint viewpoint, NwcCamera camera)
    {
        using var ms = new MemoryStream();
        using (var ext = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            ext.Write(ViewpointExtensionFormat.Magic);
            ext.Write(ViewpointExtensionFormat.Version);
            ext.Write(camera.FieldOfView > 0 ? camera.FieldOfView : 60.0);
            ext.Write(camera.FarDistance);
            ext.Write((int)camera.Projection);

            ext.Write(viewpoint.Id.HasValue ? 1 : 0);
            if (viewpoint.Id is { } id)
            {
                ext.Write(id.ToByteArray());
            }

            ext.Write(viewpoint.Comments.Count);
            foreach (string comment in viewpoint.Comments)
            {
                WritePaddedString(ext, comment);
            }

            ext.Write(viewpoint.SectionPlanes.Count);
            foreach (var plane in viewpoint.SectionPlanes)
            {
                ext.Write(plane.PlaneIndex);
                ext.Write(plane.IsEnabled ? 1 : 0);
                ext.Write(plane.Normal.X);
                ext.Write(plane.Normal.Y);
                ext.Write(plane.Normal.Z);
                ext.Write(plane.Distance);
                ext.Write((int)plane.Alignment);
            }

            ext.Write(viewpoint.SectionBox is null ? 0 : 1);
            if (viewpoint.SectionBox is { } box)
            {
                ext.Write(box.IsEnabled ? 1 : 0);
                ext.Write(box.Bounds.Min.X);
                ext.Write(box.Bounds.Min.Y);
                ext.Write(box.Bounds.Min.Z);
                ext.Write(box.Bounds.Max.X);
                ext.Write(box.Bounds.Max.Y);
                ext.Write(box.Bounds.Max.Z);
            }
        }

        byte[] payload = ms.ToArray();
        w.Write(ViewpointExtensionFormat.Magic);
        w.Write(payload.Length);
        w.Write(payload);
    }

    private static void WritePaddedString(BinaryWriter w, string s)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(s);
        w.Write(bytes.Length);
        w.Write(bytes);
        int pad = (4 - (bytes.Length & 3)) & 3;
        for (int i = 0; i < pad; i++)
        {
            w.Write((byte)0);
        }
    }
}
