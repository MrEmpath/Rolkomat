using Rollkomat.Core.Domain.Editor;

namespace Rollkomat.Core.Media;

/// <summary>
/// Probed read-only media information for a video, still image, or audio file added to Module 3.
/// </summary>
public sealed record EditorProbedMediaInfo(
    string FilePath,
    EditorClipKind Kind,
    double DurationSeconds,
    bool HasAudioStream,
    int Width,
    int Height,
    double Fps,
    string VideoCodec = "");

/// <summary>
/// Strictly read-only media probing and playhead still-frame extraction service for Module 3 Stage 3A.
/// </summary>
public interface IEditorFramePreviewService
{
    /// <summary>
    /// Probes technical metadata for a video, still image, or audio file without modifying the file.
    /// </summary>
    Task<EditorProbedMediaInfo> ProbeMediaAsync(
        string filePath,
        double defaultStillDurationSeconds,
        CancellationToken cancellationToken);

    /// <summary>
    /// Extracts a single downscaled JPEG frame directly into memory (pipe:1, no temp files)
    /// from <paramref name="videoFilePath"/> at <paramref name="sourceTimestampSeconds"/>.
    /// </summary>
    Task<byte[]?> ExtractVideoFrameJpegAsync(
        string videoFilePath,
        double sourceTimestampSeconds,
        int maxWidthPixels,
        CancellationToken cancellationToken);
}
