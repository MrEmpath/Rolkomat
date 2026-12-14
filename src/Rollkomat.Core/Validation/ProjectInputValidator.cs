using Rollkomat.Core.Domain;

namespace Rollkomat.Core.Validation;

/// <summary>
/// Example defensive input validation layer for Rollkomat.
/// Rejects null, empty, out-of-range, malformed, and path-traversal inputs before any
/// filesystem inspection, external CLI call (FFmpeg/Python), or local AI request runs.
/// </summary>
public sealed class ProjectInputValidator
{
    public const int MaxProjectNameLength = 100;
    public const int MaxPromptLength = 4000;
    public const double MinBpm = 30.0;
    public const double MaxBpm = 300.0;

    private static readonly HashSet<string> AllowedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3"
    };

    private static readonly HashSet<string> AllowedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg",
        ".jpeg",
        ".png",
        ".bmp"
    };

    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();
    private static readonly char[] InvalidPathChars = Path.GetInvalidPathChars();

    /// <summary>
    /// Validates a <see cref="ProjectInputRequest"/> safely without throwing on malformed input.
    /// </summary>
    /// <param name="request">User-provided project request.</param>
    /// <param name="requireExistingPaths">
    /// When true, checks that supplied folder and file paths actually exist on disk.
    /// </param>
    public ValidationResult Validate(ProjectInputRequest? request, bool requireExistingPaths = true)
    {
        if (request is null)
        {
            return ValidationResult.Failure(["Project request payload cannot be null."]);
        }

        var errors = new List<string>();

        ValidateProjectName(request.ProjectName, errors);
        ValidateFolderPath(request.SourceFolderPath, requireExistingPaths, errors);
        ValidateEnums(request.ResolutionPreset, request.ExportFormat, errors);
        ValidatePrompt(request.EditorPrompt, errors);
        ValidateBpm(request.TargetBpm, errors);
        ValidateOptionalAudioTrack(request.AudioTrackPath, requireExistingPaths, errors);
        ValidateOptionalManualImages(request.ManualImagePaths, requireExistingPaths, errors);

        return errors.Count == 0
            ? ValidationResult.Success()
            : ValidationResult.Failure(errors);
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

        // Prevent filesystem hazards when deriving project state filenames from ProjectName.
        if (trimmed.IndexOfAny(InvalidFileNameChars) >= 0 || ContainsControlCharacters(trimmed))
        {
            errors.Add("Project name contains unsupported or control characters.");
        }

        if (trimmed is "." or "..")
        {
            errors.Add("Project name cannot be a relative directory segment.");
        }
    }

    private static void ValidateFolderPath(string? folderPath, bool requireExistingPaths, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            errors.Add("Source video folder path is required.");
            return;
        }

        string trimmed = folderPath.Trim();
        if (!IsSafeAbsolutePath(trimmed, out string reason))
        {
            errors.Add($"Source video folder path is invalid: {reason}");
            return;
        }

        if (requireExistingPaths && !Directory.Exists(trimmed))
        {
            errors.Add($"Source video folder does not exist: '{trimmed}'.");
        }
    }

    private static void ValidateEnums(
        VideoResolutionPreset resolutionPreset,
        ExportFormat exportFormat,
        List<string> errors)
    {
        // Guard against invalid integer casts from deserialized JSON or external callers.
        if (!Enum.IsDefined(resolutionPreset))
        {
            errors.Add("Selected video resolution preset is not supported.");
        }

        if (!Enum.IsDefined(exportFormat))
        {
            errors.Add("Selected VEGAS Pro 19 export format is not supported.");
        }
    }

    private static void ValidatePrompt(string? prompt, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            errors.Add("A scanning or editing prompt is required.");
            return;
        }

        string trimmed = prompt.Trim();
        if (trimmed.Length > MaxPromptLength)
        {
            errors.Add($"Prompt must not exceed {MaxPromptLength} characters.");
        }

        // Reject NUL and non-printable control characters while allowing standard newlines and tabs.
        if (ContainsDisallowedPromptControlChars(trimmed))
        {
            errors.Add("Prompt contains disallowed control characters.");
        }
    }

    private static void ValidateBpm(double? targetBpm, List<string> errors)
    {
        if (!targetBpm.HasValue)
        {
            return;
        }

        double value = targetBpm.Value;
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            errors.Add("Target BPM must be a finite numeric value.");
            return;
        }

        if (value < MinBpm || value > MaxBpm)
        {
            errors.Add($"Target BPM must be between {MinBpm:0} and {MaxBpm:0}.");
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
        if (!AllowedAudioExtensions.Contains(extension))
        {
            errors.Add("Audio track must be an .mp3 file.");
        }

        if (requireExistingPaths && !File.Exists(trimmed))
        {
            errors.Add($"Audio track file does not exist: '{trimmed}'.");
        }
    }

    private static void ValidateOptionalManualImages(
        IReadOnlyList<string>? imagePaths,
        bool requireExistingPaths,
        List<string> errors)
    {
        if (imagePaths is null || imagePaths.Count == 0)
        {
            return;
        }

        for (int i = 0; i < imagePaths.Count; i++)
        {
            string? rawPath = imagePaths[i];
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                errors.Add($"Manual image entry #{i + 1} is empty.");
                continue;
            }

            string trimmed = rawPath.Trim();
            if (!IsSafeAbsolutePath(trimmed, out string reason))
            {
                errors.Add($"Manual image entry #{i + 1} is invalid: {reason}");
                continue;
            }

            string extension = Path.GetExtension(trimmed);
            if (!AllowedImageExtensions.Contains(extension))
            {
                errors.Add($"Manual image entry #{i + 1} must use .jpg, .jpeg, .png, or .bmp format.");
            }

            if (requireExistingPaths && !File.Exists(trimmed))
            {
                errors.Add($"Manual image entry #{i + 1} does not exist: '{trimmed}'.");
            }
        }
    }

    private static bool IsSafeAbsolutePath(string path, out string reason)
    {
        if (ContainsControlCharacters(path) || path.IndexOfAny(InvalidPathChars) >= 0)
        {
            reason = "contains invalid or control characters.";
            return false;
        }

        // Reject explicit traversal segments to keep path handling predictable and safe
        // before passing paths to FFmpeg, Python, or VEGAS interchange exporters.
        string[] segments = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment == ".."))
        {
            reason = "parent directory traversal ('..') is not permitted.";
            return false;
        }

        if (!Path.IsPathFullyQualified(path))
        {
            reason = "must be a fully qualified local path.";
            return false;
        }

        try
        {
            // Verify the path can be normalized by the Windows path parser without exceptions.
            _ = Path.GetFullPath(path);
        }
        catch (Exception)
        {
            reason = "could not be parsed as a valid Windows filesystem path.";
            return false;
        }

        reason = string.Empty;
        return true;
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

    private static bool ContainsDisallowedPromptControlChars(string value)
    {
        foreach (char ch in value)
        {
            if (char.IsControl(ch) && ch is not ('\r' or '\n' or '\t'))
            {
                return true;
            }
        }

        return false;
    }
}
