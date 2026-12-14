using Rollkomat.Core.Domain.Assembly;

namespace Rollkomat.Core.Assembly;

/// <summary>
/// Blueprint for a single frame-snapped beat-grid slot before asset assignment.
/// </summary>
public sealed record SlotBlueprint(
    int SlotIndex,
    double TimelineStartSeconds,
    double TimelineEndSeconds,
    double DurationBeats,
    bool IsOverflow)
{
    public double DurationSeconds => Math.Max(0.0, Math.Round(TimelineEndSeconds - TimelineStartSeconds, 3));
}

/// <summary>
/// Pure deterministic calculator for beat-aligned timelines, frame-accurate VEGAS Pro 19 snapping,
/// Must-include overflow detection, and contiguous timeline re-indexing after manual slot deletion.
/// </summary>
public static class BeatGridCalculator
{
    public const double DefaultFallbackBpm = 120.0;
    public const double TypicalTargetShotSeconds = 3.5;

    /// <summary>
    /// Snaps a timestamp in seconds to the nearest exact frame boundary for the selected FPS.
    /// </summary>
    public static double SnapToFrameBoundary(double seconds, double fps)
    {
        double safeSeconds = double.IsFinite(seconds) && seconds > 0.0 ? seconds : 0.0;
        double safeFps = double.IsFinite(fps) && fps > 0.1 && fps <= 240.0 ? fps : 30.0;
        long frameIndex = (long)Math.Round(safeSeconds * safeFps, MidpointRounding.AwayFromZero);
        return Math.Round(frameIndex / safeFps, 3);
    }

    /// <summary>
    /// Resolves the active BPM (user manual override, detected BPM, or clean 120 BPM fallback).
    /// </summary>
    public static double ResolveEffectiveBpm(double? effectiveBpm) =>
        effectiveBpm.HasValue && double.IsFinite(effectiveBpm.Value) && effectiveBpm.Value is >= 30.0 and <= 300.0
            ? effectiveBpm.Value
            : DefaultFallbackBpm;

    /// <summary>
    /// Analyzes timeline slot capacity, Must-include overflow count, and potential short-clip cadence conflicts
    /// prior to invoking the local LLM.
    /// </summary>
    public static ReelCapacityAnalysis AnalyzeCapacity(ReelAssemblyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        double bpm = ResolveEffectiveBpm(request.EffectiveBpm);
        double beatDuration = 60.0 / bpm;
        double fps = ReelFormatCatalog.ToFramesPerSecond(request.FrameRate);

        int mustIncludeCount = request.ReadyAssets.Count(a => a.Asset.IsMustInclude);

        int normalSlotCount;
        double defaultSlotDuration;

        if (request.CutCadence == CutCadenceMode.AiAdaptive)
        {
            // Target ~3-4s average shots in AI Mode unless forced faster by Must-include density,
            // while using minimum readable shot length (max(0.75s, 1 beat)) to measure true overflow.
            double idealBeats = SnapToNearestMusicalBeats(TypicalTargetShotSeconds / beatDuration);
            defaultSlotDuration = Math.Round(idealBeats * beatDuration, 3);

            double minReadableSlotSeconds = Math.Max(0.75, beatDuration);
            normalSlotCount = Math.Max(1, (int)Math.Floor(request.TargetDurationSeconds / minReadableSlotSeconds));
        }
        else
        {
            IReadOnlyList<SlotBlueprint> fixedSlots = BuildFixedCadenceBlueprints(
                request.TargetDurationSeconds,
                bpm,
                request.BeatOffsetSeconds,
                request.CutCadence,
                fps,
                extraOverflowSlots: 0);

            normalSlotCount = Math.Max(1, fixedSlots.Count);
            defaultSlotDuration = Math.Round((int)request.CutCadence * beatDuration, 3);
        }

        bool hasOverflow = mustIncludeCount > normalSlotCount;
        int overflowSlots = hasOverflow ? mustIncludeCount - normalSlotCount : 0;

        // Detect whether fixed high cadences (for example, 32-128 beats) exceed every video clip's duration.
        bool hasShortClipConflict = false;
        string? advisory = null;

        if (request.CutCadence != CutCadenceMode.AiAdaptive)
        {
            bool hasStillImages = request.ReadyAssets.Any(a => a.Asset.Kind == WorkspaceAssetKind.StillImage);
            double longestVideo = request.ReadyAssets
                .Where(a => a.Asset.Kind == WorkspaceAssetKind.Video)
                .Select(a => a.DurationSeconds)
                .DefaultIfEmpty(0.0)
                .Max();

            if (!hasStillImages && longestVideo > 0.0 && defaultSlotDuration > longestVideo + 0.15)
            {
                hasShortClipConflict = true;
                advisory =
                    $"Fixed cadence {ReelFormatCatalog.GetCadenceDisplayName(request.CutCadence)} at {bpm:0.#} BPM requires {defaultSlotDuration:0.##}s per shot, " +
                    $"which exceeds the longest ready video clip ({longestVideo:0.##}s). Consider switching to 'AI Mode' or a shorter beat cadence.";
            }
        }

        if (hasOverflow)
        {
            string overflowMsg =
                $"You marked {mustIncludeCount} Must-include asset(s), but only {normalSlotCount} slot(s) fit inside {request.TargetDurationSeconds:0.##}s " +
                $"({ReelFormatCatalog.GetCadenceDisplayName(request.CutCadence)} at {bpm:0.#} BPM). Proceeding will append {overflowSlots} [Overflow] slot(s) for manual removal.";
            advisory = string.IsNullOrWhiteSpace(advisory) ? overflowMsg : $"{overflowMsg} {advisory}";
        }

        return new ReelCapacityAnalysis(
            EffectiveBpm: bpm,
            BeatDurationSeconds: Math.Round(beatDuration, 4),
            DefaultSlotDurationSeconds: defaultSlotDuration,
            NormalSlotCount: normalSlotCount,
            MustIncludeCount: mustIncludeCount,
            HasMustIncludeOverflow: hasOverflow,
            EstimatedOverflowSlotCount: overflowSlots,
            HasShortClipConflictForFixedCadence: hasShortClipConflict,
            AdvisoryMessage: advisory);
    }

