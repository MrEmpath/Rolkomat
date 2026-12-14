using Rollkomat.Core.Domain.Scanning;

namespace Rollkomat.Core.Validation;

/// <summary>
/// Defensive validator for Module 1 video scanning requests before any filesystem
/// traversal, FFmpeg/FFprobe invocation, or local AI API call occurs.
/// </summary>
public sealed class VideoScanValidator
{
    public const int MaxPromptLength = 4000;
    public const double MinSamplingIntervalSeconds = 0.25;
    public const double MaxSamplingIntervalSeconds = 600.0;
    public const int MinFramesPerClip = 1;
    public const int MaxFramesPerClipLimit = 200;

    private static readonly char[] InvalidPathChars = Path.GetInvalidPathChars();

    /// <summary>
    /// Validates a <see cref="VideoScanRequest"/> without throwing on malformed input.
    /// </summary>
    public ValidationResult Validate(VideoScanRequest? request, bool requireExistingFolder = true)
    {
        if (request is null)
        {
            return ValidationResult.Failure(["Video scan request cannot be null."]);
        }

        var errors = new List<string>();

        ValidateSourceFolder(request.SourceFolderPath, requireExistingFolder, errors);
        ValidatePrompt(request.UserPrompt, errors);
        ValidateSamplingParameters(request.SamplingIntervalSeconds, request.MaxFramesPerClip, errors);

        if (!Enum.IsDefined(request.ExistingSidecarPolicy))
        {
            errors.Add("Selected existing-sidecar handling policy is not valid.");
        }

        return errors.Count == 0
            ? ValidationResult.Success()
            : ValidationResult.Failure(errors);
    }

    private static void ValidateSourceFolder(string? folderPath, bool requireExistingFolder, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            errors.Add("Source video folder path is required.");
            return;
        }

        string trimmed = folderPath.Trim();
        if (ContainsControlCharacters(trimmed) || trimmed.IndexOfAny(InvalidPathChars) >= 0)
        {
            errors.Add("Source video folder path contains invalid or control characters.");
            return;
        }

        string[] segments = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment == ".."))
        {
            errors.Add("Source video folder path must not contain parent directory traversal ('..').");
            return;
        }

        if (!Path.IsPathFullyQualified(trimmed))
        {
            errors.Add("Source video folder path must be a fully qualified local path.");
            return;
        }

        try
        {
            _ = Path.GetFullPath(trimmed);
        }
        catch (Exception)
        {
            errors.Add("Source video folder path is not a valid Windows filesystem path.");
            return;
        }

        if (requireExistingFolder && !Directory.Exists(trimmed))
        {
            errors.Add($"Source video folder does not exist: '{trimmed}'.");
        }
    }

    private static void ValidatePrompt(string? prompt, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            errors.Add("A scanning prompt is required.");
            return;
        }

        string trimmed = prompt.Trim();
        if (trimmed.Length > MaxPromptLength)
        {
            errors.Add($"Scanning prompt must not exceed {MaxPromptLength} characters.");
        }

        foreach (char ch in trimmed)
        {
            if (char.IsControl(ch) && ch is not ('\r' or '\n' or '\t'))
            {
                errors.Add("Scanning prompt contains disallowed control characters.");
                return;
            }
        }
    }

    private static void ValidateSamplingParameters(double intervalSeconds, int maxFramesPerClip, List<string> errors)
    {
        if (double.IsNaN(intervalSeconds) || double.IsInfinity(intervalSeconds) ||
            intervalSeconds < MinSamplingIntervalSeconds || intervalSeconds > MaxSamplingIntervalSeconds)
        {
            errors.Add(
                $"Sampling interval must be between {MinSamplingIntervalSeconds:0.##} and {MaxSamplingIntervalSeconds:0} seconds.");
        }

        if (maxFramesPerClip < MinFramesPerClip || maxFramesPerClip > MaxFramesPerClipLimit)
        {
            errors.Add(
                $"Maximum frames per clip must be between {MinFramesPerClip} and {MaxFramesPerClipLimit}.");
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
