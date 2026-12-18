using System.Text.Json.Serialization;
using Rollkomat.Core.Domain.Assembly;

namespace Rollkomat.Core.Domain.Editor;

/// <summary>
/// Non-destructive per-clip color grading and 2D geometry adjustment parameters
/// (persisted in Stage 3A and rendered live in Stage 3B's SkiaSharp pipeline).
/// </summary>
public sealed record EditorClipAdjustments(
    [property: JsonPropertyName("brightness")] double Brightness = 0.0,
    [property: JsonPropertyName("contrast")] double Contrast = 1.0,
    [property: JsonPropertyName("saturation")] double Saturation = 1.0,
    [property: JsonPropertyName("exposure")] double Exposure = 0.0,
    [property: JsonPropertyName("temperature")] double Temperature = 0.0,
    [property: JsonPropertyName("tint")] double Tint = 0.0,
    [property: JsonPropertyName("scale")] double Scale = 1.0,
    [property: JsonPropertyName("position_x")] double PositionX = 0.0,
    [property: JsonPropertyName("position_y")] double PositionY = 0.0,
    [property: JsonPropertyName("rotation_degrees")] double RotationDegrees = 0.0,
    [property: JsonPropertyName("opacity")] double Opacity = 1.0)
{
    public static EditorClipAdjustments Neutral { get; } = new();
}

/// <summary>
/// Styling and normalized placement settings for a Text / Title clip on a Text track (T1..Tn).
/// Normalized positions (0.0..1.0) keep titles aligned across 9:16 and 16:9 canvas sizes.
/// </summary>
public sealed record EditorTextOverlay(
    [property: JsonPropertyName("text")] string Text = "New Title",
    [property: JsonPropertyName("font_family")] string FontFamily = "Segoe UI",
    [property: JsonPropertyName("font_size")] double FontSize = 56.0,
    [property: JsonPropertyName("text_color_hex")] string TextColorHex = "#FFFFFF",
    [property: JsonPropertyName("background_color_hex")] string BackgroundColorHex = "#99000000",
    [property: JsonPropertyName("outline_color_hex")] string OutlineColorHex = "#000000",
    [property: JsonPropertyName("outline_thickness")] double OutlineThickness = 2.0,
    [property: JsonPropertyName("is_bold")] bool IsBold = true,
    [property: JsonPropertyName("position_x")] double PositionX = 0.5,
    [property: JsonPropertyName("position_y")] double PositionY = 0.82)
{
    public static EditorTextOverlay DefaultTitle { get; } = new();
}

/// <summary>
/// Non-destructive transition metadata stored on a video or still clip edge (rendered live in Stage 3C).
/// </summary>
public sealed record EditorClipTransition(
    [property: JsonPropertyName("kind")] EditorTransitionKind Kind = EditorTransitionKind.None,
    [property: JsonPropertyName("duration_seconds")] double DurationSeconds = 0.4)
{
    public static EditorClipTransition None { get; } = new();
}

/// <summary>
/// Optional musical beat grid copied one-way from Module 2 for beat markers and Snap-to-Beats in Module 3.
/// </summary>
public sealed record EditorBeatGridReference(
    [property: JsonPropertyName("bpm")] double Bpm,
    [property: JsonPropertyName("beat_offset_seconds")] double BeatOffsetSeconds = 0.0,
    [property: JsonPropertyName("audio_start_offset_seconds")] double AudioStartOffsetSeconds = 0.0)
{
    [JsonIgnore]
    public double BeatIntervalSeconds => Bpm > 0.0 ? 60.0 / Bpm : 0.0;
}

/// <summary>
/// Read-only media asset staged in the Module 3 Editor Media Bin.
/// </summary>
public sealed record EditorMediaBinItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("file_path")] string FilePath,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("kind")] EditorClipKind Kind,
    [property: JsonPropertyName("duration_seconds")] double DurationSeconds,
    [property: JsonPropertyName("has_audio_stream")] bool HasAudioStream = false,
    [property: JsonPropertyName("width")] int Width = 0,
    [property: JsonPropertyName("height")] int Height = 0,
    [property: JsonPropertyName("fps")] double Fps = 0.0,
    [property: JsonPropertyName("video_codec")] string VideoCodec = "");

