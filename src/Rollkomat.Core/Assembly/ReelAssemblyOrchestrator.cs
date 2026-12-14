using System.Globalization;
using System.Text;
using Rollkomat.Core.Ai;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Scanning;
using Rollkomat.Core.Validation;

namespace Rollkomat.Core.Assembly;

/// <summary>
/// Coordinates Module 2 beat-aware reel timeline generation and selective unlocked-slot regeneration:
/// defensive validation -> capacity &amp; overflow check -> LM Studio Model Guard ->
/// token-budgeted catalog build -> local Text LLM call (+ 1 JSON-repair retry) ->
/// deterministic C# locking, bounds clamping, placement pinning, Must-include &amp; repeat-gap enforcement.
/// </summary>
public sealed class ReelAssemblyOrchestrator
{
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
        ValidationResult projectValidation = _projectValidator.ValidateAssemblyRequest(request, requireExistingPaths: true);
        if (!projectValidation.IsValid)
        {
            throw new ArgumentException(string.Join(" ", projectValidation.Errors), nameof(request));
        }

        ValidationResult aiValidation = _aiSettingsValidator.Validate(aiSettings, requireModelId: false, requireModule2ModelId: true);
        if (!aiValidation.IsValid)
        {
            throw new ArgumentException(string.Join(" ", aiValidation.Errors), nameof(aiSettings));
        }

        // Deduplicate normalized asset paths defensively so callers or loaded projects can never trigger dictionary collisions.
        IReadOnlyList<LoadedWorkspaceAsset> deduplicatedAssets = DeduplicateReadyAssets(request.ReadyAssets);
        ReelAssemblyRequest normalizedRequest = request with { ReadyAssets = deduplicatedAssets };

        var warnings = new List<string>();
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
                return new ReelAssemblyResult(normalizedRequest.ExistingSlots, aiSettings.EffectiveModule2ModelId, false, warnings);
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

        // Assign deterministic short IDs (C01..CN, IMG01..IMGN) for the LLM prompt.
        IReadOnlyList<LoadedWorkspaceAsset> numberedAssets = WorkspaceAssetLoader.AssignCatalogIds(deduplicatedAssets);
        var assetById = numberedAssets.ToDictionary(a => a.CatalogId, StringComparer.OrdinalIgnoreCase);
        var assetByPath = numberedAssets.ToDictionary(
            a => Path.GetFullPath(a.Asset.FilePath.Trim()),
            StringComparer.OrdinalIgnoreCase);

        // Enforce LM Studio Model Guard before sending the assembly prompt.
        progress?.Report(new ReelOperationProgress(10.0, $"Model Guard: verifying Module 2 preferred model '{aiSettings.EffectiveModule2ModelId}'..."));
        var guardProgress = new Progress<string>(msg => progress?.Report(new ReelOperationProgress(15.0, msg)));

        ModelGuardResult guardResult = await _aiClient.EnsurePreferredModelLoadedAsync(
            aiSettings,
            aiSettings.EffectiveModule2ModelId,
            guardProgress,
            cancellationToken);

        if (!guardResult.IsReady)
        {
            throw new InvalidOperationException($"Model Guard stopped reel assembly: {guardResult.Message}");
        }

        string activeModelId = guardResult.ActiveModelId;
        progress?.Report(new ReelOperationProgress(30.0, "Building compact asset catalog and beat grid for local LLM..."));

        string compactCatalog = ReelCatalogBuilder.BuildCompactCatalog(numberedAssets);
        IReadOnlyList<SlotBlueprint> fixedBlueprints = Array.Empty<SlotBlueprint>();
        string? lockedSlotsContext = null;
        string slotPlanSummary;

        if (normalizedRequest.RegenerateUnlockedOnly && normalizedRequest.ExistingSlots is not null)
        {
            lockedSlotsContext = BuildLockedSlotsContext(normalizedRequest.ExistingSlots, assetByPath);
            slotPlanSummary = BuildRegenerationSlotSummary(normalizedRequest.ExistingSlots, capacity.BeatDurationSeconds);
        }
        else if (normalizedRequest.CutCadence == CutCadenceMode.AiAdaptive)
        {
            slotPlanSummary = BuildAdaptiveSlotSummary(normalizedRequest, capacity);
        }
        else
        {
            int extraOverflow = normalizedRequest.AllowMustIncludeOverflow ? capacity.EstimatedOverflowSlotCount : 0;
            fixedBlueprints = BeatGridCalculator.BuildFixedCadenceBlueprints(
                normalizedRequest.TargetDurationSeconds,
                capacity.EffectiveBpm,
                normalizedRequest.BeatOffsetSeconds,
                normalizedRequest.CutCadence,
                fps,
                extraOverflowSlots: extraOverflow);
            slotPlanSummary = BuildFixedSlotSummary(fixedBlueprints, capacity.EffectiveBpm);
        }

