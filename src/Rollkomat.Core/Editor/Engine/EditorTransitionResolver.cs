using Rollkomat.Core.Domain.Editor;

namespace Rollkomat.Core.Editor.Engine;

/// <summary>
/// Resolved two-clip transition window on a single track (either a beat-preserving abutting cut
/// centered on the cut point or a VEGAS-style physical clip overlap).
/// </summary>
public sealed record ResolvedPairTransition(
    EditorClip OutgoingClip,
    EditorClip IncomingClip,
    EditorTransitionKind Kind,
    double WindowStartSeconds,
    double WindowEndSeconds,
    bool IsPhysicalOverlap,
    double CutAnchorSeconds)
{
    public double DurationSeconds => Math.Max(0.0, WindowEndSeconds - WindowStartSeconds);
}

/// <summary>
/// Active render entry for a single track at a specific timeline timestamp:
/// either a two-clip transition blend or a single clip with an optional standalone edge transition.
/// </summary>
public sealed record ResolvedTrackRenderStep(
    EditorClip? OutgoingClip,
    EditorClip? IncomingClip,
    EditorTransitionKind TransitionKind,
    double TransitionProgress,
    bool IsPairTransition,
    bool IsStandaloneOutgoing,
    bool IsPhysicalOverlap);

/// <summary>
/// Pure, deterministic, WPF-free resolver for Module 3 multi-track transition geometry.
/// Shared by <see cref="SkiaTimelineFrameCompositor"/> (live rendering) and timeline UI controls
/// (transition wedges and <c>X</c> overlap zones) so visual feedback always matches rendered output 1:1.
/// </summary>
public static class EditorTransitionResolver
{
    /// <summary>
    /// Maximum gap between adjacent clips on the same track still treated as an abutting beat cut.
    /// </summary>
    public const double AbutToleranceSeconds = 0.025;

    private const double Epsilon = 0.0005;

    /// <summary>
    /// Resolves all two-clip transition windows (physical overlaps and beat-preserving abutting cuts)
    /// along a single track's clips.
    /// </summary>
    public static IReadOnlyList<ResolvedPairTransition> ResolvePairTransitionsOnTrack(IReadOnlyList<EditorClip> trackClips)
    {
        ArgumentNullException.ThrowIfNull(trackClips);
        if (trackClips.Count < 2)
        {
            return Array.Empty<ResolvedPairTransition>();
        }

        List<EditorClip> sorted = SortTrackClips(trackClips);
        var pairs = new List<ResolvedPairTransition>();
        double previousWindowEnd = 0.0;

        for (int i = 0; i < sorted.Count - 1; i++)
        {
            EditorClip outgoing = sorted[i];
            EditorClip incoming = sorted[i + 1];

            double outEnd = outgoing.TimelineEndSeconds;
            double inStart = incoming.TimelineStartSeconds;

            // Case 1: Physical overlap (VEGAS Pro style: dragging B over A's tail).
            if (inStart < outEnd - 0.001)
            {
                double overlapStart = Math.Max(previousWindowEnd, inStart);
                double overlapEnd = Math.Min(outEnd, incoming.TimelineEndSeconds);
                if (overlapEnd <= overlapStart + 0.001)
                {
                    continue;
                }

                EditorTransitionKind overlapKind = incoming.EffectiveTransitionIn.Kind != EditorTransitionKind.None
                    ? incoming.EffectiveTransitionIn.Kind
                    : EditorTransitionKind.Crossfade;

                pairs.Add(new ResolvedPairTransition(
                    OutgoingClip: outgoing,
                    IncomingClip: incoming,
                    Kind: overlapKind,
                    WindowStartSeconds: overlapStart,
                    WindowEndSeconds: overlapEnd,
                    IsPhysicalOverlap: true,
                    CutAnchorSeconds: overlapStart + ((overlapEnd - overlapStart) * 0.5)));

                previousWindowEnd = overlapEnd;
                continue;
            }

            // Case 2: Beat-preserving abutting cut (|B.Start - A.End| <= AbutToleranceSeconds).
            if (Math.Abs(inStart - outEnd) <= AbutToleranceSeconds)
            {
                EditorClipTransition inTrans = incoming.EffectiveTransitionIn;
                EditorClipTransition outTrans = outgoing.EffectiveTransitionOut;

                EditorTransitionKind kind;
                double requestedDuration;

                // Deterministic precedence when both edges specify transitions: incoming clip wins.
                if (inTrans.Kind != EditorTransitionKind.None && inTrans.DurationSeconds > 0.001)
                {
                    kind = inTrans.Kind;
                    requestedDuration = inTrans.DurationSeconds;
                }
                else if (outTrans.Kind != EditorTransitionKind.None && outTrans.DurationSeconds > 0.001)
                {
                    kind = outTrans.Kind;
                    requestedDuration = outTrans.DurationSeconds;
                }
                else
                {
                    continue;
                }

                // Cap half-window so consecutive cut transitions on the same clip never overlap.
                double maxHalfFromOutgoing = Math.Max(0.0, Math.Min(outgoing.DurationSeconds * 0.5, inStart - previousWindowEnd));
                double maxHalfFromIncoming = Math.Max(0.0, incoming.DurationSeconds * 0.5);
                double effectiveHalf = Math.Min(requestedDuration * 0.5, Math.Min(maxHalfFromOutgoing, maxHalfFromIncoming));
                if (effectiveHalf <= 0.005)
                {
                    continue;
                }

                double winStart = Math.Max(0.0, inStart - effectiveHalf);
                double winEnd = inStart + effectiveHalf;

                pairs.Add(new ResolvedPairTransition(
                    OutgoingClip: outgoing,
                    IncomingClip: incoming,
                    Kind: kind,
                    WindowStartSeconds: winStart,
                    WindowEndSeconds: winEnd,
                    IsPhysicalOverlap: false,
                    CutAnchorSeconds: inStart));

                previousWindowEnd = winEnd;
            }
        }

        return pairs;
    }