/// <summary>
/// Single timeline track (Video V1..Vn, Audio A1..An, or Text T1..Tn) in Module 3.
/// </summary>
public sealed record EditorTrack(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] EditorTrackKind Kind,
    [property: JsonPropertyName("order_index")] int OrderIndex,
    [property: JsonPropertyName("is_muted")] bool IsMuted = false,
    [property: JsonPropertyName("is_solo")] bool IsSolo = false,
    [property: JsonPropertyName("is_locked")] bool IsLocked = false,
    [property: JsonPropertyName("height_pixels")] double HeightPixels = 54.0);

/// <summary>
/// Non-destructive clip instance positioned on a specific Module 3 timeline track.
/// Source media files referenced by <see cref="SourceFilePath"/> are strictly read-only.
/// </summary>
public sealed record EditorClip(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("track_id")] string TrackId,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("kind")] EditorClipKind Kind,
    [property: JsonPropertyName("source_file_path")] string? SourceFilePath,
    [property: JsonPropertyName("timeline_start_seconds")] double TimelineStartSeconds,
    [property: JsonPropertyName("duration_seconds")] double DurationSeconds,
    [property: JsonPropertyName("source_in_seconds")] double SourceInSeconds,
    [property: JsonPropertyName("source_out_seconds")] double SourceOutSeconds,
    [property: JsonPropertyName("source_total_duration_seconds")] double SourceTotalDurationSeconds,
    [property: JsonPropertyName("has_audio_stream")] bool HasAudioStream = false,
    [property: JsonPropertyName("is_muted")] bool IsMuted = false,
    [property: JsonPropertyName("speed")] double Speed = 1.0,
    [property: JsonPropertyName("volume")] double Volume = 1.0,
    [property: JsonPropertyName("fade_in_seconds")] double FadeInSeconds = 0.0,
    [property: JsonPropertyName("fade_out_seconds")] double FadeOutSeconds = 0.0,
    [property: JsonPropertyName("linked_clip_group_id")] string? LinkedClipGroupId = null,
    [property: JsonPropertyName("adjustments")] EditorClipAdjustments? Adjustments = null,
    [property: JsonPropertyName("text_overlay")] EditorTextOverlay? TextOverlay = null,
    [property: JsonPropertyName("transition_in")] EditorClipTransition? TransitionIn = null,
    [property: JsonPropertyName("transition_out")] EditorClipTransition? TransitionOut = null,
    [property: JsonPropertyName("fade_curve")] EditorFadeCurve FadeCurve = EditorFadeCurve.SmoothSCurve)
{
    [JsonIgnore]
    public double TimelineEndSeconds => Math.Round(TimelineStartSeconds + DurationSeconds, 3);

    [JsonIgnore]
    public EditorClipAdjustments EffectiveAdjustments => Adjustments ?? EditorClipAdjustments.Neutral;

    [JsonIgnore]
    public EditorTextOverlay EffectiveTextOverlay => TextOverlay ?? EditorTextOverlay.DefaultTitle;

    [JsonIgnore]
    public EditorClipTransition EffectiveTransitionIn => TransitionIn ?? EditorClipTransition.None;

    [JsonIgnore]
    public EditorClipTransition EffectiveTransitionOut => TransitionOut ?? EditorClipTransition.None;

    /// <summary>
    /// Computes the read-only source media timestamp corresponding to <paramref name="timelineSeconds"/>.
    /// </summary>
    public double MapTimelineToSourceSeconds(double timelineSeconds)
    {
        if (Kind is EditorClipKind.StillImage or EditorClipKind.Text)
        {
            return 0.0;
        }

        double offset = Math.Max(0.0, timelineSeconds - TimelineStartSeconds);
        double safeSpeed = double.IsFinite(Speed) && Speed > 0.0 ? Speed : 1.0;
        double candidate = SourceInSeconds + (offset * safeSpeed);
        double upperBound = SourceOutSeconds > SourceInSeconds
            ? SourceOutSeconds
            : Math.Max(SourceInSeconds, SourceTotalDurationSeconds);
        return Math.Clamp(candidate, SourceInSeconds, upperBound);
    }

    /// <summary>
    /// Computes the read-only source media timestamp corresponding to <paramref name="timelineSeconds"/>,
    /// allowing beat-preserving transitions to read real source handles before <see cref="SourceInSeconds"/>
    /// or after <see cref="SourceOutSeconds"/> and smoothly edge-clamping to <c>[0, SourceTotalDurationSeconds]</c>
    /// (first/last frame freeze) when handle media is exhausted.
    /// </summary>
    public double MapTimelineToSourceSecondsWithHandles(double timelineSeconds)
    {
        if (Kind is EditorClipKind.StillImage or EditorClipKind.Text)
        {
            return 0.0;
        }

        double offset = timelineSeconds - TimelineStartSeconds;
        double safeSpeed = double.IsFinite(Speed) && Speed > 0.0 ? Speed : 1.0;
        double candidate = SourceInSeconds + (offset * safeSpeed);
        double totalUpper = SourceTotalDurationSeconds > 0.0
            ? SourceTotalDurationSeconds
            : Math.Max(SourceInSeconds, SourceOutSeconds);
        return Math.Clamp(candidate, 0.0, Math.Max(0.0, totalUpper));
    }
}

