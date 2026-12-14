using Rollkomat.Core.Configuration;

namespace Rollkomat.Core.Validation;

/// <summary>
/// Defensive validator for LM Studio / OpenAI-compatible local AI connection settings.
/// Guards against malformed URLs, non-HTTP schemes, and HTTP header injection via control characters in tokens.
/// </summary>
public sealed class LocalAiSettingsValidator
{
    public const int MaxBaseUrlLength = 512;
    public const int MaxModelIdLength = 256;
    public const int MaxBearerTokenLength = 2048;

    /// <summary>
    /// Validates connection settings. Set <paramref name="requireModelId"/> to true before running a scan.
    /// </summary>
    public ValidationResult Validate(LocalAiUserSettings? settings, bool requireModelId = false)
    {
        if (settings is null)
        {
            return ValidationResult.Failure(["Local AI settings cannot be null."]);
        }

        var errors = new List<string>();

        ValidateBaseUrl(settings.BaseUrl, errors);
        ValidateBearerToken(settings.ApiBearerToken, errors);
        ValidateModelId(settings.ModelId, requireModelId, errors);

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

        // Reject CR, LF, NUL, and whitespace inside the Bearer token to prevent HTTP header injection.
        foreach (char ch in trimmed)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                errors.Add("API Bearer Token must not contain spaces or control characters.");
                return;
            }
        }
    }

    private static void ValidateModelId(string? modelId, bool requireModelId, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            if (requireModelId)
            {
                errors.Add("A Vision model must be selected in LM Studio Settings before scanning.");
            }

            return;
        }

        string trimmed = modelId.Trim();
        if (trimmed.Length > MaxModelIdLength)
        {
            errors.Add($"Model ID must not exceed {MaxModelIdLength} characters.");
        }

        if (ContainsControlCharacters(trimmed))
        {
            errors.Add("Model ID contains invalid control characters.");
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
