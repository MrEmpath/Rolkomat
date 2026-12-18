using Rollkomat.Core.Domain.Editor;

namespace Rollkomat.Core.Editor.Engine;

/// <summary>
/// Effective audio fade envelope resolved for a single clip, incorporating explicit
/// <see cref="EditorClip.FadeInSeconds"/>/<see cref="EditorClip.FadeOutSeconds"/> and automatic
/// Equal-Power crossfades whenever two audible clips overlap on the same audio track.
/// </summary>
public sealed record ResolvedAudioClipEnvelope(
    double BaseVolume,
    double EffectiveFadeInSeconds,
    EditorFadeCurve FadeInCurve,
    double EffectiveFadeOutSeconds,
    EditorFadeCurve FadeOutCurve,
    bool HasAutoCrossfadeIn,
    bool HasAutoCrossfadeOut);

/// <summary>
/// Detected physical audio overlap zone on a single audio track for timeline visualization and mixing.
/// </summary>
public sealed record ResolvedAudioOverlapZone(
    EditorClip OutgoingClip,
    EditorClip IncomingClip,
    double OverlapStartSeconds,
    double OverlapEndSeconds)
{
    public double DurationSeconds => Math.Max(0.0, OverlapEndSeconds - OverlapStartSeconds);
}

/// <summary>
/// Pure, per-sample audio gain envelope calculator supporting <see cref="EditorFadeCurve.SmoothSCurve"/>,
/// <see cref="EditorFadeCurve.EqualPower"/>, and <see cref="EditorFadeCurve.Linear"/> plus automatic
/// VEGAS-style Equal-Power crossfades for overlapping audio clips on the same track.
/// </summary>
public static class EditorAudioEnvelopeCalculator
{
    private const double MinOverlapEpsilonSeconds = 0.001;

    /// <summary>
    /// Evaluates a normalized fade curve multiplier in <c>[0.0, 1.0]</c>.
    /// For fade-in, <paramref name="normalizedProgress"/> moves <c>0 -&gt; 1</c> (silence to full).
    /// For fade-out, <paramref name="normalizedProgress"/> moves <c>0 -&gt; 1</c> (full to silence).
    /// </summary>
    public static double EvaluateFadeMultiplier(double normalizedProgress, EditorFadeCurve curve, bool isFadeOut)
    {
        double t = double.IsFinite(normalizedProgress) ? Math.Clamp(normalizedProgress, 0.0, 1.0) : (isFadeOut ? 1.0 : 0.0);

        return curve switch
        {
            EditorFadeCurve.Linear => isFadeOut ? 1.0 - t : t,
            EditorFadeCurve.EqualPower => isFadeOut
                ? Math.Cos(t * (Math.PI * 0.5))
                : Math.Sin(t * (Math.PI * 0.5)),
            _ => isFadeOut
                ? 0.5 + (0.5 * Math.Cos(t * Math.PI))
                : 0.5 - (0.5 * Math.Cos(t * Math.PI))
        };
    }

    /// <summary>
    /// Resolves all physical overlap zones among audible audio clips residing on the same track.
    /// </summary>
    public static IReadOnlyList<ResolvedAudioOverlapZone> ResolveAudioOverlapsOnTrack(IReadOnlyList<EditorClip> sameTrackAudioClips)
    {
        ArgumentNullException.ThrowIfNull(sameTrackAudioClips);
        if (sameTrackAudioClips.Count < 2)
        {
            return Array.Empty<ResolvedAudioOverlapZone>();
        }

        List<EditorClip> sorted = sameTrackAudioClips
            .Where(c => c.Kind == EditorClipKind.Audio && !c.IsMuted && c.Volume > 0.0001)
            .OrderBy(c => c.TimelineStartSeconds)
            .ThenBy(c => c.TimelineEndSeconds)
            .ThenBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var overlaps = new List<ResolvedAudioOverlapZone>();
        for (int i = 0; i < sorted.Count - 1; i++)
        {
            EditorClip prev = sorted[i];
            EditorClip next = sorted[i + 1];
            double overlapStart = next.TimelineStartSeconds;
            double overlapEnd = Math.Min(prev.TimelineEndSeconds, next.TimelineEndSeconds);
            if (overlapEnd > overlapStart + MinOverlapEpsilonSeconds)
            {
                overlaps.Add(new ResolvedAudioOverlapZone(prev, next, overlapStart, overlapEnd));
            }
        }

        return overlaps;
    }

