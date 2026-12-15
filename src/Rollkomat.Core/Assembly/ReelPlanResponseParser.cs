using System.Globalization;
using System.Text.Json;
using Rollkomat.Core.Ai;

namespace Rollkomat.Core.Assembly;

/// <summary>
/// Untrusted per-slot suggestion parsed from the Module 2 local LLM JSON output before deterministic validation.
/// </summary>
public sealed record RawAiSlotSuggestion(
    int SlotIndex,
    string AssetId,
    double DurationBeats,
    double SourceInSeconds,
    double SourceOutSeconds,
    string Rationale);

/// <summary>
/// Untrusted single-slot suggestion returned during iterative slot-by-slot reel assembly.
/// </summary>
public sealed record RawSingleSlotSuggestion(
    bool IsMatch,
    string AssetId,
    double DurationBeats,
    double SourceInSeconds,
    double SourceOutSeconds,
    string Rationale);

/// <summary>
/// Strictly parses untrusted JSON responses emitted by the local Module 2 reel-assembly LLM.
/// Strips &lt;think&gt; reasoning blocks and markdown code fences safely before parsing.
/// </summary>
public static class ReelPlanResponseParser
{
    public const int MaxRationaleLength = 400;
    public const int MaxParsedSlots = 300;

    /// <summary>
    /// Attempts to parse a Module 2 timeline JSON response containing a non-empty "slots" array.
    /// </summary>
    public static bool TryParse(
        string? rawContent,
        out IReadOnlyList<RawAiSlotSuggestion> suggestions,
        out string errorReason)
    {
        suggestions = Array.Empty<RawAiSlotSuggestion>();

        if (!AiResponseParser.TryExtractJsonObject(rawContent, out string jsonObject, out errorReason))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonObject);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errorReason = "Root JSON element must be an object containing a 'slots' array.";
                return false;
            }

            if (!root.TryGetProperty("slots", out JsonElement slotsElement) ||
                slotsElement.ValueKind != JsonValueKind.Array)
            {
                errorReason = "JSON object is missing the required 'slots' array.";
                return false;
            }

            var parsed = new List<RawAiSlotSuggestion>();
            int fallbackIndex = 1;

            foreach (JsonElement item in slotsElement.EnumerateArray())
            {
                if (parsed.Count >= MaxParsedSlots)
                {
                    break;
                }

                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? assetId = ReadString(item, "asset_id") ?? ReadString(item, "id");
                if (string.IsNullOrWhiteSpace(assetId))
                {
                    continue;
                }

                int slotIndex = ReadInt(item, "slot_index", fallbackIndex);
                if (slotIndex <= 0)
                {
                    slotIndex = fallbackIndex;
                }

                double durationBeats = ReadDouble(item, "duration_beats", defaultValue: 4.0);
                double sourceIn = ReadDouble(item, "source_in_seconds", defaultValue: 0.0);
                double sourceOut = ReadDouble(item, "source_out_seconds", defaultValue: 0.0);
                string rationale = ReadString(item, "rationale") ?? "Selected by local AI assembly planner.";

                if (rationale.Length > MaxRationaleLength)
                {
                    rationale = rationale[..MaxRationaleLength].TrimEnd() + "...";
                }

                parsed.Add(new RawAiSlotSuggestion(
                    SlotIndex: slotIndex,
                    AssetId: assetId.Trim(),
                    DurationBeats: durationBeats,
                    SourceInSeconds: sourceIn,
                    SourceOutSeconds: sourceOut,
                    Rationale: rationale));

                fallbackIndex++;
            }

            if (parsed.Count == 0)
            {
                errorReason = "The 'slots' array did not contain any valid slot entries with an 'asset_id'.";
                return false;
            }

            suggestions = parsed;
            errorReason = string.Empty;
            return true;
        }
        catch (JsonException ex)
        {
            errorReason = $"Malformed timeline JSON: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Attempts to parse a single-slot JSON response from iterative Module 2 assembly.
    /// Accepts either a flat JSON object or a wrapper object containing a 1+ element "slots" array.
    /// </summary>
    public static bool TryParseSingleSlot(
        string? rawContent,
        string? defaultAssetId,
        double defaultBeats,
        out RawSingleSlotSuggestion? suggestion,
        out string errorReason)
    {
        suggestion = null;

        if (!AiResponseParser.TryExtractJsonObject(rawContent, out string jsonObject, out errorReason))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonObject);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errorReason = "Single-slot JSON root must be an object.";
                return false;
            }

            JsonElement item = root;
            if (root.TryGetProperty("slots", out JsonElement slotsArray) &&
                slotsArray.ValueKind == JsonValueKind.Array &&
                slotsArray.GetArrayLength() > 0 &&
                slotsArray[0].ValueKind == JsonValueKind.Object)
            {
                item = slotsArray[0];
            }

            bool isMatch = ReadBool(item, "match", defaultValue: true);
            string? assetId = ReadString(item, "asset_id") ?? ReadString(item, "id") ?? defaultAssetId;
            if (string.IsNullOrWhiteSpace(assetId))
            {
                errorReason = "Single-slot JSON is missing required 'asset_id'.";
                return false;
            }

            double durationBeats = ReadDouble(item, "duration_beats", defaultValue: defaultBeats);
            double sourceIn = ReadDouble(item, "source_in_seconds", defaultValue: 0.0);
            double sourceOut = ReadDouble(item, "source_out_seconds", defaultValue: 0.0);
            string rationale = ReadString(item, "rationale") ?? "Selected by local AI iterative planner.";

            if (rationale.Length > MaxRationaleLength)
            {
                rationale = rationale[..MaxRationaleLength].TrimEnd() + "...";
            }

            suggestion = new RawSingleSlotSuggestion(
                IsMatch: isMatch,
                AssetId: assetId.Trim(),
                DurationBeats: durationBeats,
                SourceInSeconds: sourceIn,
                SourceOutSeconds: sourceOut,
                Rationale: rationale);

            errorReason = string.Empty;
            return true;
        }
        catch (JsonException ex)
        {
            errorReason = $"Malformed single-slot JSON: {ex.Message}";
            return false;
        }
    }

    private static bool ReadBool(JsonElement obj, string propertyName, bool defaultValue)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop))
        {
            return defaultValue;
        }

        if (prop.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (prop.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            bool.TryParse(prop.GetString()?.Trim(), out bool parsed))
        {
            return parsed;
        }

        return defaultValue;
    }

    private static string? ReadString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? value = prop.GetString()?.Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static int ReadInt(JsonElement obj, string propertyName, int defaultValue)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop))
        {
            return defaultValue;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int intVal))
        {
            return intVal;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return defaultValue;
    }

    private static double ReadDouble(JsonElement obj, string propertyName, double defaultValue)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop))
        {
            return defaultValue;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double num) && double.IsFinite(num))
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            double.TryParse(prop.GetString()?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed))
        {
            return parsed;
        }

        return defaultValue;
    }
}
