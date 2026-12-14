using System.Text.Json;
using Rollkomat.Core.Domain.Scanning;

namespace Rollkomat.Core.Scanning;

/// <summary>
/// Safely reads, validates, and sanitizes Module 1 sidecar JSON files (&lt;clip&gt;.rollkomat.json)
/// strictly read-only so malformed or partially hand-edited files can never cause NullReferenceExceptions.
/// </summary>
public sealed class SidecarJsonReader
{
    private static readonly JsonSerializerOptions DeserializerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Attempts to read and validate a clip sidecar document from disk without throwing on malformed JSON.
    /// </summary>
    public bool TryRead(string sidecarFilePath, out ClipSidecarDocument? document, out string errorReason)
    {
        document = null;
        if (string.IsNullOrWhiteSpace(sidecarFilePath))
        {
            errorReason = "Sidecar file path is empty.";
            return false;
        }

        if (!File.Exists(sidecarFilePath))
        {
            errorReason = "Sidecar file does not exist.";
            return false;
        }

        try
        {
            string json = File.ReadAllText(sidecarFilePath);
            if (string.IsNullOrWhiteSpace(json))
            {
                errorReason = "Sidecar JSON file is empty.";
                return false;
            }

            ClipSidecarDocument? parsed = JsonSerializer.Deserialize<ClipSidecarDocument>(json, DeserializerOptions);
            if (parsed is null || parsed.TechnicalMetadata is null)
            {
                errorReason = "Sidecar JSON is missing required technical metadata.";
                return false;
            }

            VideoTechnicalMetadata meta = parsed.TechnicalMetadata;
            if (!double.IsFinite(meta.DurationSeconds) || meta.DurationSeconds <= 0.0 ||
                !double.IsFinite(meta.Fps) || meta.Fps <= 0.0 || meta.Fps > 240.0 ||
                meta.Width <= 0 || meta.Height <= 0 || meta.TotalFrames < 0)
            {
                errorReason = "Sidecar technical metadata contains invalid numeric dimensions, FPS, or duration.";
                return false;
            }

            if (parsed.Frames is null)
            {
                errorReason = "Sidecar JSON is missing the 'frames' collection.";
                return false;
            }

            var sanitizedFrames = new List<FrameAnalysisEntry>(parsed.Frames.Count);
            for (int i = 0; i < parsed.Frames.Count; i++)
            {
                FrameAnalysisEntry? frame = parsed.Frames[i];
                if (frame is null)
                {
                    errorReason = $"Sidecar JSON contains a null entry at frames[{i}].";
                    return false;
                }

                if (!double.IsFinite(frame.TimestampSeconds) || frame.TimestampSeconds < 0.0 || frame.FrameNumber < 0)
                {
                    errorReason = $"Sidecar JSON contains an invalid timestamp or frame number at frames[{i}].";
                    return false;
                }

                sanitizedFrames.Add(frame with
                {
                    Timecode = string.IsNullOrWhiteSpace(frame.Timecode) ? "00:00:00:00" : frame.Timecode.Trim(),
                    VisualDescription = frame.VisualDescription?.Trim() ?? string.Empty,
                    EditorNotes = frame.EditorNotes?.Trim() ?? string.Empty,
                    SharpnessScore = Math.Clamp(frame.SharpnessScore, 1, 5),
                    MotionLevel = string.IsNullOrWhiteSpace(frame.MotionLevel) ? "medium" : frame.MotionLevel.Trim()
                });
            }

            IReadOnlyList<string> sanitizedTags = parsed.Tags is null
                ? Array.Empty<string>()
                : parsed.Tags
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Select(t => t.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

            VideoTechnicalMetadata sanitizedMeta = meta with
            {
                Codec = string.IsNullOrWhiteSpace(meta.Codec) ? "unknown" : meta.Codec.Trim()
            };

            document = parsed with
            {
                SchemaVersion = string.IsNullOrWhiteSpace(parsed.SchemaVersion) ? ClipSidecarDocument.CurrentSchemaVersion : parsed.SchemaVersion.Trim(),
                SourceFileName = parsed.SourceFileName?.Trim() ?? string.Empty,
                UserPrompt = parsed.UserPrompt?.Trim() ?? string.Empty,
                ModelId = parsed.ModelId?.Trim() ?? string.Empty,
                TechnicalMetadata = sanitizedMeta,
                ClipSummary = parsed.ClipSummary?.Trim() ?? string.Empty,
                OverallEditorNotes = parsed.OverallEditorNotes?.Trim() ?? string.Empty,
                Tags = sanitizedTags,
                Frames = sanitizedFrames
            };

            errorReason = string.Empty;
            return true;
        }
        catch (JsonException ex)
        {
            errorReason = $"Malformed sidecar JSON: {ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            errorReason = $"Could not read sidecar file: {ex.Message}";
            return false;
        }
    }
}
