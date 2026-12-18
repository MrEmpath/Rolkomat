using Rollkomat.Core.Domain;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Media;
using Rollkomat.Core.Scanning;

namespace Rollkomat.Core.Validation;

/// <summary>
/// Defensive validator for Module 2 reel project configuration, workspace assets,
/// timeline slots, rhythmic BPM/cadence parameters, preview requests, and standalone .rkmproj file paths.
/// </summary>
public sealed class ReelProjectValidator
{
    public const int MaxProjectNameLength = 100;
    public const int MaxPromptLength = 4000;
    public const double MinTargetDurationSeconds = 3.0;
    public const double MaxTargetDurationSeconds = 600.0;
    public const double MinRepeatGapSeconds = 0.0;
    public const double MaxRepeatGapSeconds = 300.0;
    public const double MinBpm = 30.0;
    public const double MaxBpm = 300.0;
    public const double MaxAudioStartOffsetSeconds = 86400.0;
    public const double MaxBeatOffsetSeconds = 60.0;
    public const double MinStillDurationSeconds = 0.5;
    public const double MaxStillDurationSeconds = 120.0;
    public const string ProjectFileExtension = ".rkmproj";

    public static readonly IReadOnlySet<string> SupportedImageExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg",
            ".jpeg",
            ".png",
            ".bmp"
        };

    public static readonly IReadOnlySet<string> SupportedAudioExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3"
        };

    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();
    private static readonly char[] InvalidPathChars = Path.GetInvalidPathChars();

    /// <summary>
    /// Validates a <see cref="ReelAssemblyRequest"/> prior to beat-grid calculation or local AI execution.
    /// </summary>
    public ValidationResult ValidateAssemblyRequest(ReelAssemblyRequest? request, bool requireExistingPaths = true)
    {
        if (request is null)
        {
            return ValidationResult.Failure(["Reel assembly request cannot be null."]);
        }

        var errors = new List<string>();

        ValidateProjectName(request.ProjectName, errors);
        ValidateEnums(
            request.ResolutionPreset,
            request.Orientation,
            request.FrameRate,
            request.ScalingMode,
            request.ExportFormat,
            request.CutCadence,
            errors);

        if (!Enum.IsDefined(request.SelectionMode))
        {
            errors.Add("Selected iterative clip selection mode is not supported.");
        }

        if (!Enum.IsDefined(request.VarietyLevel))
        {
            errors.Add("Selected reel variety level is not supported.");
        }

        ValidateNumericRange(request.TargetDurationSeconds, MinTargetDurationSeconds, MaxTargetDurationSeconds, "Target reel duration", "seconds", errors);
        ValidateNumericRange(request.MinRepeatGapSeconds, MinRepeatGapSeconds, MaxRepeatGapSeconds, "Minimum clip repeat gap", "seconds", errors);
        ValidateNumericRange(request.AudioStartOffsetSeconds, 0.0, MaxAudioStartOffsetSeconds, "Audio start offset", "seconds", errors);
        ValidateNumericRange(request.BeatOffsetSeconds, 0.0, MaxBeatOffsetSeconds, "Beat offset", "seconds", errors);

        ValidateOptionalBpm(request.EffectiveBpm, errors);
        ValidateOptionalAudioTrack(request.AudioTrackPath, requireExistingPaths, errors);
        ValidatePrompt(request.AssemblyPrompt, requirePrompt: true, errors);

        if (request.ReadyAssets is null || request.ReadyAssets.Count == 0)
        {
            errors.Add("Workspace must contain at least one ready video clip (with .rollkomat.json sidecar) or still image.");
        }
        else
        {
            for (int i = 0; i < request.ReadyAssets.Count; i++)
            {
                LoadedWorkspaceAsset? loaded = request.ReadyAssets[i];
                if (loaded is null || loaded.Asset is null)
                {
                    errors.Add($"Ready workspace asset #{i + 1} cannot be null.");
                    continue;
                }

                if (loaded.Status != WorkspaceAssetStatus.Ready)
                {
                    errors.Add($"Asset '{loaded.DisplayName}' is not ready for assembly ({loaded.Status}).");
                    continue;
                }

                ValidateWorkspaceAsset(loaded.Asset, i + 1, requireExistingPaths, errors);
            }
        }

        if (request.ExistingSlots is not null)
        {
            ValidateTimelineSlots(request.ExistingSlots, requireExistingPaths: false, errors);
        }

        return errors.Count == 0 ? ValidationResult.Success() : ValidationResult.Failure(errors);
    }

    /// <summary>
    /// Validates a <see cref="PreviewRenderRequest"/> before invoking FFmpeg.
    /// </summary>
    public ValidationResult ValidatePreviewRequest(PreviewRenderRequest? request, bool requireExistingPaths = true)
    {
        if (request is null)
        {
            return ValidationResult.Failure(["Preview render request cannot be null."]);
        }

        var errors = new List<string>();

        if (!Enum.IsDefined(request.Orientation))
        {
            errors.Add("Selected reel orientation is not supported.");
        }

        if (!Enum.IsDefined(request.FrameRate))
        {
            errors.Add("Selected frame rate (FPS) is not supported.");
        }

        if (!Enum.IsDefined(request.ScalingMode))
        {
            errors.Add("Selected frame scaling mode is not supported.");
        }

        ValidateNumericRange(request.AudioStartOffsetSeconds, 0.0, MaxAudioStartOffsetSeconds, "Audio start offset", "seconds", errors);
        ValidateOptionalAudioTrack(request.AudioTrackPath, requireExistingPaths, errors);

        if (request.TimelineSlots is null || request.TimelineSlots.Count == 0)
        {
            errors.Add("Cannot render preview because the timeline has no slots.");
        }
        else
        {
            ValidateTimelineSlots(request.TimelineSlots, requireExistingPaths, errors);
        }

        return errors.Count == 0 ? ValidationResult.Success() : ValidationResult.Failure(errors);
    }

    /// <summary>
    /// Validates a persisted <see cref="ReelProjectDocument"/> before saving or after loading from disk.
    /// Rejects null collections, null items, path traversal, disallowed extensions, and non-finite timestamps.
    /// </summary>
    public ValidationResult ValidateProjectDocument(ReelProjectDocument? document)
    {
        if (document is null)
        {
            return ValidationResult.Failure(["Project document cannot be null."]);
        }

        var errors = new List<string>();

        ValidateProjectName(document.ProjectName, errors);
        ValidateEnums(
            document.ResolutionPreset,
            document.Orientation,
            document.FrameRate,
            document.ScalingMode,
            document.ExportFormat,
            document.CutCadence,
            errors);

        ValidateNumericRange(document.TargetDurationSeconds, MinTargetDurationSeconds, MaxTargetDurationSeconds, "Target reel duration", "seconds", errors);
        ValidateNumericRange(document.MinRepeatGapSeconds, MinRepeatGapSeconds, MaxRepeatGapSeconds, "Minimum clip repeat gap", "seconds", errors);
        ValidateNumericRange(document.AudioStartOffsetSeconds, 0.0, MaxAudioStartOffsetSeconds, "Audio start offset", "seconds", errors);
        ValidateNumericRange(document.BeatOffsetSeconds, 0.0, MaxBeatOffsetSeconds, "Beat offset", "seconds", errors);

        ValidateOptionalBpm(document.DetectedBpm, errors);
        ValidateOptionalBpm(document.ManualBpm, errors);
        ValidateOptionalAudioTrack(document.AudioTrackPath, requireExistingPaths: false, errors);
        ValidatePrompt(document.AssemblyPrompt, requirePrompt: false, errors);

        if (document.WorkspaceAssets is null)
        {
            errors.Add("Project document is missing the 'workspace_assets' collection.");
        }
        else
        {
            for (int i = 0; i < document.WorkspaceAssets.Count; i++)
            {
                ValidateWorkspaceAsset(document.WorkspaceAssets[i], i + 1, requireExistingPaths: false, errors);
            }
        }

        if (document.TimelineSlots is null)
        {
            errors.Add("Project document is missing the 'timeline_slots' collection.");
        }
        else
        {
            ValidateTimelineSlots(document.TimelineSlots, requireExistingPaths: false, errors);
        }

        if (document.VideoEditorTimeline is not null)
        {
            var editorValidator = new EditorTimelineValidator();
            ValidationResult editorResult = editorValidator.ValidateDocument(document.VideoEditorTimeline);
            if (!editorResult.IsValid)
            {
                errors.AddRange(editorResult.Errors);
            }
        }

        return errors.Count == 0 ? ValidationResult.Success() : ValidationResult.Failure(errors);
    }

    /// <summary>
    /// Validates a target .rkmproj file path so project storage never overwrites source media or sidecars.
    /// </summary>
    public ValidationResult ValidateProjectFilePath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return ValidationResult.Failure(["Project file path is required."]);
        }

        string trimmed = filePath.Trim();
        if (!IsSafeAbsolutePath(trimmed, out string reason))
        {
            return ValidationResult.Failure([$"Project file path is invalid: {reason}"]);
        }

        if (trimmed.EndsWith(VideoFileDiscoveryService.SidecarSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return ValidationResult.Failure(["Project file cannot overwrite a Module 1 .rollkomat.json sidecar file."]);
        }

        string extension = Path.GetExtension(trimmed);
        if (!string.Equals(extension, ProjectFileExtension, StringComparison.OrdinalIgnoreCase))
        {
            return ValidationResult.Failure([$"Project file must use the '{ProjectFileExtension}' extension."]);
        }

        return ValidationResult.Success();
    }

    /// <summary>
    /// Validates an individual candidate filesystem path (drag-and-drop, file picker, or folder picker).
    /// </summary>
    public static bool IsSafeAbsolutePath(string? path, out string reason)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            reason = "path cannot be empty.";
            return false;
        }

        string trimmed = path.Trim();
        if (ContainsControlCharacters(trimmed) || trimmed.IndexOfAny(InvalidPathChars) >= 0)
        {
            reason = "contains invalid or control characters.";
            return false;
        }

        string[] segments = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment == ".."))
        {
            reason = "parent directory traversal ('..') is not permitted.";
            return false;
        }

        if (!Path.IsPathFullyQualified(trimmed))
        {
            reason = "must be a fully qualified local Windows path.";
            return false;
        }

        try
        {
            _ = Path.GetFullPath(trimmed);
        }
        catch (Exception)
        {
            reason = "could not be parsed as a valid Windows filesystem path.";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// Validates an optional standalone .mp3 path before running FFprobe or local BPM detection.
    /// </summary>
    public ValidationResult ValidateAudioTrackForAnalysis(string? audioTrackPath)
    {
        if (string.IsNullOrWhiteSpace(audioTrackPath))
        {
            return ValidationResult.Failure(["Select an .mp3 audio track first."]);
        }

        var errors = new List<string>();
        ValidateOptionalAudioTrack(audioTrackPath, requireExistingPaths: true, errors);
        return errors.Count == 0 ? ValidationResult.Success() : ValidationResult.Failure(errors);
    }

    private static void ValidateTimelineSlots(
        IReadOnlyList<TimelineSlot> slots,
        bool requireExistingPaths,
        List<string> errors)
    {
        for (int i = 0; i < slots.Count; i++)
        {
            TimelineSlot? slot = slots[i];
            int displayIndex = i + 1;

            if (slot is null)
            {
                errors.Add($"Timeline slot #{displayIndex} cannot be null.");
                continue;
            }

            if (slot.SlotIndex < 1)
            {
                errors.Add($"Timeline slot #{displayIndex} must have a positive slot index.");
            }

            if (!Enum.IsDefined(slot.AssetKind))
            {
                errors.Add($"Timeline slot #{displayIndex} has an unsupported asset kind.");
            }

            if (!IsSafeAbsolutePath(slot.AssetFilePath, out string pathReason))
            {
                errors.Add($"Timeline slot #{displayIndex} has an invalid asset path: {pathReason}");
            }
            else
            {
                string trimmedPath = slot.AssetFilePath.Trim();
                string ext = Path.GetExtension(trimmedPath);
                if (slot.AssetKind == WorkspaceAssetKind.Video &&
                    !VideoFileDiscoveryService.SupportedVideoExtensions.Contains(ext))
                {
                    errors.Add($"Timeline slot #{displayIndex} references an unsupported video extension '{ext}'.");
                }
                else if (slot.AssetKind == WorkspaceAssetKind.StillImage &&
                         !SupportedImageExtensions.Contains(ext))
                {
                    errors.Add($"Timeline slot #{displayIndex} references an unsupported still image extension '{ext}'.");
                }

                if (requireExistingPaths && !File.Exists(trimmedPath))
                {
                    errors.Add($"Timeline slot #{displayIndex} references a missing file: '{trimmedPath}'.");
                }
            }

            if (!double.IsFinite(slot.TimelineStartSeconds) ||
                !double.IsFinite(slot.TimelineEndSeconds) ||
                slot.TimelineStartSeconds < 0.0 ||
                slot.TimelineEndSeconds <= slot.TimelineStartSeconds)
            {
                errors.Add($"Timeline slot #{displayIndex} has invalid timeline start/end bounds.");
            }

            if (!double.IsFinite(slot.SourceInSeconds) ||
                !double.IsFinite(slot.SourceOutSeconds) ||
                slot.SourceInSeconds < 0.0 ||
                slot.SourceOutSeconds <= slot.SourceInSeconds)
            {
                errors.Add($"Timeline slot #{displayIndex} has invalid source in/out bounds.");
            }
        }
    }

    private static void ValidateProjectName(string? projectName, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(projectName))
        {
            errors.Add("Project name is required.");
            return;
        }

        string trimmed = projectName.Trim();
        if (trimmed.Length > MaxProjectNameLength)
        {
            errors.Add($"Project name must not exceed {MaxProjectNameLength} characters.");
        }

        if (trimmed.IndexOfAny(InvalidFileNameChars) >= 0 || ContainsControlCharacters(trimmed))
        {
            errors.Add("Project name contains unsupported filename or control characters.");
        }

        if (trimmed is "." or "..")
        {
            errors.Add("Project name cannot be '.' or '..'.");
        }
    }

    private static void ValidateEnums(
        VideoResolutionPreset resolutionPreset,
        ReelOrientation orientation,
        SupportedFrameRate frameRate,
        FrameScalingMode scalingMode,
        ExportFormat exportFormat,
        CutCadenceMode cutCadence,
        List<string> errors)
    {
        if (!Enum.IsDefined(resolutionPreset))
        {
            errors.Add("Selected video resolution preset is not supported.");
        }

        if (!Enum.IsDefined(orientation))
        {
            errors.Add("Selected reel orientation is not supported.");
        }

        if (!Enum.IsDefined(frameRate))
        {
            errors.Add("Selected frame rate (FPS) is not supported.");
        }

        if (!Enum.IsDefined(scalingMode))
        {
            errors.Add("Selected frame scaling mode is not supported.");
        }

        if (!Enum.IsDefined(exportFormat))
        {
            errors.Add("Selected VEGAS Pro 19 export format is not supported.");
        }

        if (!Enum.IsDefined(cutCadence))
        {
            errors.Add("Selected cut cadence mode is not supported.");
        }
    }

    private static void ValidateNumericRange(
        double value,
        double min,
        double max,
        string label,
        string unit,
        List<string> errors)
    {
        if (!double.IsFinite(value) || value < min || value > max)
        {
            errors.Add($"{label} must be between {min:0.##} and {max:0.##} {unit}.");
        }
    }

    private static void ValidateOptionalBpm(double? bpm, List<string> errors)
    {
        if (!bpm.HasValue)
        {
            return;
        }

        if (!double.IsFinite(bpm.Value) || bpm.Value < MinBpm || bpm.Value > MaxBpm)
        {
            errors.Add($"BPM must be a finite number between {MinBpm:0} and {MaxBpm:0}.");
        }
    }

    private static void ValidateOptionalAudioTrack(string? audioTrackPath, bool requireExistingPaths, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(audioTrackPath))
        {
            return;
        }

        string trimmed = audioTrackPath.Trim();
        if (!IsSafeAbsolutePath(trimmed, out string reason))
        {
            errors.Add($"Audio track path is invalid: {reason}");
            return;
        }

        string extension = Path.GetExtension(trimmed);
        if (!SupportedAudioExtensions.Contains(extension))
        {
            errors.Add("Audio track must be an .mp3 file.");
        }

        if (requireExistingPaths && !File.Exists(trimmed))
        {
            errors.Add($"Audio track file does not exist: '{trimmed}'.");
        }
    }

    private static void ValidatePrompt(string? prompt, bool requirePrompt, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            if (requirePrompt)
            {
                errors.Add("An assembly prompt is required to guide the local editing LLM.");
            }

            return;
        }

        string trimmed = prompt.Trim();
        if (trimmed.Length > MaxPromptLength)
        {
            errors.Add($"Assembly prompt must not exceed {MaxPromptLength} characters.");
        }

        foreach (char ch in trimmed)
        {
            if (char.IsControl(ch) && ch is not ('\r' or '\n' or '\t'))
            {
                errors.Add("Assembly prompt contains disallowed control characters.");
                return;
            }
        }
    }

    private static void ValidateWorkspaceAsset(
        WorkspaceAsset? asset,
        int displayIndex,
        bool requireExistingPaths,
        List<string> errors)
    {
        if (asset is null)
        {
            errors.Add($"Workspace asset #{displayIndex} cannot be null.");
            return;
        }

        if (!IsSafeAbsolutePath(asset.FilePath, out string reason))
        {
            errors.Add($"Workspace asset #{displayIndex} has an invalid path: {reason}");
            return;
        }

        if (!Enum.IsDefined(asset.Kind))
        {
            errors.Add($"Workspace asset #{displayIndex} has an unsupported asset kind.");
            return;
        }

        string ext = Path.GetExtension(asset.FilePath.Trim());
        if (asset.Kind == WorkspaceAssetKind.Video)
        {
            if (!VideoFileDiscoveryService.SupportedVideoExtensions.Contains(ext))
            {
                errors.Add($"Workspace video #{displayIndex} has an unsupported extension '{ext}'.");
            }
        }
        else
        {
            if (!SupportedImageExtensions.Contains(ext))
            {
                errors.Add($"Workspace still image #{displayIndex} must be .jpg, .jpeg, .png, or .bmp.");
            }

            if (!double.IsFinite(asset.StillDurationSeconds) ||
                asset.StillDurationSeconds < MinStillDurationSeconds ||
                asset.StillDurationSeconds > MaxStillDurationSeconds)
            {
                errors.Add(
                    $"Still image #{displayIndex} duration must be between {MinStillDurationSeconds:0.#} and {MaxStillDurationSeconds:0} seconds.");
            }

            if (!Enum.IsDefined(asset.StillPlacement))
            {
                errors.Add($"Still image #{displayIndex} has an invalid placement option.");
            }
        }

        if (requireExistingPaths && !File.Exists(asset.FilePath.Trim()))
        {
            errors.Add($"Workspace asset #{displayIndex} no longer exists on disk: '{asset.FilePath}'.");
        }
    }

    private static bool ContainsControlCharacters(string value)
    {
        foreach (char ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }
}
