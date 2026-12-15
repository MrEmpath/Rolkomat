using Rollkomat.Core.Configuration;

namespace Rollkomat.Core.Validation;

/// <summary>
/// Defensive validator for LM Studio / OpenAI-compatible local AI connection settings,
/// preferred per-module model IDs, and optional custom Master Skill prompts.
/// Guards against malformed URLs, non-HTTP schemes, and HTTP header injection via control or non-ASCII characters in tokens.
/// </summary>
public sealed class LocalAiSettingsValidator
{
    public const int MaxBaseUrlLength = 512;
    public const int MaxModelIdLength = 256;
    public const int MaxBearerTokenLength = 2048;
    public const int MaxMasterPromptLength = 16000;

    /// <summary>
    /// Validates connection settings, preferred model IDs, and custom master prompts.
    /// </summary>
    public ValidationResult Validate(
        LocalAiUserSettings? settings,
        bool requireModelId = false,
        bool requireModule2ModelId = false)
    {
        if (settings is null)
        {
            return ValidationResult.Failure(["Local AI settings cannot be null."]);
        }

        var errors = new List<string>();

        ValidateBaseUrl(settings.BaseUrl, "Local AI Base URL", errors);
        ValidateBearerToken(settings.ApiBearerToken, "LM Studio API Bearer Token", errors);
        ValidateNetworkModels(settings.NetworkModels, errors);

        bool hasM1Online = !string.IsNullOrWhiteSpace(settings.Module1NetworkProfileId);
        if (hasM1Online)
        {
            NetworkModelProfile? m1Profile = settings.FindNetworkProfile(settings.Module1NetworkProfileId);
            if (m1Profile is null)
            {
                errors.Add("Selected Module 1 online model profile no longer exists. Re-select a model in Settings.");
            }
            else if (requireModelId && string.IsNullOrWhiteSpace(m1Profile.ModelId))
            {
                errors.Add($"Selected Module 1 online profile '{m1Profile.EffectiveLabel}' is missing a Model ID.");
            }
        }
        else
        {
            ValidateModelId(settings.ModelId, requireModelId, "Module 1 Vision model", errors);
        }

        bool hasM2Online = !string.IsNullOrWhiteSpace(settings.Module2NetworkProfileId);
        if (hasM2Online)
        {
            NetworkModelProfile? m2Profile = settings.FindNetworkProfile(settings.Module2NetworkProfileId);
            if (m2Profile is null)
            {
                errors.Add("Selected Module 2 online model profile no longer exists. Re-select a model in Settings.");
            }
            else if (requireModule2ModelId && string.IsNullOrWhiteSpace(m2Profile.ModelId))
            {
                errors.Add($"Selected Module 2 online profile '{m2Profile.EffectiveLabel}' is missing a Model ID.");
            }
        }
        else
        {
            ValidateModelId(settings.Module2ModelId, false, "Module 2 Assembly model", errors);
        }

        if (requireModule2ModelId && string.IsNullOrWhiteSpace(settings.EffectiveModule2ModelId))
        {
            errors.Add("A Module 2 Assembly model (or Module 1 fallback model) must be selected in Settings.");
        }

        ValidateOptionalMasterPrompt(settings.FrameAnalysisMasterPrompt, "Module 1 Frame Analysis master prompt", errors);
        ValidateOptionalMasterPrompt(settings.ClipSummaryMasterPrompt, "Module 1 Clip Summary master prompt", errors);
        ValidateOptionalMasterPrompt(settings.ReelAssemblyMasterPrompt, "Module 2 Reel Assembly master prompt", errors);
        ValidateVarietyPresets(settings.VarietyPresets, errors);

        return errors.Count == 0
            ? ValidationResult.Success()
            : ValidationResult.Failure(errors);
    }

    /// <summary>
    /// Validates a single remote/network model profile (used before per-row model catalog fetching or saving).
    /// </summary>
    public ValidationResult ValidateNetworkProfile(NetworkModelProfile? profile, bool requireModelId = false)
    {
        if (profile is null)
        {
            return ValidationResult.Failure(["Network model profile cannot be null."]);
        }

        var errors = new List<string>();
        ValidateSingleNetworkProfile(profile, "Network model", requireModelId, errors);
        return errors.Count == 0
            ? ValidationResult.Success()
            : ValidationResult.Failure(errors);
    }

