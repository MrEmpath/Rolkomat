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
/// Exception thrown when FFmpeg fails to render a specific timeline slot (for example, a missing or corrupted media file).
/// Carries the exact slot index, filename, full path, lock flag, and FFmpeg diagnostic detail so the caller can either
/// abort (for Must-include/Locked slots) or auto-substitute an optional slot with another healthy scanned workspace clip.
/// </summary>
public sealed class PreviewSlotRenderException : InvalidOperationException
{
    public PreviewSlotRenderException(
        int slotIndex,
        string assetDisplayName,
        string assetFilePath,
        bool isLocked,
        string ffmpegError,
        Exception? innerException = null)
        : base(
            $"Preview render failed on slot #{slotIndex} ('{assetDisplayName}', path: '{assetFilePath}'): {ffmpegError}",
            innerException)
    {
        SlotIndex = slotIndex;
        AssetDisplayName = assetDisplayName;
        AssetFilePath = assetFilePath;
        IsLocked = isLocked;
        FfmpegError = ffmpegError;
    }

    public int SlotIndex { get; }
    public string AssetDisplayName { get; }
    public string AssetFilePath { get; }
    public bool IsLocked { get; }
    public string FfmpegError { get; }
}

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
