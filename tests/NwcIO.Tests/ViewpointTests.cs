using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using NwcIO.Internal.Container;
using NwcIO.Internal.Export;
using NwcIO.Internal.Json;
using NwcIO.Internal.Parsing;
using NwcIO.Model;
using NwcIO.Model.Sectioning;
using Xunit;

namespace NwcIO.Tests;

public class ViewpointTests
{
    [Theory]
    [InlineData(517, 0)]
    [InlineData(847, 144)]
    [InlineData(887, 152)]
    [InlineData(895, 160)]
    [InlineData(1919, 168)]
    public void ReadNativeSavedView_RestoresPlaneAndReviewAttributes(int version, int extensionBytes)
    {
        var fixture = new LcGraphWriter().Int(1).Int(0).Str("Cut").Int(0)
            .Int(0).Int(0).Int(0).Int(0).Int(0).Int(version).Int(1)
            .Double(10).Double(20).Double(30).Double(0).Double(0).Double(0).Double(1)
            .Double(1).Double(24).Double(1).Double(100);
        var section = new byte[extensionBytes + 736];
        void Int(int index, int value) => BinaryPrimitives.WriteInt32LittleEndian(section.AsSpan(extensionBytes + index), value);
        void Double(int index, double value) => BinaryPrimitives.WriteDoubleLittleEndian(section.AsSpan(extensionBytes + index), value);
        Int(104, 6);
        Int(108, 1);
        Int(112, 6);
        Double(136, 15);
        Double(160, -1);
        Int(652, 1);
        foreach (int word in Enumerable.Range(0, section.Length / 4))
        {
            fixture.Int(BinaryPrimitives.ReadInt32LittleEndian(section.AsSpan(word * 4)));
        }
        fixture.Int(0).Int(2);
        fixture.Int(100).Int(89).Str("LcOpShadOverridesElement").Int(1).Int(3).Int(1).Int(5);
        fixture.Int(101).Int(89).Str("LcOpShadFragMaterialElement").Int(1);
        fixture.Int(102).Int(55).Int(17).Int(103).Int(54);
        foreach (float component in new float[] { 0, 0, 0, 1, 0.5f, 0, 0, 0, 0, 0, 0, 0, 0, 0.25f })
        {
            fixture.Int(BitConverter.SingleToInt32Bits(component));
        }
        fixture.Int(1).Int(8).Int(0);

        var view = Assert.Single(ViewpointParser.ParseSavedViewsElement(fixture.ToArray()));
        Assert.True(view.HasSectionState);
        var plane = Assert.Single(view.SectionPlanes);
        Assert.True(plane.ContainsPoint(new Vector3d(10, 20, 14)));
        Assert.False(plane.ContainsPoint(new Vector3d(10, 20, 16)));
        Assert.Equal([3], view.HiddenNodeIds);
        Assert.Equal([5], view.RequiredNodeIds);
        Assert.Equal(new RgbaColor(1, 0.5f, 0, 0.75f), view.AppearanceOverrides![8]);
    }

    [Fact]
    public void ReadNativeSavedViews_OverlappingHiddenLists_KeepCamerasWithinOneStreamOfOverrides()
    {
        const int count = 50;
        // Every hidden list runs to the end of the stream, over all the views after its own.
        byte[] data = Build(new int[count]);
        data = Build([.. _listStarts.Select(start => (data.Length - 8 - start) / sizeof(int))]);

        var views = ViewpointParser.ParseSavedViewsElement(data);

        Assert.Equal(count, views.Count);
        Assert.Equal((data.Length - 8 - _listStarts[0]) / sizeof(int), views[0].HiddenNodeIds!.Count);
        Assert.True(views[^1].HasUnsupportedReviewOverrides);
        Assert.InRange(views.Sum(view => (long)(view.HiddenNodeIds?.Count ?? 0) * sizeof(int)), 1, 2L * data.Length);

        byte[] Build(int[] hiddenCounts)
        {
            _listStarts.Clear();
            var writer = new LcGraphWriter().Int(count);
            foreach (int hidden in hiddenCounts)
            {
                AppendViewWithOverride(writer, hidden);
                _listStarts.Add(writer.ToArray(padTo8: false).Length);
            }
            return writer.Int(0).Int(0).ToArray(padTo8: false); // no required nodes
        }
    }

