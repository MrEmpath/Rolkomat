using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Scanning;

namespace Rollkomat.Core.Ai;

/// <summary>
/// Result of testing connectivity and listing models from a local OpenAI-compatible AI server.
/// </summary>
public sealed record LocalAiConnectionResult(
    bool IsSuccess,
    IReadOnlyList<string> Models,
    string Message,
    int? StatusCode = null);

/// <summary>
/// Parsed and validated per-frame analysis output returned by the local Vision model.
/// </summary>
public sealed record FrameAnalysisRawResult(
    string VisualDescription,
    string EditorNotes,
    int SharpnessScore,
    string MotionLevel);

/// <summary>
/// Parsed and validated clip-level summary synthesized for the downstream Module 2 editing LLM.
/// </summary>
public sealed record ClipSummaryRawResult(
    string ClipSummary,
    string OverallEditorNotes,
    IReadOnlyList<string> Tags);

/// <summary>
/// Contract for interacting with LM Studio or any OpenAI-compatible local AI server.
/// </summary>
public interface ILocalAiClient
{
    /// <summary>
    /// Verifies connectivity via GET /v1/models (sending Authorization: Bearer when configured) and returns model IDs.
    /// </summary>
    Task<LocalAiConnectionResult> TestConnectionAndListModelsAsync(
        LocalAiUserSettings settings,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sends a single JPEG frame and returns the raw assistant text response (expected to contain strict JSON).
    /// </summary>
    Task<string> AnalyzeFrameRawAsync(
        LocalAiUserSettings settings,
        string systemPrompt,
        string userMessage,
        byte[] jpegImageBytes,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sends a lightweight text-only prompt to synthesize clip-level summary, editor notes, and tags.
    /// </summary>
    Task<string> CompleteTextRawAsync(
        LocalAiUserSettings settings,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken);
}
