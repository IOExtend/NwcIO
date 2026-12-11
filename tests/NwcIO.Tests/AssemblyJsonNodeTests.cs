using System.Text.Json;
using NwcIO.Model;
using Xunit;

namespace NwcIO.Tests;

public sealed class AssemblyJsonNodeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ToDocument_JsonMeshLinksMatchTheRenumberedNodeOfEachOccurrence(bool reuseModel)
    {
        var first = Component("A", 10);
        var second = reuseModel ? first : Component("B", 20);
        var assembly = NwcAssembly.Create("Assembly", first, second);

        var document = assembly.ToDocument();
        using var json = JsonDocument.Parse(document.ToJson(new NwcJsonExportOptions { IncludeSceneTree = true, IncludeMeshes = true }));
        var models = json.RootElement.GetProperty("sceneTree").GetProperty("children");
        var meshes = json.RootElement.GetProperty("meshes");
        var nodeIds = models.EnumerateArray().Select(model => model.GetProperty("children")[0].GetProperty("id").GetInt32());
        Assert.Equal([2, 4], nodeIds);
        Assert.Equal(nodeIds, meshes.EnumerateArray().Select(mesh => mesh.GetProperty("nodeId").GetInt32()));
        Assert.Equal(assembly.AllMeshes.Select(mesh => mesh.Id), document.Meshes.Select(mesh => mesh.Id));
        Assert.All(assembly.AllMeshes, mesh => Assert.Equal(1, mesh.Node!.Id));
        for (int i = 0; i < document.Meshes.Count; i++)
        {
            var node = Assert.Single(document.RootNode!.Children[i].Children);
            Assert.Same(node, document.Meshes[i].Node);
            Assert.Same(document.Meshes[i], Assert.Single(node.Meshes));
            Assert.Same(assembly.AllMeshes[i].Vertices, document.Meshes[i].Vertices);
        }
    }

    private static NwcDocument Component(string name, int meshId)
    {
        var root = new NwcNode { Id = 0, Name = name, Class = "Root" };
        var leaf = new NwcNode { Id = 1, Name = name + " geometry", Class = "Leaf", Parent = root };
        root.Children.Add(leaf);
        var mesh = new NwcMesh
        {
            Id = meshId,
            Name = name,
            Node = leaf,
            Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
            Indices = [0, 1, 2],
        };
        leaf.Meshes.Add(mesh);
        leaf.Mesh = mesh;
        return new NwcDocumentBuilder().SetFileInfo(name + ".ifc").SetRootNode(root).AddMesh(mesh).Build();
    }
}
