using Rollkomat.Core.Domain.Assembly;

namespace Rollkomat.Core.Domain.Export;

/// <summary>
/// Input request for exporting a Module 2 reel timeline to a VEGAS Pro 19 interchange file.
/// </summary>
public sealed record TimelineExportRequest(
    string ProjectName,
    ExportFormat Format,
    string OutputFilePath,
    VideoResolutionPreset ResolutionPreset,
    ReelOrientation Orientation,
    SupportedFrameRate FrameRate,
    bool MuteOriginalClipAudio,
    string? AudioTrackPath,
    double AudioStartOffsetSeconds,
    IReadOnlyList<TimelineSlot> TimelineSlots,
    bool IncludeOverflowSlots = true);

/// <summary>
/// Read-only technical metadata probed via FFprobe prior to VEGAS Pro 19 timeline export.
/// </summary>
public sealed record ExportMediaProbeInfo(
    string FilePath,
    bool HasAudioStream,
    int AudioChannels,
    int AudioSampleRate,
    double ActualDurationSeconds,
    int Width,
    int Height,
    double SourceFps);

/// <summary>
/// Validated, bounds-clamped timeline event enriched with real read-only source media metadata
/// ready for deterministic emission across XML, VEGAS Text EDL, CMX 3600 EDL, and AAF exporters.
/// </summary>
public sealed record PreparedExportSlot(
    int ExportIndex,
    TimelineSlot OriginalSlot,
    double TimelineStartSeconds,
    double TimelineEndSeconds,
    double SlotEndSeconds,
    double SourceInSeconds,
    double SourceOutSeconds,
    bool HasAudioStream,
    int AudioChannels,
    int AudioSampleRate,
    int SourceWidth,
    int SourceHeight,
    double SourceFps,
    double SourceTotalDurationSeconds,
    bool WasClampedToClipLength)
{
    public double EventDurationSeconds => Math.Max(0.0, Math.Round(TimelineEndSeconds - TimelineStartSeconds, 3));
}

/// <summary>
/// Normalized, read-only timeline payload shared across all 4 VEGAS Pro 19 exporters.
/// </summary>
public sealed record PreparedTimelineExport(
    string ProjectName,
    int TargetWidth,
    int TargetHeight,
    SupportedFrameRate FrameRate,
    double ExactFps,
    int NominalTimebase,
    bool IsNtsc,
    bool MuteOriginalClipAudio,
    IReadOnlyList<PreparedExportSlot> Slots,
    string? AudioTrackPath,
    double AudioStartOffsetSeconds,
    double AudioPlayDurationSeconds,
    double AudioTotalDurationSeconds,
    int AudioTrackChannels,
    int AudioTrackSampleRate,
    double TotalTimelineDurationSeconds,
    IReadOnlyList<string> PreExportWarnings);

/// <summary>
/// Final outcome returned after exporting a VEGAS Pro 19 interchange file.
/// </summary>
public sealed record TimelineExportResult(
    string OutputFilePath,
    ExportFormat Format,
    int ExportedSlotCount,
    int ExportedClipAudioCount,
    bool IncludedMusicTrack,
    double TotalDurationSeconds,
    IReadOnlyList<string> Warnings,
    string SummaryMessage);

/// <summary>
/// Diagnostic status of the local Python + pyaaf2 companion environment required for binary AAF export.
/// </summary>
public sealed record AafEnvironmentCheckResult(
    bool IsAvailable,
    string PythonExecutablePath,
    string BridgeScriptPath,
    string? Pyaaf2Version,
    string Message);