    /// <summary>
    /// Resolves what should be rendered on a single visible track at <paramref name="timelineSeconds"/>.
    /// Returns <see langword="null"/> when the track has no visible content at that instant.
    /// </summary>
    public static ResolvedTrackRenderStep? ResolveTrackRenderStepAtTime(
        IReadOnlyList<EditorClip> trackClips,
        double timelineSeconds)
    {
        ArgumentNullException.ThrowIfNull(trackClips);
        if (trackClips.Count == 0 || !double.IsFinite(timelineSeconds) || timelineSeconds < 0.0)
        {
            return null;
        }

        List<EditorClip> sorted = SortTrackClips(trackClips);
        IReadOnlyList<ResolvedPairTransition> pairs = ResolvePairTransitionsOnTrack(sorted);

        // 1. Check active pair transitions first (they own both Outgoing and Incoming during the window).
        foreach (ResolvedPairTransition pair in pairs)
        {
            if (timelineSeconds >= pair.WindowStartSeconds - Epsilon &&
                timelineSeconds < pair.WindowEndSeconds - Epsilon)
            {
                double span = Math.Max(0.0001, pair.WindowEndSeconds - pair.WindowStartSeconds);
                double progress = Math.Clamp((timelineSeconds - pair.WindowStartSeconds) / span, 0.0, 1.0);
                return new ResolvedTrackRenderStep(
                    OutgoingClip: pair.OutgoingClip,
                    IncomingClip: pair.IncomingClip,
                    TransitionKind: pair.Kind,
                    TransitionProgress: progress,
                    IsPairTransition: true,
                    IsStandaloneOutgoing: false,
                    IsPhysicalOverlap: pair.IsPhysicalOverlap);
            }
        }

        // 2. Otherwise find the active clip at timelineSeconds (latest starting clip wins if unmerged).
        int activeIndex = -1;
        for (int i = 0; i < sorted.Count; i++)
        {
            EditorClip clip = sorted[i];
            if (timelineSeconds >= clip.TimelineStartSeconds - 0.001 &&
                timelineSeconds < clip.TimelineEndSeconds - 0.001)
            {
                activeIndex = i;
            }
        }

        if (activeIndex < 0)
        {
            return null;
        }

        EditorClip active = sorted[activeIndex];
        bool hasLeftNeighbor = activeIndex > 0 &&
                               active.TimelineStartSeconds <= sorted[activeIndex - 1].TimelineEndSeconds + AbutToleranceSeconds;
        bool hasRightNeighbor = activeIndex < sorted.Count - 1 &&
                                sorted[activeIndex + 1].TimelineStartSeconds <= active.TimelineEndSeconds + AbutToleranceSeconds;

        double standaloneInDur = !hasLeftNeighbor && active.EffectiveTransitionIn.Kind != EditorTransitionKind.None
            ? Math.Max(0.0, active.EffectiveTransitionIn.DurationSeconds)
            : 0.0;
        double standaloneOutDur = !hasRightNeighbor && active.EffectiveTransitionOut.Kind != EditorTransitionKind.None
            ? Math.Max(0.0, active.EffectiveTransitionOut.DurationSeconds)
            : 0.0;

        // Clamp standalone edge transitions so they never exceed the clip's interior or collide with pair cuts.
        double leftLimit = active.TimelineEndSeconds;
        double rightLimit = active.TimelineStartSeconds;
        foreach (ResolvedPairTransition pair in pairs)
        {
            if (string.Equals(pair.OutgoingClip.Id, active.Id, StringComparison.OrdinalIgnoreCase))
            {
                leftLimit = Math.Min(leftLimit, pair.WindowStartSeconds);
            }

            if (string.Equals(pair.IncomingClip.Id, active.Id, StringComparison.OrdinalIgnoreCase))
            {
                rightLimit = Math.Max(rightLimit, pair.WindowEndSeconds);
            }
        }

        if (standaloneInDur > 0.0)
        {
            double maxIn = Math.Max(0.0, leftLimit - active.TimelineStartSeconds);
            if (standaloneOutDur > 0.0)
            {
                maxIn = Math.Min(maxIn, active.DurationSeconds * 0.5);
            }

            standaloneInDur = Math.Min(standaloneInDur, maxIn);
        }

        if (standaloneOutDur > 0.0)
        {
            double maxOut = Math.Max(0.0, active.TimelineEndSeconds - rightLimit);
            if (standaloneInDur > 0.0)
            {
                maxOut = Math.Min(maxOut, active.DurationSeconds * 0.5);
            }

            standaloneOutDur = Math.Min(standaloneOutDur, maxOut);
        }

        if (standaloneInDur > 0.005 && timelineSeconds < active.TimelineStartSeconds + standaloneInDur)
        {
            double progress = Math.Clamp((timelineSeconds - active.TimelineStartSeconds) / standaloneInDur, 0.0, 1.0);
            return new ResolvedTrackRenderStep(
                OutgoingClip: null,
                IncomingClip: active,
                TransitionKind: active.EffectiveTransitionIn.Kind,
                TransitionProgress: progress,
                IsPairTransition: false,
                IsStandaloneOutgoing: false,
                IsPhysicalOverlap: false);
        }

        if (standaloneOutDur > 0.005 && timelineSeconds >= active.TimelineEndSeconds - standaloneOutDur)
        {
            double progress = Math.Clamp((timelineSeconds - (active.TimelineEndSeconds - standaloneOutDur)) / standaloneOutDur, 0.0, 1.0);
            return new ResolvedTrackRenderStep(
                OutgoingClip: active,
                IncomingClip: null,
                TransitionKind: active.EffectiveTransitionOut.Kind,
                TransitionProgress: progress,
                IsPairTransition: false,
                IsStandaloneOutgoing: true,
                IsPhysicalOverlap: false);
        }

        return new ResolvedTrackRenderStep(
            OutgoingClip: null,
            IncomingClip: active,
            TransitionKind: EditorTransitionKind.None,
            TransitionProgress: 1.0,
            IsPairTransition: false,
            IsStandaloneOutgoing: false,
            IsPhysicalOverlap: false);
    }

