using Rollkomat.Core.Domain.Assembly;

namespace Rollkomat.Core.Media;

/// <summary>
/// Input parameters for rendering a lightweight, temporary in-app preview .mp4 of a Module 2 timeline.
/// </summary>
public sealed record PreviewRenderRequest(
    ReelOrientation Orientation,
    SupportedFrameRate FrameRate,
    FrameScalingMode ScalingMode,
    bool MuteOriginalClipAudio,
    string? AudioTrackPath,
    double AudioStartOffsetSeconds,
    IReadOnlyList<TimelineSlot> TimelineSlots);

/// <summary>
/// Output descriptor pointing to the temporary rendered preview file and its isolated temp directory.
/// </summary>
public sealed record PreviewRenderResult(
    string PreviewVideoPath,
    string TempDirectoryPath,
    double TotalDurationSeconds);

/// <summary>
/// Renders lightweight, read-only temporary reel previews via FFmpeg for playback inside Rollkomat.
/// Implementations MUST NEVER modify source video, image, or audio files.
/// </summary>
public interface IPreviewRenderService
{
    Task<PreviewRenderResult> RenderPreviewAsync(
        PreviewRenderRequest request,
        IProgress<ReelOperationProgress>? progress,
        CancellationToken cancellationToken);
}
