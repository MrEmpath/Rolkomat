using System.Globalization;
using System.Text.Json;
using Rollkomat.Core.Domain.Scanning;

namespace Rollkomat.Core.Ai;

/// <summary>
/// Parses and strictly validates untrusted JSON text returned by local Vision/LLM models.
/// Safely strips markdown code fences and conversational wrappers before validating schema fields.
/// </summary>
public static class AiResponseParser
{
    public const int MaxFrameTextLength = 1500;
    public const int MaxSummaryTextLength = 2500;

    private static readonly HashSet<string> ValidMotionLevels = new(StringComparer.OrdinalIgnoreCase)
    {
        "static",
        "slow",
        "medium",
        "dynamic"
    };

    /// <summary>
    /// Attempts to parse and validate a per-frame JSON response from the local Vision model.
    /// </summary>
    public static bool TryParseFrameAnalysis(
        string? rawContent,
        out FrameAnalysisRawResult? parsed,
        out string errorReason)
    {
        parsed = null;
        if (!TryExtractJsonObject(rawContent, out string jsonObject, out errorReason))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonObject);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errorReason = "Root JSON element must be an object.";
                return false;
            }

            string? visualDescription = ReadRequiredString(root, "visual_description", MaxFrameTextLength);
            string? editorNotes = ReadRequiredString(root, "editor_notes", MaxFrameTextLength);

            if (string.IsNullOrWhiteSpace(visualDescription))
            {
                errorReason = "Missing or empty 'visual_description' field.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(editorNotes))
            {
                errorReason = "Missing or empty 'editor_notes' field.";
                return false;
            }

            int sharpness = ParseSharpnessScore(root);
            string motionLevel = ParseMotionLevel(root);

            parsed = new FrameAnalysisRawResult(
                VisualDescription: visualDescription,
                EditorNotes: editorNotes,
                SharpnessScore: sharpness,
                MotionLevel: motionLevel);

            errorReason = string.Empty;
            return true;
        }
        catch (JsonException ex)
        {
            errorReason = $"Malformed JSON: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Attempts to parse and validate the clip-level summary JSON response.
    /// </summary>
    public static bool TryParseClipSummary(
        string? rawContent,
        out ClipSummaryRawResult? parsed,
        out string errorReason)
    {
        parsed = null;
        if (!TryExtractJsonObject(rawContent, out string jsonObject, out errorReason))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonObject);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errorReason = "Root summary JSON element must be an object.";
                return false;
            }

            string? clipSummary = ReadRequiredString(root, "clip_summary", MaxSummaryTextLength);
            string? overallNotes = ReadRequiredString(root, "overall_editor_notes", MaxSummaryTextLength);

            if (string.IsNullOrWhiteSpace(clipSummary) || string.IsNullOrWhiteSpace(overallNotes))
            {
                errorReason = "Missing 'clip_summary' or 'overall_editor_notes'.";
                return false;
            }

            var tags = new List<string>();
            if (root.TryGetProperty("tags", out JsonElement tagsElement) && tagsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in tagsElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string cleaned = SanitizeTag(item.GetString());
                        if (!string.IsNullOrEmpty(cleaned) && !tags.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
                        {
                            tags.Add(cleaned);
                            if (tags.Count >= 12)
                            {
                                break;
                            }
                        }
                    }
                }
            }

            parsed = new ClipSummaryRawResult(clipSummary, overallNotes, tags);
            errorReason = string.Empty;
            return true;
        }
        catch (JsonException ex)
        {
            errorReason = $"Malformed summary JSON: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Builds a clean deterministic English clip summary when the optional summary LLM call fails.
    /// </summary>
    public static ClipSummaryRawResult BuildDeterministicFallbackSummary(
        VideoTechnicalMetadata metadata,
        IReadOnlyList<FrameAnalysisEntry> frames)
    {
        if (frames.Count == 0)
        {
            return new ClipSummaryRawResult(
                ClipSummary: "Clip analyzed with no frame descriptions available.",
                OverallEditorNotes: "Manual review recommended before reel assembly.",
                Tags: [metadata.Codec, metadata.Height >= 2160 ? "4k" : "hd"]);
        }

        double avgSharpness = frames.Average(f => f.SharpnessScore);
        string dominantMotion = frames
            .GroupBy(f => f.MotionLevel, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .First()
            .Key;

        string firstDesc = frames[0].VisualDescription;
        string summary = frames.Count == 1
            ? firstDesc
            : $"{firstDesc} Sampled across {frames.Count} frames ({metadata.DurationSeconds:0.##}s total) with predominantly {dominantMotion} motion.";

        string notes = string.Format(
            CultureInfo.InvariantCulture,
            "Average sharpness {0:0.0}/5, dominant motion '{1}'. Top frame note: {2}",
            avgSharpness,
            dominantMotion,
            frames.OrderByDescending(f => f.SharpnessScore).First().EditorNotes);

        var tags = new List<string>
        {
            metadata.Height >= 2160 ? "4k" : "hd",
            metadata.Codec.ToLowerInvariant(),
            dominantMotion.ToLowerInvariant(),
            avgSharpness >= 4.0 ? "sharp" : (avgSharpness <= 2.0 ? "soft" : "usable")
        };

        return new ClipSummaryRawResult(summary, notes, tags.Distinct().ToArray());
    }

    internal static bool TryExtractJsonObject(string? rawContent, out string jsonObject, out string errorReason)
    {
        jsonObject = string.Empty;
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            errorReason = "Model returned an empty response.";
            return false;
        }

        string cleaned = rawContent.Trim();

        // Remove common <think>...</think> reasoning blocks emitted by local reasoning-enabled models.
        int thinkEnd = cleaned.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (thinkEnd >= 0)
        {
            cleaned = cleaned[(thinkEnd + "</think>".Length)..].Trim();
        }

        // Strip markdown fences such as ```json ... ``` if present.
        if (cleaned.StartsWith("```", StringComparison.Ordinal))
        {
            int firstNewline = cleaned.IndexOf('\n');
            if (firstNewline >= 0)
            {
                cleaned = cleaned[(firstNewline + 1)..];
            }

            int closingFence = cleaned.LastIndexOf("```", StringComparison.Ordinal);
            if (closingFence >= 0)
            {
                cleaned = cleaned[..closingFence];
            }

            cleaned = cleaned.Trim();
        }

        int firstBrace = cleaned.IndexOf('{');
        int lastBrace = cleaned.LastIndexOf('}');
        if (firstBrace < 0 || lastBrace <= firstBrace)
        {
            errorReason = "No JSON object boundaries ('{' ... '}') found in model output.";
            return false;
        }

        jsonObject = cleaned[firstBrace..(lastBrace + 1)];
        errorReason = string.Empty;
        return true;
    }

    private static string? ReadRequiredString(JsonElement root, string propertyName, int maxLength)
    {
        if (!root.TryGetProperty(propertyName, out JsonElement element) || element.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? value = element.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        // Guard against repetition loops from small local models inflating sidecars and downstream LLM prompts.
        return value.Length <= maxLength ? value : value[..maxLength].TrimEnd() + "...";
    }

    private static int ParseSharpnessScore(JsonElement root)
    {
        if (!root.TryGetProperty("sharpness_score", out JsonElement element))
        {
            return 3;
        }

        if (element.ValueKind == JsonValueKind.Number)
        {
            if (element.TryGetInt32(out int intVal))
            {
                return Math.Clamp(intVal, 1, 5);
            }

            if (element.TryGetDouble(out double doubleVal) && double.IsFinite(doubleVal))
            {
                return Math.Clamp((int)Math.Round(doubleVal, MidpointRounding.AwayFromZero), 1, 5);
            }
        }

        if (element.ValueKind == JsonValueKind.String &&
            double.TryParse(element.GetString()?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed))
        {
            return Math.Clamp((int)Math.Round(parsed, MidpointRounding.AwayFromZero), 1, 5);
        }

        return 3;
    }

    private static string ParseMotionLevel(JsonElement root)
    {
        if (!root.TryGetProperty("motion_level", out JsonElement element) || element.ValueKind != JsonValueKind.String)
        {
            return "medium";
        }

        string normalized = element.GetString()?.Trim().ToLowerInvariant() ?? string.Empty;
        if (ValidMotionLevels.Contains(normalized))
        {
            return normalized;
        }

        // Map frequent near-synonyms emitted by small local models onto the canonical enum values.
        return normalized switch
        {
            "still" or "none" or "stationary" => "static",
            "gentle" or "calm" or "low" => "slow",
            "moderate" or "normal" => "medium",
            "fast" or "high" or "energetic" or "rapid" => "dynamic",
            _ => "medium"
        };
    }

    private static string SanitizeTag(string? rawTag)
    {
        if (string.IsNullOrWhiteSpace(rawTag))
        {
            return string.Empty;
        }

        string trimmed = rawTag.Trim().ToLowerInvariant();
        if (trimmed.Length > 40)
        {
            trimmed = trimmed[..40];
        }

        return trimmed;
    }
}
