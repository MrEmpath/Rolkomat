using System.Globalization;
using System.Text;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Scanning;

namespace Rollkomat.Core.Assembly;

/// <summary>
/// Builds a compact, token-budgeted media catalog with deterministic short IDs (C01, C02, IMG01)
/// designed to stay comfortably inside consumer 12 GB VRAM context limits (for example, RTX 3060)
/// while preserving every clip's duration, MUST_INCLUDE flag, summary, tags, and sharpest moments.
/// </summary>
public static class ReelCatalogBuilder
{
    public const int DefaultCharacterBudget = 24000;

    /// <summary>
    /// Formats ready workspace assets into a compact catalog string respecting <paramref name="maxCharacters"/>.
    /// Automatically trims secondary per-frame lines when a workspace holds dozens of clips.
    /// </summary>
    public static string BuildCompactCatalog(
        IReadOnlyList<LoadedWorkspaceAsset> numberedReadyAssets,
        int maxCharacters = DefaultCharacterBudget)
    {
        ArgumentNullException.ThrowIfNull(numberedReadyAssets);

        int safeBudget = Math.Clamp(maxCharacters, 4000, 100000);

        // Try progressively more compact frame counts until the catalog fits cleanly inside the VRAM token budget.
        int[] maxFramesTiers = [6, 3, 1, 0];

        foreach (int framesPerClip in maxFramesTiers)
        {
            string candidate = RenderCatalog(numberedReadyAssets, framesPerClip, includeOverallNotes: framesPerClip > 0);
            if (candidate.Length <= safeBudget)
            {
                return candidate;
            }
        }

        string ultraCompact = RenderCatalog(numberedReadyAssets, maxFramesPerClip: 0, includeOverallNotes: false);
        return ultraCompact.Length <= safeBudget
            ? ultraCompact
            : ultraCompact[..safeBudget] + "\n[Catalog truncated to protect local GPU context budget.]";
    }

    private static string RenderCatalog(
        IReadOnlyList<LoadedWorkspaceAsset> assets,
        int maxFramesPerClip,
        bool includeOverallNotes)
    {
        var sb = new StringBuilder();

        foreach (LoadedWorkspaceAsset item in assets)
        {
            string mustTag = item.Asset.IsMustInclude ? " [MUST_INCLUDE]" : string.Empty;

            if (item.Asset.Kind == WorkspaceAssetKind.StillImage)
            {
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "- {0} | STILL_IMAGE | name=\"{1}\" | default_duration={2:0.##}s | placement={3}{4}",
                    item.CatalogId,
                    item.DisplayName,
                    item.Asset.StillDurationSeconds,
                    item.Asset.StillPlacement,
                    mustTag));
                continue;
            }

            ClipSidecarDocument? sidecar = item.Sidecar;
            if (sidecar is null)
            {
                continue;
            }

            string tagsText = sidecar.Tags.Count > 0 ? string.Join(", ", sidecar.Tags.Take(8)) : "none";
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "- {0} | VIDEO | name=\"{1}\" | duration={2:0.##}s | {3}x{4} | {5:0.##}fps | tags=[{6}]{7}",
                item.CatalogId,
                item.DisplayName,
                sidecar.TechnicalMetadata.DurationSeconds,
                sidecar.TechnicalMetadata.Width,
                sidecar.TechnicalMetadata.Height,
                sidecar.TechnicalMetadata.Fps,
                tagsText,
                mustTag));

            sb.AppendLine($"  summary: {Truncate(sidecar.ClipSummary, 260)}");

            if (includeOverallNotes && !string.IsNullOrWhiteSpace(sidecar.OverallEditorNotes))
            {
                sb.AppendLine($"  editor_notes: {Truncate(sidecar.OverallEditorNotes, 220)}");
            }

            if (maxFramesPerClip > 0 && sidecar.Frames.Count > 0)
            {
                IReadOnlyList<FrameAnalysisEntry> selectedFrames = SelectRepresentativeFrames(sidecar.Frames, maxFramesPerClip);
                foreach (FrameAnalysisEntry frame in selectedFrames)
                {
                    sb.AppendLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "  @ {0:0.##}s (sharp={1}/5, motion={2}): {3} | {4}",
                        frame.TimestampSeconds,
                        frame.SharpnessScore,
                        frame.MotionLevel,
                        Truncate(frame.VisualDescription, 120),
                        Truncate(frame.EditorNotes, 90)));
                }
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static IReadOnlyList<FrameAnalysisEntry> SelectRepresentativeFrames(
        IReadOnlyList<FrameAnalysisEntry> frames,
        int limit)
    {
        if (frames.Count <= limit)
        {
            return frames;
        }

        // Prioritize sharper frames while keeping chronological coverage across the clip.
        var picked = new List<FrameAnalysisEntry>(limit);
        double step = (double)(frames.Count - 1) / Math.Max(1, limit - 1);

        for (int i = 0; i < limit; i++)
        {
            int centerIdx = (int)Math.Round(i * step);
            int windowStart = Math.Max(0, centerIdx - 1);
            int windowEnd = Math.Min(frames.Count - 1, centerIdx + 1);

            FrameAnalysisEntry bestInWindow = frames[centerIdx];
            for (int w = windowStart; w <= windowEnd; w++)
            {
                if (frames[w].SharpnessScore > bestInWindow.SharpnessScore)
                {
                    bestInWindow = frames[w];
                }
            }

            if (!picked.Contains(bestInWindow))
            {
                picked.Add(bestInWindow);
            }
        }

        picked.Sort((a, b) => a.TimestampSeconds.CompareTo(b.TimestampSeconds));
        return picked;
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string singleLine = value.Replace("\r", " ").Replace("\n", " ").Trim();
        return singleLine.Length <= maxLen ? singleLine : singleLine[..maxLen].TrimEnd() + "...";
    }
}
