using Rollkomat.Core.Configuration;

namespace Rollkomat.Core.Ai;

/// <summary>
/// Describes a single local model reported by LM Studio (/api/v1/models) or an OpenAI-compatible server (/v1/models).
/// </summary>
public sealed record LocalAiModelInfo(
    string Id,
    bool IsLoaded,
    IReadOnlyList<string> LoadedInstanceIds);

/// <summary>
/// Result of testing connectivity and listing models from a local OpenAI-compatible AI server.
/// </summary>
public sealed record LocalAiConnectionResult(
    bool IsSuccess,
    IReadOnlyList<string> Models,
    string Message,
    int? StatusCode = null,
    IReadOnlyList<LocalAiModelInfo>? DetailedModels = null,
    bool SupportsNativeModelManagement = false);

/// <summary>
/// Result of verifying and (when necessary) switching the loaded model in LM Studio via Model Guard.
/// </summary>
public sealed record ModelGuardResult(
    bool IsReady,
    string ActiveModelId,
    bool SwitchedModels,
    IReadOnlyList<string> UnloadedInstanceIds,
    string Message);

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
/// Raw text completion returned by the AI model along with OpenAI-compatible finish_reason
/// and optional latency/token usage telemetry.
/// </summary>
public sealed record LocalAiTextCompletion(
    string Content,
    string? FinishReason,
    AiRequestTelemetry? Telemetry = null)
{
    public bool WasTruncatedByLength =>
        string.Equals(FinishReason, "length", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Describes a model returned by a remote OpenAI-compatible /models catalog (for example, OpenRouter /api/v1/models).
/// </summary>
public sealed record RemoteCatalogModelInfo(
    string Id,
    string DisplayName,
    bool SupportsVision)
{
    public string PickerLabel => SupportsVision ? $"{Id} [Vision]" : Id;
}

/// <summary>
/// Result of querying a remote OpenAI-compatible endpoint's /models catalog.
/// </summary>
public sealed record RemoteEndpointCheckResult(
    bool IsSuccess,
    IReadOnlyList<RemoteCatalogModelInfo> CatalogModels,
    string Message,
    int? StatusCode = null);

/// <summary>
/// Contract for interacting with LM Studio or any OpenAI-compatible local or remote AI server.
/// </summary>
public interface ILocalAiClient
{
    /// <summary>
    /// Verifies connectivity and discovers available local models (preferring LM Studio /api/v1/models
    /// so unloaded downloaded models are listed too, with automatic fallback to /v1/models).
    /// </summary>
    Task<LocalAiConnectionResult> TestConnectionAndListModelsAsync(
        LocalAiUserSettings settings,
        CancellationToken cancellationToken);

    /// <summary>
    /// Queries a remote OpenAI-compatible endpoint's /models catalog (for example, OpenRouter /api/v1/models)
    /// without invoking LM Studio native model management endpoints or consuming inference tokens.
    /// </summary>
    Task<RemoteEndpointCheckResult> QueryRemoteModelsAsync(
        string baseUrl,
        string apiBearerToken,
        CancellationToken cancellationToken);

    /// <summary>
    /// Ensures <paramref name="preferredModelId"/> is currently loaded in LM Studio before a module executes.
    /// If another model is occupying VRAM, unloads conflicting instance(s) first and then loads the preferred model.
    /// </summary>
    Task<ModelGuardResult> EnsurePreferredModelLoadedAsync(
        LocalAiUserSettings settings,
        string preferredModelId,
        IProgress<string>? statusProgress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sends a single JPEG frame and returns both the raw assistant text response and per-request telemetry.
    /// </summary>
    Task<LocalAiTextCompletion> AnalyzeFrameWithMetadataAsync(
        LocalAiUserSettings settings,
        string systemPrompt,
        string userMessage,
        byte[] jpegImageBytes,
        CancellationToken cancellationToken,
        string? modelIdOverride = null);

    /// <summary>
    /// Sends a single JPEG frame and returns the raw assistant text response (expected to contain strict JSON).
    /// </summary>
    Task<string> AnalyzeFrameRawAsync(
        LocalAiUserSettings settings,
        string systemPrompt,
        string userMessage,
        byte[] jpegImageBytes,
        CancellationToken cancellationToken,
        string? modelIdOverride = null);

    /// <summary>
    /// Sends a text-only prompt (for clip summary synthesis or Module 2 reel timeline planning).
    /// </summary>
    Task<string> CompleteTextRawAsync(
        LocalAiUserSettings settings,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken,
        string? modelIdOverride = null);

    /// <summary>
    /// Sends a text-only prompt with explicit sampling temperature and optional seed,
    /// returning both assistant text and finish_reason metadata for truncation detection.
    /// </summary>
    Task<LocalAiTextCompletion> CompleteTextWithMetadataAsync(
        LocalAiUserSettings settings,
        string systemPrompt,
        string userMessage,
        double temperature,
        CancellationToken cancellationToken,
        string? modelIdOverride = null,
        int? seed = null);
}
