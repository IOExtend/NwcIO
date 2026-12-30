using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using NwcIO.Model;
using NwcIO.Model.Clash;
using NwcIO.Model.Viewer;
using Xunit;

namespace NwcIO.Tests;

public sealed class HtmlViewerTests
{
    [Fact]
    public void Write_SplitSourceMesh_KeepsOneHierarchyEntryAndBoundsOverAllChunks()
    {
        var vertices = Enumerable.Range(0, 21846)
            .SelectMany(i => new[] { new Vector3d(i, 0, 0), new Vector3d(i, 1, 0), new Vector3d(i, 0, 1) }).ToArray();
        var node = new NwcNode { Id = 5, Name = "Node", Class = "Layer" };
        node.Properties.Add(new NwcPropertyRecord { FirstInt = 1, Tag = 1, Class = "General", Name = "Source", Value = "68" });
        var mesh = new NwcMesh
        {
            Id = 68,
            Name = "Split source",
            Node = node,
            Material = new NwcMaterial { Id = 1, Name = "Color", Color = new RgbaColor(0.25f, 0.5f, 0.75f) },
            Vertices = vertices,
            Indices = Enumerable.Range(0, vertices.Length).ToArray(),
        };

        // Exercise the public exporter, including a source with no precomputed bounds.
        var html = ExportMesh(mesh);
        using var payload = ReadPayload(html);
        var source = Assert.Single(payload.RootElement.GetProperty("meshes").EnumerateArray());
        Assert.Equal(68, source.GetProperty("id").GetInt32());
        Assert.Equal(5, source.GetProperty("nodeId").GetInt32());
        Assert.Equal("Split source", source.GetProperty("name").GetString());
        Assert.Equal("Layer", source.GetProperty("layer").GetString());
        Assert.Equal<double>([0.25 / 255.0, 0.5 / 255.0, 0.75 / 255.0, 1 / 255.0],
            source.GetProperty("color").EnumerateArray().Select(v => v.GetDouble()));
        Assert.Equal("68", source.GetProperty("properties").GetProperty("General").GetProperty("Source").GetString());
        var chunks = source.GetProperty("chunks").EnumerateArray().ToArray();
        Assert.Equal<int>([65535, 3], chunks.Select(c => DecodePositions(c).Length / 3));
        var reconstructed = new List<Vector3d>();
        foreach (var chunk in chunks)
        {
            var positions = DecodePositions(chunk);
            foreach (var index in DecodeIndices(chunk))
            {
                Assert.InRange(index, 0, positions.Length / 3 - 1);
                reconstructed.Add(DecodePosition(chunk, positions, index));
            }
        }
        Assert.Equal(vertices, reconstructed);
        var bounds = source.GetProperty("bounds");
        Assert.Equal<double>([0, 0, 0], bounds.GetProperty("min").EnumerateArray().Select(v => v.GetDouble()));
        Assert.Equal<double>([21845, 1, 1], bounds.GetProperty("max").EnumerateArray().Select(v => v.GetDouble()));
        Assert.Contains("modelData.meshes.forEach((m, idx) =>", html);
    }

    [Fact]
    public void Write_SplitSourceMesh_ScriptDrawsChunksAndFitsSourceBounds()
    {
        var html = ExportMesh(new NwcMesh { Id = 68, Vertices = [], Indices = [] }).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("const gpuMeshes = modelData.meshes.map((m, idx) =>", html);
        Assert.Contains("const chunks = m.chunks.map(chunk =>", html);
        Assert.Contains("raw: m, index: idx, bounds: m.bounds", html);
        Assert.Contains("for (const chunk of gm.chunks)", html);
        Assert.Contains("decodePositions(chunk.positions)", html);
        Assert.Contains("decodeIndices(chunk.indices, chunk.indexBits)", html);
        Assert.Contains("selectedMeshIndex = idx;", html);
        Assert.Contains("gm.index === selectedMeshIndex", html);
        Assert.Contains("const gm = gpuMeshes[selectedMeshIndex];\n        const b = gm.bounds;", html);
        Assert.Contains("clipBox.min = [...b.min]", html);
        Assert.Contains("clipBox.max = [...b.max]", html);
    }

