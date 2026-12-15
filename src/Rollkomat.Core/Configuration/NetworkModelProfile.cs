namespace Rollkomat.Core.Configuration;

/// <summary>
/// Represents a single user-configured remote OpenAI-compatible AI model profile
/// (for example, an OpenRouter model) with its own independent Base URL, DPAPI-protected API Bearer Token,
/// and target Model ID.
/// </summary>
public sealed record NetworkModelProfile(
    string Id,
    string DisplayName,
    string BaseUrl,
    string ApiBearerToken,
    string ModelId)
{
    public const string DefaultOpenRouterBaseUrl = "https://openrouter.ai/api/v1";
    public const int MaxDisplayNameLength = 120;
    public const int MaxNetworkProfiles = 50;

    /// <summary>
    /// True when a non-whitespace Bearer token is configured for this network profile.
    /// </summary>
    public bool HasBearerToken => !string.IsNullOrWhiteSpace(ApiBearerToken);

    /// <summary>
    /// Host portion extracted from <see cref="BaseUrl"/> for concise UI labels (for example, "openrouter.ai").
    /// </summary>
    public string HostDisplay
    {
        get
        {
            if (Uri.TryCreate(BaseUrl?.Trim(), UriKind.Absolute, out Uri? uri) &&
                !string.IsNullOrWhiteSpace(uri.Host))
            {
                return uri.Host;
            }

            return BaseUrl?.Trim() ?? string.Empty;
        }
    }

    /// <summary>
    /// Human-friendly label falling back to <see cref="ModelId"/> when <see cref="DisplayName"/> is blank.
    /// </summary>
    public string EffectiveLabel
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DisplayName))
            {
                return DisplayName.Trim();
            }

            if (!string.IsNullOrWhiteSpace(ModelId))
            {
                return ModelId.Trim();
            }

            return "(unnamed model)";
        }
    }

    /// <summary>
    /// Standardized dropdown label distinguishing manually added remote models from local LM Studio models.
    /// </summary>
    public string DropdownDisplayName
    {
        get
        {
            string label = EffectiveLabel;
            string host = HostDisplay;
            return !string.IsNullOrWhiteSpace(host) &&
                   !label.Contains(host, StringComparison.OrdinalIgnoreCase)
                ? $"[Online] {label} ({host})"
                : $"[Online] {label}";
        }
    }
}

/// <summary>
/// Resolved execution endpoint for a module run (either local LM Studio or a specific online network profile).
/// </summary>
public sealed record ResolvedAiEndpoint(
    string BaseUrl,
    string ApiBearerToken,
    string ModelId,
    bool IsOnline,
    string DisplayLabel,
    string? NetworkProfileId = null)
{
    /// <summary>
    /// Host extracted from <see cref="BaseUrl"/> for confirmation dialogs and diagnostics.
    /// </summary>
    public string HostDisplay
    {
        get
        {
            if (Uri.TryCreate(BaseUrl?.Trim(), UriKind.Absolute, out Uri? uri) &&
                !string.IsNullOrWhiteSpace(uri.Host))
            {
                return uri.Host;
            }

            return BaseUrl?.Trim() ?? string.Empty;
        }
    }

    /// <summary>
    /// Builds a scoped <see cref="LocalAiUserSettings"/> instance pointing at this resolved endpoint
    /// so <see cref="Rollkomat.Core.Ai.ILocalAiClient"/> calls target the exact server and token.
    /// </summary>
    public LocalAiUserSettings ToRuntimeSettings(LocalAiUserSettings baseSettings)
    {
        ArgumentNullException.ThrowIfNull(baseSettings);
        return baseSettings with
        {
            BaseUrl = BaseUrl,
            ApiBearerToken = ApiBearerToken,
            ModelId = ModelId
        };
    }
}
