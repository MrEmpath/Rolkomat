using System.Globalization;
using System.Text;
using Rollkomat.Core.Ai;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Scanning;
using Rollkomat.Core.Validation;

namespace Rollkomat.Core.Assembly;

/// <summary>
/// Coordinates Module 2 beat-aware iterative reel timeline generation and selective unlocked-slot regeneration:
/// defensive validation -> pre-flight defective-file check -> LM Studio Model Guard ->
/// seed-driven slot-by-slot random candidate drawing (Single-Clip or Mini-Pool) with configurable Variety Presets ->
/// per-slot compact LLM call (+ 1 compact JSON-repair retry, defective clip exclusion &amp; LM Studio health check) ->
/// deterministic C# locking, bounds clamping, placement pinning, Must-include &amp; repeat-gap enforcement.
/// </summary>
public sealed class ReelAssemblyOrchestrator
{
    private const int MaxSingleClipAttemptsPerSlot = 5;
    private const int MaxMiniPoolRetriesPerSlot = 4;
    private const int ConsecutiveLlmFailureHealthCheckThreshold = 3;
    private const int MaxConsecutiveLlmFailuresBeforeAbort = 6;
    private const int MaxAdaptiveSlotsSafetyCap = 120;

    private readonly ReelProjectValidator _projectValidator;
    private readonly LocalAiSettingsValidator _aiSettingsValidator;
    private readonly ILocalAiClient _aiClient;

    public ReelAssemblyOrchestrator(
        ReelProjectValidator projectValidator,
        LocalAiSettingsValidator aiSettingsValidator,
        ILocalAiClient aiClient)
    {
        _projectValidator = projectValidator ?? throw new ArgumentNullException(nameof(projectValidator));
        _aiSettingsValidator = aiSettingsValidator ?? throw new ArgumentNullException(nameof(aiSettingsValidator));
        _aiClient = aiClient ?? throw new ArgumentNullException(nameof(aiClient));
    }

    /// <summary>
    /// Generates a new beat-aware reel timeline or regenerates only unlocked slots while keeping locked slots immutable.
    /// </summary>
    public async Task<ReelAssemblyResult> AssembleReelAsync(
        ReelAssemblyRequest request,
        LocalAiUserSettings aiSettings,
        IProgress<ReelOperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        // Validate syntax, ranges, enums, and path safety first; disk existence & sidecar health are handled
        // immediately below so optional defective files can be logged and auto-substituted without aborting.
        ValidationResult projectValidation = _projectValidator.ValidateAssemblyRequest(request, requireExistingPaths: false);
        if (!projectValidation.IsValid)
        {
            throw new ArgumentException(string.Join(" ", projectValidation.Errors), nameof(request));
        }

        ValidationResult aiValidation = _aiSettingsValidator.Validate(aiSettings, requireModelId: false, requireModule2ModelId: true);
        if (!aiValidation.IsValid)
        {
            throw new ArgumentException(string.Join(" ", aiValidation.Errors), nameof(aiSettings));
        }

        var defects = new List<AssemblyDefectRecord>();
        var warnings = new List<string>();

        // Pre-flight check: abort immediately if any Must-include or Locked asset is missing/corrupted,
        // otherwise log defective optional files and exclude them so assembly continues with healthy scanned clips.
        IReadOnlyList<LoadedWorkspaceAsset> healthyAssets = ValidateAndFilterAssetsPreFlight(request, defects, warnings, progress);

        ReelAssemblyRequest normalizedRequest = request with { ReadyAssets = healthyAssets };
        double fps = ReelFormatCatalog.ToFramesPerSecond(normalizedRequest.FrameRate);
        ReelCapacityAnalysis capacity = BeatGridCalculator.AnalyzeCapacity(normalizedRequest);

        // Short-circuit cleanly if regenerating unlocked slots when every slot is already locked.
        if (normalizedRequest.RegenerateUnlockedOnly)
        {
            if (normalizedRequest.ExistingSlots is null || normalizedRequest.ExistingSlots.Count == 0)
            {
                throw new InvalidOperationException("Cannot regenerate unlocked slots because no timeline has been generated yet.");
            }

            if (normalizedRequest.ExistingSlots.All(s => s.IsLocked))
            {
                warnings.Add("All timeline slots are currently locked. Unlock at least one slot before regenerating.");
                progress?.Report(new ReelOperationProgress(100.0, warnings[0], IsWarning: true));
                return new ReelAssemblyResult(
                    normalizedRequest.ExistingSlots,
                    aiSettings.EffectiveModule2ModelId,
                    ModelWasSwitched: false,
                    Warnings: warnings,
                    SeedUsed: normalizedRequest.RandomSeed ?? 0,
                    Defects: defects,
                    DiagnosticReport: BuildDiagnosticReport(defects, lmStudioStatusNote: null));
            }
        }
        else if (capacity.HasMustIncludeOverflow && !normalizedRequest.AllowMustIncludeOverflow)
        {
            throw new InvalidOperationException(
                capacity.AdvisoryMessage ?? "Too many Must-include files were selected for the current target duration and cadence.");
        }

        if (capacity.HasShortClipConflictForFixedCadence && !string.IsNullOrWhiteSpace(capacity.AdvisoryMessage))
        {
            warnings.Add(capacity.AdvisoryMessage);
        }

        int effectiveSeed = normalizedRequest.RandomSeed ?? Random.Shared.Next(1, int.MaxValue);
        var rng = new Random(effectiveSeed);
        ReelVarietyPreset varietyPreset = aiSettings.GetVarietyPreset(normalizedRequest.VarietyLevel);

        IReadOnlyList<LoadedWorkspaceAsset> numberedAssets = WorkspaceAssetLoader.AssignCatalogIds(healthyAssets);

        ResolvedAiEndpoint resolvedEndpoint = aiSettings.ResolveModule2Endpoint();
        LocalAiUserSettings runtimeAiSettings = resolvedEndpoint.ToRuntimeSettings(aiSettings);
        string activeModelId = resolvedEndpoint.ModelId;
        bool modelWasSwitched = false;

        // Enforce LM Studio Model Guard for local models; skip automatically for online network profiles.
        if (resolvedEndpoint.IsOnline)
        {
            progress?.Report(new ReelOperationProgress(
                10.0,
                $"Online model selected: {resolvedEndpoint.DisplayLabel} ({resolvedEndpoint.HostDisplay}) — LM Studio Model Guard skipped."));
        }
        else
        {
            progress?.Report(new ReelOperationProgress(
                8.0,
                $"Model Guard: verifying Module 2 preferred model '{activeModelId}'..."));
            var guardProgress = new Progress<string>(msg => progress?.Report(new ReelOperationProgress(12.0, msg)));

            ModelGuardResult guardResult = await _aiClient.EnsurePreferredModelLoadedAsync(
                runtimeAiSettings,
                activeModelId,
                guardProgress,
                cancellationToken);

            if (!guardResult.IsReady)
            {
                throw new InvalidOperationException($"Model Guard stopped reel assembly: {guardResult.Message}");
            }

            activeModelId = guardResult.ActiveModelId;
            modelWasSwitched = guardResult.SwitchedModels;
        }

        progress?.Report(new ReelOperationProgress(
            16.0,
            $"Starting {ReelFormatCatalog.GetSelectionModeDisplayName(normalizedRequest.SelectionMode)} " +
            $"| Seed: {effectiveSeed} | {varietyPreset.Name} ({varietyPreset.FormatParameterSummary()})"));

        var telemetryAccumulator = new AiTelemetryAccumulator();
        IReadOnlyList<TimelineSlot> assembledSlots = await AssembleIterativelyAsync(
            normalizedRequest,
            runtimeAiSettings,
            activeModelId,
            varietyPreset,
            effectiveSeed,
            rng,
            capacity,
            numberedAssets,
            fps,
            defects,
            warnings,
            telemetryAccumulator,
            progress,
            cancellationToken);

        AiTelemetrySnapshot finalTelemetry = telemetryAccumulator.GetSnapshot();
        string? diagnosticReport = BuildDiagnosticReport(defects, lmStudioStatusNote: null);
        if (defects.Count > 0)
        {
            warnings.Add($"Detected and auto-substituted {defects.Count} defective/problematic file(s) during assembly. See diagnostic report/log for details.");
        }

        progress?.Report(new ReelOperationProgress(
            100.0,
            $"Timeline ready: {assembledSlots.Count} slot(s) assembled (Seed: {effectiveSeed}, {varietyPreset.Name}).",
            Telemetry: finalTelemetry));

        return new ReelAssemblyResult(
            Slots: assembledSlots,
            ModelUsed: activeModelId,
            ModelWasSwitched: modelWasSwitched,
            Warnings: warnings,
            SeedUsed: effectiveSeed,
            Defects: defects,
            DiagnosticReport: diagnosticReport,
            Telemetry: finalTelemetry);
    }