    [Fact]
    public void Write_SelectionSetClick_MatchesMeshesByNodeIdBeforeMeshId()
    {
        var html = ExportMesh(new NwcMesh { Id = 68, Vertices = [], Indices = [] });
        Assert.Contains("const nid = gm.raw.nodeId !== undefined ? gm.raw.nodeId : gm.raw.id;\n                if (idSet.has(nid))", html.Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.DoesNotContain("|| idSet.has(gm.raw.id)", html);
    }

    [Theory]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(70000)]
    [InlineData(200000)]
    public void Write_LargeMesh_Uses16BitChunksPreservingTriangles(int count)
    {
        var vertices = Enumerable.Range(0, count).Select(i => new Vector3d(i, i % 7, i % 11)).ToArray();
        var indices = Enumerable.Range(0, vertices.Length - 2).SelectMany(i => new[] { i, i + 1, i + 2 }).ToArray();
        var mesh = new NwcMesh
        {
            Id = 68,
            Name = "Large mesh",
            Node = new NwcNode { Id = 5, Name = "Node", Class = "Layer" },
            Vertices = vertices,
            Indices = indices,
        };

        var html = ExportMesh(mesh);
        using var payload = ReadPayload(html);
        var source = Assert.Single(payload.RootElement.GetProperty("meshes").EnumerateArray());
        var chunks = source.GetProperty("chunks").EnumerateArray().ToArray();
        if (count > 65535)
        {
            Assert.True(chunks.Length > 1, "Large meshes must be split into 16-bit-safe chunks.");
        }
        else
        {
            Assert.Single(chunks);
        }
        Assert.Equal(68, source.GetProperty("id").GetInt32());
        Assert.Equal(5, source.GetProperty("nodeId").GetInt32());
        Assert.Equal("Large mesh", source.GetProperty("name").GetString());
        Assert.Equal("Layer", source.GetProperty("layer").GetString());
        var reconstructed = new List<Vector3d>();
        foreach (var chunk in chunks)
        {
            var positions = DecodePositions(chunk);
            var vertexCount = positions.Length / 3;
            Assert.InRange(vertexCount, 1, 65535);
            var triangles = DecodeIndices(chunk);
            Assert.Equal(0, triangles.Length % 3);
            foreach (var index in triangles)
            {
                Assert.InRange(index, 0, vertexCount - 1);
                reconstructed.Add(DecodePosition(chunk, positions, index));
            }
            Assert.False(chunk.TryGetProperty("lineIndices", out _));
        }

        Assert.Equal(indices.Select(i => vertices[i]), reconstructed);
        Assert.Equal(count, mesh.Vertices.Count);
        Assert.Equal(indices, mesh.Indices);
    }

