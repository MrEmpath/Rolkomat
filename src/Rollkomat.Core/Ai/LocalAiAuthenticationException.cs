namespace Rollkomat.Core.Ai;

/// <summary>
/// Thrown when the local AI server rejects authentication (HTTP 401/403).
/// Allows batch orchestrators to fail fast instead of repeating futile requests across all remaining clips.
/// </summary>
public sealed class LocalAiAuthenticationException : Exception
{
    public LocalAiAuthenticationException(string message, int statusCode)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
