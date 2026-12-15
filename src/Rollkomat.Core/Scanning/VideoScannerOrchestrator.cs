using Rollkomat.Core.Ai;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Scanning;
using Rollkomat.Core.Media;
using Rollkomat.Core.Validation;

namespace Rollkomat.Core.Scanning;

/// <summary>
/// Coordinates the complete Module 1 non-destructive video scanning pipeline:
/// input validation -> LM Studio preferred model guard -> read-only metadata probe &amp; frame sampling ->
/// frame-by-frame Vision analysis (with 1 JSON-repair retry) -> clip summary synthesis ->
/// atomic uniform sidecar JSON persistence.
/// </summary>
public sealed class VideoScannerOrchestrator
{
    private readonly VideoScanValidator _scanValidator;
    private readonly LocalAiSettingsValidator _aiSettingsValidator;
    private readonly IVideoMediaService _mediaService;
    private readonly ILocalAiClient _aiClient;
    private readonly SidecarJsonWriter _sidecarWriter;

    public VideoScannerOrchestrator(
        VideoScanValidator scanValidator,
        LocalAiSettingsValidator aiSettingsValidator,
        IVideoMediaService mediaService,
        ILocalAiClient aiClient,
        SidecarJsonWriter sidecarWriter)
    {
        _scanValidator = scanValidator ?? throw new ArgumentNullException(nameof(scanValidator));
        _aiSettingsValidator = aiSettingsValidator ?? throw new ArgumentNullException(nameof(aiSettingsValidator));
        _mediaService = mediaService ?? throw new ArgumentNullException(nameof(mediaService));
        _aiClient = aiClient ?? throw new ArgumentNullException(nameof(aiClient));
        _sidecarWriter = sidecarWriter ?? throw new ArgumentNullException(nameof(sidecarWriter));
    }

    /// <summary>
    /// Scans all discovered clips from a validated folder request sequentially, isolating errors per clip
    /// and cleaning up temporary frames.
    /// </summary>
    public async Task<ScanBatchSummary> ScanClipsAsync(
        VideoScanRequest request,
        IReadOnlyList<DiscoveredVideoClip> clips,
        LocalAiUserSettings aiSettings,
        IProgress<ScanProgressUpdate>? progress,
        CancellationToken cancellationToken)
    {
        ValidationResult scanValidation = _scanValidator.Validate(request, requireExistingFolder: true);
        if (!scanValidation.IsValid)
        {
            throw new ArgumentException(string.Join(" ", scanValidation.Errors), nameof(request));
        }

        return await ExecuteScanCoreAsync(request, clips, aiSettings, progress, cancellationToken);
    }

    /// <summary>
    /// Scans an explicit list of video clips that may reside across multiple folders
    /// (for example, on-demand analysis of unanalyzed clips added to the Module 2 workspace).
    /// </summary>
    public async Task<ScanBatchSummary> ScanSpecificClipsAsync(
        VideoScanRequest request,
        IReadOnlyList<DiscoveredVideoClip> clips,
        LocalAiUserSettings aiSettings,
        IProgress<ScanProgressUpdate>? progress,
        CancellationToken cancellationToken)
    {
        ValidationResult scanValidation = _scanValidator.Validate(request, requireExistingFolder: false);
        if (!scanValidation.IsValid)
        {
            throw new ArgumentException(string.Join(" ", scanValidation.Errors), nameof(request));
        }

        return await ExecuteScanCoreAsync(request, clips, aiSettings, progress, cancellationToken);
    }

