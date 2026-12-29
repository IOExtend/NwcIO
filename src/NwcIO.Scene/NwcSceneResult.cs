using IOScene;

namespace NwcIO.Scene;

/// <summary>The scene made from one Navisworks document by <see cref="NwcSceneReader"/>, what was lost on the way, and counts.</summary>
public sealed class NwcSceneResult
{
    /// <summary>The scene: one model with the document's selection tree, geometry, materials and property sets, in metres.</summary>
    public required SceneDocument Document { get; init; }

    /// <summary>
    /// What the conversion left out of the document it was given and could detect; empty when it detected nothing. It cannot report
    /// what was already missing from the document: one read with <see cref="NwcReaderOptions.ReadPropertyRecords"/>,
    /// <see cref="NwcReaderOptions.ReadMeshes"/> or <see cref="NwcReaderOptions.ReadMaterials"/> off does not record its options
    /// (see <see cref="NwcSceneReader.Read(NwcDocument, NwcSceneOptions)"/>).
    /// </summary>
    public IReadOnlyList<SceneDiagnostic> Diagnostics { get; init; } = [];

    /// <summary>Saved review state keyed by the corresponding viewpoint in <see cref="Document"/>.</summary>
    public IReadOnlyDictionary<SceneViewpoint, NwcSceneViewpointReview> ViewpointReviews { get; init; }
        = new Dictionary<SceneViewpoint, NwcSceneViewpointReview>();

    /// <summary>Scene element IDs hidden in the source documents' current visibility state.</summary>
    public IReadOnlyList<long> InitiallyHiddenElementIds { get; init; } = [];

    /// <summary>The number of elements in the scene: Revit element nodes plus leaves outside elements.</summary>
    public int ElementCount { get; init; }

    /// <summary>The number of those elements with an instance on themselves, on a part or on a twin.</summary>
    public int ElementsWithGeometry { get; init; }

    /// <summary>The number of geometries in the scene.</summary>
    public int GeometryCount { get; init; }

    /// <summary>The number of instances in the scene.</summary>
    public int InstanceCount { get; init; }

    /// <summary>The length unit used: <see cref="NwcSceneOptions.LengthUnit"/> when set, else <see cref="NwcDocument.LengthUnit"/>.</summary>
    public NwcLengthUnit LengthUnit { get; init; }

    /// <summary>Metres in one <see cref="LengthUnit"/> (0.3048 for feet); null when the unit is unknown.</summary>
    public double? MetresPerUnit { get; init; }
}
