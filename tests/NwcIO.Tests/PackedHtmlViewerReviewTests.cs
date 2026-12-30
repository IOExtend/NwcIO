using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using IOScene;
using NwcIO.Model;
using NwcIO.Scene;
using Xunit;

namespace NwcIO.Tests;

public sealed class PackedHtmlViewerReviewTests
{
    [Fact]
    public void PackedHtmlViewer_AppliesInitialHiddenBeforeInitialFitAndHome()
    {
        string path = TemporaryHtml();
        try
        {
            var scene = new SceneDocument();
            scene.AddMesh("Visible", [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], [0, 1, 2]);
            var outlier = scene.AddMesh("Outlier", [new(1000, 0, 0), new(1001, 0, 0), new(1000, 1, 0)], [0, 1, 2]);
            var result = new NwcSceneResult
            {
                Document = scene,
                InitiallyHiddenElementIds = [outlier.Id],
            };

            NwcIO.Cli.PackedHtmlViewer.Save(path, scene, automaticDetail: false, result);
            string html = File.ReadAllText(path);

            int apply = html.IndexOf("window.nwcioViewerData?.applyInitialVisibility?.(f)", StringComparison.Ordinal);
            int fit = html.IndexOf("te.fitBox(v(),!1);let Ke=Am(", StringComparison.Ordinal);
            int home = html.IndexOf("pe=new _l(", StringComparison.Ordinal);
            Assert.True(apply >= 0, "The viewer must apply initial visibility during startup.");
            Assert.True(fit > apply, "Initial visibility must be applied before the initial camera fit.");
            Assert.True(home > fit, "The home view must be captured after the initial fit.");
            Assert.Contains("window.nwcioViewerData = { meta, properties, applyAppearance, applyHidden, applyInitialVisibility }", html, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void PackedHtmlViewer_ExplicitlyEmptyHiddenList_EmbedsSourceModel()
    {
        string path = TemporaryHtml();
        try
        {
            var scene = TwoModelScene();
            var viewpoint = new SceneViewpoint
            {
                Name = "Empty hidden",
                Camera = new SceneCamera { Position = new(0, 0, 20), Target = new(0, 0, 0), Up = new(0, 1, 0) },
            };
            scene.Viewpoints.Add(viewpoint);
            var saved = new NwcSavedViewpoint
            {
                Name = viewpoint.Name,
                Camera = new NwcCamera(),
                HiddenNodeIds = [],
            };
            var result = new NwcSceneResult
            {
                Document = scene,
                ViewpointReviews = new Dictionary<SceneViewpoint, NwcSceneViewpointReview>
                {
                    [viewpoint] = new(saved, 1, [], null) { SourceModelId = 1 },
                },
            };

            NwcIO.Cli.PackedHtmlViewer.Save(path, scene, automaticDetail: false, result);
            string html = File.ReadAllText(path);
            using var optics = ReadPackedMetadata(html, "view-optics");
            var state = Assert.Single(optics.RootElement.EnumerateArray());
            Assert.Empty(state.GetProperty("hiddenIds").EnumerateArray());
            Assert.Equal(1, state.GetProperty("hiddenModelId").GetInt64());
            Assert.Contains("if(E.nwcHidden!=null)window.nwcioViewerData.applyHidden(n,E.nwcHidden)", html, StringComparison.Ordinal);
            Assert.Contains("applyHidden(scene", html, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void PackedHtmlViewer_SavedCameraClip_DrivesActiveProjection()
    {
        string path = TemporaryHtml();
        try
        {
            var scene = new SceneDocument();
            scene.AddMesh("Near", [new(0, 0, 5), new(1, 0, 5), new(0, 1, 5)], [0, 1, 2]);
            scene.AddMesh("Far", [new(0, 0, 200), new(1, 0, 200), new(0, 1, 200)], [0, 1, 2]);
            scene.Viewpoints.Add(new SceneViewpoint
            {
                Name = "Clipped",
                Camera = new SceneCamera
                {
                    Position = new(0, 0, 0),
                    Target = new(0, 0, 1),
                    Up = new(0, 1, 0),
                    NearDistance = 25,
                    FarDistance = 150,
                },
            });

            NwcIO.Cli.PackedHtmlViewer.Save(path, scene, automaticDetail: false);
            string html = File.ReadAllText(path);
            using var optics = ReadPackedMetadata(html, "view-optics");
            var camera = Assert.Single(optics.RootElement.EnumerateArray());
            Assert.Equal(25, camera.GetProperty("near").GetDouble());
            Assert.Equal(150, camera.GetProperty("far").GetDouble());
            Assert.Contains("near:ns,far:fs", html, StringComparison.Ordinal);
            Assert.Contains("if(this.nwcClip)e.near=this.nwcClip.near,e.far=this.nwcClip.far;else if(s)", html, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SceneReader_SavedViewportReview_IncludesLinkedModelsButNotNextDocument()
    {
        var root = new NwcNode { Id = 0, Name = "Root", Class = "Model" };
        root.Children.Add(new NwcNode { Id = 1, Name = "Link", Class = "LcOpModelFile", IsLinkRoot = true, IsLinkPlacement = true, Parent = root });
        var document = NwcDocument.Create(
            savedViewpoints:
            [
                new NwcSavedViewpoint
                {
                    Name = "Empty hidden",
                    Camera = new NwcCamera
                    {
                        Position = new NwcIO.Model.Vector3d(0, 0, 20),
                        Rotation = Quaterniond.Identity,
                        FieldOfView = 60,
                    },
                    HiddenNodeIds = [],
                },
            ],
            rootNode: root);

        var other = NwcDocument.Create(rootNode: new NwcNode { Id = 0, Name = "Other", Class = "Model" });
        var result = NwcSceneReader.Read(NwcAssembly.Create("Federation", [document, other]),
            new NwcSceneOptions { LengthUnit = NwcLengthUnit.Meters });
        Assert.Equal(3, result.Document.Models.Count);
        var review = Assert.Single(result.ViewpointReviews.Values);
        Assert.Equal(1, review.SourceModelId);
        Assert.Equal(2, review.LastSourceModelId);
    }

    [Fact]
    public void CliHtmlViewer_FederationSavedCamera_IsKeptWithResolvedComponent()
    {
        string path = TemporaryHtml();
        try
        {
            // The .nwf shell is not a drawable model, but its saved camera still belongs in the page.
            var shell = NwcDocument.Create(
                fileInfo: new NwcFileInfo { SourcePath = Path.Combine(Path.GetTempPath(), "federation.nwf") },
                savedViewpoints:
                [
                    new NwcSavedViewpoint
                    {
                        Name = "Federation view",
                        Camera = new NwcCamera
                        {
                            Position = new NwcIO.Model.Vector3d(0, 0, 20),
                            Rotation = Quaterniond.Identity,
                            FieldOfView = 60,
                        },
                    },
                ],
                rootNode: new NwcNode { Id = 0, Name = "Federation", Class = "Model" });
            var component = NwcDocument.Create(
                fileInfo: new NwcFileInfo { SourcePath = Path.Combine(Path.GetTempPath(), "component.nwc") },
                rootNode: new NwcNode { Id = 0, Name = "Component", Class = "Model" });

            NwcIO.Cli.CliHtmlViewer.Save(path, NwcAssembly.Create("Federation", shell, component), NwcLengthUnit.Meters, TextWriter.Null);
            string html = File.ReadAllText(path);
            using var meta = ReadPackedMetadata(html, "meta");
            Assert.Equal(1, meta.RootElement.GetProperty("viewpoints").GetArrayLength());
            using var optics = ReadPackedMetadata(html, "view-optics");
            Assert.Single(optics.RootElement.EnumerateArray());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Cli_NoMeshesHtmlViewer_ReadsEmptyBinaryPayload()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nwcio-nomesh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string model = Path.Combine(dir, "model.nwc");
            string path = Path.Combine(dir, "viewer.html");
            NwcDocument.Create(
                savedViewpoints:
                [
                    new NwcSavedViewpoint
                    {
                        Name = "Front view",
                        Camera = new NwcCamera
                        {
                            Position = new NwcIO.Model.Vector3d(0, 0, 20),
                            Rotation = Quaterniond.Identity,
                            FieldOfView = 60,
                        },
                    },
                ],
                rootNode: new NwcNode { Id = 0, Name = "Model", Class = "Model" })
                .Save(model);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = NwcIO.Cli.Program.Run([model, "--no-meshes", "--html-viewer", path], stdoutStream: null, outWriter: stdout, errorWriter: stderr);
            Assert.Equal(0, exit);

            string html = File.ReadAllText(path);
            // Without a binary packet (the net10 output) the page must read an empty payload instead of dereferencing it.
            // The net8 output still carries one, which the same guard reads.
            Assert.DoesNotContain("unpack(\"bin\", true).arrayBuffer()", html, StringComparison.Ordinal);
            Assert.Contains("binaryPacket ? new Uint8Array(await binaryPacket.arrayBuffer()) : new Uint8Array(0)", html, StringComparison.Ordinal);
            using var optics = ReadPackedMetadata(html, "view-optics");
            Assert.Single(optics.RootElement.EnumerateArray());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PackedHtmlViewer_SavedCameraClip_IsClearedByGeneralFit()
    {
        string path = TemporaryHtml();
        try
        {
            var scene = new SceneDocument();
            scene.AddMesh("Clipped", [new(0, 0, 5), new(1, 0, 5), new(0, 1, 5)], [0, 1, 2]);
            scene.Viewpoints.Add(new SceneViewpoint
            {
                Name = "Clipped",
                Camera = new SceneCamera
                {
                    Position = new(0, 0, 0),
                    Target = new(0, 0, 1),
                    Up = new(0, 1, 0),
                    NearDistance = 25,
                    FarDistance = 150,
                },
            });

            NwcIO.Cli.PackedHtmlViewer.Save(path, scene, automaticDetail: false);
            string html = File.ReadAllText(path);
            // Fit All and zoom-to-box call fitBox, which must drop the saved interval before the general fit.
            Assert.Contains("fitBox(e,t=!0){if(e.isEmpty())return;this.nwcClip=null;", html, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void PackedHtmlViewer_OrthographicZeroNear_KeepsSavedClip()
    {
        string path = TemporaryHtml();
        try
        {
            var scene = new SceneDocument();
            scene.AddMesh("Triangle", [new(0, 0, 5), new(1, 0, 5), new(0, 1, 5)], [0, 1, 2]);
            scene.Viewpoints.Add(new SceneViewpoint
            {
                Name = "Orthographic",
                Camera = new SceneCamera
                {
                    Position = new(0, 0, 0),
                    Target = new(0, 0, 1),
                    Up = new(0, 1, 0),
                    Projection = SceneProjection.Orthographic,
                    FieldOfView = 0.5,
                    NearDistance = 0,
                    FarDistance = 150,
                },
            });
            scene.Viewpoints.Add(new SceneViewpoint
            {
                Name = "Perspective",
                Camera = new SceneCamera
                {
                    Position = new(0, 0, 0),
                    Target = new(0, 0, 1),
                    Up = new(0, 1, 0),
                    FieldOfView = 1,
                    NearDistance = 0,
                    FarDistance = 150,
                },
            });

            NwcIO.Cli.PackedHtmlViewer.Save(path, scene, automaticDetail: false);
            string html = File.ReadAllText(path);
            using var optics = ReadPackedMetadata(html, "view-optics");
            var views = optics.RootElement.EnumerateArray().ToArray();
            Assert.Equal(0, views[0].GetProperty("near").GetDouble());
            Assert.Equal(150, views[0].GetProperty("far").GetDouble());
            // A perspective camera with a zero near plane keeps the range-derived projection.
            Assert.False(views[1].TryGetProperty("near", out _));
            Assert.Contains("ns>0||ns===0&&this.camera.isOrthographicCamera", html, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static SceneDocument TwoModelScene()
    {
        var scene = new SceneDocument();
        scene.AddMesh("A", [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)], [0, 1, 2]);
        scene.AddMesh("B", [new(10, 0, 0), new(11, 0, 0), new(10, 1, 0)], [0, 1, 2]);
        scene.Elements[0].ModelId = 1;
        scene.Elements[1].ModelId = 2;
        scene.Models.Clear();
        scene.Models.Add(new SceneModel { Id = 1, Key = "A", Name = "A" });
        scene.Models.Add(new SceneModel { Id = 2, Key = "B", Name = "B" });
        return scene;
    }

    private static string TemporaryHtml() => Path.Combine(Path.GetTempPath(), $"nwcio-packed-review-{Guid.NewGuid():N}.html");

    private static JsonDocument ReadPackedMetadata(string html, string block)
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
}
