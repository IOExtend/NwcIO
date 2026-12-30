using NwcIO.Model;

namespace NwcIO.Scene;

/// <summary>Review state for a scene viewpoint with the source's length scale and mapped scene element IDs.</summary>
public sealed record NwcSceneViewpointReview(
    NwcSavedViewpoint Source,
    double MetresPerUnit,
    IReadOnlyList<long>? HiddenElementIds,
    IReadOnlyDictionary<long, RgbaColor>? AppearanceOverrides)
{
    /// <summary>First scene model from the source document whose visibility the hidden list replaces, or null when unknown.</summary>
    public long? SourceModelId { get; init; }

    /// <summary>Last scene model from the same document, including linked models, or null for a single model.</summary>
    public long? LastSourceModelId { get; init; }
}