        string userMessage = MasterSkillPrompts.BuildReelAssemblyUserMessage(
            normalizedRequest,
            capacity.EffectiveBpm,
            slotPlanSummary,
            compactCatalog,
            lockedSlotsContext);

        progress?.Report(new ReelOperationProgress(50.0, $"Requesting beat-aware reel timeline from '{activeModelId}'..."));
        IReadOnlyList<RawAiSlotSuggestion> aiSuggestions = await RequestTimelineWithSingleRetryAsync(
            aiSettings,
            activeModelId,
            userMessage,
            progress,
            cancellationToken);

        progress?.Report(new ReelOperationProgress(82.0, "Validating shot bounds, locks, Must-include assets, and repeat gaps..."));

        IReadOnlyList<TimelineSlot> assembledSlots = normalizedRequest.RegenerateUnlockedOnly && normalizedRequest.ExistingSlots is not null
            ? MergeRegeneratedSlots(
                normalizedRequest,
                capacity,
                normalizedRequest.ExistingSlots,
                aiSuggestions,
                numberedAssets,
                assetById,
                assetByPath,
                fps,
                warnings)
            : BuildFullTimeline(
                normalizedRequest,
                capacity,
                fixedBlueprints,
                aiSuggestions,
                numberedAssets,
                assetById,
                fps,
                warnings);

