using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using NwcIO.Internal.Parsing;

namespace NwcIO.Model;

/// <summary>
/// Triangle, polyline, point or text geometry extracted from Navisworks geometry streams.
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
    /// <see cref="Vector3d.Zero"/> = no normal. For an invertible world transform, transform normals by the inverse transpose of its linear part and renormalize.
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

    /// <summary>Text of a CAD annotation. A text record has bounds and a placement but no mesh primitives.</summary>
    public string? Text { get; init; }

    /// <summary>File-local style index stored by a text record.</summary>
    public int? TextStyleIndex { get; init; }

    /// <summary>
    /// 0-based index of the geometry record in this document; -1 for meshes not read from a model file.
    /// <see cref="NwcAssembly.ToDocument"/> remaps file-local indices into one shared index space.
    /// </summary>
    public int GeometryIndex
    {
        get => _geometryIndex;
        init => _geometryIndex = value;
    }

    /// <summary>Axis-aligned bounding box of the mesh in local coordinates.</summary>
    public BoundingBox3d? BoundingBox { get; init; }

    /// <summary>Local source parameters for a positive-radius disk or cylinder side, including coincident rims; null otherwise.</summary>
    public NwcRoundGeometry? RoundGeometry => Parametric?.RoundGeometry;

    // Shared by instances whose stored local box can be wider than the round surface.
    internal ParametricFragment? Parametric { get; init; }

    internal bool IsParametricAnchor => Parametric is not null && Vertices.Count == 0;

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

    internal NwcMesh ForAssembly(NwcNode? node, int geometryIndex)
    {
        var copy = (NwcMesh)MemberwiseClone();
        copy.Node = node;
        copy._geometryIndex = geometryIndex;
        return copy;
    }

    /// <summary>
    /// Identity of the element this mesh belongs to, shared by every fragment of one leaf of one document;
    /// null when unknown.
    /// </summary>
    internal object? ElementKey { get; init; }

    /// <summary>Number of triangle faces in this mesh.</summary>
    public int TriangleCount => Indices.Count / 3;

    private int _geometryIndex = -1;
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

        if (Transform is null && (Parametric?.SurfaceBounds ?? BoundingBox) is { IsEmpty: false } localBounds)
        {
            _cachedWorldBounds = localBounds;
            return localBounds;
        }

        var transform = Transform;
        var vertices = Vertices;
        if (Parametric is { } round && vertices.Count == 0)
        {
            vertices = [round.SurfaceBounds.Min];
        }
        else if (Text is not null && BoundingBox is { IsEmpty: false } textBounds)
        {
            var (a, b) = (textBounds.Min, textBounds.Max);
            vertices = [a, new(b.X, a.Y, a.Z), new(a.X, b.Y, a.Z), new(a.X, a.Y, b.Z),
                new(a.X, b.Y, b.Z), new(b.X, a.Y, b.Z), new(b.X, b.Y, a.Z), b];
        }
        else if (getVertices is not null)
        {
            vertices = getVertices(this);
            transform = null; // The caller already supplied world vertices.
        }

        // Keep array dispatch outside the scalar loop so array warm-up doesn't skew its JIT profile.
        var matrix = transform?.ToMatrix4x4();
        var bounds = vertices switch
        {
            Vector3d[] points when matrix is null => LocalBounds(points, cancellationToken),
            Vector3d[] points when Vector256.IsHardwareAccelerated && matrix is not null =>
                TransformedBounds(points, matrix, cancellationToken),
            _ => BoundsOf(vertices, matrix, cancellationToken),
        };
        _cachedWorldBounds = bounds;
        return bounds;
    }

    private static BoundingBox3d BoundsOf(IReadOnlyList<Vector3d> vertices, double[]? matrix, CancellationToken cancellationToken)
    {
        int count = vertices.Count;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;

        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var v = vertices[i];
            if (matrix is not null && !TryTransform(v, matrix, out v))
            {
                // GetWorldVertices falls back to the entire local buffer, not just the invalid point.
                return BoundsOf(vertices, null, cancellationToken);
            }

            if (v.X < minX) minX = v.X;
            if (v.Y < minY) minY = v.Y;
            if (v.Z < minZ) minZ = v.Z;
            if (v.X > maxX) maxX = v.X;
            if (v.Y > maxY) maxY = v.Y;
            if (v.Z > maxZ) maxZ = v.Z;
        }

        return new BoundingBox3d(new(minX, minY, minZ), new(maxX, maxY, maxZ));
    }

    // A long first scan can otherwise spend most of its time in the unoptimized tier.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static BoundingBox3d LocalBounds(Vector3d[] vertices, CancellationToken cancellationToken)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;

        for (int i = 0; i < vertices.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var v = vertices[i];
            if (v.X < minX) minX = v.X;
            if (v.Y < minY) minY = v.Y;
            if (v.Z < minZ) minZ = v.Z;
            if (v.X > maxX) maxX = v.X;
            if (v.Y > maxY) maxY = v.Y;
            if (v.Z > maxZ) maxZ = v.Z;
        }

        return new BoundingBox3d(new(minX, minY, minZ), new(maxX, maxY, maxZ));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static BoundingBox3d TransformedBounds(Vector3d[] vertices, double[] matrix, CancellationToken cancellationToken)
    {
        // Transform XYZ together in the same order as TryTransform. The fourth lane is unused.
        var x = Vector256.Create(matrix, 0);
        var y = Vector256.Create(matrix, 4);
        var z = Vector256.Create(matrix, 8);
        var translation = Vector256.Create(matrix, 12);
        var min = Vector256.Create(double.PositiveInfinity);
        var max = Vector256.Create(double.NegativeInfinity);

        for (int i = 0; i < vertices.Length; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var v = vertices[i];
            var point = x * v.X + y * v.Y + z * v.Z + translation;
            if (!double.IsFinite(point[0]) || !double.IsFinite(point[1]) || !double.IsFinite(point[2]))
            {
                return LocalBounds(vertices, cancellationToken);
            }

            // Strict comparisons keep the first signed zero on ties, like the scalar loop.
            min = Vector256.ConditionalSelect(Vector256.LessThan(point, min), point, min);
            max = Vector256.ConditionalSelect(Vector256.GreaterThan(point, max), point, max);
        }

        return new BoundingBox3d(new(min[0], min[1], min[2]), new(max[0], max[1], max[2]));
    }

    /// <summary>
    /// Returns vertices transformed into world space coordinates by <see cref="Transform"/>.
    /// If no transform is assigned, returns <see cref="Vertices"/>.
    /// </summary>
    public IReadOnlyList<Vector3d> GetWorldVertices() => TransformVertices(default);

    internal IReadOnlyList<Vector3d> TransformVertices(CancellationToken cancellationToken, bool requireFinite = false)
    {
        var vertices = Vertices;
        if (Transform is null)
        {
            return vertices;
        }

        double[] m = Transform.ToMatrix4x4();
        var world = new Vector3d[vertices.Count];
        for (int i = 0; i < vertices.Count; i++)
        {
            if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (!TryTransform(vertices[i], m, out world[i]))
            {
                if (requireFinite)
                {
                    throw new InvalidDataException($"Source mesh {Id} has a non-finite world transform.");
                }

                return vertices;
            }
        }

        return world;
    }

    private static bool TryTransform(Vector3d v, double[] m, out Vector3d result)
    {
        result = new(
            v.X * m[0] + v.Y * m[4] + v.Z * m[8] + m[12],
            v.X * m[1] + v.Y * m[5] + v.Z * m[9] + m[13],
            v.X * m[2] + v.Y * m[6] + v.Z * m[10] + m[14]);
        return double.IsFinite(result.X) && double.IsFinite(result.Y) && double.IsFinite(result.Z);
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
