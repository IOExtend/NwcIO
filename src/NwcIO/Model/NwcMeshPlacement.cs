using System.Numerics;
using NwcIO.Internal.Parsing;

namespace NwcIO.Model;

/// <summary>Receives a leaf's preorder ID, its borrowed placement, and the document's effective length unit.</summary>
public delegate void NwcMeshPlacementHandler(int leafId, NwcMeshPlacement placement, NwcLengthUnit unit);

/// <summary>A read-only view of a placed geometry record. Copy any data needed after the callback returns.</summary>
public readonly ref struct NwcMeshPlacement
{
    private readonly GeometryRecord _geometry;
    private readonly ref readonly Fragment _fragment;

    internal NwcMeshPlacement(int id, GeometryRecord geometry, in Fragment fragment, bool hasTransform,
        BoundingBox3d? parametricBounds, NwcMaterial? material)
    {
        Id = id;
        _geometry = geometry;
        _fragment = ref fragment;
        HasTransform = hasTransform;
        BoundingBox = parametricBounds ?? geometry.Bounds;
        TransformBoundingBox = hasTransform ? parametricBounds ?? fragment.Bounds : null;
        Material = material;
    }

    /// <summary>Zero-based fragment index; skipped point-cloud references keep their indices.</summary>
    public int Id { get; }

    /// <summary>Zero-based geometry record index, shared by instances of that record.</summary>
    public int GeometryIndex => _fragment.Record - 1;

    /// <inheritdoc cref="NwcMesh.Vertices"/>
    public IReadOnlyList<Vector3d> Vertices => _geometry.Vertices;
    /// <inheritdoc cref="NwcMesh.Indices"/>
    public IReadOnlyList<int> Indices => _geometry.Indices;
    /// <inheritdoc cref="NwcMesh.LineIndices"/>
    public IReadOnlyList<int> LineIndices => _geometry.LineIndices;
    /// <inheritdoc cref="NwcMesh.Normals"/>
    public IReadOnlyList<Vector3d>? Normals => _geometry.Normals;
    /// <inheritdoc cref="NwcMesh.TexCoords"/>
    public IReadOnlyList<Vector2>? TexCoords => _geometry.TexCoords;
    /// <inheritdoc cref="NwcMesh.LineColors"/>
    public IReadOnlyList<RgbaColor>? LineColors => _geometry.LineColors;
    /// <inheritdoc cref="NwcMesh.IsPointSet"/>
    public bool IsPointSet => _geometry.IsPoints;
    /// <inheritdoc cref="NwcMesh.PointColors"/>
    public IReadOnlyList<RgbaColor>? PointColors => _geometry.PointColors;
    /// <inheritdoc cref="NwcMesh.Text"/>
    public string? Text => _geometry.Text;
    /// <inheritdoc cref="NwcMesh.TextStyleIndex"/>
    public int? TextStyleIndex => _geometry.TextStyleIndex;
    /// <inheritdoc cref="NwcMesh.BoundingBox"/>
    public BoundingBox3d BoundingBox { get; }
    /// <inheritdoc cref="NwcMesh.RoundGeometry"/>
    public NwcRoundGeometry? RoundGeometry => _geometry.Parametric?.RoundGeometry;
    /// <inheritdoc cref="NwcMesh.Material"/>
    public NwcMaterial? Material { get; }

    /// <summary>Whether the reader was asked to supply the transform. Otherwise the pose is identity.</summary>
    public bool HasTransform { get; }
    /// <inheritdoc cref="NwcTransform.BoundingBox"/>
    public BoundingBox3d? TransformBoundingBox { get; }
    /// <inheritdoc cref="NwcTransform.Translation"/>
    public Vector3d Translation => HasTransform ? _fragment.Translation : Vector3d.Zero;
    /// <inheritdoc cref="NwcTransform.Rotation"/>
    public Quaterniond Rotation => HasTransform ? _fragment.Rotation : Quaterniond.Identity;
    /// <inheritdoc cref="NwcTransform.Scale"/>
    public double Scale => HasTransform ? _fragment.Scale : 1;
    /// <summary>Explicit row-major affine transform, or empty for a uniform or disabled pose.</summary>
    public ReadOnlySpan<double> Matrix => HasTransform ? _fragment.Matrix : default;
}
