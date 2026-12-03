using System.Numerics;

namespace NwcIO.Model;

/// <summary>
/// Triangle, polyline or point geometry extracted from Navisworks geometry streams.
/// </summary>
public sealed class NwcMesh
{
    public required int Id { get; init; }

    public string Name { get; set; } = string.Empty;

    /// <summary>Vertex positions in local mesh space.</summary>
    public required IReadOnlyList<Vector3d> Vertices { get; init; }

    /// <summary>
    /// Triangle vertex index triplets (0-based indexing into <see cref="Vertices"/>).
    /// Every 3 consecutive integers define one triangle face: (i0, i1, i2).
    /// </summary>
    public required IReadOnlyList<int> Indices { get; init; }

    /// <summary>
    /// Unit normal per entry of <see cref="Vertices"/>, local space; null when none stored;
    /// <see cref="Vector3d.Zero"/> = no normal; world normal = normalize(sign(Scale)·R·n).
    /// </summary>
    public IReadOnlyList<Vector3d>? Normals { get; init; }

    /// <summary>One texture coordinate per vertex, when stored in the geometry record.</summary>
    public IReadOnlyList<Vector2>? TexCoords { get; init; }

    /// <summary>
    /// Segment index pairs into <see cref="Vertices"/>; a closed polyline repeats its first vertex;
    /// empty for triangle meshes.
    /// </summary>
    public IReadOnlyList<int> LineIndices { get; init; } = [];

    /// <summary>
    /// One colour per entry of <see cref="Vertices"/> for the line meshes of model files; null otherwise.
    /// Meshes that share a geometry record share the list.
    /// </summary>
    public IReadOnlyList<RgbaColor>? LineColors { get; init; }

    /// <summary>Whether each vertex is a point primitive with no triangle or line indices.</summary>
    public bool IsPointSet { get; init; }

    /// <summary>One colour per point in <see cref="Vertices"/>, when stored.</summary>
    public IReadOnlyList<RgbaColor>? PointColors { get; init; }

    /// <summary>
    /// 0-based index of the geometry record this mesh was read from; -1 for meshes not read from a model file.
    /// </summary>
    public int GeometryIndex { get; init; } = -1;

    /// <summary>Axis-aligned bounding box of the mesh in local coordinates.</summary>
    public BoundingBox3d? BoundingBox { get; init; }

    /// <summary>Optional 3D world transformation associated with this mesh instance.</summary>
    public NwcTransform? Transform
    {
        get => _transform;
        set
        {
            _transform = value;
            _cachedWorldBounds = null;
        }
    }

    /// <summary>Surface material and color assigned to this mesh.</summary>
    public NwcMaterial? Material { get; set; }

    /// <summary>Owning scene hierarchy node associated with this mesh.</summary>
    public NwcNode? Node { get; set; }

    /// <summary>
    /// Identity of the element this mesh belongs to, shared by every fragment of one leaf of one document;
    /// null when unknown.
    /// </summary>
    internal object? ElementKey { get; init; }

    /// <summary>Number of triangle faces in this mesh.</summary>
    public int TriangleCount => Indices.Count / 3;

    private NwcTransform? _transform;
    private BoundingBox3d? _cachedWorldBounds;

    /// <summary>
    /// Gets the axis-aligned bounding box of the mesh in world space coordinates.
    /// </summary>
    public BoundingBox3d GetWorldBoundingBox() => GetWorldBoundingBox(null);

    internal BoundingBox3d GetWorldBoundingBox(Func<NwcMesh, IReadOnlyList<Vector3d>>? getVertices,
        CancellationToken cancellationToken = default)
    {
        if (_cachedWorldBounds.HasValue)
        {
            return _cachedWorldBounds.Value;
        }

        if (Transform is null)
        {
            if (BoundingBox.HasValue && !BoundingBox.Value.IsEmpty)
            {
                _cachedWorldBounds = BoundingBox.Value;
                return BoundingBox.Value;
            }
        }

        var worldVerts = getVertices is null ? GetWorldVertices() : getVertices(this);
        if (worldVerts.Count == 0)
        {
            _cachedWorldBounds = BoundingBox3d.Empty;
            return BoundingBox3d.Empty;
        }

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;

        for (int i = 0; i < worldVerts.Count; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var v = worldVerts[i];
            if (v.X < minX) minX = v.X;
            if (v.Y < minY) minY = v.Y;
            if (v.Z < minZ) minZ = v.Z;
            if (v.X > maxX) maxX = v.X;
            if (v.Y > maxY) maxY = v.Y;
            if (v.Z > maxZ) maxZ = v.Z;
        }

        var bounds = new BoundingBox3d(new(minX, minY, minZ), new(maxX, maxY, maxZ));
        _cachedWorldBounds = bounds;
        return bounds;
    }

    /// <summary>
    /// Returns vertices transformed into world space coordinates by <see cref="Transform"/>.
    /// If no transform is assigned, returns <see cref="Vertices"/>.
    /// </summary>
    public IReadOnlyList<Vector3d> GetWorldVertices() => TransformVertices(default);

    internal IReadOnlyList<Vector3d> TransformVertices(CancellationToken cancellationToken)
    {
        if (Transform is null)
        {
            return Vertices;
        }

        double[] m = Transform.ToMatrix4x4();
        var world = new Vector3d[Vertices.Count];
        for (int i = 0; i < Vertices.Count; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var v = Vertices[i];
            double wx = v.X * m[0] + v.Y * m[4] + v.Z * m[8] + m[12];
            double wy = v.X * m[1] + v.Y * m[5] + v.Z * m[9] + m[13];
            double wz = v.X * m[2] + v.Y * m[6] + v.Z * m[10] + m[14];

            if (!double.IsFinite(wx) || !double.IsFinite(wy) || !double.IsFinite(wz))
            {
                return Vertices;
            }

            world[i] = new Vector3d(wx, wy, wz);
        }

        return world;
    }

    /// <summary>
    /// <see cref="Indices"/> for world-space output: triangles are reversed when the transform mirrors (negative scale).
    /// </summary>
    internal IReadOnlyList<int> GetWorldIndices()
    {
        if (Transform is not { Scale: < 0 })
        {
            return Indices;
        }

        var world = new int[Indices.Count];
        for (int i = 0; i < world.Length; i++)
        {
            world[i] = Indices[i];
        }

        for (int i = 0; i + 2 < world.Length; i += 3)
        {
            (world[i + 1], world[i + 2]) = (world[i + 2], world[i + 1]);
        }

        return world;
    }
}
