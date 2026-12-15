using System.Text.Json.Serialization;

using Rollkomat.Core.Ai;

namespace Rollkomat.Core.Domain.Scanning;

/// <summary>
/// Immutable input payload for executing a Module 1 video folder scan.
/// </summary>
public sealed record VideoScanRequest(
    string SourceFolderPath,
    string UserPrompt,
    bool IncludeSubfolders = true,
    double SamplingIntervalSeconds = 2.0,
    int MaxFramesPerClip = 20,
    ExistingSidecarPolicy ExistingSidecarPolicy = ExistingSidecarPolicy.SkipExisting);

/// <summary>
/// Represents a discovered source video file and its paired sidecar file path.
/// </summary>
public sealed record DiscoveredVideoClip(
    string VideoFilePath,
    string SidecarFilePath,
    bool HasExistingSidecar);

/// <summary>
/// Technical video stream metadata extracted read-only via FFprobe.
/// Provides exact FPS, dimensions, and codec (e.g. h264, hevc) for downstream Module 2 and VEGAS Pro 19 export.
/// </summary>
public sealed record VideoTechnicalMetadata(
    [property: JsonPropertyName("duration_seconds")] double DurationSeconds,
    [property: JsonPropertyName("fps")] double Fps,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("total_frames")] long TotalFrames,
    [property: JsonPropertyName("codec")] string Codec);

/// <summary>
/// Represents a single temporary downscaled JPEG frame extracted read-only by FFmpeg.
/// </summary>
public sealed record SampledFrame(
    long FrameNumber,
    double TimestampSeconds,
    string Timecode,
    string ImageFilePath);

/// <summary>
/// Uniform per-frame analysis entry persisted inside a clip's sidecar JSON document.
/// </summary>
public sealed record FrameAnalysisEntry(
    [property: JsonPropertyName("frame_number")] long FrameNumber,
    [property: JsonPropertyName("timestamp_seconds")] double TimestampSeconds,
    [property: JsonPropertyName("timecode")] string Timecode,
    [property: JsonPropertyName("visual_description")] string VisualDescription,
    [property: JsonPropertyName("editor_notes")] string EditorNotes,
    [property: JsonPropertyName("sharpness_score")] int SharpnessScore,
    [property: JsonPropertyName("motion_level")] string MotionLevel);

/// <summary>
/// Uniform sidecar JSON schema (v1.0) saved alongside each scanned video clip.
/// The structure remains strictly identical regardless of the user's scanning prompt
/// so downstream Module 2 LLMs and VEGAS Pro 19 exporters can consume it deterministically.
/// </summary>
public sealed record ClipSidecarDocument(
    [property: JsonPropertyName("schema_version")] string SchemaVersion,
    [property: JsonPropertyName("scanned_at_utc")] DateTimeOffset ScannedAtUtc,
    [property: JsonPropertyName("source_file_name")] string SourceFileName,
    [property: JsonPropertyName("user_prompt")] string UserPrompt,
    [property: JsonPropertyName("model_id")] string ModelId,
    [property: JsonPropertyName("technical_metadata")] VideoTechnicalMetadata TechnicalMetadata,
    [property: JsonPropertyName("clip_summary")] string ClipSummary,
    [property: JsonPropertyName("overall_editor_notes")] string OverallEditorNotes,
    [property: JsonPropertyName("tags")] IReadOnlyList<string> Tags,
    [property: JsonPropertyName("frames")] IReadOnlyList<FrameAnalysisEntry> Frames)
{
    public const string CurrentSchemaVersion = "1.0";
}

/// <summary>
/// Real-time progress update emitted while scanning a folder of video clips.
/// </summary>
public sealed record ScanProgressUpdate(
    int CurrentClipIndex,
    int TotalClips,
    string CurrentClipName,
    int CurrentFrameIndex,
    int TotalFramesInClip,
    string Message,
    bool IsError = false,
    bool IsWarning = false,
    AiTelemetrySnapshot? Telemetry = null);

/// <summary>
/// Final outcome summary returned once a Module 1 batch scan completes or is cancelled.
/// </summary>
public sealed record ScanBatchSummary(
    int TotalDiscovered,
    int ProcessedCount,
    int SkippedCount,
    int FailedCount,
    bool WasCancelled,
    IReadOnlyList<string> Errors,
    AiTelemetrySnapshot? Telemetry = null);