    [Fact]
    public void ReadNativeSavedViews_SeparateHiddenLists_KeepEveryOverride()
    {
        const int count = 50;
        var writer = new LcGraphWriter().Int(count);
        for (int view = 0; view < count; view++)
        {
            AppendViewWithOverride(writer, hiddenCount: 1000);
            for (int id = 0; id < 1000; id++) writer.Int(id);
            writer.Int(0);
        }

        var views = ViewpointParser.ParseSavedViewsElement(writer.ToArray());

        Assert.Equal(count, views.Count);
        Assert.All(views, view =>
        {
            Assert.Equal(1000, view.HiddenNodeIds!.Count);
            Assert.False(view.HasUnsupportedReviewOverrides);
        });
    }

    [Fact]
    public void ReadNativeSavedViews_MalformedHiddenList_DoesNotAllocateItsDeclaredSize()
    {
        const int declared = 1 << 20;
        var writer = new LcGraphWriter().Int(1);
        AppendViewWithOverride(writer, declared);
        writer.Int(-1);
        byte[] data = [.. writer.ToArray(padTo8: false), .. new byte[declared * sizeof(int)]];
        ViewpointParser.ParseSavedViewsElement(data);

        long before = GC.GetAllocatedBytesForCurrentThread();
        var view = Assert.Single(ViewpointParser.ParseSavedViewsElement(data));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(view.HasUnsupportedReviewOverrides);
        Assert.InRange(allocated, 0, declared);
    }

    private readonly List<int> _listStarts = [];

    // A named view up to the count of its hidden nodes; every word is a valid node index.
    private static void AppendViewWithOverride(LcGraphWriter writer, int hiddenCount)
    {
        writer.Int(0).Str("View").Int(0).Int(0).Int(0).Int(0).Int(0).Int(0).Int(517).Int(1)
            .Double(10).Double(20).Double(30).Double(0).Double(0).Double(0).Double(1)
            .Double(1).Double(24).Double(1).Double(100);
        for (int word = 0; word < 736 / sizeof(int); word++) writer.Int(word * sizeof(int) == 104 ? 6 : 0);
        writer.Int(0).Int(1).Int(100).Int(89).Str("LcOpShadOverridesElement").Int(hiddenCount);
    }

    [Fact]
    public void DocumentVisibility_UpdatesExplicitNodesAndRejectsUnknownIdsWithoutChangingState()
    {
        var root = new NwcNode { Id = 0, Name = "Root", Class = "Model" };
        var layer = new NwcNode { Id = 1, Name = "Layer", Class = "Layer", Parent = root };
        root.Children.Add(layer);
        NativeViewReview.ApplyDocumentVisibility(new LcGraphWriter().Int(1).Int(1).Int(257).Int(0).ToArray(), root);
        Assert.True(layer.IsHidden);
        var invalid = new LcGraphWriter().Int(2).Int(1).Int(1).Int(2).Int(257).Int(0).ToArray();
        Assert.Throws<InvalidDataException>(() => NativeViewReview.ApplyDocumentVisibility(invalid, root));
        Assert.True(layer.IsHidden);
    }

