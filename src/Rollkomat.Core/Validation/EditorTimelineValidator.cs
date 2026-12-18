using System.Text.RegularExpressions;
using Rollkomat.Core.Domain.Editor;
using Rollkomat.Core.Scanning;

namespace Rollkomat.Core.Validation;

/// <summary>
/// Defensive validator for Module 3 multi-track timelines, tracks, clips, adjustments,
/// text overlays, transitions, and allow-listed read-only media extensions.
/// </summary>
public sealed partial class EditorTimelineValidator
{
    public const int MaxTrackCount = 32;
    public const int MaxClipCount = 2000;
    public const int MaxTextLength = 500;
    public const int MaxDisplayNameLength = 160;
    public const double MinClipDurationSeconds = 0.1;
    public const double MaxClipDurationSeconds = 7200.0;
    public const double MinSpeed = 0.25;
    public const double MaxSpeed = 4.0;
    public const double MinVolume = 0.0;
    public const double MaxVolume = 2.0;
    public const double MinZoomPixelsPerSecond = 8.0;
    public const double MaxZoomPixelsPerSecond = 400.0;

    /// <summary>
    /// Audio extensions allowed for read-only import into Module 3 (expands Module 2's .mp3 with .wav).
    /// </summary>
    public static readonly IReadOnlySet<string> SupportedEditorAudioExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3",
            ".wav"
        };

    [GeneratedRegex("^#([0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$")]
    private static partial Regex HexColorRegex();

    /// <summary>
    /// Classifies a filesystem path by allow-listed extension into an <see cref="EditorClipKind"/>.
    /// </summary>
    public static bool TryClassifyMediaPath(string? filePath, out EditorClipKind kind)
    {
        kind = default;
        if (!ReelProjectValidator.IsSafeAbsolutePath(filePath, out _))
        {
            return false;
        }

        string ext = Path.GetExtension(filePath!.Trim());
        if (VideoFileDiscoveryService.SupportedVideoExtensions.Contains(ext))
        {
            kind = EditorClipKind.Video;
            return true;
        }

        if (ReelProjectValidator.SupportedImageExtensions.Contains(ext))
        {
            kind = EditorClipKind.StillImage;
            return true;
        }

        if (SupportedEditorAudioExtensions.Contains(ext))
        {
            kind = EditorClipKind.Audio;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Checks whether a clip of <paramref name="clipKind"/> may reside on a track of <paramref name="trackKind"/>.
    /// </summary>
    public static bool IsClipCompatibleWithTrack(EditorClipKind clipKind, EditorTrackKind trackKind) =>
        (clipKind, trackKind) switch
        {
            (EditorClipKind.Video, EditorTrackKind.Video) => true,
            (EditorClipKind.StillImage, EditorTrackKind.Video) => true,
            (EditorClipKind.Audio, EditorTrackKind.Audio) => true,
            (EditorClipKind.Text, EditorTrackKind.Text) => true,
            _ => false
        };

    /// <summary>
    /// Validates an entire <see cref="EditorTimelineDocument"/> before saving or after loading .rkmproj v2.0.
    /// </summary>
    public ValidationResult ValidateDocument(EditorTimelineDocument? document)
    {
        if (document is null)
        {
            return ValidationResult.Failure(["Video editor timeline document cannot be null."]);
        }

        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(document.ProjectName) ||
            document.ProjectName.Trim().Length > ReelProjectValidator.MaxProjectNameLength ||
            ContainsDisallowedControlCharacters(document.ProjectName, allowNewLines: false))
        {
            errors.Add($"Video editor project name is required, must not contain control characters, and must not exceed {ReelProjectValidator.MaxProjectNameLength} characters.");
        }

        if (!Enum.IsDefined(document.ResolutionPreset))
        {
            errors.Add("Video editor resolution preset is not supported.");
        }

        if (!Enum.IsDefined(document.Orientation))
        {
            errors.Add("Video editor orientation is not supported.");
        }

        if (!Enum.IsDefined(document.FrameRate))
        {
            errors.Add("Video editor frame rate is not supported.");
        }

        if (!Enum.IsDefined(document.ScalingMode))
        {
            errors.Add("Video editor scaling mode is not supported.");
        }

        if (!double.IsFinite(document.PlayheadSeconds) || document.PlayheadSeconds < 0.0 || document.PlayheadSeconds > MaxClipDurationSeconds * 2.0)
        {
            errors.Add("Video editor playhead position must be a non-negative finite time in seconds.");
        }

        if (!double.IsFinite(document.ZoomPixelsPerSecond) ||
            document.ZoomPixelsPerSecond < MinZoomPixelsPerSecond ||
            document.ZoomPixelsPerSecond > MaxZoomPixelsPerSecond)
        {
            errors.Add($"Timeline zoom must be between {MinZoomPixelsPerSecond:0} and {MaxZoomPixelsPerSecond:0} px/s.");
        }

        if (document.BeatGrid is not null)
        {
            if (!double.IsFinite(document.BeatGrid.Bpm) ||
                document.BeatGrid.Bpm < ReelProjectValidator.MinBpm ||
                document.BeatGrid.Bpm > ReelProjectValidator.MaxBpm)
            {
                errors.Add($"Editor beat grid BPM must be between {ReelProjectValidator.MinBpm:0} and {ReelProjectValidator.MaxBpm:0}.");
            }

            if (!double.IsFinite(document.BeatGrid.BeatOffsetSeconds) ||
                document.BeatGrid.BeatOffsetSeconds < 0.0 ||
                document.BeatGrid.BeatOffsetSeconds > ReelProjectValidator.MaxBeatOffsetSeconds)
            {
                errors.Add("Editor beat grid offset is out of range.");
            }

            if (!double.IsFinite(document.BeatGrid.AudioStartOffsetSeconds) ||
                document.BeatGrid.AudioStartOffsetSeconds < 0.0 ||
                document.BeatGrid.AudioStartOffsetSeconds > ReelProjectValidator.MaxAudioStartOffsetSeconds)
            {
                errors.Add("Editor beat grid audio start offset is out of range.");
            }
        }

        var trackMap = new Dictionary<string, EditorTrack>(StringComparer.OrdinalIgnoreCase);
        if (document.Tracks is null || document.Tracks.Count == 0)
        {
            errors.Add("Video editor timeline must contain at least one track.");
        }
        else if (document.Tracks.Count > MaxTrackCount)
        {
            errors.Add($"Video editor timeline cannot exceed {MaxTrackCount} tracks.");
        }
        else
        {
            for (int i = 0; i < document.Tracks.Count; i++)
            {
                EditorTrack? track = document.Tracks[i];
                if (track is null)
                {
                    errors.Add($"Editor track #{i + 1} cannot be null.");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(track.Id))
                {
                    errors.Add($"Editor track #{i + 1} is missing an identifier.");
                    continue;
                }

                if (!trackMap.TryAdd(track.Id.Trim(), track))
                {
                    errors.Add($"Duplicate editor track id '{track.Id}'.");
                }

                if (string.IsNullOrWhiteSpace(track.Name) || track.Name.Trim().Length > MaxDisplayNameLength)
                {
                    errors.Add($"Editor track #{i + 1} has an invalid name.");
                }

                if (!Enum.IsDefined(track.Kind))
                {
                    errors.Add($"Editor track '{track.Name}' has an unsupported track kind.");
                }

                if (!double.IsFinite(track.HeightPixels) || track.HeightPixels < 28.0 || track.HeightPixels > 220.0)
                {
                    errors.Add($"Editor track '{track.Name}' has an invalid height.");
                }
            }
        }

        if (document.MediaBin is not null)
        {
            for (int i = 0; i < document.MediaBin.Count; i++)
            {
                EditorMediaBinItem? item = document.MediaBin[i];
                if (item is null)
                {
                    errors.Add($"Editor media bin item #{i + 1} cannot be null.");
                    continue;
                }

                if (!Enum.IsDefined(item.Kind) || item.Kind == EditorClipKind.Text)
                {
                    errors.Add($"Editor media bin item #{i + 1} has an unsupported media kind.");
                    continue;
                }

                ValidateMediaPathMatchesKind(item.FilePath, item.Kind, allowVideoContainerForAudio: false, $"Media bin item #{i + 1}", errors);

                if (!double.IsFinite(item.DurationSeconds) || item.DurationSeconds <= 0.0 || item.DurationSeconds > MaxClipDurationSeconds)
                {
                    errors.Add($"Editor media bin item '{item.DisplayName}' has an invalid duration.");
                }

                if (!string.IsNullOrEmpty(item.VideoCodec) &&
                    (item.VideoCodec.Length > 64 || ContainsDisallowedControlCharacters(item.VideoCodec, allowNewLines: false)))
                {
                    errors.Add($"Editor media bin item '{item.DisplayName}' has an invalid video codec identifier.");
                }
            }
        }

        if (document.Clips is null)
        {
            errors.Add("Video editor timeline is missing the 'clips' collection.");
        }
        else if (document.Clips.Count > MaxClipCount)
        {
            errors.Add($"Video editor timeline cannot exceed {MaxClipCount} clips.");
        }
        else
        {
            var clipIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < document.Clips.Count; i++)
            {
                EditorClip? clip = document.Clips[i];
                if (clip is null)
                {
                    errors.Add($"Editor clip #{i + 1} cannot be null.");
                    continue;
                }

                ValidateClip(clip, i + 1, trackMap, clipIds, errors);
            }
        }

        return errors.Count == 0 ? ValidationResult.Success() : ValidationResult.Failure(errors);
    }

    private static void ValidateClip(
        EditorClip clip,
        int displayIndex,
        Dictionary<string, EditorTrack> trackMap,
        HashSet<string> clipIds,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(clip.Id))
        {
            errors.Add($"Editor clip #{displayIndex} is missing an identifier.");
        }
        else if (!clipIds.Add(clip.Id.Trim()))
        {
            errors.Add($"Duplicate editor clip id '{clip.Id}'.");
        }

        if (!Enum.IsDefined(clip.Kind))
        {
            errors.Add($"Editor clip #{displayIndex} has an unsupported clip kind.");
            return;
        }

        if (string.IsNullOrWhiteSpace(clip.TrackId) || !trackMap.TryGetValue(clip.TrackId.Trim(), out EditorTrack? track))
        {
            errors.Add($"Editor clip #{displayIndex} references an unknown track '{clip.TrackId}'.");
        }
        else if (!IsClipCompatibleWithTrack(clip.Kind, track.Kind))
        {
            errors.Add($"Editor clip #{displayIndex} ({clip.Kind}) is incompatible with track '{track.Name}' ({track.Kind}).");
        }

        if (string.IsNullOrWhiteSpace(clip.DisplayName) || clip.DisplayName.Trim().Length > MaxDisplayNameLength)
        {
            errors.Add($"Editor clip #{displayIndex} has an invalid display name.");
        }

        if (clip.Kind != EditorClipKind.Text)
        {
            // Audio clips on A1..An may reference either standalone audio (.mp3/.wav)
            // or the embedded audio stream of an allow-listed video container (.mp4/.mov/etc.).
            ValidateMediaPathMatchesKind(
                clip.SourceFilePath,
                clip.Kind,
                allowVideoContainerForAudio: clip.Kind == EditorClipKind.Audio,
                $"Editor clip #{displayIndex}",
                errors);
        }

        if (!double.IsFinite(clip.TimelineStartSeconds) || clip.TimelineStartSeconds < 0.0)
        {
            errors.Add($"Editor clip #{displayIndex} has a negative or invalid timeline start.");
        }

        if (!double.IsFinite(clip.DurationSeconds) ||
            clip.DurationSeconds < MinClipDurationSeconds ||
            clip.DurationSeconds > MaxClipDurationSeconds)
        {
            errors.Add($"Editor clip #{displayIndex} duration must be between {MinClipDurationSeconds:0.##} and {MaxClipDurationSeconds:0} seconds.");
        }

        if (!double.IsFinite(clip.Speed) || clip.Speed < MinSpeed || clip.Speed > MaxSpeed)
        {
            errors.Add($"Editor clip #{displayIndex} speed must be between {MinSpeed:0.##}x and {MaxSpeed:0.##}x.");
        }

        if (!double.IsFinite(clip.Volume) || clip.Volume < MinVolume || clip.Volume > MaxVolume)
        {
            errors.Add($"Editor clip #{displayIndex} volume must be between {MinVolume:0.##} and {MaxVolume:0.##}.");
        }

        if (!double.IsFinite(clip.FadeInSeconds) || clip.FadeInSeconds < 0.0 ||
            !double.IsFinite(clip.FadeOutSeconds) || clip.FadeOutSeconds < 0.0)
        {
            errors.Add($"Editor clip #{displayIndex} fade durations must be non-negative.");
        }

        if (!Enum.IsDefined(clip.FadeCurve))
        {
            errors.Add($"Editor clip #{displayIndex} has an unsupported audio fade curve.");
        }

        if (clip.Kind is EditorClipKind.Video or EditorClipKind.Audio)
        {
            if (!double.IsFinite(clip.SourceInSeconds) ||
                !double.IsFinite(clip.SourceOutSeconds) ||
                !double.IsFinite(clip.SourceTotalDurationSeconds) ||
                clip.SourceInSeconds < 0.0 ||
                clip.SourceOutSeconds <= clip.SourceInSeconds ||
                clip.SourceTotalDurationSeconds <= 0.0 ||
                clip.SourceOutSeconds > clip.SourceTotalDurationSeconds + 0.05)
            {
                errors.Add($"Editor clip #{displayIndex} has out-of-range source in/out bounds.");
            }
        }

        if (clip.Adjustments is not null)
        {
            ValidateAdjustments(clip.Adjustments, displayIndex, errors);
        }

        if (clip.TextOverlay is not null)
        {
            ValidateTextOverlay(clip.TextOverlay, displayIndex, errors);
        }

        if (clip.TransitionIn is not null)
        {
            ValidateTransition(clip.TransitionIn, displayIndex, "in", errors);
        }

        if (clip.TransitionOut is not null)
        {
            ValidateTransition(clip.TransitionOut, displayIndex, "out", errors);
        }
    }

    private static void ValidateMediaPathMatchesKind(
        string? filePath,
        EditorClipKind kind,
        bool allowVideoContainerForAudio,
        string label,
        List<string> errors)
    {
        if (!ReelProjectValidator.IsSafeAbsolutePath(filePath, out string reason))
        {
            errors.Add($"{label} has an invalid file path: {reason}");
            return;
        }

        string ext = Path.GetExtension(filePath!.Trim());
        bool allowed = kind switch
        {
            EditorClipKind.Video => VideoFileDiscoveryService.SupportedVideoExtensions.Contains(ext),
            EditorClipKind.StillImage => ReelProjectValidator.SupportedImageExtensions.Contains(ext),
            EditorClipKind.Audio => SupportedEditorAudioExtensions.Contains(ext) ||
                                    (allowVideoContainerForAudio && VideoFileDiscoveryService.SupportedVideoExtensions.Contains(ext)),
            _ => false
        };

        if (!allowed)
        {
            errors.Add($"{label} uses unsupported extension '{ext}' for {kind}.");
        }
    }

    private static void ValidateAdjustments(EditorClipAdjustments adj, int displayIndex, List<string> errors)
    {
        if (!double.IsFinite(adj.Brightness) || adj.Brightness < -1.0 || adj.Brightness > 1.0 ||
            !double.IsFinite(adj.Contrast) || adj.Contrast < 0.0 || adj.Contrast > 3.0 ||
            !double.IsFinite(adj.Saturation) || adj.Saturation < 0.0 || adj.Saturation > 3.0 ||
            !double.IsFinite(adj.Exposure) || adj.Exposure < -2.0 || adj.Exposure > 2.0 ||
            !double.IsFinite(adj.Temperature) || adj.Temperature < -1.0 || adj.Temperature > 1.0 ||
            !double.IsFinite(adj.Tint) || adj.Tint < -1.0 || adj.Tint > 1.0 ||
            !double.IsFinite(adj.Scale) || adj.Scale < 0.1 || adj.Scale > 5.0 ||
            !double.IsFinite(adj.PositionX) || adj.PositionX < -2.0 || adj.PositionX > 2.0 ||
            !double.IsFinite(adj.PositionY) || adj.PositionY < -2.0 || adj.PositionY > 2.0 ||
            !double.IsFinite(adj.RotationDegrees) || adj.RotationDegrees < -360.0 || adj.RotationDegrees > 360.0 ||
            !double.IsFinite(adj.Opacity) || adj.Opacity < 0.0 || adj.Opacity > 1.0)
        {
            errors.Add($"Editor clip #{displayIndex} contains out-of-range adjustment values.");
        }
    }

    private static void ValidateTextOverlay(EditorTextOverlay overlay, int displayIndex, List<string> errors)
    {
        if (overlay.Text is null || overlay.Text.Length > MaxTextLength || ContainsDisallowedControlCharacters(overlay.Text, allowNewLines: true))
        {
            errors.Add($"Editor clip #{displayIndex} text overlay exceeds {MaxTextLength} characters or contains disallowed control characters.");
        }

        if (string.IsNullOrWhiteSpace(overlay.FontFamily) || overlay.FontFamily.Length > 100 || ContainsDisallowedControlCharacters(overlay.FontFamily, allowNewLines: false))
        {
            errors.Add($"Editor clip #{displayIndex} text overlay has an invalid font family.");
        }

        if (!double.IsFinite(overlay.FontSize) || overlay.FontSize < 8.0 || overlay.FontSize > 300.0)
        {
            errors.Add($"Editor clip #{displayIndex} text font size must be between 8 and 300.");
        }

        if (!HexColorRegex().IsMatch(overlay.TextColorHex ?? string.Empty) ||
            !HexColorRegex().IsMatch(overlay.BackgroundColorHex ?? string.Empty) ||
            !HexColorRegex().IsMatch(overlay.OutlineColorHex ?? string.Empty))
        {
            errors.Add($"Editor clip #{displayIndex} text overlay contains an invalid hex color.");
        }

        if (!double.IsFinite(overlay.OutlineThickness) || overlay.OutlineThickness < 0.0 || overlay.OutlineThickness > 20.0 ||
            !double.IsFinite(overlay.PositionX) || overlay.PositionX < 0.0 || overlay.PositionX > 1.0 ||
            !double.IsFinite(overlay.PositionY) || overlay.PositionY < 0.0 || overlay.PositionY > 1.0)
        {
            errors.Add($"Editor clip #{displayIndex} text overlay position or outline is out of range.");
        }
    }

    private static void ValidateTransition(EditorClipTransition transition, int displayIndex, string edge, List<string> errors)
    {
        if (!Enum.IsDefined(transition.Kind))
        {
            errors.Add($"Editor clip #{displayIndex} has an unsupported {edge} transition kind.");
        }

        if (!double.IsFinite(transition.DurationSeconds) || transition.DurationSeconds < 0.0 || transition.DurationSeconds > 10.0)
        {
            errors.Add($"Editor clip #{displayIndex} has an invalid {edge} transition duration.");
        }
    }

    private static bool ContainsDisallowedControlCharacters(string? text, bool allowNewLines)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (char ch in text)
        {
            if (char.IsControl(ch) && (!allowNewLines || ch is not ('\r' or '\n')))
            {
                return true;
            }
        }

        return false;
    }
}
