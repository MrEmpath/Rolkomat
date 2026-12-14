namespace Rollkomat.Core.Domain.Scanning;

/// <summary>
/// Determines how Module 1 handles clips that already have a generated sidecar JSON file.
/// </summary>
public enum ExistingSidecarPolicy
{
    /// <summary>
    /// Keep existing sidecar files untouched and skip re-analyzing those clips.
    /// </summary>
    SkipExisting = 0,

    /// <summary>
    /// Re-analyze clips and replace their existing sidecar JSON files atomically.
    /// </summary>
    OverwriteExisting = 1
}