    private static void ValidateNetworkModels(IReadOnlyList<NetworkModelProfile>? profiles, List<string> errors)
    {
        if (profiles is null || profiles.Count == 0)
        {
            return;
        }

        if (profiles.Count > NetworkModelProfile.MaxNetworkProfiles)
        {
            errors.Add($"At most {NetworkModelProfile.MaxNetworkProfiles} network model profiles can be configured.");
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < profiles.Count; i++)
        {
            NetworkModelProfile? profile = profiles[i];
            string prefix = $"Network model #{i + 1}";
            if (profile is null)
            {
                errors.Add($"{prefix} cannot be null.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(profile.Id) || profile.Id.Trim().Length > 64 || ContainsControlCharacters(profile.Id))
            {
                errors.Add($"{prefix} has an invalid internal identifier.");
            }
            else if (!seenIds.Add(profile.Id.Trim()))
            {
                errors.Add($"{prefix} has a duplicate identifier '{profile.Id.Trim()}'.");
            }

            ValidateSingleNetworkProfile(profile, prefix, requireModelId: false, errors);
        }
    }

    private static void ValidateSingleNetworkProfile(
        NetworkModelProfile profile,
        string labelPrefix,
        bool requireModelId,
        List<string> errors)
    {
        if (!string.IsNullOrWhiteSpace(profile.DisplayName))
        {
            string trimmedName = profile.DisplayName.Trim();
            if (trimmedName.Length > NetworkModelProfile.MaxDisplayNameLength)
            {
                errors.Add($"{labelPrefix} name must not exceed {NetworkModelProfile.MaxDisplayNameLength} characters.");
            }
            else if (ContainsControlCharacters(trimmedName))
            {
                errors.Add($"{labelPrefix} name contains invalid control characters.");
            }
        }

        ValidateBaseUrl(profile.BaseUrl, $"{labelPrefix} Base URL", errors);
        ValidateBearerToken(profile.ApiBearerToken, $"{labelPrefix} API Token", errors);
        ValidateModelId(profile.ModelId, requireModelId, $"{labelPrefix} Model", errors);
    }

    private static void ValidateVarietyPresets(IReadOnlyList<ReelVarietyPreset>? presets, List<string> errors)
    {
        if (presets is null)
        {
            return;
        }

        for (int i = 0; i < presets.Count; i++)
        {
            ReelVarietyPreset? preset = presets[i];
            if (preset is null)
            {
                errors.Add($"Variety preset #{i + 1} cannot be null.");
                continue;
            }

            if (!Enum.IsDefined(preset.Level))
            {
                errors.Add($"Variety preset #{i + 1} has an unsupported level.");
            }

            if (string.IsNullOrWhiteSpace(preset.Name) || preset.Name.Trim().Length > ReelVarietyPreset.MaxNameLength)
            {
                errors.Add($"Variety preset #{i + 1} name must be 1 to {ReelVarietyPreset.MaxNameLength} characters.");
            }
            else if (ContainsControlCharacters(preset.Name))
            {
                errors.Add($"Variety preset '{preset.Name}' contains invalid control characters.");
            }

            if (!double.IsFinite(preset.Temperature) ||
                preset.Temperature < ReelVarietyPreset.MinTemperature ||
                preset.Temperature > ReelVarietyPreset.MaxTemperature)
            {
                errors.Add(
                    $"Variety preset '{preset.Name}' temperature must be between {ReelVarietyPreset.MinTemperature:0.0} and {ReelVarietyPreset.MaxTemperature:0.0}.");
            }

            if (preset.MiniPoolSize < ReelVarietyPreset.MinPoolSize || preset.MiniPoolSize > ReelVarietyPreset.MaxPoolSize)
            {
                errors.Add(
                    $"Variety preset '{preset.Name}' mini-pool size must be between {ReelVarietyPreset.MinPoolSize} and {ReelVarietyPreset.MaxPoolSize}.");
            }

            if (!Enum.IsDefined(preset.SlicePolicy))
            {
                errors.Add($"Variety preset '{preset.Name}' has an unsupported source-slice selection policy.");
            }
        }
    }

    private static void ValidateBaseUrl(string? baseUrl, string label, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            errors.Add($"{label} is required (for example, http://localhost:1234/v1 or https://openrouter.ai/api/v1).");
            return;
        }

        string trimmed = baseUrl.Trim();
        if (trimmed.Length > MaxBaseUrlLength)
        {
            errors.Add($"{label} must not exceed {MaxBaseUrlLength} characters.");
            return;
        }

        if (ContainsControlCharacters(trimmed))
        {
            errors.Add($"{label} contains invalid control characters.");
            return;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(parsed.Host))
        {
            errors.Add($"{label} must be a valid absolute http:// or https:// address.");
            return;
        }

        // Reject embedded credentials in the URL; tokens must be sent via the Authorization header.
        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            errors.Add($"{label} must not embed credentials; use the API Bearer Token field instead.");
        }
    }

    private static void ValidateBearerToken(string? token, string label, List<string> errors)
    {
        if (string.IsNullOrEmpty(token))
        {
            return;
        }

        string trimmed = token.Trim();
        if (trimmed.Length > MaxBearerTokenLength)
        {
            errors.Add($"{label} must not exceed {MaxBearerTokenLength} characters.");
        }

        // Restrict Bearer tokens to visible ASCII (0x21..0x7E) to prevent HTTP header injection and non-ASCII encoding failures.
        foreach (char ch in trimmed)
        {
            if (ch < 0x21 || ch > 0x7E)
            {
                errors.Add($"{label} must contain only visible ASCII characters (no spaces, control characters, or non-ASCII symbols).");
                return;
            }
        }
    }

    private static void ValidateModelId(string? modelId, bool isRequired, string label, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            if (isRequired)
            {
                errors.Add($"{label} must be selected in LM Studio Settings before running.");
            }

            return;
        }

        string trimmed = modelId.Trim();
        if (trimmed.Length > MaxModelIdLength)
        {
            errors.Add($"{label} ID must not exceed {MaxModelIdLength} characters.");
        }

        if (ContainsControlCharacters(trimmed))
        {
            errors.Add($"{label} ID contains invalid control characters.");
        }
    }

    private static void ValidateOptionalMasterPrompt(string? prompt, string label, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return;
        }

        string trimmed = prompt.Trim();
        if (trimmed.Length > MaxMasterPromptLength)
        {
            errors.Add($"{label} must not exceed {MaxMasterPromptLength} characters.");
        }

        foreach (char ch in trimmed)
        {
            if (char.IsControl(ch) && ch is not ('\r' or '\n' or '\t'))
            {
                errors.Add($"{label} contains disallowed control characters.");
                return;
            }
        }
    }

    private static bool ContainsControlCharacters(string value)
    {
        foreach (char ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }
}