    private async Task<ScanBatchSummary> ExecuteScanCoreAsync(
        VideoScanRequest request,
        IReadOnlyList<DiscoveredVideoClip> clips,
        LocalAiUserSettings aiSettings,
        IProgress<ScanProgressUpdate>? progress,
        CancellationToken cancellationToken)
    {
        ValidationResult aiValidation = _aiSettingsValidator.Validate(aiSettings, requireModelId: true);
        if (!aiValidation.IsValid)
        {
            throw new ArgumentException(string.Join(" ", aiValidation.Errors), nameof(aiSettings));
        }

        ArgumentNullException.ThrowIfNull(clips);

        int processedCount = 0;
        int skippedCount = 0;
        int failedCount = 0;
        bool wasCancelled = false;
        var errors = new List<string>();
        var telemetryAccumulator = new AiTelemetryAccumulator();
        int totalClips = clips.Count;

        bool hasClipToAnalyze = clips.Any(c =>
            !(c.HasExistingSidecar && request.ExistingSidecarPolicy == ExistingSidecarPolicy.SkipExisting));

        ResolvedAiEndpoint resolvedEndpoint = aiSettings.ResolveModule1Endpoint();
        LocalAiUserSettings runtimeAiSettings = resolvedEndpoint.ToRuntimeSettings(aiSettings);
        string activeModelId = resolvedEndpoint.ModelId;

        // Enforce LM Studio Model Guard for local models; skip automatically for online network profiles.
        if (hasClipToAnalyze)
        {
            if (resolvedEndpoint.IsOnline)
            {
                progress?.Report(new ScanProgressUpdate(
                    CurrentClipIndex: 0,
                    TotalClips: totalClips,
                    CurrentClipName: string.Empty,
                    CurrentFrameIndex: 0,
                    TotalFramesInClip: 0,
                    Message: $"Online model selected: {resolvedEndpoint.DisplayLabel} ({resolvedEndpoint.HostDisplay}) — LM Studio Model Guard skipped."));
            }
            else
            {
                var guardProgress = new Progress<string>(msg =>
                    progress?.Report(new ScanProgressUpdate(0, totalClips, string.Empty, 0, 0, msg)));

                try
                {
                    ModelGuardResult guardResult = await _aiClient.EnsurePreferredModelLoadedAsync(
                        runtimeAiSettings,
                        activeModelId,
                        guardProgress,
                        cancellationToken);

                    if (!guardResult.IsReady)
                    {
                        errors.Add(guardResult.Message);
                        progress?.Report(new ScanProgressUpdate(
                            CurrentClipIndex: 0,
                            TotalClips: totalClips,
                            CurrentClipName: string.Empty,
                            CurrentFrameIndex: 0,
                            TotalFramesInClip: 0,
                            Message: $"Model Guard stopped scan: {guardResult.Message}",
                            IsError: true));

                        return new ScanBatchSummary(
                            TotalDiscovered: totalClips,
                            ProcessedCount: 0,
                            SkippedCount: 0,
                            FailedCount: totalClips,
                            WasCancelled: false,
                            Errors: errors);
                    }

                    activeModelId = guardResult.ActiveModelId;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return new ScanBatchSummary(totalClips, 0, 0, 0, WasCancelled: true, Errors: errors);
                }
                catch (LocalAiAuthenticationException authEx)
                {
                    errors.Add(authEx.Message);
                    progress?.Report(new ScanProgressUpdate(0, totalClips, string.Empty, 0, 0, authEx.Message, IsError: true));
                    return new ScanBatchSummary(totalClips, 0, 0, totalClips, WasCancelled: false, Errors: errors);
                }
                catch (Exception ex)
                {
                    string guardError = $"Model Guard failed before scanning: {ex.Message}";
                    errors.Add(guardError);
                    progress?.Report(new ScanProgressUpdate(0, totalClips, string.Empty, 0, 0, guardError, IsError: true));
                    return new ScanBatchSummary(totalClips, 0, 0, totalClips, WasCancelled: false, Errors: errors);
                }
            }
        }

        for (int clipIndex = 0; clipIndex < totalClips; clipIndex++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                wasCancelled = true;
                break;
            }

            DiscoveredVideoClip clip = clips[clipIndex];
            string clipName = Path.GetFileName(clip.VideoFilePath);

            if (clip.HasExistingSidecar && request.ExistingSidecarPolicy == ExistingSidecarPolicy.SkipExisting)
            {
                skippedCount++;
                progress?.Report(new ScanProgressUpdate(
                    CurrentClipIndex: clipIndex + 1,
                    TotalClips: totalClips,
                    CurrentClipName: clipName,
                    CurrentFrameIndex: 0,
                    TotalFramesInClip: 0,
                    Message: $"Skipped '{clipName}' (existing sidecar preserved).",
                    IsWarning: true));
                continue;
            }

            // Isolate per-clip temporary sampled JPEG frames under %TEMP%\Rollkomat and guarantee cleanup.
            string tempDir = Path.Combine(Path.GetTempPath(), "Rollkomat", $"scan-{Guid.NewGuid():N}");

            try
            {
                progress?.Report(new ScanProgressUpdate(
                    CurrentClipIndex: clipIndex + 1,
                    TotalClips: totalClips,
                    CurrentClipName: clipName,
                    CurrentFrameIndex: 0,
                    TotalFramesInClip: 0,
                    Message: $"Probing metadata for '{clipName}'..."));

                VideoTechnicalMetadata metadata = await _mediaService.ProbeMetadataAsync(
                    clip.VideoFilePath,
                    cancellationToken);

                IReadOnlyList<double> sampleTimestamps = SamplingPlanCalculator.CalculateTimestamps(
                    metadata.DurationSeconds,
                    request.SamplingIntervalSeconds,
                    request.MaxFramesPerClip);

                progress?.Report(new ScanProgressUpdate(
                    CurrentClipIndex: clipIndex + 1,
                    TotalClips: totalClips,
                    CurrentClipName: clipName,
                    CurrentFrameIndex: 0,
                    TotalFramesInClip: sampleTimestamps.Count,
                    Message: $"Sampling {sampleTimestamps.Count} frame(s) from '{clipName}' ({metadata.Width}x{metadata.Height}, {metadata.Codec}, {metadata.Fps:0.##} fps)..."));

                IReadOnlyList<SampledFrame> sampledFrames = await _mediaService.SampleFramesAsync(
                    clip.VideoFilePath,
                    metadata,
                    sampleTimestamps,
                    tempDir,
                    cancellationToken);

                var analyzedFrames = new List<FrameAnalysisEntry>(sampledFrames.Count);

                for (int frameIdx = 0; frameIdx < sampledFrames.Count; frameIdx++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    SampledFrame frame = sampledFrames[frameIdx];
                    progress?.Report(new ScanProgressUpdate(
                        CurrentClipIndex: clipIndex + 1,
                        TotalClips: totalClips,
                        CurrentClipName: clipName,
                        CurrentFrameIndex: frameIdx + 1,
                        TotalFramesInClip: sampledFrames.Count,
                        Message: $"Analyzing '{clipName}' — frame {frameIdx + 1}/{sampledFrames.Count} ({frame.Timecode})..."));

                    FrameAnalysisRawResult frameResult = await AnalyzeFrameWithSingleRetryAsync(
                        clipName,
                        frame,
                        metadata,
                        request.UserPrompt,
                        runtimeAiSettings,
                        activeModelId,
                        telemetryAccumulator,
                        cancellationToken);

                    progress?.Report(new ScanProgressUpdate(
                        CurrentClipIndex: clipIndex + 1,
                        TotalClips: totalClips,
                        CurrentClipName: clipName,
                        CurrentFrameIndex: frameIdx + 1,
                        TotalFramesInClip: sampledFrames.Count,
                        Message: string.Empty,
                        Telemetry: telemetryAccumulator.GetSnapshot()));

                    analyzedFrames.Add(new FrameAnalysisEntry(
                        FrameNumber: frame.FrameNumber,
                        TimestampSeconds: frame.TimestampSeconds,
                        Timecode: frame.Timecode,
                        VisualDescription: frameResult.VisualDescription,
                        EditorNotes: frameResult.EditorNotes,
                        SharpnessScore: frameResult.SharpnessScore,
                        MotionLevel: frameResult.MotionLevel));
                }

                progress?.Report(new ScanProgressUpdate(
                    CurrentClipIndex: clipIndex + 1,
                    TotalClips: totalClips,
                    CurrentClipName: clipName,
                    CurrentFrameIndex: sampledFrames.Count,
                    TotalFramesInClip: sampledFrames.Count,
                    Message: $"Synthesizing English clip summary for '{clipName}'..."));

                ClipSummaryRawResult summary = await SynthesizeSummaryWithFallbackAsync(
                    clipName,
                    metadata,
                    request.UserPrompt,
                    analyzedFrames,
                    runtimeAiSettings,
                    activeModelId,
                    telemetryAccumulator,
                    cancellationToken);

                var sidecar = new ClipSidecarDocument(
                    SchemaVersion: ClipSidecarDocument.CurrentSchemaVersion,
                    ScannedAtUtc: DateTimeOffset.UtcNow,
                    SourceFileName: clipName,
                    UserPrompt: request.UserPrompt.Trim(),
                    ModelId: activeModelId,
                    TechnicalMetadata: metadata,
                    ClipSummary: summary.ClipSummary,
                    OverallEditorNotes: summary.OverallEditorNotes,
                    Tags: summary.Tags,
                    Frames: analyzedFrames);

                await _sidecarWriter.WriteAtomicallyAsync(clip.SidecarFilePath, sidecar, cancellationToken);

                processedCount++;
                progress?.Report(new ScanProgressUpdate(
                    CurrentClipIndex: clipIndex + 1,
                    TotalClips: totalClips,
                    CurrentClipName: clipName,
                    CurrentFrameIndex: sampledFrames.Count,
                    TotalFramesInClip: sampledFrames.Count,
                    Message: $"Completed '{clipName}' ({metadata.Codec}, {analyzedFrames.Count} frames) -> {Path.GetFileName(clip.SidecarFilePath)}",
                    Telemetry: telemetryAccumulator.GetSnapshot()));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                wasCancelled = true;
                progress?.Report(new ScanProgressUpdate(
                    CurrentClipIndex: clipIndex + 1,
                    TotalClips: totalClips,
                    CurrentClipName: clipName,
                    CurrentFrameIndex: 0,
                    TotalFramesInClip: 0,
                    Message: "Scan cancelled by user. Temporary frames cleaned up.",
                    IsWarning: true));
                break;
            }
            catch (LocalAiAuthenticationException authEx)
            {
                failedCount++;
                string authError = $"Authentication stopped scan on '{clipName}': {authEx.Message}";
                errors.Add(authError);

                // Fail fast on HTTP 401/403 so we do not waste FFmpeg work across all remaining clips.
                progress?.Report(new ScanProgressUpdate(
                    CurrentClipIndex: clipIndex + 1,
                    TotalClips: totalClips,
                    CurrentClipName: clipName,
                    CurrentFrameIndex: 0,
                    TotalFramesInClip: 0,
                    Message: authError,
                    IsError: true));
                break;
            }
            catch (Exception ex)
            {
                failedCount++;
                string errorEntry = $"Failed '{clipName}': {ex.Message}";
                errors.Add(errorEntry);

                // Never write a partial or broken sidecar file; log the failure and continue with the next clip.
                progress?.Report(new ScanProgressUpdate(
                    CurrentClipIndex: clipIndex + 1,
                    TotalClips: totalClips,
                    CurrentClipName: clipName,
                    CurrentFrameIndex: 0,
                    TotalFramesInClip: 0,
                    Message: errorEntry,
                    IsError: true));
            }
            finally
            {
                CleanupTempDirectory(tempDir);
            }
        }