    private static IReadOnlyList<LoadedWorkspaceAsset> ValidateAndFilterAssetsPreFlight(
        ReelAssemblyRequest request,
        List<AssemblyDefectRecord> defects,
        List<string> warnings,
        IProgress<ReelOperationProgress>? progress)
    {
        var lockedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (request.RegenerateUnlockedOnly && request.ExistingSlots is not null)
        {
            foreach (TimelineSlot lockedSlot in request.ExistingSlots.Where(s => s.IsLocked))
            {
                string fullLocked = Path.GetFullPath(lockedSlot.AssetFilePath.Trim());
                lockedPaths.Add(fullLocked);

                string? lockedDefectReason = CheckFileHealthOnDisk(fullLocked, lockedSlot.AssetKind, sidecar: null, requireSidecar: false);
                if (lockedDefectReason is not null)
                {
                    var defect = new AssemblyDefectRecord(
                        Stage: "Pre-flight Locked Slot Check",
                        AssetDisplayName: lockedSlot.AssetDisplayName,
                        AssetFilePath: fullLocked,
                        IsMustInclude: false,
                        IsLocked: true,
                        Reason: lockedDefectReason,
                        WasAutoSubstituted: false);
                    defects.Add(defect);

                    string report = BuildDiagnosticReport(defects, lmStudioStatusNote: null) ?? defect.ToDiagnosticLine();
                    throw new ReelAssemblyFaultException(
                        $"Assembly aborted: locked slot #{lockedSlot.SlotIndex} ('{lockedSlot.AssetDisplayName}') is defective: {lockedDefectReason}",
                        report,
                        defects);
                }
            }
        }

        // Check any non-ready Must-include items reported in AllWorkspaceAssets (for example MissingOnDisk / InvalidSidecar).
        if (request.AllWorkspaceAssets is not null)
        {
            foreach (LoadedWorkspaceAsset item in request.AllWorkspaceAssets)
            {
                if (item is null || item.Asset is null || item.Status == WorkspaceAssetStatus.Ready)
                {
                    continue;
                }

                string rawPath = item.Asset.FilePath?.Trim() ?? string.Empty;
                string normalizedPath = ReelProjectValidator.IsSafeAbsolutePath(rawPath, out _)
                    ? Path.GetFullPath(rawPath)
                    : rawPath;
                bool isLocked = lockedPaths.Contains(normalizedPath);
                if (item.Asset.IsMustInclude || isLocked)
                {
                    var defect = new AssemblyDefectRecord(
                        Stage: "Pre-flight Workspace Check",
                        AssetDisplayName: item.DisplayName,
                        AssetFilePath: normalizedPath,
                        IsMustInclude: item.Asset.IsMustInclude,
                        IsLocked: isLocked,
                        Reason: $"{item.Status}: {item.StatusMessage}",
                        WasAutoSubstituted: false);
                    defects.Add(defect);

                    string report = BuildDiagnosticReport(defects, lmStudioStatusNote: null) ?? defect.ToDiagnosticLine();
                    throw new ReelAssemblyFaultException(
                        $"Assembly aborted: required asset '{item.DisplayName}' is not usable ({item.Status}: {item.StatusMessage}).",
                        report,
                        defects);
                }
            }
        }

        IReadOnlyList<LoadedWorkspaceAsset> deduplicated = DeduplicateReadyAssets(request.ReadyAssets);
        var healthy = new List<LoadedWorkspaceAsset>(deduplicated.Count);

        foreach (LoadedWorkspaceAsset asset in deduplicated)
        {
            string fullPath = asset.Asset.FilePath;
            bool isLocked = lockedPaths.Contains(fullPath);
            string? defectReason = CheckFileHealthOnDisk(
                fullPath,
                asset.Asset.Kind,
                asset.Sidecar,
                requireSidecar: asset.Asset.Kind == WorkspaceAssetKind.Video);

            if (defectReason is null)
            {
                healthy.Add(asset);
                continue;
            }

            if (asset.Asset.IsMustInclude || isLocked)
            {
                var defect = new AssemblyDefectRecord(
                    Stage: "Pre-flight Asset Integrity",
                    AssetDisplayName: asset.DisplayName,
                    AssetFilePath: fullPath,
                    IsMustInclude: asset.Asset.IsMustInclude,
                    IsLocked: isLocked,
                    Reason: defectReason,
                    WasAutoSubstituted: false);
                defects.Add(defect);

                string report = BuildDiagnosticReport(defects, lmStudioStatusNote: null) ?? defect.ToDiagnosticLine();
                throw new ReelAssemblyFaultException(
                    $"Assembly aborted: required asset '{asset.DisplayName}' is defective ({defectReason}).",
                    report,
                    defects);
            }

            // Optional unlocked asset: log defect, exclude it, and proceed automatically with remaining healthy clips.
            var skippedDefect = new AssemblyDefectRecord(
                Stage: "Pre-flight Asset Integrity",
                AssetDisplayName: asset.DisplayName,
                AssetFilePath: fullPath,
                IsMustInclude: false,
                IsLocked: false,
                Reason: defectReason,
                WasAutoSubstituted: true);
            defects.Add(skippedDefect);
            warnings.Add(skippedDefect.ToDiagnosticLine());
            progress?.Report(new ReelOperationProgress(6.0, skippedDefect.ToDiagnosticLine(), IsWarning: true));
        }

        if (healthy.Count == 0)
        {
            string report = BuildDiagnosticReport(defects, lmStudioStatusNote: null)
                            ?? "No healthy scanned assets remain in the workspace.";
            throw new ReelAssemblyFaultException(
                "Assembly aborted: no healthy scanned assets remain in the workspace after pre-flight validation.",
                report,
                defects);
        }

        return healthy;
    }

