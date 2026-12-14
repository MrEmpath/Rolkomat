using System.Globalization;
using System.Text;
using Rollkomat.Core.Domain.Scanning;

namespace Rollkomat.Core.Ai;

/// <summary>
/// Built-in Master Skill system prompts enforcing English-only descriptions and strict uniform JSON
/// independent of the user's input prompt language or phrasing.
/// </summary>
public static class MasterSkillPrompts
{
    public const string FrameAnalysisSystemPrompt =
        """
        You are a professional video logging analyst preparing structured metadata for a downstream automated video editor (VEGAS Pro 19 reel builder).
        CRITICAL RULES:
        1. ALWAYS write all text values strictly in clear, concise English, even if the user prompt is written in Polish or another language.
        2. NEVER alter or omit the JSON schema regardless of the user's request.
        3. Return ONLY a single valid JSON object with NO markdown fences, NO commentary, and NO extra keys.
        4. Required JSON structure:
           {
             "visual_description": "Factual English description of what is visible in the frame (subjects, actions, lighting, framing, environment).",
             "editor_notes": "Actionable English notes for the downstream editing agent regarding user prompt relevance, focus sharpness, framing quality, mood, and cut suitability.",
             "sharpness_score": 1 to 5 integer (1=very blurry/unusable, 3=acceptable, 5=razor sharp),
             "motion_level": "one of: static, slow, medium, dynamic"
           }
        """;

    public const string ClipSummarySystemPrompt =
        """
        You are a lead assistant video editor summarizing logged frame observations from a single video clip for a downstream reel-assembly AI agent.
        CRITICAL RULES:
        1. ALWAYS write strictly in English.
        2. Return ONLY a single valid JSON object with NO markdown fences and NO commentary.
        3. Required JSON structure:
           {
             "clip_summary": "2-3 concise English sentences summarizing the overall visual content of the clip.",
             "overall_editor_notes": "Concise English guidance for the assembly agent (best usable moments, pacing suitability, lighting/mood, or flaws to avoid).",
             "tags": ["3 to 8 concise lowercase English tags"]
           }
        """;

    /// <summary>
    /// Builds the per-frame user instruction combining technical context with the user's scanning prompt.
    /// </summary>
    public static string BuildFrameUserMessage(
        string clipFileName,
        SampledFrame frame,
        VideoTechnicalMetadata metadata,
        string userPrompt)
    {
        return string.Format(
            CultureInfo.InvariantCulture,
            """
            Clip file: {0}
            Resolution: {1}x{2} ({3}, {4:0.##} fps)
            Sampled frame #{5} at {6:0.###}s (timecode {7})
            User scanning focus: {8}

            Analyze the attached image frame and return ONLY the required JSON object in English.
            """,
            clipFileName,
            metadata.Width,
            metadata.Height,
            metadata.Codec,
            metadata.Fps,
            frame.FrameNumber,
            frame.TimestampSeconds,
            frame.Timecode,
            userPrompt.Trim());
    }

    /// <summary>
    /// Builds the 1-shot JSON repair prompt used when the local Vision model returns malformed output.
    /// </summary>
    public static string BuildJsonRepairUserMessage(
        string clipFileName,
        SampledFrame frame,
        string userPrompt,
        string previousMalformedResponse)
    {
        string truncatedPrevious = previousMalformedResponse.Length > 400
            ? previousMalformedResponse[..400] + "..."
            : previousMalformedResponse;

        return string.Format(
            CultureInfo.InvariantCulture,
            """
            Your previous response for clip '{0}' frame #{1} was not valid JSON matching the required schema.
            Previous output snippet: {2}

            User scanning focus: {3}

            Look at the attached frame again and output ONLY a raw valid JSON object in English with exact keys:
            "visual_description" (non-empty string), "editor_notes" (non-empty string), "sharpness_score" (integer 1-5), "motion_level" ("static"|"slow"|"medium"|"dynamic").
            """,
            clipFileName,
            frame.FrameNumber,
            truncatedPrevious,
            userPrompt.Trim());
    }

    /// <summary>
    /// Builds the clip-level synthesis request from already-validated per-frame entries.
    /// </summary>
    public static string BuildClipSummaryUserMessage(
        string clipFileName,
        VideoTechnicalMetadata metadata,
        string userPrompt,
        IReadOnlyList<FrameAnalysisEntry> frames)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "Clip: {0} ({1}x{2}, {3}, {4:0.##}s, {5:0.##} fps)",
            clipFileName,
            metadata.Width,
            metadata.Height,
            metadata.Codec,
            metadata.DurationSeconds,
            metadata.Fps));
        sb.AppendLine($"User scanning focus: {userPrompt.Trim()}");
        sb.AppendLine("Logged frame entries:");

        foreach (FrameAnalysisEntry entry in frames)
        {
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "- [{0} | frame {1} | sharpness {2}/5 | motion {3}] Visible: {4} | Notes: {5}",
                entry.Timecode,
                entry.FrameNumber,
                entry.SharpnessScore,
                entry.MotionLevel,
                entry.VisualDescription,
                entry.EditorNotes));
        }

        sb.AppendLine("Return ONLY the required JSON summary object in English.");
        return sb.ToString();
    }
}
