namespace Rollkomat.App.ViewModels;

/// <summary>
/// Represents a single ready-to-use model option in the Module 1 and Module 2 Settings dropdowns
/// (either a local LM Studio model, a manually added online network profile, or Module 2 fallback).
/// </summary>
public sealed record ModelChoiceItem(
    string SelectionKey,
    string DisplayName,
    bool IsOnline,
    string ModelId,
    string? NetworkProfileId = null,
    bool IsFallback = false)
{
    public const string FallbackSelectionKey = "";

    public static ModelChoiceItem CreateModule2Fallback() =>
        new(
            SelectionKey: FallbackSelectionKey,
            DisplayName: "(Use Module 1 model as fallback)",
            IsOnline: false,
            ModelId: string.Empty,
            NetworkProfileId: null,
            IsFallback: true);

    public static ModelChoiceItem CreateLocal(string modelId, bool isLoaded = false)
    {
        string trimmed = modelId.Trim();
        string suffix = isLoaded ? " (loaded)" : string.Empty;
        return new ModelChoiceItem(
            SelectionKey: BuildLocalKey(trimmed),
            DisplayName: $"[LM Studio] {trimmed}{suffix}",
            IsOnline: false,
            ModelId: trimmed,
            NetworkProfileId: null,
            IsFallback: false);
    }

    public static ModelChoiceItem CreateOnline(string profileId, string modelId, string dropdownDisplayName) =>
        new(
            SelectionKey: BuildOnlineKey(profileId),
            DisplayName: dropdownDisplayName,
            IsOnline: true,
            ModelId: modelId.Trim(),
            NetworkProfileId: profileId.Trim(),
            IsFallback: false);

    public static string BuildLocalKey(string modelId) => $"local:{modelId.Trim()}";

    public static string BuildOnlineKey(string profileId) => $"online:{profileId.Trim()}";
}
