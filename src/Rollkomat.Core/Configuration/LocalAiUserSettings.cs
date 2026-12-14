namespace Rollkomat.Core.Configuration;

/// <summary>
/// Runtime user settings for connecting to LM Studio (or another OpenAI-compatible local server).
/// Stored outside Git in %LocalAppData%\Rollkomat\local-settings.json with encrypted token protection.
/// </summary>
public sealed record LocalAiUserSettings(
    string BaseUrl,
    string ModelId,
    string ApiBearerToken)
{
    /// <summary>
    /// True when a non-whitespace Bearer token is configured and should be sent as an Authorization header.
    /// </summary>
    public bool HasBearerToken => !string.IsNullOrWhiteSpace(ApiBearerToken);
}