    /// <summary>
    /// Returns a compact badge label for timeline canvas rendering (e.g., <c>XF</c>, <c>SL</c>, <c>WP</c>, <c>ZM</c>).
    /// </summary>
    public static string GetShortBadgeLabel(EditorTransitionKind kind) => kind switch
    {
        EditorTransitionKind.Crossfade => "XF",
        EditorTransitionKind.FadeToBlack => "BK",
        EditorTransitionKind.FadeToWhite => "WH",
        EditorTransitionKind.SlideLeft => "SL←",
        EditorTransitionKind.SlideRight => "SL→",
        EditorTransitionKind.SlideUp => "SL↑",
        EditorTransitionKind.SlideDown => "SL↓",
        EditorTransitionKind.WipeLeft => "WP←",
        EditorTransitionKind.WipeRight => "WP→",
        EditorTransitionKind.ZoomIn => "ZM+",
        EditorTransitionKind.ZoomOut => "ZM-",
        _ => string.Empty
    };

    /// <summary>
    /// Sorts clips deterministically along a single track by timeline start, end, and ID.
    /// </summary>
    public static List<EditorClip> SortTrackClips(IReadOnlyList<EditorClip> trackClips) =>
        trackClips
            .OrderBy(c => c.TimelineStartSeconds)
            .ThenBy(c => c.TimelineEndSeconds)
            .ThenBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
}