        return new ScanBatchSummary(
            TotalDiscovered: totalClips,
            ProcessedCount: processedCount,
            SkippedCount: skippedCount,
            FailedCount: failedCount,
            WasCancelled: wasCancelled,
            Errors: errors,
            Telemetry: telemetryAccumulator.GetSnapshot());
    }

    private async Task<FrameAnalysisRawResult> AnalyzeFrameWithSingleRetryAsync(
        string clipName,
        SampledFrame frame,
        VideoTechnicalMetadata metadata,
        string userPrompt,
        LocalAiUserSettings aiSettings,
        string activeModelId,
        AiTelemetryAccumulator telemetryAccumulator,
        CancellationToken cancellationToken)
    {
        byte[] imageBytes = await File.ReadAllBytesAsync(frame.ImageFilePath, cancellationToken);
        string frameSystemPrompt = aiSettings.EffectiveFrameAnalysisPrompt;

        string initialUserMessage = MasterSkillPrompts.BuildFrameUserMessage(
            clipName,
            frame,
            metadata,
            userPrompt);

        LocalAiTextCompletion firstCompletion = await _aiClient.AnalyzeFrameWithMetadataAsync(
            aiSettings,
            frameSystemPrompt,
            initialUserMessage,
            imageBytes,
            cancellationToken,
            modelIdOverride: activeModelId);
        telemetryAccumulator.Record(firstCompletion.Telemetry);
        string rawResponse = firstCompletion.Content;

        if (AiResponseParser.TryParseFrameAnalysis(rawResponse, out FrameAnalysisRawResult? firstAttempt, out string firstError) &&
            firstAttempt is not null)
        {
            return firstAttempt;
        }

        // One automatic JSON-repair retry for malformed output from local Vision models.
        string repairMessage = MasterSkillPrompts.BuildJsonRepairUserMessage(
            clipName,
            frame,
            userPrompt,
            rawResponse);

        LocalAiTextCompletion retryCompletion = await _aiClient.AnalyzeFrameWithMetadataAsync(
            aiSettings,
            frameSystemPrompt,
            repairMessage,
            imageBytes,
            cancellationToken,
            modelIdOverride: activeModelId);
        telemetryAccumulator.Record(retryCompletion.Telemetry);
        string retryResponse = retryCompletion.Content;

        if (AiResponseParser.TryParseFrameAnalysis(retryResponse, out FrameAnalysisRawResult? retryAttempt, out string retryError) &&
            retryAttempt is not null)
        {
            return retryAttempt;
        }

        throw new InvalidOperationException(
            $"Local AI returned invalid JSON for frame #{frame.FrameNumber} after 1 retry (initial: {firstError}; retry: {retryError}).");
    }

    private async Task<ClipSummaryRawResult> SynthesizeSummaryWithFallbackAsync(
        string clipName,
        VideoTechnicalMetadata metadata,
        string userPrompt,
        IReadOnlyList<FrameAnalysisEntry> analyzedFrames,
        LocalAiUserSettings aiSettings,
        string activeModelId,
        AiTelemetryAccumulator telemetryAccumulator,
        CancellationToken cancellationToken)
    {
        try
        {
            string summaryMessage = MasterSkillPrompts.BuildClipSummaryUserMessage(
                clipName,
                metadata,
                userPrompt,
                analyzedFrames);

            LocalAiTextCompletion summaryCompletion = await _aiClient.CompleteTextWithMetadataAsync(
                aiSettings,
                aiSettings.EffectiveClipSummaryPrompt,
                summaryMessage,
                temperature: 0.2,
                cancellationToken,
                modelIdOverride: activeModelId,
                seed: null);
            telemetryAccumulator.Record(summaryCompletion.Telemetry);

            if (AiResponseParser.TryParseClipSummary(summaryCompletion.Content, out ClipSummaryRawResult? parsed, out _) &&
                parsed is not null)
            {
                return parsed;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Fall through to deterministic summary so valid frame work is preserved.
        }

        return AiResponseParser.BuildDeterministicFallbackSummary(metadata, analyzedFrames);
    }

    private static void CleanupTempDirectory(string tempDir)
    {
        if (!Directory.Exists(tempDir))
        {
            return;
        }

        try
        {
            Directory.Delete(tempDir, recursive: true);
        }
        catch (Exception)
        {
            // Best-effort cleanup; OS temp cleanup will handle any transient lock.
        }
    }
}
