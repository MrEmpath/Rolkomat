namespace Rollkomat.Core.Media;

/// <summary>
/// Holds three downscaled JPEG thumbnails sampled at 25%, 50%, and 75% of a source video clip's duration.
/// </summary>
public sealed record WorkspaceClipThumbnails(
    byte[] Thumb25JpegBytes,
    byte[] Thumb50JpegBytes,
    byte[] Thumb75JpegBytes,
    double DurationSeconds,
    bool LoadedFromCache);

/// <summary>
/// Read-only media service that extracts and caches 25% / 50% / 75% JPEG thumbnails
/// for video clips shown in the Module 2 Workspace.
/// </summary>
public interface IWorkspaceThumbnailService
{
    /// <summary>
    /// Loads cached thumbnails from the clip's sidecar cache (<c>&lt;video&gt;.rollkomat.thumbs</c>,
    /// or fallback cache under <c>%LocalAppData%\Rollkomat\ThumbCache</c>) when up-to-date,
    /// otherwise extracts 25%, 50%, and 75% frames strictly read-only via FFmpeg and persists the cache atomically.
    /// Returns <see langword="null"/> when the source file is missing, unsupported, or undecodable.
    /// </summary>
    Task<WorkspaceClipThumbnails?> GetOrGenerateVideoThumbnailsAsync(
        string videoFilePath,
        double? knownDurationSeconds,
        CancellationToken cancellationToken);
}
