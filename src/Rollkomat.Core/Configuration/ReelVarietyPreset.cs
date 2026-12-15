using System.Globalization;
using System.Text.Json.Serialization;
using Rollkomat.Core.Domain.Assembly;

namespace Rollkomat.Core.Configuration;

/// <summary>
/// User-configurable Module 2 variety preset persisted in %LocalAppData%\Rollkomat\local-settings.json.
/// Controls LLM sampling temperature, mini-pool candidate size, clip slice diversity, and cross-run clip avoidance.
/// </summary>
public sealed record ReelVarietyPreset(
    [property: JsonPropertyName("level")] ReelVarietyLevel Level,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("temperature")] double Temperature,
    [property: JsonPropertyName("mini_pool_size")] int MiniPoolSize,
    [property: JsonPropertyName("slice_policy")] SourceSliceSelectionPolicy SlicePolicy,
    [property: JsonPropertyName("avoid_previous_run_clips")] bool AvoidPreviousRunClips)
{
    public const double MinTemperature = 0.0;
    public const double MaxTemperature = 1.5;
    public const int MinPoolSize = 2;
    public const int MaxPoolSize = 8;
    public const int MaxNameLength = 60;

    /// <summary>
    /// Returns a concise, user-facing summary of the exact parameters applied by this variety preset.
    /// </summary>
    public string FormatParameterSummary() => string.Format(
        CultureInfo.InvariantCulture,
        "Temp: {0:0.##} | Mini-pool: {1} clips | Slice: {2} | Avoid prev run: {3}",
        Temperature,
        MiniPoolSize,
        ReelFormatCatalog.GetSlicePolicyDisplayName(SlicePolicy),
        AvoidPreviousRunClips ? "Yes" : "No");
}

/// <summary>
/// Built-in default values for the 4 Module 2 variety presets.
/// </summary>
public static class ReelVarietyPresetDefaults
{
    /// <summary>
    /// Creates the default ordered list of 4 variety presets covering Low through Experimental randomness.
    /// </summary>
    public static IReadOnlyList<ReelVarietyPreset> CreateDefaults() =>
    [
        new ReelVarietyPreset(
            Level: ReelVarietyLevel.Preset1Low,
            Name: "Level 1 - Low / Precise",
            Temperature: 0.2,
            MiniPoolSize: 3,
            SlicePolicy: SourceSliceSelectionPolicy.SharpestOnly,
            AvoidPreviousRunClips: false),
        new ReelVarietyPreset(
            Level: ReelVarietyLevel.Preset2Balanced,
            Name: "Level 2 - Balanced",
            Temperature: 0.35,
            MiniPoolSize: 4,
            SlicePolicy: SourceSliceSelectionPolicy.TopThreeSharp,
            AvoidPreviousRunClips: true),
        new ReelVarietyPreset(
            Level: ReelVarietyLevel.Preset3High,
            Name: "Level 3 - High Variety",
            Temperature: 0.5,
            MiniPoolSize: 4,
            SlicePolicy: SourceSliceSelectionPolicy.WidePool,
            AvoidPreviousRunClips: true),
        new ReelVarietyPreset(
            Level: ReelVarietyLevel.Preset4Experimental,
            Name: "Level 4 - Experimental",
            Temperature: 0.75,
            MiniPoolSize: 5,
            SlicePolicy: SourceSliceSelectionPolicy.FullRandom,
            AvoidPreviousRunClips: true)
    ];

    /// <summary>
    /// Normalizes a user-supplied preset list so all 4 <see cref="ReelVarietyLevel"/> slots exist in canonical order.
    /// </summary>
    public static IReadOnlyList<ReelVarietyPreset> NormalizeOrDefault(IReadOnlyList<ReelVarietyPreset>? configured)
    {
        IReadOnlyList<ReelVarietyPreset> defaults = CreateDefaults();
        if (configured is null || configured.Count == 0)
        {
            return defaults;
        }

        var byLevel = new Dictionary<ReelVarietyLevel, ReelVarietyPreset>();
        foreach (ReelVarietyPreset? item in configured)
        {
            if (item is not null && Enum.IsDefined(item.Level) && !byLevel.ContainsKey(item.Level))
            {
                byLevel[item.Level] = item;
            }
        }

        var result = new List<ReelVarietyPreset>(defaults.Count);
        foreach (ReelVarietyPreset def in defaults)
        {
            if (byLevel.TryGetValue(def.Level, out ReelVarietyPreset? custom))
            {
                string safeName = string.IsNullOrWhiteSpace(custom.Name) ? def.Name : custom.Name.Trim();
                if (safeName.Length > ReelVarietyPreset.MaxNameLength)
                {
                    safeName = safeName[..ReelVarietyPreset.MaxNameLength];
                }

                double safeTemp = double.IsFinite(custom.Temperature)
                    ? Math.Clamp(Math.Round(custom.Temperature, 2), ReelVarietyPreset.MinTemperature, ReelVarietyPreset.MaxTemperature)
                    : def.Temperature;

                int safePool = Math.Clamp(custom.MiniPoolSize, ReelVarietyPreset.MinPoolSize, ReelVarietyPreset.MaxPoolSize);
                SourceSliceSelectionPolicy safePolicy = Enum.IsDefined(custom.SlicePolicy)
                    ? custom.SlicePolicy
                    : def.SlicePolicy;

                result.Add(new ReelVarietyPreset(
                    def.Level,
                    safeName,
                    safeTemp,
                    safePool,
                    safePolicy,
                    custom.AvoidPreviousRunClips));
            }
            else
            {
                result.Add(def);
            }
        }

        return result;
    }
}