/// <summary>
/// Full persisted state of the Module 3 multi-track video editor, embedded inside .rkmproj v2.0.
/// </summary>
public sealed record EditorTimelineDocument(
    [property: JsonPropertyName("project_name")] string ProjectName,
    [property: JsonPropertyName("resolution_preset")] VideoResolutionPreset ResolutionPreset,
    [property: JsonPropertyName("orientation")] ReelOrientation Orientation,
    [property: JsonPropertyName("frame_rate")] SupportedFrameRate FrameRate,
    [property: JsonPropertyName("scaling_mode")] FrameScalingMode ScalingMode,
    [property: JsonPropertyName("beat_grid")] EditorBeatGridReference? BeatGrid,
    [property: JsonPropertyName("media_bin")] IReadOnlyList<EditorMediaBinItem> MediaBin,
    [property: JsonPropertyName("tracks")] IReadOnlyList<EditorTrack> Tracks,
    [property: JsonPropertyName("clips")] IReadOnlyList<EditorClip> Clips,
    [property: JsonPropertyName("playhead_seconds")] double PlayheadSeconds = 0.0,
    [property: JsonPropertyName("snap_to_beats")] bool SnapToBeats = true,
    [property: JsonPropertyName("ripple_edit")] bool RippleEdit = false,
    [property: JsonPropertyName("zoom_pixels_per_second")] double ZoomPixelsPerSecond = 48.0)
{
    /// <summary>
    /// Creates an empty starter multi-track timeline (T1 Text, V1 Video, A1 Clip Audio, A2 Music).
    /// </summary>
    public static EditorTimelineDocument CreateStarter(
        string projectName = "UntitledReel",
        VideoResolutionPreset resolutionPreset = VideoResolutionPreset.FullHd1080p,
        ReelOrientation orientation = ReelOrientation.Portrait9x16,
        SupportedFrameRate frameRate = SupportedFrameRate.Fps30,
        FrameScalingMode scalingMode = FrameScalingMode.FillCenterCrop,
        bool snapToBeats = true,
        bool rippleEdit = false)
    {
        return new EditorTimelineDocument(
            ProjectName: string.IsNullOrWhiteSpace(projectName) ? "UntitledReel" : projectName.Trim(),
            ResolutionPreset: resolutionPreset,
            Orientation: orientation,
            FrameRate: frameRate,
            ScalingMode: scalingMode,
            BeatGrid: null,
            MediaBin: Array.Empty<EditorMediaBinItem>(),
            Tracks:
            [
                new EditorTrack("track-t1", "T1 Text", EditorTrackKind.Text, 0, HeightPixels: 42.0),
                new EditorTrack("track-v1", "V1 Video", EditorTrackKind.Video, 1, HeightPixels: 62.0),
                new EditorTrack("track-a1", "A1 Clip Audio", EditorTrackKind.Audio, 2, HeightPixels: 50.0),
                new EditorTrack("track-a2", "A2 Music", EditorTrackKind.Audio, 3, HeightPixels: 50.0)
            ],
            Clips: Array.Empty<EditorClip>(),
            PlayheadSeconds: 0.0,
            SnapToBeats: snapToBeats,
            RippleEdit: rippleEdit,
            ZoomPixelsPerSecond: 48.0);
    }

    /// <summary>
    /// Total duration of the timeline computed from the furthest clip end (0.0 when empty).
    /// </summary>
    [JsonIgnore]
    public double TotalDurationSeconds => Clips.Count == 0
        ? 0.0
        : Math.Round(Clips.Max(c => c.TimelineEndSeconds), 3);
}