    private static string? CheckFileHealthOnDisk(
        string fullPath,
        WorkspaceAssetKind kind,
        ClipSidecarDocument? sidecar,
        bool requireSidecar)
    {
        if (!File.Exists(fullPath))
        {
            return "Source file no longer exists on disk.";
        }

        try
        {
            var fileInfo = new FileInfo(fullPath);
            if (fileInfo.Length <= 0)
            {
                return "Source file is empty (0 bytes).";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Cannot access source file metadata: {ex.Message}";
        }

        if (kind == WorkspaceAssetKind.Video && requireSidecar)
        {
            if (sidecar is null)
            {
                return "Missing parsed .rollkomat.json sidecar data.";
            }

            if (sidecar.TechnicalMetadata is null ||
                !double.IsFinite(sidecar.TechnicalMetadata.DurationSeconds) ||
                sidecar.TechnicalMetadata.DurationSeconds <= 0.05)
            {
                return "Sidecar technical metadata has invalid or zero duration.";
            }
        }

        return null;
    }

    private async Task<IReadOnlyList<TimelineSlot>> AssembleIterativelyAsync(
        ReelAssemblyRequest request,
        LocalAiUserSettings aiSettings,
        string activeModelId,
        ReelVarietyPreset preset,
        int effectiveSeed,
        Random rng,
        ReelCapacityAnalysis capacity,
        IReadOnlyList<LoadedWorkspaceAsset> numberedAssets,
        double fps,
        List<AssemblyDefectRecord> defects,
        List<string> warnings,
        AiTelemetryAccumulator telemetryAccumulator,
        IProgress<ReelOperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var workingSlots = new List<TimelineSlot>();
        var excludedAssetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var llmState = new LlmFaultTracker(telemetryAccumulator);

        if (request.RegenerateUnlockedOnly && request.ExistingSlots is not null)
        {
            IReadOnlyList<TimelineSlot> existing = request.ExistingSlots;
            IReadOnlyList<TimelineSlot> allLockedSlots = existing.Where(s => s.IsLocked).ToArray();
            int unlockedTotal = existing.Count(s => !s.IsLocked);
            int unlockedProcessed = 0;

            for (int i = 0; i < existing.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TimelineSlot slot = existing[i];
                if (slot.IsLocked)
                {
                    // HARD INVARIANT: locked slots are preserved verbatim without any AI mutation.
                    workingSlots.Add(slot with { SlotIndex = i + 1 });
                    continue;
                }

                unlockedProcessed++;
                double pct = 20.0 + ((double)unlockedProcessed / Math.Max(1, unlockedTotal)) * 65.0;
                progress?.Report(new ReelOperationProgress(
                    Math.Round(pct, 1),
                    $"Regenerating unlocked slot #{i + 1} ({unlockedProcessed}/{unlockedTotal})..."));

                var contextSlots = new List<TimelineSlot>(workingSlots.Count + allLockedSlots.Count);
                contextSlots.AddRange(workingSlots);
                foreach (TimelineSlot locked in allLockedSlots)
                {
                    if (locked.SlotIndex > slot.SlotIndex)
                    {
                        contextSlots.Add(locked);
                    }
                }

                var bp = new SlotBlueprint(
                    SlotIndex: i + 1,
                    TimelineStartSeconds: slot.TimelineStartSeconds,
                    TimelineEndSeconds: slot.TimelineEndSeconds,
                    DurationBeats: Math.Round(slot.DurationSeconds / Math.Max(0.1, capacity.BeatDurationSeconds), 2),
                    IsOverflow: slot.IsOverflow);

                TimelineSlot regenerated = await FillSingleSlotIterativelyAsync(
                    bp,
                    request,
                    aiSettings,
                    activeModelId,
                    preset,
                    effectiveSeed,
                    rng,
                    capacity,
                    numberedAssets,
                    contextSlots,
                    excludedAssetPaths,
                    llmState,
                    isAdaptiveCadence: false,
                    avoidPathOnRegen: slot.AssetFilePath,
                    defects,
                    warnings,
                    progress,
                    cancellationToken);

                workingSlots.Add(regenerated);
            }

            var emptyPinned = new HashSet<int>();
            ReelAssemblyRequest noOverflowRegenRequest = request with { AllowMustIncludeOverflow = false };
            EnforceMustIncludeAssets(workingSlots, numberedAssets, emptyPinned, noOverflowRegenRequest, capacity, fps, preset.SlicePolicy, rng, warnings);
            EnforceMinimumRepeatGap(workingSlots, numberedAssets, emptyPinned, noOverflowRegenRequest, preset.SlicePolicy, rng, warnings);
            ReindexSequential(workingSlots);
            return workingSlots;
        }

        if (request.CutCadence == CutCadenceMode.AiAdaptive)
        {
            double currentStart = BeatGridCalculator.SnapToFrameBoundary(Math.Max(0.0, request.BeatOffsetSeconds), fps);
            if (currentStart >= request.TargetDurationSeconds - 0.5)
            {
                currentStart = 0.0;
            }

            int slotNumber = 1;
            while (currentStart < request.TargetDurationSeconds - 0.25 && slotNumber <= MaxAdaptiveSlotsSafetyCap)
            {
                cancellationToken.ThrowIfCancellationRequested();

                double remaining = request.TargetDurationSeconds - currentStart;
                double defaultDuration = Math.Min(remaining, Math.Max(0.5, capacity.DefaultSlotDurationSeconds));
                double defaultBeats = Math.Clamp(Math.Round(defaultDuration / Math.Max(0.1, capacity.BeatDurationSeconds)), 1.0, 16.0);

                double pct = 20.0 + Math.Min(1.0, currentStart / Math.Max(1.0, request.TargetDurationSeconds)) * 65.0;
                progress?.Report(new ReelOperationProgress(
                    Math.Round(pct, 1),
                    $"Assembling adaptive slot #{slotNumber} ({currentStart:0.##}s / {request.TargetDurationSeconds:0.##}s)..."));

                var tentativeBp = new SlotBlueprint(
                    SlotIndex: slotNumber,
                    TimelineStartSeconds: currentStart,
                    TimelineEndSeconds: BeatGridCalculator.SnapToFrameBoundary(currentStart + defaultDuration, fps),
                    DurationBeats: defaultBeats,
                    IsOverflow: false);

                (TimelineSlot filledSlot, double chosenBeats) = await FillSingleSlotIterativelyWithBeatsAsync(
                    tentativeBp,
                    request,
                    aiSettings,
                    activeModelId,
                    preset,
                    effectiveSeed,
                    rng,
                    capacity,
                    numberedAssets,
                    workingSlots,
                    excludedAssetPaths,
                    llmState,
                    isAdaptiveCadence: true,
                    avoidPathOnRegen: null,
                    defects,
                    warnings,
                    progress,
                    cancellationToken);

                double safeBeats = double.IsFinite(chosenBeats) && chosenBeats >= 1.0
                    ? Math.Clamp(Math.Round(chosenBeats), 1.0, 16.0)
                    : defaultBeats;
                double desiredEnd = currentStart + (safeBeats * capacity.BeatDurationSeconds);
                if (desiredEnd > request.TargetDurationSeconds)
                {
                    desiredEnd = request.TargetDurationSeconds;
                }

                double snappedEnd = BeatGridCalculator.SnapToFrameBoundary(desiredEnd, fps);
                if (snappedEnd - currentStart < 0.25)
                {
                    snappedEnd = BeatGridCalculator.SnapToFrameBoundary(request.TargetDurationSeconds, fps);
                }

                if (snappedEnd - currentStart < 0.15)
                {
                    break;
                }

                // Re-clamp source range to the final snapped adaptive slot duration.
                LoadedWorkspaceAsset? matchedAsset = numberedAssets.FirstOrDefault(
                    a => string.Equals(a.Asset.FilePath, filledSlot.AssetFilePath, StringComparison.OrdinalIgnoreCase));

                if (matchedAsset is not null)
                {
                    var finalBp = new SlotBlueprint(slotNumber, currentStart, snappedEnd, safeBeats, IsOverflow: false);
                    filledSlot = CreateValidatedSlot(
                        finalBp,
                        matchedAsset,
                        filledSlot.SourceInSeconds,
                        filledSlot.SourceOutSeconds,
                        filledSlot.AiRationale,
                        request.MuteOriginalClipAudio,
                        workingSlots,
                        preset.SlicePolicy,
                        rng,
                        warnings);
                }
                else
                {
                    filledSlot = filledSlot with { TimelineStartSeconds = currentStart, TimelineEndSeconds = snappedEnd };
                }

                workingSlots.Add(filledSlot);
                currentStart = snappedEnd;
                slotNumber++;
            }
        }
        else
        {
            int extraOverflow = request.AllowMustIncludeOverflow ? capacity.EstimatedOverflowSlotCount : 0;
            IReadOnlyList<SlotBlueprint> fixedBlueprints = BeatGridCalculator.BuildFixedCadenceBlueprints(
                request.TargetDurationSeconds,
                capacity.EffectiveBpm,
                request.BeatOffsetSeconds,
                request.CutCadence,
                fps,
                extraOverflowSlots: extraOverflow);

            for (int i = 0; i < fixedBlueprints.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SlotBlueprint bp = fixedBlueprints[i];

                double pct = 20.0 + ((double)(i + 1) / Math.Max(1, fixedBlueprints.Count)) * 65.0;
                progress?.Report(new ReelOperationProgress(
                    Math.Round(pct, 1),
                    $"Assembling slot #{bp.SlotIndex}/{fixedBlueprints.Count} ({bp.TimelineStartSeconds:0.##}s -> {bp.TimelineEndSeconds:0.##}s)..."));

                TimelineSlot slot = await FillSingleSlotIterativelyAsync(
                    bp,
                    request,
                    aiSettings,
                    activeModelId,
                    preset,
                    effectiveSeed,
                    rng,
                    capacity,
                    numberedAssets,
                    workingSlots,
                    excludedAssetPaths,
                    llmState,
                    isAdaptiveCadence: false,
                    avoidPathOnRegen: null,
                    defects,
                    warnings,
                    progress,
                    cancellationToken);

                workingSlots.Add(slot);
            }
        }

        progress?.Report(new ReelOperationProgress(90.0, "Enforcing Start/End placements, Must-include assets, and minimum repeat gaps..."));

        HashSet<int> pinnedIndices = EnforceStillImagePlacements(workingSlots, numberedAssets, request.MuteOriginalClipAudio, preset.SlicePolicy, rng, warnings);
        EnforceMustIncludeAssets(workingSlots, numberedAssets, pinnedIndices, request, capacity, fps, preset.SlicePolicy, rng, warnings);
        EnforceMinimumRepeatGap(workingSlots, numberedAssets, pinnedIndices, request, preset.SlicePolicy, rng, warnings);
        ReindexSequential(workingSlots);
        return workingSlots;
    }

    private async Task<TimelineSlot> FillSingleSlotIterativelyAsync(
        SlotBlueprint blueprint,
        ReelAssemblyRequest request,
        LocalAiUserSettings aiSettings,
        string activeModelId,
        ReelVarietyPreset preset,
        int effectiveSeed,
        Random rng,
        ReelCapacityAnalysis capacity,
        IReadOnlyList<LoadedWorkspaceAsset> allHealthyAssets,
        IReadOnlyList<TimelineSlot> contextSlots,
        HashSet<string> excludedAssetPaths,
        LlmFaultTracker llmState,
        bool isAdaptiveCadence,
        string? avoidPathOnRegen,
        List<AssemblyDefectRecord> defects,
        List<string> warnings,
        IProgress<ReelOperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        (TimelineSlot slot, _) = await FillSingleSlotIterativelyWithBeatsAsync(
            blueprint,
            request,
            aiSettings,
            activeModelId,
            preset,
            effectiveSeed,
            rng,
            capacity,
            allHealthyAssets,
            contextSlots,
            excludedAssetPaths,
            llmState,
            isAdaptiveCadence,
            avoidPathOnRegen,
            defects,
            warnings,
            progress,
            cancellationToken);

        return slot;
    }

    private async Task<(TimelineSlot Slot, double ChosenBeats)> FillSingleSlotIterativelyWithBeatsAsync(
        SlotBlueprint blueprint,
        ReelAssemblyRequest request,
        LocalAiUserSettings aiSettings,
        string activeModelId,
        ReelVarietyPreset preset,
        int effectiveSeed,
        Random rng,
        ReelCapacityAnalysis capacity,
        IReadOnlyList<LoadedWorkspaceAsset> allHealthyAssets,
        IReadOnlyList<TimelineSlot> contextSlots,
        HashSet<string> excludedAssetPaths,
        LlmFaultTracker llmState,
        bool isAdaptiveCadence,
        string? avoidPathOnRegen,
        List<AssemblyDefectRecord> defects,
        List<string> warnings,
        IProgress<ReelOperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        string recentContext = BuildRecentTimelineContext(contextSlots);

        if (request.SelectionMode == ReelSelectionMode.SingleClipIterative)
        {
            return await FillSlotSingleClipModeAsync(
                blueprint,
                request,
                aiSettings,
                activeModelId,
                preset,
                effectiveSeed,
                rng,
                capacity,
                allHealthyAssets,
                contextSlots,
                excludedAssetPaths,
                llmState,
                isAdaptiveCadence,
                avoidPathOnRegen,
                recentContext,
                defects,
                warnings,
                progress,
                cancellationToken);
        }

        return await FillSlotMiniPoolModeAsync(
            blueprint,
            request,
            aiSettings,
            activeModelId,
            preset,
            effectiveSeed,
            rng,
            capacity,
            allHealthyAssets,
            contextSlots,
            excludedAssetPaths,
            llmState,
            isAdaptiveCadence,
            avoidPathOnRegen,
            recentContext,
            defects,
            warnings,
            progress,
            cancellationToken);
    }

    private async Task<(TimelineSlot Slot, double ChosenBeats)> FillSlotSingleClipModeAsync(
        SlotBlueprint blueprint,
        ReelAssemblyRequest request,
        LocalAiUserSettings aiSettings,
        string activeModelId,
        ReelVarietyPreset preset,
        int effectiveSeed,
        Random rng,
        ReelCapacityAnalysis capacity,
        IReadOnlyList<LoadedWorkspaceAsset> allHealthyAssets,
        IReadOnlyList<TimelineSlot> contextSlots,
        HashSet<string> excludedAssetPaths,
        LlmFaultTracker llmState,
        bool isAdaptiveCadence,
        string? avoidPathOnRegen,
        string recentContext,
        List<AssemblyDefectRecord> defects,
        List<string> warnings,
        IProgress<ReelOperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var triedInSlot = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        (LoadedWorkspaceAsset Asset, RawSingleSlotSuggestion Suggestion)? bestFallback = null;

        for (int attempt = 1; attempt <= MaxSingleClipAttemptsPerSlot; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            List<LoadedWorkspaceAsset> eligible = BuildShuffledEligiblePool(
                allHealthyAssets,
                blueprint,
                contextSlots,
                request.MinRepeatGapSeconds,
                excludedAssetPaths,
                triedInSlot,
                preset.AvoidPreviousRunClips ? request.PreviouslyUsedAssetPaths : null,
                avoidPathOnRegen,
                rng);

            if (eligible.Count == 0)
            {
                break;
            }

            LoadedWorkspaceAsset candidate = eligible[0];
            triedInSlot.Add(candidate.Asset.FilePath);

            string miniCatalog = ReelCatalogBuilder.BuildCompactCatalog([candidate], maxCharacters: 4500);
            string userMessage = MasterSkillPrompts.BuildSingleClipSlotUserMessage(
                request,
                capacity.EffectiveBpm,
                blueprint.SlotIndex,
                blueprint.DurationSeconds,
                blueprint.DurationBeats,
                isAdaptiveCadence,
                miniCatalog,
                recentContext,
                attempt);

            (RawSingleSlotSuggestion? suggestion, string? failureReason) = await RequestSingleSlotWithRetryAsync(
                aiSettings,
                activeModelId,
                preset.Temperature,
                unchecked(effectiveSeed + (blueprint.SlotIndex * 97) + attempt),
                userMessage,
                allowedAssetIdsCsv: candidate.CatalogId,
                defaultAssetId: candidate.CatalogId,
                defaultBeats: blueprint.DurationBeats,
                defaultSlotSeconds: blueprint.DurationSeconds,
                includeMatchFlag: true,
                llmState,
                progress,
                cancellationToken);

            if (suggestion is null)
            {
                await HandleSlotLlmFailureAsync(
                    aiSettings,
                    activeModelId,
                    [candidate],
                    blueprint.SlotIndex,
                    failureReason ?? "Unknown local AI error.",
                    excludedAssetPaths,
                    llmState,
                    defects,
                    warnings,
                    progress,
                    cancellationToken);
                continue;
            }

            llmState.ResetConsecutiveFailures();

            if (suggestion.IsMatch || attempt == MaxSingleClipAttemptsPerSlot)
            {
                TimelineSlot slot = CreateValidatedSlot(
                    blueprint,
                    candidate,
                    suggestion.SourceInSeconds,
                    suggestion.SourceOutSeconds,
                    suggestion.Rationale,
                    request.MuteOriginalClipAudio,
                    contextSlots,
                    preset.SlicePolicy,
                    rng,
                    warnings);
                return (slot, suggestion.DurationBeats);
            }

            bestFallback ??= (candidate, suggestion);
        }

        if (bestFallback is not null)
        {
            TimelineSlot fallbackSlot = CreateValidatedSlot(
                blueprint,
                bestFallback.Value.Asset,
                bestFallback.Value.Suggestion.SourceInSeconds,
                bestFallback.Value.Suggestion.SourceOutSeconds,
                bestFallback.Value.Suggestion.Rationale,
                request.MuteOriginalClipAudio,
                contextSlots,
                preset.SlicePolicy,
                rng,
                warnings);
            return (fallbackSlot, bestFallback.Value.Suggestion.DurationBeats);
        }

        return CreateDeterministicFallbackSlot(
            blueprint,
            request,
            preset.SlicePolicy,
            rng,
            allHealthyAssets,
            contextSlots,
            excludedAssetPaths,
            defects,
            warnings);
    }

    private async Task<(TimelineSlot Slot, double ChosenBeats)> FillSlotMiniPoolModeAsync(
        SlotBlueprint blueprint,
        ReelAssemblyRequest request,
        LocalAiUserSettings aiSettings,
        string activeModelId,
        ReelVarietyPreset preset,
        int effectiveSeed,
        Random rng,
        ReelCapacityAnalysis capacity,
        IReadOnlyList<LoadedWorkspaceAsset> allHealthyAssets,
        IReadOnlyList<TimelineSlot> contextSlots,
        HashSet<string> excludedAssetPaths,
        LlmFaultTracker llmState,
        bool isAdaptiveCadence,
        string? avoidPathOnRegen,
        string recentContext,
        List<AssemblyDefectRecord> defects,
        List<string> warnings,
        IProgress<ReelOperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var triedInSlot = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int attempt = 1; attempt <= MaxMiniPoolRetriesPerSlot; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            List<LoadedWorkspaceAsset> eligible = BuildShuffledEligiblePool(
                allHealthyAssets,
                blueprint,
                contextSlots,
                request.MinRepeatGapSeconds,
                excludedAssetPaths,
                triedInSlot,
                preset.AvoidPreviousRunClips ? request.PreviouslyUsedAssetPaths : null,
                avoidPathOnRegen,
                rng);

            if (eligible.Count == 0)
            {
                break;
            }

            int takeCount = Math.Clamp(preset.MiniPoolSize, ReelVarietyPreset.MinPoolSize, ReelVarietyPreset.MaxPoolSize);
            List<LoadedWorkspaceAsset> miniPool = eligible.Take(Math.Min(takeCount, eligible.Count)).ToList();
            foreach (LoadedWorkspaceAsset item in miniPool)
            {
                triedInSlot.Add(item.Asset.FilePath);
            }

            string miniCatalog = ReelCatalogBuilder.BuildCompactCatalog(miniPool, maxCharacters: 9000);
            string allowedIds = string.Join(", ", miniPool.Select(a => a.CatalogId));
            string userMessage = MasterSkillPrompts.BuildMiniPoolSlotUserMessage(
                request,
                capacity.EffectiveBpm,
                blueprint.SlotIndex,
                blueprint.DurationSeconds,
                blueprint.DurationBeats,
                isAdaptiveCadence,
                miniCatalog,
                recentContext);

            (RawSingleSlotSuggestion? suggestion, string? failureReason) = await RequestSingleSlotWithRetryAsync(
                aiSettings,
                activeModelId,
                preset.Temperature,
                unchecked(effectiveSeed + (blueprint.SlotIndex * 131) + attempt),
                userMessage,
                allowedAssetIdsCsv: allowedIds,
                defaultAssetId: miniPool[0].CatalogId,
                defaultBeats: blueprint.DurationBeats,
                defaultSlotSeconds: blueprint.DurationSeconds,
                includeMatchFlag: false,
                llmState,
                progress,
                cancellationToken);

            if (suggestion is null)
            {
                await HandleSlotLlmFailureAsync(
                    aiSettings,
                    activeModelId,
                    miniPool,
                    blueprint.SlotIndex,
                    failureReason ?? "Unknown local AI error.",
                    excludedAssetPaths,
                    llmState,
                    defects,
                    warnings,
                    progress,
                    cancellationToken);
                continue;
            }

            llmState.ResetConsecutiveFailures();

            LoadedWorkspaceAsset chosen = miniPool.FirstOrDefault(
                a => string.Equals(a.CatalogId, suggestion.AssetId, StringComparison.OrdinalIgnoreCase))
                ?? miniPool[rng.Next(miniPool.Count)];

            TimelineSlot slot = CreateValidatedSlot(
                blueprint,
                chosen,
                suggestion.SourceInSeconds,
                suggestion.SourceOutSeconds,
                suggestion.Rationale,
                request.MuteOriginalClipAudio,
                contextSlots,
                preset.SlicePolicy,
                rng,
                warnings);

            return (slot, suggestion.DurationBeats);
        }

        return CreateDeterministicFallbackSlot(
            blueprint,
            request,
            preset.SlicePolicy,
            rng,
            allHealthyAssets,
            contextSlots,
            excludedAssetPaths,
            defects,
            warnings);
    }

