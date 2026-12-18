using Rollkomat.Core.Configuration;

namespace Rollkomat.Core.Validation;

/// <summary>
/// Defensive validator for <see cref="VideoEditorSettings"/> before persisting user changes
/// or resolving portable FFmpeg/cache directories.
/// </summary>
public sealed class VideoEditorSettingsValidator
{
    public const int MaxPathLength = 400;

    /// <summary>
    /// Validates all hardware, preview, audio, export, timeline, and portable path settings.
    /// </summary>
    public ValidationResult Validate(VideoEditorSettings? settings)
    {
        if (settings is null)
        {
            return ValidationResult.Failure(["Video Editor settings cannot be null."]);
        }

        var errors = new List<string>();

        if (!Enum.IsDefined(settings.HardwareProfile))
        {
            errors.Add("Selected hardware profile is not supported.");
        }

        if (!Enum.IsDefined(settings.PreviewQuality))
        {
            errors.Add("Selected preview quality preset is not supported.");
        }

        if (!Enum.IsDefined(settings.PreviewFpsMode))
        {
            errors.Add("Selected preview FPS cap is not supported.");
        }

        if (!Enum.IsDefined(settings.HardwareDecoderMode))
        {
            errors.Add("Selected hardware decoder mode is not supported.");
        }

        if (!Enum.IsDefined(settings.SkiaBackendMode))
        {
            errors.Add("Selected renderer surface backend is not supported.");
        }

        if (settings.DecodeThreads < VideoEditorSettings.MinDecodeThreads ||
            settings.DecodeThreads > VideoEditorSettings.MaxDecodeThreads)
        {
            errors.Add(
                $"Decode threads must be between {VideoEditorSettings.MinDecodeThreads} (Auto) and {VideoEditorSettings.MaxDecodeThreads}.");
        }

        if (settings.FrameCacheSizeMb < VideoEditorSettings.MinFrameCacheSizeMb ||
            settings.FrameCacheSizeMb > VideoEditorSettings.MaxFrameCacheSizeMb)
        {
            errors.Add(
                $"Frame cache size must be between {VideoEditorSettings.MinFrameCacheSizeMb} and {VideoEditorSettings.MaxFrameCacheSizeMb} MB.");
        }

        if (!Enum.IsDefined(settings.AudioBackend))
        {
            errors.Add("Selected audio output backend is not supported.");
        }

        if (settings.AudioLatencyMs < VideoEditorSettings.MinAudioLatencyMs ||
            settings.AudioLatencyMs > VideoEditorSettings.MaxAudioLatencyMs)
        {
            errors.Add(
                $"Audio buffer latency must be between {VideoEditorSettings.MinAudioLatencyMs} and {VideoEditorSettings.MaxAudioLatencyMs} ms.");
        }

        if (settings.AudioSampleRate is not (44100 or 48000))
        {
            errors.Add("Audio sample rate must be 44100 Hz or 48000 Hz.");
        }

        if (!Enum.IsDefined(settings.SpeedAudioPolicy))
        {
            errors.Add("Selected speed-change audio policy is not supported.");
        }

        if (!Enum.IsDefined(settings.DefaultExportEncoder))
        {
            errors.Add("Selected default MP4 export encoder is not supported.");
        }

        if (!Enum.IsDefined(settings.DefaultExportQuality))
        {
            errors.Add("Selected default MP4 export quality preset is not supported.");
        }

        if (!double.IsFinite(settings.DefaultTransitionDurationSeconds) ||
            settings.DefaultTransitionDurationSeconds < VideoEditorSettings.MinTransitionDurationSeconds ||
            settings.DefaultTransitionDurationSeconds > VideoEditorSettings.MaxTransitionDurationSeconds)
        {
            errors.Add(
                $"Default transition duration must be between {VideoEditorSettings.MinTransitionDurationSeconds:0.#} and {VideoEditorSettings.MaxTransitionDurationSeconds:0.#} seconds.");
        }

        if (!double.IsFinite(settings.DefaultStillDurationSeconds) ||
            settings.DefaultStillDurationSeconds < VideoEditorSettings.MinStillDurationSeconds ||
            settings.DefaultStillDurationSeconds > VideoEditorSettings.MaxStillDurationSeconds)
        {
            errors.Add(
                $"Default still image duration must be between {VideoEditorSettings.MinStillDurationSeconds:0.#} and {VideoEditorSettings.MaxStillDurationSeconds:0.#} seconds.");
        }

        if (settings.UndoHistoryLimit < VideoEditorSettings.MinUndoHistoryLimit ||
            settings.UndoHistoryLimit > VideoEditorSettings.MaxUndoHistoryLimit)
        {
            errors.Add(
                $"Undo history limit must be between {VideoEditorSettings.MinUndoHistoryLimit} and {VideoEditorSettings.MaxUndoHistoryLimit} steps.");
        }

        ValidateOptionalDirectoryPath(settings.PortableFfmpegSharedPath, "Portable FFmpeg / Shared DLL folder", errors);
        ValidateOptionalDirectoryPath(settings.PortableCacheDirectory, "Portable cache folder", errors);

        return errors.Count == 0 ? ValidationResult.Success() : ValidationResult.Failure(errors);
    }

    private static void ValidateOptionalDirectoryPath(string? path, string label, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string trimmed = path.Trim();
        if (trimmed.Length > MaxPathLength)
        {
            errors.Add($"{label} must not exceed {MaxPathLength} characters.");
            return;
        }

        if (!ReelProjectValidator.IsSafeAbsolutePath(trimmed, out string reason))
        {
            errors.Add($"{label} is invalid: {reason}");
        }
    }
}