    /// <summary>
    /// Builds deterministic frame-snapped slot boundaries for a fixed beat cadence (1..128 beats),
    /// optionally appending explicit overflow slots beyond target duration.
    /// </summary>
    public static IReadOnlyList<SlotBlueprint> BuildFixedCadenceBlueprints(
        double targetDurationSeconds,
        double effectiveBpm,
        double beatOffsetSeconds,
        CutCadenceMode cadence,
        double fps,
        int extraOverflowSlots = 0)
    {
        double safeTarget = Math.Max(0.5, targetDurationSeconds);
        double beatDuration = 60.0 / ResolveEffectiveBpm(effectiveBpm);
        int beatsPerSlot = cadence == CutCadenceMode.AiAdaptive ? 4 : Math.Max(1, (int)cadence);
        double slotDuration = beatsPerSlot * beatDuration;

        var blueprints = new List<SlotBlueprint>();
        double cursor = 0.0;
        double phase = double.IsFinite(beatOffsetSeconds) && beatOffsetSeconds > 0.0
            ? beatOffsetSeconds % slotDuration
            : 0.0;

        int index = 1;
        while (cursor < safeTarget - 0.05)
        {
            double rawEnd;
            if (index == 1 && phase >= 0.25 && phase < slotDuration - 0.1)
            {
                // Align the first cut onto the user's beat phase offset when meaningfully offset from 0s.
                rawEnd = Math.Min(safeTarget, phase);
            }
            else
            {
                rawEnd = Math.Min(safeTarget, cursor + slotDuration);
            }

            double snappedStart = SnapToFrameBoundary(cursor, fps);
            double snappedEnd = SnapToFrameBoundary(rawEnd, fps);

            if (snappedEnd - snappedStart < 0.15)
            {
                // Absorb tiny trailing slivers into the previous slot to avoid 1-frame flash cuts.
                if (blueprints.Count > 0)
                {
                    SlotBlueprint prev = blueprints[^1];
                    blueprints[^1] = prev with { TimelineEndSeconds = SnapToFrameBoundary(safeTarget, fps) };
                }
                else
                {
                    blueprints.Add(new SlotBlueprint(
                        SlotIndex: 1,
                        TimelineStartSeconds: 0.0,
                        TimelineEndSeconds: Math.Max(0.25, SnapToFrameBoundary(safeTarget, fps)),
                        DurationBeats: Math.Round(safeTarget / beatDuration, 2),
                        IsOverflow: false));
                }

                break;
            }

            double actualBeats = Math.Round((snappedEnd - snappedStart) / beatDuration, 2);
            blueprints.Add(new SlotBlueprint(index++, snappedStart, snappedEnd, actualBeats, IsOverflow: false));
            cursor = snappedEnd;
        }

        if (blueprints.Count == 0)
        {
            double end = Math.Max(0.25, SnapToFrameBoundary(safeTarget, fps));
            blueprints.Add(new SlotBlueprint(1, 0.0, end, Math.Round(end / beatDuration, 2), IsOverflow: false));
            cursor = end;
        }

        // Append extra overflow slots when the user explicitly approved generating overflow Must-include slots.
        for (int extra = 0; extra < extraOverflowSlots; extra++)
        {
            double start = SnapToFrameBoundary(cursor, fps);
            double end = SnapToFrameBoundary(start + slotDuration, fps);
            if (end <= start)
            {
                end = Math.Round(start + 1.0, 3);
            }

            blueprints.Add(new SlotBlueprint(index++, start, end, beatsPerSlot, IsOverflow: true));
            cursor = end;
        }

        return blueprints;
    }

