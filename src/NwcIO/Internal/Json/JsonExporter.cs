using System.Globalization;
using System.Text.Json;
using NwcIO.Internal.Container;
using NwcIO.Internal.Parsing;
using NwcIO.Model;

namespace NwcIO.Internal.Json;

/// <summary>Writes a parsed <see cref="NwcDocument"/> to JSON.</summary>
internal static class JsonExporter
{
    public static void Write(
        NwcDocument document, Stream output, NwcJsonExportOptions options, CancellationToken cancellationToken = default)
        => WriteCore(document, output, options, asynchronous: false, cancellationToken).GetSynchronousResult();

    public static ValueTask WriteAsync(
        NwcDocument document, Stream output, NwcJsonExportOptions options, CancellationToken cancellationToken)
        => WriteCore(document, output, options, asynchronous: true, cancellationToken);

    private static async ValueTask WriteCore(
        NwcDocument document, Stream output, NwcJsonExportOptions options, bool asynchronous, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = options.Indented });
        try
        {
            await WriteDocument(writer, document, options, asynchronous, cancellationToken).ConfigureAwait(false);
            await Flush(writer, asynchronous, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Disposal must not write to the destination again, including after cancellation.
            writer.Reset(Stream.Null);
        }
    }

    private static async ValueTask WriteDocument(
        Utf8JsonWriter writer, NwcDocument document, NwcJsonExportOptions options, bool asynchronous, CancellationToken cancellationToken)
    {
        writer.WriteStartObject();

        writer.WriteStartObject("file");
        writer.WriteString("sourcePath", document.FileInfo.SourcePath);
        writer.WriteString("sourceTimestampUtc", document.FileInfo.SourceTimestampUtc?.ToString("O"));
        writer.WriteString("loaderPlugin", document.FileInfo.LoaderPlugin);
        WriteModelMetadata(writer, document);
        if (document.FileInfo.FormatVersion is not null)
        {
            writer.WriteNumber("formatVersion", document.FileInfo.FormatVersion.Value);
        }
        if (document.FileInfo.Encoding is not null)
        {
            writer.WriteString("encoding", document.FileInfo.Encoding);
        }
        if (document.FileInfo.ChunkMarker is not null)
        {
            writer.WriteString("chunkMarker", document.FileInfo.ChunkMarker);
        }
        writer.WriteStartArray("options");
        foreach (var option in document.FileInfo.Options)
        {
            await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
            writer.WriteStringValue(option);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();

        writer.WriteNumber("propertyRecordCount", document.PropertyRecords.Count);
        writer.WriteStartArray("records");
        foreach (var record in document.PropertyRecords)
        {
            writer.WriteStartObject();
            writer.WriteNumber("firstInt", record.FirstInt);
            writer.WriteNumber("tag", record.Tag);
            WriteProperty(writer, record);

            writer.WriteEndObject();
            await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
        }

        writer.WriteEndArray();

        writer.WriteNumber("guidCount", document.Guids.Count);
        writer.WriteStartArray("guids");
        foreach (var guid in document.Guids)
        {
            writer.WriteStringValue(guid);
            await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
        }

        writer.WriteEndArray();

        if (options.IncludeTransforms && document.Transforms.Count > 0)
        {
            writer.WriteNumber("transformCount", document.Transforms.Count);
            writer.WriteStartArray("transforms");
            foreach (var transform in document.Transforms)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", transform.Id);

                writer.WriteStartObject("translation");
                WriteSafeNumber(writer, "x", transform.Translation.X);
                WriteSafeNumber(writer, "y", transform.Translation.Y);
                WriteSafeNumber(writer, "z", transform.Translation.Z);
                writer.WriteEndObject();

                writer.WriteStartObject("rotation");
                WriteSafeNumber(writer, "x", transform.Rotation.X);
                WriteSafeNumber(writer, "y", transform.Rotation.Y);
                WriteSafeNumber(writer, "z", transform.Rotation.Z);
                WriteSafeNumber(writer, "w", transform.Rotation.W);
                writer.WriteEndObject();

                // Translation and rotation alone cannot express a scaled or mirrored pose; omitted at 1 so other output is unchanged.
                if (transform.Scale != 1.0)
                {
                    WriteSafeNumber(writer, "scale", transform.Scale);
                }

                if (transform.BoundingBox is { } bbox)
                {
                    writer.WriteStartObject("boundingBox");
                    writer.WriteStartArray("min");
                    WriteSafeNumberValue(writer, bbox.Min.X);
                    WriteSafeNumberValue(writer, bbox.Min.Y);
                    WriteSafeNumberValue(writer, bbox.Min.Z);
                    writer.WriteEndArray();
                    writer.WriteStartArray("max");
                    WriteSafeNumberValue(writer, bbox.Max.X);
                    WriteSafeNumberValue(writer, bbox.Max.Y);
                    WriteSafeNumberValue(writer, bbox.Max.Z);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                WriteMatrix(writer, transform);

                writer.WriteEndObject();
                await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
            }

            writer.WriteEndArray();
        }

        if (options.IncludeSceneTree && document.RootNode is not null)
        {
            writer.WriteStartObject("sceneTree");
            await WriteNodeRecursive(writer, document.RootNode, asynchronous, cancellationToken).ConfigureAwait(false);
            writer.WriteEndObject();
        }

        writer.WriteNumber("meshCount", document.Meshes.Count);
        if (options.IncludeMeshes && document.Meshes.Count > 0)
        {
            writer.WriteStartArray("meshes");
            foreach (var mesh in document.Meshes)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", mesh.Id);
                if (mesh.Node is { } node)
                {
                    writer.WriteNumber("nodeId", node.Id);
                }

                writer.WriteString("name", mesh.Name);
                writer.WriteNumber("vertexCount", mesh.Vertices.Count);
                writer.WriteNumber("triangleCount", mesh.TriangleCount);
                if (mesh.LineIndices.Count > 0)
                {
                    writer.WriteNumber("lineSegmentCount", mesh.LineIndices.Count / 2);
                }

                if (mesh.IsPointSet)
                {
                    writer.WriteNumber("pointCount", mesh.Vertices.Count);
                }

                if (mesh.Text is { } text)
                {
                    writer.WriteString("text", text);
                    if (mesh.TextStyleIndex is int style)
                    {
                        writer.WriteNumber("textStyleIndex", style);
                    }
                }

                if (mesh.Material is not null)
                {
                    writer.WriteString("material", mesh.Material.Name);
                }

                if (mesh.BoundingBox is { } bbox)
                {
                    writer.WriteStartObject("boundingBox");
                    writer.WriteStartArray("min");
                    WriteSafeNumberValue(writer, bbox.Min.X);
                    WriteSafeNumberValue(writer, bbox.Min.Y);
                    WriteSafeNumberValue(writer, bbox.Min.Z);
                    writer.WriteEndArray();
                    writer.WriteStartArray("max");
                    WriteSafeNumberValue(writer, bbox.Max.X);
                    WriteSafeNumberValue(writer, bbox.Max.Y);
                    WriteSafeNumberValue(writer, bbox.Max.Z);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
                await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
            }

            writer.WriteEndArray();
        }

        writer.WriteNumber("materialCount", document.Materials.Count);
        if (options.IncludeMaterials && document.Materials.Count > 0)
        {
            writer.WriteStartArray("materials");
            foreach (var mat in document.Materials)
            {
                await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
                writer.WriteStartObject();
                writer.WriteNumber("id", mat.Id);
                writer.WriteString("name", mat.Name);
                writer.WriteString("color", mat.Color.ToHex(includeAlpha: true));
                WriteSafeNumber(writer, "metallic", mat.Metallic);
                WriteSafeNumber(writer, "roughness", mat.Roughness);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        if (document.XRefs is not null)
        {
            writer.WriteStartObject("xrefs");
            writer.WriteString("type", document.XRefs.Type);
            writer.WriteNumber("version", document.XRefs.Version);
            writer.WriteString("savedFilename", document.XRefs.SavedFilename);
            writer.WriteStartArray("references");
            foreach (var xref in document.XRefs.References)
            {
                await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
                writer.WriteStartObject();
                writer.WriteString("originalPath", xref.OriginalPath);
                writer.WriteString("remappedPath", xref.RemappedPath);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        if (document.DbCache is not null)
        {
            writer.WriteStartObject("dbCache");
            writer.WriteString("databaseName", document.DbCache.DatabaseName);
            writer.WriteNumber("entryCount", document.DbCache.Entries.Count);
            writer.WriteStartArray("entries");
            foreach (var entry in document.DbCache.Entries)
            {
                await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
                writer.WriteStartObject();
                writer.WriteString("name", entry.Name);
                writer.WriteNumber("flags", entry.Flags);
                writer.WriteNumber("offset", entry.Offset);
                writer.WriteNumber("length", entry.Length);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        if (options.IncludeSavedViewpoints && document.SavedViewpoints.Count > 0)
        {
            writer.WriteStartArray("savedViewpoints");
            foreach (var vp in document.SavedViewpoints)
            {
                await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
                writer.WriteStartObject();
                if (vp.Id is { } id)
                    writer.WriteString("id", id);
                else
                    writer.WriteNull("id");
                writer.WriteString("name", vp.Name);

                writer.WriteStartObject("camera");
                writer.WriteString("projection", vp.Camera.Projection.ToString());
                WriteSafeNumber(writer, "fieldOfView", vp.Camera.FieldOfView);
                WriteSafeNumber(writer, "focalDistance", vp.Camera.FocalDistance);
                WriteSafeNumber(writer, "aspectRatio", vp.Camera.AspectRatio);
                WriteSafeNumber(writer, "nearDistance", vp.Camera.NearDistance);
                WriteSafeNumber(writer, "farDistance", vp.Camera.FarDistance);

                writer.WriteStartObject("position");
                WriteSafeNumber(writer, "x", vp.Camera.Position.X);
                WriteSafeNumber(writer, "y", vp.Camera.Position.Y);
                WriteSafeNumber(writer, "z", vp.Camera.Position.Z);
                writer.WriteEndObject();

                writer.WriteStartObject("rotation");
                WriteSafeNumber(writer, "x", vp.Camera.Rotation.X);
                WriteSafeNumber(writer, "y", vp.Camera.Rotation.Y);
                WriteSafeNumber(writer, "z", vp.Camera.Rotation.Z);
                WriteSafeNumber(writer, "w", vp.Camera.Rotation.W);
                writer.WriteEndObject();

                writer.WriteStartObject("direction");
                WriteSafeNumber(writer, "x", vp.Camera.Direction.X);
                WriteSafeNumber(writer, "y", vp.Camera.Direction.Y);
                WriteSafeNumber(writer, "z", vp.Camera.Direction.Z);
                writer.WriteEndObject();

                writer.WriteStartObject("target");
                WriteSafeNumber(writer, "x", vp.Camera.Target.X);
                WriteSafeNumber(writer, "y", vp.Camera.Target.Y);
                WriteSafeNumber(writer, "z", vp.Camera.Target.Z);
                writer.WriteEndObject();

                writer.WriteEndObject(); // camera

                if (vp.Comments.Count > 0)
                {
                    writer.WriteStartArray("comments");
                    foreach (var c in vp.Comments)
                    {
                        await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
                        writer.WriteStringValue(c);
                    }
                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        if (document.Diagnostics.Count > 0)
        {
            writer.WriteStartArray("diagnostics");
            foreach (var diagnostic in document.Diagnostics)
            {
                await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
                writer.WriteStartObject();
                writer.WriteString("severity", diagnostic.Severity.ToString());
                writer.WriteString("code", diagnostic.Code);
                writer.WriteString("message", diagnostic.Message);
                if (diagnostic.StreamIndex is int streamIndex)
                {
                    writer.WriteNumber("streamIndex", streamIndex);
                }
                if (diagnostic.ByteOffset is long byteOffset)
                {
                    writer.WriteNumber("byteOffset", byteOffset);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        if (options.IncludeStreamCatalog)
        {
            await WriteStreamCatalog(writer, document, asynchronous, cancellationToken).ConfigureAwait(false);
        }

        writer.WriteEndObject();
    }

    public static void WriteFile(
        NwcDocument document, string path, NwcJsonExportOptions options, CancellationToken cancellationToken = default) =>
        AtomicFileWriter.Write(path, stream => Write(document, stream, options, cancellationToken), cancellationToken);

    private const int FlushThreshold = 64 * 1024;

    internal static void WriteModelMetadata(Utf8JsonWriter writer, NwcDocument document)
    {
        if (document.FileInfo.SourceByteSize is long size)
        {
            writer.WriteNumber("sourceByteSize", size);
        }
        if (document.MetresPerUnit is double metres)
        {
            writer.WriteString("lengthUnit", document.LengthUnit.GetSymbol());
            writer.WriteNumber("metresPerUnit", metres);
        }
    }

    private static void WriteProperty(Utf8JsonWriter writer, NwcPropertyRecord record)
    {
        writer.WriteString("name", record.Name);
        writer.WriteString("class", record.Class);
        if (record.TabInternalName is { } tab)
        {
            writer.WriteString("tabInternalName", tab);
        }
        if (record.InternalName is { } key)
        {
            writer.WriteString("internalName", key);
        }

        // Match the reader's display strings for programmatically supplied numeric values.
        string? value = record.Value ?? record.IntValue switch
        {
            long seconds when record.ValueType == 5 => HierarchyParser.FormatUnixSeconds(seconds),
            long integer => integer.ToString(CultureInfo.InvariantCulture),
            _ => record.DoubleValue?.ToString("R", CultureInfo.InvariantCulture),
        };
        if (record.Tag == 52 || value is not null)
        {
            writer.WriteNumber("valueType", record.ValueType);
        }
        if (value is not null)
        {
            writer.WriteString("value", value);
        }
    }

    private static async ValueTask WriteNodeRecursive(Utf8JsonWriter writer, NwcNode node, bool asynchronous, CancellationToken cancellationToken)
    {
        writer.WriteNumber("id", node.Id);
        writer.WriteString("name", node.Name);
        writer.WriteString("class", node.Class);
        if (node.Value is not null)
        {
            writer.WriteString("value", node.Value);
        }

        if (node.ElementGuid is { } guid)
        {
            writer.WriteString("guid", guid);
        }

        if (node.SourceIfcGlobalId is { } sourceIfcGlobalId)
        {
            writer.WriteString("sourceIfcGlobalId", sourceIfcGlobalId);
        }

        if (node.Transform is { } transform)
        {
            writer.WriteStartObject("transform");
            writer.WriteStartArray("translation");
            WriteSafeNumberValue(writer, transform.Translation.X);
            WriteSafeNumberValue(writer, transform.Translation.Y);
            WriteSafeNumberValue(writer, transform.Translation.Z);
            writer.WriteEndArray();
            writer.WriteStartArray("rotation");
            WriteSafeNumberValue(writer, transform.Rotation.X);
            WriteSafeNumberValue(writer, transform.Rotation.Y);
            WriteSafeNumberValue(writer, transform.Rotation.Z);
            WriteSafeNumberValue(writer, transform.Rotation.W);
            writer.WriteEndArray();
            if (transform.Scale != 1.0)
            {
                WriteSafeNumber(writer, "scale", transform.Scale);
            }

            WriteMatrix(writer, transform);
            writer.WriteEndObject();
        }

        if (node.Properties.Count > 0)
        {
            writer.WriteStartArray("properties");
            foreach (var prop in node.Properties)
            {
                await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
                writer.WriteStartObject();
                WriteProperty(writer, prop);

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        if (node.Hyperlinks.Count > 0)
        {
            writer.WriteStartArray("hyperlinks");
            foreach (var link in node.Hyperlinks)
            {
                await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
                writer.WriteStartObject();
                writer.WriteString("name", link.Name);
                writer.WriteString("url", link.Url);
                if (link.Category is not null)
                {
                    writer.WriteString("category", link.Category);
                }

                if (link.AttachmentPoints.Count > 0)
                {
                    writer.WriteStartArray("attachmentPoints");
                    foreach (var pt in link.AttachmentPoints)
                    {
                        await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
                        writer.WriteStartArray();
                        WriteSafeNumberValue(writer, pt.X);
                        WriteSafeNumberValue(writer, pt.Y);
                        WriteSafeNumberValue(writer, pt.Z);
                        writer.WriteEndArray();
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        if (node.Children.Count > 0)
        {
            writer.WriteStartArray("children");
            foreach (var child in node.Children)
            {
                writer.WriteStartObject();
                await WriteNodeRecursive(writer, child, asynchronous, cancellationToken).ConfigureAwait(false);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
    }

    // Keeps the pending buffer bounded so the output stream receives data while the export is still running.
    private static ValueTask FlushIfNeeded(Utf8JsonWriter writer, bool asynchronous, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return writer.BytesPending > FlushThreshold ? Flush(writer, asynchronous, cancellationToken) : ValueTask.CompletedTask;
    }

    private static ValueTask Flush(Utf8JsonWriter writer, bool asynchronous, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (asynchronous)
        {
            return new ValueTask(writer.FlushAsync(cancellationToken));
        }

        writer.Flush();
        return ValueTask.CompletedTask;
    }

    private static async ValueTask WriteStreamCatalog(Utf8JsonWriter writer, NwcDocument document, bool asynchronous, CancellationToken cancellationToken)
    {
        var container = document.Container;
        writer.WriteStartObject("container");

        writer.WriteStartArray("sections");
        foreach (var section in container.Sections)
        {
            await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
            writer.WriteStartObject();
            writer.WriteNumber("fileOffset", section.FileOffset);
            writer.WriteString("format", section.Format);
            writer.WriteStartArray("tokens");
            foreach (var token in section.Tokens)
            {
                await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
                writer.WriteStringValue(token);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();

        writer.WriteNumber("streamCount", container.Streams.Count);
        writer.WriteStartArray("streams");
        foreach (var stream in container.Streams)
        {
            await FlushIfNeeded(writer, asynchronous, cancellationToken).ConfigureAwait(false);
            writer.WriteStartObject();
            writer.WriteNumber("index", stream.Index);
            writer.WriteNumber("fileOffset", stream.FileOffset);
            writer.WriteNumber("compressedLength", stream.CompressedLength);
            writer.WriteNumber("decompressedLength", stream.DecompressedLength);
            if (stream.GapBefore > 0)
            {
                writer.WriteNumber("gapBefore", stream.GapBefore);
            }

            writer.WriteString("kind", stream.Kind.ToString());
            writer.WriteEndObject();
        }

        writer.WriteEndArray();

        if (container.TrailingGap > 0)
        {
            writer.WriteNumber("trailingGap", container.TrailingGap);
        }

        writer.WriteEndObject();
    }

    private static void WriteSafeNumber(Utf8JsonWriter writer, string propertyName, double value)
    {
        if (double.IsFinite(value))
        {
            writer.WriteNumber(propertyName, value);
        }
        else
        {
            writer.WriteNull(propertyName);
        }
    }

    private static void WriteMatrix(Utf8JsonWriter writer, NwcTransform transform)
    {
        // A fixed-size matrix can be written without allocating an array for every transform.
        Span<double> matrix = stackalloc double[16];
        transform.CopyMatrixTo(matrix);
        writer.WriteStartArray("matrix");
        foreach (double value in matrix)
        {
            WriteSafeNumberValue(writer, value);
        }
        writer.WriteEndArray();
    }

    private static void WriteSafeNumberValue(Utf8JsonWriter writer, double value)
    {
        if (double.IsFinite(value))
        {
            writer.WriteNumberValue(value);
        }
        else
        {
            writer.WriteNullValue();
        }
    }
}
