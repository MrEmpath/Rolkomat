namespace Rollkomat.App.Services;

/// <summary>
/// User choice returned by the existing-sidecar conflict dialog prior to starting Module 1.
/// </summary>
public enum ExistingSidecarUserChoice
{
    Cancel = 0,
    SkipExisting = 1,
    OverwriteExisting = 2
}

/// <summary>
/// Abstraction for prompting the user when discovered video clips already have sidecar descriptions.
/// </summary>
public interface IExistingSidecarDialogService
{
    ExistingSidecarUserChoice PromptUser(int existingSidecarCount, int totalClipCount);
}