    private async Task<(RawSingleSlotSuggestion? Suggestion, string? ErrorReason)> RequestSingleSlotWithRetryAsync(
        LocalAiUserSettings aiSettings,
        string activeModelId,
        double temperature,
        int callSeed,
        string userMessage,
        string allowedAssetIdsCsv,
        string defaultAssetId,
        double defaultBeats,
        double defaultSlotSeconds,
        bool includeMatchFlag,
        LlmFaultTracker llmState,
        IProgress<ReelOperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        string systemPrompt = aiSettings.EffectiveReelAssemblyPrompt;

        LocalAiTextCompletion firstCompletion;
        try
        {
            firstCompletion = await _aiClient.CompleteTextWithMetadataAsync(
                aiSettings,
                systemPrompt,
                userMessage,
                temperature,
                cancellationToken,
                modelIdOverride: activeModelId,
                seed: callSeed);
            AiTelemetrySnapshot snapshot = llmState.Telemetry.Record(firstCompletion.Telemetry);
            progress?.Report(new ReelOperationProgress(-1.0, string.Empty, Telemetry: snapshot));
        }
        catch (LocalAiAuthenticationException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, $"Local AI request failed: {ex.Message}");
        }

        if (ReelPlanResponseParser.TryParseSingleSlot(
                firstCompletion.Content,
                defaultAssetId,
                defaultBeats,
                out RawSingleSlotSuggestion? firstParsed,
                out string firstError) &&
            firstParsed is not null)
        {
            return (firstParsed, null);
        }

