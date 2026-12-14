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

        ValidateBaseUrl(settings.BaseUrl, errors);
        ValidateBearerToken(settings.ApiBearerToken, errors);
        ValidateModelId(settings.ModelId, requireModelId, "Module 1 Vision model", errors);
        ValidateModelId(settings.Module2ModelId, false, "Module 2 Assembly model", errors);

        if (requireModule2ModelId && string.IsNullOrWhiteSpace(settings.EffectiveModule2ModelId))
        {
            errors.Add("A Module 2 Assembly model (or Module 1 fallback model) must be selected in LM Studio Settings.");
        }

        ValidateOptionalMasterPrompt(settings.FrameAnalysisMasterPrompt, "Module 1 Frame Analysis master prompt", errors);
        ValidateOptionalMasterPrompt(settings.ClipSummaryMasterPrompt, "Module 1 Clip Summary master prompt", errors);
        ValidateOptionalMasterPrompt(settings.ReelAssemblyMasterPrompt, "Module 2 Reel Assembly master prompt", errors);

        return errors.Count == 0
            ? ValidationResult.Success()
            : ValidationResult.Failure(errors);
    }

    private static void ValidateBaseUrl(string? baseUrl, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            errors.Add("Local AI Base URL is required (for example, http://localhost:1234/v1).");
            return;
        }

        string trimmed = baseUrl.Trim();
        if (trimmed.Length > MaxBaseUrlLength)
        {
            errors.Add($"Local AI Base URL must not exceed {MaxBaseUrlLength} characters.");
            return;
        }

        if (ContainsControlCharacters(trimmed))
        {
            errors.Add("Local AI Base URL contains invalid control characters.");
            return;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(parsed.Host))
        {
            errors.Add("Local AI Base URL must be a valid absolute http:// or https:// address.");
            return;
        }

        // Reject embedded credentials in the URL; tokens must be sent via the Authorization header.
        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            errors.Add("Local AI Base URL must not embed credentials; use the API Bearer Token field instead.");
        }
    }

    private static void ValidateBearerToken(string? token, List<string> errors)
    {
        if (string.IsNullOrEmpty(token))
        {
            return;
        }

        string trimmed = token.Trim();
        if (trimmed.Length > MaxBearerTokenLength)
        {
            errors.Add($"API Bearer Token must not exceed {MaxBearerTokenLength} characters.");
        }

        // Restrict Bearer tokens to visible ASCII (0x21..0x7E) to prevent HTTP header injection and non-ASCII encoding failures.
        foreach (char ch in trimmed)
        {
            if (ch < 0x21 || ch > 0x7E)
            {
                errors.Add("API Bearer Token must contain only visible ASCII characters (no spaces, control characters, or non-ASCII symbols).");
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
