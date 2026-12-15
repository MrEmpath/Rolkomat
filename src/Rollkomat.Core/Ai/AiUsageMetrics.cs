using System.Globalization;

namespace Rollkomat.Core.Ai;

/// <summary>
/// Per-request latency and OpenAI-compatible token usage telemetry captured from a single /chat/completions call.
/// Works across LM Studio, OpenRouter, and Google Gemini OpenAI-compatible endpoints, degrading gracefully
/// when a server omits the optional <c>usage</c> object.
/// </summary>
public sealed record AiRequestTelemetry(
    double ElapsedSeconds,
    int? PromptTokens,
    int? CompletionTokens,
    int? TotalTokens,
    int? ReasoningTokens = null)
{
    public bool HasUsage =>
        PromptTokens.HasValue || CompletionTokens.HasValue || TotalTokens.HasValue;

    /// <summary>
    /// Output generation throughput (completion tokens per second) for this single request, when measurable.
    /// </summary>
    public double? TokensPerSecond =>
        CompletionTokens is > 0 && ElapsedSeconds > 0.001
            ? CompletionTokens.Value / ElapsedSeconds
            : null;
}

/// <summary>
/// Immutable run-level telemetry snapshot safe to publish across async progress boundaries to the WPF UI.
/// </summary>
public sealed record AiTelemetrySnapshot(
    int RequestCount,
    int UsageReportedCount,
    long TotalPromptTokens,
    long TotalCompletionTokens,
    long TotalTokens,
    long TotalReasoningTokens,
    double TotalElapsedSeconds,
    double UsageReportedElapsedSeconds,
    AiRequestTelemetry? LastRequest)
{
    public static AiTelemetrySnapshot Empty { get; } = new(
        RequestCount: 0,
        UsageReportedCount: 0,
        TotalPromptTokens: 0,
        TotalCompletionTokens: 0,
        TotalTokens: 0,
        TotalReasoningTokens: 0,
        TotalElapsedSeconds: 0.0,
        UsageReportedElapsedSeconds: 0.0,
        LastRequest: null);

    /// <summary>
    /// Running average generation speed across all requests that reported completion token counts.
    /// </summary>
    public double? AverageTokensPerSecond =>
        TotalCompletionTokens > 0 && UsageReportedElapsedSeconds > 0.001
            ? TotalCompletionTokens / UsageReportedElapsedSeconds
            : null;

    public double AverageRequestSeconds =>
        RequestCount > 0 ? TotalElapsedSeconds / RequestCount : 0.0;

    /// <summary>
    /// Formats a concise single-line summary for the telemetry strip below the progress bar and activity logs.
    /// </summary>
    public string FormatCompactDisplay()
    {
        if (RequestCount <= 0)
        {
            return "AI Metrics: waiting for first AI request...";
        }

        if (UsageReportedCount <= 0)
        {
            string lastSec = LastRequest is not null
                ? LastRequest.ElapsedSeconds.ToString("0.0", CultureInfo.InvariantCulture)
                : "0.0";
            return $"AI Metrics: Reqs: {RequestCount}  |  Avg time: {AverageRequestSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s (Last: {lastSec}s)  |  Tokens: n/a (server did not report usage)";
        }

        string avgSpeed = AverageTokensPerSecond.HasValue
            ? $"{AverageTokensPerSecond.Value.ToString("0.0", CultureInfo.InvariantCulture)} tok/s"
            : "n/a";
        string lastSpeed = LastRequest?.TokensPerSecond is double lps
            ? $"{lps.ToString("0.0", CultureInfo.InvariantCulture)} tok/s"
            : "n/a";

        string lastPart;
        if (LastRequest is { HasUsage: true })
        {
            int lastIn = LastRequest.PromptTokens ?? 0;
            int lastOut = LastRequest.CompletionTokens ?? 0;
            string lastThink = LastRequest.ReasoningTokens is > 0
                ? $", {LastRequest.ReasoningTokens.Value.ToString("N0", CultureInfo.InvariantCulture)} think"
                : string.Empty;
            lastPart = $"Last: {lastIn.ToString("N0", CultureInfo.InvariantCulture)} in / {lastOut.ToString("N0", CultureInfo.InvariantCulture)} out{lastThink}";
        }
        else
        {
            lastPart = "Last: n/a";
        }

        string totalThinkPart = TotalReasoningTokens > 0
            ? $", Thinking: {TotalReasoningTokens.ToString("N0", CultureInfo.InvariantCulture)}"
            : string.Empty;

        return $"AI Metrics: Avg {avgSpeed} (Last: {lastSpeed})  |  {lastPart}  |  Total: {TotalTokens.ToString("N0", CultureInfo.InvariantCulture)} tok (In: {TotalPromptTokens.ToString("N0", CultureInfo.InvariantCulture)}, Out: {TotalCompletionTokens.ToString("N0", CultureInfo.InvariantCulture)}{totalThinkPart})  |  Reqs: {RequestCount}";
    }
}

/// <summary>
/// Thread-safe per-run accumulator aggregating <see cref="AiRequestTelemetry"/> across frames or timeline slots.
/// </summary>
public sealed class AiTelemetryAccumulator
{
    private readonly object _sync = new();
    private int _requestCount;
    private int _usageReportedCount;
    private long _totalPromptTokens;
    private long _totalCompletionTokens;
    private long _totalTokens;
    private long _totalReasoningTokens;
    private double _totalElapsedSeconds;
    private double _usageReportedElapsedSeconds;
    private AiRequestTelemetry? _lastRequest;

    public AiTelemetrySnapshot Record(AiRequestTelemetry? telemetry)
    {
        if (telemetry is null)
        {
            return GetSnapshot();
        }

        lock (_sync)
        {
            _requestCount++;
            double safeElapsed = double.IsFinite(telemetry.ElapsedSeconds) && telemetry.ElapsedSeconds > 0.0
                ? telemetry.ElapsedSeconds
                : 0.0;
            _totalElapsedSeconds += safeElapsed;
            _lastRequest = telemetry;

            if (telemetry.HasUsage)
            {
                _usageReportedCount++;
                _usageReportedElapsedSeconds += safeElapsed;
                int prompt = Math.Max(0, telemetry.PromptTokens ?? 0);
                int completion = Math.Max(0, telemetry.CompletionTokens ?? 0);
                int total = telemetry.TotalTokens is > 0
                    ? telemetry.TotalTokens.Value
                    : prompt + completion;
                int reasoning = Math.Max(0, telemetry.ReasoningTokens ?? 0);

                _totalPromptTokens += prompt;
                _totalCompletionTokens += completion;
                _totalTokens += total;
                _totalReasoningTokens += reasoning;
            }

            return CreateSnapshotUnsafe();
        }
    }

    public AiTelemetrySnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return CreateSnapshotUnsafe();
        }
    }

    private AiTelemetrySnapshot CreateSnapshotUnsafe() =>
        new(
            RequestCount: _requestCount,
            UsageReportedCount: _usageReportedCount,
            TotalPromptTokens: _totalPromptTokens,
            TotalCompletionTokens: _totalCompletionTokens,
            TotalTokens: _totalTokens,
            TotalReasoningTokens: _totalReasoningTokens,
            TotalElapsedSeconds: _totalElapsedSeconds,
            UsageReportedElapsedSeconds: _usageReportedElapsedSeconds,
            LastRequest: _lastRequest);
}
