using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public class AssemblyTests
{
    [Fact]
    public void ToNwfManifest_StreamOpenedModelsFallBackToSourcePaths()
    {
        using var firstStream = new MemoryStream();
        using var secondStream = new MemoryStream();
        CreateComponentModel("Original-A.rvt", 1, 0).Save(firstStream);
        CreateComponentModel("Original-B.ifc", 2, 10).Save(secondStream);
        firstStream.Position = 0;
        secondStream.Position = 0;
        var first = NwcDocument.Open(firstStream);
        var second = NwcDocument.Open(secondStream);
        var assembly = NwcAssembly.Create("Federation", first, second);

        var manifest = assembly.ToNwfManifest();

        Assert.Collection(manifest.ModelPaths,
            path => Assert.Equal("Original-A.rvt", path),
            path => Assert.Equal("Original-B.ifc", path));
        Assert.Equal(assembly.Models.Count, manifest.ModelPaths.Count);
    }

    [Fact]
    public void SaveNwf_UsesLoadedCachePathsRelativeToManifest()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nwcio-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var first = Path.Combine(directory, "A.nwc");
            var second = Path.Combine(directory, "B.nwd");
            CreateComponentModel("Original-A.rvt", 1, 0).Save(first);
            CreateComponentModel("Original-B.ifc", 2, 10).Save(second);
            var assembly = NwcAssembly.Create("Federation", NwcDocument.Open(first), NwcDocument.Open(second));

            Assert.Equal(new[] { first, second }, assembly.ToNwfManifest().ModelPaths);
            var path = Path.Combine(directory, "manifests", "project.nwf.xml");
            assembly.SaveNwf(path);
            var manifest = Model.Clash.NwcNwfManifest.Open(path);
            Assert.Equal(new[] { Path.Combine("..", "A.nwc"), Path.Combine("..", "B.nwd") }, manifest.ModelPaths);
            foreach (var modelPath in manifest.ModelPaths)
            {
                var reopened = NwcDocument.Open(Path.Combine(Path.GetDirectoryName(path)!, modelPath));
                Assert.Single(reopened.Meshes);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ToNwfManifest_CopiesAssemblySetsAndModelAppearanceRules()
    {
        var first = CreateComponentModel("A.rvt", 1, 0);
        var second = CreateComponentModel("B.rvt", 2, 10);
        first.AppearanceProfiler = new Model.Appearance.NwcAppearanceProfiler();
        second.AppearanceProfiler = new Model.Appearance.NwcAppearanceProfiler();
        var ruleA = new Model.Appearance.NwcAppearanceRule { Name = "A" };
        var ruleB = new Model.Appearance.NwcAppearanceRule { Name = "B" };
        first.AppearanceProfiler.Rules.Add(ruleA);
        second.AppearanceProfiler.Rules.Add(ruleB);
        var assembly = NwcAssembly.Create("Federation", first, second);
        var selection = new Model.Sets.NwcSelectionSet("Selected", [1]);
        assembly.SelectionSets.Add(selection);

        var manifest = assembly.ToNwfManifest();

        Assert.Same(selection, Assert.Single(manifest.Sets));
        Assert.Equal(new[] { ruleA, ruleB }, manifest.AppearanceProfiler.Rules);
        Assert.Equal(assembly.SavedViewpoints, manifest.SavedViewpoints);
        Assert.Equal(new[] { first.FileInfo.SourcePath, second.FileInfo.SourcePath }, manifest.ModelPaths);
    }

    [Fact]
    public void Create_CombinesMultipleDocumentsIntoFederatedAssembly()
    {
        var meshA = new NwcMesh
        {
            Id = 1,
            Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
            Indices = [0, 1, 2],
            BoundingBox = new BoundingBox3d(new(0, 0, 0), new(1, 1, 0)),
        };

        var meshB = new NwcMesh
        {
            Id = 2,
            Vertices = [new(10, 0, 0), new(11, 0, 0), new(10, 1, 0)],
            Indices = [0, 1, 2],
            BoundingBox = new BoundingBox3d(new(10, 0, 0), new(11, 1, 0)),
        };

        var docA = CreateMockDocument("Model_A.rvt", [meshA]);
        var docB = CreateMockDocument("Model_B.rvt", [meshB]);

        var assembly = NwcAssembly.Create("FederatedCampus", docA, docB);

        Assert.Equal("FederatedCampus", assembly.Name);
        Assert.Equal(2, assembly.Models.Count);
        Assert.Equal(2, assembly.AllMeshes.Count);
        Assert.Equal(2, assembly.RootNode.Children.Count);

        // Overall bounds should encompass both meshes from X=0 to X=11
        Assert.Equal(0.0, assembly.BoundingBox.Min.X);
        Assert.Equal(11.0, assembly.BoundingBox.Max.X);

        // BVH Spatial index on assembly
        var hits = assembly.SpatialIndex.QueryBox(new BoundingBox3d(new(9, -1, -1), new(12, 2, 1)));
        Assert.Single(hits);
        Assert.Equal(2, hits[0].Id);
    }

    [Fact]
    public void FindClashes_DetectsInterferingMeshes()
    {
        // Two meshes in different documents occupying the same volume [0, 1]^3
        var meshA = new NwcMesh
        {
            Id = 10,
            Vertices = [new(0, 0, 0), new(2, 0, 0), new(0, 2, 0)],
            Indices = [0, 1, 2],
            BoundingBox = new BoundingBox3d(new(0, 0, 0), new(2, 2, 0)),
        };

        var meshB = new NwcMesh
        {
            Id = 20,
            Vertices = [new(1, 1, 0), new(3, 1, 0), new(1, 3, 0)],
            Indices = [0, 1, 2],
            BoundingBox = new BoundingBox3d(new(1, 1, 0), new(3, 3, 0)),
        };

        var docA = CreateMockDocument("Architecture.rvt", [meshA]);
        var docB = CreateMockDocument("Structure.rvt", [meshB]);

        var assembly = NwcAssembly.Create("Coordination", docA, docB);

        var clashes = assembly.FindClashes();

        Assert.Single(clashes);
        var clash = clashes[0];
        Assert.Equal(10, clash.MeshA.Id);
        Assert.Equal(20, clash.MeshB.Id);
        // Overlap box should be [1, 2] in X and Y
        Assert.Equal(1.0, clash.IntersectionBox.Min.X);
        Assert.Equal(2.0, clash.IntersectionBox.Max.X);
    }

    [Theory]
    [InlineData(0.0005, 0.001, 1)]
    [InlineData(0.0005, 0.0, 0)]
    public void FindClashes_ToleranceReportsNearMissAtTheGap(double gap, double tolerance, int expected)
    {
        var meshA = new NwcMesh
        {
            Id = 10,
            Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 1)],
            Indices = [0, 1, 2],
            BoundingBox = new BoundingBox3d(new(0, 0, 0), new(1, 1, 1)),
        };
        var meshB = new NwcMesh
        {
            Id = 20,
            Vertices = [new(0, 0, 1 + gap), new(1, 0, 1 + gap), new(0, 1, 2)],
            Indices = [0, 1, 2],
            BoundingBox = new BoundingBox3d(new(0, 0, 1 + gap), new(1, 1, 2)),
        };

        var assembly = NwcAssembly.Create("Coordination", CreateMockDocument("A.rvt", [meshA]), CreateMockDocument("B.rvt", [meshB]));

        var clashes = assembly.FindClashes(tolerance);

        Assert.Equal(expected, clashes.Count);
        if (expected == 1)
        {
            Assert.Equal(1 + gap / 2, clashes[0].IntersectionBox.Center.Z, 9); // middle of the gap, not of the element centres
        }
    }

    private static NwcDocument CreateMockDocument(string sourceName, IReadOnlyList<NwcMesh> meshes)
    {
        // Synthetic minimal container with PartitionHeader
        using var ms = new MemoryStream();
        ms.Write("#LcUStream-V1.1 binary double release C lichunk-008\n"u8);

        // Zlib stream containing PartitionHeader
        using var zlibMs = new MemoryStream();
        using (var deflater = new System.IO.Compression.ZLibStream(zlibMs, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
        {
            using var w = new BinaryWriter(deflater);
            w.Write((long)7);
            byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(sourceName);
            w.Write(nameBytes.Length);
            w.Write(nameBytes);
            w.Write(-1);
            w.Write((long)1692371995); // timestamp
            w.Write((long)1024);       // length
            byte[] pluginBytes = System.Text.Encoding.UTF8.GetBytes("LcNwcLoaderPlugin:mock");
            w.Write(pluginBytes.Length);
            w.Write(pluginBytes);
        }

        ms.Write(zlibMs.ToArray());
        byte[] containerBytes = ms.ToArray();

        string tempPath = Path.Combine(Path.GetTempPath(), $"mock_{Guid.NewGuid():N}.nwc");
        try
        {
            File.WriteAllBytes(tempPath, containerBytes);
            var doc = NwcDocument.Open(tempPath, new NwcReaderOptions { ReadMeshes = false });

            // Assign the meshes to the mock document via reflection or custom assembly creation
            var prop = typeof(NwcDocument).GetProperty(nameof(NwcDocument.Meshes));
            var backingField = typeof(NwcDocument).GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .FirstOrDefault(f => f.Name.Contains("Meshes", StringComparison.OrdinalIgnoreCase));
            if (backingField is not null)
            {
                backingField.SetValue(doc, meshes);
            }

            return doc;
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void Create_OverlappingMeshIds_MapsMeshesToSourceModels()
    {
        var first = CreateComponentModel("A.nwc", 0, 0);
        var second = CreateComponentModel("B.nwc", 0, 20);

        var assembly = NwcAssembly.Create("Fed", first, second);

        var meshA = Assert.Single(first.Meshes);
        var meshB = Assert.Single(second.Meshes);
        Assert.Equal(0, assembly.GetModelIndex(meshA));
        Assert.Equal(1, assembly.GetModelIndex(meshB));
        Assert.Same(first, assembly.GetModelOf(meshA));
        Assert.Same(second, assembly.GetModelOf(meshB));
        Assert.Equal(-1, assembly.GetModelIndex(new NwcMesh { Id = 99, Vertices = [], Indices = [] }));
        Assert.Null(assembly.GetModelOf(new NwcMesh { Id = 99, Vertices = [], Indices = [] }));

        // The synthetic assembly root and fallback model nodes use negative ids,
        // so they cannot collide with document roots (id 0).
        Assert.Equal(-1, assembly.RootNode.Id);
        Assert.All(assembly.RootNode.Children, node =>
            Assert.True(node.Id < 0, $"Synthetic node id {node.Id} must not collide with a document root."));
    }

    [Fact]
    public void SaveObj_PrefixesObjectNamesWithSourceModelWhenMeshIdsRepeat()
    {
        var assembly = NwcAssembly.Create("Fed",
            CreateComponentModel("A.nwc", 0, 0),
            CreateComponentModel("B.nwc", 0, 20));
        string path = Path.Combine(Path.GetTempPath(), "nwcio-asm-" + Guid.NewGuid().ToString("N") + ".obj");
        try
        {
            assembly.SaveObj(path);

            string obj = File.ReadAllText(path);
            Assert.Contains("o M1_A/Mesh_0", obj);
            Assert.Contains("o M2_B/Mesh_0", obj);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static NwcDocument CreateTreeModel(string sourcePath, double x, string layerName, bool withSet = false)
    {
        var root = new NwcNode { Id = 0, Name = Path.GetFileNameWithoutExtension(sourcePath), Class = "Model" };
        root.Children.Add(new NwcNode { Id = 1, Name = layerName, Class = "LcRevitLayer" });
        var builder = new NwcDocumentBuilder()
            .SetFileInfo(sourcePath, "LcIfcLoader")
            .AddMesh(new NwcMesh
            {
                Id = 0,
                Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
                Indices = [0, 1, 2],
                BoundingBox = new BoundingBox3d(new(0, 0, 0), new(1, 1, 0)),
                Transform = new NwcTransform { Id = 100, Translation = new(x, 0, 0) },
            })
            .AddGuid(Guid.NewGuid())
            .SetRootNode(root);
        if (withSet)
        {
            builder.AddSelectionSet(new Model.Sets.NwcSelectionSet("Own", [1]));
        }
        return builder.Build();
    }

    [Fact]
    public void SaveNwc_KeepsModelTreesTransformsAndAssemblySetsUnderNeutralOrigin()
    {
        var assembly = NwcAssembly.Create("Fed", CreateTreeModel("A.ifc", 0, "Level A"), CreateTreeModel("B.ifc", 20, "Level B"));
        assembly.SelectionSets.Add(new Model.Sets.NwcSelectionSet("Everything") { NodePaths = { "Fed/A" } });
        assembly.TimeLiner = new Model.TimeLiner.NwcTimeLinerSchedule();
        assembly.TimeLiner.Tasks.Add(new Model.TimeLiner.NwcTimeLinerTask("t1", "Pour", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1)));
        string path = Path.Combine(Path.GetTempPath(), "nwcio-asm-" + Guid.NewGuid().ToString("N") + ".nwc");
        try
        {
            assembly.SaveNwc(path);

            var reopened = NwcDocument.Open(path);
            Assert.Equal("LcOpNwcIOAssembly", reopened.FileInfo.LoaderPlugin);
            Assert.Equal("Fed.nwc", reopened.FileInfo.SourcePath);
            Assert.Equal(2, reopened.Meshes.Count);
            Assert.Equal("0,20", string.Join(",", reopened.Meshes.Select(m => m.Transform!.Translation.X)));
            Assert.Equal(2, reopened.Guids.Count);
            Assert.Equal("Fed", reopened.RootNode!.Name);
            Assert.Equal("A,B", string.Join(",", reopened.RootNode.Children.Select(c => c.Name)));
            Assert.Equal("Level A,Level B", string.Join(",", reopened.RootNode.Children.Select(c => Assert.Single(c.Children).Name)));
            var set = Assert.IsType<Model.Sets.NwcSelectionSet>(Assert.Single(reopened.SelectionSets));
            Assert.Equal("Everything", set.Name);
            Assert.Equal("A", Assert.Single(set.ResolveNodes(reopened)).Name);
            Assert.Equal("Pour", Assert.Single(reopened.TimeLiner!.Tasks).Name);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void ToDocument_NumbersTreeUniquelyLeavesAssemblyUntouchedAndSkipsModelSets()
    {
        var first = CreateTreeModel("A.ifc", 0, "Level A", withSet: true);
        var second = CreateTreeModel("B.ifc", 20, "Level B");
        var assembly = NwcAssembly.Create("Fed", first, second);

        var document = assembly.ToDocument();

        var ids = new List<int>();
        void Collect(NwcNode node) { ids.Add(node.Id); node.Children.ForEach(Collect); }
        Collect(document.RootNode!);
        Assert.Equal(Enumerable.Range(0, 5), ids);
        Assert.Equal(-1, assembly.RootNode.Id);
        Assert.Equal(0, second.RootNode!.Id);
        Assert.Empty(document.SelectionSets);
        Assert.Null(document.TimeLiner);
    }

    [Theory]
    [InlineData(NwcLengthUnit.Feet)]
    [InlineData(NwcLengthUnit.Unknown)]
    public void ToDocument_DoesNotAssignOneScaleToDifferentOrUnknownUnits(NwcLengthUnit secondUnit)
    {
        var metric = NwcDocument.Create(fileInfo: new() { LengthUnit = NwcLengthUnit.Meters });
        var other = NwcDocument.Create(fileInfo: new() { LengthUnit = secondUnit });
        Assert.Equal(NwcLengthUnit.Unknown, NwcAssembly.Create("Mixed", metric, other).ToDocument().LengthUnit);
    }

    [Fact]
    public void ToDocument_RemapsUnownedGeometryAndLeavesUnindexedMeshesIndependent()
    {
        static NwcMesh Mesh(int index) => new() { Id = 9, GeometryIndex = index, Vertices = [new(0, 0, 0)], IsPointSet = true, Indices = [] };
        var first = NwcDocument.Create(meshes: [Mesh(42), Mesh(42)]);
        var second = NwcDocument.Create(meshes: [Mesh(42), Mesh(-1)]);

        var meshes = NwcAssembly.Create("Combined", first, second).ToDocument().Meshes;

        Assert.Equal(meshes[0].GeometryIndex, meshes[1].GeometryIndex);
        Assert.NotEqual(meshes[0].GeometryIndex, meshes[2].GeometryIndex);
        Assert.Equal(-1, meshes[3].GeometryIndex);
        Assert.All(meshes, mesh => Assert.Null(mesh.Node));
        Assert.Equal(42, first.Meshes[0].GeometryIndex);
        Assert.Equal(42, second.Meshes[0].GeometryIndex);
    }

    [Fact]
    public void ToDocument_PreservesExplicitNodeVisibility()
    {
        var source = CreateTreeModel("Model.ifc", 0, "Grid");
        var sourceRoot = source.RootNode!;
        sourceRoot.IsHidden = true;
        var sourceChild = Assert.Single(sourceRoot.Children);
        var assembly = NwcAssembly.Create("Fed", source);

        var model = Assert.Single(assembly.ToDocument().RootNode!.Children);
        var child = Assert.Single(model.Children);

        Assert.True(model.IsHidden);
        Assert.False(child.IsHidden);
        Assert.NotSame(sourceRoot, model);
        Assert.NotSame(sourceChild, child);
        Assert.Same(model, child.Parent);
    }

    [Theory]
    [InlineData(256)]
    [InlineData(257)]
    public void OpenManifest_LoadsTheModelsWhateverTheManifestSetsHold(int folderDepth)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CreateComponentModel("A.rvt", 1, 0).Save(Path.Join(dir, "A.nwc"));
            var manifest = new NwcIO.Model.Clash.NwcNwfManifest("Fed");
            manifest.ModelPaths.Add("A.nwc");
            string path = Path.Join(dir, "fed.nwf.xml");
            manifest.Save(path);

            // Selection sets that the model list does not use, nested as deep as the case asks
            string folders = string.Concat(Enumerable.Repeat("<viewfolder name=\"f\" guid=\"00000000-0000-0000-0000-000000000000\">", folderDepth)) +
                string.Concat(Enumerable.Repeat("</viewfolder>", folderDepth));
            var xml = System.Xml.Linq.XDocument.Load(path);
            xml.Root!.Add(System.Xml.Linq.XElement.Parse($"<Sets><exchange><selectionsets>{folders}</selectionsets></exchange></Sets>"));
            xml.Save(path);

            foreach (bool strict in new[] { false, true })
            {
                var assembly = NwcAssembly.OpenManifest(path, new NwcReaderOptions { Strict = strict });
                Assert.Equal(Path.Join(dir, "A.nwc"), Assert.Single(assembly.Models).GetLoadedPath());
            }

            // The full manifest reader still applies the limit
            if (folderDepth > 256)
                Assert.Throws<InvalidDataException>(() => NwcIO.Model.Clash.NwcNwfManifest.Open(path));
            else
                Assert.Equal(256, Depth(Assert.Single(NwcIO.Model.Clash.NwcNwfManifest.Open(path).Sets)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        static int Depth(NwcIO.Model.Sets.NwcSetItem item) =>
            item is NwcIO.Model.Sets.NwcSelectionSetFolder folder ? 1 + folder.Children.Select(Depth).DefaultIfEmpty(0).Max() : 0;
    }

    private static NwcDocument CreateComponentModel(string sourcePath, int meshId, double offsetX, DateTime? sourceTimestampUtc = null)
    {
        return new NwcDocumentBuilder().SetFileInfo(sourcePath, timestampUtc: sourceTimestampUtc)
            .AddMesh(new NwcMesh
            {
                Id = meshId,
                Vertices = [new(offsetX, 0, 0), new(offsetX + 1, 0, 0), new(offsetX, 1, 0)],
                Indices = [0, 1, 2],
                BoundingBox = new BoundingBox3d(new(offsetX, 0, 0), new(offsetX + 1, 1, 0)),
            })
            .Build();
    }

    [Fact]
    public void OpenNwf_MissingXref_AddsDiagnostic()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nwcio-diag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string nwf = Path.Combine(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, Path.Combine(dir, "missing.nwc"));

            var assembly = NwcAssembly.OpenNwf(nwf);

            var diagnostic = Assert.Single(assembly.Diagnostics, d => d.Code == "NwfUnresolvedXref");
            Assert.Equal(NwcDiagnosticSeverity.Warning, diagnostic.Severity);
            Assert.Contains("missing.nwc", diagnostic.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>Checks that one cache found by name was passed over and reported with its path, and returns the warning.</summary>
    private static NwcDiagnostic AssertPassedOver(NwcAssembly assembly, string cache)
    {
        var warning = Assert.Single(assembly.Diagnostics, d => d.Code == "NwfCacheUnreadable");
        Assert.Equal(NwcDiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains($"'{cache}'", warning.Message, StringComparison.Ordinal);
        return warning;
    }

    [Fact]
    public void CacheExplainedXRefs_HoldsOnlySkippedLinksThatACacheWarningExplains()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-explained-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "sub"));
        try
        {
            // Skipped: a native file with no cache, and a native file whose cache beside it is empty
            File.WriteAllBytes(Path.Join(dir, "a.rvt"), [1]);
            File.WriteAllBytes(Path.Join(dir, "d.rvt"), [1]);
            File.WriteAllBytes(Path.Join(dir, "d.nwc"), []);
            // Unresolved: an empty cache with no native file and no other place to look
            File.WriteAllBytes(Path.Join(dir, "b.nwc"), []);
            CreateComponentModel("m.rvt", 1, offsetX: 0).Save(Path.Join(dir, "m.nwc"));
            string nwl = Path.Join(dir, "list.nwl");
            File.WriteAllText(nwl, "a.rvt\nb.rvt\nd.rvt\nm.nwc\n");

            var listed = NwcAssembly.OpenNwl(nwl);
            Assert.Equal(["a.rvt", "d.rvt"], listed.SkippedXRefs.Select(x => x.EffectivePath));
            Assert.Contains(listed.UnresolvedXRefs, x => x.EffectivePath == "b.rvt");
            Assert.Contains(listed.Diagnostics, d => d.Code == "NwfCacheUnreadable" && d.Message.Contains("b.nwc", StringComparison.Ordinal));
            Assert.Equal(listed.SkippedXRefs.ToHashSet(), listed.CacheExplainedXRefs);

            // Loaded: an empty cache at the link's own folder is passed over, and the cache beside the .nwf is read
            File.WriteAllBytes(Path.Join(dir, "sub", "c.nwc"), []);
            CreateComponentModel("c.rvt", 3, offsetX: 0).Save(Path.Join(dir, "c.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, Path.Join(dir, "sub", "c.rvt"));

            var federated = NwcAssembly.OpenNwf(nwf);
            Assert.Contains(federated.Models, model => model.Meshes.Any(mesh => mesh.Id == 3));
            Assert.Contains(federated.Diagnostics, d => d.Code == "NwfCacheUnreadable");
            Assert.Empty(federated.SkippedXRefs);
            Assert.Empty(federated.CacheExplainedXRefs);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwl_LoadsAnEntrySpelledThroughALinkAndDotDotAsTheFileThatIsRead()
    {
        // "link/../model.nwc" opens the model beside the link, as .NET folds it, not the one beside the link's target
        if (OperatingSystem.IsWindows()) return;
        string dir = Path.Join(Path.GetTempPath(), "nwcio-dotdot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "target", "child"));
        try
        {
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "model.nwc"));
            CreateComponentModel("B.rvt", 2, offsetX: 100).Save(Path.Join(dir, "target", "model.nwc"));
            Directory.CreateSymbolicLink(Path.Join(dir, "link"), Path.Join("target", "child"));
            string nwl = Path.Join(dir, "list.nwl");
            File.WriteAllText(nwl, "target/model.nwc\nlink/../model.nwc\n");

            var assembly = NwcAssembly.OpenNwl(nwl);
            Assert.Equal([2, 1], assembly.Models.Select(model => model.Meshes.Single().Id));
            Assert.Empty(assembly.SkippedXRefs);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("model.rvt", false)]
    [InlineData("model.nwc", false)]
    [InlineData("model.rvt", true)]
    [InlineData("model.nwc", true)]
    public void OpenNwfOrNwl_ReadsAModelAfterASkippedLinkToTheSameFile(string modelEntry, bool list)
    {
        // A hard link to the model under another extension is skipped first; the model is still read after it
        string dir = Path.Join(Path.GetTempPath(), "nwcio-skip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string model = Path.Join(dir, "model.nwc");
            CreateComponentModel("model.rvt", 1, offsetX: 0).Save(model);
            if (!CliArgumentValidationTests.TryHardLink(model, Path.Join(dir, "alias.png"))) return;
            NwcAssembly assembly;
            if (list)
            {
                string nwl = Path.Join(dir, "project.nwl");
                File.WriteAllText(nwl, "alias.png\n" + modelEntry + "\n");
                assembly = NwcAssembly.OpenNwl(nwl);
            }
            else
            {
                string nwf = Path.Join(dir, "fed.nwf");
                WriteNwfWithXRefs(nwf, "alias.png", modelEntry);
                assembly = NwcAssembly.OpenNwf(nwf);
            }

            Assert.Equal(model, assembly.Models[^1].GetLoadedPath());
            Assert.Equal("alias.png", Path.GetFileName(Assert.Single(assembly.SkippedXRefs).EffectivePath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwf_LoadsAComponentLinkedByTwoNamesOfOneFileOnce()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string model = Path.Join(dir, "a.nwc");
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(model);
            if (!CliArgumentValidationTests.TryHardLink(model, Path.Join(dir, "b.nwc"))) return;
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "a.nwc", "b.nwc");

            // The federation itself and the one component
            Assert.Equal(2, NwcAssembly.OpenNwf(nwf).Models.Count);

            // Two files with the same content are two components
            File.Delete(Path.Join(dir, "b.nwc"));
            File.Copy(model, Path.Join(dir, "b.nwc"));
            Assert.Equal(3, NwcAssembly.OpenNwf(nwf).Models.Count);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwf_ReportsAFilePassedOverOnceWhenTwoPlacesNameIt()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "Arch"));
        try
        {
            // An absolute link inside the federation folder: its own path and its longest suffix name the same file
            string empty = Path.Join(dir, "Arch", "A.nwc");
            File.WriteAllBytes(empty, []);
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, Path.Join(dir, "Arch", "A.rvt"));

            var assembly = NwcAssembly.OpenNwf(nwf);

            Assert.Equal(Path.Join(dir, "A.nwc"), assembly.Models[^1].GetLoadedPath());
            AssertPassedOver(assembly, empty);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void WriteNwfWithXRefs(string nwfPath, params string[] effectivePaths)
    {
        string table = string.Join(",", effectivePaths.Select(p =>
            "{\"OriginalPath\":\"" + p.Replace('\\', '/') + "\",\"RemappedPath\":\"\"}"));
        string json = "{\"Type\":\"XRefTable\",\"Version\":1,\"SavedFilename\":\"fed.nwf\",\"Table\":[" + table + "]}";
        byte[] xrefStream = System.Text.Encoding.UTF8.GetBytes(json);
        using var fs = File.Create(nwfPath);
        NwcIO.Internal.Container.NwcContainerWriter.Write(fs, [xrefStream]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwf_ResolvesSubfoldersDeduplicatesAndReportsMissing(bool asynchronous)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nwcio-nwf-" + Guid.NewGuid().ToString("N"));
        string archDir = Path.Combine(tempDir, "Arch");
        Directory.CreateDirectory(archDir);
        try
        {
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Combine(archDir, "A.nwc"));
            CreateComponentModel("B.rvt", 2, offsetX: 100).Save(Path.Combine(archDir, "B.nwc"));
            CreateComponentModel("C.rvt", 3, offsetX: 200).Save(Path.Combine(tempDir, "C.nwc"));
            Directory.CreateDirectory(Path.Combine(tempDir, "Textures"));
            File.WriteAllText(Path.Combine(tempDir, "Textures", "tex.png"), "not really a png");

            string nowhere = Path.Combine(tempDir, "nowhere").Replace(@"\", "/");
            string nwfPath = Path.Combine(tempDir, "fed.nwf");
            WriteNwfWithXRefs(
                nwfPath,
                nowhere + "/Arch/A.nwc",            // dead absolute root; subfolder must be kept
                "Arch/B.nwc",                       // relative: resolves against the nwf dir, not CWD
                nowhere + "/Arch/B.nwc",            // same file via a different stored path: dedup
                nowhere + "/flat/C.nwc",            // subfolder missing: bare file-name fallback
                nowhere + "/Mech/D.nwc",            // nowhere to be found: unresolved
                "Textures/tex.png");                // resolves but unsupported: skipped

            var assembly = asynchronous ? await NwcAssembly.OpenNwfAsync(nwfPath) : NwcAssembly.OpenNwf(nwfPath);

            // nwf doc + A, B, C — B must appear once despite two references.
            Assert.Equal(4, assembly.Models.Count);
            Assert.Equal(3, assembly.AllMeshes.Count);
            Assert.Equal(1, assembly.AllMeshes.Count(m => Math.Abs(m.BoundingBox!.Value.Min.X - 0.0) < 1e-6));
            Assert.Equal(1, assembly.AllMeshes.Count(m => Math.Abs(m.BoundingBox!.Value.Min.X - 100.0) < 1e-6));
            Assert.Equal(1, assembly.AllMeshes.Count(m => Math.Abs(m.BoundingBox!.Value.Min.X - 200.0) < 1e-6));

            var unresolved = Assert.Single(assembly.UnresolvedXRefs);
            Assert.EndsWith("Mech/D.nwc", unresolved.EffectivePath);
            var skipped = Assert.Single(assembly.SkippedXRefs);
            Assert.EndsWith("tex.png", skipped.EffectivePath);

            var skippedDiagnostic = Assert.Single(assembly.Diagnostics, d => d.Code == "NwfSkippedXref");
            Assert.Equal(NwcDiagnosticSeverity.Warning, skippedDiagnostic.Severity);
            Assert.Contains("tex.png", skippedDiagnostic.Message, StringComparison.Ordinal);
            Assert.Single(assembly.Diagnostics, d => d.Code == "NwfUnresolvedXref");
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwf_ReadsALinkToANativeFileThroughTheCacheBesideIt(bool asynchronous)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "Arch"));
        try
        {
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            CreateComponentModel("B.rvt", 2, offsetX: 100).Save(Path.Join(dir, "B.nwc"));
            CreateComponentModel("C.dwg", 3, offsetX: 200).Save(Path.Join(dir, "Arch", "C.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(
                nwf,
                "A.rvt",                             // only the cache was copied
                "B.nwc",
                Path.Join(dir, "nowhere").Replace('\\', '/') + "/Arch/C.dwg"); // dead root: the cache keeps its subfolder

            var assembly = asynchronous ? await NwcAssembly.OpenNwfAsync(nwf) : NwcAssembly.OpenNwf(nwf);

            Assert.Equal(
                [nwf, Path.Join(dir, "A.nwc"), Path.Join(dir, "B.nwc"), Path.Join(dir, "Arch", "C.nwc")],
                assembly.Models.Select(model => model.GetLoadedPath()));
            Assert.Empty(assembly.SkippedXRefs);
            Assert.Empty(assembly.UnresolvedXRefs);
            Assert.DoesNotContain(assembly.Diagnostics, d => d.Code.StartsWith("Nwf", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwf_UsesOnlyTheCacheInTheFolderOfAnExistingNativeFile()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "Src"));
        try
        {
            File.WriteAllText(Path.Join(dir, "Src", "A.rvt"), "native");
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "Src/A.rvt");

            var assembly = NwcAssembly.OpenNwf(nwf);

            Assert.Single(assembly.Models);
            Assert.EndsWith("A.rvt", Assert.Single(assembly.SkippedXRefs).EffectivePath);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwf_NeverReadsATextureThroughACacheWithItsName()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Join(dir, "wood.png"), "png");
            CreateComponentModel("wood.rvt", 1, offsetX: 0).Save(Path.Join(dir, "wood.nwc"));
            CreateComponentModel("stone.rvt", 2, offsetX: 100).Save(Path.Join(dir, "stone.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "wood.png", "stone.png");

            var assembly = NwcAssembly.OpenNwf(nwf);

            Assert.Single(assembly.Models);
            Assert.Equal("wood.png", Assert.Single(assembly.SkippedXRefs).EffectivePath);
            Assert.Equal("stone.png", Assert.Single(assembly.UnresolvedXRefs).EffectivePath);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenNwf_SkipsACacheThatWasMadeFromAnotherSource(bool sourcePresent)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            if (sourcePresent)
            {
                File.WriteAllText(Path.Join(dir, "A.rvt"), "native");
                File.SetLastWriteTimeUtc(Path.Join(dir, "A.rvt"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            }
            CreateComponentModel("A.dwg", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            CreateComponentModel("B.rvt", 2, offsetX: 100).Save(Path.Join(dir, "B.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "A.rvt", "B.rvt");

            var assembly = NwcAssembly.OpenNwf(nwf);

            Assert.Equal([nwf, Path.Join(dir, "B.nwc")], assembly.Models.Select(model => model.GetLoadedPath()));
            Assert.Equal("A.rvt", Assert.Single(assembly.SkippedXRefs).EffectivePath);
            var warning = Assert.Single(assembly.Diagnostics, d => d.Code == "NwfCacheSourceMismatch");
            Assert.Contains("A.dwg", warning.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OpenNwf_ChecksACacheFoundByNameBeforeAnyPlacementCallback(bool borrowed, bool matchingSource)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // A model with one placed triangle, whose header records its source file
            var (hierarchy, props) = SyntheticTree.Write(1,
                new TreeNode("A", "Group", Children: [new TreeNode("Block", "Solid", Slots: [new PId(42)])]));
            byte[] fragments = SyntheticFragments.Build(new Frag(2, Vector3d.Zero, -1, 2, 4, Rec: 1));
            byte[] header = SyntheticNwcFile.PartitionHeader(matchingSource ? "C:/old/A.rvt" : "C:/old/A.dwg", 0, "nwexportrevit");
            File.WriteAllBytes(Path.Join(dir, "A.nwc"), SyntheticNwcFile.Build(hierarchy, fragments, [FormatVectors.R1], [120],
                partitionProps: props, extraStreams: [("Header", header)]));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "A.rvt");
            int calls = 0;
            NwcReaderOptions Options() => borrowed
                ? new() { OnBorrowedMeshPlacement = (_, _, _) => calls++ }
                : new() { OnMeshPlacement = (_, _, _) => calls++ };

            NwcAssembly.OpenNwf(nwf, Options());
            await NwcAssembly.OpenNwfAsync(nwf, Options());

            Assert.Equal(matchingSource ? 2 : 0, calls);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("Other.rvt", false)]
    [InlineData("D:/elsewhere/A.rvt", true)]
    [InlineData("D:\\elsewhere\\a.RVT", true)]
    public async Task OpenNwf_ReadsACacheFoundByNameOnlyWhenItRecordsTheLinkedFileName(string recordedSource, bool loads)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CreateComponentModel(recordedSource, 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "Z:/old/A.rvt");

            foreach (var assembly in new[] { NwcAssembly.OpenNwf(nwf), await NwcAssembly.OpenNwfAsync(nwf) })
            {
                Assert.Equal(loads ? 2 : 1, assembly.Models.Count);
                Assert.Equal(loads ? 0 : 1, assembly.Diagnostics.Count(d => d.Code == "NwfCacheSourceMismatch"));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwf_ChecksEachLinkToACacheAndLoadsAnExplicitLinkToIt(bool explicitFirst)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CreateComponentModel("A.dwg", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, explicitFirst ? ["A.nwc", "A.rvt"] : ["A.rvt", "A.nwc"]);

            foreach (var assembly in new[] { NwcAssembly.OpenNwf(nwf), await NwcAssembly.OpenNwfAsync(nwf) })
            {
                Assert.Equal([nwf, Path.Join(dir, "A.nwc")], assembly.Models.Select(model => model.GetLoadedPath()));
                Assert.Single(assembly.Models[1].Meshes);
                Assert.Equal("A.rvt", Assert.Single(assembly.SkippedXRefs).EffectivePath);
                Assert.Single(assembly.Diagnostics, d => d.Code == "NwfCacheSourceMismatch");
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task OpenNwf_LooksFurtherWhenACacheFoundByNameWasMadeFromAnotherSource()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "Arch"));
        try
        {
            CreateComponentModel("A.dwg", 1, offsetX: 0).Save(Path.Join(dir, "Arch", "A.nwc"));
            CreateComponentModel("A.rvt", 2, offsetX: 100).Save(Path.Join(dir, "A.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "Z:/old/Arch/A.rvt");

            foreach (var assembly in new[] { NwcAssembly.OpenNwf(nwf), await NwcAssembly.OpenNwfAsync(nwf) })
            {
                Assert.Equal([nwf, Path.Join(dir, "A.nwc")], assembly.Models.Select(model => model.GetLoadedPath()));
                Assert.Empty(assembly.SkippedXRefs);
                Assert.DoesNotContain(assembly.Diagnostics, d => d.Code == "NwfCacheSourceMismatch");
            }

            // A native file found by name still pins the lookup to the cache in its folder
            File.WriteAllText(Path.Join(dir, "Arch", "A.rvt"), "native");
            var pinned = NwcAssembly.OpenNwf(nwf);
            Assert.Equal([nwf], pinned.Models.Select(model => model.GetLoadedPath()));
            Assert.Single(pinned.Diagnostics, d => d.Code == "NwfCacheSourceMismatch");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task OpenNwf_SkipsACacheMadeFromAnotherSourceBeforeValidatingItsSegments()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // A cache whose header names another source and whose geometry entry is listed twice
            var (hierarchy, props) = SyntheticTree.Write(1,
                new TreeNode("A", "Group", Children: [new TreeNode("Block", "Solid", Slots: [new PId(42)])]));
            byte[] fragments = SyntheticFragments.Build(new Frag(2, Vector3d.Zero, -1, 2, 4, Rec: 1));
            byte[] header = SyntheticNwcFile.PartitionHeader("C:/old/A.dwg", 0, "nwexportrevit");
            byte[] broken = SyntheticNwcFile.Build(hierarchy, fragments, [FormatVectors.R1], [120],
                partitionProps: props, extraStreams: [("Header", header)],
                editDirectory: entries => entries.Add(entries.Single(e => e.Name.Contains("Geometry", StringComparison.Ordinal))));
            File.WriteAllBytes(Path.Join(dir, "A.nwc"), broken);
            CreateComponentModel("B.rvt", 2, offsetX: 100).Save(Path.Join(dir, "B.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "A.rvt", "B.rvt");

            foreach (var assembly in new[] { NwcAssembly.OpenNwf(nwf), await NwcAssembly.OpenNwfAsync(nwf) })
            {
                Assert.Equal([nwf, Path.Join(dir, "B.nwc")], assembly.Models.Select(model => model.GetLoadedPath()));
                Assert.Single(assembly.Diagnostics, d => d.Code == "NwfCacheSourceMismatch");
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task OpenNwf_RejectsAMismatchedCacheBeforeInflatingItsOtherStreams()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // A cache recording A.dwg whose mesh stream is far larger than the limit, and a small valid model
            var vertices = Enumerable.Range(0, 60000).Select(i => new Vector3d(i, i % 7, i % 13)).ToArray();
            new NwcDocumentBuilder().SetFileInfo("A.dwg")
                .AddMesh(new NwcMesh
                {
                    Id = 1,
                    Vertices = vertices,
                    Indices = Enumerable.Range(0, 59997).ToArray(),
                    BoundingBox = new BoundingBox3d(new(0, 0, 0), new(60000, 7, 13)),
                })
                .Build().Save(Path.Join(dir, "A.nwc"));
            CreateComponentModel("B.rvt", 2, offsetX: 100).Save(Path.Join(dir, "B.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "A.rvt", "B.rvt");
            var options = new NwcReaderOptions { MaxDecompressedStreamBytes = 64 * 1024 };
            Assert.Throws<InvalidDataException>(() => NwcDocument.Open(Path.Join(dir, "A.nwc"), options));

            foreach (bool keepCatalog in new[] { true, false })
            {
                options.KeepStreamCatalog = keepCatalog;
                foreach (var assembly in new[] { NwcAssembly.OpenNwf(nwf, options), await NwcAssembly.OpenNwfAsync(nwf, options) })
                {
                    Assert.Equal([nwf, Path.Join(dir, "B.nwc")], assembly.Models.Select(model => model.GetLoadedPath()));
                    Assert.Single(assembly.Diagnostics, d => d.Code == "NwfCacheSourceMismatch");
                }
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("prepended")]
    [InlineData("large")]
    public async Task OpenNwf_RejectsAMismatchedCacheWhoseHeaderIsNotSmallOrFirst(string layout)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // A cache recording A.dwg whose mesh stream is far larger than the limit, its header either after a small
            // unrelated stream or padded with export options to between 64 and 80 KiB
            var vertices = Enumerable.Range(0, 60000).Select(i => new Vector3d(i, i % 7, i % 13)).ToArray();
            byte[] saved = new NwcDocumentBuilder().SetFileInfo("A.dwg")
                .AddMesh(new NwcMesh
                {
                    Id = 1,
                    Vertices = vertices,
                    Indices = Enumerable.Range(0, 59997).ToArray(),
                    BoundingBox = new BoundingBox3d(new(0, 0, 0), new(60000, 7, 13)),
                })
                .Build().ToByteArray();
            var streams = NwcIO.Internal.Container.NwcContainerReader.Read(saved).Streams.Select(stream => stream.Data).ToList();
            Assert.Equal(7, BitConverter.ToInt64(streams[0]));
            if (layout == "prepended")
            {
                streams.Insert(0, Enumerable.Repeat((byte)0xAB, 32).ToArray());
            }
            else
            {
                byte[] option = [.. BitConverter.GetBytes(100), .. Enumerable.Repeat((byte)'a', 100)];
                streams[0] = [.. streams[0], .. Enumerable.Range(0, 70 * 1024 / option.Length).SelectMany(_ => option)];
                Assert.InRange(streams[0].Length, 64 * 1024 + 1, 80 * 1024);
            }

            File.WriteAllBytes(Path.Join(dir, "A.nwc"), NwcIO.Internal.Container.NwcContainerWriter.Write(streams));
            CreateComponentModel("B.rvt", 2, offsetX: 100).Save(Path.Join(dir, "B.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "A.rvt", "B.rvt");

            foreach (long limit in new[] { 80L * 1024, NwcIO.Internal.Container.NwcContainerReader.DefaultMaxDecompressedStreamBytes })
            {
                foreach (bool keepCatalog in new[] { true, false })
                {
                    var options = new NwcReaderOptions { MaxDecompressedStreamBytes = limit, KeepStreamCatalog = keepCatalog };
                    foreach (var assembly in new[] { NwcAssembly.OpenNwf(nwf, options), await NwcAssembly.OpenNwfAsync(nwf, options) })
                    {
                        Assert.Equal([nwf, Path.Join(dir, "B.nwc")], assembly.Models.Select(model => model.GetLoadedPath()));
                        Assert.Single(assembly.Diagnostics, d => d.Code == "NwfCacheSourceMismatch");
                    }
                }
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("unterminated")]
    [InlineData("header line")]
    public async Task OpenNwf_LooksPastAFileFoundByNameThatIsNoContainer(string damage)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "Arch"));
        try
        {
            // A damaged file at the linked subfolder, the real cache at the folder of the nwf, and an explicit model
            byte[] valid = CreateComponentModel("A.rvt", 3, offsetX: 50).ToByteArray();
            int newline = Array.IndexOf(valid, (byte)'\n');
            byte[] damaged = damage switch
            {
                "empty" => [],
                "unterminated" => valid[..newline],
                _ => valid[..(newline + 1)],
            };
            File.WriteAllBytes(Path.Join(dir, "Arch", "A.nwc"), damaged);
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            CreateComponentModel("B.rvt", 2, offsetX: 100).Save(Path.Join(dir, "B.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "Z:/old/Arch/A.rvt", "B.nwc");

            var strict = new NwcReaderOptions { Strict = true };
            foreach (var assembly in new[] { NwcAssembly.OpenNwf(nwf), await NwcAssembly.OpenNwfAsync(nwf), NwcAssembly.OpenNwf(nwf, strict) })
            {
                Assert.Equal([nwf, Path.Join(dir, "A.nwc"), Path.Join(dir, "B.nwc")], assembly.Models.Select(model => model.GetLoadedPath()));
                Assert.Single(assembly.Models[1].Meshes);
                AssertPassedOver(assembly, Path.Join(dir, "Arch", "A.nwc"));
            }

            // A native file beside the empty file pins the lookup there, so the link is skipped and the rest loads
            File.WriteAllText(Path.Join(dir, "Arch", "A.rvt"), "native");
            foreach (var assembly in new[] { NwcAssembly.OpenNwf(nwf), await NwcAssembly.OpenNwfAsync(nwf) })
            {
                Assert.Equal([nwf, Path.Join(dir, "B.nwc")], assembly.Models.Select(model => model.GetLoadedPath()));
                Assert.Equal("Z:/old/Arch/A.rvt", Assert.Single(assembly.SkippedXRefs).OriginalPath);
                AssertPassedOver(assembly, Path.Join(dir, "Arch", "A.nwc"));
            }

            // An explicit link to the damaged file is opened as before: what cannot be read still fails the open
            string broken = Path.Join(dir, "broken.nwf");
            WriteNwfWithXRefs(broken, "Arch/A.nwc");
            if (damage == "header line")
                Assert.Equal(2, NwcAssembly.OpenNwf(broken).Models.Count);
            else
                Assert.Throws<InvalidDataException>(() => NwcAssembly.OpenNwf(broken));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("A.dwg", false)]
    [InlineData("A.rvt", true)]
    public async Task OpenNwf_ChecksARecordedSourceLongerThanTheKeptHeaderBytes(string recordedName, bool loads)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string longSource = "C:/" + string.Join('/', Enumerable.Repeat(new string('d', 60), 20)) + "/" + recordedName;
            CreateComponentModel(longSource, 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "A.rvt");

            foreach (bool keepCatalog in new[] { false, true })
            {
                var options = new NwcReaderOptions { KeepStreamCatalog = keepCatalog };
                foreach (var assembly in new[] { NwcAssembly.OpenNwf(nwf, options), await NwcAssembly.OpenNwfAsync(nwf, options) })
                {
                    Assert.Equal(loads ? 2 : 1, assembly.Models.Count);
                    Assert.Equal(loads ? 0 : 1, assembly.Diagnostics.Count(d => d.Code == "NwfCacheSourceMismatch"));
                }
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void OpenNwf_ReadsACacheFoundByNameWithNoMoreThanAnExplicitLinkReads(bool keepCatalog, bool longSource)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // A cache of A.rvt whose header carries 8 MiB of readable export options, its source path short or past
            // the bytes the inflate pass keeps of the header
            string source = longSource ? "C:/" + string.Join('/', Enumerable.Repeat(new string('d', 60), 20)) + "/A.rvt" : "A.rvt";
            byte[] saved = CreateComponentModel(source, 1, offsetX: 0).ToByteArray();
            var streams = NwcIO.Internal.Container.NwcContainerReader.Read(saved).Streams.Select(stream => stream.Data).ToList();
            byte[] option = [.. BitConverter.GetBytes(1000), .. Enumerable.Repeat((byte)'a', 1000)];
            streams[0] = [.. streams[0], .. Enumerable.Range(0, 8 * 1024 * 1024 / option.Length).SelectMany(_ => option)];
            File.WriteAllBytes(Path.Join(dir, "A.nwc"), NwcIO.Internal.Container.NwcContainerWriter.Write(streams));
            string native = Path.Join(dir, "native.nwf");
            string explicitLink = Path.Join(dir, "explicit.nwf");
            WriteNwfWithXRefs(native, "A.rvt");
            WriteNwfWithXRefs(explicitLink, "A.nwc");
            var options = new NwcReaderOptions { KeepStreamCatalog = keepCatalog };

            // The least of three opens after a warm-up, so one-time work of the runtime on this thread, such as
            // compiling a method again at a higher tier, is not counted against either way of linking
            long Measure(string nwf)
            {
                Assert.Equal(2, NwcAssembly.OpenNwf(nwf, options).Models.Count);
                long least = long.MaxValue;
                for (int i = 0; i < 3; i++)
                {
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    Assert.Equal(2, NwcAssembly.OpenNwf(nwf, options).Models.Count);
                    least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
                }

                return least;
            }

            long byName = Measure(native);
            long byLink = Measure(explicitLink);
            Assert.True(byName - byLink < 1 << 20, $"found by name {byName}, linked {byLink} bytes");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task OpenNwf_ChecksTheCurrentHeaderOfACacheReplacedBetweenTwoLinks()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string cache = Path.Join(dir, "A.nwc");
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "A.dwg", "A.rvt");
            var replacement = CreateComponentModel("C:/other/Other.ifc", 2, offsetX: 100);
            foreach (bool asynchronous in new[] { false, true })
            {
                CreateComponentModel("A.rvt", 1, offsetX: 0).Save(cache);
                // After the DWG link rejected the cache that records A.rvt, it is replaced by one from another source
                var progress = new CallbackProgress(report =>
                {
                    if (report.Phase == "load-models" && report.Completed == 2) replacement.Save(cache);
                });
                int placements = 0;
                var options = new NwcReaderOptions { OnMeshPlacement = (_, _, _) => placements++ };
                var assembly = asynchronous
                    ? await NwcAssembly.OpenNwfAsync(nwf, options, progress)
                    : NwcAssembly.OpenNwf(nwf, options, progress, default);

                Assert.Equal([nwf], assembly.Models.Select(model => model.GetLoadedPath()));
                Assert.Equal(0, placements);
                Assert.Equal(2, assembly.Diagnostics.Count(d => d.Code == "NwfCacheSourceMismatch"));
                Assert.Contains(assembly.Diagnostics, d => d.Code == "NwfCacheSourceMismatch" && d.Message.Contains("Other.ifc", StringComparison.Ordinal));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("after the path")]
    [InlineData("after the null path")]
    [InlineData("bad marker after a long path")]
    [InlineData("whole null path")]
    public async Task OpenNwf_LooksPastACacheFoundByNameWhoseSourceBlockIsNotWhole(string cut)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "Arch"));
        try
        {
            // The nearest cache holds only a partition header; the cache at the folder of the nwf is a whole model
            string longPath = "C:/" + string.Join('/', Enumerable.Repeat(new string('d', 60), 20)) + "/A.rvt";
            byte[] header = cut switch
            {
                "after the path" => new LcGraphWriter().Long(7).Str("C:/old/A.rvt").ToArray(),
                "after the null path" => new LcGraphWriter().Long(7).Int(-1).Int(-1).ToArray(),
                "bad marker after a long path" => new LcGraphWriter().Long(7).Str(longPath).Int(5).Long(0).Long(0).Str("nwexportrevit").ToArray(),
                _ => SyntheticNwcFile.PartitionHeader(null, 0, "nwexportrevit"),
            };
            File.WriteAllBytes(Path.Join(dir, "Arch", "A.nwc"), NwcIO.Internal.Container.NwcContainerWriter.Write([header]));
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "Z:/old/Arch/A.rvt");

            // A fully framed null source records no other file, so that cache is still read
            string expected = Path.Join(dir, cut == "whole null path" ? "Arch" : "", "A.nwc");
            foreach (bool keepCatalog in new[] { true, false })
            {
                foreach (bool strict in new[] { false, true })
                {
                    var options = new NwcReaderOptions { KeepStreamCatalog = keepCatalog, Strict = strict };
                    foreach (var assembly in new[] { NwcAssembly.OpenNwf(nwf, options), await NwcAssembly.OpenNwfAsync(nwf, options) })
                    {
                        Assert.Equal([nwf, expected], assembly.Models.Select(model => model.GetLoadedPath()));
                    }
                }
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task OpenNwf_ChecksTheWholeHeaderBehindAStreamThatOnlyStartsLikeOne()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "Arch"));
        try
        {
            // The nearest cache's first stream is data that starts like a header, [7][3]"abc" and then floats, as a
            // split geometry chunk can; its real header, recording A.rvt, follows
            byte[] saved = CreateComponentModel("A.rvt", 3, offsetX: 50).ToByteArray();
            var streams = NwcIO.Internal.Container.NwcContainerReader.Read(saved).Streams.Select(stream => stream.Data).ToList();
            byte[] lookalike = [.. BitConverter.GetBytes(7L), .. BitConverter.GetBytes(3), .. "abc\0"u8, .. Enumerable.Range(1, 8).SelectMany(i => BitConverter.GetBytes((float)i))];
            streams.Insert(0, lookalike);
            string nearest = Path.Join(dir, "Arch", "A.nwc");
            File.WriteAllBytes(nearest, NwcIO.Internal.Container.NwcContainerWriter.Write(streams));
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "Z:/old/Arch/A.rvt");

            foreach (bool keepCatalog in new[] { true, false })
            {
                foreach (bool strict in new[] { false, true })
                {
                    var options = new NwcReaderOptions { KeepStreamCatalog = keepCatalog, Strict = strict };
                    foreach (var assembly in new[] { NwcAssembly.OpenNwf(nwf, options), await NwcAssembly.OpenNwfAsync(nwf, options) })
                    {
                        Assert.Equal([nwf, nearest], assembly.Models.Select(model => model.GetLoadedPath()));
                        Assert.Equal("A.rvt", assembly.Models[1].FileInfo.SourcePath);
                        Assert.Equal(3, Assert.Single(assembly.Models[1].Meshes).Id);
                    }
                }
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task OpenNwf_LooksPastAnExplicitlyOpenedCacheWhoseSourceRecordIsNotWhole()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "Arch"));
        try
        {
            // An explicit link opens the nearest cache, whose header stops after the source name; the native link
            // after it still finds the cache at the folder of the nwf
            string nearest = Path.Join(dir, "Arch", "A.nwc");
            File.WriteAllBytes(nearest, NwcIO.Internal.Container.NwcContainerWriter.Write([new LcGraphWriter().Long(7).Str("C:/old/A.rvt").ToArray()]));
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "Arch/A.nwc", "Z:/old/Arch/A.rvt");

            foreach (bool keepCatalog in new[] { true, false })
            {
                foreach (bool strict in new[] { false, true })
                {
                    var options = new NwcReaderOptions { KeepStreamCatalog = keepCatalog, Strict = strict };
                    foreach (var assembly in new[] { NwcAssembly.OpenNwf(nwf, options), await NwcAssembly.OpenNwfAsync(nwf, options) })
                    {
                        Assert.Equal([nwf, nearest, Path.Join(dir, "A.nwc")], assembly.Models.Select(model => model.GetLoadedPath()));
                        Assert.Single(assembly.Models[2].Meshes);
                        Assert.Contains("whole record of its source", AssertPassedOver(assembly, nearest).Message, StringComparison.Ordinal);
                    }
                }
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task OpenNwf_LooksPastACacheFoundByNameThatCannotBeOpened()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "Arch"));
        string nearest = Path.Join(dir, "Arch", "A.nwc");
        try
        {
            CreateComponentModel("A.rvt", 3, offsetX: 50).Save(nearest);
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            CreateComponentModel("B.rvt", 2, offsetX: 100).Save(Path.Join(dir, "B.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "Z:/old/Arch/A.rvt", "B.nwc");

            // Locked by another process on Windows, or unreadable elsewhere; a user who can read it anyway (root)
            // cannot make the case
            using var held = OperatingSystem.IsWindows() ? new FileStream(nearest, FileMode.Open, FileAccess.Read, FileShare.None) : null;
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(nearest, UnixFileMode.None);
                if (CanRead(nearest)) return;
            }

            foreach (var assembly in new[] { NwcAssembly.OpenNwf(nwf), await NwcAssembly.OpenNwfAsync(nwf) })
            {
                Assert.Equal([nwf, Path.Join(dir, "A.nwc"), Path.Join(dir, "B.nwc")], assembly.Models.Select(model => model.GetLoadedPath()));
            }

            // An explicit link to the same file still fails the open
            string direct = Path.Join(dir, "direct.nwf");
            WriteNwfWithXRefs(direct, "Arch/A.nwc");
            Assert.ThrowsAny<Exception>(() => NwcAssembly.OpenNwf(direct));
        }
        finally
        {
            if (!OperatingSystem.IsWindows() && File.Exists(nearest)) File.SetUnixFileMode(nearest, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Directory.Delete(dir, recursive: true);
        }
    }

    private static bool CanRead(string path)
    {
        try
        {
            File.OpenRead(path).Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    [Fact]
    public async Task OpenNwf_JudgesALoadedCacheByTheFileTimeItWasReadAt()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            static DateTime Utc(int year) => new(year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            string cache = Path.Join(dir, "A.nwc");
            string native = Path.Join(dir, "A.rvt");
            File.WriteAllText(native, "native");
            File.SetLastWriteTimeUtc(native, Utc(2023));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "A.nwc", "A.rvt");
            var replacement = CreateComponentModel("A.rvt", 2, offsetX: 100);
            var (hierarchy, props) = SyntheticTree.Write(1,
                new TreeNode("A", "Group", Children: [new TreeNode("Block", "Solid", Slots: [new PId(42)])]));
            byte[] older = SyntheticNwcFile.Build(hierarchy, SyntheticFragments.Build(new Frag(2, Vector3d.Zero, -1, 2, 4, Rec: 1)),
                [FormatVectors.R1], [120], partitionProps: props,
                extraStreams: [("Header", SyntheticNwcFile.PartitionHeader("C:/old/A.rvt", 0, "nwexportrevit"))]);
            foreach (bool asynchronous in new[] { false, true })
            {
                // An older cache with no recorded source time is read through the explicit link, then replaced by a
                // newer one before the native link resolves to the same path
                File.WriteAllBytes(cache, older);
                File.SetLastWriteTimeUtc(cache, Utc(2022));
                var progress = new CallbackProgress(report =>
                {
                    if (report.Phase != "load-models" || report.Completed != 2) return;
                    replacement.Save(cache);
                    File.SetLastWriteTimeUtc(cache, Utc(2024));
                });
                var assembly = asynchronous
                    ? await NwcAssembly.OpenNwfAsync(nwf, null, progress)
                    : NwcAssembly.OpenNwf(nwf, null, progress, default);

                Assert.Equal([nwf, cache], assembly.Models.Select(model => model.GetLoadedPath()));
                Assert.Null(assembly.Models[1].FileInfo.SourceTimestampUtc);
                Assert.Single(assembly.Diagnostics, d => d.Code == "NwfCacheOlderThanSource");
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwf_NamesTheCacheOfTheNativeFileThatStoppedTheSearch()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "Arch"));
        try
        {
            // The linked subfolder holds only a mismatched cache; the folder of the nwf holds the native file and its
            // own mismatched cache, which is the one that keeps the link from loading
            CreateComponentModel("Arch.dwg", 1, offsetX: 0).Save(Path.Join(dir, "Arch", "A.nwc"));
            CreateComponentModel("Root.dwg", 2, offsetX: 100).Save(Path.Join(dir, "A.nwc"));
            File.WriteAllText(Path.Join(dir, "A.rvt"), "native");
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "Z:/old/Arch/A.rvt");

            var assembly = NwcAssembly.OpenNwf(nwf);
            var mismatch = Assert.Single(assembly.Diagnostics, d => d.Code == "NwfCacheSourceMismatch");
            Assert.Contains("Root.dwg", mismatch.Message, StringComparison.Ordinal);
            Assert.Equal([nwf], assembly.Models.Select(model => model.GetLoadedPath()));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task OpenNwf_ReadsALinkToAnObjFileThroughItsCache()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CreateComponentModel("C:/old/part.obj", 1, offsetX: 0).Save(Path.Join(dir, "part.nwc"));
            File.WriteAllText(Path.Join(dir, "wood.png"), "texture");
            CreateComponentModel("wood.png", 2, offsetX: 100).Save(Path.Join(dir, "wood.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "part.obj", "wood.png");

            foreach (var assembly in new[] { NwcAssembly.OpenNwf(nwf), await NwcAssembly.OpenNwfAsync(nwf) })
            {
                Assert.Equal([nwf, Path.Join(dir, "part.nwc")], assembly.Models.Select(model => model.GetLoadedPath()));
                Assert.Equal("wood.png", Assert.Single(assembly.SkippedXRefs).EffectivePath);
            }

            File.WriteAllText(Path.Join(dir, "part.obj"), "v 0 0 0");
            Assert.Equal([nwf, Path.Join(dir, "part.nwc")], NwcAssembly.OpenNwf(nwf).Models.Select(model => model.GetLoadedPath()));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwf_UsesTheRecordedSourceTimeWhateverLinkReadTheCacheFirst(bool mismatchedLinkFirst)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            static DateTime Utc(int year) => new(year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            string cache = Path.Join(dir, "A.nwc");
            string native = Path.Join(dir, "A.rvt");
            CreateComponentModel("A.rvt", 1, offsetX: 0, sourceTimestampUtc: Utc(2022)).Save(cache);
            File.WriteAllText(native, "native");
            File.SetLastWriteTimeUtc(native, Utc(2023));
            File.SetLastWriteTimeUtc(cache, Utc(2024));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, mismatchedLinkFirst ? ["A.dwg", "A.rvt"] : ["A.rvt", "A.dwg"]);

            foreach (var assembly in new[] { NwcAssembly.OpenNwf(nwf), await NwcAssembly.OpenNwfAsync(nwf) })
            {
                Assert.Equal([nwf, cache], assembly.Models.Select(model => model.GetLoadedPath()));
                Assert.Single(assembly.Diagnostics, d => d.Code == "NwfCacheOlderThanSource");
                Assert.Single(assembly.Diagnostics, d => d.Code == "NwfCacheSourceMismatch");
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwf_DoesNotCallACacheMadeFromAnotherSourceOlderThanTheNativeFile()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CreateComponentModel("A.dwg", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            File.SetLastWriteTimeUtc(Path.Join(dir, "A.nwc"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            File.WriteAllText(Path.Join(dir, "A.rvt"), "native");
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "A.rvt");

            var assembly = NwcAssembly.OpenNwf(nwf);

            Assert.Single(assembly.Diagnostics, d => d.Code == "NwfCacheSourceMismatch");
            Assert.DoesNotContain(assembly.Diagnostics, d => d.Code == "NwfCacheOlderThanSource");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwf_PrefersTheCacheAtTheLinkedSubfolderOverASourceWithItsNameAtTheRoot()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "Arch"));
        try
        {
            File.WriteAllText(Path.Join(dir, "A.rvt"), "unrelated native");
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            CreateComponentModel("A.rvt", 2, offsetX: 100).Save(Path.Join(dir, "Arch", "A.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, "Z:/old/Arch/A.rvt");

            var assembly = NwcAssembly.OpenNwf(nwf);

            Assert.Equal([nwf, Path.Join(dir, "Arch", "A.nwc")], assembly.Models.Select(model => model.GetLoadedPath()));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwf_ReadsWindowsSeparatorsInStoredLinksOnEveryPlatform()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "Arch"));
        try
        {
            CreateComponentModel("A.dwg", 1, offsetX: 0).Save(Path.Join(dir, "Arch", "A.nwc"));
            CreateComponentModel("B.rvt", 2, offsetX: 100).Save(Path.Join(dir, "Arch", "B.nwc"));
            string nwf = Path.Join(dir, "fed.nwf");
            // The table keeps the backslashes Navisworks writes on Windows
            string json = """{"Type":"XRefTable","Version":1,"SavedFilename":"fed.nwf","Table":[""" +
                """{"OriginalPath":"Arch\\A.dwg","RemappedPath":""},""" +
                """{"OriginalPath":"C:\\old\\Arch\\B.nwc","RemappedPath":""}]}""";
            using (var fs = File.Create(nwf))
            {
                NwcIO.Internal.Container.NwcContainerWriter.Write(fs, [System.Text.Encoding.UTF8.GetBytes(json)]);
            }

            var assembly = NwcAssembly.OpenNwf(nwf);

            Assert.Equal(
                [nwf, Path.Join(dir, "Arch", "A.nwc"), Path.Join(dir, "Arch", "B.nwc")],
                assembly.Models.Select(model => model.GetLoadedPath()));
            Assert.Equal(@"Arch\A.dwg", assembly.Models[0].XRefs!.References[0].OriginalPath);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwf_WarnsWhenTheCacheIsOlderThanTheNativeFile()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            static DateTime Utc(int year) => new(year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            string native = Path.Join(dir, "A.rvt");
            string cache = Path.Join(dir, "A.nwc");
            File.WriteAllText(native, "native");
            File.SetLastWriteTimeUtc(native, Utc(2021).AddMilliseconds(500));
            string nwf = Path.Join(dir, "fed.nwf");
            WriteNwfWithXRefs(nwf, native);
            bool Stale(DateTime? recorded, DateTime cacheFileTime)
            {
                CreateComponentModel("A.rvt", 1, offsetX: 0, sourceTimestampUtc: recorded).Save(cache);
                File.SetLastWriteTimeUtc(cache, cacheFileTime);
                var assembly = NwcAssembly.OpenNwf(nwf);
                Assert.Equal([nwf, cache], assembly.Models.Select(model => model.GetLoadedPath()));
                Assert.Empty(assembly.SkippedXRefs);
                var warnings = assembly.Diagnostics.Where(d => d.Code == "NwfCacheOlderThanSource").ToList();
                Assert.All(warnings, w => Assert.Contains("A.nwc", w.Message, StringComparison.Ordinal));
                return warnings.Count == 1;
            }

            // The source time the cache records decides, at its whole-second precision
            Assert.True(Stale(Utc(2020), Utc(2020)));
            Assert.False(Stale(Utc(2021), Utc(2020)));
            Assert.False(Stale(Utc(2022), Utc(2020)));
            // A copied cache whose file time is newer still records an older source
            Assert.True(Stale(Utc(2020), Utc(2024)));
            // Without a recorded time, the cache file's own time is used
            Assert.True(Stale(DateTime.UnixEpoch, Utc(2020)));
            Assert.False(Stale(DateTime.UnixEpoch, Utc(2022)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwl_LoadsEachListedModelOnceAndReportsTheRest(bool asynchronous)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        string other = Path.Join(Path.GetTempPath(), "nwcio-nwl-other-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "Arch"));
        Directory.CreateDirectory(other);
        string variable = "NWCIO_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, other);
        try
        {
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "Arch", "A.nwc"));
            CreateComponentModel("B.rvt", 2, offsetX: 100).Save(Path.Join(other, "B.nwc"));
            CreateComponentModel("C.rvt", 3, offsetX: 200).Save(Path.Join(other, "C.nwc"));
            CreateComponentModel("D.dwg", 4, offsetX: 300).Save(Path.Join(dir, "D.nwc"));
            File.WriteAllText(Path.Join(dir, "nested.nwf"), "x");
            File.WriteAllText(Path.Join(dir, "nested.nwl"), "Arch/A.nwc");
            string nwl = Path.Join(dir, "project.nwl");
            File.WriteAllText(nwl, string.Join("\r\n",
                "Arch\\A.nwc",                       // relative to the list, Windows separators
                "",
                "   " + Path.Join(other, "B.nwc") + "  ", // absolute, with spaces around it
                "%" + variable + "%/C.nwc",           // environment variable
                "D.dwg",                              // native file: read through its cache
                "Arch/A.nwc",                         // the same model again
                "nested.nwf",                         // a list cannot name another federation
                "nested.nwl",
                "missing.nwc",
                "Arch\\Missing.nwc",                 // missing, and named with its backslash on every platform
                ""));

            var assembly = asynchronous ? await NwcAssembly.OpenNwlAsync(nwl) : NwcAssembly.OpenNwl(nwl);

            Assert.Equal("project", assembly.Name);
            Assert.Equal(
                [Path.Join(dir, "Arch", "A.nwc"), Path.Join(other, "B.nwc"), Path.Join(other, "C.nwc"), Path.Join(dir, "D.nwc")],
                assembly.Models.Select(model => model.GetLoadedPath()));
            Assert.Equal(["nested.nwf", "nested.nwl"], assembly.SkippedXRefs.Select(x => x.EffectivePath));
            Assert.Equal(["missing.nwc", "Arch\\Missing.nwc"], assembly.UnresolvedXRefs.Select(x => x.EffectivePath));
            Assert.Equal(2, assembly.Diagnostics.Count(d => d.Code == "NwfSkippedXref" && d.Message.Contains("NWL entry", StringComparison.Ordinal)));
            Assert.Equal(2, assembly.Diagnostics.Count(d => d.Code == "NwfUnresolvedXref"));
            Assert.Contains(assembly.Diagnostics, d => d.Message.Contains("'Arch\\Missing.nwc'", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            Directory.Delete(dir, recursive: true);
            Directory.Delete(other, recursive: true);
        }
    }

    [Fact]
    public void OpenNwl_LoadsTwoNamedStreamsOfOneFileAndTheFileItselfAsThreeModels()
    {
        // On Windows a file's named streams are files of their own to a reader, though they share the file's identity
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string host = Path.Join(dir, "host.nwc");
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(host);
            try
            {
                foreach (var (stream, mesh) in new[] { ("b.nwc", 2), ("c.nwc", 3) })
                {
                    string temporary = Path.Join(dir, "temporary.nwc");
                    CreateComponentModel("B.rvt", mesh, offsetX: 100.0 * mesh).Save(temporary);
                    File.WriteAllBytes(host + ":" + stream, File.ReadAllBytes(temporary));
                    File.Delete(temporary);
                }
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
            {
                return; // this file system has no named streams
            }

            string nwl = Path.Join(dir, "streams.nwl");
            File.WriteAllText(nwl, "host.nwc:b.nwc\nhost.nwc:c.nwc\nhost.nwc\nhost.nwc::$DATA\n");
            var assembly = NwcAssembly.OpenNwl(nwl);
            Assert.Equal(3, assembly.Models.Count);
            Assert.Equal([2, 3, 1], assembly.Models.Select(model => model.Meshes.Single().Id));
            Assert.Empty(assembly.SkippedXRefs);

            // Each explicit spelling of a data stream, and a name with a final dot, reads its model on its own too
            foreach (var (list, mesh) in new[] { ("host.nwc::$DATA", 1), ("host.nwc:b.nwc:$DATA", 2), ("host.nwc.", 1), ("host.nwc:b.nwc\nhost.nwc:b.nwc:$DATA", 2) })
            {
                File.WriteAllText(nwl, list + "\n");
                foreach (string path in new[] { nwl, @"\\?\" + Path.GetFullPath(nwl) })
                {
                    var alone = NwcAssembly.OpenNwl(path);
                    Assert.Equal(mesh, Assert.Single(alone.Models).Meshes.Single().Id);
                    Assert.Empty(alone.SkippedXRefs);
                }
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwl_LoadsTwoModelsWhoseNamesDifferInCaseInACaseSensitiveFolder()
    {
        // Windows can make a folder case-sensitive; elsewhere the two names are two files anyway
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            if (OperatingSystem.IsWindows() && !CliArgumentValidationTests.TryMakeCaseSensitive(dir)) return;
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "a.nwc"));
            CreateComponentModel("B.rvt", 2, offsetX: 100).Save(Path.Join(dir, "A.nwc"));
            if (File.ReadAllBytes(Path.Join(dir, "a.nwc")).SequenceEqual(File.ReadAllBytes(Path.Join(dir, "A.nwc")))) return;
            string nwl = Path.Join(dir, "case.nwl");
            File.WriteAllText(nwl, "a.nwc\nA.nwc\na.nwc\n");
            var assembly = NwcAssembly.OpenNwl(nwl);
            Assert.Equal([1, 2], assembly.Models.Select(model => model.Meshes.Single().Id));

            // A hard link to the second model is that model, listed before the two names or after them
            if (!CliArgumentValidationTests.TryHardLink(Path.Join(dir, "A.nwc"), Path.Join(dir, "link.nwc"))) return;
            File.WriteAllText(nwl, "link.nwc\na.nwc\nA.nwc\n");
            Assert.Equal([2, 1], NwcAssembly.OpenNwl(nwl).Models.Select(model => model.Meshes.Single().Id));
            File.WriteAllText(nwl, "a.nwc\nA.nwc\nlink.nwc\n");
            Assert.Equal([1, 2], NwcAssembly.OpenNwl(nwl).Models.Select(model => model.Meshes.Single().Id));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwl_NamesAnEntryAsTheListWritesItAndNotByTheValueOfItsVariables(bool asynchronous)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        string other = Path.Join(Path.GetTempPath(), "nwcio-nwl-secret-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(other);
        string variable = "NWCIO_TEST_" + Guid.NewGuid().ToString("N");
        string stemVariable = variable + "_STEM";
        Environment.SetEnvironmentVariable(variable, other);
        try
        {
            CreateComponentModel("C.rvt", 3, offsetX: 0).Save(Path.Join(other, "C.nwc"));
            File.WriteAllText(Path.Join(other, "nested.nwf"), "x");
            // Native files read through their caches: one with none, one with a cache that is no container, one whose
            // cache was made from another file, and one whose cache is older than it
            File.WriteAllText(Path.Join(other, "E.dwg"), "x");
            File.WriteAllText(Path.Join(other, "F.dwg"), "x");
            File.WriteAllText(Path.Join(other, "F.nwc"), "not a container");
            File.WriteAllText(Path.Join(other, "G.dwg"), "x");
            CreateComponentModel(Path.Join(other, "Another.dwg"), 4, offsetX: 100).Save(Path.Join(other, "G.nwc"));
            CreateComponentModel("H.dwg", 5, offsetX: 200, sourceTimestampUtc: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)).Save(Path.Join(other, "H.nwc"));
            File.WriteAllText(Path.Join(other, "H.dwg"), "x");
            string nwl = Path.Join(dir, "project.nwl");
            string[] entries = ["C.nwc", "missing.nwc", "nested.nwf", "E.dwg", "F.dwg", "G.dwg", "H.dwg"];
            File.WriteAllText(nwl, string.Join("\n", entries.Select(name => $"%{variable}%/{name}")));

            var assembly = asynchronous ? await NwcAssembly.OpenNwlAsync(nwl) : NwcAssembly.OpenNwl(nwl);

            // The variable still finds the models, while every report keeps the entry as written
            Assert.Equal([Path.Join(other, "C.nwc"), Path.Join(other, "H.nwc")], assembly.Models.Select(model => model.GetLoadedPath()));
            Assert.Equal($"%{variable}%/missing.nwc", Assert.Single(assembly.UnresolvedXRefs).EffectivePath);
            Assert.Contains($"%{variable}%/nested.nwf", assembly.SkippedXRefs.Select(x => x.EffectivePath));
            string[] codes = ["NwfCacheMissing", "NwfCacheUnreadable", "NwfCacheSourceMismatch", "NwfCacheOlderThanSource"];
            foreach (string code in codes)
                Assert.Contains(assembly.Diagnostics, d => d.Code == code && d.Message.Contains($"%{variable}%", StringComparison.Ordinal));
            Assert.All(assembly.Diagnostics, d => Assert.DoesNotContain(other, d.Message, StringComparison.Ordinal));

            // A list whose every entry fails says why for each, by the entry as written too
            string failing = Path.Join(dir, "failing.nwl");
            File.WriteAllText(failing, string.Join("\n", $"%{variable}%/E.dwg", $"%{variable}%/F.dwg", $"%{variable}%/G.dwg"));
            var error = await Assert.ThrowsAsync<FileNotFoundException>(async () => _ = asynchronous ? await NwcAssembly.OpenNwlAsync(failing) : NwcAssembly.OpenNwl(failing));
            Assert.Contains($"%{variable}%", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(other, error.Message, StringComparison.Ordinal);

            // A variable that names the file, whose cache records a source of the same stem with another extension
            string stem = "stem-" + Guid.NewGuid().ToString("N");
            Environment.SetEnvironmentVariable(stemVariable, stem);
            File.WriteAllText(Path.Join(dir, stem + ".dwg"), "x");
            CreateComponentModel(Path.Join(other, stem + ".ifc"), 6, offsetX: 300).Save(Path.Join(dir, stem + ".nwc"));
            string named = Path.Join(dir, "named.nwl");
            File.WriteAllText(named, $"%{stemVariable}%.dwg\n");
            var nameError = await Assert.ThrowsAsync<FileNotFoundException>(async () => _ = asynchronous ? await NwcAssembly.OpenNwlAsync(named) : NwcAssembly.OpenNwl(named));
            Assert.Contains("made from another file", nameError.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(stem, nameError.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            Environment.SetEnvironmentVariable(stemVariable, null);
            Directory.Delete(dir, recursive: true);
            Directory.Delete(other, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwl_ReadsAnEntryOnlyAtThePathItStates(bool asynchronous)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "models"));
        try
        {
            // A model with the same name beside the list is another model, not the missing one
            CreateComponentModel("part.rvt", 9, offsetX: 900).Save(Path.Join(dir, "part.nwc"));
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            CreateComponentModel("A.rvt", 2, offsetX: 100).Save(Path.Join(dir, "models", "A.nwc"));
            string missingAbsolute = Path.Join(Path.GetTempPath(), "nwcio-nwl-gone-" + Guid.NewGuid().ToString("N"), "part.nwc");
            string nwl = Path.Join(dir, "project.nwl");
            File.WriteAllText(nwl, string.Join("\n", "models/part.nwc", missingAbsolute, "models/A.rvt", "A.nwc"));

            var assembly = asynchronous ? await NwcAssembly.OpenNwlAsync(nwl) : NwcAssembly.OpenNwl(nwl);

            // The native entry is read through the cache beside it, not through the one beside the list
            Assert.Equal([Path.Join(dir, "models", "A.nwc"), Path.Join(dir, "A.nwc")], assembly.Models.Select(model => model.GetLoadedPath()));
            Assert.Equal([2, 1], assembly.Models.Select(model => Assert.Single(model.Meshes).Id));
            Assert.Equal(["models/part.nwc", missingAbsolute], assembly.UnresolvedXRefs.Select(x => x.EffectivePath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void OpenNwl_ReadsLinesEndedByAnyNewline(string newline)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            CreateComponentModel("B.rvt", 2, offsetX: 100).Save(Path.Join(dir, "B.nwc"));
            string nwl = Path.Join(dir, "project.nwl");
            File.WriteAllText(nwl, "A.nwc" + newline + "B.nwc" + newline);

            Assert.Equal(2, NwcAssembly.OpenNwl(nwl).Models.Count);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwl_AnchorsAnEntryToTheListFolderAndNeverToTheWorkingDirectory()
    {
        string baseDir = Path.Join(Path.GetTempPath(), "nwcio-nwl-base");
        Assert.Equal(Path.Join(baseDir, "a.nwc"), NwcAssembly.StatedPath("a.nwc", baseDir));
        string absolute = Path.Join(Path.GetTempPath(), "other", "a.nwc");
        Assert.Equal(absolute, NwcAssembly.StatedPath(absolute, baseDir));
        if (!OperatingSystem.IsWindows()) return;

        // Rooted but not fully qualified: the list's drive and folder, never the process's current ones
        string drive = Path.GetPathRoot(Path.GetFullPath(baseDir))![..2];
        Assert.Equal(Path.Join(baseDir, "a.nwc"), NwcAssembly.StatedPath(drive + "a.nwc", baseDir));
        Assert.Equal(Path.Join(drive + "\\", "models", "a.nwc"), NwcAssembly.StatedPath("\\models\\a.nwc", baseDir));
        string otherDrive = (char.ToUpperInvariant(drive[0]) == 'Q' ? "R" : "Q") + ":";
        Assert.Null(NwcAssembly.StatedPath(otherDrive + "a.nwc", baseDir));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwl_SaysWhyNoListedModelLoaded(bool asynchronous)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CreateComponentModel("Other.rvt", 1, offsetX: 0).Save(Path.Join(dir, "B.nwc"));
            string nwl = Path.Join(dir, "project.nwl");
            File.WriteAllText(nwl, "B.rvt\nmissing.nwc\n");

            var error = await Assert.ThrowsAsync<FileNotFoundException>(async () =>
            {
                if (asynchronous) await NwcAssembly.OpenNwlAsync(nwl);
                else NwcAssembly.OpenNwl(nwl);
            });

            Assert.Contains("'B.rvt' was not read from", error.Message, StringComparison.Ordinal);
            Assert.Contains("which was made from 'Other.rvt'", error.Message, StringComparison.Ordinal);
            Assert.Contains("Unresolved NWL entry: 'missing.nwc'", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("Skipped unsupported NWL entry: 'B.rvt'", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwl_SaysThatANativeEntryHasNoCacheBesideIt(bool asynchronous)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Join(dir, "B.rvt"), [1, 2, 3]);
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            string nwl = Path.Join(dir, "project.nwl");
            File.WriteAllText(nwl, "A.nwc\nB.rvt\n");

            var assembly = asynchronous ? await NwcAssembly.OpenNwlAsync(nwl) : NwcAssembly.OpenNwl(nwl);
            Assert.Single(assembly.Models);
            Assert.Equal("B.rvt", Assert.Single(assembly.SkippedXRefs).EffectivePath);
            var warning = Assert.Single(assembly.Diagnostics, d => d.Code == "NwfCacheMissing");
            Assert.Contains($"'{Path.Join(dir, "B.nwc")}', which does not exist", warning.Message, StringComparison.Ordinal);

            // With nothing else listed, the error says the same, not that the entry is unsupported
            File.WriteAllText(nwl, "B.rvt\n");
            var error = await Assert.ThrowsAsync<FileNotFoundException>(async () =>
            {
                if (asynchronous) await NwcAssembly.OpenNwlAsync(nwl);
                else NwcAssembly.OpenNwl(nwl);
            });
            Assert.Contains("'B.rvt' was not read from", error.Message, StringComparison.Ordinal);
            Assert.Contains("which does not exist beside the native file", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("Skipped unsupported NWL entry", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwf_SaysThatANativeLinkHasNoCacheBesideIt()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Join(dir, "B.rvt"), [1, 2, 3]);
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            string nwf = Path.Join(dir, "project.nwf");
            WriteNwfWithXRefs(nwf, Path.Join(dir, "A.nwc"), Path.Join(dir, "B.rvt"));

            var assembly = NwcAssembly.OpenNwf(nwf);
            Assert.Equal(Path.Join(dir, "A.nwc"), assembly.Models[^1].GetLoadedPath());
            Assert.Single(assembly.SkippedXRefs);
            Assert.Single(assembly.Diagnostics, d => d.Code == "NwfCacheMissing");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwl_LoadsAComponentStatedByTwoSpellingsOnce(bool asynchronous)
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string model = Path.Join(dir, "A.nwc");
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(model);
            string nwl = Path.Join(dir, "project.nwl");
            File.WriteAllText(nwl, "A.nwc\n" + @"\\?\" + model + "\n");

            var assembly = asynchronous ? await NwcAssembly.OpenNwlAsync(nwl) : NwcAssembly.OpenNwl(nwl);
            Assert.Single(assembly.Models);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwl_LoadsAComponentStatedThroughALinkItsVolumeOrItsShortNameOnce(bool asynchronous)
    {
        string dir = Path.GetFullPath(Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(dir);
        try
        {
            string model = Path.Join(dir, "federated-component.nwc");
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(model);
            var aliases = new List<string>();
            if (OperatingSystem.IsWindows())
            {
                // The volume's own name for the drive, and the verbatim short name
                if (NwcIO.Internal.IO.FileSystemEntry.VolumeName(Path.GetPathRoot(model)!) is { } volume) aliases.Add(volume + model[3..]);
                if (ShortPaths.Of(model) is { } shortName) aliases.Add(@"\\?\" + shortName);
            }
            else
            {
                string link = Path.Join(dir, "link.nwc");
                File.CreateSymbolicLink(link, model);
                aliases.Add(link);
            }

            string nwl = Path.Join(dir, "project.nwl");
            foreach (string alias in aliases)
            {
                File.WriteAllText(nwl, "federated-component.nwc\n" + alias + "\n");
                var assembly = asynchronous ? await NwcAssembly.OpenNwlAsync(nwl) : NwcAssembly.OpenNwl(nwl);
                Assert.Single(assembly.Models);
                Assert.Empty(assembly.UnresolvedXRefs);
                Assert.Empty(assembly.SkippedXRefs);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwl_ReadsADriveRelativeEntryOfAListOpenedThroughItsVolume(bool asynchronous)
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.GetFullPath(Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(dir);
        try
        {
            if (NwcIO.Internal.IO.FileSystemEntry.VolumeName(Path.GetPathRoot(dir)!) is not { } volume) return;
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            CreateComponentModel("B.rvt", 2, offsetX: 100).Save(Path.Join(dir, "B.nwc"));
            string nwl = Path.Join(dir, "project.nwl");
            File.WriteAllText(nwl, "A.nwc\n" + dir[..2] + "B.nwc\n");

            foreach (string listPath in new[] { nwl, volume + nwl[3..] })
            {
                var assembly = asynchronous ? await NwcAssembly.OpenNwlAsync(listPath) : NwcAssembly.OpenNwl(listPath);
                Assert.Equal(2, assembly.Models.Count);
                Assert.Empty(assembly.UnresolvedXRefs);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwl_ResolvesRelativeEntriesUnderAListStatedVerbatim(bool asynchronous)
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(dir, "sub"));
        Directory.CreateDirectory(Path.Join(dir, "x"));
        try
        {
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "sub", "model.nwc"));
            string nwl = Path.Join(dir, "project.nwl");
            foreach (string entry in new[] { "sub/model.nwc", "sub\\model.nwc", "./sub/model.nwc", "x/../sub/model.nwc", ".\\x\\..\\sub\\model.nwc" })
            {
                File.WriteAllText(nwl, entry + "\n");
                foreach (string listPath in new[] { nwl, @"\\?\" + Path.GetFullPath(nwl) })
                {
                    var assembly = asynchronous ? await NwcAssembly.OpenNwlAsync(listPath) : NwcAssembly.OpenNwl(listPath);
                    Assert.Single(assembly.Models);
                    Assert.Empty(assembly.UnresolvedXRefs);
                }
            }

            string verbatim = @"\\?\" + Path.GetFullPath(dir);
            Assert.Equal(verbatim + @"\sub\model.nwc", NwcAssembly.JoinUnder(verbatim, "x/.././sub//model.nwc"));
            Assert.Equal(Path.Join(dir, "sub/model.nwc"), NwcAssembly.JoinUnder(dir, "sub/model.nwc"));

            // An entry that leaves the list's folder and names a sibling spelled like the stand-in for that folder still
            // names the sibling
            if (OperatingSystem.IsWindows())
            {
                int depth = Path.GetFullPath(dir)[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Length;
                string lookalike = "\uE000nwcio" + (depth - 1);
                Assert.Equal(Path.GetDirectoryName(verbatim) + "\\" + lookalike + @"\model.nwc",
                    NwcAssembly.JoinUnder(verbatim, "../" + lookalike + "/model.nwc"));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwl_TellsAFolderWithATrailingDotFromTheOneWithout(bool asynchronous)
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.GetFullPath(Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N")));
        string verbatim = @"\\?\" + dir;
        Directory.CreateDirectory(Path.Join(dir, "sub"));
        Directory.CreateDirectory(verbatim + @"\sub.");
        try
        {
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "sub", "model.nwc"));
            CreateComponentModel("B.rvt", 2, offsetX: 100).Save(verbatim + @"\sub.\model.nwc");
            string nwl = Path.Join(dir, "project.nwl");

            // A relative entry resolves as an ordinary path does, whichever way the list is spelled
            File.WriteAllText(nwl, "sub./model.nwc\n");
            foreach (string listPath in new[] { nwl, verbatim + @"\project.nwl" })
            {
                var assembly = asynchronous ? await NwcAssembly.OpenNwlAsync(listPath) : NwcAssembly.OpenNwl(listPath);
                Assert.Equal("A.rvt", Assert.Single(assembly.Models).FileInfo.SourcePath);
            }

            // Two absolute entries that name different files load both, in either order
            foreach (bool dottedFirst in new[] { false, true })
            {
                string[] entries = [Path.Join(dir, "sub", "model.nwc"), verbatim + @"\sub.\model.nwc"];
                if (dottedFirst) Array.Reverse(entries);
                File.WriteAllLines(nwl, entries);
                var assembly = asynchronous ? await NwcAssembly.OpenNwlAsync(nwl) : NwcAssembly.OpenNwl(nwl);
                Assert.Equal(["A.rvt", "B.rvt"], assembly.Models.Select(m => m.FileInfo.SourcePath).Order());
            }

            Assert.Equal(verbatim + @"\sub.\model.nwc", NwcAssembly.LoadKey(verbatim + @"\sub.\model.nwc"));
            Assert.Equal(Path.Join(dir, "sub", "model.nwc"), NwcAssembly.LoadKey(verbatim + @"\sub\model.nwc"));
        }
        finally
        {
            Directory.Delete(verbatim, recursive: true);
        }
    }

    [Fact]
    public void LoadKey_ReadsAVerbatimDriveOrSharePathAsThatPath()
    {
        if (!OperatingSystem.IsWindows()) return;
        string model = Path.Join(Path.GetTempPath(), "nwcio-key", "A.nwc");
        Assert.Equal(Path.GetFullPath(model), NwcAssembly.LoadKey(@"\\?\" + model));
        Assert.Equal(Path.GetFullPath(model), NwcAssembly.LoadKey(@"\\.\" + model));
        Assert.Equal(@"\\server\share\A.nwc", NwcAssembly.LoadKey(@"\\?\UNC\server\share\A.nwc"));
        // A volume's own name is already fully qualified and keeps its namespace
        const string volume = @"\\?\Volume{00000000-0000-0000-0000-000000000000}\A.nwc";
        Assert.Equal(volume, NwcAssembly.LoadKey(volume));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwl_ReadsADriveRelativeNativeEntryThroughTheCacheItsNameRecords(bool asynchronous)
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CreateComponentModel("model.rvt", 1, offsetX: 0).Save(Path.Join(dir, "model.nwc"));
            string drive = Path.GetPathRoot(Path.GetFullPath(dir))![..2];
            string nwl = Path.Join(dir, "project.nwl");
            File.WriteAllText(nwl, drive + "model.rvt\n");

            var assembly = asynchronous ? await NwcAssembly.OpenNwlAsync(nwl) : NwcAssembly.OpenNwl(nwl);
            Assert.Single(assembly.Models);
            Assert.DoesNotContain(assembly.Diagnostics, d => d.Code == "NwfCacheSourceMismatch");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwl_ReadsADriveRelativeEntryOfAListStatedVerbatim(bool asynchronous)
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            string drive = Path.GetPathRoot(Path.GetFullPath(dir))![..2];
            string nwl = Path.Join(dir, "project.nwl");
            File.WriteAllText(nwl, drive + "A.nwc\n");

            foreach (string listPath in new[] { nwl, @"\\?\" + Path.GetFullPath(nwl) })
            {
                var assembly = asynchronous ? await NwcAssembly.OpenNwlAsync(listPath) : NwcAssembly.OpenNwl(listPath);
                Assert.Single(assembly.Models);
                Assert.Empty(assembly.UnresolvedXRefs);
            }

            string verbatimDir = @"\\?\" + Path.GetFullPath(dir);
            Assert.Equal(Path.Join(verbatimDir, "A.nwc"), NwcAssembly.StatedPath(drive + "A.nwc", verbatimDir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNwl_ReportsCancellationAtTheLastEntryBeforeAnEmptyResult(bool asynchronous)
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string nwl = Path.Join(dir, "project.nwl");
            File.WriteAllText(nwl, "missing.nwc\n");
            using var cancel = new CancellationTokenSource();
            var progress = new SynchronousProgress(p =>
            {
                if (p.Completed == p.Total && p.Total > 0) cancel.Cancel();
            });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                if (asynchronous) await NwcAssembly.OpenNwlAsync(nwl, null, progress, cancel.Token);
                else NwcAssembly.OpenNwl(nwl, null, progress, cancel.Token);
            });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwl_SkipsANestedListOrFederationWhetherOrNotItExists()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            File.WriteAllText(Path.Join(dir, "here.nwl"), "A.nwc");
            string nwl = Path.Join(dir, "project.nwl");
            File.WriteAllText(nwl, "A.nwc\nhere.nwl\ngone.nwl\ngone.nwf\n");

            var assembly = NwcAssembly.OpenNwl(nwl);

            Assert.Single(assembly.Models);
            Assert.Equal(["here.nwl", "gone.nwl", "gone.nwf"], assembly.SkippedXRefs.Select(x => x.EffectivePath));
            Assert.Empty(assembly.UnresolvedXRefs);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwl_ReportsProgressForEveryLine()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CreateComponentModel("A.rvt", 1, offsetX: 0).Save(Path.Join(dir, "A.nwc"));
            string nwl = Path.Join(dir, "project.nwl");
            File.WriteAllText(nwl, "A.nwc\nmissing.nwc\n\nA.nwc\n");
            var reports = new List<NwcProgress>();

            NwcAssembly.OpenNwl(nwl, null, new SynchronousProgress(reports.Add), CancellationToken.None);

            Assert.Equal(
                [new NwcProgress("load-models", 0, 3), new NwcProgress("load-models", 1, 3), new NwcProgress("load-models", 2, 3), new NwcProgress("load-models", 3, 3)],
                reports);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenNwl_ThrowsWhenNoListedModelLoads()
    {
        string dir = Path.Join(Path.GetTempPath(), "nwcio-nwl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string nwl = Path.Join(dir, "empty.nwl");
            File.WriteAllText(nwl, "\n  \nmissing.nwc\n");

            Assert.Throws<FileNotFoundException>(() => NwcAssembly.OpenNwl(nwl));
            Assert.Throws<FileNotFoundException>(() => NwcAssembly.OpenNwl(Path.Join(dir, "absent.nwl")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class SynchronousProgress(Action<NwcProgress> report) : IProgress<NwcProgress>
    {
        public void Report(NwcProgress value) => report(value);
    }

    [Fact]
    public void XRefTryResolve_PrefersLongestSuffixUnderBaseDirectory()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nwcio-xref-" + Guid.NewGuid().ToString("N"));
        string archDir = Path.Combine(tempDir, "Arch");
        Directory.CreateDirectory(archDir);
        try
        {
            File.WriteAllText(Path.Combine(archDir, "A.nwc"), "x");
            File.WriteAllText(Path.Combine(tempDir, "D.nwc"), "x");

            var subfolder = new NwcXRef("Z:/dead/root/Arch/A.nwc", "");
            Assert.True(subfolder.TryResolve(tempDir, out string resolvedSub));
            Assert.Equal(Path.Combine(archDir, "A.nwc"), resolvedSub);

            // The 'flat' subfolder does not exist under the base directory, so the
            // bare file name is the fallback that finds D.nwc at the root.
            var bareName = new NwcXRef("Z:/dead/root/flat/D.nwc", "");
            Assert.True(bareName.TryResolve(tempDir, out string resolvedBare));
            Assert.Equal(Path.Combine(tempDir, "D.nwc"), resolvedBare);

            var relative = new NwcXRef("Arch/A.nwc", "");
            Assert.True(relative.Exists(tempDir));

            var missing = new NwcXRef("Z:/dead/root/Mech/Missing.nwc", "");
            Assert.False(missing.TryResolve(tempDir, out _));
            Assert.False(missing.Exists(tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void OpenNwf_RelativeReferencePrefersNwfDirectoryOverCwd()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nwcio-cwd-" + Guid.NewGuid().ToString("N"));
        string nwfDir = Path.Combine(tempDir, "federation");
        string relativeDir = "nwcio-decoy-" + Guid.NewGuid().ToString("N");
        string nwfArch = Path.Combine(nwfDir, relativeDir);
        string cwdArch = Path.Combine(Directory.GetCurrentDirectory(), relativeDir);
        Directory.CreateDirectory(nwfArch);
        Directory.CreateDirectory(cwdArch);
        try
        {
            // The real component next to the .nwf (offset 0) and a DIFFERENT decoy
            // with the same relative name reachable from the process CWD (offset 500).
            CreateComponentModel("Real.rvt", 1, offsetX: 0).Save(Path.Combine(nwfArch, "B.nwc"));
            CreateComponentModel("Decoy.rvt", 2, offsetX: 500).Save(Path.Combine(cwdArch, "B.nwc"));
            CreateComponentModel("Missing.rvt", 3, offsetX: 1000).Save(Path.Combine(cwdArch, "Missing.nwc"));

            string nwfPath = Path.Combine(nwfDir, "fed.nwf");
            string missingPath = Path.Combine(relativeDir, "Missing.nwc");
            WriteNwfWithXRefs(nwfPath, Path.Combine(relativeDir, "B.nwc"), missingPath);

            var assembly = NwcAssembly.OpenNwf(nwfPath);

            Assert.Equal(2, assembly.Models.Count);
            var mesh = Assert.Single(assembly.AllMeshes);
            Assert.Equal(0.0, mesh.BoundingBox!.Value.Min.X);
            Assert.Equal(missingPath.Replace('\\', '/'), Assert.Single(assembly.UnresolvedXRefs).EffectivePath);

            var missing = new NwcXRef(missingPath, "");
            Assert.False(missing.TryResolve(nwfDir, out _));
            Assert.False(missing.Exists(nwfDir));
            Assert.True(missing.TryResolve(null, out _));
        }
        finally
        {
            Directory.Delete(tempDir, true);
            Directory.Delete(cwdArch, true);
        }
    }

    [Fact]
    public void OpenManifest_ResolvesRelativePathsDeduplicatesAndReports()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nwcio-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "Arch"));
        try
        {
            CreateComponentModel("A.rvt", 1, 0).Save(Path.Combine(dir, "Arch", "A.nwc"));
            CreateComponentModel("B.rvt", 2, 100).Save(Path.Combine(dir, "B.nwc"));
            File.WriteAllText(Path.Combine(dir, "tex.png"), "x");

            var manifest = new NwcIO.Model.Clash.NwcNwfManifest("Fed");
            manifest.ModelPaths.Add(@"Arch\A.nwc");   // Windows separators
            manifest.ModelPaths.Add("B.nwc");
            manifest.ModelPaths.Add("./B.nwc");       // duplicate of B
            manifest.ModelPaths.Add("gone.nwc");
            manifest.ModelPaths.Add("tex.png");
            string path = Path.Combine(dir, "fed.nwf.xml");
            manifest.Save(path);

            var assembly = NwcAssembly.OpenManifest(path);

            Assert.Equal("fed", assembly.Name);
            Assert.Equal(2, assembly.Models.Count);
            Assert.Equal(2, assembly.AllMeshes.Count);
            Assert.Equal("gone.nwc", Assert.Single(assembly.UnresolvedXRefs).EffectivePath);
            Assert.EndsWith("tex.png", Assert.Single(assembly.SkippedXRefs).EffectivePath);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void OpenManifest_NothingResolvable_ThrowsFileNotFound()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nwcio-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var manifest = new NwcIO.Model.Clash.NwcNwfManifest("Fed");
            manifest.ModelPaths.Add("gone.nwc");
            string path = Path.Combine(dir, "fed.nwf.xml");
            manifest.Save(path);

            Assert.Throws<FileNotFoundException>(() => NwcAssembly.OpenManifest(path));
            Assert.Throws<FileNotFoundException>(() => NwcAssembly.OpenManifest(Path.Combine(dir, "none.nwf.xml")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void LoadFromDirectory_PatternsRecursionAndOrder()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nwcio-dir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        try
        {
            CreateComponentModel("B.rvt", 2, 100).Save(Path.Combine(dir, "b.nwc"));
            CreateComponentModel("A.rvt", 1, 0).Save(Path.Combine(dir, "a.nwc"));
            CreateComponentModel("C.rvt", 3, 200).Save(Path.Combine(dir, "sub", "c.nwc"));
            CreateComponentModel("D.rvt", 4, 300).Save(Path.Combine(dir, "d.nwd"));

            var top = NwcAssembly.LoadFromDirectory(dir, ["*.nwc", "*.nwc"]);
            Assert.Equal(2, top.Models.Count);

            var all = NwcAssembly.LoadFromDirectory(dir, ["*.nwc", "*.nwd"], recursive: true);
            Assert.Equal(4, all.Models.Count);
            Assert.Equal([0.0, 100.0, 200.0, 300.0], all.AllMeshes.Select(m => m.BoundingBox!.Value.Min.X).OrderBy(x => x));
            // Path order: a.nwc, b.nwc, d.nwd, sub/c.nwc ("sub" sorts after "d.nwd").
            Assert.Equal([0.0, 100.0, 300.0, 200.0], all.AllMeshes.Select(m => m.BoundingBox!.Value.Min.X));

            Assert.Throws<ArgumentException>(() => NwcAssembly.LoadFromDirectory(dir, []));
            Assert.Throws<FileNotFoundException>(() => NwcAssembly.LoadFromDirectory(dir, ["*.xyz"], recursive: true));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private sealed class CallbackProgress(Action<NwcProgress> report) : IProgress<NwcProgress>
    {
        public void Report(NwcProgress value) => report(value);
    }
}
