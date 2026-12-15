using System.Globalization;
using System.Text;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Scanning;

namespace Rollkomat.Core.Ai;

/// <summary>
/// Built-in Master Skill system prompts enforcing English-only descriptions and strict uniform JSON
/// independent of the user's input prompt language or phrasing. Users may customize these prompts
/// in LM Studio Settings and restore these defaults at any time.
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

    public const string ReelAssemblySystemPrompt =
        """
        You are a senior short-form video editor assembling a beat-aware reel timeline for VEGAS Pro 19 from pre-logged clip metadata and optional still images.
        CRITICAL RULES:
        1. Return ONLY a single valid JSON object with NO markdown fences, NO explanations outside JSON, and NO extra top-level keys.
        2. Use ONLY the exact short asset_id values provided in the asset catalog (for example, "C01", "C02", "IMG01"). Never invent filenames or paths.
        3. For every video slot, ensure 0 <= source_in_seconds < source_out_seconds <= the clip's duration_seconds, selecting the sharpest and most relevant moment matching the user's editorial prompt.
        4. For still image assets ("IMG*"), set source_in_seconds to 0 and source_out_seconds to the requested slot duration.
        5. Strictly respect every MUST_INCLUDE asset, still placement hints (Start / End), locked slots (never alter locked slots), and the minimum clip repeat gap in seconds before reusing the same video clip.
        6. When reusing a long video clip after the minimum repeat gap, pick a different non-overlapping time range inside that clip whenever possible.
        7. Write concise English rationale strings explaining why each shot fits the prompt and rhythm.
        8. Required JSON structure:
           {
             "slots": [
               {
                 "slot_index": 1,
                 "asset_id": "C01",
                 "duration_beats": 4,
                 "source_in_seconds": 1.2,
                 "source_out_seconds": 3.2,
                 "rationale": "Concise English editing rationale for this shot."
               }
             ]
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

    /// <summary>
    /// Builds the Module 2 reel assembly user prompt combining rhythmic parameters, slot blueprint,
    /// locked context (if regenerating), and the compact token-budgeted media catalog.
    /// </summary>
    public static string BuildReelAssemblyUserMessage(
        ReelAssemblyRequest request,
        double effectiveBpm,
        string slotPlanSummary,
        string compactCatalogText,
        string? lockedSlotsContext = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== REEL PROJECT PARAMETERS ===");
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "Project: {0} | Target Duration: {1:0.##}s | Orientation: {2} | FPS: {3}",
            request.ProjectName.Trim(),
            request.TargetDurationSeconds,
            request.Orientation,
            ReelFormatCatalog.GetFrameRateDisplayName(request.FrameRate)));

        double beatDuration = 60.0 / effectiveBpm;
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "BPM: {0:0.##} (1 beat = {1:0.###}s) | Beat Offset: {2:0.###}s | Cut Cadence: {3}",
            effectiveBpm,
            beatDuration,
            request.BeatOffsetSeconds,
            ReelFormatCatalog.GetCadenceDisplayName(request.CutCadence)));

        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "Minimum Clip Repeat Gap: {0:0.##}s (if > 0, never reuse the same clip in back-to-back slots or within this gap)",
            request.MinRepeatGapSeconds));

        sb.AppendLine();
        sb.AppendLine("=== EDITORIAL PROMPT ===");
        sb.AppendLine(request.AssemblyPrompt.Trim());

        sb.AppendLine();
        sb.AppendLine("=== SLOT PLAN ===");
        sb.AppendLine(slotPlanSummary);

        if (!string.IsNullOrWhiteSpace(lockedSlotsContext))
        {
            sb.AppendLine();
            sb.AppendLine("=== LOCKED SLOTS (IMMUTABLE CONTEXT - DO NOT MODIFY) ===");
            sb.AppendLine(lockedSlotsContext);
        }

        sb.AppendLine();
        sb.AppendLine("=== AVAILABLE ASSET CATALOG ===");
        sb.AppendLine(compactCatalogText);

        sb.AppendLine();
        sb.AppendLine("Return ONLY the strict JSON object with the \"slots\" array.");
        return sb.ToString();
    }

    /// <summary>
    /// Builds the 1-shot JSON repair prompt when Module 2's Text LLM returns malformed JSON.
    /// </summary>
    public static string BuildReelAssemblyJsonRepairMessage(
        string originalUserMessage,
        string previousMalformedResponse,
        string validationError)
    {
        string truncatedPrevious = previousMalformedResponse.Length > 600
            ? previousMalformedResponse[..600] + "..."
            : previousMalformedResponse;

        return string.Format(
            CultureInfo.InvariantCulture,
            """
            Your previous timeline JSON response was invalid.
            Validation error: {0}
            Previous output snippet: {1}

            Fix the output and return ONLY a single raw valid JSON object matching:
            {{ "slots": [ {{ "slot_index": 1, "asset_id": "C01", "duration_beats": 4, "source_in_seconds": 0.0, "source_out_seconds": 2.0, "rationale": "..." }} ] }}

            Original task context:
            {2}
            """,
            validationError,
            truncatedPrevious,
            originalUserMessage);
    }

    /// <summary>
    /// Builds a compact single-clip evaluation prompt for Single-Clip Iterative mode.
    /// Keeps prompt and response tiny so consumer local LLMs never hit token truncation.
    /// </summary>
    public static string BuildSingleClipSlotUserMessage(
        ReelAssemblyRequest request,
        double effectiveBpm,
        int slotIndex,
        double slotDurationSeconds,
        double requestedBeats,
        bool isAdaptiveCadence,
        string singleAssetCatalog,
        string recentTimelineContext,
        int attemptNumber)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "Slot #{0} | Target slot length: {1:0.##}s ({2:0.##} beats at {3:0.##} BPM) | Attempt #{4}",
            slotIndex,
            slotDurationSeconds,
            requestedBeats,
            effectiveBpm,
            attemptNumber));
        sb.AppendLine($"Editorial prompt: {request.AssemblyPrompt.Trim()}");

        if (!string.IsNullOrWhiteSpace(recentTimelineContext))
        {
            sb.AppendLine($"Recent timeline context: {recentTimelineContext}");
        }

        sb.AppendLine("Randomly drawn candidate asset:");
        sb.AppendLine(singleAssetCatalog);
        sb.AppendLine();
        sb.AppendLine(isAdaptiveCadence
            ? "Evaluate whether this candidate fits the editorial prompt and pick a musical duration_beats (2, 4, 8, or 16) plus the best [source_in_seconds, source_out_seconds] inside its duration."
            : "Evaluate whether this candidate fits the editorial prompt and pick the best [source_in_seconds, source_out_seconds] inside its duration.");
        sb.AppendLine("Return ONLY a single compact JSON object (no markdown, no commentary):");
        sb.AppendLine("""{ "match": true, "asset_id": "C01", "duration_beats": 4, "source_in_seconds": 0.0, "source_out_seconds": 2.0, "rationale": "Concise English reason." }""");
        return sb.ToString();
    }

    /// <summary>
    /// Builds a compact mini-pool selection prompt for Mini-Pool Iterative mode.
    /// </summary>
    public static string BuildMiniPoolSlotUserMessage(
        ReelAssemblyRequest request,
        double effectiveBpm,
        int slotIndex,
        double slotDurationSeconds,
        double requestedBeats,
        bool isAdaptiveCadence,
        string miniPoolCatalog,
        string recentTimelineContext)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "Slot #{0} | Target slot length: {1:0.##}s ({2:0.##} beats at {3:0.##} BPM)",
            slotIndex,
            slotDurationSeconds,
            requestedBeats,
            effectiveBpm));
        sb.AppendLine($"Editorial prompt: {request.AssemblyPrompt.Trim()}");

        if (!string.IsNullOrWhiteSpace(recentTimelineContext))
        {
            sb.AppendLine($"Recent timeline context: {recentTimelineContext}");
        }

        sb.AppendLine("Randomly drawn candidate mini-pool (choose the single best asset_id for this slot):");
        sb.AppendLine(miniPoolCatalog);
        sb.AppendLine();
        sb.AppendLine(isAdaptiveCadence
            ? "Pick the best asset_id from the mini-pool, a musical duration_beats (2, 4, 8, or 16), and the best [source_in_seconds, source_out_seconds] inside that clip."
            : "Pick the best asset_id from the mini-pool and the best [source_in_seconds, source_out_seconds] inside that clip.");
        sb.AppendLine("Return ONLY a single compact JSON object (no markdown, no commentary):");
        sb.AppendLine("""{ "asset_id": "C01", "duration_beats": 4, "source_in_seconds": 0.0, "source_out_seconds": 2.0, "rationale": "Concise English reason." }""");
        return sb.ToString();
    }

    /// <summary>
    /// Builds a minimal 1-shot JSON repair prompt for a single-slot iterative query.
    /// </summary>
    public static string BuildSingleSlotJsonRepairMessage(
        string allowedAssetIdsCsv,
        double defaultBeats,
        double defaultSlotSeconds,
        string validationError,
        bool includeMatchFlag)
    {
        string matchExample = includeMatchFlag ? "\"match\": true, " : string.Empty;
        return string.Format(
            CultureInfo.InvariantCulture,
            """
            Your previous response was invalid JSON ({0}).
            Allowed asset_id values: {1}
            Return ONLY one compact valid JSON object with NO markdown and NO extra text:
            {{ {2}"asset_id": "C01", "duration_beats": {3:0.##}, "source_in_seconds": 0.0, "source_out_seconds": {4:0.##}, "rationale": "Short English reason." }}
            """,
            validationError,
            allowedAssetIdsCsv,
            matchExample,
            defaultBeats,
            Math.Max(0.5, defaultSlotSeconds));
    }
}
