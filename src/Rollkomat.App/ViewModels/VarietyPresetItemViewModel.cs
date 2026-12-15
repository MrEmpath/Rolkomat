using System.Globalization;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Assembly;

namespace Rollkomat.App.ViewModels;

/// <summary>
/// Editable WPF ViewModel row for one of the 4 Module 2 variety presets inside LM Studio Settings.
/// </summary>
public sealed class VarietyPresetItemViewModel : ObservableObject
{
    private readonly Action _onChanged;
    private string _name;
    private string _temperatureText;
    private string _miniPoolSizeText;
    private SourceSliceSelectionPolicy _slicePolicy;
    private bool _avoidPreviousRunClips;

    public VarietyPresetItemViewModel(ReelVarietyPreset preset, Action onChanged)
    {
        ArgumentNullException.ThrowIfNull(preset);
        _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));

        Level = preset.Level;
        _name = preset.Name;
        _temperatureText = preset.Temperature.ToString("0.##", CultureInfo.InvariantCulture);
        _miniPoolSizeText = preset.MiniPoolSize.ToString(CultureInfo.InvariantCulture);
        _slicePolicy = preset.SlicePolicy;
        _avoidPreviousRunClips = preset.AvoidPreviousRunClips;
    }

    public ReelVarietyLevel Level { get; }

    public IReadOnlyList<SourceSliceSelectionPolicy> AvailableSlicePolicies { get; } =
        Enum.GetValues<SourceSliceSelectionPolicy>();

    public string Name
    {
        get => _name;
        set
        {
            if (SetProperty(ref _name, value))
            {
                OnPropertyChanged(nameof(ParameterSummary));
                _onChanged();
            }
        }
    }

    public string TemperatureText
    {
        get => _temperatureText;
        set
        {
            if (SetProperty(ref _temperatureText, value))
            {
                OnPropertyChanged(nameof(ParameterSummary));
                _onChanged();
            }
        }
    }

    public string MiniPoolSizeText
    {
        get => _miniPoolSizeText;
        set
        {
            if (SetProperty(ref _miniPoolSizeText, value))
            {
                OnPropertyChanged(nameof(ParameterSummary));
                _onChanged();
            }
        }
    }

    public SourceSliceSelectionPolicy SlicePolicy
    {
        get => _slicePolicy;
        set
        {
            if (SetProperty(ref _slicePolicy, value))
            {
                OnPropertyChanged(nameof(ParameterSummary));
                _onChanged();
            }
        }
    }

    public bool AvoidPreviousRunClips
    {
        get => _avoidPreviousRunClips;
        set
        {
            if (SetProperty(ref _avoidPreviousRunClips, value))
            {
                OnPropertyChanged(nameof(ParameterSummary));
                _onChanged();
            }
        }
    }

    public string ParameterSummary => TryBuildPreset(out ReelVarietyPreset? preset, out string error) && preset is not null
        ? preset.FormatParameterSummary()
        : $"Invalid: {error}";

    /// <summary>
    /// Parses and builds a <see cref="ReelVarietyPreset"/> from the user's current text inputs.
    /// </summary>
    public bool TryBuildPreset(out ReelVarietyPreset? preset, out string error)
    {
        preset = null;
        string trimmedName = Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedName) || trimmedName.Length > ReelVarietyPreset.MaxNameLength)
        {
            error = $"Name must be 1-{ReelVarietyPreset.MaxNameLength} chars.";
            return false;
        }

        string tempNormalized = (TemperatureText ?? string.Empty).Trim().Replace(',', '.');
        if (!double.TryParse(tempNormalized, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double temp) ||
            !double.IsFinite(temp) ||
            temp < ReelVarietyPreset.MinTemperature ||
            temp > ReelVarietyPreset.MaxTemperature)
        {
            error = $"Temperature must be {ReelVarietyPreset.MinTemperature:0.0}-{ReelVarietyPreset.MaxTemperature:0.0}.";
            return false;
        }

        if (!int.TryParse((MiniPoolSizeText ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int poolSize) ||
            poolSize < ReelVarietyPreset.MinPoolSize ||
            poolSize > ReelVarietyPreset.MaxPoolSize)
        {
            error = $"Mini-pool size must be {ReelVarietyPreset.MinPoolSize}-{ReelVarietyPreset.MaxPoolSize}.";
            return false;
        }

        preset = new ReelVarietyPreset(
            Level,
            trimmedName,
            Math.Round(temp, 2),
            poolSize,
            SlicePolicy,
            AvoidPreviousRunClips);
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Converts this row to a domain preset, substituting out-of-range sentinel values when invalid so
    /// <see cref="Rollkomat.Core.Validation.LocalAiSettingsValidator"/> reports clear validation errors.
    /// </summary>
    public ReelVarietyPreset ToPresetForValidation()
    {
        if (TryBuildPreset(out ReelVarietyPreset? valid, out _) && valid is not null)
        {
            return valid;
        }

        string tempNormalized = (TemperatureText ?? string.Empty).Trim().Replace(',', '.');
        double temp = double.TryParse(tempNormalized, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double parsedTemp)
            ? parsedTemp
            : double.NaN;

        int poolSize = int.TryParse((MiniPoolSizeText ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPool)
            ? parsedPool
            : -1;

        return new ReelVarietyPreset(
            Level,
            Name?.Trim() ?? string.Empty,
            temp,
            poolSize,
            SlicePolicy,
            AvoidPreviousRunClips);
    }
}