        progress?.Report(new ReelOperationProgress(100.0, $"Timeline ready: {assembledSlots.Count} slot(s) assembled."));
        return new ReelAssemblyResult(
            Slots: assembledSlots,
            ModelUsed: activeModelId,
            ModelWasSwitched: guardResult.SwitchedModels,
            Warnings: warnings);
    }

    private async Task<IReadOnlyList<RawAiSlotSuggestion>> RequestTimelineWithSingleRetryAsync(
        LocalAiUserSettings aiSettings,
        string activeModelId,
        string userMessage,
        IProgress<ReelOperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        string systemPrompt = aiSettings.EffectiveReelAssemblyPrompt;

        string rawFirst = await _aiClient.CompleteTextRawAsync(
            aiSettings,
            systemPrompt,
            userMessage,
            cancellationToken,
            modelIdOverride: activeModelId);

        if (ReelPlanResponseParser.TryParse(rawFirst, out IReadOnlyList<RawAiSlotSuggestion> firstParsed, out string firstError))
        {
            return firstParsed;
        }

        // One automatic JSON-repair retry for malformed output from local Text LLMs.
        progress?.Report(new ReelOperationProgress(
            65.0,
            $"Local LLM returned malformed JSON ({firstError}); running 1 automatic repair retry...",
            IsWarning: true));

        string repairMessage = MasterSkillPrompts.BuildReelAssemblyJsonRepairMessage(
            userMessage,
            rawFirst,
            firstError);

        string rawRetry = await _aiClient.CompleteTextRawAsync(
            aiSettings,
            systemPrompt,
            repairMessage,
            cancellationToken,
            modelIdOverride: activeModelId);

        if (ReelPlanResponseParser.TryParse(rawRetry, out IReadOnlyList<RawAiSlotSuggestion> retryParsed, out string retryError))
        {
            return retryParsed;
        }

        throw new InvalidOperationException(
            $"Local AI returned invalid reel timeline JSON after 1 retry (initial: {firstError}; retry: {retryError}).");
    }

    private static IReadOnlyList<TimelineSlot> BuildFullTimeline(
        ReelAssemblyRequest request,
        ReelCapacityAnalysis capacity,
        IReadOnlyList<SlotBlueprint> fixedBlueprints,
        IReadOnlyList<RawAiSlotSuggestion> suggestions,
        IReadOnlyList<LoadedWorkspaceAsset> numberedAssets,
        Dictionary<string, LoadedWorkspaceAsset> assetById,
        double fps,
        List<string> warnings)
    {
        IReadOnlyList<SlotBlueprint> blueprints;
        if (request.CutCadence == CutCadenceMode.AiAdaptive)
        {
            double[] requestedBeats = suggestions.Select(s => s.DurationBeats).ToArray();
            var adaptive = BeatGridCalculator.BuildAdaptiveBlueprints(
                requestedBeats,
                request.TargetDurationSeconds,
                capacity.EffectiveBpm,
                fps,
                allowOverflow: request.AllowMustIncludeOverflow).ToList();

            // If AI stopped noticeably short of target duration, pad with additional musical slots up to target duration.
            double lastEnd = adaptive.Count > 0 ? adaptive[^1].TimelineEndSeconds : 0.0;
            while (lastEnd < request.TargetDurationSeconds - 0.5)
            {
                double remaining = request.TargetDurationSeconds - lastEnd;
                double chunk = Math.Min(remaining, capacity.DefaultSlotDurationSeconds);
                double end = BeatGridCalculator.SnapToFrameBoundary(lastEnd + chunk, fps);
                if (end - lastEnd < 0.25)
                {
                    break;
                }

                adaptive.Add(new SlotBlueprint(
                    SlotIndex: adaptive.Count + 1,
                    TimelineStartSeconds: lastEnd,
                    TimelineEndSeconds: end,
                    DurationBeats: Math.Round((end - lastEnd) / capacity.BeatDurationSeconds, 2),
                    IsOverflow: false));
                lastEnd = end;
            }

            // If AI returned fewer slots than Must-include assets even though all fit inside TargetDurationSeconds,
            // deterministically split the longest slot(s) on frame boundaries so no Must-include asset is dropped.
            EnsureEnoughAdaptiveSlotsForMustInclude(adaptive, capacity.MustIncludeCount, capacity.BeatDurationSeconds, fps);
            blueprints = adaptive;
        }
        else
        {
            blueprints = fixedBlueprints;
        }

        var workingSlots = new List<TimelineSlot>(blueprints.Count);
        var suggestionByIndex = BuildSuggestionLookup(suggestions);
        int fallbackRoundRobin = 0;

        for (int i = 0; i < blueprints.Count; i++)
        {
            SlotBlueprint bp = blueprints[i];
            RawAiSlotSuggestion? suggestion = FindSuggestionForBlueprint(suggestionByIndex, suggestions, bp.SlotIndex, i);

            LoadedWorkspaceAsset? chosen = null;
            if (suggestion is not null && assetById.TryGetValue(suggestion.AssetId, out LoadedWorkspaceAsset? matched))
            {
                chosen = matched;
            }

            if (chosen is null)
            {
                chosen = numberedAssets[fallbackRoundRobin % numberedAssets.Count];
                fallbackRoundRobin++;
            }

            TimelineSlot slot = CreateValidatedSlot(
                bp,
                chosen,
                suggestion?.SourceInSeconds,
                suggestion?.SourceOutSeconds,
                suggestion?.Rationale ?? "Selected automatically to match the beat grid.",
                request.MuteOriginalClipAudio,
                workingSlots,
                warnings);

            workingSlots.Add(slot);
        }

        HashSet<int> pinnedIndices = EnforceStillImagePlacements(workingSlots, numberedAssets, request.MuteOriginalClipAudio, warnings);
        EnforceMustIncludeAssets(workingSlots, numberedAssets, pinnedIndices, request, capacity, fps, warnings);
        EnforceMinimumRepeatGap(workingSlots, numberedAssets, pinnedIndices, request, warnings);
        ReindexSequential(workingSlots);

        return workingSlots;
    }

    private static IReadOnlyList<TimelineSlot> MergeRegeneratedSlots(
        ReelAssemblyRequest request,
        ReelCapacityAnalysis capacity,
        IReadOnlyList<TimelineSlot> existingSlots,
        IReadOnlyList<RawAiSlotSuggestion> suggestions,
        IReadOnlyList<LoadedWorkspaceAsset> numberedAssets,
        Dictionary<string, LoadedWorkspaceAsset> assetById,
        Dictionary<string, LoadedWorkspaceAsset> assetByPath,
        double fps,
        List<string> warnings)
    {
        var merged = new List<TimelineSlot>(existingSlots.Count);
        var suggestionByIndex = BuildSuggestionLookup(suggestions);
        IReadOnlyList<TimelineSlot> allLockedSlots = existingSlots.Where(s => s.IsLocked).ToArray();

        int unlockedCounter = 0;
        for (int i = 0; i < existingSlots.Count; i++)
        {
            TimelineSlot existing = existingSlots[i];
            if (existing.IsLocked)
            {
                // HARD INVARIANT: locked slots are preserved verbatim without any AI mutation.
                merged.Add(existing with { SlotIndex = i + 1 });
                continue;
            }

            RawAiSlotSuggestion? suggestion = null;
            if (suggestionByIndex.TryGetValue(existing.SlotIndex, out RawAiSlotSuggestion? bySlot))
            {
                suggestion = bySlot;
            }
            else if (unlockedCounter < suggestions.Count)
            {
                suggestion = suggestions[unlockedCounter];
            }

            unlockedCounter++;

            LoadedWorkspaceAsset chosen;
            if (suggestion is not null && assetById.TryGetValue(suggestion.AssetId, out LoadedWorkspaceAsset? matched))
            {
                chosen = matched;
            }
            else if (assetByPath.TryGetValue(Path.GetFullPath(existing.AssetFilePath.Trim()), out LoadedWorkspaceAsset? sameAsset))
            {
                chosen = PickAlternativeAsset(numberedAssets, sameAsset.Asset.FilePath) ?? sameAsset;
            }
            else
            {
                chosen = numberedAssets[i % numberedAssets.Count];
            }

            var bp = new SlotBlueprint(
                SlotIndex: i + 1,
                TimelineStartSeconds: existing.TimelineStartSeconds,
                TimelineEndSeconds: existing.TimelineEndSeconds,
                DurationBeats: 0,
                IsOverflow: existing.IsOverflow);

            // Include both already-merged slots AND later locked slots so source-slice selection avoids
            // duplicating the exact source range of a downstream locked slot.
            var contextSlots = new List<TimelineSlot>(merged.Count + allLockedSlots.Count);
            contextSlots.AddRange(merged);
            foreach (TimelineSlot locked in allLockedSlots)
            {
                if (locked.SlotIndex > existing.SlotIndex)
                {
                    contextSlots.Add(locked);
                }
            }

            TimelineSlot updatedSlot = CreateValidatedSlot(
                bp,
                chosen,
                suggestion?.SourceInSeconds,
                suggestion?.SourceOutSeconds,
                suggestion?.Rationale ?? "Regenerated shot for unlocked timeline slot.",
                request.MuteOriginalClipAudio,
                contextSlots,
                warnings);

            merged.Add(updatedSlot);
        }

        // Enforce Must-include and repeat gap strictly on unlocked slots without ever touching locked slots.
        var emptyPinned = new HashSet<int>();
        ReelAssemblyRequest noOverflowRegenRequest = request with { AllowMustIncludeOverflow = false };
        EnforceMustIncludeAssets(merged, numberedAssets, emptyPinned, noOverflowRegenRequest, capacity, fps, warnings);
        EnforceMinimumRepeatGap(merged, numberedAssets, emptyPinned, noOverflowRegenRequest, warnings);
        ReindexSequential(merged);
        return merged;
    }

    private static void EnsureEnoughAdaptiveSlotsForMustInclude(
        List<SlotBlueprint> adaptive,
        int mustIncludeCount,
        double beatDuration,
        double fps)
    {
        if (mustIncludeCount <= 0 || adaptive.Count >= mustIncludeCount)
        {
            return;
        }

        const double minSplitHalfSeconds = 0.5;
        while (adaptive.Count < mustIncludeCount)
        {
            int longestIdx = -1;
            double longestDur = 0.0;
            for (int i = 0; i < adaptive.Count; i++)
            {
                if (!adaptive[i].IsOverflow && adaptive[i].DurationSeconds > longestDur)
                {
                    longestDur = adaptive[i].DurationSeconds;
                    longestIdx = i;
                }
            }

            if (longestIdx < 0 || longestDur < minSplitHalfSeconds * 2.0)
            {
                break;
            }

            SlotBlueprint target = adaptive[longestIdx];
            double rawMid = target.TimelineStartSeconds + (target.DurationSeconds * 0.5);
            double mid = BeatGridCalculator.SnapToFrameBoundary(rawMid, fps);
            if (mid - target.TimelineStartSeconds < 0.25 || target.TimelineEndSeconds - mid < 0.25)
            {
                break;
            }

            var firstHalf = new SlotBlueprint(
                target.SlotIndex,
                target.TimelineStartSeconds,
                mid,
                Math.Round((mid - target.TimelineStartSeconds) / Math.Max(0.1, beatDuration), 2),
                target.IsOverflow);

            var secondHalf = new SlotBlueprint(
                target.SlotIndex + 1,
                mid,
                target.TimelineEndSeconds,
                Math.Round((target.TimelineEndSeconds - mid) / Math.Max(0.1, beatDuration), 2),
                target.IsOverflow);

            adaptive[longestIdx] = firstHalf;
            adaptive.Insert(longestIdx + 1, secondHalf);
        }

        for (int i = 0; i < adaptive.Count; i++)
        {
            adaptive[i] = adaptive[i] with { SlotIndex = i + 1 };
        }
    }

    private static TimelineSlot CreateValidatedSlot(
        SlotBlueprint blueprint,
        LoadedWorkspaceAsset asset,
        double? requestedSourceIn,
        double? requestedSourceOut,
        string rationale,
        bool muteOriginalClipAudio,
        IReadOnlyList<TimelineSlot> existingContextSlots,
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
            existingContextSlots);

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
        IReadOnlyList<TimelineSlot> existingSlots)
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
        else if (asset.Sidecar is { Frames.Count: > 0 })
        {
            // Center around the sharpest analyzed frame when the LLM provided an out-of-range timestamp.
            FrameAnalysisEntry sharpest = asset.Sidecar.Frames
                .OrderByDescending(f => f.SharpnessScore)
                .First();
            chosenIn = Math.Clamp(sharpest.TimestampSeconds - (duration * 0.5), 0.0, maxStart);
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
        List<string> warnings)
    {
        var pinnedIndices = new HashSet<int>();
        if (slots.Count == 0)
        {
            return pinnedIndices;
        }

        // Advance consecutive Start slots so multiple Start stills do not overwrite each other.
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
                    warnings);
            }

            pinnedIndices.Add(targetIdx);
            nextStartSearch = targetIdx + 1;
        }

        // Advance consecutive End slots backward from the last non-overflow slot.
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
        // Prefer replacing an unlocked, non-placement-pinned slot holding an optional (non-Must-include) asset.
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

        // Next prefer replacing a duplicate occurrence of an already-included Must-include asset (respecting placement pins).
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

            // Evaluate conflicts against earlier slots (j < i) AND immutable later slots (locked or placement-pinned)
            // so later unlocked duplicates get replaced while earlier/Start shots stay intact.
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
                numberedAssets);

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
                    warnings);
            }
            else
            {
                warnings.Add(
                    $"Slot #{current.SlotIndex} ('{current.AssetDisplayName}') could not satisfy the {minGap:0.##}s repeat gap because too few distinct ready clips are available in the workspace.");
            }
        }
    }

    internal static bool ViolatesRepeatGap(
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

        // Never back-to-back when MinRepeatGapSeconds > 0.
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
        IReadOnlyList<LoadedWorkspaceAsset> numberedAssets)
    {
        return numberedAssets
            .Where(a => !ViolatesRepeatGap(slots, slotIndex, a.Asset.FilePath, minGap))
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

    private static LoadedWorkspaceAsset? PickAlternativeAsset(
        IReadOnlyList<LoadedWorkspaceAsset> numberedAssets,
        string avoidFilePath) =>
        numberedAssets.FirstOrDefault(a =>
            !string.Equals(a.Asset.FilePath, avoidFilePath, StringComparison.OrdinalIgnoreCase));

    private static Dictionary<int, RawAiSlotSuggestion> BuildSuggestionLookup(IReadOnlyList<RawAiSlotSuggestion> suggestions)
    {
        var map = new Dictionary<int, RawAiSlotSuggestion>();
        foreach (RawAiSlotSuggestion item in suggestions)
        {
            map.TryAdd(item.SlotIndex, item);
        }

        return map;
    }

    private static RawAiSlotSuggestion? FindSuggestionForBlueprint(
        Dictionary<int, RawAiSlotSuggestion> map,
        IReadOnlyList<RawAiSlotSuggestion> list,
        int slotIndex,
        int zeroBasedPos)
    {
        if (map.TryGetValue(slotIndex, out RawAiSlotSuggestion? byIndex))
        {
            return byIndex;
        }

        return zeroBasedPos < list.Count ? list[zeroBasedPos] : null;
    }

    private static string BuildFixedSlotSummary(IReadOnlyList<SlotBlueprint> blueprints, double effectiveBpm)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "Generate EXACTLY {0} slot(s) matching this fixed beat grid ({1:0.##} BPM):",
            blueprints.Count,
            effectiveBpm));

        foreach (SlotBlueprint bp in blueprints)
        {
            string tag = bp.IsOverflow ? " [OVERFLOW]" : string.Empty;
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "- slot_index={0}: timeline {1:0.###}s -> {2:0.###}s (duration={3:0.###}s, ~{4:0.##} beats){5}",
                bp.SlotIndex,
                bp.TimelineStartSeconds,
                bp.TimelineEndSeconds,
                bp.DurationSeconds,
                bp.DurationBeats,
                tag));
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildAdaptiveSlotSummary(ReelAssemblyRequest request, ReelCapacityAnalysis capacity)
    {
        double avgShot = Math.Max(1.0, capacity.DefaultSlotDurationSeconds);
        int roughCount = Math.Max(capacity.MustIncludeCount, Math.Max(1, (int)Math.Round(request.TargetDurationSeconds / avgShot)));
        string mustNote = capacity.MustIncludeCount > 0
            ? $" Include at least {capacity.MustIncludeCount} slot(s) so EVERY MUST_INCLUDE asset appears."
            : string.Empty;
        string overflowNote = request.AllowMustIncludeOverflow
            ? " If there are more MUST_INCLUDE assets than fit in target duration, include every MUST_INCLUDE asset by appending overflow slots."
            : string.Empty;

        return string.Format(
            CultureInfo.InvariantCulture,
            "AI Adaptive Mode: assemble a musical sequence covering approximately {0:0.##}s total (~{1} shots, typically 3-4s each unless the prompt asks for faster/slower pacing). For each slot set \"duration_beats\" to an integer musical multiple between 1 and 16 beats (1 beat = {2:0.###}s) that fits within the chosen clip's duration.{3}{4}",
            request.TargetDurationSeconds,
            roughCount,
            capacity.BeatDurationSeconds,
            mustNote,
            overflowNote);
    }

    private static string BuildRegenerationSlotSummary(IReadOnlyList<TimelineSlot> existingSlots, double beatDuration)
    {
        var sb = new StringBuilder();
        var unlocked = existingSlots.Where(s => !s.IsLocked).ToList();
        sb.AppendLine($"SELECTIVE REGENERATION: Fill ONLY these {unlocked.Count} unlocked slot_index entries (do NOT modify locked slots):");

        foreach (TimelineSlot slot in unlocked)
        {
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "- slot_index={0}: timeline {1:0.###}s -> {2:0.###}s (duration={3:0.###}s, ~{4:0.##} beats)",
                slot.SlotIndex,
                slot.TimelineStartSeconds,
                slot.TimelineEndSeconds,
                slot.DurationSeconds,
                slot.DurationSeconds / Math.Max(0.1, beatDuration)));
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildLockedSlotsContext(
        IReadOnlyList<TimelineSlot> existingSlots,
        Dictionary<string, LoadedWorkspaceAsset> assetByPath)
    {
        var sb = new StringBuilder();
        foreach (TimelineSlot slot in existingSlots.Where(s => s.IsLocked))
        {
            string normalizedKey = Path.GetFullPath(slot.AssetFilePath.Trim());
            string id = assetByPath.TryGetValue(normalizedKey, out LoadedWorkspaceAsset? found)
                ? found.CatalogId
                : slot.AssetDisplayName;

            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "- LOCKED slot_index={0}: {1:0.###}s -> {2:0.###}s | asset_id={3} ({4}) | source {5:0.###}s..{6:0.###}s",
                slot.SlotIndex,
                slot.TimelineStartSeconds,
                slot.TimelineEndSeconds,
                id,
                slot.AssetDisplayName,
                slot.SourceInSeconds,
                slot.SourceOutSeconds));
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
}
