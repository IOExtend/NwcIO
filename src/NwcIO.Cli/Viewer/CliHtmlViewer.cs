using IOScene;
using NwcIO.Model;
using NwcIO.Scene;

namespace NwcIO.Cli;

internal static class CliHtmlViewer
{
    // IOViewer's motion budget is only used for rendering. It never limits the packed geometry.
    private const long AutomaticDetailVertices = 20_000_000;

    public static void Save(string path, NwcDocument document, string modelKey, NwcLengthUnit? lengthUnit, TextWriter diagnostics) =>
        Save(path, NwcSceneReader.Read(document, new NwcSceneOptions { ModelKey = modelKey, LengthUnit = lengthUnit, PreserveGeometry = true }),
            document.Meshes.Sum(mesh => (long)mesh.Vertices.Count), diagnostics);

    public static void Save(string path, NwcAssembly assembly, NwcLengthUnit? lengthUnit, TextWriter diagnostics) =>
        Save(path, NwcSceneReader.Read(assembly, new NwcSceneOptions { LengthUnit = lengthUnit, PreserveGeometry = true }),
            assembly.Models.Sum(model => model.Meshes.Sum(mesh => (long)mesh.Vertices.Count)), diagnostics);

    private static void Save(string path, NwcSceneResult result, long placedVertices, TextWriter diagnostics)
    {
        foreach (var entry in result.Diagnostics.Where(diagnostic => diagnostic.Severity != SceneSeverity.Info))
        {
            diagnostics.WriteLine($"Viewer {entry.Severity}: {entry.Message}");
        }

        var scene = result.Document;
        if (scene.Instances.Count > 0 && scene.Schedules.Count == 0 && scene.ClashTests.Count == 0)
        {
            // IOViewer's list is flat. Geometry-free tree rows do not contribute to it.
            var placed = scene.Instances.Select(instance => instance.ElementId).ToHashSet();
            scene.Elements.RemoveAll(element => !placed.Contains(element.Id));
            foreach (var element in scene.Elements)
            {
                if (element.ParentId is long parent && !placed.Contains(parent))
                {
                    element.ParentId = null;
                }
            }
        }

        PackedHtmlViewer.Save(path, scene, automaticDetail: placedVertices > AutomaticDetailVertices, result);
    }
}
