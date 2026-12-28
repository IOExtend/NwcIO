using System.Text.Json;
using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public sealed class JsonExportTests
{
    [Fact]
    public void Json_ReportsSourceUnitsAndLineSegmentsWithoutRescalingCoordinates()
    {
        var line = new NwcMesh
        {
            Id = 1,
            Vertices = [new(0, 0, 0), new(500, 0, 0), new(500, 300, 0)],
            LineIndices = [0, 1, 1, 2, 2, 0],
            Indices = [],
            BoundingBox = new(Vector3d.Zero, new(500, 300, 0)),
        };
        var doc = NwcDocument.Create(
            fileInfo: new() { LengthUnit = NwcLengthUnit.Millimeters, SourceByteSize = 4_294_967_296 },
            meshes: [line]);

        using var json = JsonDocument.Parse(doc.ToJson(new() { IncludeMeshes = true, IncludeSceneTree = false }));
        var file = json.RootElement.GetProperty("file");
        Assert.Equal("mm", file.GetProperty("lengthUnit").GetString());
        Assert.Equal(0.001, file.GetProperty("metresPerUnit").GetDouble());
        Assert.Equal(4_294_967_296, file.GetProperty("sourceByteSize").GetInt64());
        var mesh = json.RootElement.GetProperty("meshes")[0];
        Assert.Equal(3, mesh.GetProperty("lineSegmentCount").GetInt32());
        Assert.Equal(0, mesh.GetProperty("triangleCount").GetInt32());
        Assert.False(mesh.TryGetProperty("pointCount", out _));
        Assert.Equal(500, mesh.GetProperty("boundingBox").GetProperty("max")[0].GetDouble());
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, 0L)]
    [InlineData(true, null)]
    [InlineData(true, 0L)]
    public void Json_AfterReopeningCache_DistinguishesUnknownSourceSizeFromZero(bool native, long? sourceSize)
    {
        var root = new NwcNode { Id = 0, Name = "Model", Class = "Model" };
        var owner = new NwcNode { Id = 1, Name = "Triangle", Class = "Leaf" };
        root.Children.Add(owner);
        var mesh = new NwcMesh
        {
            Id = 1,
            Node = owner,
            Vertices = [Vector3d.Zero, new(1, 0, 0), new(0, 1, 0)],
            Indices = [0, 1, 2],
        };
        var document = NwcDocument.Create(
            fileInfo: new() { LengthUnit = NwcLengthUnit.Feet, SourceByteSize = sourceSize },
            meshes: [mesh], rootNode: root);

        using var cache = new MemoryStream();
        if (native)
            NwcWriter.WriteNative(document, cache);
        else
            document.Save(cache);
        cache.Position = 0;

        var reopened = NwcDocument.Open(cache);
        using var output = new MemoryStream();
        reopened.SaveJson(output);
        output.Position = 0;
        using var json = JsonDocument.Parse(output);
        var file = json.RootElement.GetProperty("file");
        Assert.Equal(sourceSize.HasValue, file.TryGetProperty("sourceByteSize", out var size));
        if (sourceSize.HasValue)
            Assert.Equal(sourceSize.Value, size.GetInt64());
        Assert.Equal(sourceSize, reopened.FileInfo.SourceByteSize);
    }

    [Fact]
    public void Json_AssemblyReportsUnitsPerModelAndOmitsUnknownMetadata()
    {
        var metric = NwcDocument.Create(fileInfo: new() { LengthUnit = NwcLengthUnit.Meters, SourceByteSize = 0 });
        var imperial = NwcDocument.Create(fileInfo: new() { LoaderPlugin = "LcNwcLoaderPlugin:lcldrevit" });
        var unknown = NwcDocument.Create(fileInfo: new());
        using var stream = new MemoryStream();
        NwcAssembly.Create("Mixed", metric, imperial, unknown).SaveJson(stream);
        using var json = JsonDocument.Parse(stream.ToArray());
        var models = json.RootElement.GetProperty("models");
        Assert.Equal("m", models[0].GetProperty("lengthUnit").GetString());
        Assert.Equal(0, models[0].GetProperty("sourceByteSize").GetInt64());
        Assert.Equal("ft", models[1].GetProperty("lengthUnit").GetString());
        Assert.Equal(0.3048, models[1].GetProperty("metresPerUnit").GetDouble());
        Assert.False(json.RootElement.TryGetProperty("lengthUnit", out _));
        Assert.False(models[2].TryGetProperty("lengthUnit", out _));
        Assert.False(models[2].TryGetProperty("metresPerUnit", out _));
        Assert.False(models[2].TryGetProperty("sourceByteSize", out _));
    }

    [Fact]
    public async Task Json_ExportsLocalizedKeysAndTypedOnlyValuesInBothPropertyLists()
    {
        var root = new NwcNode { Id = 1, Name = "Pipe", Class = "Model" };
        root.Properties.AddRange([
            new()
            {
                FirstInt = 1,
                Tag = 52,
                Class = "Dimensions",
                Name = "Longueur",
                TabInternalName = "DimensionsTab",
                InternalName = "Length",
                ValueType = 6,
                DoubleValue = 2.75,
            },
            new() { FirstInt = 2, Tag = 52, Class = "Item", Name = "Handle", ValueType = 15, IntValue = long.MaxValue },
            new() { FirstInt = 3, Tag = 52, Class = "Item", Name = "Date", ValueType = 5, IntValue = 0 },
            new() { FirstInt = 4, Tag = 52, Class = "Item", Name = "Label", ValueType = 4 },
            new() { FirstInt = 5, Tag = 52, Class = "Item", Name = "Code", ValueType = 2, IntValue = 42, Value = "0042" },
        ]);
        var doc = NwcDocument.Create(rootNode: root, propertyRecords: root.Properties);

        using var output = new MemoryStream();
        await doc.SaveJsonAsync(output);
        using var json = JsonDocument.Parse(output.ToArray());
        var tree = json.RootElement.GetProperty("sceneTree");
        AssertProperties(tree.GetProperty("properties"));
        AssertProperties(json.RootElement.GetProperty("records"));

        static void AssertProperties(JsonElement properties)
        {
            Assert.Equal("Longueur", properties[0].GetProperty("name").GetString());
            Assert.Equal("Length", properties[0].GetProperty("internalName").GetString());
            Assert.Equal("DimensionsTab", properties[0].GetProperty("tabInternalName").GetString());
            Assert.Equal(6, properties[0].GetProperty("valueType").GetInt32());
            Assert.Equal("2.75", properties[0].GetProperty("value").GetString());
            Assert.Equal("9223372036854775807", properties[1].GetProperty("value").GetString());
            Assert.False(properties[1].TryGetProperty("internalName", out _));
            Assert.False(properties[1].TryGetProperty("tabInternalName", out _));
            Assert.Equal("1970-01-01T00:00:00Z", properties[2].GetProperty("value").GetString());
            Assert.Equal(4, properties[3].GetProperty("valueType").GetInt32());
            Assert.False(properties[3].TryGetProperty("value", out _));
            Assert.Equal("0042", properties[4].GetProperty("value").GetString());
        }
    }

    [Fact]
    public void Json_WritesTransformScaleOnlyWhenNotOne()
    {
        var doc = new NwcDocumentBuilder()
            .AddTransform(new NwcTransform { Id = 1, Scale = -1.0 })
            .AddTransform(new NwcTransform { Id = 2 })
            .Build();

        using var json = JsonDocument.Parse(doc.ToJson());
        var transforms = json.RootElement.GetProperty("transforms");

        Assert.Equal(-1.0, transforms[0].GetProperty("scale").GetDouble());
        Assert.False(transforms[1].TryGetProperty("scale", out _));
    }

    [Fact]
    public async Task Json_PreservesGuidTextAndMatricesInBothTransformLocations()
    {
        var guid = Guid.Parse("ABCDEF01-2345-6789-ABCD-EF0123456789");
        var uniform = new NwcTransform { Id = 1, Scale = -2, Translation = new(10, 20, 30) };
        var affine = new NwcTransform
        {
            Id = 2,
            Matrix = [1, .25, 0, 0, 0, 2, double.NaN, 0, 0, 0, 3, 0, 100, 200, 300, 1],
        };
        var root = new NwcNode { Id = 1, Name = "Root", Class = "Root", ElementGuid = guid, Transform = uniform };
        root.Children.Add(new NwcNode { Id = 2, Name = "Affine", Class = "Leaf", Transform = affine, Parent = root });
        var doc = new NwcDocumentBuilder().SetRootNode(root)
            .AddGuid(guid).AddGuid(Guid.Empty)
            .AddTransform(uniform).AddTransform(affine)
            .AddSavedViewpoint(new NwcSavedViewpoint { Id = guid, Name = "Known", Camera = new() })
            .AddSavedViewpoint(new NwcSavedViewpoint { Id = null, Name = "Unknown", Camera = new() })
            .Build();
        using var output = new MemoryStream();
        var options = new NwcJsonExportOptions { Indented = false };
        await doc.SaveJsonAsync(output, options);
        Assert.Equal(doc.ToJson(options), System.Text.Encoding.UTF8.GetString(output.ToArray()));
        using var json = JsonDocument.Parse(output.ToArray());
        var document = json.RootElement;
        Assert.Equal("abcdef01-2345-6789-abcd-ef0123456789", document.GetProperty("guids")[0].GetString());
        Assert.Equal("00000000-0000-0000-0000-000000000000", document.GetProperty("guids")[1].GetString());
        var tree = document.GetProperty("sceneTree");
        Assert.Equal(document.GetProperty("guids")[0].GetString(), tree.GetProperty("guid").GetString());
        var child = tree.GetProperty("children")[0];
        Assert.False(child.TryGetProperty("guid", out _));
        Assert.Equal(document.GetProperty("guids")[0].GetString(), document.GetProperty("savedViewpoints")[0].GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, document.GetProperty("savedViewpoints")[1].GetProperty("id").ValueKind);

        var transforms = document.GetProperty("transforms");
        AssertMatrix(transforms[0], [-2, 0, 0, 0, 0, -2, 0, 0, 0, 0, -2, 0, 10, 20, 30, 1]);
        AssertMatrix(transforms[1], [1, .25, 0, 0, 0, 2, null, 0, 0, 0, 3, 0, 100, 200, 300, 1]);
        Assert.Equal(transforms[0].GetProperty("matrix").GetRawText(), tree.GetProperty("transform").GetProperty("matrix").GetRawText());
        Assert.Equal(transforms[1].GetProperty("matrix").GetRawText(), child.GetProperty("transform").GetProperty("matrix").GetRawText());

        static void AssertMatrix(JsonElement transform, double?[] expected) =>
            Assert.Equal(expected, transform.GetProperty("matrix").EnumerateArray()
                .Select(value => value.ValueKind == JsonValueKind.Null ? (double?)null : value.GetDouble()).ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Json_MeshSummariesLinkToOwningNodeWithoutChangingMeshIds(bool includeSceneTree)
    {
        var root = new NwcNode { Id = 0, Name = "Model", Class = "Root" };
        var parent = new NwcNode { Id = 1, Name = "Pipe", Class = "Item", Parent = root };
        var child = new NwcNode { Id = 2, Name = "Geometry", Class = "Fragment", Parent = parent };
        root.Children.Add(parent);
        parent.Children.Add(child);
        parent.Properties.Add(new NwcPropertyRecord
        {
            FirstInt = 1,
            Tag = 52,
            Name = "Line Number",
            Class = "Piping",
            ValueType = 4,
            Value = "P-101",
        });

        var first = new NwcMesh
        {
            Id = 10,
            Name = "Mesh_10",
            Node = child,
            Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
            Indices = [0, 1, 2],
        };
        var second = new NwcMesh
        {
            Id = 11,
            Name = "Mesh_11",
            Node = child,
            Vertices = [new(0, 0, 1), new(1, 0, 1), new(0, 1, 1)],
            Indices = [0, 1, 2],
        };
        var unlinked = new NwcMesh
        {
            Id = 12,
            Name = "Mesh_12",
            Vertices = [new(0, 0, 2), new(1, 0, 2), new(0, 1, 2)],
            Indices = [0, 1, 2],
        };
        child.Mesh = first;
        child.Meshes.AddRange([first, second]);
        var doc = new NwcDocumentBuilder()
            .SetRootNode(root)
            .AddMesh(first)
            .AddMesh(second)
            .AddMesh(unlinked)
            .Build();

        using var json = JsonDocument.Parse(doc.ToJson(new NwcJsonExportOptions
        {
            IncludeMeshes = true,
            IncludeSceneTree = includeSceneTree,
        }));
        var meshes = json.RootElement.GetProperty("meshes");
        Assert.Equal(3, meshes.GetArrayLength());
        Assert.All(meshes.EnumerateArray(), mesh => Assert.Equal(1, mesh.GetProperty("triangleCount").GetInt32()));
        Assert.All(meshes.EnumerateArray(), mesh => Assert.False(mesh.TryGetProperty("lineSegmentCount", out _)));
        Assert.Equal(10, meshes[0].GetProperty("id").GetInt32());
        Assert.Equal(11, meshes[1].GetProperty("id").GetInt32());
        Assert.Equal(12, meshes[2].GetProperty("id").GetInt32());
        Assert.Equal(2, meshes[0].GetProperty("nodeId").GetInt32());
        Assert.Equal(2, meshes[1].GetProperty("nodeId").GetInt32());
        Assert.False(meshes[2].TryGetProperty("nodeId", out _));

        Assert.Equal(includeSceneTree, json.RootElement.TryGetProperty("sceneTree", out var sceneTree));
        if (includeSceneTree)
        {
            var parentJson = sceneTree.GetProperty("children")[0];
            var childJson = parentJson.GetProperty("children")[0];
            Assert.Equal(childJson.GetProperty("id").GetInt32(), meshes[0].GetProperty("nodeId").GetInt32());
            Assert.Equal(childJson.GetProperty("id").GetInt32(), meshes[1].GetProperty("nodeId").GetInt32());
            Assert.False(childJson.TryGetProperty("properties", out _));
            var record = parentJson.GetProperty("properties")[0];
            Assert.Equal("Line Number", record.GetProperty("name").GetString());
            Assert.Equal("P-101", record.GetProperty("value").GetString());
        }
    }

    [Fact]
    public void Json_WithoutSceneTree_FlushesBeforeExportEnds()
    {
        var builder = new NwcDocumentBuilder();
        for (int i = 0; i < 2000; i++)
        {
            builder.AddTransform(new NwcTransform { Id = i });
        }

        var doc = builder.Build();
        using var counting = new CountingStream();

        doc.SaveJson(counting, new NwcJsonExportOptions { IncludeSceneTree = false });

        // Without incremental flushing the whole output arrives in one final write.
        Assert.True(counting.LargestWrite < counting.Length / 2, "The transforms section was buffered until the end of the export.");
        using var json = JsonDocument.Parse(counting.ToArray());
        Assert.Equal(2000, json.RootElement.GetProperty("transforms").GetArrayLength());
    }

    [Fact]
    public void SaveJson_CancelledDuringExport_StopsWritingBeforeTheEnd()
    {
        var builder = new NwcDocumentBuilder();
        for (int i = 0; i < 2000; i++)
        {
            builder.AddTransform(new NwcTransform { Id = i });
        }

        var doc = builder.Build();
        using var cancellation = new CancellationTokenSource();
        using var output = new CountingStream(cancellation.Cancel);

        Assert.Throws<OperationCanceledException>(() => doc.SaveJson(output, null, null, cancellation.Token));
        Assert.InRange(output.Length, 1, doc.ToJson().Length / 2);
    }

    [Fact]
    public async Task SaveJsonAsync_FileAndStream_WritesTheSameJson()
    {
        string path = Path.Combine(Path.GetTempPath(), $"nwcio-test-{Guid.NewGuid():N}.json");
        try
        {
            var doc = NwcDocument.Create();
            using var output = new MemoryStream();
            await doc.SaveJsonAsync(path);
            await doc.SaveJsonAsync(output);
            Assert.Equal(File.ReadAllBytes(path), output.ToArray());
            using var json = JsonDocument.Parse(output.ToArray());
            Assert.Equal(0, json.RootElement.GetProperty("meshCount").GetInt32());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Json_WriteFile_RemovesPartialFileOnFailure()
    {
        string path = Path.Combine(Path.GetTempPath(), $"nwcio-test-{Guid.NewGuid():N}.json");
        try
        {
            var doc = new NwcDocumentBuilder().Build();
            // Null options fail after the output file has been created.
            Assert.ThrowsAny<Exception>(() => NwcIO.Internal.Json.JsonExporter.WriteFile(doc, path, null!));
            Assert.False(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class CountingStream(Action? afterWrite = null) : MemoryStream
    {
        public int LargestWrite { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            LargestWrite = Math.Max(LargestWrite, count);
            base.Write(buffer, offset, count);
            afterWrite?.Invoke();
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            LargestWrite = Math.Max(LargestWrite, buffer.Length);
            base.Write(buffer);
            afterWrite?.Invoke();
        }
    }

    [Fact]
    public void Json_WritesNodeHyperlinks()
    {
        var node = new NwcNode
        {
            Id = 1,
            Name = "Wall_1",
            Class = "LcRevitData_Element",
        };
        var link = new NwcHyperlink
        {
            Name = "Detail Drawing",
            Url = "https://example.com/detail.dwg",
            Category = "Drawings",
        };
        link.AttachmentPoints.Add(new Vector3d(1.0, 2.0, 3.0));
        node.Hyperlinks.Add(link);

        var doc = new NwcDocumentBuilder()
            .SetRootNode(node)
            .Build();

        using var json = JsonDocument.Parse(doc.ToJson());
        var rootNode = json.RootElement.GetProperty("sceneTree");
        var hyperlinks = rootNode.GetProperty("hyperlinks");
        Assert.Equal(1, hyperlinks.GetArrayLength());

        var h0 = hyperlinks[0];
        Assert.Equal("Detail Drawing", h0.GetProperty("name").GetString());
        Assert.Equal("https://example.com/detail.dwg", h0.GetProperty("url").GetString());
        Assert.Equal("Drawings", h0.GetProperty("category").GetString());

        var pts = h0.GetProperty("attachmentPoints");
        Assert.Equal(1, pts.GetArrayLength());
        Assert.Equal(1.0, pts[0][0].GetDouble());
        Assert.Equal(2.0, pts[0][1].GetDouble());
        Assert.Equal(3.0, pts[0][2].GetDouble());
    }
}
