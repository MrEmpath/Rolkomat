using System.Globalization;
using System.Text;
using Rollkomat.Core.Domain;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Export;

namespace Rollkomat.Core.Export;

/// <summary>
/// Exports a prepared reel timeline into the native 30-column VEGAS Pro Text EDL (.txt) format
/// opened directly inside VEGAS Pro 19 via File -> Open.
/// Natively preserves full Windows paths with Polish diacritics, still images, muted original clip audio
/// (via SustainGain=0.000000 on Track 1), and the active .mp3 soundtrack (Track 2).
/// </summary>
public sealed class VegasTextEdlTimelineExporter
{
    // Emit UTF-8 WITHOUT BOM: VEGAS Pro 19's Text EDL parser does not strip UTF-8 BOM bytes (EF BB BF),
    // which otherwise corrupts column 1 into "ď»ż\"ID\"" and fails import with "Unable to parse line #1".
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private const string HeaderRow =
        "\"ID\";\"Track\";\"StartTime\";\"Length\";\"PlayRate\";\"Locked\";\"Normalized\";\"StretchMethod\";" +
        "\"Looped\";\"OnRuler\";\"MediaType\";\"FileName\";\"Stream\";\"StreamStart\";\"StreamLength\";" +
        "\"FadeTimeIn\";\"FadeTimeOut\";\"SustainGain\";\"CurveIn\";\"GainIn\";\"CurveOut\";\"GainOut\";" +
        "\"Layer\";\"Color\";\"CurveInR\";\"CurveOutR\";\"PlayPitch\";\"LockPitch\";\"FirstChannel\";\"Channels\"";

    /// <summary>
    /// Generates the native VEGAS Pro Text EDL document and writes it atomically to <paramref name="outputFilePath"/>.
    /// </summary>
    public async Task<TimelineExportResult> ExportAsync(
        PreparedTimelineExport prepared,
        string outputFilePath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prepared);

        string content = BuildVegasTextEdl(prepared, out int exportedClipAudioCount, out bool includedMusic, out int musicTrackIndex);
        await ExportTimecodeHelper.WriteTextAtomicallyAsync(outputFilePath, content, Utf8NoBom, cancellationToken);

        var warnings = new List<string>(prepared.PreExportWarnings);
        warnings.Add(
            $"VEGAS Pro 19 tip: Open directly via File -> Open -> select '{Path.GetFileName(outputFilePath)}' (VEGAS Edit Decision List *.txt). " +
            $"Set VEGAS Project Properties to {prepared.TargetWidth}x{prepared.TargetHeight} @ {ReelFormatCatalog.GetFrameRateDisplayName(prepared.FrameRate)} if prompted.");

        string summary =
            $"Exported native VEGAS Pro Text EDL (.txt): {prepared.Slots.Count} video/still event(s) on Track 0, " +
            $"{exportedClipAudioCount} clip audio event(s) on Track 1 (SustainGain={(prepared.MuteOriginalClipAudio ? "0.0" : "1.0")}), " +
            $"{(includedMusic ? $"1 .mp3 soundtrack on Track {musicTrackIndex}" : "no music track")}.";

