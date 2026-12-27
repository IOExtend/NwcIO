using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public class CliArgumentValidationTests
{
    private static (int ExitCode, string StdOut, string StdErr) Run(params string[] args)
    {
        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        int exit = NwcIO.Cli.Program.Run(args, stdoutStream: null, outWriter: swOut, errorWriter: swErr);
        return (exit, swOut.ToString(), swErr.ToString());
    }

    private static string TempModel()
    {
        string path = Path.Combine(Path.GetTempPath(), "cli-val-" + Guid.NewGuid().ToString("N") + ".nwc");
        WriteModel(path);
        return path;
    }

    internal static void WriteModelFile(string path) => WriteModel(path);

    internal static (int ExitCode, string StdOut, string StdErr) RunCli(params string[] args) => Run(args);

    private static void WriteModel(string path) =>
        new NwcDocumentBuilder().SetFileInfo("test.rvt")
            .AddMesh(new NwcMesh
            {
                Id = 1,
                Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
                Indices = [0, 1, 2],
                BoundingBox = new BoundingBox3d(new(0, 0, 0), new(1, 1, 0)),
            })
            .Build()
            .Save(path);

    [Fact]
    public void NoArguments_PrintsUsageAndExits1()
    {
        var (exit, stdout, stderr) = Run([]);
        Assert.Equal(1, exit);
        Assert.Contains("Usage: nwcio", stdout);
    }

    [Fact]
    public void HelpOption_PrintsUsageAndExits0()
    {
        var (exit1, out1, _) = Run(["--help"]);
        Assert.Equal(0, exit1);
        Assert.Contains("Usage: nwcio", out1);

        var (exit2, out2, _) = Run(["-h"]);
        Assert.Equal(0, exit2);
        Assert.Contains("Usage: nwcio", out2);
    }

    [Fact]
    public void VersionOption_PrintsVersionAndExits0()
    {
        var (exit1, out1, _) = Run(["--version"]);
        Assert.Equal(0, exit1);
        Assert.StartsWith("nwcio", out1.Trim());

        var (exit2, out2, _) = Run(["-v"]);
        Assert.Equal(0, exit2);
        Assert.StartsWith("nwcio", out2.Trim());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("2147483648")]
    [InlineData("1.5")]
    [InlineData("abc")]
    public void MaxPropertyRefs_InvalidValue_Exits1(string value)
    {
        var (exit, _, error) = Run("--max-property-refs", value);
        Assert.Equal(1, exit);
        Assert.Contains("for --max-property-refs", error);
        Assert.Contains("Expected an integer", error);
    }

    [Fact]
    public void MaxPropertyRefs_MissingValue_Exits1()
    {
        var (exit, _, error) = Run("--max-property-refs", "--report");
        Assert.Equal(1, exit);
        Assert.Contains("Missing argument for --max-property-refs", error);
    }

    [Theory]
    [InlineData("--max-decompressed-stream-bytes")]
    [InlineData("--max-total-decompressed-bytes")]
    public void DecompressionLimit_RejectsInvalidAndMissingValues(string option)
    {
        foreach (string value in new[] { "0", "-1", "9223372036854775808", "1.5", "abc" })
        {
            var (exit, _, error) = Run(option, value);
            Assert.Equal(1, exit);
            Assert.Contains($"for {option}", error);
            Assert.Contains("Expected a positive 64-bit integer in bytes", error);
        }

        var (missingExit, _, missingError) = Run(option, "--report");
        Assert.Equal(1, missingExit);
        Assert.Contains($"Missing argument for {option}", missingError);
    }

    [Fact]
    public void ValueOption_ConsumingFlagOrOption_Exits1WithError()
    {
        string model = TempModel();
        try
        {
            // --nwc followed by -v should fail with missing argument for --nwc, NOT print version
            var (exit1, out1, err1) = Run([model, "--nwc", "-v"]);
            Assert.Equal(1, exit1);
            Assert.DoesNotContain("nwcio", out1);
            Assert.Contains("Error: Missing argument for --nwc", err1);

            // --nwc followed by --glb should fail with missing argument for --nwc
            var (exit2, _, err2) = Run([model, "--nwc", "--glb"]);
            Assert.Equal(1, exit2);
            Assert.Contains("Error: Missing argument for --nwc", err2);
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
        }
    }

    [Fact]
    public void ClashGroup_TypoOrInvalidMode_Exits1()
    {
        string model = TempModel();
        try
        {
            var (exit, _, err) = Run([model, "--clash-group", "proximty"]);
            Assert.Equal(1, exit);
            Assert.Contains("Error: Invalid clash group mode 'proximty'", err);
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
        }
    }

    [Fact]
    public void Raycast_MalformedCoordinates_Exits1()
    {
        string model = TempModel();
        try
        {
            var (exit, _, err) = Run([model, "--raycast", "1,2,3"]);
            Assert.Equal(1, exit);
            Assert.Contains("Error: Invalid raycast format '1,2,3'", err);
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
        }
    }

    [Fact]
    public void Raycast_WithNegativeFirstCoordinate_ExecutesSuccessfullyAndReportsHit()
    {
        string model = TempModel();
        string json = Path.Combine(Path.GetTempPath(), "cli-val-ray-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var (exit, stdout, stderr) = Run([model, json, "--raycast", "-1,0.25,1,1,0,-1"]);
            Assert.Equal(0, exit);
            Assert.Contains("Raycast HIT", stdout);
            Assert.True(File.Exists(json));
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
            if (File.Exists(json)) File.Delete(json);
        }
    }

    [Fact]
    public void Raycast_FolderAssemblyWithSharedSourcePath_ReportsModelIndexInLabel()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cli-val-ray-dir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var (file, offsetX) in new[] { ("A.nwc", 0.0), ("B.nwc", 20.0) })
            {
                new NwcDocumentBuilder().SetFileInfo("Arch.rvt")
                    .AddMesh(new NwcMesh
                    {
                        Id = 0,
                        Vertices = [new(offsetX, 0, 0), new(offsetX + 1, 0, 0), new(offsetX, 1, 0)],
                        Indices = [0, 1, 2],
                        BoundingBox = new BoundingBox3d(new(offsetX, 0, 0), new(offsetX + 1, 1, 0)),
                    })
                    .Build()
                    .Save(Path.Combine(dir, file));
            }

            var (exitA, outA, errA) = Run([dir, "--raycast", "0.25,0.25,1,0,0,-1"]);
            var (exitB, outB, errB) = Run([dir, "--raycast", "20.25,0.25,1,0,0,-1"]);

            Assert.True(exitA == 0, errA);
            Assert.True(exitB == 0, errB);
            Assert.Contains("Model=M1_Arch", outA);
            Assert.Contains("Model=M2_Arch", outB);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TimeLinerSimulate_UnparseableDate_Exits1()
    {
        string model = TempModel();
        try
        {
            var (exit, _, err) = Run([model, "--timeliner-simulate", "15/06/2026x"]);
            Assert.Equal(1, exit);
            Assert.Contains("Error: Unable to parse simulation date '15/06/2026x'", err);
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
        }
    }

    [Theory]
    [InlineData("--clash-tolerance", "-1")]
    [InlineData("--clash-tolerance", "NaN")]
    [InlineData("--clash-tolerance", "Infinity")]
    [InlineData("--clash-radius", "-1")]
    [InlineData("--clash-radius", "0")]
    [InlineData("--clash-radius", "NaN")]
    [InlineData("--diff-tolerance", "-0.5")]
    [InlineData("--diff-tolerance", "NaN")]
    public void NumericOptions_InvalidOrOutOfRange_Exits1(string option, string value)
    {
        string model = TempModel();
        try
        {
            var (exit, _, err) = Run([model, option, value]);
            Assert.Equal(1, exit);
            Assert.Contains("Error: Invalid value for " + option, err);
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
        }
    }

    [Fact]
    public void DiffJsonOrBcf_WithoutDiffBaseline_Exits1()
    {
        string model = TempModel();
        try
        {
            var (exit1, _, err1) = Run([model, "--diff-json", "diff.json"]);
            Assert.Equal(1, exit1);
            Assert.Contains("require --diff <baseline>", err1);

            var (exit2, _, err2) = Run([model, "--diff-bcf", "diff.bcf"]);
            Assert.Equal(1, exit2);
            Assert.Contains("require --diff <baseline>", err2);

            var (exit3, _, err3) = Run([model, "--diff-tolerance", "0.01"]);
            Assert.Equal(1, exit3);
            Assert.Contains("require --diff <baseline>", err3);
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
        }
    }

    [Fact]
    public void FolderOrNwfAssembly_WithUnsupportedOptions_Exits1()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cli-val-dir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var (exit1, _, err1) = Run([dir, "--diff", "base.nwc"]);
            Assert.Equal(1, exit1);
            Assert.Contains("not supported for folder or .nwf assembly inputs", err1);

            var (exit2, _, err2) = Run([dir, "--timeliner-simulate", "2026-06-15"]);
            Assert.Equal(1, exit2);
            Assert.Contains("not supported for folder or .nwf assembly inputs", err2);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Scene_WithFolderInput_WritesOnlyTheScene()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cli-scene-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "a.nwc"), SyntheticNwcFile.PointSet());
            File.WriteAllBytes(Path.Combine(dir, "b.nwc"), SyntheticNwcFile.PointSet());
            string scene = Path.Combine(dir, "out.scene.json");
            var (exit, stdout, err) = Run([dir, "--scene", scene, "--scene-length-unit", "m"]);
            Assert.True(exit == 0, err);
            var document = IOScene.SceneJson.Load(scene);
            Assert.Empty(document.Validate());
            Assert.Equal(["a.nwc", "b.nwc"], document.Models.Select(m => m.Key).OrderBy(k => k, StringComparer.Ordinal));
            Assert.All(document.Models, m => Assert.Equal("m", m.SourceLengthUnit));
            Assert.Equal(2, document.Instances.Count);
            Assert.Contains($"models: 2, geometries: {document.Geometries.Count}, instances: 2", stdout);
            Assert.All(document.Instances, instance =>
            {
                var geometry = Assert.Single(document.Geometries, g => g.Id == instance.GeometryId);
                Assert.Equal(IOScene.SceneTopology.Points, geometry.Topology);
                var transform = Assert.IsType<IOScene.Transform3d>(instance.Transform);
                Assert.Equal([new IOScene.Vector3d(10, 0, 0), new IOScene.Vector3d(11, 2, 3)], geometry.Vertices.Select(transform.Apply));
            });
            Assert.Empty(Directory.GetFiles(dir, "*.glb"));

            var (invalid, _, warning) = Run([dir, "--scene", scene, "--no-tree"]);
            Assert.Equal(1, invalid);
            Assert.Contains("cannot be combined with --no-meshes", warning);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Scene_WithSameAssemblyOutput_RejectsBeforeWriting(bool useDotSegment)
    {
        string dir = Path.Combine(Path.GetTempPath(), "cli-scene-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "a.nwc"), SyntheticNwcFile.PointSet());
            string output = Path.Combine(dir, "out.scene.json");
            string scene = useDotSegment ? Path.Combine(dir, ".", "out.scene.json") : output;
            File.WriteAllText(output, "existing output");

            var (exit, _, err) = Run([dir, output, "--scene", scene, "--scene-length-unit", "m"]);

            Assert.Equal(1, exit);
            Assert.Contains("--scene and the primary output must use different paths", err);
            Assert.Equal("existing output", File.ReadAllText(output));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Scene_WithUnknownAssemblyUnit_ReportsOnlyExportedGeometry()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cli-scene-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "a.nwc"), SyntheticNwcFile.PointSet());
            string scene = Path.Combine(dir, "out.scene.json");

            var (exit, stdout, err) = Run([dir, "--scene", scene]);

            Assert.True(exit == 0, err);
            Assert.Contains("Scene Warning: unit-unknown", err);
            var document = IOScene.SceneJson.Load(scene);
            Assert.Single(document.Models);
            Assert.Empty(document.Geometries);
            Assert.Empty(document.Instances);
            Assert.Contains("models: 1, geometries: 0, instances: 0", stdout);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void MultipleInputsWithoutOutput_Exits1()
    {
        string first = TempModel();
        string second = TempModel();
        try
        {
            var (exit, _, err) = Run(["-i", first, "-i", second]);
            Assert.Equal(1, exit);
            Assert.Contains("--output is required", err);
        }
        finally
        {
            if (File.Exists(first)) File.Delete(first);
            if (File.Exists(second)) File.Delete(second);
        }
    }

    [Fact]
    public void Scene_WithReaderFlags_Exits1()
    {
        string model = TempModel();
        string scene = Path.Combine(Path.GetTempPath(), "cli-scene-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var (exit, _, err) = Run([model, "--scene", scene, "--no-tree"]);
            Assert.Equal(1, exit);
            Assert.Contains("cannot be combined with --no-meshes", err);
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
            if (File.Exists(scene)) File.Delete(scene);
        }
    }

    [Theory]
    [InlineData("ft", "ft")]
    [InlineData("m", "m")]
    [InlineData("cm", "cm")]
    [InlineData("mm", "mm")]
    [InlineData("Meters", "m")]
    public void Scene_LengthUnitSymbols_WriteTheScene(string unit, string expectedSymbol)
    {
        string model = TempModel();
        string scene = Path.Combine(Path.GetTempPath(), "cli-scene-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var (exit, _, err) = Run([model, "--scene", scene, "--scene-length-unit", unit]);

            Assert.Equal(0, exit);
            Assert.True(File.Exists(scene));
            Assert.DoesNotContain("Invalid scene length unit", err);
            Assert.DoesNotContain("unit-unknown", err);
            Assert.Matches(@"(?i)""sourceLengthUnit""\s*:\s*""" + expectedSymbol + @"""", File.ReadAllText(scene));
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
            if (File.Exists(scene)) File.Delete(scene);
        }
    }

    [Fact]
    public void Scene_WithoutLengthUnit_UnknownUnitIsReportedAndSceneIsStillWritten()
    {
        string model = TempModel();
        string scene = Path.Combine(Path.GetTempPath(), "cli-scene-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var (exit, _, err) = Run([model, "--scene", scene]);

            Assert.Equal(0, exit);
            Assert.True(File.Exists(scene));
            Assert.Contains("Scene Warning: unit-unknown", err);
            Assert.DoesNotContain("Error writing scene", err);
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
            if (File.Exists(scene)) File.Delete(scene);
        }
    }

    [Fact]
    public void Scene_DiagnosticOutputFailure_IsNotReportedAsSceneWriteError()
    {
        string model = TempModel();
        string scene = Path.Combine(Path.GetTempPath(), "cli-scene-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            using var swOut = new StringWriter();
            var err = new ThrowingOnSceneDiagnosticWriter();

            // The scene is already on disk when diagnostics are printed; a failing stderr must not turn into "Error writing scene" / exit 3.
            Assert.Throws<IOException>(() => NwcIO.Cli.Program.Run([model, "--scene", scene], stdoutStream: null, outWriter: swOut, errorWriter: err));

            Assert.True(File.Exists(scene));
            Assert.DoesNotContain("Error writing scene", err.Written.ToString());
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
            if (File.Exists(scene)) File.Delete(scene);
        }
    }

    private sealed class ThrowingOnSceneDiagnosticWriter : StringWriter
    {
        public StringWriter Written { get; } = new();

        public override void WriteLine(string? value)
        {
            if (value is not null && value.StartsWith("Scene ", StringComparison.Ordinal))
                throw new IOException("stderr closed");
            Written.WriteLine(value);
        }
    }

    [Fact]
    public void Scene_WithNwfInput_SkipsShellAndReportsReferences()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cli-scene-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Combine(dir, "a.nwc"));
            WriteModel(Path.Combine(dir, "b.nwc"));
            File.WriteAllText(Path.Combine(dir, "texture.png"), "not a model");
            string nwf = Path.Combine(dir, "fed.nwf");
            string table = """
                {"Type":"XRefTable","Version":1,"SavedFilename":"fed.nwf","Table":[{"OriginalPath":"a.nwc","RemappedPath":""},{"OriginalPath":"b.nwc","RemappedPath":""},{"OriginalPath":"missing.nwc","RemappedPath":""},{"OriginalPath":"texture.png","RemappedPath":""}]}
                """;
            using (var stream = File.Create(nwf))
                NwcIO.Internal.Container.NwcContainerWriter.Write(stream, [System.Text.Encoding.UTF8.GetBytes(table)]);

            string scene = Path.Combine(dir, "out.scene.json");
            var (exit, _, err) = Run([nwf, "--scene", scene, "--scene-length-unit", "m"]);
            Assert.True(exit == 0, err);
            var document = IOScene.SceneJson.Load(scene);
            Assert.Empty(document.Validate());
            Assert.Equal(["a.nwc", "b.nwc"], document.Models.Select(m => m.Key).OrderBy(k => k, StringComparer.Ordinal));
            Assert.Contains("Scene Warning: xrefs-unresolved", err);
            Assert.Contains("missing.nwc", err);
            Assert.Contains("Scene Warning: xrefs-not-loaded", err);
            Assert.Contains("texture.png", err);
            Assert.Empty(Directory.GetFiles(dir, "*.glb"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Scene_WithMultipleInputs_PreservesComponentsAndOnlyRequestedOutputs(bool primary)
    {
        string dir = Path.Combine(Path.GetTempPath(), "cli-scene-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "first"));
        Directory.CreateDirectory(Path.Combine(dir, "second"));
        try
        {
            string first = Path.Combine(dir, "first", "model.nwc");
            string second = Path.Combine(dir, "second", "model.nwc");
            NwcDocument.Create(new NwcFileInfo { SourcePath = "a.rvt", LoaderPlugin = "LcNwcLoaderPlugin:lcldrevit" },
                rootNode: new NwcNode { Id = 1, Name = "A", Class = "Model" }).Save(first);
            NwcDocument.Create(new NwcFileInfo { SourcePath = "b.ifc", Options = ["IOExtend.NwcWriter.Scene/1"] },
                rootNode: new NwcNode { Id = 1, Name = "B", Class = "Model" }).Save(second);
            string output = Path.Combine(dir, "federation.glb");
            string scene = Path.Combine(dir, "out.scene.json");
            string[] args = ["-i", first, "-i", second, "--scene", scene];
            if (primary) args = [.. args, "-o", output];

            var (exit, _, err) = Run(args);
            Assert.True(exit == 0, err);
            var document = IOScene.SceneJson.Load(scene);
            Assert.Empty(document.Validate());
            Assert.Equal(["model.nwc", "model.nwc#2"], document.Models.Select(m => m.Key));
            Assert.Equal(["ft", "m"], document.Models.Select(m => m.SourceLengthUnit));
            Assert.Equal(primary, File.Exists(output));

            var (overrideExit, _, overrideErr) = Run([.. args, "--scene-length-unit", "cm"]);
            Assert.True(overrideExit == 0, overrideErr);
            Assert.All(IOScene.SceneJson.Load(scene).Models, model => Assert.Equal("cm", model.SourceLengthUnit));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Scene_WithManifestInput_UsesNoDefaultGlb()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cli-scene-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Combine(dir, "a.nwc"));
            WriteModel(Path.Combine(dir, "b.nwc"));
            string manifest = Path.Combine(dir, "fed.v2.nwf.xml");
            var m = new NwcIO.Model.Clash.NwcNwfManifest("Fed");
            m.ModelPaths.Add("a.nwc");
            m.ModelPaths.Add("b.nwc");
            m.ModelPaths.Add("missing.nwc");
            m.Save(manifest);
            string scene = Path.Combine(dir, "out.scene.json");
            var (exit, _, err) = Run([manifest, "--scene", scene, "--scene-length-unit", "m"]);
            Assert.True(exit == 0, err);
            Assert.Equal(2, IOScene.SceneJson.Load(scene).Models.Count);
            Assert.Contains("Scene Warning: xrefs-unresolved", err);
            Assert.Empty(Directory.GetFiles(dir, "*.glb"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Scene_WhenTheTargetCannotBeWritten_ReportsTheErrorAndExits3()
    {
        string model = TempModel();
        string target = Path.Combine(Path.GetTempPath(), "cli-scene-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(target);   // a directory where the scene file should go
        try
        {
            var (exit, _, err) = Run([model, "--scene", target, "--scene-length-unit", "m"]);

            Assert.Equal(3, exit);
            Assert.Contains("Error writing scene", err);
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
            Directory.Delete(target, true);
        }
    }

    [Fact]
    public void Scene_InvalidLengthUnit_Exits1()
    {
        string model = TempModel();
        string scene = Path.Combine(Path.GetTempPath(), "cli-scene-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var (exit, _, err) = Run([model, "--scene", scene, "--scene-length-unit", "99"]);

            Assert.Equal(1, exit);
            Assert.Contains("Invalid scene length unit '99'", err);
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
            if (File.Exists(scene)) File.Delete(scene);
        }
    }

    [Fact]
    public void MultipleInputs_BuildOneAssembly()
    {
        string first = TempModel();
        string second = TempModel();
        string output = Path.Combine(Path.GetTempPath(), "cli-asm-" + Guid.NewGuid().ToString("N") + ".glb");
        try
        {
            var (exit, _, err) = Run(["-i", first, "-i", second, "-o", output, "--report"]);
            Assert.Equal(0, exit);
            Assert.True(File.Exists(output), err);
            Assert.Contains("Models:           2", err);
            Assert.Contains("Total Meshes:     2", err);
        }
        finally
        {
            if (File.Exists(first)) File.Delete(first);
            if (File.Exists(second)) File.Delete(second);
            if (File.Exists(output)) File.Delete(output);
        }
    }

    [Fact]
    public void IfcSchema_InvalidVersion_Exits1()
    {
        string model = TempModel();
        try
        {
            var (exit, _, err) = Run([model, "--ifc-schema", "IFC5"]);
            Assert.Equal(1, exit);
            Assert.Contains("Error: Invalid IFC schema 'IFC5'", err);
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
        }
    }

    [Fact]
    public void SingleFile_AssemblyOnlyOptions_AreRejected()
    {
        string model = TempModel();
        try
        {
            var (exit1, _, err1) = Run([model, "--nwf-xml", model + ".nwf.xml"]);
            Assert.Equal(1, exit1);
            Assert.Contains("--nwf-xml is only supported for folder and .nwf assembly inputs", err1);

            var (exit2, _, err2) = Run([model, "--clashes"]);
            Assert.Equal(1, exit2);
            Assert.Contains("--clashes is only supported for folder and .nwf assembly inputs", err2);
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
        }
    }

    private static void SaveModel(string path)
    {
        new NwcDocumentBuilder().SetFileInfo("test.rvt")
            .AddMesh(new NwcMesh
            {
                Id = 1,
                Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
                Indices = [0, 1, 2],
                BoundingBox = new BoundingBox3d(new(0, 0, 0), new(1, 1, 0)),
            })
            .Build()
            .Save(path);
    }

    [Theory]
    [InlineData("--sets-xml")]
    [InlineData("--timeliner-csv")]
    [InlineData("--grids")]
    [InlineData("--export-grids")]
    public void Assembly_SingleFileOnlyOptions_AreRejected(string flag)
    {
        string dir = Path.Combine(Path.GetTempPath(), "cli-val-dir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            SaveModel(Path.Combine(dir, "a.nwc"));
            string nwf = Path.Combine(dir, "fed.nwf");
            File.WriteAllBytes(nwf, [0]);

            foreach (string input in new[] { dir, nwf })
            {
                var (exit, _, err) = Run([input, Path.Combine(dir, "out.json"), flag, Path.Combine(dir, "x.dat")]);
                Assert.Equal(1, exit);
                Assert.Contains(flag + " is only supported for single-file input", err);
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Folder_ReaderOptions_AreApplied()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cli-val-dir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            SaveModel(Path.Combine(dir, "a.nwc"));

            string withMeshes = Path.Combine(dir, "with.json");
            var (exit0, _, err0) = Run([dir, withMeshes]);
            Assert.True(exit0 == 0, err0);
            Assert.Contains("\"totalMeshes\":1", File.ReadAllText(withMeshes).Replace(" ", ""));

            string noMeshes = Path.Combine(dir, "without.json");
            var (exit, _, err) = Run([dir, noMeshes, "--no-meshes"]);
            Assert.True(exit == 0, err);
            Assert.Contains("\"totalMeshes\":0", File.ReadAllText(noMeshes).Replace(" ", ""));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void MultipleInputs_SameFileTwice_IsLoadedOnce()
    {
        string model = TempModel();
        string output = Path.Combine(Path.GetTempPath(), "cli-asm-" + Guid.NewGuid().ToString("N") + ".glb");
        try
        {
            var (exit, _, err) = Run(["-i", model, "-i", Path.GetFullPath(model), "-o", output, "--report"]);
            Assert.Equal(0, exit);
            Assert.Contains("Models:           1", err);
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
            if (File.Exists(output)) File.Delete(output);
        }
    }

    [Fact]
    public void MultipleInputs_InvalidFile_NamesTheFile()
    {
        string good = TempModel();
        string bad = Path.Combine(Path.GetTempPath(), "cli-bad-" + Guid.NewGuid().ToString("N") + ".nwc");
        File.WriteAllText(bad, "not a navisworks file");
        string output = Path.Combine(Path.GetTempPath(), "cli-asm-" + Guid.NewGuid().ToString("N") + ".glb");
        try
        {
            var (exit, _, err) = Run(["-i", good, "-i", bad, "-o", output]);
            Assert.Equal(3, exit);
            Assert.Contains(bad, err);
        }
        finally
        {
            if (File.Exists(good)) File.Delete(good);
            if (File.Exists(bad)) File.Delete(bad);
        }
    }

    [Fact]
    public void RecursiveAndPattern_RequireFolderInput()
    {
        string model = TempModel();
        try
        {
            var (exit1, _, err1) = Run([model, "--recursive"]);
            Assert.Equal(1, exit1);
            Assert.Contains("only supported for folder input", err1);

            var (exit2, _, err2) = Run([model, "--pattern", "*.nwd"]);
            Assert.Equal(1, exit2);
            Assert.Contains("only supported for folder input", err2);
        }
        finally
        {
            if (File.Exists(model)) File.Delete(model);
        }
    }

    [Fact]
    public void FolderInput_EmptyPattern_Exits1()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cli-val-dir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var (exit, _, err) = Run([dir, "--pattern", ";"]);
            Assert.Equal(1, exit);
            Assert.Contains("--pattern needs at least one", err);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void FolderInput_RecursiveAndPattern_LoadSubfolderModels()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cli-val-dir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        string output = Path.Combine(dir, "out.glb");
        try
        {
            WriteModel(Path.Combine(dir, "a.nwc"));
            WriteModel(Path.Combine(dir, "sub", "b.nwc"));

            var (exit1, _, err1) = Run([dir, output, "--report"]);
            Assert.Equal(0, exit1);
            Assert.Contains("Models:           1", err1);

            var (exit2, _, err2) = Run([dir, output, "--recursive", "--report"]);
            Assert.Equal(0, exit2);
            Assert.Contains("Models:           2", err2);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ManifestInput_IsAnAssembly()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cli-val-dir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Combine(dir, "a.nwc"));
            WriteModel(Path.Combine(dir, "b.nwc"));
            string manifest = Path.Combine(dir, "fed.v2.nwf.xml");
            var m = new NwcIO.Model.Clash.NwcNwfManifest("Fed");
            m.ModelPaths.Add("a.nwc");
            m.ModelPaths.Add("b.nwc");
            m.ModelPaths.Add("missing.nwc");
            m.Save(manifest);

            // Assembly options are accepted, and the default output keeps the dotted name.
            var (exit, _, err) = Run([manifest, "--clashes"]);
            Assert.Equal(0, exit);
            Assert.True(File.Exists(Path.Combine(dir, "fed.v2.glb")), err);
            Assert.Contains("missing.nwc", err);

            var (exit2, _, err2) = Run([manifest, "--diff", "base.nwc"]);
            Assert.Equal(1, exit2);
            Assert.Contains("not supported for folder or .nwf assembly inputs", err2);

            var (exit3, _, err3) = Run([manifest, "--timeliner-simulate", "2026-06-15"]);
            Assert.Equal(1, exit3);
            Assert.Contains("not supported for folder or .nwf assembly inputs", err3);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static void AppendTail(string path)
    {
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write);
        stream.Write(new byte[8]);
    }

    [Fact]
    public void Report_PrintsDocumentDiagnostics_OnlyWhenPresent()
    {
        string model = TempModel();
        string clean = Path.Combine(Path.GetTempPath(), "cli-diag-" + Guid.NewGuid().ToString("N") + ".json");
        string output = Path.Combine(Path.GetTempPath(), "cli-diag-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var (cleanExit, _, cleanErr) = Run([model, clean, "--report"]);
            Assert.Equal(0, cleanExit);
            Assert.DoesNotContain("Diagnostics:", cleanErr);

            AppendTail(model);
            var (exit, _, err) = Run([model, output, "--report"]);

            Assert.Equal(0, exit);
            Assert.Contains("Diagnostics:      1", err);
            Assert.Contains("[Warning] ContainerTrailingGap", err);
        }
        finally
        {
            foreach (var f in new[] { model, clean, output })
            {
                if (File.Exists(f)) File.Delete(f);
            }
        }
    }

    [Fact]
    public void Report_PrintsAssemblyDiagnostics_ForFolderAndManifest()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cli-diag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string a = Path.Combine(dir, "a.nwc");
            WriteModel(a);
            AppendTail(a);
            WriteModel(Path.Combine(dir, "b.nwc"));

            var (folderExit, _, folderErr) = Run([dir, "--report"]);
            Assert.True(folderExit == 0, folderErr);
            Assert.Contains("Diagnostics:      1", folderErr);
            Assert.Contains("ContainerTrailingGap", folderErr);

            string manifest = Path.Combine(dir, "fed.nwf.xml");
            var m = new NwcIO.Model.Clash.NwcNwfManifest("Fed");
            m.ModelPaths.Add("a.nwc");
            m.ModelPaths.Add("b.nwc");
            m.Save(manifest);

            var (exit, _, err) = Run([manifest, "--report"]);
            Assert.True(exit == 0, err);
            Assert.Contains("Diagnostics:      1", err);
            Assert.Contains("ContainerTrailingGap", err);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Report_UnresolvedReference_IsReportedOnce()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cli-diag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Combine(dir, "a.nwc"));
            string manifest = Path.Combine(dir, "fed.nwf.xml");
            var m = new NwcIO.Model.Clash.NwcNwfManifest("Fed");
            m.ModelPaths.Add("a.nwc");
            m.ModelPaths.Add("missing.nwc");
            m.Save(manifest);

            var (exit, _, err) = Run([manifest, "--report"]);

            Assert.True(exit == 0, err);
            Assert.Equal(1, err.Split("missing.nwc").Length - 1);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void NwlInput_LoadsTheListedModelsAndWarnsAboutAMissingOne()
    {
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            WriteModel(Path.Join(dir, "b.nwc"));
            string list = Path.Join(dir, "fed.nwl");
            File.WriteAllText(list, "a.nwc\nb.nwc\nmissing.nwc\n");

            var (exit, stdout, err) = Run([list]);

            Assert.True(exit == 0, err);
            Assert.True(File.Exists(Path.Join(dir, "fed.glb")), stdout + err);
            Assert.Equal(1, err.Split("missing.nwc").Length - 1);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("positional")]
    [InlineData("scene")]
    [InlineData("relative")]
    public void NwlInput_RefusesAnOutputThatIsTheList(string target)
    {
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "sub"));
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            string list = Path.Join(dir, "fed.nwl");
            File.WriteAllText(list, "a.nwc\n");
            byte[] before = File.ReadAllBytes(list);
            string alias = Path.Join(dir, "sub", "..", "fed.nwl");

            var (exit, _, err) = target switch
            {
                "positional" => Run([list, list]),
                "scene" => Run([list, "--scene", list]),
                _ => Run([list, alias]),
            };

            Assert.Equal(1, exit);
            Assert.Contains("would replace it", err, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllBytes(list));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("link")]
    [InlineData("verbatim")]
    public void NwlInput_RefusesAnOutputThatIsTheListByAnotherSpelling(string spelling)
    {
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        string real = Path.Join(dir, "real");
        Directory.CreateDirectory(real);
        try
        {
            WriteModel(Path.Join(real, "a.nwc"));
            string list = Path.Join(real, "fed.nwl");
            File.WriteAllText(list, "a.nwc\n");
            byte[] before = File.ReadAllBytes(list);
            string other;
            if (spelling == "link")
            {
                string alias = Path.Join(dir, "alias");
                try
                {
                    Directory.CreateSymbolicLink(alias, real);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return; // this account may not create links
                }

                other = Path.Join(alias, "fed.nwl");
            }
            else
            {
                if (!OperatingSystem.IsWindows()) return;
                other = @"\\?\" + list;
            }

            foreach (string[] args in new[] { new[] { list, other }, new[] { other, list }, new[] { list, "--scene", other } })
            {
                var (exit, _, err) = Run(args);
                Assert.Equal(1, exit);
                Assert.Contains("would replace it", err, StringComparison.Ordinal);
                Assert.Equal(before, File.ReadAllBytes(list));
            }

            // A distinct destination beside the list is still written
            var (ok, stdout, okErr) = Run([list, Path.Join(dir, "out.glb")]);
            Assert.True(ok == 0, stdout + okErr);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NwlInput_RefusesADefaultOutputThatLinksToTheList(bool linked)
    {
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            string list = Path.Join(dir, "fed.nwl");
            File.WriteAllText(list, "a.nwc\n");
            byte[] before = File.ReadAllBytes(list);
            string defaultGlb = Path.Join(dir, "fed.glb");
            if (linked)
            {
                try
                {
                    File.CreateSymbolicLink(defaultGlb, list);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return; // this account may not create links
                }
            }

            var (exit, stdout, err) = Run([list]);
            if (linked)
            {
                Assert.Equal(1, exit);
                Assert.Contains("would replace it", err, StringComparison.Ordinal);
                Assert.Equal(before, File.ReadAllBytes(list));
            }
            else
            {
                // A default beside the list that is a file of its own is written as before
                Assert.True(exit == 0, stdout + err);
                Assert.True(new FileInfo(defaultGlb).Length > 0);
                Assert.Equal(before, File.ReadAllBytes(list));
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    internal static bool TryHardLink(string target, string link)
    {
        try
        {
            var start = OperatingSystem.IsWindows()
                ? new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/H", link, target])
                : new System.Diagnostics.ProcessStartInfo("ln", [target, link]);
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            using var process = System.Diagnostics.Process.Start(start)!;
            process.WaitForExit();
            return process.ExitCode == 0 && File.Exists(link);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    [Theory]
    [InlineData("nwf-xml")]
    [InlineData("html")]
    [InlineData("json")]
    public void NwlInput_RefusesAnOutputThatIsAHardLinkToTheList(string export)
    {
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            string list = Path.Join(dir, "fed.nwl");
            File.WriteAllText(list, "a.nwc\n");
            byte[] before = File.ReadAllBytes(list);
            string extension = export == "nwf-xml" ? ".nwf.xml" : "." + export;
            string link = Path.Join(dir, "link" + extension);
            if (!TryHardLink(list, link)) return; // this file system or account may not make hard links

            string[] args = export == "nwf-xml" ? [list, Path.Join(dir, "out.glb"), "--nwf-xml", link] : [list, link];
            var (exit, stdout, err) = Run(args);
            if (export == "json")
            {
                // JSON replaces the directory entry it names, so the list behind the other link is left as it is
                Assert.True(exit == 0, stdout + err);
                Assert.Equal(before, File.ReadAllBytes(list));
                Assert.NotEqual(before, File.ReadAllBytes(link));
                return;
            }

            Assert.Equal(1, exit);
            Assert.Contains("would replace it", err, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllBytes(list));

            // A file of its own at that name is written
            File.Delete(link);
            File.WriteAllText(link, "old");
            var (ok, okOut, okErr) = Run(args);
            Assert.True(ok == 0, okOut + okErr);
            Assert.NotEqual("old", File.ReadAllText(link));
            Assert.Equal(before, File.ReadAllBytes(list));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ManifestInput_RefusesAnOutputThatIsTheManifest()
    {
        string dir = Path.GetFullPath(Path.Join(Path.GetTempPath(), "cli-manifest-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(dir);
        try
        {
            string models = Path.Join(dir, "models");
            Directory.CreateDirectory(models);
            WriteModel(Path.Join(models, "a.nwc"));
            string manifest = Path.Join(dir, "fed.nwf.xml");
            var (made, madeOut, madeErr) = Run([models, Path.Join(dir, "first.glb"), "--nwf-xml", manifest]);
            Assert.True(made == 0 && File.Exists(manifest), madeOut + madeErr);
            byte[] before = File.ReadAllBytes(manifest);
            string spelled = Path.Join(dir, "models", "..", "fed.nwf.xml");
            string? link = null;
            try
            {
                link = Path.Join(dir, "link.nwf.xml");
                File.CreateSymbolicLink(link, manifest);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                link = null; // this account may not make symbolic links
            }

            var cases = new List<string[]> { new[] { manifest, manifest }, new[] { manifest, spelled }, new[] { manifest, "--glb", spelled }, new[] { manifest, Path.Join(dir, "out.glb"), "--nwf-xml", spelled } };
            if (link is not null) cases.Add([manifest, "--glb", link]);
            foreach (string[] args in cases)
            {
                var (exit, _, err) = Run(args);
                Assert.Equal(1, exit);
                Assert.Contains("would replace it", err, StringComparison.Ordinal);
                Assert.Equal(before, File.ReadAllBytes(manifest));
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ManifestInput_LeavesTheManifestAsItIsWhenJsonReplacesAHardLinkToIt()
    {
        string dir = Path.Join(Path.GetTempPath(), "cli-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string models = Path.Join(dir, "models");
            Directory.CreateDirectory(models);
            WriteModel(Path.Join(models, "a.nwc"));
            string manifest = Path.Join(dir, "fed.nwf.xml");
            var (made, madeOut, madeErr) = Run([models, Path.Join(dir, "first.glb"), "--nwf-xml", manifest]);
            Assert.True(made == 0 && File.Exists(manifest), madeOut + madeErr);
            byte[] before = File.ReadAllBytes(manifest);
            string link = Path.Join(dir, "link.json");
            if (!TryHardLink(manifest, link)) return;

            var (exit, stdout, err) = Run([manifest, link]);
            Assert.True(exit == 0, stdout + err);
            Assert.Equal(before, File.ReadAllBytes(manifest));
            Assert.NotEqual(before, File.ReadAllBytes(link));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>Makes a Windows folder case-sensitive, where the system allows it.</summary>
    internal static bool TryMakeCaseSensitive(string dir)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("fsutil.exe", ["file", "setCaseSensitiveInfo", dir, "enable"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (process is null) return false;
            process.WaitForExit(10_000);
            return process.HasExited && process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    [Fact]
    public void WouldReplace_TakesAMissingDestinationForANewFileAndAnExistingOneByItsIdentity()
    {
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string list = Path.Join(dir, "fed.nwl");
            File.WriteAllText(list, "a.nwc\n");
            string full = NwcIO.Cli.Program.CanonicalPath(list);
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            Assert.True(NwcIO.Cli.Program.WouldReplace(list, full, list, entry: false, comparison));
            Assert.False(NwcIO.Cli.Program.WouldReplace(list, full, Path.Join(dir, "other.json"), entry: true, comparison));

            // A name that differs only in case is the list where the folder ignores case, and a new file where it does not
            string variant = Path.Join(dir, "FED.nwl");
            Assert.Equal(File.Exists(variant), NwcIO.Cli.Program.WouldReplace(list, full, variant, entry: true, comparison));

            if (OperatingSystem.IsWindows())
            {
                // A Windows folder made case-sensitive, where the system allows it: the variant is a new file there
                string sensitive = Path.Join(dir, "sensitive");
                Directory.CreateDirectory(sensitive);
                if (!TryMakeCaseSensitive(sensitive)) return;
                WriteModel(Path.Join(sensitive, "a.nwc"));
                string caseList = Path.Join(sensitive, "fed.nwl");
                File.WriteAllText(caseList, "a.nwc\n");
                var (exit, stdout, err) = Run([caseList, Path.Join(sensitive, "FED.nwl")]);
                Assert.True(exit == 0, stdout + err);
                Assert.Equal("a.nwc\n", File.ReadAllText(caseList));

                // A hard link whose name differs only in case is another entry: JSON replaces it and leaves the list
                File.Delete(Path.Join(sensitive, "FED.nwl"));
                if (!TryHardLink(caseList, Path.Join(sensitive, "FED.nwl"))) return;
                var (linked, linkedOut, linkedErr) = Run([caseList, Path.Join(sensitive, "FED.nwl")]);
                Assert.True(linked == 0, linkedOut + linkedErr);
                Assert.Equal("a.nwc\n", File.ReadAllText(caseList));
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void NwlInput_RefusesAJsonOutputThatIsTheTargetOfTheSymbolicLinkItWasOpenedBy()
    {
        // JSON replaces the entry it names: the link the list was opened by, a link it goes through and the target are
        // each an entry of that list, even when the list has another hard link, while the other hard link is another
        // entry and is written
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            string list = Path.Join(dir, "fed.nwl");
            File.WriteAllText(list, "a.nwc\n");
            string other = Path.Join(dir, "other.nwl");
            if (!TryHardLink(list, other)) return;
            string view = Path.Join(dir, "view.nwl");
            string mid = Path.Join(dir, "mid.nwl");
            try
            {
                File.CreateSymbolicLink(mid, "fed.nwl");
                File.CreateSymbolicLink(view, "mid.nwl");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return; // this account may not make symbolic links
            }

            foreach (string output in new[] { list, mid, view })
            {
                var (exit, _, err) = Run([view, output]);
                Assert.Equal(1, exit);
                Assert.Contains("would replace it", err, StringComparison.Ordinal);
                Assert.Equal("a.nwc\n", File.ReadAllText(view));
                Assert.NotNull(new FileInfo(view).LinkTarget);
                Assert.NotNull(new FileInfo(mid).LinkTarget);
            }

            var (ok, okOut, okErr) = Run([view, other]);
            Assert.True(ok == 0, okOut + okErr);
            Assert.Equal("a.nwc\n", File.ReadAllText(view));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }


    [Fact]
    public void NwlInput_RefusesAJsonOutputThatIsTheListALinkReachesThroughALinkedFolder()
    {
        // A list linked as "../list.nwl" from a folder reached through a link to it is read from the real parent folder,
        // so a JSON output naming that list is refused
        if (OperatingSystem.IsWindows()) return;
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        string sub = Path.Join(dir, "real", "sub");
        Directory.CreateDirectory(sub);
        try
        {
            string real = Path.Join(dir, "real");
            WriteModel(Path.Join(real, "a.nwc"));
            WriteModel(Path.Join(sub, "a.nwc")); // where the entry is found whichever folder it is read from
            string list = Path.Join(real, "list.nwl");
            File.WriteAllText(list, "a.nwc\n");
            Directory.CreateSymbolicLink(Path.Join(dir, "dirlink"), Path.Join("real", "sub"));
            File.CreateSymbolicLink(Path.Join(sub, "view.nwl"), Path.Join("..", "list.nwl"));
            string view = Path.Join(dir, "dirlink", "view.nwl");

            var (exit, _, err) = Run([view, list]);
            Assert.Equal(1, exit);
            Assert.Contains("would replace it", err, StringComparison.Ordinal);
            Assert.Equal("a.nwc\n", File.ReadAllText(list));

            var (ok, okOut, okErr) = Run([view, Path.Join(dir, "out.json")]);
            Assert.True(ok == 0, okOut + okErr);
            Assert.Equal("a.nwc\n", File.ReadAllText(list));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
    [Fact]
    public void NwlInput_RefusesOnWindowsAnObjOutputEndingInADotWhoseMaterialLibraryHoldsTheList()
    {
        // Windows drops the dot that ends "out.obj.", so the exporter writes out.mtl, which here holds the list in a stream
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            string mtl = Path.Join(dir, "out.mtl");
            File.WriteAllText(mtl, "");
            string list = mtl + ":list.nwl";
            try
            {
                File.WriteAllText(list, "a.nwc\n");
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
            {
                return; // this file system has no named streams
            }

            foreach (string output in new[] { "out.obj", "out.obj." })
            {
                var (exit, _, err) = Run([list, "-", "--obj", Path.Join(dir, output)]);
                Assert.Equal(1, exit);
                Assert.Contains("would replace it", err, StringComparison.Ordinal);
                Assert.Equal("", File.ReadAllText(mtl));
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void NwlInput_RefusesAnObjOutputWhoseMaterialLibraryIsTheList()
    {
        // The list is a link to the .mtl that an OBJ export writes beside its output
        if (OperatingSystem.IsWindows()) return;
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            string mtl = Path.Join(dir, "out.mtl");
            File.WriteAllText(mtl, "a.nwc\n");
            string list = Path.Join(dir, "list.nwl");
            File.CreateSymbolicLink(list, "out.mtl");

            foreach (string[] args in new[] { new[] { list, Path.Join(dir, "out.obj") }, [list, "-", "--obj", Path.Join(dir, "out.obj")] })
            {
                var (exit, _, err) = Run(args);
                Assert.Equal(1, exit);
                Assert.Contains("would replace it", err, StringComparison.Ordinal);
                Assert.Equal("a.nwc\n", File.ReadAllText(mtl));
            }

            var (ok, okOut, okErr) = Run([list, Path.Join(dir, "other.obj")]);
            Assert.True(ok == 0, okOut + okErr);
            Assert.Equal("a.nwc\n", File.ReadAllText(mtl));

            // --obj writes OBJ whatever the name, and --glb writes no material library whatever the name
            var (mesh, _, meshErr) = Run([list, "-", "--obj", Path.Join(dir, "out.mesh")]);
            Assert.Equal(1, mesh);
            Assert.Contains("would replace it", meshErr, StringComparison.Ordinal);
            Assert.Equal("a.nwc\n", File.ReadAllText(mtl));
            var (glb, glbOut, glbErr) = Run([list, "-", "--glb", Path.Join(dir, "out.obj")]);
            Assert.True(glb == 0, glbOut + glbErr);
            Assert.Equal("a.nwc\n", File.ReadAllText(mtl));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void NwlInput_RefusesAnOutputThatIsTheListSpelledThroughALinkAndDotDot()
    {
        // .NET folds "link/.." as it is spelled before it opens a path, so "link/../list.nwl" is the list beside the link,
        // whatever folder the link leads to
        if (OperatingSystem.IsWindows()) return;
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "target", "child"));
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            string list = Path.Join(dir, "list.nwl");
            File.WriteAllText(list, "a.nwc\n");
            Directory.CreateSymbolicLink(Path.Join(dir, "link"), Path.Join("target", "child"));
            string spelled = Path.Join(dir, "link", "..", "list.nwl");

            foreach (string[] args in new[] { new[] { list, spelled }, [list, "-", "--nwc", spelled], [spelled, list] })
            {
                var (exit, _, _) = Run(args);
                Assert.Equal(1, exit);
                Assert.Equal("a.nwc\n", File.ReadAllText(list));
                Assert.False(File.Exists(Path.Join(dir, "target", "list.nwl")));
            }

            // An output that is a link to "link/../list.nwl": the system reaches target/list.nwl through it, but a writer
            // that writes into the file writes the list, so it is refused with and without a file at target/list.nwl
            string other = Path.Join(dir, "target", "list.nwl");
            foreach (bool otherExists in new[] { false, true })
            {
                if (otherExists) File.WriteAllText(other, "other\n");
                foreach (string name in new[] { "out.nwc", "out.glb" })
                {
                    string output = Path.Join(dir, name);
                    File.CreateSymbolicLink(output, Path.Join("link", "..", "list.nwl"));
                    foreach (string[] args in new[] { new[] { list, output }, [list, "-", "--glb", output] })
                    {
                        var (exit, _, err) = Run(args);
                        Assert.Equal(1, exit);
                        Assert.Contains("would replace it", err, StringComparison.Ordinal);
                        Assert.Equal("a.nwc\n", File.ReadAllText(list));
                    }

                    File.Delete(output);
                }

                Assert.Equal(otherExists, File.Exists(other));
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void WithoutStream_NamesTheEntryThatHoldsANamedStream()
    {
        Assert.Equal("host.json", NwcIO.Internal.IO.FileSystemEntry.WithoutStream("host.json:list.nwl"));
        Assert.Equal("host.json", NwcIO.Internal.IO.FileSystemEntry.WithoutStream("host.json::$DATA"));
        Assert.Equal("a.nwl", NwcIO.Internal.IO.FileSystemEntry.WithoutStream("a.nwl"));
    }

    [Fact]
    public void NwlInput_RefusesAJsonOutputThatIsTheFileHoldingTheListInANamedStream()
    {
        // Replacing the entry of the file that holds the list in one of its streams would lose the list at its path, even
        // with another hard link to that file; a JSON output at the other link is written and leaves the list as it is
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            string host = Path.Join(dir, "host.json");
            File.WriteAllText(host, "{}");
            string list = host + ":list.nwl";
            try
            {
                File.WriteAllText(list, "a.nwc\n");
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
            {
                return; // this file system has no named streams
            }

            string other = Path.Join(dir, "other.json");
            if (!TryHardLink(host, other)) return;

            var (exit, _, err) = Run([list, host]);
            Assert.Equal(1, exit);
            Assert.Contains("would replace it", err, StringComparison.Ordinal);
            Assert.Equal("a.nwc\n", File.ReadAllText(list));

            var (ok, okOut, okErr) = Run([list, other]);
            Assert.True(ok == 0, okOut + okErr);
            Assert.Equal("a.nwc\n", File.ReadAllText(list));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Identity_IsNoneWhereTheFileNumberNamesNoOneFile()
    {
        // A volume that gives every file the number 0, or the invalid file ID, would make every file one file
        Assert.Null(NwcIO.Internal.IO.FileSystemEntry.Usable((7, 0, 1)));
        Assert.Null(NwcIO.Internal.IO.FileSystemEntry.Usable((7, ulong.MaxValue, 1)));
        Assert.Null(NwcIO.Internal.IO.FileSystemEntry.Usable(null));
        Assert.Equal((7UL, 42UL, 2UL), NwcIO.Internal.IO.FileSystemEntry.Usable((7, 42, 2)));
    }

    [Fact]
    public void ExtendedPath_SpellsALongPathInTheExtendedForm()
    {
        string folder = string.Concat(Enumerable.Repeat(@"\folder-name", 25));
        Assert.Equal(@"C:\short\a.nwl", NwcIO.Internal.IO.FileSystemEntry.ExtendedPath(@"C:\short\a.nwl"));
        Assert.Equal(@"\\?\C:" + folder + @"\a.nwl", NwcIO.Internal.IO.FileSystemEntry.ExtendedPath(@"C:" + folder + @"\a.nwl"));
        Assert.Equal(@"\\?\UNC\server\share" + folder + @"\a.nwl", NwcIO.Internal.IO.FileSystemEntry.ExtendedPath(@"\\server\share" + folder + @"\a.nwl"));
        Assert.Equal(@"\\?\C:" + folder, NwcIO.Internal.IO.FileSystemEntry.ExtendedPath(@"\\?\C:" + folder));
        Assert.Equal(@"\\.\C:" + folder, NwcIO.Internal.IO.FileSystemEntry.ExtendedPath(@"\\.\C:" + folder));
    }

    [Fact]
    public void NwlInput_RefusesAnOutputThatIsAHardLinkToAListWithALongPath()
    {
        string dir = Path.GetFullPath(Path.Join(Path.GetTempPath(), "cli-long-" + Guid.NewGuid().ToString("N"), string.Concat(Enumerable.Repeat("folder-name/", 25))));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            string list = Path.Join(dir, "fed.nwl");
            File.WriteAllText(list, "a.nwc\n");
            Assert.True(list.Length > 300);
            Assert.NotNull(NwcIO.Cli.Program.FileIdentity(list));
            byte[] before = File.ReadAllBytes(list);
            string link = Path.Join(dir, "link.nwf.xml");
            if (!TryHardLink(list, link)) return;

            var (exit, _, err) = Run([list, Path.Join(dir, "out.glb"), "--nwf-xml", link]);
            Assert.Equal(1, exit);
            Assert.Contains("would replace it", err, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllBytes(list));
        }
        finally
        {
            Directory.Delete(Path.Join(Path.GetTempPath(), Path.GetRelativePath(Path.GetTempPath(), dir).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0]), true);
        }
    }

    [Fact]
    public void IsSameEntry_TellsTheSameEntryFromAnotherLinkToTheFile()
    {
        string dir = Path.Join(Path.GetTempPath(), "cli-entry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "other"));
        try
        {
            string file = Path.Join(dir, "a.nwl");
            File.WriteAllText(file, "a");
            Assert.True(NwcIO.Cli.Program.IsSameEntry(file, file));
            Assert.True(NwcIO.Cli.Program.IsSameEntry(file, Path.Join(dir, "other", "..", "a.nwl")));
            if (!OperatingSystem.IsWindows() && Directory.Exists("/proc/self/root"))
                Assert.True(NwcIO.Cli.Program.IsSameEntry(file, "/proc/self/root" + Path.GetFullPath(file)));

            // Another link to the file, in the same folder or another, is another entry
            if (!TryHardLink(file, Path.Join(dir, "b.nwl")) || !TryHardLink(file, Path.Join(dir, "other", "a.nwl"))) return;
            Assert.True(NwcIO.Cli.Program.IsSameEntry(file, file));
            Assert.False(NwcIO.Cli.Program.IsSameEntry(file, Path.Join(dir, "b.nwl")));
            Assert.False(NwcIO.Cli.Program.IsSameEntry(file, Path.Join(dir, "other", "a.nwl")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void NwlInput_RefusesAJsonOutputThatNamesTheListThroughAShare()
    {
        // \\localhost\C$ names the same folder as C:\ by a spelling that is not rewritten to it
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.GetFullPath(Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            string list = Path.Join(dir, "fed.nwl");
            File.WriteAllText(list, "a.nwc\n");
            byte[] before = File.ReadAllBytes(list);
            string share = $@"\\localhost\{char.ToUpperInvariant(list[0])}$\{list[3..]}";
            if (!File.Exists(share)) return; // no administrative share on this machine

            foreach (string[] args in new[] { new[] { share, list }, new[] { list, share } })
            {
                var (exit, _, err) = Run(args);
                Assert.Equal(1, exit);
                Assert.Contains("would replace it", err, StringComparison.Ordinal);
                Assert.Equal(before, File.ReadAllBytes(list));
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void NwlInput_RefusesAJsonOutputThatNamesTheListByItsShortName()
    {
        // The list has another hard link, so its long and short names are one entry of a file with two links
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.GetFullPath(Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            string list = Path.Join(dir, "federation-list.nwl");
            File.WriteAllText(list, "a.nwc\n");
            if (!TryHardLink(list, Path.Join(dir, "copy.nwl")) || ShortPaths.Of(list) is not { } shortName) return;
            Assert.Equal("federation-list.nwl", NwcIO.Internal.IO.FileSystemEntry.EntryName(shortName));
            Assert.Equal("copy.nwl", NwcIO.Internal.IO.FileSystemEntry.EntryName(Path.Join(dir, "copy.nwl")));
            byte[] before = File.ReadAllBytes(list);

            foreach (string[] args in new[] { new[] { list, @"\\?\" + shortName }, new[] { @"\\?\" + shortName, list }, new[] { list, shortName } })
            {
                var (exit, _, err) = Run(args);
                Assert.Equal(1, exit);
                Assert.Contains("would replace it", err, StringComparison.Ordinal);
                Assert.Equal(before, File.ReadAllBytes(list));
                Assert.Single(NwcAssembly.OpenNwl(list).Models);
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void NwlInput_RefusesAJsonOutputThatNamesTheListThroughProcRoot()
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists("/proc/self/root")) return;
        string dir = Path.GetFullPath(Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            string list = Path.Join(dir, "fed.nwl");
            File.WriteAllText(list, "a.nwc\n");
            byte[] before = File.ReadAllBytes(list);
            var (exit, _, err) = Run([list, "/proc/self/root" + list]);
            Assert.Equal(1, exit);
            Assert.Contains("would replace it", err, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllBytes(list));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void IsSameFile_IgnoresWhoElseHasTheFileOpen()
    {
        string dir = Path.Join(Path.GetTempPath(), "cli-same-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Join(dir, "a.txt");
            File.WriteAllText(file, "a");
            string link = Path.Join(dir, "link.txt");
            if (!TryHardLink(file, link)) return;
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                Assert.True(NwcIO.Cli.Program.IsSameFile(file, link));
            }

            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(NwcIO.Cli.Program.IsSameFile(file, Path.Join(dir, "missing.txt")));
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void IsSameFile_TellsAHardLinkFromACopy()
    {
        string dir = Path.Join(Path.GetTempPath(), "cli-same-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Join(dir, "a.txt");
            File.WriteAllText(file, "a");
            string copy = Path.Join(dir, "copy.txt");
            File.Copy(file, copy);
            Assert.False(NwcIO.Cli.Program.IsSameFile(file, copy));
            Assert.False(NwcIO.Cli.Program.IsSameFile(file, Path.Join(dir, "missing.txt")));
            string link = Path.Join(dir, "link.txt");
            if (!TryHardLink(file, link)) return;
            Assert.True(NwcIO.Cli.Program.IsSameFile(file, link));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void NwlInput_RefusesAnOutputThatNamesTheListThroughItsVolume()
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            string list = Path.GetFullPath(Path.Join(dir, "fed.nwl"));
            File.WriteAllText(list, "a.nwc\n");
            byte[] before = File.ReadAllBytes(list);
            string volume = NwcIO.Cli.Program.CanonicalPath(list);
            Assert.StartsWith(@"\\?\Volume{", volume, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(volume)); // the volume spelling names the very file

            foreach (string[] args in new[] { new[] { list, volume }, new[] { volume, list }, new[] { list, "--scene", volume } })
            {
                var (exit, _, err) = Run(args);
                Assert.Equal(1, exit);
                Assert.Contains("would replace it", err, StringComparison.Ordinal);
                Assert.Equal(before, File.ReadAllBytes(list));
            }

            Assert.Equal(volume, NwcIO.Cli.Program.CanonicalPath(@"\\?\" + list), StringComparer.OrdinalIgnoreCase);
            Assert.Equal(volume, NwcIO.Cli.Program.CanonicalPath(volume), StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void NwlInput_SaysThatANativeEntryHasNoCacheBesideIt()
    {
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            File.WriteAllBytes(Path.Join(dir, "b.rvt"), [1, 2, 3]);
            string list = Path.Join(dir, "fed.nwl");
            File.WriteAllText(list, "a.nwc\nb.rvt\n");

            foreach (string[] args in new[] { new[] { list, Path.Join(dir, "out.glb") }, new[] { list, Path.Join(dir, "out.glb"), "--report" } })
            {
                var (exit, stdout, err) = Run(args);
                Assert.True(exit == 0, stdout + err);
                Assert.Contains("'b.rvt' was not read from", err, StringComparison.Ordinal);
                Assert.Contains("which does not exist beside the native file", err, StringComparison.Ordinal);
                Assert.DoesNotContain("skipped unsupported reference (not .nwc/.nwd): 'b.rvt'", err, StringComparison.Ordinal);
            }

            // A native file whose name starts with a nested list's name and the words of the cache warning explains only
            // itself: the nested list is still reported as skipped
            const string lookalike = "nested.nwl' was not read from 'x.rvt";
            File.WriteAllBytes(Path.Join(dir, lookalike), [1, 2, 3]);
            File.WriteAllText(list, $"a.nwc\nnested.nwl\n{lookalike}\n");
            foreach (string[] args in new[] { new[] { list, Path.Join(dir, "out.glb") }, new[] { list, Path.Join(dir, "out.glb"), "--report" } })
            {
                var (exit, stdout, err) = Run(args);
                Assert.True(exit == 0, stdout + err);
                Assert.Contains($"'{lookalike}' was not read from", err, StringComparison.Ordinal);
                Assert.Contains("skipped unsupported reference (not .nwc/.nwd): 'nested.nwl'", err, StringComparison.Ordinal);
                Assert.DoesNotContain($"skipped unsupported reference (not .nwc/.nwd): '{lookalike}'", err, StringComparison.Ordinal);
            }

            // With nothing else listed, the error gives that reason too, with and without the report
            File.WriteAllText(list, "b.rvt\n");
            foreach (string[] args in new[] { new[] { list }, new[] { list, "--report" } })
            {
                var (exit, _, err) = Run(args);
                Assert.Equal(2, exit);
                Assert.Contains("which does not exist beside the native file", err, StringComparison.Ordinal);
                Assert.DoesNotContain("Skipped unsupported NWL entry", err, StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void NwlInput_SaysWhyNoListedModelLoaded()
    {
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // b.nwc records test.rvt, so it is no cache of b.rvt, and nothing else is listed
            WriteModel(Path.Join(dir, "b.nwc"));
            string list = Path.Join(dir, "fed.nwl");
            File.WriteAllText(list, "b.rvt\n");

            foreach (string[] args in new[] { new[] { list }, new[] { list, "--report" } })
            {
                var (exit, _, err) = Run(args);
                Assert.Equal(2, exit);
                Assert.Contains("which was made from 'test.rvt'", err, StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void NwlInput_ReadsAFolderNamedLikeAListAsAFolder()
    {
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        string folder = Path.Join(dir, "models.nwl");
        Directory.CreateDirectory(folder);
        try
        {
            WriteModel(Path.Join(folder, "a.nwc"));
            string output = Path.Join(dir, "out.glb");

            var (exit, stdout, err) = Run([folder, output]);

            Assert.True(exit == 0, stdout + err);
            Assert.True(File.Exists(output), stdout + err);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void NwlInput_NamesTheCacheThatKeptANativeEntryOut()
    {
        string dir = Path.Join(Path.GetTempPath(), "cli-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            WriteModel(Path.Join(dir, "a.nwc"));
            // b.nwc records test.rvt, so it is no cache of b.rvt
            WriteModel(Path.Join(dir, "b.nwc"));
            string list = Path.Join(dir, "fed.nwl");
            File.WriteAllText(list, "a.nwc\nb.rvt\n");

            var (exit, stdout, err) = Run([list]);

            Assert.True(exit == 0, stdout + err);
            Assert.Contains("'b.rvt' was not read from", err, StringComparison.Ordinal);
            Assert.Contains("which was made from 'test.rvt'", err, StringComparison.Ordinal);
            Assert.DoesNotContain("not .nwc/.nwd", err, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

[CollectionDefinition("Working directory", DisableParallelization = true)]
public sealed class WorkingDirectoryTests;

[Collection("Working directory")]
public class CliDashOutputTests
{
    [Fact]
    public void NwlInput_TakesADashForAnOutputFlagAsAFileName()
    {
        // Only the positional output writes to standard output for "-"; --nwf-xml - writes a file named "-", which
        // is refused when it is the list by another link
        string dir = Path.Join(Path.GetTempPath(), "cli-dash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string previous = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = dir;
            CliArgumentValidationTests.WriteModelFile(Path.Join(dir, "a.nwc"));
            string list = Path.Join(dir, "fed.nwl");
            File.WriteAllText(list, "a.nwc\n");
            byte[] before = File.ReadAllBytes(list);
            if (!CliArgumentValidationTests.TryHardLink(list, Path.Join(dir, "-"))) return;

            var (exit, _, err) = CliArgumentValidationTests.RunCli([list, Path.Join(dir, "out.glb"), "--nwf-xml", "-"]);
            Assert.Equal(1, exit);
            Assert.Contains("would replace it", err, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllBytes(list));
        }
        finally
        {
            Environment.CurrentDirectory = previous;
            Directory.Delete(dir, true);
        }
    }
}
