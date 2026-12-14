namespace Rollkomat.App.Services;

/// <summary>
/// Modal confirmation dialogs required by Module 2 workflows (unanalyzed clip scanning,
/// Must-include overflow override, locked-slot reset confirmation, and general warnings).
/// </summary>
public interface IModule2DialogService
{
    bool ConfirmAnalyzeMissingClips(int missingCount, string preferredModule1Model);

    bool ConfirmMustIncludeOverflow(int mustIncludeCount, int availableSlots, double targetDurationSeconds);

    bool ConfirmResetLockedSlots(int lockedCount);

    bool ConfirmYesNo(string title, string message);
}