    [Fact]
    public void Open_NamedSavedViews_PreservesDuplicateNamesAndAlignedCameraOptics()
    {
        var id = new Guid("d1bfe7cf-185f-44cf-a6e9-c4b7b7fbe829");
        var views = new LcGraphWriter().Int(2);
        AppendView(id, projection: 1, lens: 24.0);
        AppendView(Guid.Empty, projection: 0, lens: Math.PI / 3);
        byte[] file = SyntheticNwcFile.Build(FormatVectors.H1, null, [], [],
            extraStreams: [("LcOpSavedViewsElement", views.ToArray())]);
        var document = NwcDocument.Open(new MemoryStream(file));

        Assert.Collection(document.SavedViewpoints,
            orthographic =>
            {
                Assert.Equal("Обзор", orthographic.Name);
                Assert.Equal(id, orthographic.Id);
                Assert.Equal(new Vector3d(10, 20, 30), orthographic.Camera.Position);
                Assert.Equal(NwcCameraProjection.Orthographic, orthographic.Camera.Projection);
                double height = 2 * orthographic.Camera.FocalDistance * Math.Tan(orthographic.Camera.FieldOfView * Math.PI / 360);
                Assert.Equal(24.0, height, 10);
            },
            perspective =>
            {
                Assert.Equal("Обзор", perspective.Name);
                Assert.Null(perspective.Id);
                Assert.Equal(NwcCameraProjection.Perspective, perspective.Camera.Projection);
                Assert.Equal(60.0, perspective.Camera.FieldOfView, 10);
                Assert.Equal(1.0, perspective.Camera.NearDistance);
                Assert.Equal(10.0, perspective.Camera.FarDistance);
            });

        var withoutViews = NwcDocument.Open(new MemoryStream(file), new NwcReaderOptions { ReadSavedViewpoints = false });
        Assert.Empty(withoutViews.SavedViewpoints);
        Assert.DoesNotContain(withoutViews.Diagnostics, d => d.Code == "saved-views-unreadable");

        void AppendView(Guid sourceId, int projection, double lens)
        {
            views.Int(0).Str("Обзор").Int(0);
            byte[] bytes = sourceId.ToByteArray();
            for (int i = 0; i < bytes.Length; i += sizeof(int))
            {
                views.Int(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i)));
            }
            views.Int(0).Int(517).Int(projection);
            views.Double(10).Double(20).Double(30).Double(0).Double(0).Double(0).Double(1);
            views.Double(1.5).Double(lens).Double(1).Double(10);
        }
    }

    [Fact]
    public void Open_NamedSavedViews_UnreadableSectionKeepsCamerasAndNamesAffectedView()
    {
        var views = new LcGraphWriter().Int(2);
        AppendView(views, "First View", new Guid("d1bfe7cf-185f-44cf-a6e9-c4b7b7fbe829"), mode: 0);
        AppendView(views, "Second View", Guid.Empty, mode: 2, focal: 8);
        byte[] file = SyntheticNwcFile.Build(FormatVectors.H1, null, [], [],
            extraStreams: [("LcOpSavedViewsElement", views.ToArray())]);
        var document = NwcDocument.Open(new MemoryStream(file));

        Assert.Collection(document.SavedViewpoints,
            first =>
            {
                Assert.Equal("First View", first.Name);
                Assert.True(first.HasSectionState);
                Assert.Single(first.SectionPlanes);
                Assert.Null(first.SectionBox);
            },
            second =>
            {
                Assert.Equal("Second View", second.Name);
                Assert.Equal(new Vector3d(10, 20, 30), second.Camera.Position);
                Assert.Equal(8, second.Camera.FocalDistance);
                Assert.False(second.HasSectionState);
                Assert.Empty(second.SectionPlanes);
                Assert.Null(second.SectionBox);
            });

        var diagnostic = Assert.Single(document.Diagnostics);
        Assert.Equal(NwcDiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("saved-view-section-unreadable", diagnostic.Code);
        Assert.Contains("Second View", diagnostic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("First View", diagnostic.Message, StringComparison.Ordinal);

        static void AppendView(LcGraphWriter writer, string name, Guid id, int mode, double focal = 0)
        {
            writer.Int(0).Str(name).Int(0);
            byte[] guidBytes = id.ToByteArray();
            for (int i = 0; i < guidBytes.Length; i += sizeof(int))
            {
                writer.Int(BinaryPrimitives.ReadInt32LittleEndian(guidBytes.AsSpan(i)));
            }
            writer.Int(0).Int(focal == 0 ? 517 : 1919).Int(0);
            writer.Double(10).Double(20).Double(30).Double(0).Double(0).Double(0).Double(1);
            writer.Double(1.5).Double(Math.PI / 3).Double(1).Double(10);
            if (focal != 0)
            {
                for (int word = 0; word < 168 / sizeof(int); word++) writer.Int(0);
            }

            var section = new byte[736];
            void Int(int index, int value) => BinaryPrimitives.WriteInt32LittleEndian(section.AsSpan(index), value);
            void Double(int index, double value) => BinaryPrimitives.WriteDoubleLittleEndian(section.AsSpan(index), value);
            Double(0, focal);
            Int(104, 6);
            Int(108, 1);
            Int(112, 6);
            Double(136, 15);
            Double(160, -1);
            Int(648, mode);
            Int(652, 1);
            for (int word = 0; word < section.Length / sizeof(int); word++)
            {
                writer.Int(BinaryPrimitives.ReadInt32LittleEndian(section.AsSpan(word * sizeof(int))));
            }
            writer.Int(0).Int(0);
        }
    }

    [Fact]
    public void BcfExporter_WriteClashes_ValidatesAgainstBcf21Schemas()
    {
        var model = new NwcDocumentBuilder().SetFileInfo("Model.nwc").Build();
        var clash = new NwcClash(model, new NwcMesh { Id = 1, Vertices = [], Indices = [] },
            model, new NwcMesh { Id = 2, Vertices = [], Indices = [] },
            new BoundingBox3d(Vector3d.Zero, new Vector3d(1, 1, 1)));

        using var stream = new MemoryStream();
        BcfExporter.Write([clash], stream);
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        BcfSchemaAssert.ValidArchive(archive, 1);

        using var markup = archive.GetEntry($"{clash.Id:D}/markup.bcf")!.Open();
        var file = XDocument.Load(markup).Root!.Element("Header")!.Element("File")!;
        Assert.Null(file.Attribute("IfcProject"));
        Assert.Equal("true", file.Attribute("isExternal")?.Value);
    }

    [Fact]
    public void Camera_DirectionAndUp_AreOrthogonal()
    {
        var camera = new NwcCamera
        {
            Position = new Vector3d(10, 20, 30),
            Rotation = new Quaterniond(0, 0, 0, 1), // Identity
            FocalDistance = 15.0,
            FieldOfView = 60.0,
            AspectRatio = 1.6,
            Projection = NwcCameraProjection.Perspective,
        };

        // For identity quaternion:
        // Dir = (0, 0, -1)
        // Up = (0, 1, 0)
        Assert.Equal(new Vector3d(0, 0, -1), camera.Direction);
        Assert.Equal(new Vector3d(0, 1, 0), camera.Up);
        Assert.Equal(new Vector3d(10, 20, 15), camera.Target);

        double dot = Vector3d.Dot(camera.Direction, camera.Up);
        Assert.True(Math.Abs(dot) < 1e-6);
    }

    [Fact]
    public void SavedViewpoint_CreateDefault_GeneratesValidCameraFacingTarget()
    {
        var bounds = new BoundingBox3d(new Vector3d(0, 0, 0), new Vector3d(100, 50, 20));
        var vp = NwcSavedViewpoint.CreateDefault(bounds, "General View");

        Assert.Equal("General View", vp.Name);
        Assert.Equal(NwcCameraProjection.Perspective, vp.Camera.Projection);
        Assert.True(vp.Camera.FocalDistance > 0);
        Assert.True(vp.Camera.Rotation.IsNormalized());

        // Target should match the bounding box center
        var center = bounds.Center;
        Assert.InRange(vp.Camera.Target.X, center.X - 0.1, center.X + 0.1);
        Assert.InRange(vp.Camera.Target.Y, center.Y - 0.1, center.Y + 0.1);
        Assert.InRange(vp.Camera.Target.Z, center.Z - 0.1, center.Z + 0.1);

        // Direction and Up must be orthogonal
        double dot = Vector3d.Dot(vp.Camera.Direction, vp.Camera.Up);
        Assert.True(Math.Abs(dot) < 1e-4);
    }

    [Fact]
    public void SavedViewpoint_CreateTop_GeneratesTopDownView()
    {
        var bounds = new BoundingBox3d(new Vector3d(-10, -10, 0), new Vector3d(10, 10, 5));
        var vp = NwcSavedViewpoint.CreateTop(bounds, "Plan View");

        Assert.Equal("Plan View", vp.Name);
        Assert.Equal(NwcCameraProjection.Orthographic, vp.Camera.Projection);
        Assert.True(vp.Camera.Position.Z > bounds.Max.Z);

        // Direction should point downwards (towards -Z)
        Assert.True(vp.Camera.Direction.Z < -0.9);
    }

    [Theory]
    [InlineData(0, NwcCameraProjection.Perspective)]
    [InlineData(1, NwcCameraProjection.Orthographic)]
    public void ViewpointParser_DecodesSyntheticStream(int projection, NwcCameraProjection expectedProjection)
    {
        // Build synthetic stream buffer with viewpoint tag 517
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        // Write name length and string: "Overview Viewpoint"
        byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes("Overview Viewpoint");
        bw.Write(nameBytes.Length);
        bw.Write(nameBytes);

        // Align or pad to 4 bytes
        while (ms.Position % 4 != 0)
        {
            bw.Write((byte)0);
        }

        // Tag 517: 517, projection, 0
        bw.Write((int)517);
        bw.Write(projection);
        bw.Write((int)0);

        // Position: X=12.5, Y=34.5, Z=56.5
        bw.Write((double)12.5);
        bw.Write((double)34.5);
        bw.Write((double)56.5);

        // Quaternion: Identity (0, 0, 0, 1)
        bw.Write((double)0.0);
        bw.Write((double)0.0);
        bw.Write((double)0.0);
        bw.Write((double)1.0);

        // Aspect=1.777, FocalDistance=50.0, Height=10.0, Near=0.1
        bw.Write((double)1.777);
        bw.Write((double)50.0);
        bw.Write((double)10.0);
        bw.Write((double)0.1);

        byte[] streamData = ms.ToArray();
        var rawStream = new LcRawStream
        {
            Index = 1,
            FileOffset = 0,
            CompressedLength = streamData.Length,
            GapBefore = 0,
            SectionIndex = 0,
            Kind = NwcStreamKind.SavedViews,
            Data = streamData,
        };

        var viewpoints = ViewpointParser.Parse(rawStream);

        Assert.Single(viewpoints);
        var vp = viewpoints[0];
        Assert.Null(vp.Id);
        Assert.True(vp.IsCameraApproximated);
        Assert.Equal("Overview Viewpoint", vp.Name);
        Assert.Equal(12.5, vp.Camera.Position.X);
        Assert.Equal(34.5, vp.Camera.Position.Y);
        Assert.Equal(56.5, vp.Camera.Position.Z);
        Assert.Equal(50.0, vp.Camera.FocalDistance);
        Assert.Equal(60.0, vp.Camera.FieldOfView); // the +84 slot (10.0 here) is not a field of view in degrees
        Assert.InRange(vp.Camera.AspectRatio, 1.77, 1.78);
        Assert.Equal(expectedProjection, vp.Camera.Projection);
        Assert.Equal(new Vector3d(0, 0, -1), vp.Camera.Direction);
    }

    [Theory]
    [InlineData("Общий вид")]
    [InlineData("общий вид")]
    [InlineData("Navisworks коллизии")]
    [InlineData("План 1 этаж")]
    [InlineData("Разрез А-А")]
    [InlineData("УЗЕЛ 1")]
    [InlineData("ХВС")]
    [InlineData("ШУМ 1")]
    [InlineData("ДУ")]
    [InlineData("ВЕНТИЛЯЦИЯ")]
    [InlineData("шахты")]
    [InlineData("тур")]
    [InlineData("шум")]
    [InlineData("ЦЕХ")]
    [InlineData("Узел №1")]
    [InlineData("Вид 45°")]
    [InlineData("Plan A1")]
    public void ViewpointParser_DecodesLegacyCyrillicNamesInBothCodePages(string name)
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

        foreach (int codePage in new[] { 866, 1251 })
        {
            byte[] bytes = System.Text.Encoding.GetEncoding(codePage).GetBytes(name);
            Assert.Equal(name, ParseViewpoint(bytes).Name);
        }
    }

    private static NwcSavedViewpoint ParseViewpoint(byte[] nameBytes)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(nameBytes.Length);
        bw.Write(nameBytes);
        while (ms.Position % 4 != 0)
        {
            bw.Write((byte)0);
        }

        bw.Write(517);
        bw.Write(1);
        bw.Write(0);
        bw.Write(12.5);
        bw.Write(34.5);
        bw.Write(56.5);
        bw.Write(0.0);
        bw.Write(0.0);
        bw.Write(0.0);
        bw.Write(1.0);
        bw.Write(1.777);
        bw.Write(50.0);
        bw.Write(10.0);
        bw.Write(0.1);

        var data = ms.ToArray();
        if (data.Length < 120)
        {
            Array.Resize(ref data, 120);
        }

        var rawStream = new LcRawStream
        {
            Index = 1,
            FileOffset = 0,
            CompressedLength = data.Length,
            GapBefore = 0,
            SectionIndex = 0,
            Kind = NwcStreamKind.SavedViews,
            Data = data,
        };

        return Assert.Single(ViewpointParser.Parse(rawStream));
    }

    [Fact]
    public void GlbExport_WithSavedViewpoints_ExportsCamerasAndNodes()
    {
        var mesh = new NwcMesh
        {
            Id = 1,
            Name = "Cube",
            Vertices = [new Vector3d(0, 0, 0), new Vector3d(1, 0, 0), new Vector3d(0, 1, 0)],
            Indices = [0, 1, 2],
        };

        var vp1 = new NwcSavedViewpoint
        {
            Name = "Camera 1",
            Camera = new NwcCamera
            {
                Position = new Vector3d(5, 5, 5),
                Rotation = new Quaterniond(0, 0, 0, 1),
                FocalDistance = 10.0,
                FieldOfView = 45.0,
                AspectRatio = 1.6,
                Projection = NwcCameraProjection.Perspective,
            },
        };

        using var ms = new MemoryStream();
        GlbExporter.Write([mesh], [], ms, worldCoordinates: true, generatorName: "NwcIO Test", viewpoints: [vp1]);
        byte[] glb = ms.ToArray();

        // Extract JSON chunk from GLB
        uint jsonChunkLength = BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12));
        byte[] jsonBytes = glb.AsSpan(20, (int)jsonChunkLength).ToArray();
        string json = System.Text.Encoding.UTF8.GetString(jsonBytes).Trim();

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // Verify cameras array exists
        Assert.True(root.TryGetProperty("cameras", out var camerasEl));
        Assert.Equal(1, camerasEl.GetArrayLength());
        var camEl = camerasEl[0];
        Assert.Equal("perspective", camEl.GetProperty("type").GetString());
        Assert.True(camEl.GetProperty("perspective").GetProperty("yfov").GetDouble() > 0);

        // Verify nodes array contains camera node
        Assert.True(root.TryGetProperty("nodes", out var nodesEl));
        bool foundCameraNode = false;
        foreach (var node in nodesEl.EnumerateArray())
        {
            if (node.TryGetProperty("camera", out var camIdx) && camIdx.GetInt32() == 0)
            {
                foundCameraNode = true;
                Assert.Equal("Camera 1", node.GetProperty("name").GetString());
                Assert.True(node.TryGetProperty("translation", out var trans));
                Assert.Equal(3, trans.GetArrayLength());
                break;
            }
        }

        Assert.True(foundCameraNode, "GLB nodes must contain a node referencing the camera");
    }

    [Theory]
    [InlineData(NwcCameraProjection.Perspective)]
    [InlineData(NwcCameraProjection.Orthographic)]
    public void BcfExporter_WriteViewpoints_CreatesValidBcfZip(NwcCameraProjection projection)
    {
        var vp = new NwcSavedViewpoint
        {
            Name = "Section Perspective",
            Camera = new NwcCamera
            {
                Position = new Vector3d(20, -30, 15),
                Rotation = new Quaterniond(0, 0, 0, 1),
                FocalDistance = 25.0,
                FieldOfView = 60.0,
                AspectRatio = 1.77,
                Projection = projection,
            },
            Comments = ["Check clearance under floor beams"],
        };

        using var ms = new MemoryStream();
        BcfExporter.WriteViewpoints([vp], ms, "TestAssembly");

        ms.Position = 0;
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        BcfSchemaAssert.ValidArchive(zip, 1);

        // 1. bcf.version
        var versionEntry = zip.GetEntry("bcf.version");
        Assert.NotNull(versionEntry);
        using (var reader = new StreamReader(versionEntry.Open()))
        {
            string content = reader.ReadToEnd();
            Assert.Contains("2.1", content);
        }

        // 2. Locate topic folder
        var markupEntry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith("/markup.bcf", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(markupEntry);

        using (var stream = markupEntry.Open())
        {
            var doc = XDocument.Load(stream);
            Assert.Null(doc.Root!.Element("Header")!.Element("File")!.Attribute("IfcProject"));
            var topic = doc.Descendants("Topic").FirstOrDefault();
            Assert.NotNull(topic);
            Assert.Equal("Section Perspective", topic.Element("Title")?.Value);
            Assert.Equal("SavedViewpoint", topic.Attribute("TopicType")?.Value);
            Assert.Contains("clearance under floor beams", topic.Element("Description")?.Value);
        }

        // 3. Locate viewpoint.bcfv
        var viewpointEntry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith("/viewpoint.bcfv", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(viewpointEntry);

        using (var stream = viewpointEntry.Open())
        {
            var doc = XDocument.Load(stream);
            var perspective = doc.Descendants(projection == NwcCameraProjection.Perspective ? "PerspectiveCamera" : "OrthogonalCamera").FirstOrDefault();
            Assert.NotNull(perspective);
            var pos = perspective.Element("CameraViewPoint");
            Assert.NotNull(pos);
            Assert.Equal("20.0000", pos.Element("X")?.Value);
            Assert.Equal("-30.0000", pos.Element("Y")?.Value);
            Assert.Equal("15.0000", pos.Element("Z")?.Value);
        }
    }

    [Fact]   // guard: 0.11 also generates it
    public void SavedViewpoint_MadeInCode_KeepsAGeneratedId() =>
        Assert.NotNull(new NwcSavedViewpoint { Name = "V", Camera = new NwcCamera() }.Id);

    [Fact]
    public void SavedViewpoint_MadeInCode_IsNotApproximated() =>
        Assert.False(new NwcSavedViewpoint { Name = "V", Camera = new NwcCamera() }.IsCameraApproximated);

    [Fact]
    public void BcfExport_ViewpointWithoutId_UsesOneGuidPerTopic()
    {
        using var ms = new MemoryStream();
        NwcViewpointBcfExporter.Write(ms, [new NwcSavedViewpoint { Id = null, Name = "V", Camera = new NwcCamera() }]);
        ms.Position = 0;
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
        string folder = archive.Entries.Single(e => e.FullName.EndsWith("/markup.bcf", StringComparison.Ordinal)).FullName.Split('/')[0];
        XDocument Load(string name) { using var s = archive.GetEntry($"{folder}/{name}")!.Open(); return XDocument.Load(s); }
        var markup = Load("markup.bcf");
        Assert.True(Guid.TryParse(folder, out _));
        Assert.Equal(folder, markup.Descendants("Topic").Single().Attribute("Guid")!.Value);
        Assert.Equal(folder, markup.Descendants("Viewpoints").Single().Attribute("Guid")!.Value);
        Assert.Equal(folder, Load("viewpoint.bcfv").Root!.Attribute("Guid")!.Value);
    }

    [Fact]
    public void JsonExport_ViewpointWithoutId_WritesNull()
    {
        var doc = NwcDocument.Create(savedViewpoints: [new NwcSavedViewpoint { Id = null, Name = "V", Camera = new NwcCamera() }]);
        using var ms = new MemoryStream();
        JsonExporter.Write(doc, ms, new NwcJsonExportOptions());
        Assert.Contains("\"id\":null", System.Text.Encoding.UTF8.GetString(ms.ToArray()).Replace(" ", ""));
    }

    [Fact]
    public void XmlRoundTrip_ViewpointWithoutId_StaysWithoutId() =>
        Assert.Null(NwcXmlViewpointSerializer.Deserialize(NwcXmlViewpointSerializer.Serialize(
            [new NwcSavedViewpoint { Id = null, Name = "V", Camera = new NwcCamera() }])).Single().Id);
}
