using System.Windows;
using Rollkomat.App.Views;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Export;

namespace Rollkomat.App.Services;

/// <summary>
/// WPF modal implementation of <see cref="IModule2DialogService"/>.
/// </summary>
public sealed class WpfModule2DialogService : IModule2DialogService
{
    public bool ConfirmAnalyzeMissingClips(int missingCount, string preferredModule1Model, bool isOnlineModel = false)
    {
        string modelNote;
        if (string.IsNullOrWhiteSpace(preferredModule1Model))
        {
            modelNote = "(configure Module 1 Preferred Model in AI Settings first)";
        }
        else if (isOnlineModel)
        {
            modelNote = $"using online Module 1 model '{preferredModule1Model}'";
        }
        else
        {
            modelNote = $"using local Module 1 model '{preferredModule1Model}' (Model Guard will auto-switch LM Studio if needed)";
        }

        string message =
            $"Added {missingCount} video clip(s) without a Module 1 analysis sidecar (.rollkomat.json).\n" +
            $"They are shown grayed-out in the workspace until analyzed.\n\n" +
            $"Run non-destructive Module 1 analysis on these {missingCount} clip(s) now {modelNote}?";

        return ShowYesNo("Analyze Missing Video Clips?", message, MessageBoxImage.Question);
    }

    public bool ConfirmOnlineModelUsage(string operationName, ResolvedAiEndpoint endpoint, string dataDescription)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        string message =
            $"You are about to run '{operationName}' using an ONLINE network model:\n\n" +
            $"  Model: {endpoint.DisplayLabel}\n" +
            $"  Model ID: {endpoint.ModelId}\n" +
            $"  Endpoint: {endpoint.BaseUrl}\n\n" +
            $"Data sent to the remote server: {dataDescription}.\n" +
            $"Original source video/audio files on disk remain strictly read-only and are never modified.\n\n" +
            $"Do you want to continue sending this data online? Click 'No' to abort.";

        return ShowYesNo("Online AI Model — Confirm Data Transmission", message, MessageBoxImage.Warning);
    }

    public bool ConfirmMustIncludeOverflow(int mustIncludeCount, int availableSlots, double targetDurationSeconds)
    {
        string message =
            $"You selected {mustIncludeCount} Must-include asset(s), but only {availableSlots} slot(s) fit inside " +
            $"the target duration ({targetDurationSeconds:0.##}s) with the current BPM and cut cadence.\n\n" +
            $"Click 'Yes' to generate the extra [Overflow] slot(s) beyond target duration so you can review and remove them manually.\n" +
            $"Click 'No' to cancel and adjust your selection, duration, or cadence.";

        return ShowYesNo("Must-Include Overflow Warning", message, MessageBoxImage.Warning);
    }

    public bool ConfirmResetLockedSlots(int lockedCount)
    {
        string message =
            $"You currently have {lockedCount} locked timeline slot(s).\n\n" +
            $"Generating a fresh timeline will clear existing locks (use 'Regenerate Unlocked' to keep locked shots).\n" +
            $"Continue and replace the current timeline?";

        return ShowYesNo("Replace Locked Timeline Slots?", message, MessageBoxImage.Warning);
    }

    public bool ConfirmYesNo(string title, string message) =>
        ShowYesNo(title, message, MessageBoxImage.Warning);

    public OverflowExportChoice PromptOverflowExportChoice(int overflowCount, int totalCount)
    {
        var dialog = new OverflowExportDialog(overflowCount, totalCount);
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
        {
            dialog.Owner = owner;
        }

        bool? result = dialog.ShowDialog();
        return result == true ? dialog.UserChoice : OverflowExportChoice.Cancel;
    }

    public void ShowExportSummary(TimelineExportResult result)
    {
        var dialog = new ExportSummaryDialog(result);
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
        {
            dialog.Owner = owner;
        }

        dialog.ShowDialog();
    }

    private static bool ShowYesNo(string title, string message, MessageBoxImage icon)
    {
        Window? owner = Application.Current?.MainWindow is { IsVisible: true } main ? main : null;
        MessageBoxResult result = owner is not null
            ? MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, icon)
            : MessageBox.Show(message, title, MessageBoxButton.YesNo, icon);

        return result == MessageBoxResult.Yes;
    }
}