    /// <summary>
    /// Converts a sequence of AI-chosen beat durations (in AI Mode) into a frame-snapped contiguous blueprint
    /// respecting target duration and marking slots beyond target duration as overflow.
    /// </summary>
    public static IReadOnlyList<SlotBlueprint> BuildAdaptiveBlueprints(
        IReadOnlyList<double> requestedBeatsPerSlot,
        double targetDurationSeconds,
        double effectiveBpm,
        double fps,
        bool allowOverflow)
    {
        double beatDuration = 60.0 / ResolveEffectiveBpm(effectiveBpm);
        var result = new List<SlotBlueprint>();
        double cursor = 0.0;
        int slotIndex = 1;

        for (int i = 0; i < requestedBeatsPerSlot.Count; i++)
        {
            double beats = requestedBeatsPerSlot[i];
            if (!double.IsFinite(beats) || beats <= 0.0)
            {
                beats = SnapToNearestMusicalBeats(TypicalTargetShotSeconds / beatDuration);
            }

            // Clamp adaptive beats to musical bounds [1, 16] beats so the LLM never creates 1-frame flashes or 60s static shots.
            double clampedBeats = Math.Clamp(Math.Round(beats, MidpointRounding.AwayFromZero), 1.0, 16.0);
            double duration = clampedBeats * beatDuration;

            bool isOverflow = cursor >= targetDurationSeconds - 0.05;
            if (isOverflow && !allowOverflow)
            {
                break;
            }

            double rawEnd = isOverflow
                ? cursor + duration
                : Math.Min(targetDurationSeconds, cursor + duration);

            double start = SnapToFrameBoundary(cursor, fps);
            double end = SnapToFrameBoundary(rawEnd, fps);

            if (!isOverflow && targetDurationSeconds - end < 0.25 && targetDurationSeconds - end > 0.0)
            {
                end = SnapToFrameBoundary(targetDurationSeconds, fps);
            }

            if (end - start < 0.15)
            {
                continue;
            }

            result.Add(new SlotBlueprint(
                SlotIndex: slotIndex++,
                TimelineStartSeconds: start,
                TimelineEndSeconds: end,
                DurationBeats: Math.Round((end - start) / beatDuration, 2),
                IsOverflow: isOverflow));
            cursor = end;
        }

        return result;
    }

    /// <summary>
    /// Rebuilds contiguous timeline timestamps and 1-based slot indices after a user removes a slot manually.
    /// </summary>
    public static IReadOnlyList<TimelineSlot> RecalculateContiguousTimeline(
        IReadOnlyList<TimelineSlot> slots,
        double fps,
        double targetDurationSeconds)
    {
        var updated = new List<TimelineSlot>(slots.Count);
        double cursor = 0.0;

        for (int i = 0; i < slots.Count; i++)
        {
            TimelineSlot slot = slots[i];
            double duration = Math.Max(0.15, slot.DurationSeconds);
            double start = SnapToFrameBoundary(cursor, fps);
            double end = SnapToFrameBoundary(start + duration, fps);
            if (end <= start)
            {
                end = Math.Round(start + duration, 3);
            }

            bool isOverflow = start >= targetDurationSeconds - 0.05;

            updated.Add(slot with
            {
                SlotIndex = i + 1,
                TimelineStartSeconds = start,
                TimelineEndSeconds = end,
                IsOverflow = isOverflow
            });

            cursor = end;
        }

        return updated;
    }

    internal static double SnapToNearestMusicalBeats(double rawBeats)
    {
        double[] musicalStops = [1, 2, 4, 8, 16];
        double best = musicalStops[0];
        double bestDist = Math.Abs(rawBeats - best);

        foreach (double stop in musicalStops)
        {
            double dist = Math.Abs(rawBeats - stop);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = stop;
            }
        }

        return best;
    }
}
