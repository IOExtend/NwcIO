using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NwcIO.Internal;
using NwcIO.Internal.Export;
using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public class NwcElementGuidTests
{
    [Fact]
    public void ForMesh_SameElementWithSeveralFragments_ProducesUniqueIds()
    {
        var element = new NwcNode { Id = 1, Name = "Door", Class = "LcRevitData_Element", ElementGuid = Guid.NewGuid() };
        var leaf1 = new NwcNode { Id = 2, Name = "Panel", Class = "LcRevitData_Element", Element = element };
        var leaf2 = new NwcNode { Id = 3, Name = "Frame", Class = "LcRevitData_Element", Element = element };
        var mesh1 = new NwcMesh { Id = 10, Node = leaf1, Vertices = [], Indices = [] };
        var mesh2 = new NwcMesh { Id = 11, Node = leaf2, Vertices = [], Indices = [] };
        var doc = NwcDocument.Create();

        Assert.NotEqual(NwcElementGuid.ForMesh(mesh1, doc), NwcElementGuid.ForMesh(mesh2, doc));
    }

    [Fact]
    public void ForMesh_AuthoringGuid_IsPartOfTheKey_AndEmptyGuidFallsBackToTheMeshKey()
    {
        static NwcMesh MeshOf(Guid guid) => new()
        {
            Id = 10,
            Node = new NwcNode { Id = 2, Name = "Panel", Class = "LcRevitData_Element", ElementGuid = guid },
            Vertices = [],
            Indices = [],
        };

        var guid = Guid.Parse("11111111-1111-1111-1111-111111111111");
        Assert.Equal(IfcGuid.FromKey($"Model.rvt:element:{guid:D}:mesh:10"), NwcElementGuid.ForMesh(MeshOf(guid), "Model.rvt"));
        Assert.Equal(IfcGuid.FromKey("Model.rvt:mesh:10"), NwcElementGuid.ForMesh(MeshOf(Guid.Empty), "Model.rvt"));
    }

    [Fact]
    public void FindClashes_SameSourcePathAndMeshId_UsesDistinctGlobalIds()
    {
        static NwcMesh Mesh(double x) => new()
        {
            Id = 1,
            Vertices = [new(x, 0, 0), new(x + 1, 0, 0), new(x, 1, 0)],
            Indices = [0, 1, 2],
        };

        var first = NwcDocument.Create(fileInfo: new NwcFileInfo { SourcePath = "tower.rvt" }, meshes: [Mesh(0)]);
        var second = NwcDocument.Create(fileInfo: new NwcFileInfo { SourcePath = "tower.rvt" }, meshes: [Mesh(0.5)]);
        var clash = Assert.Single(NwcAssembly.Create("fed", first, second).FindClashes());

        Assert.NotEqual(clash.IfcGuidA, clash.IfcGuidB);
    }

    [Theory]
    [InlineData(NwcIfcSchemaVersion.Ifc2x3)]
    [InlineData(NwcIfcSchemaVersion.Ifc4)]
    public void Assembly_LiteralSourceKeyDoesNotCollideWithGeneratedIfcAndBcfIdentity(NwcIfcSchemaVersion schema)
    {
        static NwcDocument Model(string source, string name, double x) => NwcDocument.Create(
            fileInfo: new NwcFileInfo { SourcePath = source },
            meshes:
            [
                new NwcMesh
                {
                    Id = 1,
                    Name = name,
                    Vertices = [new(x, 0, 0), new(x + 1, 0, 0), new(x, 1, 0)],
                    Indices = [0, 1, 2],
                },
            ]);

        var assembly = NwcAssembly.Create("Federation",
            Model("tower.rvt", "Isolated", 10), Model("tower.rvt", "Duplicate", 0),
            Model("tower.rvt#1", "Literal", 0.5));
        using var writer = new StringWriter();
        assembly.SaveIfc(writer, new NwcIfcExportOptions { SchemaVersion = schema });
        using var bcf = new MemoryStream();
        var clash = Assert.Single(assembly.FindClashes());
        assembly.SaveBcf(bcf, [clash]);

        var products = Regex.Matches(writer.ToString(),
                @"=IFCBUILDINGELEMENTPROXY\('([^']+)',#[0-9]+,'(Isolated|Duplicate|Literal)'")
            .ToDictionary(match => match.Groups[2].Value, match => match.Groups[1].Value);
        Assert.Equal(3, products.Count);
        Assert.Distinct(products.Values);
        Assert.Equal(IfcGuid.FromKey("tower.rvt#0:mesh:1"), products["Isolated"]);
        Assert.Equal(IfcGuid.FromKey("tower.rvt#1:mesh:1"), products["Literal"]);

        bcf.Position = 0;
        using var zip = new ZipArchive(bcf, ZipArchiveMode.Read);
        var viewpoint = Assert.Single(zip.Entries, entry => entry.Name == "viewpoint.bcfv");
        using var stream = viewpoint.Open();
        var selection = Assert.Single(XDocument.Load(stream).Descendants("Selection"));
        Assert.Equal(new[] { products["Duplicate"], products["Literal"] }.Order(StringComparer.Ordinal),
            selection.Elements("Component").Select(element => (string?)element.Attribute("IfcGuid")).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ModelKeys_SkipsReservedFallbacksWithoutRenamingOtherModels()
    {
        static NwcDocument Model(string source) => NwcDocument.Create(fileInfo: new NwcFileInfo { SourcePath = source });

        var keys = NwcElementGuid.ModelKeys(
            [Model("tower.rvt"), Model("tower.rvt"), Model("tower.rvt#1"), Model("tower.rvt#1#1")]);
        Assert.Equal(["tower.rvt#0", "tower.rvt#1#2", "tower.rvt#1", "tower.rvt#1#1"], keys);
    }

    [Fact]
    public void ModelKeys_DistinguishEqualSourcePathsOnlyWhenNeeded()
    {
        var first = NwcDocument.Create(fileInfo: new NwcFileInfo { SourcePath = "first.rvt" });
        var second = NwcDocument.Create(fileInfo: new NwcFileInfo { SourcePath = "second.rvt" });
        Assert.Equal(["first.rvt", "second.rvt"], NwcElementGuid.ModelKeys([first, second]));

        var sameA = NwcDocument.Create(fileInfo: new NwcFileInfo { SourcePath = "tower.rvt" });
        var sameB = NwcDocument.Create(fileInfo: new NwcFileInfo { SourcePath = "tower.rvt" });
        var keys = NwcElementGuid.ModelKeys([sameA, sameB]);
        Assert.Equal(["tower.rvt#0", "tower.rvt#1"], keys);
        Assert.NotEqual(
            NwcElementGuid.ForMesh(new NwcMesh { Id = 5, Vertices = [], Indices = [] }, keys[0]),
            NwcElementGuid.ForMesh(new NwcMesh { Id = 5, Vertices = [], Indices = [] }, keys[1]));
    }
}

