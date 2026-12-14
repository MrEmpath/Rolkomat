using System.Globalization;
using Rollkomat.Core.Domain.Assembly;

namespace Rollkomat.App.ViewModels;

/// <summary>
/// Observable row ViewModel representing a single assembled shot/slot on the Module 2 timeline.
/// </summary>
public sealed class TimelineSlotItemViewModel : ObservableObject
{
    private TimelineSlot _slot;
    private readonly Action? _onLockChanged;

    public TimelineSlotItemViewModel(TimelineSlot slot, Action? onLockChanged = null)
    {
        _slot = slot ?? throw new ArgumentNullException(nameof(slot));
        _onLockChanged = onLockChanged;
    }

    public TimelineSlot Slot => _slot;
    public int SlotIndex => _slot.SlotIndex;
    public double TimelineStartSeconds => _slot.TimelineStartSeconds;
    public double TimelineEndSeconds => _slot.TimelineEndSeconds;
    public double DurationSeconds => _slot.DurationSeconds;
    public string AssetDisplayName => _slot.AssetDisplayName;
    public string AssetKindLabel => _slot.AssetKind == WorkspaceAssetKind.StillImage ? "Image" : "Video";
    public bool IsOverflow => _slot.IsOverflow;
    public string TagLabel => _slot.IsOverflow ? "OVERFLOW" : "Normal";
    public string AiRationale => _slot.AiRationale;

    public string TimelineRangeDisplay =>
        $"{FormatShortTime(_slot.TimelineStartSeconds)} - {FormatShortTime(_slot.TimelineEndSeconds)}";

    public string DurationDisplay =>
        string.Format(CultureInfo.InvariantCulture, "{0:0.##}s", _slot.DurationSeconds);

    public string SourceRangeDisplay =>
        _slot.AssetKind == WorkspaceAssetKind.StillImage
            ? $"Still ({_slot.DurationSeconds:0.##}s)"
            : $"{FormatShortTime(_slot.SourceInSeconds)} - {FormatShortTime(_slot.SourceOutSeconds)}";

    public bool IsLocked
    {
        get => _slot.IsLocked;
        set
        {
            if (_slot.IsLocked == value)
            {
                return;
            }

            _slot = _slot with { IsLocked = value };
            OnPropertyChanged();
            _onLockChanged?.Invoke();
        }
    }

    /// <summary>
    /// Keeps the slot's OriginalAudioMuted flag aligned with project-level audio policy for .rkmproj and Stage 2B export.
    /// </summary>
    public void UpdateOriginalAudioMuted(bool muted)
    {
        if (_slot.OriginalAudioMuted != muted)
        {
            _slot = _slot with { OriginalAudioMuted = muted };
        }
    }

    public static string FormatShortTime(double totalSeconds)
    {
        double safe = double.IsFinite(totalSeconds) && totalSeconds > 0 ? totalSeconds : 0.0;
        int minutes = (int)(safe / 60.0);
        double seconds = safe - (minutes * 60.0);
        return string.Format(CultureInfo.InvariantCulture, "{0:D2}:{1:00.0}", minutes, seconds);
    }
}
