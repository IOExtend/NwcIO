using IOScene;
using NwcIO.Model;
using Vector3d = IOScene.Vector3d;
using RgbaColor = IOScene.RgbaColor;

namespace NwcIO.Scene;

public static partial class NwcSceneReader
{
    private const int MaxLineColourGroups = 64;   // shortcut: segments of colours past 64 per record are drawn with the material colour; the corpus has 10 palette entries in all (spike-look (a)); raise it if a real file shows more

    // The node a mesh counts for: the nearest linked placement at or above it inside its element, else its element, else the node itself.
    private static NwcNode Owner(NwcNode node)
    {
        if (node.Element is not { } element)
        {
            return node;
        }

        for (var n = node; n is not null; n = n.Parent)
        {
            if (ReferenceEquals(n, element) || n.IsLinkPlacement)
            {
                return n;
            }
        }

        return element;   // the second node of a sibling pair: its element is a sibling, not an ancestor
    }

    // Writes the geometries, materials and instances of the document's meshes in their order, each made at first use; returns
    // the element of every placed mesh (its node's Element, or the node itself outside elements).
    private static HashSet<NwcNode> AddGeometry(NwcDocument document, SceneDocument scene, double metresPerUnit,
        Dictionary<NwcNode, long> ids, List<SceneDiagnostic> diagnostics, List<SceneElement>? unbound, int modelId)
    {
        var placed = new HashSet<NwcNode>();
        var placements = new PlacementWriter(scene, metresPerUnit, diagnostics);
        int unplaced = 0;
        foreach (var mesh in document.Meshes)
        {
            var node = mesh.Node;
            long elementId = 0;
            bool bound = node is not null && ids.TryGetValue(node, out elementId);
            if (!bound && unbound is null)
            {
                unplaced++;
                continue;
            }

            if (placements.Geometries(mesh, node?.Element?.ElementGuid) is not { } groups)
            {
                continue;
            }

            if (!bound)
            {
                elementId = scene.Elements.Count + (long)ids.Count + unbound!.Count;
                unbound.Add(new SceneElement { Id = elementId, ModelId = modelId, Name = mesh.Name });
            }

            placements.Place(mesh, groups, elementId);
            if (bound)
            {
                placed.Add(Owner(node!));
            }
        }

        if (unplaced > 0)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "unplaced-mesh",
                $"{unplaced} meshes have no node in the scene tree (for example, the file was not read through its DbCache directory); they are not in the scene."));
        }

        placements.ReportText();
        return placed;
    }

    // Writes the geometries and materials of meshes at their first use, and an instance for each placement.
    private sealed class PlacementWriter(SceneDocument scene, double metresPerUnit, List<SceneDiagnostic> diagnostics)
    {
        private readonly Dictionary<object, List<(int Id, RgbaColor? Color)>> _geometries = [];   // by GeometryIndex, else by the mesh
        private readonly Dictionary<NwcMaterial, int> _materials = new(ReferenceEqualityComparer.Instance);
        private int _textAnnotations;

        // Null for a mesh without geometry, which is reported.
        public List<(int Id, RgbaColor? Color)>? Geometries(NwcMesh mesh, Guid? elementGuid)
        {
            if (mesh.Text is not null)
            {
                _textAnnotations++;
                return null;
            }

            object key = mesh.GeometryIndex >= 0 ? mesh.GeometryIndex : mesh;
            if (!_geometries.TryGetValue(key, out var groups))
            {
                groups = AddGeometries(scene, mesh, key, metresPerUnit, diagnostics);
                _geometries.Add(key, groups);
            }

            if (groups.Count > 0)
            {
                return groups;
            }

            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Info, "empty-mesh",
                $"Mesh {mesh.Id} has no triangles, line segments or points; it has no geometry in the scene.", elementGuid?.ToString("D")));
            return null;
        }

        public void Place(NwcMesh mesh, List<(int Id, RgbaColor? Color)> groups, long elementId)
        {
            int? materialId = null;
            if (mesh.Material is { } material)
            {
                if (!_materials.TryGetValue(material, out int id))
                {
                    id = scene.Materials.Count + 1;
                    var c = material.Color;
                    scene.Materials.Add(new SceneMaterial { Id = id, Name = material.Name, Color = new(c.RByte, c.GByte, c.BByte, c.AByte) });
                    _materials.Add(material, id);
                }

                materialId = id;
            }

            Transform3d? transform = null;
            if (mesh.Transform is { } t)
            {
                double[] m = t.ToMatrix4x4();   // row-major, rows are the images of X, Y, Z, translation in row 3
                transform = new Transform3d(new(m[0], m[1], m[2]), new(m[4], m[5], m[6]), new(m[8], m[9], m[10]), new Vector3d(m[12], m[13], m[14]) * metresPerUnit);
            }

            foreach (var (geometryId, colour) in groups)
            {
                scene.Instances.Add(new SceneInstance { ElementId = elementId, GeometryId = geometryId, Transform = transform, MaterialId = materialId, Color = colour });
            }
        }

        public void ReportText()
        {
            if (_textAnnotations > 0)
            {
                diagnostics.Add(new SceneDiagnostic(SceneSeverity.Info, "text-not-rendered",
                    $"{_textAnnotations} CAD text annotations were read; the scene contains no geometry for them."));
            }
        }
    }

    // One point geometry for a point set. Other meshes get their triangles, then one line geometry per segment colour.
    private static List<(int Id, RgbaColor? Color)> AddGeometries(SceneDocument scene, NwcMesh mesh, object key, double metresPerUnit, List<SceneDiagnostic> diagnostics)
    {
        var result = new List<(int Id, RgbaColor? Color)>(1);
        Vector3d[]? vertices = null;
        bool points = mesh.IsPointSet && mesh.Vertices.Count > 0;
        if (points || mesh.Indices.Count > 0)
        {
            vertices = new Vector3d[mesh.Vertices.Count];
            for (int i = 0; i < vertices.Length; i++)
            {
                vertices[i] = InMetres(mesh.Vertices[i], metresPerUnit);
            }

            int id = scene.Geometries.Count + 1;
            scene.Geometries.Add(points
                ? new SceneGeometry { Id = id, Topology = SceneTopology.Points, Vertices = vertices }
                : new SceneGeometry { Id = id, Topology = SceneTopology.Triangles, Vertices = vertices, Indices = mesh.Indices, Normals = Normals(mesh) });
            result.Add((id, null));
        }

        if (points || mesh.LineIndices.Count == 0)
        {
            return result;
        }

        // Segments go to the group of their colour when both ends share it; a segment whose ends differ goes to the null group,
        // which is drawn with the material colour and reported once per geometry key as line-colour-mixed. Groups keep first-seen
        // order, and each carries only the vertices its segments use (first-use order), so time and output stay linear in the segments.
        // At most MaxLineColourGroups colours get a group: every mesh of the key places one instance per group, so the instances
        // stay linear in the fragments (fragments x groups otherwise); segments of further colours join the null group.
        var groups = new List<(NwcIO.Model.RgbaColor? Color, List<int> Indices, List<Vector3d> Vertices, Dictionary<int, int> Local)>();
        var byColour = new Dictionary<NwcIO.Model.RgbaColor, int>();
        int mixed = -1;
        int mixedSegments = 0;
        bool capped = false;
        for (int s = 0; s < mesh.LineIndices.Count; s += 2)
        {
            int a = mesh.LineIndices[s], b = mesh.LineIndices[s + 1];
            NwcIO.Model.RgbaColor? colour = null;
            if (mesh.LineColors is { } c)
            {
                if (c[a] != c[b])
                {
                    mixedSegments++;
                }
                else if (byColour.Count < MaxLineColourGroups || byColour.ContainsKey(c[a]))
                {
                    colour = c[a];
                }
                else
                {
                    capped = true;
                }
            }

            int g = colour is { } k ? byColour.GetValueOrDefault(k, -1) : mixed;
            if (g < 0)
            {
                g = groups.Count;
                groups.Add((colour, [], [], []));
                if (colour is { } added)
                {
                    byColour.Add(added, g);
                }
                else
                {
                    mixed = g;
                }
            }

            var group = groups[g];
            foreach (int v in (ReadOnlySpan<int>)[a, b])
            {
                if (!group.Local.TryGetValue(v, out int local))
                {
                    local = group.Vertices.Count;
                    group.Local.Add(v, local);
                    // A line-only record needs no intermediate array of all source positions.
                    group.Vertices.Add(vertices is null ? InMetres(mesh.Vertices[v], metresPerUnit) : vertices[v]);
                }

                group.Indices.Add(local);
            }
        }

        foreach (var (colour, indices, groupVertices, _) in groups)
        {
            int id = scene.Geometries.Count + 1;
            scene.Geometries.Add(new SceneGeometry { Id = id, Topology = SceneTopology.Lines, Vertices = groupVertices, Indices = indices });
            result.Add((id, colour is { } c ? new RgbaColor(c.RByte, c.GByte, c.BByte, c.AByte) : null));
        }

        if (mixedSegments > 0)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "line-colour-mixed",
                $"Geometry record {key}: {mixedSegments} line segments join vertices of different colours; they are drawn with the material colour."));
        }

        if (capped)
        {
            diagnostics.Add(new SceneDiagnostic(SceneSeverity.Warning, "line-colours-capped",
                $"Geometry record {key}: more than {MaxLineColourGroups} line colours; segments of the further colours are drawn with the material colour."));
        }

        return result;
    }

    private static Vector3d InMetres(NwcIO.Model.Vector3d v, double metresPerUnit) =>
        new(v.X * metresPerUnit, v.Y * metresPerUnit, v.Z * metresPerUnit);

    // The stored normals with each (0,0,0) replaced by the area-weighted average of the incident triangles' normals; null without stored normals.
    private static Vector3d[]? Normals(NwcMesh mesh)
    {
        if (mesh.Normals is not { } stored)
        {
            return null;
        }

        var normals = new Vector3d[stored.Count];
        bool missing = false;
        for (int i = 0; i < normals.Length; i++)
        {
            var n = stored[i];
            normals[i] = new Vector3d(n.X, n.Y, n.Z);
            missing |= n == NwcIO.Model.Vector3d.Zero;
        }

        if (!missing)
        {
            return normals;
        }

        // Only missing normals need sums. Accumulate in their output slots and use the unchanged
        // source to distinguish a partial sum from a stored normal shared by several triangles.
        for (int i = 0; i + 2 < mesh.Indices.Count; i += 3)
        {
            int a = mesh.Indices[i], b = mesh.Indices[i + 1], c = mesh.Indices[i + 2];
            bool needA = stored[a] == NwcIO.Model.Vector3d.Zero;
            bool needB = stored[b] == NwcIO.Model.Vector3d.Zero;
            bool needC = stored[c] == NwcIO.Model.Vector3d.Zero;
            if (!needA && !needB && !needC)
            {
                continue;
            }

            var p = mesh.Vertices[a];
            var q = mesh.Vertices[b];
            var r = mesh.Vertices[c];
            var n = Vector3d.Cross(new(q.X - p.X, q.Y - p.Y, q.Z - p.Z), new(r.X - p.X, r.Y - p.Y, r.Z - p.Z));
            if (needA) normals[a] += n;
            if (needB) normals[b] += n;
            if (needC) normals[c] += n;
        }

        for (int i = 0; i < normals.Length; i++)
        {
            if (stored[i] == NwcIO.Model.Vector3d.Zero)
            {
                normals[i] = normals[i].Length is > 0 and var length ? normals[i] / length : Vector3d.Zero;
            }
        }

        return normals;
    }
}