        string truncationNote = firstCompletion.WasTruncatedByLength
            ? " [LM Studio truncated output: finish_reason=length]"
            : string.Empty;
        string detailedFirstError = $"{firstError}{truncationNote}";

        // 1 compact JSON-repair retry using lower temperature to maximize JSON validity.
        string repairMessage = MasterSkillPrompts.BuildSingleSlotJsonRepairMessage(
            allowedAssetIdsCsv,
            defaultBeats,
            defaultSlotSeconds,
            detailedFirstError,
            includeMatchFlag);

        LocalAiTextCompletion retryCompletion;
        try
        {
            retryCompletion = await _aiClient.CompleteTextWithMetadataAsync(
                aiSettings,
                systemPrompt,
                repairMessage,
                temperature: Math.Min(temperature, 0.2),
                cancellationToken,
                modelIdOverride: activeModelId,
                seed: callSeed + 1);
            AiTelemetrySnapshot retrySnapshot = llmState.Telemetry.Record(retryCompletion.Telemetry);
            progress?.Report(new ReelOperationProgress(-1.0, string.Empty, Telemetry: retrySnapshot));
        }
        catch (LocalAiAuthenticationException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, $"Initial: {detailedFirstError}; Retry request failed: {ex.Message}");
        }

        if (ReelPlanResponseParser.TryParseSingleSlot(
                retryCompletion.Content,
                defaultAssetId,
                defaultBeats,
                out RawSingleSlotSuggestion? retryParsed,
                out string retryError) &&
            retryParsed is not null)
        {
            return (retryParsed, null);
        }

        string retryTruncationNote = retryCompletion.WasTruncatedByLength
            ? " [LM Studio truncated output: finish_reason=length]"
            : string.Empty;

        return (null, $"Initial: {detailedFirstError}; Retry: {retryError}{retryTruncationNote}");
    }

    private async Task HandleSlotLlmFailureAsync(
        LocalAiUserSettings aiSettings,
        string activeModelId,
        IReadOnlyList<LoadedWorkspaceAsset> candidateAssets,
        int slotIndex,
        string failureReason,
        HashSet<string> excludedAssetPaths,
        LlmFaultTracker llmState,
        List<AssemblyDefectRecord> defects,
        List<string> warnings,
        IProgress<ReelOperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        llmState.RecordFailure();

        string candidateNames = string.Join(", ", candidateAssets.Select(a => a.DisplayName));
        string candidatePaths = string.Join("; ", candidateAssets.Select(a => a.Asset.FilePath));
        bool involvesMustInclude = candidateAssets.Any(a => a.Asset.IsMustInclude);

        var defect = new AssemblyDefectRecord(
            Stage: $"AI Slot #{slotIndex}",
            AssetDisplayName: candidateNames,
            AssetFilePath: candidatePaths,
            IsMustInclude: involvesMustInclude,
            IsLocked: false,
            Reason: failureReason,
            WasAutoSubstituted: true);

        defects.Add(defect);
        string line = defect.ToDiagnosticLine();
        warnings.Add(line);
        progress?.Report(new ReelOperationProgress(50.0, line, IsWarning: true, IsError: true));

        // Exclude optional candidate(s) for this run so the next draw tests fresh scanned clips.
        foreach (LoadedWorkspaceAsset asset in candidateAssets)
        {
            if (!asset.Asset.IsMustInclude)
            {
                excludedAssetPaths.Add(asset.Asset.FilePath);
            }
        }

        // After repeated consecutive LLM failures, probe the active AI endpoint (local LM Studio or remote online endpoint)
        // and abort if the server/model is unreachable or if consecutive failures exceed the safety cap.
        if (llmState.ConsecutiveFailures % ConsecutiveLlmFailureHealthCheckThreshold == 0)
        {
            bool isOnlineEndpoint = aiSettings.ResolveModule2Endpoint().IsOnline;
            string providerName = isOnlineEndpoint ? "Online AI endpoint" : "LM Studio";

            progress?.Report(new ReelOperationProgress(
                52.0,
                $"Repeated LLM failures ({llmState.ConsecutiveFailures}x). Checking {providerName} health...",
                IsWarning: true));

            bool isHealthy;
            bool modelStillAvailable;
            string healthMessage;

            if (isOnlineEndpoint)
            {
                RemoteEndpointCheckResult remoteHealth = await _aiClient.QueryRemoteModelsAsync(
                    aiSettings.BaseUrl,
                    aiSettings.ApiBearerToken,
                    cancellationToken);
                isHealthy = remoteHealth.IsSuccess;
                modelStillAvailable = remoteHealth.IsSuccess &&
                                      (remoteHealth.CatalogModels.Count == 0 ||
                                       remoteHealth.CatalogModels.Any(m => string.Equals(m.Id, activeModelId, StringComparison.OrdinalIgnoreCase)));
                healthMessage = remoteHealth.Message;
            }
            else
            {
                LocalAiConnectionResult health = await _aiClient.TestConnectionAndListModelsAsync(aiSettings, cancellationToken);
                isHealthy = health.IsSuccess;
                modelStillAvailable = health.IsSuccess &&
                                      health.Models.Any(m => string.Equals(m, activeModelId, StringComparison.OrdinalIgnoreCase));
                healthMessage = health.Message;
            }

            if (!isHealthy || !modelStillAvailable)
            {
                string statusNote = !isHealthy
                    ? $"{providerName} health check FAILED: {healthMessage}"
                    : $"{providerName} is reachable, but active model '{activeModelId}' is no longer available ({healthMessage}).";

                string report = BuildDiagnosticReport(defects, statusNote) ?? statusNote;
                throw new ReelAssemblyFaultException(
                    $"Assembly aborted after {llmState.ConsecutiveFailures} consecutive LLM errors: {statusNote}",
                    report,
                    defects,
                    isLmStudioOffline: true);
            }

            if (llmState.ConsecutiveFailures >= MaxConsecutiveLlmFailuresBeforeAbort)
            {
                string capNote =
                    $"{providerName} is reachable ({healthMessage}), but model '{activeModelId}' returned invalid/truncated JSON " +
                    $"{llmState.ConsecutiveFailures} consecutive times.";
                string report = BuildDiagnosticReport(defects, capNote) ?? capNote;
                throw new ReelAssemblyFaultException(
                    $"Assembly aborted after {llmState.ConsecutiveFailures} consecutive LLM errors.",
                    report,
                    defects,
                    isLmStudioOffline: false);
            }

            warnings.Add($"{providerName} health check passed ({healthMessage}), continuing with alternative scanned clips.");
        }
    }

    private static (TimelineSlot Slot, double ChosenBeats) CreateDeterministicFallbackSlot(
        SlotBlueprint blueprint,
        ReelAssemblyRequest request,
        SourceSliceSelectionPolicy slicePolicy,
        Random rng,
        IReadOnlyList<LoadedWorkspaceAsset> allHealthyAssets,
        IReadOnlyList<TimelineSlot> contextSlots,
        HashSet<string> excludedAssetPaths,
        List<AssemblyDefectRecord> defects,
        List<string> warnings)
    {
        List<LoadedWorkspaceAsset> fallbackPool = allHealthyAssets
            .Where(a => !excludedAssetPaths.Contains(a.Asset.FilePath))
            .ToList();

        if (fallbackPool.Count == 0)
        {
            string report = BuildDiagnosticReport(defects, lmStudioStatusNote: null)
                            ?? "No healthy scanned assets remain available for fallback selection.";
            throw new ReelAssemblyFaultException(
                $"Assembly aborted at slot #{blueprint.SlotIndex}: no healthy scanned workspace clips remain.",
                report,
                defects);
        }

        ShuffleInPlace(fallbackPool, rng);

        LoadedWorkspaceAsset chosen = fallbackPool.FirstOrDefault(
            a => !WouldViolateRepeatGap(contextSlots, blueprint.TimelineStartSeconds, blueprint.TimelineEndSeconds, a.Asset.FilePath, request.MinRepeatGapSeconds))
            ?? fallbackPool[0];

        TimelineSlot slot = CreateValidatedSlot(
            blueprint,
            chosen,
            requestedSourceIn: null,
            requestedSourceOut: null,
            $"Auto-selected healthy scanned clip '{chosen.DisplayName}' after retrying alternative candidates.",
            request.MuteOriginalClipAudio,
            contextSlots,
            slicePolicy,
            rng,
            warnings);

        return (slot, blueprint.DurationBeats);
    }

    private static List<LoadedWorkspaceAsset> BuildShuffledEligiblePool(
        IReadOnlyList<LoadedWorkspaceAsset> allHealthyAssets,
        SlotBlueprint blueprint,
        IReadOnlyList<TimelineSlot> contextSlots,
        double minRepeatGapSeconds,
        HashSet<string> excludedAssetPaths,
        HashSet<string> triedInSlot,
        IReadOnlySet<string>? previouslyUsedAssetPaths,
        string? avoidPathOnRegen,
        Random rng)
    {
        // Primary pool: healthy, not excluded, not already tried in this slot, and compliant with Min Repeat Gap.
        var freshGapCompliant = new List<LoadedWorkspaceAsset>();
        var previouslyUsedGapCompliant = new List<LoadedWorkspaceAsset>();
        var gapRelaxed = new List<LoadedWorkspaceAsset>();

        foreach (LoadedWorkspaceAsset asset in allHealthyAssets)
        {
            string path = asset.Asset.FilePath;
            if (excludedAssetPaths.Contains(path) || triedInSlot.Contains(path))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(avoidPathOnRegen) &&
                string.Equals(path, avoidPathOnRegen, StringComparison.OrdinalIgnoreCase) &&
                allHealthyAssets.Count > 1)
            {
                continue;
            }

            bool violatesGap = WouldViolateRepeatGap(
                contextSlots,
                blueprint.TimelineStartSeconds,
                blueprint.TimelineEndSeconds,
                path,
                minRepeatGapSeconds);

            if (!violatesGap)
            {
                bool usedPreviously = previouslyUsedAssetPaths is not null && previouslyUsedAssetPaths.Contains(path);
                if (usedPreviously)
                {
                    previouslyUsedGapCompliant.Add(asset);
                }
                else
                {
                    freshGapCompliant.Add(asset);
                }
            }
            else
            {
                gapRelaxed.Add(asset);
            }
        }

        ShuffleInPlace(freshGapCompliant, rng);
        ShuffleInPlace(previouslyUsedGapCompliant, rng);
        ShuffleInPlace(gapRelaxed, rng);

        var ordered = new List<LoadedWorkspaceAsset>(freshGapCompliant.Count + previouslyUsedGapCompliant.Count + gapRelaxed.Count);
        ordered.AddRange(freshGapCompliant);
        ordered.AddRange(previouslyUsedGapCompliant);

        // Only fall back to gap-relaxed assets if no gap-compliant assets remain.
        if (ordered.Count == 0)
        {
            ordered.AddRange(gapRelaxed);
        }

        return ordered;
    }

    private static bool WouldViolateRepeatGap(
        IReadOnlyList<TimelineSlot> contextSlots,
        double candidateStart,
        double candidateEnd,
        string candidateAssetPath,
        double minRepeatGapSeconds)
    {
        if (minRepeatGapSeconds <= 0.0 || contextSlots.Count == 0)
        {
            return false;
        }

        foreach (TimelineSlot other in contextSlots)
        {
            if (!string.Equals(other.AssetFilePath, candidateAssetPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Back-to-back or overlapping timeline proximity.
            double separation = other.TimelineEndSeconds <= candidateStart
                ? candidateStart - other.TimelineEndSeconds
                : (candidateEnd <= other.TimelineStartSeconds
                    ? other.TimelineStartSeconds - candidateEnd
                    : 0.0);

            if (separation < minRepeatGapSeconds - 0.05)
            {
                return true;
            }
        }

        return false;
    }

    private static void ShuffleInPlace<T>(List<T> items, Random rng)
    {
        for (int i = items.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    private static string BuildRecentTimelineContext(IReadOnlyList<TimelineSlot> contextSlots)
    {
        if (contextSlots.Count == 0)
        {
            return "Opening shot of the reel.";
        }

        var recent = contextSlots.TakeLast(3)
            .Select(s => $"#{s.SlotIndex} {s.AssetDisplayName} ({s.SourceInSeconds:0.#}s-{s.SourceOutSeconds:0.#}s)");
        return "Previous shots: " + string.Join(" -> ", recent);
    }

    private static TimelineSlot CreateValidatedSlot(
        SlotBlueprint blueprint,
        LoadedWorkspaceAsset asset,
        double? requestedSourceIn,
        double? requestedSourceOut,
        string rationale,
        bool muteOriginalClipAudio,
        IReadOnlyList<TimelineSlot> existingContextSlots,
        SourceSliceSelectionPolicy slicePolicy,
        Random rng,
        List<string> warnings)
    {
        double slotDuration = Math.Max(0.15, blueprint.DurationSeconds);

        if (asset.Asset.Kind == WorkspaceAssetKind.StillImage)
        {
            return new TimelineSlot(
                SlotIndex: blueprint.SlotIndex,
                TimelineStartSeconds: blueprint.TimelineStartSeconds,
                TimelineEndSeconds: blueprint.TimelineEndSeconds,
                AssetFilePath: asset.Asset.FilePath,
                AssetDisplayName: asset.DisplayName,
                AssetKind: WorkspaceAssetKind.StillImage,
                SourceInSeconds: 0.0,
                SourceOutSeconds: Math.Round(slotDuration, 3),
                AiRationale: CleanRationale(rationale),
                IsLocked: false,
                IsOverflow: blueprint.IsOverflow,
                OriginalAudioMuted: muteOriginalClipAudio);
        }

        double clipDuration = Math.Max(0.15, asset.DurationSeconds);
        double effectiveSliceDuration = Math.Min(slotDuration, clipDuration);

        if (slotDuration > clipDuration + 0.15)
        {
            warnings.Add(
                $"Slot #{blueprint.SlotIndex} ({slotDuration:0.##}s) is longer than '{asset.DisplayName}' ({clipDuration:0.##}s); source range clamped to full clip length.");
        }

        (double sourceIn, double sourceOut) = ComputeSafeNonOverlappingVideoRange(
            asset,
            effectiveSliceDuration,
            requestedSourceIn,
            requestedSourceOut,
            existingContextSlots,
            slicePolicy,
            rng);

        return new TimelineSlot(
            SlotIndex: blueprint.SlotIndex,
            TimelineStartSeconds: blueprint.TimelineStartSeconds,
            TimelineEndSeconds: blueprint.TimelineEndSeconds,
            AssetFilePath: asset.Asset.FilePath,
            AssetDisplayName: asset.DisplayName,
            AssetKind: WorkspaceAssetKind.Video,
            SourceInSeconds: sourceIn,
            SourceOutSeconds: sourceOut,
            AiRationale: CleanRationale(rationale),
            IsLocked: false,
            IsOverflow: blueprint.IsOverflow,
            OriginalAudioMuted: muteOriginalClipAudio);
    }

    private static (double SourceIn, double SourceOut) ComputeSafeNonOverlappingVideoRange(
        LoadedWorkspaceAsset asset,
        double desiredDuration,
        double? requestedIn,
        double? requestedOut,
        IReadOnlyList<TimelineSlot> existingSlots,
        SourceSliceSelectionPolicy slicePolicy,
        Random rng)
    {
        double clipDuration = Math.Max(0.15, asset.DurationSeconds);
        double duration = Math.Clamp(desiredDuration, 0.1, clipDuration);
        double maxStart = Math.Max(0.0, clipDuration - duration);

        double chosenIn = 0.0;
        bool hasValidRequested = requestedIn.HasValue &&
                                 double.IsFinite(requestedIn.Value) &&
                                 requestedIn.Value >= 0.0 &&
                                 requestedIn.Value <= maxStart + 0.2;

        if (hasValidRequested)
        {
            chosenIn = Math.Clamp(requestedIn!.Value, 0.0, maxStart);
        }
        else
        {
            chosenIn = PickVariedStartFromPolicy(asset, duration, maxStart, slicePolicy, rng);
        }

        // If this same video clip was already used elsewhere, try shifting to a non-overlapping segment if space permits.
        var usedRanges = existingSlots
            .Where(s => string.Equals(s.AssetFilePath, asset.Asset.FilePath, StringComparison.OrdinalIgnoreCase))
            .Select(s => (s.SourceInSeconds, s.SourceOutSeconds))
            .ToList();

        if (usedRanges.Count > 0 && OverlapsAny(chosenIn, chosenIn + duration, usedRanges) && maxStart >= duration * 0.8)
        {
            var candidates = new List<double>();
            if (asset.Sidecar is { Frames.Count: > 0 })
            {
                foreach (FrameAnalysisEntry frame in asset.Sidecar.Frames.OrderByDescending(f => f.SharpnessScore))
                {
                    candidates.Add(Math.Clamp(frame.TimestampSeconds - (duration * 0.5), 0.0, maxStart));
                }
            }

            for (double t = 0.0; t <= maxStart; t += Math.Max(0.5, duration * 0.5))
            {
                candidates.Add(t);
            }

            if (slicePolicy != SourceSliceSelectionPolicy.SharpestOnly)
            {
                ShuffleInPlace(candidates, rng);
            }

            foreach (double candidateStart in candidates)
            {
                if (!OverlapsAny(candidateStart, candidateStart + duration, usedRanges))
                {
                    chosenIn = candidateStart;
                    break;
                }
            }
        }

        double finalIn = Math.Round(Math.Clamp(chosenIn, 0.0, maxStart), 3);
        double finalOut = Math.Round(Math.Clamp(finalIn + duration, finalIn + 0.05, clipDuration), 3);

        if (hasValidRequested &&
            requestedOut.HasValue &&
            double.IsFinite(requestedOut.Value) &&
            requestedOut.Value > finalIn + 0.15 &&
            requestedOut.Value <= clipDuration &&
            Math.Abs((requestedOut.Value - finalIn) - duration) < 0.25)
        {
            finalOut = Math.Round(requestedOut.Value, 3);
        }

        return (finalIn, finalOut);
    }

    private static double PickVariedStartFromPolicy(
        LoadedWorkspaceAsset asset,
        double duration,
        double maxStart,
        SourceSliceSelectionPolicy slicePolicy,
        Random rng)
    {
        if (maxStart <= 0.05)
        {
            return 0.0;
        }

        if (slicePolicy == SourceSliceSelectionPolicy.FullRandom)
        {
            return rng.NextDouble() * maxStart;
        }

        IReadOnlyList<FrameAnalysisEntry>? frames = asset.Sidecar?.Frames;
        if (frames is null || frames.Count == 0)
        {
            return slicePolicy == SourceSliceSelectionPolicy.SharpestOnly ? 0.0 : rng.NextDouble() * maxStart;
        }

        if (slicePolicy == SourceSliceSelectionPolicy.SharpestOnly)
        {
            FrameAnalysisEntry sharpest = frames.OrderByDescending(f => f.SharpnessScore).First();
            return Math.Clamp(sharpest.TimestampSeconds - (duration * 0.5), 0.0, maxStart);
        }

        if (slicePolicy == SourceSliceSelectionPolicy.TopThreeSharp)
        {
            List<FrameAnalysisEntry> topThree = frames
                .OrderByDescending(f => f.SharpnessScore)
                .Take(3)
                .ToList();
            FrameAnalysisEntry pick = topThree[rng.Next(topThree.Count)];
            return Math.Clamp(pick.TimestampSeconds - (duration * 0.5), 0.0, maxStart);
        }

        // WidePool: choose randomly among frames with sharpness >= 3 (or all frames if none qualify).
        List<FrameAnalysisEntry> usable = frames.Where(f => f.SharpnessScore >= 3).ToList();
        if (usable.Count == 0)
        {
            usable = frames.ToList();
        }

        FrameAnalysisEntry widePick = usable[rng.Next(usable.Count)];
        return Math.Clamp(widePick.TimestampSeconds - (duration * 0.5), 0.0, maxStart);
    }

    private static bool OverlapsAny(double start, double end, List<(double Start, double End)> existing)
    {
        foreach ((double s, double e) in existing)
        {
            if (start < e - 0.1 && end > s + 0.1)
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<int> EnforceStillImagePlacements(
        List<TimelineSlot> slots,
        IReadOnlyList<LoadedWorkspaceAsset> numberedAssets,
        bool muteOriginalClipAudio,
        SourceSliceSelectionPolicy slicePolicy,
        Random rng,
        List<string> warnings)
    {
        var pinnedIndices = new HashSet<int>();
        if (slots.Count == 0)
        {
            return pinnedIndices;
        }

        int nextStartSearch = 0;
        foreach (LoadedWorkspaceAsset still in numberedAssets.Where(
                     a => a.Asset.Kind == WorkspaceAssetKind.StillImage &&
                          a.Asset.StillPlacement == StillImagePlacement.Start))
        {
            int targetIdx = -1;
            for (int i = nextStartSearch; i < slots.Count; i++)
            {
                if (!slots[i].IsLocked && !pinnedIndices.Contains(i))
                {
                    targetIdx = i;
                    break;
                }
            }

            if (targetIdx < 0)
            {
                break;
            }

            if (!string.Equals(slots[targetIdx].AssetFilePath, still.Asset.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                TimelineSlot target = slots[targetIdx];
                var bp = new SlotBlueprint(target.SlotIndex, target.TimelineStartSeconds, target.TimelineEndSeconds, 0, target.IsOverflow);
                slots[targetIdx] = CreateValidatedSlot(
                    bp,
                    still,
                    0.0,
                    bp.DurationSeconds,
                    $"Placed '{still.DisplayName}' at reel start per still-image placement rule.",
                    muteOriginalClipAudio,
                    Array.Empty<TimelineSlot>(),
                    slicePolicy,
                    rng,
                    warnings);
            }

            pinnedIndices.Add(targetIdx);
            nextStartSearch = targetIdx + 1;
        }

        int lastNonOverflow = slots.FindLastIndex(s => !s.IsOverflow);
        int nextEndSearch = lastNonOverflow >= 0 ? lastNonOverflow : slots.Count - 1;
        foreach (LoadedWorkspaceAsset still in numberedAssets.Where(
                     a => a.Asset.Kind == WorkspaceAssetKind.StillImage &&
                          a.Asset.StillPlacement == StillImagePlacement.End))
        {
            int targetIdx = -1;
            for (int i = nextEndSearch; i >= 0; i--)
            {
                if (!slots[i].IsLocked && !pinnedIndices.Contains(i))
                {
                    targetIdx = i;
                    break;
                }
            }

            if (targetIdx < 0)
            {
                break;
            }

            if (!string.Equals(slots[targetIdx].AssetFilePath, still.Asset.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                TimelineSlot target = slots[targetIdx];
                var bp = new SlotBlueprint(target.SlotIndex, target.TimelineStartSeconds, target.TimelineEndSeconds, 0, target.IsOverflow);
                slots[targetIdx] = CreateValidatedSlot(
                    bp,
                    still,
                    0.0,
                    bp.DurationSeconds,
                    $"Placed '{still.DisplayName}' at reel end per still-image placement rule.",
                    muteOriginalClipAudio,
                    Array.Empty<TimelineSlot>(),
                    slicePolicy,
                    rng,
                    warnings);
            }

            pinnedIndices.Add(targetIdx);
            nextEndSearch = targetIdx - 1;
        }

        return pinnedIndices;
    }

    private static void EnforceMustIncludeAssets(
        List<TimelineSlot> slots,
        IReadOnlyList<LoadedWorkspaceAsset> numberedAssets,
        HashSet<int> pinnedPlacementIndices,
        ReelAssemblyRequest request,
        ReelCapacityAnalysis capacity,
        double fps,
        SourceSliceSelectionPolicy slicePolicy,
        Random rng,
        List<string> warnings)
    {
        var mustIncludePaths = new HashSet<string>(
            numberedAssets.Where(a => a.Asset.IsMustInclude).Select(a => a.Asset.FilePath),
            StringComparer.OrdinalIgnoreCase);

        foreach (LoadedWorkspaceAsset required in numberedAssets.Where(a => a.Asset.IsMustInclude))
        {
            bool alreadyPresent = slots.Any(s =>
                string.Equals(s.AssetFilePath, required.Asset.FilePath, StringComparison.OrdinalIgnoreCase));
            if (alreadyPresent)
            {
                continue;
            }

            int replaceableIndex = FindBestReplaceableSlotIndex(slots, mustIncludePaths, pinnedPlacementIndices);
            if (replaceableIndex >= 0)
            {
                TimelineSlot target = slots[replaceableIndex];
                var bp = new SlotBlueprint(target.SlotIndex, target.TimelineStartSeconds, target.TimelineEndSeconds, 0, target.IsOverflow);
                slots[replaceableIndex] = CreateValidatedSlot(
                    bp,
                    required,
                    requestedSourceIn: null,
                    requestedSourceOut: null,
                    $"Inserted required Must-include asset '{required.DisplayName}'.",
                    request.MuteOriginalClipAudio,
                    slots,
                    slicePolicy,
                    rng,
                    warnings);
                continue;
            }

            if (request.AllowMustIncludeOverflow)
            {
                double lastEnd = slots.Count > 0 ? slots[^1].TimelineEndSeconds : 0.0;
                double overflowDuration = required.Asset.Kind == WorkspaceAssetKind.StillImage
                    ? required.Asset.StillDurationSeconds
                    : Math.Min(capacity.DefaultSlotDurationSeconds, Math.Max(0.5, required.DurationSeconds));

                double snappedStart = BeatGridCalculator.SnapToFrameBoundary(lastEnd, fps);
                double snappedEnd = BeatGridCalculator.SnapToFrameBoundary(snappedStart + overflowDuration, fps);
                if (snappedEnd <= snappedStart)
                {
                    snappedEnd = Math.Round(snappedStart + Math.Max(0.5, overflowDuration), 3);
                }

                var overflowBp = new SlotBlueprint(slots.Count + 1, snappedStart, snappedEnd, 0, IsOverflow: true);
                slots.Add(CreateValidatedSlot(
                    overflowBp,
                    required,
                    requestedSourceIn: null,
                    requestedSourceOut: null,
                    $"Appended [Overflow] slot for Must-include asset '{required.DisplayName}' (remove manually if unneeded).",
                    request.MuteOriginalClipAudio,
                    slots,
                    slicePolicy,
                    rng,
                    warnings));
            }
            else
            {
                warnings.Add($"Could not fit Must-include asset '{required.DisplayName}' into available unlocked slots without overflow.");
            }
        }
    }

    private static int FindBestReplaceableSlotIndex(
        List<TimelineSlot> slots,
        HashSet<string> mustIncludePaths,
        HashSet<int> pinnedPlacementIndices)
    {
        for (int i = slots.Count - 1; i >= 0; i--)
        {
            if (slots[i].IsLocked || pinnedPlacementIndices.Contains(i))
            {
                continue;
            }

            if (!mustIncludePaths.Contains(slots[i].AssetFilePath))
            {
                return i;
            }
        }

        for (int i = slots.Count - 1; i >= 0; i--)
        {
            if (slots[i].IsLocked || pinnedPlacementIndices.Contains(i))
            {
                continue;
            }

            int occurrences = slots.Count(s =>
                string.Equals(s.AssetFilePath, slots[i].AssetFilePath, StringComparison.OrdinalIgnoreCase));
            if (occurrences > 1)
            {
                return i;
            }
        }

        return -1;
    }

    private static void EnforceMinimumRepeatGap(
        List<TimelineSlot> slots,
        IReadOnlyList<LoadedWorkspaceAsset> numberedAssets,
        HashSet<int> pinnedPlacementIndices,
        ReelAssemblyRequest request,
        SourceSliceSelectionPolicy slicePolicy,
        Random rng,
        List<string> warnings)
    {
        double minGap = request.MinRepeatGapSeconds;
        if (minGap <= 0.0 || slots.Count <= 1)
        {
            return;
        }

        var mustIncludePaths = new HashSet<string>(
            numberedAssets.Where(a => a.Asset.IsMustInclude).Select(a => a.Asset.FilePath),
            StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < slots.Count; i++)
        {
            TimelineSlot current = slots[i];
            if (current.IsLocked || pinnedPlacementIndices.Contains(i))
            {
                continue;
            }

            if (!ViolatesRepeatGapWithAnchorSlots(slots, i, current.AssetFilePath, minGap, pinnedPlacementIndices))
            {
                continue;
            }

            int currentOccurrences = slots.Count(s =>
                string.Equals(s.AssetFilePath, current.AssetFilePath, StringComparison.OrdinalIgnoreCase));
            if (mustIncludePaths.Contains(current.AssetFilePath) && currentOccurrences <= 1)
            {
                continue;
            }

            LoadedWorkspaceAsset? substitute = FindRepeatGapCompliantSubstitute(
                slots,
                i,
                current.DurationSeconds,
                minGap,
                numberedAssets,
                rng);

            if (substitute is not null)
            {
                var bp = new SlotBlueprint(
                    current.SlotIndex,
                    current.TimelineStartSeconds,
                    current.TimelineEndSeconds,
                    0,
                    current.IsOverflow);

                slots[i] = CreateValidatedSlot(
                    bp,
                    substitute,
                    requestedSourceIn: null,
                    requestedSourceOut: null,
                    $"Substituted '{substitute.DisplayName}' to respect {minGap:0.##}s minimum clip repeat gap.",
                    request.MuteOriginalClipAudio,
                    slots.Where((_, idx) => idx != i).ToList(),
                    slicePolicy,
                    rng,
                    warnings);
            }
            else
            {
                warnings.Add(
                    $"Slot #{current.SlotIndex} ('{current.AssetDisplayName}') could not satisfy the {minGap:0.##}s repeat gap because too few distinct ready clips are available in the workspace.");
            }
        }
    }

    /// <summary>
    /// Returns true when placing <paramref name="candidateAssetPath"/> at <paramref name="candidateIndex"/>
    /// violates the configured <paramref name="minRepeatGapSeconds"/> against any other slot in the timeline.
    /// </summary>
    public static bool ViolatesRepeatGap(
        IReadOnlyList<TimelineSlot> slots,
        int candidateIndex,
        string candidateAssetPath,
        double minRepeatGapSeconds)
    {
        if (minRepeatGapSeconds <= 0.0)
        {
            return false;
        }

        TimelineSlot candidate = slots[candidateIndex];
        for (int j = 0; j < slots.Count; j++)
        {
            if (j == candidateIndex)
            {
                continue;
            }

            if (IsConflictingPair(candidate, candidateIndex, slots[j], j, candidateAssetPath, minRepeatGapSeconds))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ViolatesRepeatGapWithAnchorSlots(
        IReadOnlyList<TimelineSlot> slots,
        int candidateIndex,
        string candidateAssetPath,
        double minRepeatGapSeconds,
        HashSet<int> pinnedPlacementIndices)
    {
        TimelineSlot candidate = slots[candidateIndex];
        for (int j = 0; j < slots.Count; j++)
        {
            if (j == candidateIndex)
            {
                continue;
            }

            bool isAnchor = j < candidateIndex || slots[j].IsLocked || pinnedPlacementIndices.Contains(j);
            if (!isAnchor)
            {
                continue;
            }

            if (IsConflictingPair(candidate, candidateIndex, slots[j], j, candidateAssetPath, minRepeatGapSeconds))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsConflictingPair(
        TimelineSlot candidate,
        int candidateIndex,
        TimelineSlot other,
        int otherIndex,
        string candidateAssetPath,
        double minRepeatGapSeconds)
    {
        if (!string.Equals(other.AssetFilePath, candidateAssetPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (Math.Abs(otherIndex - candidateIndex) == 1)
        {
            return true;
        }

        double separation = otherIndex < candidateIndex
            ? candidate.TimelineStartSeconds - other.TimelineEndSeconds
            : other.TimelineStartSeconds - candidate.TimelineEndSeconds;

        return separation < minRepeatGapSeconds - 0.05;
    }

    private static LoadedWorkspaceAsset? FindRepeatGapCompliantSubstitute(
        IReadOnlyList<TimelineSlot> slots,
        int slotIndex,
        double slotDuration,
        double minGap,
        IReadOnlyList<LoadedWorkspaceAsset> numberedAssets,
        Random rng)
    {
        List<LoadedWorkspaceAsset> compliant = numberedAssets
            .Where(a => !ViolatesRepeatGap(slots, slotIndex, a.Asset.FilePath, minGap))
            .ToList();

        if (compliant.Count == 0)
        {
            return null;
        }

        // Shuffle before grouping by lowest usage count so tie-breaking stays genuinely varied.
        ShuffleInPlace(compliant, rng);

        return compliant
            .OrderBy(a => slots.Count(s => string.Equals(s.AssetFilePath, a.Asset.FilePath, StringComparison.OrdinalIgnoreCase)))
            .ThenByDescending(a => a.Asset.Kind == WorkspaceAssetKind.Video && a.DurationSeconds >= slotDuration)
            .ThenByDescending(a => a.Asset.Kind == WorkspaceAssetKind.Video)
            .FirstOrDefault();
    }

    private static IReadOnlyList<LoadedWorkspaceAsset> DeduplicateReadyAssets(IReadOnlyList<LoadedWorkspaceAsset> assets)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<LoadedWorkspaceAsset>(assets.Count);
        foreach (LoadedWorkspaceAsset item in assets)
        {
            string normalized = Path.GetFullPath(item.Asset.FilePath.Trim());
            if (seen.Add(normalized))
            {
                unique.Add(item with { Asset = item.Asset with { FilePath = normalized } });
            }
        }

        return unique;
    }

    private static string? BuildDiagnosticReport(
        IReadOnlyList<AssemblyDefectRecord> defects,
        string? lmStudioStatusNote)
    {
        if (defects.Count == 0 && string.IsNullOrWhiteSpace(lmStudioStatusNote))
        {
            return null;
        }

        var sb = new StringBuilder();
        sb.AppendLine("=== Rollkomat Module 2 Diagnostic Report ===");
        if (!string.IsNullOrWhiteSpace(lmStudioStatusNote))
        {
            sb.AppendLine(lmStudioStatusNote);
        }

        for (int i = 0; i < defects.Count; i++)
        {
            sb.AppendLine($"{i + 1}. {defects[i].ToDiagnosticLine()}");
        }

        return sb.ToString().TrimEnd();
    }

    private static void ReindexSequential(List<TimelineSlot> slots)
    {
        for (int i = 0; i < slots.Count; i++)
        {
            if (slots[i].SlotIndex != i + 1)
            {
                slots[i] = slots[i] with { SlotIndex = i + 1 };
            }
        }
    }

    private static string CleanRationale(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? "Selected by local AI assembly planner." : raw.Trim();

    private sealed class LlmFaultTracker
    {
        public LlmFaultTracker(AiTelemetryAccumulator telemetry)
        {
            Telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        }

        public AiTelemetryAccumulator Telemetry { get; }

        public int ConsecutiveFailures { get; private set; }

        public void RecordFailure() => ConsecutiveFailures++;

        public void ResetConsecutiveFailures() => ConsecutiveFailures = 0;
    }
}
