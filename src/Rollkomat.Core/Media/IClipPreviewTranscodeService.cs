namespace Rollkomat.Core.Media;

/// <summary>
/// Result of transcoding a single source video clip into a temporary WPF-compatible H.264/AAC preview file.
/// </summary>
public sealed record ClipPreviewTranscodeResult(string PreviewFilePath, string TempDirectory);

/// <summary>
/// Read-only fallback service that transcodes video clips unsupported by native Windows Media Foundation
/// (for example 10-bit H.265/HEVC, .mkv, .mxf, .mts) into a temporary playable H.264/AAC .mp4 under %TEMP%.
/// </summary>
public interface IClipPreviewTranscodeService
{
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
