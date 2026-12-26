namespace NwcIO.Internal;

/// <summary>Stops an open whose recorded source path a caller's check rejected, before geometry is decoded.</summary>
internal sealed class NwcSourceRejectedException(string? sourcePath, DateTime? sourceTimestampUtc)
    : Exception($"The file was made from '{sourcePath}'.")
{
    public string? SourcePath { get; } = sourcePath;

    /// <summary>When the recorded source was last changed, if the header says.</summary>
    public DateTime? SourceTimestampUtc { get; } = sourceTimestampUtc;
}