    [Fact]
    public void Write_DisconnectedTriangles_BuildsWireframeEdgesInScript()
    {
        var mesh = new NwcMesh
        {
            Id = 68,
            Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0), new(10, 0, 0), new(11, 0, 0), new(10, 1, 0)],
            Indices = [0, 1, 2, 3, 4, 5],
        };

        var html = ExportMesh(mesh);
        using var payload = ReadPayload(html);
        var source = Assert.Single(payload.RootElement.GetProperty("meshes").EnumerateArray());
        var exported = Assert.Single(source.GetProperty("chunks").EnumerateArray());
        Assert.Equal(mesh.Indices, DecodeIndices(exported));
        Assert.False(exported.TryGetProperty("lineIndices", out _));
        Assert.Contains("const lineIndices = new LineArray(Math.floor(indices.length / 3) * 6)", html);
        Assert.Contains("i + 2 < indices.length; i += 3", html);
        Assert.Contains("const a = indices[i], b = indices[i + 1], c = indices[i + 2]", html);
        Assert.Contains("lineIndices.set([a, b, b, c, c, a], i * 2)", html);
        Assert.Contains("gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, lineIndices, gl.STATIC_DRAW)", html);
        Assert.Contains("lineCount: lineIndices.length", html);
        Assert.Contains("gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, wireframeMode ? chunk.lineIbo : chunk.ibo)", html);
        Assert.Contains("wireframeMode ? chunk.lineCount : chunk.count, indexType", html);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(-1, 2)]
    [InlineData(65536, 1)]
    [InlineData(65536, 2)]
    [InlineData(70000, 2)]
    public void Write_LargeMesh_SkipsInvalidAndIncompleteTriangles(int invalidIndex, int trailingCount)
    {
        var vertices = Enumerable.Range(0, 65536).Select(i => new Vector3d(i, i % 7, i % 11)).ToArray();
        int[] validIndices = [0, 1, 65535, 2, 3, 4];
        int[] trailingIndices = [9, 10];
        var indices = new[] { 5, invalidIndex, 6 }
            .Concat(validIndices.Take(3))
            .Concat(new[] { 7, 8, invalidIndex })
            .Concat(validIndices.Skip(3))
            .Concat(trailingIndices.Take(trailingCount)).ToArray();
        var mesh = new NwcMesh { Id = 68, Vertices = vertices, Indices = indices };

        using var payload = ReadPayload(ExportMesh(mesh));
        var source = Assert.Single(payload.RootElement.GetProperty("meshes").EnumerateArray());
        var chunk = Assert.Single(source.GetProperty("chunks").EnumerateArray());
        var positions = DecodePositions(chunk);
        var triangles = DecodeIndices(chunk);
        Assert.Equal(validIndices.Length * 3, positions.Length);
        Assert.Equal(validIndices.Length, triangles.Length);
        var reconstructed = triangles.Select(index =>
        {
            Assert.InRange(index, 0, positions.Length / 3 - 1);
            return DecodePosition(chunk, positions, index);
        });
        Assert.Equal(validIndices.Select(index => vertices[index]), reconstructed);
        Assert.False(chunk.TryGetProperty("lineIndices", out _));
        Assert.Equal(indices, mesh.Indices);
        Assert.Equal(65536, mesh.Vertices.Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Write_LargeMesh_SkipsIncompleteTrailingTriangle(int trailingCount)
    {
        var vertices = Enumerable.Range(0, 65536).Select(i => new Vector3d(i, 0, 0)).ToArray();
        int[] triangle = [0, 1, 65535];
        var mesh = new NwcMesh
        {
            Id = 68,
            Vertices = vertices,
            Indices = triangle.Concat(triangle.Take(trailingCount)).ToArray(),
        };

        using var payload = ReadPayload(ExportMesh(mesh));
        var source = Assert.Single(payload.RootElement.GetProperty("meshes").EnumerateArray());
        var chunk = Assert.Single(source.GetProperty("chunks").EnumerateArray());
        Assert.Equal(9, DecodePositions(chunk).Length);
        Assert.Equal(3, DecodeIndices(chunk).Length);
    }

    [Fact]
    public void Write_Truncation_SkipsOnlyMeshesOverBudgetAndReportsCounts()
    {
        var meshes = Enumerable.Range(0, 4)
            .Select(i => new NwcMesh
            {
                Id = i + 1,
                Name = $"Mesh {i + 1}",
                Vertices = Enumerable.Range(0, 2000).Select(v => new Vector3d(v, i, 0)).ToArray(),
                Indices = [0, 1, 2],
            })
            .ToArray();

        var options = new NwcHtmlViewerOptions { MaxMeshVertices = 5000 };
        using var writer = new StringWriter();
        var result = NwcHtmlViewerExporter.WriteWithResult(writer, meshes, [], [], BoundingBox3d.Empty, options);
        var html = writer.ToString();
        using var payload = ReadPayload(html);

        Assert.True(result.Truncated);
        Assert.Equal(4, result.TotalMeshes);
        Assert.Equal(2, result.ExportedMeshes);
        Assert.Equal(2, result.SkippedMeshes);
        Assert.Equal(8000, result.TotalVertices);
        Assert.Equal(4000, result.ExportedVertices);
        Assert.Equal(4000, result.SkippedVertices);

        Assert.True(payload.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal(4, payload.RootElement.GetProperty("totalMeshes").GetInt32());
        Assert.Equal(2, payload.RootElement.GetProperty("exportedMeshes").GetInt32());
        Assert.Equal(2, payload.RootElement.GetProperty("skippedMeshes").GetInt32());
        Assert.Equal(8000, payload.RootElement.GetProperty("totalVertices").GetInt64());
        Assert.Equal(4000, payload.RootElement.GetProperty("exportedVertices").GetInt64());
        Assert.Equal(4000, payload.RootElement.GetProperty("skippedVertices").GetInt64());
        Assert.Equal(2, payload.RootElement.GetProperty("meshes").GetArrayLength());

        Assert.Contains("id=\"hud-truncated\"", html);
        Assert.Contains("Showing ${exportedMeshCount} of ${totalMeshCount} meshes", html);
    }

    [Fact]
    public void Write_Truncation_LaterSmallMeshStillFitsAfterSkippedLargeMesh()
    {
        var meshes = new[]
        {
            new NwcMesh { Id = 1, Vertices = Enumerable.Range(0, 2000).Select(v => new Vector3d(v, 0, 0)).ToArray(), Indices = [0, 1, 2] },
            new NwcMesh { Id = 2, Vertices = Enumerable.Range(0, 5000).Select(v => new Vector3d(v, 1, 0)).ToArray(), Indices = [0, 1, 2] },
            new NwcMesh { Id = 3, Vertices = Enumerable.Range(0, 1000).Select(v => new Vector3d(v, 2, 0)).ToArray(), Indices = [0, 1, 2] },
        };

        var options = new NwcHtmlViewerOptions { MaxMeshVertices = 3000 };
        using var writer = new StringWriter();
        var result = NwcHtmlViewerExporter.WriteWithResult(writer, meshes, [], [], BoundingBox3d.Empty, options);
        using var payload = ReadPayload(writer.ToString());

        Assert.Equal(2, result.ExportedMeshes);
        Assert.Equal(1, result.SkippedMeshes);
        Assert.Equal(3000, result.ExportedVertices);
        Assert.Equal(5000, result.SkippedVertices);
        Assert.Equal<int>([1, 3], payload.RootElement.GetProperty("meshes").EnumerateArray().Select(m => m.GetProperty("id").GetInt32()));
    }

    [Fact]
    public void Write_Geometry_IsBase64Float32AndNotJsonNumberArrays()
    {
        var mesh = new NwcMesh
        {
            Id = 1,
            Vertices = [new(1000000, 2000000, 3000000), new(1000001, 2000000, 3000000), new(1000000, 2000001, 3000000)],
            Indices = [0, 1, 2],
        };

        using var writer = new StringWriter();
        var result = NwcHtmlViewerExporter.WriteWithResult(writer, [mesh], [], [], BoundingBox3d.Empty, new NwcHtmlViewerOptions());
        using var payload = ReadPayload(writer.ToString());
        var chunk = Assert.Single(Assert.Single(payload.RootElement.GetProperty("meshes").EnumerateArray())
            .GetProperty("chunks").EnumerateArray());

        Assert.Equal(JsonValueKind.String, chunk.GetProperty("positions").ValueKind);
        Assert.Equal(JsonValueKind.String, chunk.GetProperty("indices").ValueKind);
        Assert.Equal(16, chunk.GetProperty("indexBits").GetInt32());
        Assert.Equal(36, Convert.FromBase64String(chunk.GetProperty("positions").GetString()!).Length);
        Assert.Equal(6, Convert.FromBase64String(chunk.GetProperty("indices").GetString()!).Length);

        var positions = DecodePositions(chunk);
        Assert.Equal(3, positions.Length / 3);
        Assert.Equal(new Vector3d(1000000, 2000000, 3000000), DecodePosition(chunk, positions, 0));
        Assert.False(result.Truncated);
    }

    [Fact]
    public void Write_Geometry_StoresPositionsRelativeToChunkCentre()
    {
        // At this magnitude the Float32 grid is 8 units wide, so absolute Float32
        // positions could not hold the 0.5 steps below.
        const double x = 123456789.0123, y = 234567890.5, z = 345678901.25;
        var mesh = new NwcMesh
        {
            Id = 1,
            Vertices = [new(x, y, z), new(x + 0.5, y, z), new(x, y + 0.5, z)],
            Indices = [0, 1, 2],
        };

        using var payload = ReadPayload(ExportMesh(mesh));
        var chunk = Assert.Single(Assert.Single(payload.RootElement.GetProperty("meshes").EnumerateArray())
            .GetProperty("chunks").EnumerateArray());
        var offset = chunk.GetProperty("offset").EnumerateArray().Select(v => v.GetDouble()).ToArray();
        var positions = DecodePositions(chunk);

        Assert.Equal(x + 0.25, offset[0], 6);
        Assert.Equal(y + 0.25, offset[1], 6);
        Assert.Equal(z, offset[2], 6);
        Assert.All(positions, p => Assert.InRange(p, -0.25001f, 0.25001f));
        var expected = mesh.Vertices;
        for (var i = 0; i < 3; i++)
        {
            var decoded = DecodePosition(chunk, positions, i);
            Assert.Equal(expected[i].X, decoded.X, 6);
            Assert.Equal(expected[i].Y, decoded.Y, 6);
            Assert.Equal(expected[i].Z, decoded.Z, 6);
        }
    }

    [Fact]
    public void Write_SplitMeshBudget_CountsChunkVerticesAndNeverExceedsBudget()
    {
        // Sliding-window triangles share vertices across the chunk boundary, so the
        // 70,000 source vertices become 70,002 written vertices.
        var vertices = Enumerable.Range(0, 70000).Select(i => new Vector3d(i, 0, 0)).ToArray();
        var indices = Enumerable.Range(0, 69998).SelectMany(i => new[] { i, i + 1, i + 2 }).ToArray();
        var mesh = new NwcMesh { Id = 1, Vertices = vertices, Indices = indices };

        using var tight = new StringWriter();
        var skipped = NwcHtmlViewerExporter.WriteWithResult(
            tight, [mesh], [], [], BoundingBox3d.Empty, new NwcHtmlViewerOptions { MaxMeshVertices = 70000 });
        Assert.True(skipped.Truncated);
        Assert.Equal(0, skipped.ExportedVertices);
        Assert.Equal(70002, skipped.TotalVertices);
        Assert.Equal(70002, skipped.SkippedVertices);
        using (var payload = ReadPayload(tight.ToString()))
        {
            Assert.Equal(0, payload.RootElement.GetProperty("meshes").GetArrayLength());
        }

        using var roomy = new StringWriter();
        var exported = NwcHtmlViewerExporter.WriteWithResult(
            roomy, [mesh], [], [], BoundingBox3d.Empty, new NwcHtmlViewerOptions { MaxMeshVertices = 70002 });
        Assert.False(exported.Truncated);
        Assert.Equal(70002, exported.ExportedVertices);
        using var roomyPayload = ReadPayload(roomy.ToString());
        var writtenVertices = roomyPayload.RootElement.GetProperty("meshes")[0].GetProperty("chunks")
            .EnumerateArray().Sum(c => DecodePositions(c).Length / 3);
        Assert.Equal(70002, writtenVertices);
    }

    [Fact]
    public void Write_SmallMesh_DropsInvalidAndIncompleteTrianglesWithoutThrowing()
    {
        var mesh = new NwcMesh
        {
            Id = 1,
            Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
            Indices = [0, 1, 2, 0, 1, 3, -1, 0, 1, 0, 1, 70000, 2, 1],
        };

        using var payload = ReadPayload(ExportMesh(mesh));
        var chunk = Assert.Single(Assert.Single(payload.RootElement.GetProperty("meshes").EnumerateArray())
            .GetProperty("chunks").EnumerateArray());
        Assert.Equal<int>([0, 1, 2], DecodeIndices(chunk));
    }

    [Fact]
    public void Write_ExtremeCoordinates_DoNotOverflowChunkCentre()
    {
        var mesh = new NwcMesh
        {
            Id = 1,
            Vertices = [new(1.7e308, 0, 0), new(1.7e308, 1, 0), new(1.6e308, 0, 1)],
            Indices = [0, 1, 2],
        };

        using var payload = ReadPayload(ExportMesh(mesh));
        var chunk = Assert.Single(Assert.Single(payload.RootElement.GetProperty("meshes").EnumerateArray())
            .GetProperty("chunks").EnumerateArray());
        Assert.All(chunk.GetProperty("offset").EnumerateArray(), v => Assert.True(double.IsFinite(v.GetDouble())));
    }

    private static string ExportMesh(NwcMesh mesh)
    {
        using var writer = new StringWriter();
        NwcHtmlViewerExporter.Write(writer, [mesh], [], [], BoundingBox3d.Empty, new NwcHtmlViewerOptions());
        return writer.ToString();
    }

    private static JsonDocument ReadPayload(string html)
    {
        var start = html.IndexOf('>', html.IndexOf("id=\"nwc-data\"", StringComparison.Ordinal)) + 1;
        var end = html.IndexOf("</script>", start, StringComparison.Ordinal);
        return JsonDocument.Parse(html[start..end]);
    }

    private static float[] DecodePositions(JsonElement chunk)
    {
        var bytes = Convert.FromBase64String(chunk.GetProperty("positions").GetString()!);
        var result = new float[bytes.Length / sizeof(float)];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = BitConverter.ToSingle(bytes, i * sizeof(float));
        }
        return result;
    }

    private static int[] DecodeIndices(JsonElement chunk)
    {
        var bytes = Convert.FromBase64String(chunk.GetProperty("indices").GetString()!);
        var bits = chunk.GetProperty("indexBits").GetInt32();
        var result = new int[bytes.Length / (bits / 8)];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = bits == 32
                ? checked((int)BitConverter.ToUInt32(bytes, i * 4))
                : BitConverter.ToUInt16(bytes, i * 2);
        }
        return result;
    }

    private static Vector3d DecodePosition(JsonElement chunk, float[] positions, int index)
    {
        var offset = chunk.GetProperty("offset").EnumerateArray().Select(v => v.GetDouble()).ToArray();
        return new Vector3d(
            positions[index * 3] + offset[0],
            positions[index * 3 + 1] + offset[1],
            positions[index * 3 + 2] + offset[2]);
    }

    [Fact]
    public void ExportHtml_NamesKeyboardControls()
    {
        using var output = new StringWriter();
        NwcHtmlViewerExporter.Write(output, [], [], [], BoundingBox3d.Empty, new NwcHtmlViewerOptions());

        string html = output.ToString();
        Assert.Contains("<canvas id=\"glcanvas\" tabindex=\"0\" role=\"region\" aria-label=\"3D model view\" aria-describedby=\"camera-keys\"",
            html, StringComparison.Ordinal);
        Assert.Contains("id=\"camera-keys\"", html, StringComparison.Ordinal);
        Assert.Contains("<button type=\"button\" id=\"measure-clear\" aria-label=\"Clear measurement\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"tl-slider\" aria-label=\"TimeLiner position\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"tl-speed\" aria-label=\"TimeLiner playback speed\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void SaveHtmlViewer_Document_GeneratesSelfContainedHtmlViewer()
    {
        var node = new NwcNode
        {
            Id = 1,
            Name = "Wall 100mm",
            Class = "BasicWall",
        };
        node.Properties.Add(new NwcPropertyRecord
        {
            FirstInt = 1,
            Tag = 10,
            Name = "Volume",
            Class = "Dimensions",
            Value = "15.4 m3",
        });

        var mesh = new NwcMesh
        {
            Id = 100,
            Name = "WallGeometry",
            Vertices =
            [
                new(0, 0, 0), new(5, 0, 0), new(5, 0.2, 0), new(0, 0.2, 0),
                new(0, 0, 3), new(5, 0, 3), new(5, 0.2, 3), new(0, 0.2, 3),
            ],
            Indices = [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7],
            BoundingBox = new BoundingBox3d(new(0, 0, 0), new(5, 0.2, 3)),
            Material = new NwcMaterial { Id = 1, Name = "Concrete", Color = new RgbaColor(180, 180, 180) },
            Node = node,
        };

        var vp = new NwcSavedViewpoint
        {
            Name = "Overview Entrance",
            Camera = new NwcCamera
            {
                Position = new Vector3d(10, -10, 5),
                Rotation = Quaterniond.Identity,
                FocalDistance = 15.0,
                FieldOfView = 0.785,
                AspectRatio = 1.6,
                NearDistance = 0.1,
                FarDistance = 500.0,
                Projection = NwcCameraProjection.Perspective,
            },
        };

        var clashTest = new NwcClashTest("HardClashes");
        var group = new NwcClashGroup("Pipe Penetrations", NwcClashStatus.Active);
        group.AddClash(new NwcClashResult(
            name: "Clash #1",
            item1: new NwcClashObject { Name = "Wall", Path = "Root/Wall" },
            item2: new NwcClashObject { Name = "Pipe", Path = "Root/Pipe" },
            clashPoint: new Vector3d(2.5, 0.1, 1.5),
            distance: -0.05,
            status: NwcClashStatus.Active
        ));
        clashTest.Groups.Add(group);

        var doc = new NwcDocumentBuilder()
            .SetFileInfo("Model.rvt")
            .AddMesh(mesh)
            .AddSavedViewpoint(vp)
            .AddClashTest(clashTest)
            .Build();

        string tempPath = Path.Combine(Path.GetTempPath(), $"viewer_test_{Guid.NewGuid():N}.html");
        try
        {
            doc.SaveHtmlViewer(tempPath, new NwcHtmlViewerOptions
            {
                Title = "Test Building Viewer",
                IncludeProperties = true,
                IncludeViewpoints = true,
                IncludeClashes = true,
            });

            Assert.True(File.Exists(tempPath));
            var fileInfo = new FileInfo(tempPath);
            Assert.True(fileInfo.Length > 2000, "Generated HTML viewer file should be a complete web application.");

            string html = File.ReadAllText(tempPath);
            Assert.Contains("<!DOCTYPE html>", html, StringComparison.Ordinal);
            Assert.Contains("<title>Test Building Viewer</title>", html, StringComparison.Ordinal);
            Assert.Contains("<canvas id=\"glcanvas\" tabindex=\"0\"", html, StringComparison.Ordinal);
            Assert.Contains("id=\"nwc-data\"", html, StringComparison.Ordinal);
            Assert.Contains("Overview Entrance", html, StringComparison.Ordinal);
            Assert.Contains("Pipe Penetrations", html, StringComparison.Ordinal);
            Assert.Contains("BasicWall", html, StringComparison.Ordinal);
            Assert.Contains("15.4 m3", html, StringComparison.Ordinal);
            Assert.Contains("gl.createShader", html, StringComparison.Ordinal);
            Assert.Contains("btn-toggle-sec", html, StringComparison.Ordinal);
            Assert.Contains("tab-clashes", html, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void SaveHtmlViewer_Assembly_GeneratesUnifiedFederatedViewer()
    {
        var meshA = new NwcMesh
        {
            Id = 1,
            Name = "BuildingA_Slab",
            Vertices = [new(0, 0, 0), new(10, 0, 0), new(0, 10, 0)],
            Indices = [0, 1, 2],
            BoundingBox = new BoundingBox3d(new(0, 0, 0), new(10, 10, 0)),
        };

        var meshB = new NwcMesh
        {
            Id = 2,
            Name = "BuildingB_Roof",
            Vertices = [new(20, 0, 5), new(30, 0, 5), new(20, 10, 5)],
            Indices = [0, 1, 2],
            BoundingBox = new BoundingBox3d(new(20, 0, 5), new(30, 10, 5)),
        };

        var docA = new NwcDocumentBuilder().SetFileInfo("BuildingA.rvt").AddMesh(meshA).Build();
        var docB = new NwcDocumentBuilder().SetFileInfo("BuildingB.rvt").AddMesh(meshB).Build();

        var assembly = NwcAssembly.Create("FederatedHospital", docA, docB);

        string tempPath = Path.Combine(Path.GetTempPath(), $"assembly_viewer_{Guid.NewGuid():N}.html");
        try
        {
            assembly.SaveHtmlViewer(tempPath, new NwcHtmlViewerOptions
            {
                Title = "Federated Hospital Complex",
            });

            Assert.True(File.Exists(tempPath));
            string html = File.ReadAllText(tempPath);
            Assert.Contains("Federated Hospital Complex", html, StringComparison.Ordinal);
            Assert.Contains("BuildingA_Slab", html, StringComparison.Ordinal);
            Assert.Contains("BuildingB_Roof", html, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Cli_HtmlViewerExport_Succeeds(bool federation, bool primaryJson)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nwc_cli_viewer_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string nwcPath = Path.Combine(tempDir, "input.nwc");
            string viewerPath = Path.Combine(tempDir, "viewer.html");
            string jsonPath = Path.Combine(tempDir, "output.json");

            var mesh = new NwcMesh
            {
                Id = 1,
                Name = "Box",
                Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
                Indices = [0, 1, 2],
                BoundingBox = new BoundingBox3d(new(0, 0, 0), new(1, 1, 0)),
            };
            var doc = NwcDocument.Create(meshes: [mesh]);
            doc.Save(nwcPath);
            byte[] original = File.ReadAllBytes(nwcPath);

            List<string> args = [nwcPath];
            if (federation)
            {
                string secondPath = Path.Combine(tempDir, "second.nwc");
                File.Copy(nwcPath, secondPath);
                args = ["-i", nwcPath, "-i", secondPath];
            }
            if (primaryJson)
            {
                args.Add(jsonPath);
            }
            args.AddRange(["--html-viewer", viewerPath]);
            int exitCode = NwcIO.Cli.Program.Main([.. args]);

            Assert.Equal(0, exitCode);
            Assert.Equal(original, File.ReadAllBytes(nwcPath));
            Assert.Equal(federation || primaryJson ? 3 : 2, Directory.GetFiles(tempDir).Length);
            Assert.Equal(primaryJson, File.Exists(jsonPath));
            string html = File.ReadAllText(viewerPath);
            Assert.Contains("<!DOCTYPE html>", html, StringComparison.Ordinal);
            Assert.Contains("<canvas id=\"ioviewer-canvas\"", html, StringComparison.Ordinal);
            Assert.Contains("Copyright © 2010-2026 three.js authors", html, StringComparison.Ordinal);
            Assert.Contains("Permission is hereby granted, free of charge", html, StringComparison.Ordinal);
            Assert.Contains("AUTHORS OR COPYRIGHT HOLDERS BE LIABLE", html, StringComparison.Ordinal);
            using var payload = ReadPackedMetadata(html);
            Assert.Equal(federation ? 2 : 1, payload.RootElement.GetProperty("instances").GetProperty("count").GetInt32());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void Cli_HtmlViewerExport_RejectsVerbatimAliasOfInput()
    {
        if (!OperatingSystem.IsWindows()) return;
        string directory = Directory.CreateTempSubdirectory("nwcio-viewer-alias-").FullName;
        try
        {
            string input = Path.Combine(directory, "input.nwc");
            NwcDocument.Create(meshes: [ViewerTriangle()]).Save(input);
            byte[] original = File.ReadAllBytes(input);

            int exitCode = NwcIO.Cli.Program.Main([input, "--html-viewer", @"\\?\" + input]);

            Assert.Equal(1, exitCode);
            Assert.Equal(original, File.ReadAllBytes(input));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Cli_HtmlViewerExport_LengthUnitDoesNotChangePrimaryJson()
    {
        string directory = Directory.CreateTempSubdirectory("nwcio-viewer-units-").FullName;
        try
        {
            string input = Path.Combine(directory, "input.nwc");
            string control = Path.Combine(directory, "control.json");
            string output = Path.Combine(directory, "output.json");
            string viewer = Path.Combine(directory, "viewer.html");
            NwcDocument.Create(meshes: [ViewerTriangle()], fileInfo: new NwcFileInfo { LoaderPlugin = "Synthetic" }).Save(input);
            Assert.Equal(NwcLengthUnit.Unknown, NwcDocument.Open(input).LengthUnit);

            Assert.Equal(0, NwcIO.Cli.Program.Main([input, control, "--scene-length-unit", "m"]));
            Assert.Equal(0, NwcIO.Cli.Program.Main([input, output, "--scene-length-unit", "m", "--html-viewer", viewer]));

            Assert.DoesNotContain("\"lengthUnit\"", File.ReadAllText(control), StringComparison.Ordinal);
            Assert.DoesNotContain("\"lengthUnit\"", File.ReadAllText(output), StringComparison.Ordinal);
            using var payload = ReadPackedMetadata(File.ReadAllText(viewer));
            Assert.Equal(1, payload.RootElement.GetProperty("instances").GetProperty("count").GetInt32());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static NwcMesh ViewerTriangle() => new()
    {
        Id = 1,
        Name = "Triangle",
        Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
        Indices = [0, 1, 2],
        BoundingBox = new BoundingBox3d(new(0, 0, 0), new(1, 1, 0)),
    };

    [Fact]
    public void PackedHtmlViewer_PreservesPlacementsAboveLegacyVertexBudget()
    {
        string path = Path.Combine(Path.GetTempPath(), $"nwcio-packed-{Guid.NewGuid():N}.html");
        var scene = new IOScene.SceneDocument();
        var vertices = Enumerable.Range(0, 1024).Select(i => new IOScene.Vector3d(i % 32, i / 32, 0)).ToArray();
        var element = scene.AddMesh("Shared mesh", vertices, [0, 1, 32]);
        int geometry = scene.Instances[0].GeometryId;
        for (int i = 1; i < 512; i++)
        {
            scene.Instances.Add(new IOScene.SceneInstance { ElementId = element.Id, GeometryId = geometry });
        }

        try
        {
            NwcIO.Cli.PackedHtmlViewer.Save(path, scene, automaticDetail: false);
            using var payload = ReadPackedMetadata(File.ReadAllText(path));
            var metadata = payload.RootElement;
            Assert.Equal(JsonValueKind.Null, metadata.GetProperty("truncated").ValueKind);
            Assert.Equal(512, metadata.GetProperty("instances").GetProperty("count").GetInt32());
            Assert.Single(metadata.GetProperty("geometries").EnumerateArray());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void PackedHtmlViewer_EmbedsAuthoredViewOptics()
    {
        string path = Path.Combine(Path.GetTempPath(), $"nwcio-view-optics-{Guid.NewGuid():N}.html");
        var scene = new IOScene.SceneDocument();
        scene.AddMesh("Triangle", [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], [0, 1, 2]);
        scene.Viewpoints.Add(new IOScene.SceneViewpoint
        {
            Name = "Plan",
            Camera = new IOScene.SceneCamera
            {
                Position = new(0, 0, 24),
                Target = new(0, 0, 0),
                Up = new(0, 1, 0),
                Projection = IOScene.SceneProjection.Orthographic,
                FieldOfView = 2 * Math.Atan(0.5),
            },
        });

        try
        {
            NwcIO.Cli.PackedHtmlViewer.Save(path, scene, automaticDetail: false);
            using var optics = ReadPackedMetadata(File.ReadAllText(path), "view-optics");
            var camera = Assert.Single(optics.RootElement.EnumerateArray());
            Assert.Equal(24.0, camera.GetProperty("orthographicHeight").GetDouble(), 10);
            Assert.Equal([0, 1, 0], camera.GetProperty("up").EnumerateArray().Select(v => v.GetInt32()));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void PackedHtmlViewer_WritesReviewStateWithViewAndInitialVisibility()
    {
        string path = Path.Combine(Path.GetTempPath(), $"nwcio-view-review-{Guid.NewGuid():N}.html");
        var scene = new IOScene.SceneDocument();
        scene.AddMesh("Triangle", [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], [0, 1, 2]);
        var id = scene.Elements[0].Id;
        var view = new IOScene.SceneViewpoint
        {
            Name = "Cut",
            Camera = new IOScene.SceneCamera { Position = new(0, 0, 20), Target = new(0, 0, 0), Up = new(0, 1, 0) },
        };
        scene.Viewpoints.Add(view);
        var saved = new NwcSavedViewpoint
        {
            Name = view.Name,
            Camera = new NwcCamera(),
            HasSectionState = true,
            SectionPlanes = [Model.Sectioning.NwcSectionPlane.CreateTop(10)],
        };
        var result = new NwcIO.Scene.NwcSceneResult
        {
            Document = scene,
            InitiallyHiddenElementIds = [id],
            ViewpointReviews = new Dictionary<IOScene.SceneViewpoint, NwcIO.Scene.NwcSceneViewpointReview>
            {
                [view] = new(saved, 0.3048, [], new Dictionary<long, RgbaColor> { [id] = new(1, 0, 0, 0.25f) }),
            },
        };
        try
        {
            NwcIO.Cli.PackedHtmlViewer.Save(path, scene, automaticDetail: false, result);
            string html = File.ReadAllText(path);
            using var optics = ReadPackedMetadata(html, "view-optics");
            var state = Assert.Single(optics.RootElement.EnumerateArray());
            var plane = Assert.Single(state.GetProperty("sections").GetProperty("planes").EnumerateArray());
            Assert.Equal(-3.048, plane.GetProperty("offset").GetDouble(), 8);
            Assert.True(plane.GetProperty("flipped").GetBoolean());
            Assert.Empty(state.GetProperty("hiddenIds").EnumerateArray());
            var appearance = Assert.Single(state.GetProperty("appearance").EnumerateArray());
            Assert.Equal(id, appearance[0].GetInt64());
            Assert.Equal(0xff0000, appearance[1].GetInt32());
            Assert.Equal(0.25, appearance[2].GetDouble());
            using var initial = ReadPackedMetadata(html, "initial-hidden");
            Assert.Equal(id, Assert.Single(initial.RootElement.EnumerateArray()).GetInt64());
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static JsonDocument ReadPackedMetadata(string html, string block = "meta")
    {
        const string alphabet = "!#$%()*+,-./0123456789:;=?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_abcdefghijklmnopqrstuvwxyz{|";
        var packets = Regex.Matches(html, $"data-nwcio=\"{Regex.Escape(block)}\" data-bytes=\"([0-9]+)\">([^<]+)</script>", RegexOptions.CultureInvariant);
        Assert.NotEmpty(packets);
        using var compressed = new MemoryStream();
        foreach (Match packet in packets)
        {
            string text = packet.Groups[2].Value;
            byte[] bytes = new byte[text.Length / 5 * 4];
            for (int i = 0; i < text.Length; i += 5)
            {
                uint value = 0;
                for (int j = 0; j < 5; j++) value = value * 85 + (uint)alphabet.IndexOf(text[i + j]);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i / 5 * 4, 4), value);
            }
            compressed.Write(bytes, 0, int.Parse(packet.Groups[1].Value, CultureInfo.InvariantCulture));
        }
        compressed.Position = 0;
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        return JsonDocument.Parse(gzip);
    }

    [Fact]
    public void SaveHtmlViewer_DoesNotMutateCallerOptionsAcrossExports()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nwcio-html-opts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            static NwcDocument BuildDoc(string fileInfo, string taskName, string setName)
            {
                var start = new DateTimeOffset(2026, 1, 5, 8, 0, 0, TimeSpan.Zero);
                return new NwcDocumentBuilder().SetFileInfo(fileInfo)
                    .AddMesh(new NwcMesh
                    {
                        Id = 1,
                        Name = "m",
                        Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
                        Indices = [0, 1, 2],
                        BoundingBox = new BoundingBox3d(new(0, 0, 0), new(1, 1, 0)),
                    })
                    .SetTimeLiner(new Model.TimeLiner.NwcTimeLinerSchedule(
                        "Schedule", [new Model.TimeLiner.NwcTimeLinerTask("1", taskName, start, start.AddDays(2))]))
                    .AddSelectionSet(new Model.Sets.NwcSelectionSet(setName, [1]))
                    .Build();
            }

            var a = BuildDoc("A.rvt", "TaskOfA", "SetOfA");
            var b = BuildDoc("B.rvt", "TaskOfB", "SetOfB");

            var opts = new NwcHtmlViewerOptions { Title = "batch" };
            string htmlA = Path.Combine(tempDir, "a.html");
            string htmlB = Path.Combine(tempDir, "b.html");
            a.SaveHtmlViewer(htmlA, opts);
            b.SaveHtmlViewer(htmlB, opts);

            // The caller's options instance must stay untouched after both saves.
            Assert.Null(opts.TimeLiner);
            Assert.Null(opts.SelectionSets);
            Assert.Null(opts.GridSystem);
            Assert.Equal("batch", opts.Title);

            string contentB = File.ReadAllText(htmlB);
            Assert.Contains("SetOfB", contentB);
            Assert.DoesNotContain("SetOfA", contentB);
            Assert.Contains("TaskOfB", contentB);
            Assert.DoesNotContain("TaskOfA", contentB);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public void Write_HostileModelStrings_AreNotAssignedToInnerHtmlInPropertiesPane()
    {
        const string hostile = "<img src=x onerror=alert(1)>";

        var node = new NwcNode { Id = 1, Name = "n", Class = hostile };
        node.Properties.Add(new NwcPropertyRecord
        {
            FirstInt = 1,
            Tag = 1,
            Class = hostile,
            Name = hostile,
            Value = hostile,
        });

        var mesh = new NwcMesh
        {
            Id = 1,
            Name = hostile,
            Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
            Indices = [0, 1, 2],
            BoundingBox = new BoundingBox3d(new(0, 0, 0), new(1, 1, 0)),
            Node = node,
        };

        var sw = new StringWriter();
        NwcHtmlViewerExporter.Write(
            sw, [mesh], [], [], new BoundingBox3d(new(0, 0, 0), new(1, 1, 0)), new NwcHtmlViewerOptions());
        string html = sw.ToString();

        // The properties pane must be built with textContent, never innerHTML.
        int fnStart = html.IndexOf("function showProperties", StringComparison.Ordinal);
        Assert.True(fnStart >= 0, "showProperties is missing from the viewer script");
        int fnEnd = html.IndexOf("\n  }", fnStart, StringComparison.Ordinal);
        string body = fnEnd > fnStart ? html[fnStart..fnEnd] : html[fnStart..];

        Assert.DoesNotContain("innerHTML", body);
        Assert.Contains("pane.replaceChildren()", body);
        Assert.Contains("title.textContent", body);
        Assert.Contains("nameCell.textContent", body);
        Assert.Contains("valCell.textContent", body);

        // The hostile strings survive as data in the JSON payload (JSON-escaped markup).
        Assert.Contains("\\u003Cimg src=x onerror=alert(1)\\u003E", html);
    }
}
