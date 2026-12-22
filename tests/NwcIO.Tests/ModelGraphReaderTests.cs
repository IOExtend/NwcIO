using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using NwcIO.Internal.Container;
using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public class ModelGraphReaderTests
{
    [Fact]
    public void Open_F1File_LinksFragmentsToLeavesAndPoses()
    {
        var doc = NwcDocument.Open(new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, FormatVectors.F1, [FormatVectors.R1], [120])));
        Assert.Equal(2, doc.Meshes.Count);
        Assert.Equal(2, doc.Transforms.Count);
        for (int k = 0; k < 2; k++) { Assert.Equal(k, doc.Meshes[k].Id); Assert.Same(doc.Transforms[k], doc.Meshes[k].Transform); }
        Assert.Equal([2, 7], doc.Meshes.Select(m => m.Node!.Id));
        Assert.All(doc.Meshes, m => { Assert.Equal(22, m.Node!.Tag); Assert.Contains(m, m.Node.Meshes); Assert.Same(m, m.Node.Mesh); });
        Assert.Same(doc.Meshes[0].Vertices, doc.Meshes[1].Vertices);           // shared record
        Assert.Same(doc.Meshes[0].Indices, doc.Meshes[1].Indices);
        Assert.Equal([new Vector3d(10, 0, 0), new(11, 0, 0), new(10, 1, 0), new(11, 1, 0)], doc.Meshes[0].GetWorldVertices());
        Assert.Equal([new Vector3d(0, 0, 0), new(-1, 0, 0), new(0, -1, 0), new(-1, -1, 0)], doc.Meshes[1].GetWorldVertices());
        Assert.Equal([0, 2, 1, 2, 3, 1], doc.Meshes[1].GetWorldIndices());
        Assert.Equal([0, 1, 2, 2, 1, 3], doc.Meshes[1].Indices);
        Assert.Equal(-1.0, doc.Transforms[1].Scale);
        Assert.Equal(new BoundingBox3d(new(0, 0, 0), new(1, 1, 0)), doc.Transforms[0].BoundingBox);
        Assert.Equal(Enumerable.Range(0, 8), Preorder(doc.RootNode!).Select(n => n.Id));
        Assert.All(Preorder(doc.RootNode!), n => Assert.Null(n.ElementGuid));
        Assert.Equal([1, 3, 5, 7], Preorder(doc.RootNode!).Where(n => n.Transform != null).Select(n => n.Id));
        Assert.All(Preorder(doc.RootNode!).Where(n => n.Transform != null), n => Assert.Equal(new Vector3d(1, 2, 3), n.Transform!.Translation));
        Assert.Equal(3, doc.DbCache!.Entries.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Open_CompactTriangleMesh_UsesLiteralIndicesAndKeepsPlacement(bool tree)
    {
        var w = new LcGraphWriter().Int(100).Int(94).Int(101).Int(60).Int(4).Int(12);
        w.Float(0).Float(0).Float(0).Float(1).Float(0).Float(0);
        w.Float(0).Float(1).Float(0).Float(1).Float(1).Float(0);
        // Empty slots, two strips of three corners, then F0 literal indices [2,1,0,1,2,3].
        w.Int(0).Int(0).Int(0).Int(2).Int(2).Int(2).Int(unchecked((int)0xF0000000)).Int(6);
        byte[] record = [.. w.ToArray(padTo8: false), 0xF0, 0, 2, 0xF0, 0, 1, 0xF0, 0, 0,
            0xF0, 0, 1, 0xF0, 0, 2, 0xF0, 0, 3, 0, 0];
        byte[] fragments = SyntheticFragments.Build(new Frag(0, new(7, 8, 9), 1, 0, 4, Rec: 1,
            Look: new Look(1, 0, 0, 0, 0), TranslationOnly: true));
        using var file = new MemoryStream(SyntheticNwcFile.Build(null, fragments[..^4], [record[..80], record[80..]],
            [record.Length], padGeometryToc: false));

        var doc = NwcDocument.Open(file, new NwcReaderOptions { BuildSceneTree = tree });

        var mesh = Assert.Single(doc.Meshes);
        Assert.Equal([2, 1, 0, 1, 2, 3], mesh.Indices);
        Assert.Equal([new Vector3d(7, 8, 9), new(8, 8, 9), new(7, 9, 9), new(8, 9, 9)], mesh.GetWorldVertices());
        Assert.Equal(1.0f, mesh.Material!.Color.R);
        Assert.Null(mesh.Node);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_AlignedCompactTriangle_UsesFallbackOnlyWithoutHierarchy(bool hasHierarchy)
    {
        var w = new LcGraphWriter().Int(100).Int(94).Int(101).Int(60).Int(3).Int(9);
        w.Float(0).Float(0).Float(0).Float(1).Float(0).Float(0).Float(0).Float(1).Float(0);
        // Both the packed TOC (16 bytes) and the literal triangle record (104 bytes) are 8-byte aligned.
        w.Int(0).Int(0).Int(0).Int(1).Int(2).Int(1).Int(unchecked((int)0xC0000000)).Int(3);
        byte[] record = [.. w.ToArray(padTo8: false), 0xF0, 0, 2, 0xF0, 0, 1, 0xF0, 0, 0, 0, 0, 0];
        byte[] fragments = SyntheticFragments.Build(new Frag(0, new(7, 8, 9), 1, 0, 4, Rec: 1, TranslationOnly: true));
        using var file = new MemoryStream(SyntheticNwcFile.Build(hasHierarchy ? FormatVectors.H1 : null,
            fragments[..^4], [record], [record.Length], padGeometryToc: false));
        var options = new NwcReaderOptions { BuildSceneTree = false };
        if (hasHierarchy)
        {
            var error = Assert.Throws<InvalidDataException>(() => NwcDocument.Open(file, options));
            Assert.Contains("slot set does not match the class", error.Message);
            return;
        }

        var mesh = Assert.Single(NwcDocument.Open(file, options).Meshes);
        Assert.Equal([2, 1, 0], mesh.Indices);
        Assert.Equal([new Vector3d(7, 8, 9), new(8, 8, 9), new(7, 9, 9)], mesh.GetWorldVertices());
        Assert.Null(mesh.Node);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Open_Class17Pose_PreservesAffineWorldPlacementAndWinding(bool tree)
    {
        var translation = new Vector3d(10, 20, 30);
        byte[] fragments = SyntheticFragments.Build(
            new Frag(2, translation, 1, 2, 4, Rec: 1, LinearPose: [0, -2, 0, -3, 0, 1, 0, 0, 4]),
            new Frag(7, Vector3d.Zero, 1, 2, 4, Rec: 1, SharesGeometryOf: 0, SharesPoseOf: 0));
        using var stream = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, fragments, [FormatVectors.R1], [120]));

        var document = NwcDocument.Open(stream, new NwcReaderOptions { BuildSceneTree = tree });

        Assert.Equal(2, document.Meshes.Count);
        Assert.Equal(document.Transforms[0].Matrix, document.Transforms[1].Matrix);
        Assert.All(document.Meshes, mesh =>
        {
            Assert.Equal(tree, mesh.Node is not null);
            Assert.False(mesh.Transform!.IsUniform);
            Assert.Equal(translation, mesh.Transform.Translation);
            Assert.Equal([translation, new(10, 18, 30), new(7, 20, 31), new(7, 18, 31)], mesh.GetWorldVertices());
            Assert.Equal([0, 2, 1, 2, 3, 1], mesh.GetWorldIndices());
        });
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void Open_PointRecord_KeepsPointsAndPlacement(bool tree, int flag)
    {
        byte[] file = SyntheticNwcFile.PointSet(flag);

        var doc = NwcDocument.Open(new MemoryStream(file), new NwcReaderOptions { BuildSceneTree = tree });

        var mesh = Assert.Single(doc.Meshes);
        Assert.True(mesh.IsPointSet);
        Assert.Empty(mesh.Indices);
        Assert.Empty(mesh.LineIndices);
        Assert.Equal([new Vector3d(10, 0, 0), new(11, 2, 3)], mesh.GetWorldVertices());
        Assert.Equal(tree, mesh.Node is not null);
        using var json = JsonDocument.Parse(doc.ToJson(new NwcJsonExportOptions { IncludeMeshes = true }));
        Assert.Equal(2, json.RootElement.GetProperty("meshes")[0].GetProperty("pointCount").GetInt32());

        using var output = new MemoryStream();
        Assert.Contains("holds point primitives", Assert.Throws<ArgumentException>(() => doc.Save(output)).Message);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void Open_TextRecord_PreservesContentAndPlacedBounds()
    {
        var doc = NwcDocument.Open(new MemoryStream(SyntheticNwcFile.TextAnnotation()));

        var mesh = Assert.Single(doc.Meshes);
        Assert.Same(mesh, Assert.Single(mesh.Node!.Meshes));
        Assert.Equal("Étage 1", mesh.Text);
        Assert.Equal(7, mesh.TextStyleIndex);
        Assert.Empty(mesh.GetWorldVertices());
        Assert.Empty(mesh.Indices);
        Assert.Empty(mesh.LineIndices);
        Assert.Equal(new BoundingBox3d(new(8, -4, -6), new(10, 0, 0)), mesh.GetWorldBoundingBox());
        using var json = JsonDocument.Parse(doc.ToJson(new NwcJsonExportOptions { IncludeMeshes = true }));
        var exported = json.RootElement.GetProperty("meshes")[0];
        Assert.Equal("Étage 1", exported.GetProperty("text").GetString());
        Assert.Equal(7, exported.GetProperty("textStyleIndex").GetInt32());
    }

    [Fact]
    public void Open_ParametricDiskAndCylinder_BuildsPlacedTriangles()
    {
        using var file = new MemoryStream(ParametricModel(2.25f));
        var doc = NwcDocument.Open(file);

        var disk = doc.Meshes[0];
        var side = doc.Meshes[1];
        Assert.Equal(2, doc.Meshes.Count);
        Assert.NotNull(disk.Node);
        Assert.Same(disk.Node, side.Node);
        Assert.Equal(32, disk.TriangleCount);
        Assert.Equal(64, side.TriangleCount);
        Assert.Equal(new BoundingBox3d(new(10, 0, 0), new(12, 2, 0)), disk.GetWorldBoundingBox());
        Assert.Equal(new BoundingBox3d(new(10, 0, 0), new(12, 2, 3)), side.GetWorldBoundingBox());
        Assert.All(doc.Meshes, mesh =>
        {
            for (int i = 0; i < mesh.Indices.Count; i += 3)
            {
                var a = mesh.Indices[i];
                var b = mesh.Indices[i + 1];
                var c = mesh.Indices[i + 2];
                var face = Vector3d.Cross(mesh.Vertices[b] - mesh.Vertices[a], mesh.Vertices[c] - mesh.Vertices[a]);
                Assert.True(Vector3d.Dot(face, mesh.Normals![a]) > 0);
            }
        });
    }

    [Fact]
    public void Open_ParametricCylinder_RejectsAFragmentBoxThatCutsItsGeometry()
    {
        using var file = new MemoryStream(ParametricModel(1.75f));
        Assert.Contains("bounding box differs from the record's", Assert.Throws<InvalidDataException>(() => NwcDocument.Open(file)).Message);
    }

    private static byte[] ParametricModel(float sideMaxX)
    {
        var disk = new LcGraphWriter().Int(100).Int(104).Int(3)
            .Float(1).Float(1).Float(0)
            .Float(1).Float(0).Float(0).Float(0).Float(1).Float(0)
            .Float(1).ToArray();
        var side = new LcGraphWriter().Int(100).Int(105).Int(0x00030003)
            .Float(1).Float(1).Float(0).Float(1).Float(1).Float(3)
            .Float(1).Float(0).Float(0).Float(0).Float(1).Float(0)
            .Float(1).ToArray();
        var fragments = SyntheticFragments.Build(
            new Frag(1, new(10, 0, 0), 1, 32, 0, Rec: 1, MaxX: 2, MaxY: 2),
            new Frag(1, new(10, 0, 0), 1, 64, 0, Rec: 2, MaxX: sideMaxX, MaxY: 2, MaxZ: 3));
        var hierarchy = HierarchyParserTests.Begin(k: 0);
        HierarchyParserTests.Leaf(hierarchy, 0, _ => { });
        return SyntheticNwcFile.Build(HierarchyParserTests.End(hierarchy), fragments, [[.. disk, .. side]],
            [disk.Length, side.Length]);
    }

    [Fact]
    public void Open_TranslationOnlyPose_PlacesMeshAtTheTranslation()
    {
        byte[] fragments = SyntheticFragments.Build(new Frag(2, new(1, 2, 3), 1, 2, 4, Rec: 1, TranslationOnly: true));
        var doc = NwcDocument.Open(new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, fragments, [FormatVectors.R1], [120])));

        var transform = doc.Meshes.Single().Transform!;
        Assert.Equal(new Vector3d(1, 2, 3), transform.Translation);
        Assert.Equal(Quaterniond.Identity, transform.Rotation);
        Assert.Equal(1.0, transform.Scale);
        Assert.Equal([new Vector3d(1, 2, 3), new(2, 2, 3), new(1, 3, 3), new(2, 3, 3)], doc.Meshes[0].GetWorldVertices());
    }

    [Fact]
    public void Open_CompactSharedPoses_PreserveMeshOwnersAndPlacement()
    {
        const int count = 32;
        var fragments = Enumerable.Range(0, count)
            .Select(i => i == 0 ? new Frag(2, new(10, 0, 0), -2, 2, 4, Rec: 1)
                : new Frag(7, Vector3d.Zero, 1, 2, 4, Rec: 1, SharesGeometryOf: 0, SharesPoseOf: 0))
            .ToArray();
        byte[] stream = SyntheticFragments.Build(fragments);
        Assert.True(stream.Length - sizeof(int) < count * 80);
        using var file = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, stream, [FormatVectors.R1], [120]));
        var doc = NwcDocument.Open(file);

        Assert.Equal(count, doc.Meshes.Count);
        Assert.Equal(2, doc.Meshes[0].Node!.Id);
        Assert.All(doc.Meshes.Skip(1), mesh => Assert.Equal(7, mesh.Node!.Id));
        Assert.All(doc.Meshes, mesh =>
        {
            Assert.Equal(-2, mesh.Transform!.Scale);
            Assert.Equal([new Vector3d(10, 0, 0), new(8, 0, 0), new(10, -2, 0), new(8, -2, 0)], mesh.GetWorldVertices());
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Open_MixedFile_DecodesLinesNormalsAndCrossingRecords(bool keepCatalog)
    {
        var doc = NwcDocument.Open(new MemoryStream(MixedFile()), new NwcReaderOptions { KeepStreamCatalog = keepCatalog });
        Assert.Equal(5, doc.Meshes.Count);
        Assert.Equal([2, 3, 6, 7, 7], doc.Meshes.Select(m => m.Node!.Id));
        var leaf = doc.Meshes[3].Node!;
        Assert.Equal([doc.Meshes[3], doc.Meshes[4]], leaf.Meshes);
        Assert.Same(doc.Meshes[3], leaf.Mesh);
        Assert.Equal([0, 1, 2, 2, 1, 3, 4, 5, 6], doc.Meshes[1].Indices);
        Assert.Equal(new Vector3d(0, 0, -1), doc.Meshes[1].Normals![0]);
        Assert.Empty(doc.Meshes[2].Indices);
        Assert.Equal([0, 1, 1, 2, 2, 3, 4, 5], doc.Meshes[2].LineIndices);
        Assert.Null(doc.Meshes[2].Normals);
        Assert.Equal([0, 1, 2, 0, 0], doc.Meshes.Select(m => m.GeometryIndex));
        Assert.Equal(6, doc.Meshes[2].LineColors!.Count);
        Assert.Null(doc.Meshes[0].LineColors);
        Assert.Equal(-1.0, doc.Transforms[3].Scale);
        Assert.All(doc.Meshes.Skip(3), m => { Assert.Same(doc.Meshes[0].Vertices, m.Vertices); Assert.Same(doc.Meshes[0].Indices, m.Indices); });
        Assert.Equal(new Vector3d(0, 5, 0), doc.Meshes[1].GetWorldVertices()[0]);

        NwcStreamKind[] expectedKinds = keepCatalog
            ? [NwcStreamKind.Transforms, NwcStreamKind.Geometry, NwcStreamKind.Geometry, NwcStreamKind.Toc]
            : [];
        Assert.Equal(expectedKinds,
            doc.Container.Streams.Skip(1).Take(4).Select(s => s.Kind));
    }

    [Fact]
    public void Create_MeshOutsideModelFile_HasNoGeometryIndex()
    {
        var doc = NwcDocument.Create(meshes: [new NwcMesh { Id = 0, Vertices = [], Indices = [] }]);
        Assert.Equal(-1, doc.Meshes[0].GeometryIndex);
    }

    [Theory]
    [InlineData(false, true, true)]   // ReadMeshes off: Meshes empty, Transforms 5
    [InlineData(true, false, true)]   // ReadTransforms off: Transforms empty, Meshes 5 with Transform null, Node set
    [InlineData(true, true, false)]   // BuildSceneTree off: RootNode null, every Node null
    [InlineData(false, false, true)]  // neither: no meshes, no transforms, tree only
    public void Open_MixedFileWithOptions_ReadsOnlyRequestedParts(bool meshes, bool transforms, bool tree)
    {
        var doc = NwcDocument.Open(
            new MemoryStream(MixedFile()),
            new NwcReaderOptions { ReadMeshes = meshes, ReadTransforms = transforms, BuildSceneTree = tree });
        Assert.Equal(meshes ? 5 : 0, doc.Meshes.Count);
        Assert.Equal(transforms ? 5 : 0, doc.Transforms.Count);
        Assert.Equal(tree, doc.RootNode is not null);
        Assert.All(doc.Meshes, m => { Assert.Equal(transforms, m.Transform is not null); Assert.Equal(tree, m.Node is not null); });
        if (tree)
        {
            Assert.Equal(Enumerable.Range(0, 8), Preorder(doc.RootNode!).Select(n => n.Id));
            Assert.Equal(meshes ? 5 : 0, Preorder(doc.RootNode!).Sum(n => n.Meshes.Count));
        }
    }

    [Fact]
    public void Open_PointCloudVoxelReferences_LeaveTheModelAndAreReported()
    {
        var doc = NwcDocument.Open(new MemoryStream(PointCloudReferenceFile()));

        // Fragments 0, 2 and 4 stay; the references at fragments 1 and 3 (records 2 and 3) leave the model without renumbering the others.
        Assert.Equal([0, 2, 4], doc.Meshes.Select(m => m.Id));
        Assert.Equal(["Mesh_0", "Mesh_2", "Mesh_4"], doc.Meshes.Select(m => m.Name));
        Assert.Equal([0, 2, 4], doc.Transforms.Select(t => t.Id));
        for (int k = 0; k < 3; k++) { Assert.Same(doc.Transforms[k], doc.Meshes[k].Transform); }
        Assert.Equal([2, 7, 7], doc.Meshes.Select(m => m.Node!.Id));
        Assert.Equal([0, 3, 0], doc.Meshes.Select(m => m.GeometryIndex));
        Assert.Equal([new Vector3d(0, 0, 5), new(1, 0, 5), new(0, 1, 5), new(1, 1, 5)], doc.Meshes[1].GetWorldVertices());
        Assert.Equal([new Vector3d(0, 0, 9), new(1, 0, 9), new(0, 1, 9), new(1, 1, 9)], doc.Meshes[2].GetWorldVertices());
        Assert.Equal([0, 1, 2, 2, 1, 3], doc.Meshes[2].Indices);
        Assert.Equal(3, Preorder(doc.RootNode!).Sum(n => n.Meshes.Count));

        // The two meshes of leaf 7 keep one element key although a skipped fragment sits between them; leaf 2 has its own.
        Assert.Same(doc.Meshes[1].ElementKey, doc.Meshes[2].ElementKey);
        Assert.NotSame(doc.Meshes[0].ElementKey, doc.Meshes[1].ElementKey);

        var diagnostic = Assert.Single(doc.Diagnostics, d => d.Code == "pointcloud-reference-skipped");
        Assert.Equal(NwcDiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("2 fragments were skipped", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("class 181", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Open_OnePointCloudVoxelReference_IsReportedInTheSingular()
    {
        byte[] block = [.. FormatVectors.R1, .. PointCloudReference()];
        byte[] fragments = SyntheticFragments.Build(
            new(2, new(10, 0, 0), 1, 2, 4, Rec: 1),
            new(7, Vector3d.Zero, 1, 9, 27, Rec: 2));

        var doc = NwcDocument.Open(new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, fragments, [block], [120, 24])));

        Assert.Equal(0, Assert.Single(doc.Meshes).Id);
        Assert.Contains("1 fragment was skipped", Assert.Single(doc.Diagnostics, d => d.Code == "pointcloud-reference-skipped").Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void Open_PointCloudVoxelReferences_AreReportedWhenGeometryIsRead(bool meshes, bool transforms)
    {
        var doc = NwcDocument.Open(new MemoryStream(PointCloudReferenceFile()),
            new NwcReaderOptions { ReadMeshes = meshes, ReadTransforms = transforms });

        Assert.Equal(meshes ? 3 : 0, doc.Meshes.Count);
        Assert.Equal(transforms ? 3 : 0, doc.Transforms.Count);
        Assert.Equal(meshes || transforms ? 1 : 0, doc.Diagnostics.Count(d => d.Code == "pointcloud-reference-skipped"));
    }

    // The reference fragment comes first, so the bad fragment after it proves the checks go on past a reference.
    [Fact]
    public void Open_PointCloudVoxelReferenceBeforeABadFragment_StillChecksTheOtherLinks()
    {
        byte[] block = [.. FormatVectors.R1, .. PointCloudReference()];
        byte[] fragments = SyntheticFragments.Build(
            new(2, Vector3d.Zero, 1, 9, 27, Rec: 2),
            new(7, new(10, 0, 0), 1, 2, 4, Rec: 1, MaxZ: 2));

        var ex = Assert.Throws<InvalidDataException>(
            () => NwcDocument.Open(new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, fragments, [block], [120, 24]))));

        Assert.Equal("LcOpNwdFragments fragment 1: bounding box differs from the record's", ex.Message);
    }

    // Node 4 of H1 is a group, not a class-22 leaf.
    [Fact]
    public void Open_PointCloudVoxelReferenceOnAGroup_StillThrows()
    {
        byte[] block = [.. FormatVectors.R1, .. PointCloudReference()];
        byte[] fragments = SyntheticFragments.Build(new Frag(4, Vector3d.Zero, 1, 9, 27, Rec: 2));

        var ex = Assert.Throws<InvalidDataException>(
            () => NwcDocument.Open(new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, fragments, [block], [120, 24]))));

        Assert.Equal("LcOpNwdFragments fragment 0: seq does not name a class-22 leaf", ex.Message);
    }

    [Fact]
    public void Open_FragmentPastTheLastRecordOfAFileWithReferences_Throws()
    {
        byte[] block = [.. FormatVectors.R1, .. PointCloudReference()];
        byte[] fragments = SyntheticFragments.Build(new Frag(2, new(10, 0, 0), 1, 2, 4, Rec: 3));

        var ex = Assert.Throws<InvalidDataException>(
            () => NwcDocument.Open(new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, fragments, [block], [120, 24]))));

        Assert.Equal("LcOpNwdFragments fragment 0: record 3 is outside 1..2", ex.Message);
    }

    // A class-181 record: the head [100][181] and a body of filler the reader leaves unread, 24 bytes in all.
    private static byte[] PointCloudReference() => [100, 0, 0, 0, 181, 0, 0, 0, .. Enumerable.Repeat((byte)0xA5, 16)];

    // Records: R1, two class-181 records, R1. Fragments: R1 (record 1) on leaf 2; a reference (record 2) on leaf 7; R1 (record 4)
    // on leaf 7; a reference (record 3) on leaf 7; R1 (record 1) on leaf 7. Both references sit between kept fragments, and the
    // two on leaf 7 have bounds and counts that no class-181 record could confirm.
    private static byte[] PointCloudReferenceFile()
    {
        byte[] block = [.. FormatVectors.R1, .. PointCloudReference(), .. PointCloudReference(), .. FormatVectors.R1];
        byte[] fragments = SyntheticFragments.Build(
            new(2, new(10, 0, 0), 1, 2, 4, Rec: 1),
            new(7, new(0, 0, 3), 1, 9, 27, Rec: 2, MaxZ: 3),
            new(7, new(0, 0, 5), 1, 2, 4, Rec: 4),
            new(7, new(0, 0, 8), 1, 9, 27, Rec: 3, MaxZ: 3),
            new(7, new(0, 0, 9), 1, 2, 4, Rec: 1));
        return SyntheticNwcFile.Build(FormatVectors.H1, fragments, [block], [120, 24, 24, 120]);
    }

    [Theory]
    [InlineData(-5, false)]
    [InlineData(-4, true)]
    [InlineData(2, true)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public void Open_TriangleBounds_AllowOnlyMeasuredFloatRounding(int steps, bool valid)
    {
        float maxX = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(1.0f) + steps);
        byte[] fragments = FormatVectors.F1;
        BinaryPrimitives.WriteSingleLittleEndian(fragments.AsSpan(200), maxX);
        using var file = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, fragments, [FormatVectors.R1], [120]));

        if (!valid)
        {
            Assert.Contains("bounding box differs", Assert.Throws<InvalidDataException>(() => NwcDocument.Open(file)).Message);
            return;
        }

        var doc = NwcDocument.Open(file);
        Assert.All(doc.Meshes, mesh => Assert.Equal(1.0, mesh.Vertices.Max(v => v.X)));
    }

    [Theory]
    [InlineData(0.0f, 100000000.0f, 1.0f, 100000000.0f, false)]
    [InlineData(0.0f, 100000000.0f, -1.0f, 100000000.0f, false)]
    [InlineData(-100000000.0f, 1.0f, -100000000.0f, 2.0f, false)]
    // Plant-Walk fragment 320, Y: the min is exact and the max is a small positive residual.
    [InlineData(-0.49049997329711914f, 0.009499967098236084f, -0.49049997329711914f, 0.00950000062584877f, true)]
    [InlineData(-0.49049997329711914f, 0.009499967098236084f, -0.49049997329711914f, 0.0095002f, false)]
    public void Open_TriangleBounds_ValidateEachEndpoint(
        float actualMin, float actualMax, float storedMin, float storedMax, bool valid)
    {
        byte[] geometry = FormatVectors.R1;
        // The four R1 vertices have only two X coordinates (0 and 1).
        for (int offset = 24; offset <= 60; offset += 12)
        {
            var x = geometry.AsSpan(offset);
            BinaryPrimitives.WriteSingleLittleEndian(x,
                BinaryPrimitives.ReadSingleLittleEndian(x) == 0 ? actualMin : actualMax);
        }
        byte[] fragments = FormatVectors.F1;
        BinaryPrimitives.WriteSingleLittleEndian(fragments.AsSpan(188), storedMin);
        BinaryPrimitives.WriteSingleLittleEndian(fragments.AsSpan(200), storedMax);
        using var file = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, fragments, [geometry], [geometry.Length]));

        if (!valid)
        {
            Assert.Contains("bounding box differs", Assert.Throws<InvalidDataException>(() => NwcDocument.Open(file)).Message);
            return;
        }

        var doc = NwcDocument.Open(file);
        Assert.All(doc.Meshes, mesh =>
        {
            Assert.Equal((double)actualMin, mesh.Vertices.Min(v => v.X));
            Assert.Equal((double)actualMax, mesh.Vertices.Max(v => v.X));
        });
    }

    [Theory]
    [InlineData(-0.25f, 0.25f, true)]
    [InlineData(0.25f, 0.25f, true)]
    [InlineData(0.0f, 0.25f, false)]
    [InlineData(-0.25f, 0.5f, false)]
    public void Open_TriangleBounds_AllowASymmetricBoxOnlyForAPlaneOnItsFace(float z, float maxZ, bool valid)
    {
        byte[] geometry = FormatVectors.R1;
        for (int offset = 32; offset <= 68; offset += 12)
        {
            BinaryPrimitives.WriteSingleLittleEndian(geometry.AsSpan(offset), z);
        }
        byte[] fragments = FormatVectors.F1;
        BinaryPrimitives.WriteSingleLittleEndian(fragments.AsSpan(196), -0.25f);
        BinaryPrimitives.WriteSingleLittleEndian(fragments.AsSpan(208), maxZ);
        using var file = new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, fragments, [geometry], [geometry.Length]));

        if (!valid)
        {
            Assert.Contains("bounding box differs", Assert.Throws<InvalidDataException>(() => NwcDocument.Open(file)).Message);
            return;
        }

        var doc = NwcDocument.Open(file);
        Assert.All(doc.Meshes, mesh => Assert.All(mesh.Vertices, vertex => Assert.Equal((double)z, vertex.Z)));
    }

    // F1 edits through FormatVectors.Patched (link rules) and file-level defects
    [Theory]
    [InlineData("seqDecreasing", "fragment 1: seq is less than the previous fragment's")]  // F1 int@36 = 3, int@284 = 2: both leaves
    [InlineData("seqOnGroup", "fragment 1: seq does not name a class-22 leaf")]            // F1 int@284 = 4 (node B)
    [InlineData("recOutOfRange", "fragment 0: record 2 is outside 1..1")]                  // F1 int@248 = 2 with N = 1
    [InlineData("bboxChanged", "fragment 0: bounding box differs from the record's")]      // F1 f32@200 = 2.0
    [InlineData("countChanged", "fragment 0: primitive count 3 differs from the record's 2")]  // F1 int@24 = 3
    public void Open_LinkDefect_Throws(string defect, string rule)
    { Assert.Equal("LcOpNwdFragments " + rule, Assert.Throws<InvalidDataException>(() => Open(defect)).Message); }

    [Theory]
    [InlineData("fragmentsWithoutGeometry", "LcOpNwdFragments: fragments without geometry")] // Build(H1, F1, [], [])
    [InlineData("duplicateGeometryEntry", ": named more than once in the directory")]      // editDirectory adds a second "...\LcOpNwdGeometry"
    [InlineData("wrongB", ": b is not the last stream's compressed length")]                // geometry entry b + 1
    [InlineData("wrongHierarchyLength", ": no stream spans exactly the entry's offset and length")] // hierarchy entry length + 1
    [InlineData("tocPad", "LcOpNwdGeometry TOC: pad byte is not zero at +28")]              // mixed file TOC byte 28 = 1
    [InlineData("tocChunkCount", "LcOpNwdGeometry TOC: chunk count does not match the chunk streams at +4")] // TOC ch = 3
    [InlineData("tocChunkSize", "LcOpNwdGeometry TOC: chunk size does not match the compressed length at +8")] // TOC size[0] + 1
    public void Open_SegmentDefect_Throws(string defect, string rule)
    {
        var ex = Assert.Throws<InvalidDataException>(() => Open(defect));
        Assert.StartsWith("LcOpNwd", ex.Message);
        Assert.EndsWith(rule, ex.Message);
    }

    [Fact]
    public void Open_FragmentsWithoutHierarchy_NeedTreeOff()
    {
        var file = SyntheticNwcFile.Build(null, FormatVectors.F1, [FormatVectors.R1], [120]);
        var ex = Assert.Throws<InvalidDataException>(() => NwcDocument.Open(new MemoryStream(file)));
        Assert.Equal("LcOpNwdFragments fragment 0: seq is outside the hierarchy preorder", ex.Message);

        var doc = NwcDocument.Open(new MemoryStream(file), new NwcReaderOptions { BuildSceneTree = false });
        Assert.Equal(2, doc.Meshes.Count);
        Assert.Null(doc.RootNode);
    }

    [Fact]
    public void Open_GeometryWithoutHierarchyOrFragments_GivesNamedEmptyRoot()
    {
        var doc = NwcDocument.Open(new MemoryStream(SyntheticNwcFile.Build(null, null, [FormatVectors.R1], [120])), fallbackName: "plan.nwc");
        var root = doc.RootNode!;
        Assert.Equal(("plan", "Model", 0), (root.Name, root.Class, root.Id));
        Assert.Empty(root.Children);
        Assert.Empty(doc.Meshes);
    }

    [Theory]
    [InlineData(@"C:\Models\North.rev3.rvt")]
    [InlineData(@"\\server\share\North.rev3.rvt")]
    [InlineData("/models/North.rev3.rvt")]
    [InlineData(@"models/archive\North.rev3.rvt")]
    public void Open_StoredPathGivesAPortableRootNameAndKeepsTheOriginalPath(string source)
    {
        var file = NwcContainerWriter.Write([SyntheticNwcFile.PartitionHeader(source, 1, "nwexportrevit")]);
        var doc = NwcDocument.Open(new MemoryStream(file), fallbackName: "copy.nwc");
        Assert.Equal("North.rev3", doc.RootNode!.Name);
        Assert.Equal(source, doc.FileInfo.SourcePath);
        Assert.Null(doc.GetLoadedPath());

        var noTree = NwcDocument.Open(new MemoryStream(file), new() { BuildSceneTree = false });
        var assembly = NwcAssembly.Create("Federation", noTree);
        Assert.Equal("North.rev3", Assert.Single(assembly.RootNode.Children).Name);
        Assert.Equal(source, noTree.FileInfo.SourcePath);
    }

    [Fact]
    public async Task Open_MultiDotFileWithoutSourcePath_RemovesOnlyTheLastExtension()
    {
        var bytes = SyntheticNwcFile.Build(null, null, [FormatVectors.R1], [120]);
        string name = $"Model_{Guid.NewGuid():N}.rev2";
        string path = Path.Combine(Path.GetTempPath(), name + ".nwc");
        try
        {
            await File.WriteAllBytesAsync(path, bytes);
            var sync = NwcDocument.Open(path);
            var asyncDoc = await NwcDocument.OpenAsync(path);
            Assert.Equal(name, sync.RootNode!.Name);
            Assert.Equal(name, asyncDoc.RootNode!.Name);
            Assert.Equal(Path.GetFullPath(path), asyncDoc.GetLoadedPath());
            var noTree = NwcDocument.Open(path, new() { BuildSceneTree = false });
            Assert.Equal(name, Assert.Single(NwcAssembly.Create("Fed", noTree).RootNode.Children).Name);
        }
        finally
        {
            File.Delete(path);
        }

        var streamed = await NwcDocument.OpenAsync(new MemoryStream(bytes), fallbackName: @"models\" + name + ".nwc");
        Assert.Equal(name, streamed.RootNode!.Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_LocalUnixFilenameWithBackslash_KeepsItInDocumentAndAssemblyNames(bool asynchronous)
    {
        if (OperatingSystem.IsWindows()) return;

        const string name = @"North\Tower.rev3";
        var bytes = SyntheticNwcFile.Build(null, null, [FormatVectors.R1], [120]);
        var directory = Directory.CreateTempSubdirectory("nwcio-name-");
        string path = Path.Combine(directory.FullName, name + ".nwc");
        try
        {
            await File.WriteAllBytesAsync(path, bytes);
            var withTree = asynchronous ? await NwcDocument.OpenAsync(path) : NwcDocument.Open(path);
            Assert.Equal(name, withTree.RootNode!.Name);

            var options = new NwcReaderOptions { BuildSceneTree = false };
            var withoutTree = asynchronous ? await NwcDocument.OpenAsync(path, options) : NwcDocument.Open(path, options);
            Assert.Equal(name, Assert.Single(NwcAssembly.Create("Fed", withoutTree).RootNode.Children).Name);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Open_PrefixedDirectoryNames_OpensLikeCache()
    {
        var doc = NwcDocument.Open(new MemoryStream(
            SyntheticNwcFile.Build(FormatVectors.H1, FormatVectors.F1, [FormatVectors.R1], [120], namePrefix: @"Proj\Sub\")));
        Assert.Equal(2, doc.Meshes.Count);
        Assert.Equal(2, doc.Transforms.Count);
        Assert.Equal([2, 7], doc.Meshes.Select(m => m.Node!.Id));
        Assert.All(doc.DbCache!.Entries, e => Assert.StartsWith(@"Proj\Sub\", e.Name));
    }

    [Fact]
    public void Open_GeometrySegmentFirst_LocatesChunksByOffset()
    {
        var mixed = NwcDocument.Open(new MemoryStream(MixedFile()));
        var doc = NwcDocument.Open(new MemoryStream(MixedFile(geometryFirst: true)));
        Assert.Equal([NwcStreamKind.Geometry, NwcStreamKind.Geometry, NwcStreamKind.Toc], doc.Container.Streams.Take(3).Select(s => s.Kind));
        Assert.Equal(mixed.Meshes.Select(m => m.Node!.Id), doc.Meshes.Select(m => m.Node!.Id));
        Assert.Equal(mixed.Meshes.Select(m => m.GetWorldVertices()), doc.Meshes.Select(m => m.GetWorldVertices()));
        Assert.Equal(mixed.Meshes.Select(m => m.Indices), doc.Meshes.Select(m => m.Indices));
        Assert.Equal(mixed.Meshes.Select(m => m.LineIndices), doc.Meshes.Select(m => m.LineIndices));
    }

    [Fact]   // a .nwf-like multi-section file
    public void Open_MultiSectionFileWithoutModelSegments_KeepsTodaysPath()
    {
        byte[] xrefs = Encoding.UTF8.GetBytes(
            """{"Type":"XRefTable","Version":1,"SavedFilename":"fed.nwf","Table":[{"OriginalPath":"a.nwc","RemappedPath":""}]}""");
        var doc = NwcDocument.Open(new MemoryStream(SyntheticNwcFile.Build(
            null, null, [], [], extraStreams: [("LcOpXRefTable", xrefs), ("transforms", LegacyTransformStream())])));
        Assert.Single(doc.XRefs!.References);
        Assert.Equal(new Vector3d(5, 6, 7), Assert.Single(doc.Transforms).Translation);   // only the lenient TransformParser reads it
        Assert.Empty(doc.Meshes);
    }

    [Fact]
    public void Open_SectionOneNotADirectory_KeepsTodaysPath()
    {
        var file = SyntheticNwcFile.Build(FormatVectors.H1, FormatVectors.F1, [FormatVectors.R1], [120], section1: LegacyTransformStream());
        var doc = NwcDocument.Open(new MemoryStream(file));
        Assert.Contains(doc.Transforms, t => t.Translation == new Vector3d(5, 6, 7));
    }

    [Fact]
    public void Fragments_RebuildsF1ByteForByte() =>
        Assert.Equal(FormatVectors.F1, SyntheticFragments.Build(new(2, new(10, 0, 0), 1, 2, 4, Rec: 1), new(7, Vector3d.Zero, -1, 2, 4, SharesGeometryOf: 0)));

    [Fact]
    public void Open_PartitionHierarchy_LinksMeshesToThePartitionLeaves()
    {
        var doc = NwcDocument.Open(new MemoryStream(PartitionFile()));
        var partition = doc.RootNode!.Children.Single();
        Assert.Equal(("P", "LcOaPartition"), (partition.Name, partition.Class));
        Assert.Equal(2, doc.Meshes.Count);
        Assert.All(doc.Meshes, m => Assert.Equal(22, m.Node!.Tag));
        Assert.Equal([2, 7], doc.Meshes.Select(m => m.Node!.Id));

        var withoutTree = NwcDocument.Open(new MemoryStream(PartitionFile()), new NwcReaderOptions { BuildSceneTree = false });
        Assert.Equal(2, withoutTree.Meshes.Count);
        Assert.All(withoutTree.Meshes, m => Assert.Null(m.Node));
    }

    [Theory]
    [InlineData(true, 3)]
    [InlineData(false, 0)]
    public void Open_ReadPropertyRecords_ControlsLeafProperties(bool readProperties, int expected)
    {
        var file = SyntheticNwcFile.Build(HierarchyParserTests.PropertyLeafHierarchy(), null, [], []);
        var doc = NwcDocument.Open(new MemoryStream(file), new NwcReaderOptions { ReadPropertyRecords = readProperties });
        var leaf = doc.RootNode!.Children[0].Children[0];
        Assert.Equal(expected, leaf.Properties.Count);
        Assert.Equal(expected == 0 ? 0 : 1, leaf.PropertyTabs.Count);
    }

    [Fact]
    public async Task Open_ExpandedPropertyLimitCountsEachOccurrence_SyncAndAsync()
    {
        var shared = new TreeNode("Leaf", "Leaf", Slots:
            [new HTab(new Tab("Data", "Data", "data", new Prop("Id", "id", 2, 1)))]);
        var (hierarchy, _) = SyntheticTree.Write(1, new TreeNode("Group", "Group", Children: [shared, shared]));
        byte[] file = SyntheticNwcFile.Build(hierarchy, null, [], []);
        var options = new NwcReaderOptions { MaxExpandedPropertyReferences = 3, KeepStreamCatalog = false };
        using var input = new MemoryStream(file);

        var syncError = Assert.Throws<InvalidDataException>(() => NwcDocument.Open(input, options));
        input.Position = 0;
        var asyncError = await Assert.ThrowsAsync<InvalidDataException>(() => NwcDocument.OpenAsync(input, options));
        Assert.Contains("expanded tree exceeds 3 property references", syncError.Message);
        Assert.Equal(syncError.Message, asyncError.Message);

        options.MaxExpandedPropertyReferences = 4;
        input.Position = 0;
        var synchronous = NwcDocument.Open(input, options);
        input.Position = 0;
        var asynchronous = await NwcDocument.OpenAsync(input, options);
        foreach (var document in new[] { synchronous, asynchronous })
        {
            var group = Assert.Single(document.RootNode!.Children);
            Assert.Equal(2, group.Children.Count);
            Assert.All(group.Children, leaf =>
            {
                Assert.Single(leaf.Properties);
                Assert.Single(leaf.PropertyTabs);
            });
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ExpandedPropertyLimitRejectsNonPositiveValues(int limit)
    {
        var options = new NwcReaderOptions();
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxExpandedPropertyReferences = limit);
    }

    [Fact]
    public void Save_StrictlyReadMeshesAndTransforms_ReopenWithSamePlacement()
    {
        // F1 with fragment 1's pose turned into class 15: two class-15 fragments on leaves 2 and 3 sharing record 1
        byte[] fragments = SyntheticFragments.Build(new(2, new(10, 0, 0), 1, 2, 4, Rec: 1), new(3, new(0, 5, 0), 1, 2, 4, SharesGeometryOf: 0));
        var doc = NwcDocument.Open(new MemoryStream(SyntheticNwcFile.Build(FormatVectors.H1, fragments, [FormatVectors.R1], [120])));
        var reopened = NwcDocument.Open(new MemoryStream(NwcDocument.Create(meshes: doc.Meshes, transforms: doc.Transforms).ToByteArray()));
        Assert.Equal(2, reopened.Meshes.Count);
        Assert.Equal(doc.Meshes.Select(m => m.Vertices), reopened.Meshes.Select(m => m.Vertices));
        Assert.Equal(doc.Meshes.Select(m => m.Transform!.Translation), reopened.Meshes.Select(m => m.Transform!.Translation));
        Assert.Equal(doc.Meshes.Select(m => m.Indices), reopened.Meshes.Select(m => m.Indices));
    }

    [Fact]   // R2 holds three strips; the saved trailer keeps them instead of rebuilding one strip over seven vertices
    public void Save_StrictlyReadMultiStripMesh_RoundtripsTopology()
    {
        byte[] file = SyntheticNwcFile.Build(FormatVectors.H1, SyntheticFragments.Build(new Frag(2, Vector3d.Zero, 1, 3, 4, Rec: 1, MaxZ: 1)), [FormatVectors.R2], [152]);
        var doc = NwcDocument.Open(new MemoryStream(file), new NwcReaderOptions { BuildSceneTree = false, ReadPropertyRecords = false });

        var reopened = NwcDocument.Open(
            new MemoryStream(doc.ToByteArray()),
            new NwcReaderOptions { BuildSceneTree = false, ReadPropertyRecords = false });

        var source = Assert.Single(doc.Meshes);
        var target = Assert.Single(reopened.Meshes);
        Assert.Equal(source.Vertices, target.Vertices);
        Assert.Equal(source.Indices, target.Indices);
        Assert.Equal(source.Id, target.Id);
    }

    [Fact]
    public void Save_StrictlyReadDocumentWithMirrorOrLines_Rejects()
    {
        var doc = NwcDocument.Open(new MemoryStream(MixedFile()));
        Assert.Throws<ArgumentException>(() => doc.ToByteArray());
    }

    /// <summary>A hierarchy with a class-32 top-level node whose leaves sit where F1's fragments point + F1 + [R1].</summary>
    internal static byte[] PartitionFile() =>
        SyntheticNwcFile.Build(HierarchyParserTests.PartitionHierarchyForF1(), FormatVectors.F1, [FormatVectors.R1], [120]);

    private static IEnumerable<NwcNode> Preorder(NwcNode node) => [node, .. node.Children.SelectMany(Preorder)];

    // A stream in the lenient transform layout TransformParser reads: [n = 1][100][13][101][15], t = (5, 6, 7), q = (0, 0, 0, 1), unaligned.
    private static byte[] LegacyTransformStream()
    {
        using var stream = new MemoryStream();
        using (var w = new BinaryWriter(stream))
        {
            w.Write(1);
            w.Write(100);
            w.Write(13);
            w.Write(101);
            w.Write(15);
            foreach (double value in new double[] { 5, 6, 7, 0, 0, 0, 1 })
            {
                w.Write(value);
            }
        }

        return stream.ToArray();
    }

    // H1 + Fmix + R1..R3 cut at byte 200, so R2 crosses the chunk boundary.
    private static byte[] MixedFile(bool geometryFirst = false, Action<byte[]>? editToc = null)
    {
        byte[] block = [.. FormatVectors.R1, .. FormatVectors.R2, .. FormatVectors.R3];
        return SyntheticNwcFile.Build(
            FormatVectors.H1, Fmix(), [block[..200], block[200..]], [120, 152, 120], geometryFirst: geometryFirst, editToc: editToc);
    }

    // k3 shares k0's class-93 object; k4 has its own class 93 with the same rec, the second sharing form.
    private static byte[] Fmix() => SyntheticFragments.Build(
        new(2, new(10, 0, 0), 1, 2, 4, Rec: 1),
        new(3, new(0, 5, 0), 1, 3, 4, Rec: 2, MaxZ: 1),
        new(6, Vector3d.Zero, 1, 4, 8, Rec: 3),
        new(7, Vector3d.Zero, -1, 2, 4, SharesGeometryOf: 0),
        new(7, new(0, 0, 5), 1, 2, 4, Rec: 1));

    private static NwcDocument Open(string defect) => NwcDocument.Open(new MemoryStream(defect switch
    {
        "seqDecreasing" => F1File(FormatVectors.Patched(FormatVectors.Patched(FormatVectors.F1, 36, BitConverter.GetBytes(3)), 284, BitConverter.GetBytes(2))),
        "seqOnGroup" => F1File(FormatVectors.Patched(FormatVectors.F1, 284, BitConverter.GetBytes(4))),
        "recOutOfRange" => F1File(FormatVectors.Patched(FormatVectors.F1, 248, BitConverter.GetBytes(2))),
        "bboxChanged" => F1File(FormatVectors.Patched(FormatVectors.F1, 200, BitConverter.GetBytes(2.0f))),
        "countChanged" => F1File(FormatVectors.Patched(FormatVectors.F1, 24, BitConverter.GetBytes(3))),
        "fragmentsWithoutGeometry" => SyntheticNwcFile.Build(FormatVectors.H1, FormatVectors.F1, [], []),
        "duplicateGeometryEntry" => F1File(FormatVectors.F1, e => e.Add(Entry(e, "LcOpNwdGeometry") with { Name = @"copy\LcOpNwdGeometry" })),
        "wrongB" => F1File(FormatVectors.F1, e => Replace(e, "LcOpNwdGeometry", x => x with { Extra = x.Extra + (1L << 32) })),
        "wrongHierarchyLength" => F1File(FormatVectors.F1, e => Replace(e, "LcOpNwdLogicalHierarchy", x => x with { Length = x.Length + 1 })),
        "tocPad" => MixedFile(editToc: t => t[28] = 1),
        "tocChunkCount" => MixedFile(editToc: t => BinaryPrimitives.WriteInt32LittleEndian(t.AsSpan(4), 3)),
        "tocChunkSize" => MixedFile(editToc: t => BinaryPrimitives.WriteInt32LittleEndian(t.AsSpan(8), BinaryPrimitives.ReadInt32LittleEndian(t.AsSpan(8)) + 1)),
        _ => throw new ArgumentOutOfRangeException(nameof(defect)),
    }));

    private static byte[] F1File(byte[] fragments, Action<List<NwcDbCacheEntry>>? editDirectory = null) =>
        SyntheticNwcFile.Build(FormatVectors.H1, fragments, [FormatVectors.R1], [120], editDirectory: editDirectory);

    private static NwcDbCacheEntry Entry(List<NwcDbCacheEntry> entries, string segment) =>
        entries.Single(e => e.Name.EndsWith(@"\" + segment, StringComparison.Ordinal));

    private static void Replace(List<NwcDbCacheEntry> entries, string segment, Func<NwcDbCacheEntry, NwcDbCacheEntry> edit)
    {
        int i = entries.IndexOf(Entry(entries, segment));
        entries[i] = edit(entries[i]);
    }
}
