using NwcIO.Model;

namespace NwcIO.Scene;

/// <summary>Review state for a scene viewpoint with the source's length scale and mapped scene element IDs.</summary>
public sealed record NwcSceneViewpointReview(
    NwcSavedViewpoint Source,
    double MetresPerUnit,
    IReadOnlyList<long>? HiddenElementIds,
    IReadOnlyDictionary<long, RgbaColor>? AppearanceOverrides);
