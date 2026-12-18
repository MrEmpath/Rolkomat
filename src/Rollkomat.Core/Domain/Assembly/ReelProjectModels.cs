using System.Text.Json.Serialization;
using Rollkomat.Core.Ai;
using Rollkomat.Core.Domain.Editor;
using Rollkomat.Core.Domain.Scanning;

namespace Rollkomat.Core.Domain.Assembly;

/// <summary>
/// Persisted workspace asset entry (source video clip or manual still image) referenced strictly read-only.
/// </summary>
public sealed record WorkspaceAsset(
    [property: JsonPropertyName("file_path")] string FilePath,
    [property: JsonPropertyName("kind")] WorkspaceAssetKind Kind,
    [property: JsonPropertyName("is_must_include")] bool IsMustInclude = false,
    [property: JsonPropertyName("still_duration_seconds")] double StillDurationSeconds = 3.0,
    [property: JsonPropertyName("still_placement")] StillImagePlacement StillPlacement = StillImagePlacement.AutoByPrompt);

/// <summary>
/// In-memory workspace asset hydrated with read-only sidecar metadata and disk readiness state.
/// </summary>
public sealed record LoadedWorkspaceAsset(
    string CatalogId,
    WorkspaceAsset Asset,
    WorkspaceAssetStatus Status,
    ClipSidecarDocument? Sidecar,
    string StatusMessage)
{
    public string DisplayName => Path.GetFileName(Asset.FilePath);

    public double DurationSeconds => Asset.Kind == WorkspaceAssetKind.StillImage
        ? Asset.StillDurationSeconds
        : Sidecar?.TechnicalMetadata.DurationSeconds ?? 0.0;
}

/// <summary>
/// Single assembled timeline slot representing one video subclip or still image on the reel timeline.
/// </summary>
public sealed record TimelineSlot(
    [property: JsonPropertyName("slot_index")] int SlotIndex,
    [property: JsonPropertyName("timeline_start_seconds")] double TimelineStartSeconds,
    [property: JsonPropertyName("timeline_end_seconds")] double TimelineEndSeconds,
    [property: JsonPropertyName("asset_file_path")] string AssetFilePath,
    [property: JsonPropertyName("asset_display_name")] string AssetDisplayName,
    [property: JsonPropertyName("asset_kind")] WorkspaceAssetKind AssetKind,
    [property: JsonPropertyName("source_in_seconds")] double SourceInSeconds,
    [property: JsonPropertyName("source_out_seconds")] double SourceOutSeconds,
    [property: JsonPropertyName("ai_rationale")] string AiRationale,
    [property: JsonPropertyName("is_locked")] bool IsLocked = false,
    [property: JsonPropertyName("is_overflow")] bool IsOverflow = false,
    [property: JsonPropertyName("original_audio_muted")] bool OriginalAudioMuted = true)
{
    [JsonIgnore]
    public double DurationSeconds => Math.Max(0.0, Math.Round(TimelineEndSeconds - TimelineStartSeconds, 3));
}

/// <summary>
/// Persisted Module 2 reel project document saved as a standalone .rkmproj JSON file
/// strictly separate from source media folders and clip .rollkomat.json sidecars.
/// </summary>
public sealed record ReelProjectDocument(
    [property: JsonPropertyName("schema_version")] string SchemaVersion,
    [property: JsonPropertyName("saved_at_utc")] DateTimeOffset SavedAtUtc,
    [property: JsonPropertyName("project_name")] string ProjectName,
    [property: JsonPropertyName("resolution_preset")] VideoResolutionPreset ResolutionPreset,
    [property: JsonPropertyName("orientation")] ReelOrientation Orientation,
    [property: JsonPropertyName("frame_rate")] SupportedFrameRate FrameRate,
    [property: JsonPropertyName("scaling_mode")] FrameScalingMode ScalingMode,
    [property: JsonPropertyName("export_format")] ExportFormat ExportFormat,
    [property: JsonPropertyName("target_duration_seconds")] double TargetDurationSeconds,
    [property: JsonPropertyName("min_repeat_gap_seconds")] double MinRepeatGapSeconds,
    [property: JsonPropertyName("mute_original_clip_audio")] bool MuteOriginalClipAudio,
    [property: JsonPropertyName("audio_track_path")] string? AudioTrackPath,
    [property: JsonPropertyName("audio_start_offset_seconds")] double AudioStartOffsetSeconds,
    [property: JsonPropertyName("detected_bpm")] double? DetectedBpm,
    [property: JsonPropertyName("manual_bpm")] double? ManualBpm,
    [property: JsonPropertyName("beat_offset_seconds")] double BeatOffsetSeconds,
    [property: JsonPropertyName("cut_cadence")] CutCadenceMode CutCadence,
    [property: JsonPropertyName("assembly_prompt")] string AssemblyPrompt,
    [property: JsonPropertyName("workspace_assets")] IReadOnlyList<WorkspaceAsset> WorkspaceAssets,
    [property: JsonPropertyName("timeline_slots")] IReadOnlyList<TimelineSlot> TimelineSlots,
    [property: JsonPropertyName("video_editor_timeline")] EditorTimelineDocument? VideoEditorTimeline = null)
{
    public const string CurrentSchemaVersion = "2.0";

    /// <summary>
    /// Effective BPM prioritizing manual correction over automatic detection.
    /// </summary>
    [JsonIgnore]
    public double? EffectiveBpm => ManualBpm ?? DetectedBpm;
}

