namespace NwcIO.Scene;

/// <summary>Options for <see cref="NwcSceneReader"/>.</summary>
public sealed class NwcSceneOptions
{
    internal const int DefaultMaxViewpointReviewEntries = 1 << 27;

    private int _maxViewpointReviewEntries = DefaultMaxViewpointReviewEntries;
    private long _maxTotalDecompressedBytes = NwcReaderOptions.Default.MaxTotalDecompressedBytes;

    /// <summary>
    /// Positive cap on the decompressed size of all container streams together, read by <see cref="NwcSceneReader.ReadLarge"/>
    /// (default: 2 GiB, as <see cref="NwcReaderOptions.MaxTotalDecompressedBytes"/>). The property-set streams of a model stay
    /// inflated until they are delivered, so the cap bounds that memory. A model with more inflated data needs a larger cap.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The assigned value is zero or negative.</exception>
    public long MaxTotalDecompressedBytes
    {
        get => _maxTotalDecompressedBytes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxTotalDecompressedBytes = value;
        }
    }

    /// <summary>
    /// The key of the scene model (<c>SceneModel.Key</c>), which with each element's <c>SourceId</c> forms the identity that may
    /// be stored outside the scene. Null uses the file name with its extension, for example <c>Tower.nwc</c>. Required when a
    /// document is converted from memory, where there is no file name. An empty key is invalid, and <see cref="NwcSceneReader"/>
    /// throws <see cref="ArgumentException"/> for it.
    /// </summary>
    public string? ModelKey { get; set; }

    /// <summary>The length unit of the document's coordinates and length values; when set, it replaces <see cref="NwcDocument.LengthUnit"/>.</summary>
    public NwcLengthUnit? LengthUnit { get; set; }

    /// <summary>Preserve drawable meshes without a tree node and use source coordinates for geometry whose scale is unknown.</summary>
    public bool PreserveGeometry { get; set; }

    /// <summary>
    /// Positive cap on the hidden element IDs and appearance overrides held by all of <see cref="NwcSceneResult.ViewpointReviews"/>
    /// together (default: 134,217,728). A view that would exceed it keeps its camera and section state but has neither list, with a
    /// <c>viewpoint-overrides-skipped</c> diagnostic. Raising the cap can increase memory use.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The assigned value is zero or negative.</exception>
    public int MaxViewpointReviewEntries
    {
        get => _maxViewpointReviewEntries;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxViewpointReviewEntries = value;
        }
    }
}