    /// <summary>
    /// Resolves the effective fade-in/fade-out durations and curves for <paramref name="clip"/>
    /// taking into account any overlapping audible sibling clips on the same track.
    /// </summary>
    public static ResolvedAudioClipEnvelope ResolveClipEnvelope(
        EditorClip clip,
        IReadOnlyList<EditorClip> sameTrackAudioClips)
    {
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentNullException.ThrowIfNull(sameTrackAudioClips);

        double baseVolume = double.IsFinite(clip.Volume) ? Math.Clamp(clip.Volume, 0.0, 2.0) : 1.0;
        double duration = Math.Max(0.0, clip.DurationSeconds);
        double explicitIn = double.IsFinite(clip.FadeInSeconds) ? Math.Clamp(clip.FadeInSeconds, 0.0, duration) : 0.0;
        double explicitOut = double.IsFinite(clip.FadeOutSeconds) ? Math.Clamp(clip.FadeOutSeconds, 0.0, duration) : 0.0;
        EditorFadeCurve clipCurve = Enum.IsDefined(clip.FadeCurve) ? clip.FadeCurve : EditorFadeCurve.SmoothSCurve;

        double overlapIn = 0.0;
        double overlapOut = 0.0;

        foreach (EditorClip other in sameTrackAudioClips)
        {
            if (string.Equals(other.Id, clip.Id, StringComparison.OrdinalIgnoreCase) ||
                other.Kind != EditorClipKind.Audio ||
                other.IsMuted ||
                other.Volume <= 0.0001)
            {
                continue;
            }

            // Determine deterministic earlier/later order even if two clips start at identical timestamps.
            int order = other.TimelineStartSeconds.CompareTo(clip.TimelineStartSeconds);
            if (order == 0)
            {
                order = string.Compare(other.Id, clip.Id, StringComparison.OrdinalIgnoreCase);
            }

            if (order < 0 && other.TimelineEndSeconds > clip.TimelineStartSeconds + MinOverlapEpsilonSeconds)
            {
                double span = Math.Min(duration, other.TimelineEndSeconds - clip.TimelineStartSeconds);
                if (span > overlapIn)
                {
                    overlapIn = span;
                }
            }
            else if (order > 0 && other.TimelineStartSeconds < clip.TimelineEndSeconds - MinOverlapEpsilonSeconds)
            {
                double span = Math.Min(duration, clip.TimelineEndSeconds - other.TimelineStartSeconds);
                if (span > overlapOut)
                {
                    overlapOut = span;
                }
            }
        }

        bool autoCrossfadeIn = overlapIn > MinOverlapEpsilonSeconds;
        bool autoCrossfadeOut = overlapOut > MinOverlapEpsilonSeconds;

        double effectiveIn = Math.Clamp(Math.Max(explicitIn, overlapIn), 0.0, duration);
        double effectiveOut = Math.Clamp(Math.Max(explicitOut, overlapOut), 0.0, duration);

        // Auto-crossfade overlaps default to Equal-Power (constant sin^2 + cos^2 = 1, zero -3 dB dip)
        // unless the user explicitly specified a larger manual fade with their chosen curve.
        EditorFadeCurve inCurve = autoCrossfadeIn && explicitIn <= MinOverlapEpsilonSeconds
            ? EditorFadeCurve.EqualPower
            : clipCurve;
        EditorFadeCurve outCurve = autoCrossfadeOut && explicitOut <= MinOverlapEpsilonSeconds
            ? EditorFadeCurve.EqualPower
            : clipCurve;

        return new ResolvedAudioClipEnvelope(
            BaseVolume: baseVolume,
            EffectiveFadeInSeconds: effectiveIn,
            FadeInCurve: inCurve,
            EffectiveFadeOutSeconds: effectiveOut,
            FadeOutCurve: outCurve,
            HasAutoCrossfadeIn: autoCrossfadeIn,
            HasAutoCrossfadeOut: autoCrossfadeOut);
    }

    /// <summary>
    /// Computes the exact linear gain multiplier for <paramref name="clip"/> at <paramref name="timelineSeconds"/>.
    /// </summary>
    public static float EvaluateGainAtTime(
        EditorClip clip,
        ResolvedAudioClipEnvelope envelope,
        double timelineSeconds)
    {
        if (envelope.BaseVolume <= 0.0001 || !double.IsFinite(timelineSeconds))
        {
            return 0.0f;
        }

        double gain = envelope.BaseVolume;

        if (envelope.EffectiveFadeInSeconds > MinOverlapEpsilonSeconds)
        {
            double relIn = timelineSeconds - clip.TimelineStartSeconds;
            if (relIn < envelope.EffectiveFadeInSeconds)
            {
                double progress = Math.Clamp(relIn / envelope.EffectiveFadeInSeconds, 0.0, 1.0);
                gain *= EvaluateFadeMultiplier(progress, envelope.FadeInCurve, isFadeOut: false);
            }
        }

        if (envelope.EffectiveFadeOutSeconds > MinOverlapEpsilonSeconds)
        {
            double fadeOutStart = clip.TimelineEndSeconds - envelope.EffectiveFadeOutSeconds;
            if (timelineSeconds > fadeOutStart)
            {
                double progress = Math.Clamp((timelineSeconds - fadeOutStart) / envelope.EffectiveFadeOutSeconds, 0.0, 1.0);
                gain *= EvaluateFadeMultiplier(progress, envelope.FadeOutCurve, isFadeOut: true);
            }
        }

        return (float)Math.Max(0.0, gain);
    }
}
