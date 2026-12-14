namespace Rollkomat.Core.Domain;

/// <summary>
/// Immutable input payload representing user-supplied settings for starting a Rollkomat workflow.
/// Always validated by <see cref="Validation.ProjectInputValidator"/> before reaching core logic.
/// </summary>
public sealed record ProjectInputRequest(
    string ProjectName,
    string SourceFolderPath,
    VideoResolutionPreset ResolutionPreset,
    ExportFormat ExportFormat,
    string EditorPrompt,
    double? TargetBpm = null,
    string? AudioTrackPath = null,
    IReadOnlyList<string>? ManualImagePaths = null);