        return new TimelineExportResult(
            OutputFilePath: Path.GetFullPath(outputFilePath.Trim()),
            Format: ExportFormat.VegasTextEdl,
            ExportedSlotCount: prepared.Slots.Count,
            ExportedClipAudioCount: exportedClipAudioCount,
            IncludedMusicTrack: includedMusic,
            TotalDurationSeconds: prepared.TotalTimelineDurationSeconds,
            Warnings: warnings,
            SummaryMessage: summary);
    }

    internal static string BuildVegasTextEdl(
        PreparedTimelineExport prepared,
        out int exportedClipAudioCount,
        out bool includedMusic,
        out int musicTrackIndex)
    {
        var sb = new StringBuilder();
        sb.AppendLine(HeaderRow);

        int eventId = 1;
        exportedClipAudioCount = 0;
        musicTrackIndex = -1;

        // Track 0: Video & Still Images (V1)
        foreach (PreparedExportSlot slot in prepared.Slots)
        {
            double startMs = slot.TimelineStartSeconds * 1000.0;
            double lengthMs = slot.EventDurationSeconds * 1000.0;
            bool isStill = slot.OriginalSlot.AssetKind == WorkspaceAssetKind.StillImage;
            double streamStartMs = isStill ? 0.0 : slot.SourceInSeconds * 1000.0;
            double streamLengthMs = isStill
                ? lengthMs
                : ComputeStreamLengthMs(slot.SourceTotalDurationSeconds, streamStartMs, lengthMs);

            AppendEventRow(
                sb,
                id: eventId++,
                trackIndex: 0,
                startTimeMs: startMs,
                lengthMs: lengthMs,
                mediaType: "VIDEO",
                filePath: slot.OriginalSlot.AssetFilePath,
                streamStartMs: streamStartMs,
                streamLengthMs: streamLengthMs,
                sustainGain: 1.0);
        }

        // Track 1: Linked Original Clip Audio (A1 — muted via SustainGain=0.0 when requested, never stripped)
        double clipAudioGain = prepared.MuteOriginalClipAudio ? 0.0 : 1.0;
        foreach (PreparedExportSlot slot in prepared.Slots)
        {
            if (slot.OriginalSlot.AssetKind != WorkspaceAssetKind.Video || !slot.HasAudioStream)
            {
                continue;
            }

            exportedClipAudioCount++;
            double startMs = slot.TimelineStartSeconds * 1000.0;
            double lengthMs = slot.EventDurationSeconds * 1000.0;
            double streamStartMs = slot.SourceInSeconds * 1000.0;
            double streamLengthMs = ComputeStreamLengthMs(slot.SourceTotalDurationSeconds, streamStartMs, lengthMs);

            AppendEventRow(
                sb,
                id: eventId++,
                trackIndex: 1,
                startTimeMs: startMs,
                lengthMs: lengthMs,
                mediaType: "AUDIO",
                filePath: slot.OriginalSlot.AssetFilePath,
                streamStartMs: streamStartMs,
                streamLengthMs: streamLengthMs,
                sustainGain: clipAudioGain);
        }

        // Track 2 (or Track 1 if no video clips had audio): Active .mp3 Music Soundtrack (A2)
        includedMusic = false;
        if (!string.IsNullOrWhiteSpace(prepared.AudioTrackPath) && prepared.AudioPlayDurationSeconds > 0.05)
        {
            musicTrackIndex = exportedClipAudioCount > 0 ? 2 : 1;
            double musicStartMs = prepared.AudioStartOffsetSeconds * 1000.0;
            double musicLenMs = prepared.AudioPlayDurationSeconds * 1000.0;
            double musicStreamLengthMs = ComputeStreamLengthMs(prepared.AudioTotalDurationSeconds, musicStartMs, musicLenMs);

            AppendEventRow(
                sb,
                id: eventId++,
                trackIndex: musicTrackIndex,
                startTimeMs: 0.0,
                lengthMs: musicLenMs,
                mediaType: "AUDIO",
                filePath: prepared.AudioTrackPath,
                streamStartMs: musicStartMs,
                streamLengthMs: musicStreamLengthMs,
                sustainGain: 1.0);

            includedMusic = true;
        }

        return sb.ToString();
    }

    /// <summary>
    /// Native VEGAS Pro 19 Text EDL sets StreamLength to the remaining source duration from StreamStart to EOF
    /// (allowing timeline handles to extend cleanly inside VEGAS), falling back to the event length if unknown.
    /// </summary>
    private static double ComputeStreamLengthMs(double totalSourceSeconds, double streamStartMs, double eventLengthMs)
    {
        if (!double.IsFinite(totalSourceSeconds) || totalSourceSeconds <= 0.0)
        {
            return eventLengthMs;
        }

        double remainingMs = (totalSourceSeconds * 1000.0) - Math.Max(0.0, streamStartMs);
        return Math.Max(eventLengthMs, remainingMs);
    }

    private static void AppendEventRow(
        StringBuilder sb,
        int id,
        int trackIndex,
        double startTimeMs,
        double lengthMs,
        string mediaType,
        string filePath,
        double streamStartMs,
        double streamLengthMs,
        double sustainGain)
    {
        string escapedPath = Path.GetFullPath(filePath.Trim()).Replace("\"", "\"\"");

        // Column values match native VEGAS Pro 19 EDL Text export:
        // OnRuler=FALSE, CurveIn/CurveOut/CurveInR/CurveOutR=1, and FirstChannel/Channels=0; 0 (default stream channels).
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "{0}; {1}; {2:0.0000}; {3:0.0000}; 1.000000; FALSE; FALSE; 0; FALSE; FALSE; {4}; \"{5}\"; 0; {6:0.0000}; {7:0.0000}; 0.0000; 0.0000; {8:0.000000}; 1; 0.000000; 1; 0.000000; 0; -1; 1; 1; 0.000000; FALSE; 0; 0",
            id,
            trackIndex,
            Math.Max(0.0, startTimeMs),
            Math.Max(1.0, lengthMs),
            mediaType,
            escapedPath,
            Math.Max(0.0, streamStartMs),
            Math.Max(1.0, streamLengthMs),
            Math.Clamp(sustainGain, 0.0, 1.0)));
    }
}
