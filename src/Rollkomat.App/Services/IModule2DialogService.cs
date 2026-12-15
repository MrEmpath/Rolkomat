using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Export;

namespace Rollkomat.App.Services;

/// <summary>
/// User decision when exporting a timeline that still contains unremoved [Overflow] slots.
/// </summary>
public enum OverflowExportChoice
{
    Cancel = 0,
    ExportAll = 1,
    SkipOverflow = 2
}

/// <summary>
/// Modal confirmation and summary dialogs required by Module 2 workflows (unanalyzed clip scanning,
/// Must-include overflow override, locked-slot reset confirmation, export overflow handling, and export report).
/// </summary>
public interface IModule2DialogService
{
    bool ConfirmAnalyzeMissingClips(int missingCount, string preferredModule1Model, bool isOnlineModel = false);

    bool ConfirmOnlineModelUsage(string operationName, ResolvedAiEndpoint endpoint, string dataDescription);

    bool ConfirmMustIncludeOverflow(int mustIncludeCount, int availableSlots, double targetDurationSeconds);

    bool ConfirmResetLockedSlots(int lockedCount);

    bool ConfirmYesNo(string title, string message);

    OverflowExportChoice PromptOverflowExportChoice(int overflowCount, int totalCount);

    void ShowExportSummary(TimelineExportResult result);
}
