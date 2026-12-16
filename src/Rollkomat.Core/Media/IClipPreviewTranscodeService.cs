namespace Rollkomat.Core.Media;

/// <summary>
/// Coded video dimensions and normalized clockwise display rotation (0, 90, 180, or 270 degrees)
/// read from container displaymatrix / rotate metadata.
/// </summary>
public sealed record VideoDisplayOrientation(int CodedWidth, int CodedHeight, int ClockwiseRotationDegrees);

/// <summary>
/// Result of transcoding a single source video clip into a temporary WPF-compatible H.264/AAC preview file.
/// </summary>
public sealed record ClipPreviewTranscodeResult(string PreviewFilePath, string TempDirectory);

/// <summary>
/// Read-only helper service for the Workspace Clip Preview window: probes container rotation metadata
/// (so portrait phone/camera videos display upright in WPF MediaElement) and provides an automatic
/// temporary H.264/AAC FFmpeg fallback when native Windows Media Foundation cannot decode a clip.
/// </summary>
public interface IClipPreviewTranscodeService
{
    /// <summary>
    /// Probes coded dimensions and container display rotation metadata strictly read-only via FFprobe.
    /// Returns <c>(0, 0, 0)</c> when metadata cannot be determined.
    /// </summary>
    Task<VideoDisplayOrientation> ProbeDisplayOrientationAsync(
        string sourceVideoPath,
        CancellationToken cancellationToken);

    /// <summary>
    /// Transcodes <paramref name="sourceVideoPath"/> strictly read-only into a temporary H.264/AAC .mp4
    /// suitable for WPF <c>MediaElement</c> playback.
    /// </summary>
    Task<ClipPreviewTranscodeResult> TranscodeCompatiblePreviewAsync(
        string sourceVideoPath,
        CancellationToken cancellationToken);

    /// <summary>
    /// Best-effort recursive deletion of a temporary clip preview directory.
    /// </summary>
    void SafeDeleteTempDirectory(string? tempDirectory);
}
