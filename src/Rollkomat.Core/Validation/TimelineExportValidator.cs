using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Export;
using Rollkomat.Core.Scanning;

namespace Rollkomat.Core.Validation;

/// <summary>
/// Defensive validator for VEGAS Pro 19 timeline exports (XML, VEGAS Text EDL, CMX 3600 EDL, AAF).
/// Enforces format-extension alignment, source file existence, valid bounds, and strict non-destructive
/// protection preventing export writes from overwriting source media, sidecars, or project files.
/// </summary>
public sealed class TimelineExportValidator
{
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    /// <summary>
    /// Resolves the default standalone directory for exported VEGAS Pro 19 timeline manifests.
    /// </summary>
    public static string GetDefaultExportsDirectory(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!string.IsNullOrWhiteSpace(settings.ProjectDataDirectory) &&
            ReelProjectValidator.IsSafeAbsolutePath(settings.ProjectDataDirectory, out _))
        {
            return Path.Combine(settings.ProjectDataDirectory.Trim(), "Exports");
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(appData, "Rollkomat", "Exports");
    }

    /// <summary>
    /// Validates a <see cref="TimelineExportRequest"/> thoroughly before probing or exporting.
    /// </summary>
    public ValidationResult Validate(TimelineExportRequest? request, bool requireExistingSourceFiles = true)
    {
        if (request is null)
        {
            return ValidationResult.Failure(["Timeline export request cannot be null."]);
        }

        var errors = new List<string>();

        ValidateProjectName(request.ProjectName, errors);

        if (!Enum.IsDefined(request.Format))
        {
            errors.Add("Selected VEGAS Pro 19 export format is not supported.");
        }

        if (!Enum.IsDefined(request.ResolutionPreset))
        {
            errors.Add("Selected video resolution preset is not supported.");
        }

        if (!Enum.IsDefined(request.Orientation))
        {
            errors.Add("Selected reel orientation is not supported.");
        }

        if (!Enum.IsDefined(request.FrameRate))
        {
            errors.Add("Selected frame rate (FPS) is not supported.");
        }

        if (Enum.IsDefined(request.Format))
        {
            ValidateOutputFilePath(request.OutputFilePath, request.Format, errors);
        }

        if (!double.IsFinite(request.AudioStartOffsetSeconds) ||
            request.AudioStartOffsetSeconds < 0.0 ||
            request.AudioStartOffsetSeconds > ReelProjectValidator.MaxAudioStartOffsetSeconds)
        {
            errors.Add($"Audio start offset must be between 0 and {ReelProjectValidator.MaxAudioStartOffsetSeconds:0} seconds.");
        }

        ValidateOptionalAudioTrack(request.AudioTrackPath, requireExistingSourceFiles, errors);

        if (request.TimelineSlots is null || request.TimelineSlots.Count == 0)
        {
            errors.Add("Cannot export an empty timeline. Generate a reel timeline first.");
        }
        else
        {
            var effectiveSlots = request.IncludeOverflowSlots
                ? request.TimelineSlots
                : request.TimelineSlots.Where(s => s is null || !s.IsOverflow).ToArray();

            if (effectiveSlots.Count == 0)
            {
                errors.Add("Skipping [Overflow] slots leaves zero slots to export.");
            }
            else
            {
                var missingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                double previousTimelineEnd = 0.0;
                for (int i = 0; i < effectiveSlots.Count; i++)
                {
                    TimelineSlot? slot = effectiveSlots[i];
                    int displayIndex = i + 1;
                    if (slot is null)
                    {
                        errors.Add($"Timeline slot #{displayIndex} cannot be null.");
                        continue;
                    }

                    if (!Enum.IsDefined(slot.AssetKind))
                    {
                        errors.Add($"Timeline slot #{displayIndex} has an unsupported asset kind.");
                    }

                    if (!string.IsNullOrEmpty(slot.AssetDisplayName) && slot.AssetDisplayName.Any(char.IsControl))
                    {
                        errors.Add($"Timeline slot #{displayIndex} display name contains invalid control characters.");
                    }

                    if (!ReelProjectValidator.IsSafeAbsolutePath(slot.AssetFilePath, out string pathReason))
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
                                 !ReelProjectValidator.SupportedImageExtensions.Contains(ext))
                        {
                            errors.Add($"Timeline slot #{displayIndex} references an unsupported still image extension '{ext}'.");
                        }

                        if (requireExistingSourceFiles && !File.Exists(trimmedPath) && missingFiles.Add(trimmedPath))
                        {
                            errors.Add($"Missing source media file on disk: '{trimmedPath}'.");
                        }
                    }

                    if (!double.IsFinite(slot.TimelineStartSeconds) ||
                        !double.IsFinite(slot.TimelineEndSeconds) ||
                        slot.TimelineStartSeconds < 0.0 ||
                        slot.TimelineEndSeconds <= slot.TimelineStartSeconds)
                    {
                        errors.Add($"Timeline slot #{displayIndex} has invalid timeline start/end bounds.");
                    }
                    else
                    {
                        if (i > 0 && slot.TimelineStartSeconds < previousTimelineEnd - 0.01)
                        {
                            errors.Add($"Timeline slot #{displayIndex} overlaps or precedes the previous slot.");
                        }

                        previousTimelineEnd = slot.TimelineEndSeconds;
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
        }

        return errors.Count == 0 ? ValidationResult.Success() : ValidationResult.Failure(errors);
    }

    /// <summary>
    /// Validates a chosen export output file path against traversal, format mismatch, and protected extensions.
    /// </summary>
    public static void ValidateOutputFilePath(string? outputFilePath, ExportFormat format, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(outputFilePath))
        {
            errors.Add("Export output file path is required.");
            return;
        }

        string trimmed = outputFilePath.Trim();
        if (!ReelProjectValidator.IsSafeAbsolutePath(trimmed, out string reason))
        {
            errors.Add($"Export output file path is invalid: {reason}");
            return;
        }

        // Hard non-destructive protection against overwriting sidecars, project files, or source media.
        if (trimmed.EndsWith(VideoFileDiscoveryService.SidecarSuffix, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("Export file cannot overwrite a Module 1 .rollkomat.json sidecar file.");
            return;
        }

        string ext = Path.GetExtension(trimmed);
        if (string.Equals(ext, ReelProjectValidator.ProjectFileExtension, StringComparison.OrdinalIgnoreCase) ||
            VideoFileDiscoveryService.SupportedVideoExtensions.Contains(ext) ||
            ReelProjectValidator.SupportedImageExtensions.Contains(ext) ||
            ReelProjectValidator.SupportedAudioExtensions.Contains(ext))
        {
            errors.Add($"Export file cannot overwrite a protected media or project file ('{ext}').");
            return;
        }

        string expectedExt = ExportFormatCatalog.GetFileExtension(format);
        if (!string.Equals(ext, expectedExt, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"Export file for format {format} must use the '{expectedExt}' extension.");
        }
    }

    private static void ValidateProjectName(string? projectName, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(projectName))
        {
            errors.Add("Project name is required for export.");
            return;
        }

        string trimmed = projectName.Trim();
        if (trimmed.Length > ReelProjectValidator.MaxProjectNameLength)
        {
            errors.Add($"Project name must not exceed {ReelProjectValidator.MaxProjectNameLength} characters.");
        }

        if (trimmed.IndexOfAny(InvalidFileNameChars) >= 0 || trimmed.Any(char.IsControl))
        {
            errors.Add("Project name contains unsupported filename or control characters.");
        }

        if (trimmed is "." or "..")
        {
            errors.Add("Project name cannot be '.' or '..'.");
        }
    }

    private static void ValidateOptionalAudioTrack(string? audioTrackPath, bool requireExistingPaths, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(audioTrackPath))
        {
            return;
        }

        string trimmed = audioTrackPath.Trim();
        if (!ReelProjectValidator.IsSafeAbsolutePath(trimmed, out string reason))
        {
            errors.Add($"Audio track path is invalid: {reason}");
            return;
        }

        if (!ReelProjectValidator.SupportedAudioExtensions.Contains(Path.GetExtension(trimmed)))
        {
            errors.Add("Audio track must be an .mp3 file.");
            return;
        }

        if (requireExistingPaths && !File.Exists(trimmed))
        {
            errors.Add($"Missing audio track file on disk: '{trimmed}'.");
        }
    }
}