/// <summary>
/// Structured diagnostic entry recording a defective file or per-slot local AI failure during Module 2 assembly or preview rendering.
/// </summary>
public sealed record AssemblyDefectRecord(
    string Stage,
    string AssetDisplayName,
    string AssetFilePath,
    bool IsMustInclude,
    bool IsLocked,
    string Reason,
    bool WasAutoSubstituted,
    string? SubstitutedWithDisplayName = null)
{
    /// <summary>
    /// Formats a single-line human-readable and copyable diagnostic entry.
    /// </summary>
    public string ToDiagnosticLine()
    {
        string flags = (IsMustInclude, IsLocked) switch
        {
            (true, true) => " [MUST-INCLUDE, LOCKED]",
            (true, false) => " [MUST-INCLUDE]",
            (false, true) => " [LOCKED]",
            _ => string.Empty
        };

        string action = WasAutoSubstituted
            ? (string.IsNullOrWhiteSpace(SubstitutedWithDisplayName)
                ? " -> Auto-substituted with another scanned clip."
                : $" -> Auto-substituted with '{SubstitutedWithDisplayName}'.")
            : " -> Operation aborted.";

        string pathPart = string.IsNullOrWhiteSpace(AssetFilePath) ? "(no file path)" : AssetFilePath;
        return $"[{Stage}]{flags} {AssetDisplayName} ({pathPart}) | Reason: {Reason}{action}";
    }
}

/// <summary>
/// Exception thrown when Module 2 reel assembly aborts due to a defective Must-include/Locked asset,
/// exhausted healthy workspace clips, or an unreachable/unhealthy LM Studio server.
/// Carries a full copyable diagnostic report and structured defect records for user inspection.
/// </summary>
public sealed class ReelAssemblyFaultException : InvalidOperationException
{
    public ReelAssemblyFaultException(
        string message,
        string fullDiagnosticReport,
        IReadOnlyList<AssemblyDefectRecord> defects,
        bool isLmStudioOffline = false)
        : base(message)
    {
        FullDiagnosticReport = fullDiagnosticReport ?? message;
        Defects = defects ?? Array.Empty<AssemblyDefectRecord>();
        IsLmStudioOffline = isLmStudioOffline;
    }

    public string FullDiagnosticReport { get; }
    public IReadOnlyList<AssemblyDefectRecord> Defects { get; }
    public bool IsLmStudioOffline { get; }
}

/// <summary>
/// Input payload for executing Module 2 timeline generation or selective unlocked-slot regeneration.
/// </summary>
public sealed record ReelAssemblyRequest(
    string ProjectName,
    VideoResolutionPreset ResolutionPreset,
    ReelOrientation Orientation,
    SupportedFrameRate FrameRate,
    FrameScalingMode ScalingMode,
    ExportFormat ExportFormat,
    double TargetDurationSeconds,
    double MinRepeatGapSeconds,
    bool MuteOriginalClipAudio,
    string? AudioTrackPath,
    double AudioStartOffsetSeconds,
    double? EffectiveBpm,
    double BeatOffsetSeconds,
    CutCadenceMode CutCadence,
    string AssemblyPrompt,
    IReadOnlyList<LoadedWorkspaceAsset> ReadyAssets,
    IReadOnlyList<TimelineSlot>? ExistingSlots = null,
    bool RegenerateUnlockedOnly = false,
    bool AllowMustIncludeOverflow = false,
    ReelSelectionMode SelectionMode = ReelSelectionMode.MiniPoolIterative,
    ReelVarietyLevel VarietyLevel = ReelVarietyLevel.Preset2Balanced,
    int? RandomSeed = null,
    IReadOnlySet<string>? PreviouslyUsedAssetPaths = null,
    IReadOnlyList<LoadedWorkspaceAsset>? AllWorkspaceAssets = null);

/// <summary>
/// Pre-flight capacity analysis used to detect Must-include overflow or short-clip cadence conflicts.
/// </summary>
public sealed record ReelCapacityAnalysis(
    double EffectiveBpm,
    double BeatDurationSeconds,
    double DefaultSlotDurationSeconds,
    int NormalSlotCount,
    int MustIncludeCount,
    bool HasMustIncludeOverflow,
    int EstimatedOverflowSlotCount,
    bool HasShortClipConflictForFixedCadence,
    string? AdvisoryMessage);

/// <summary>
/// Result returned by <see cref="Rollkomat.Core.Assembly.ReelAssemblyOrchestrator"/>.
/// </summary>
public sealed record ReelAssemblyResult(
    IReadOnlyList<TimelineSlot> Slots,
    string ModelUsed,
    bool ModelWasSwitched,
    IReadOnlyList<string> Warnings,
    int SeedUsed = 0,
    IReadOnlyList<AssemblyDefectRecord>? Defects = null,
    string? DiagnosticReport = null,
    AiTelemetrySnapshot? Telemetry = null);

/// <summary>
/// Real-time status/progress update emitted during Module 2 assembly or FFmpeg preview rendering.
/// </summary>
public sealed record ReelOperationProgress(
    double Percent,
    string Message,
    bool IsWarning = false,
    bool IsError = false,
    AiTelemetrySnapshot? Telemetry = null);
