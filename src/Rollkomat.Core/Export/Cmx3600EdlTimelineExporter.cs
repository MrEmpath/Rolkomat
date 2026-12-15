using System.Globalization;
using System.Text;
using Rollkomat.Core.Domain;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Export;

namespace Rollkomat.Core.Export;

/// <summary>
/// Exports a prepared reel timeline to standard CMX 3600 Edit Decision List (.edl) text format
/// using pure Non-Drop-Frame (NDF) timecodes, paired with explicit format-limitation advisories
/// regarding still images, non-ASCII paths, and multi-track muted audio in VEGAS Pro 19.
/// </summary>
public sealed class Cmx3600EdlTimelineExporter
{
    private const int MaxCmx3600Events = 999;
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Generates the CMX 3600 EDL text and writes it atomically to <paramref name="outputFilePath"/>.
    /// </summary>
    public async Task<TimelineExportResult> ExportAsync(
        PreparedTimelineExport prepared,
        string outputFilePath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prepared);

        var warnings = new List<string>(prepared.PreExportWarnings);
        string edlText = BuildCmx3600Edl(prepared, warnings, out int exportedSlots, out bool includedMusicNote);

        await ExportTimecodeHelper.WriteTextAtomicallyAsync(outputFilePath, edlText, Utf8NoBom, cancellationToken);

        string summary =
            $"Exported CMX 3600 EDL (.edl): {exportedSlots} video cut event(s) (NDF @ {ReelFormatCatalog.GetFrameRateDisplayName(prepared.FrameRate)}). " +
            $"See {warnings.Count} format note(s) for VEGAS Pro 19 compatibility.";

        return new TimelineExportResult(
            OutputFilePath: Path.GetFullPath(outputFilePath.Trim()),
            Format: ExportFormat.Edl,
            ExportedSlotCount: exportedSlots,
            ExportedClipAudioCount: 0,
            IncludedMusicTrack: includedMusicNote,
            TotalDurationSeconds: prepared.TotalTimelineDurationSeconds,
            Warnings: warnings,
            SummaryMessage: summary);
    }

    internal static string BuildCmx3600Edl(
        PreparedTimelineExport prepared,
        List<string> warnings,
        out int exportedSlots,
        out bool includedMusicEvent)
    {
        var sb = new StringBuilder();
        string safeTitle = SanitizeAsciiTitle(prepared.ProjectName);
        sb.AppendLine($"TITLE: {safeTitle}");
        sb.AppendLine("FCM: NON-DROP FRAME");
        sb.AppendLine();

        bool hasStillImages = false;
        bool hasNonAsciiPaths = false;
        bool hasClipAudio = false;

        int maxSlots = Math.Min(prepared.Slots.Count, MaxCmx3600Events);
        if (prepared.Slots.Count > MaxCmx3600Events)
        {
            warnings.Add($"CMX 3600 EDL supports at most {MaxCmx3600Events} events; truncated {prepared.Slots.Count - MaxCmx3600Events} trailing slot(s).");
        }

        int eventNumber = 1;
        exportedSlots = 0;

        for (int i = 0; i < maxSlots; i++)
        {
            PreparedExportSlot slot = prepared.Slots[i];
            exportedSlots++;

            if (slot.OriginalSlot.AssetKind == WorkspaceAssetKind.StillImage)
            {
                hasStillImages = true;
            }

            if (slot.HasAudioStream)
            {
                hasClipAudio = true;
            }

            if (ExportTimecodeHelper.ContainsNonAscii(slot.OriginalSlot.AssetFilePath))
            {
                hasNonAsciiPaths = true;
            }

            string reelName = BuildEightCharReelName(slot.OriginalSlot.AssetKind, i + 1);

            // Derive source out directly from exact frame span so (srcOut - srcIn) == (recOut - recIn)
            // without 1-frame rounding drift in strict CMX 3600 parsers.
            long recInFrames = ExportTimecodeHelper.SecondsToFrames(slot.TimelineStartSeconds, prepared.ExactFps);
            long recOutFrames = Math.Max(recInFrames + 1, ExportTimecodeHelper.SecondsToFrames(slot.TimelineEndSeconds, prepared.ExactFps));
            long spanFrames = recOutFrames - recInFrames;

            long srcInFrames = slot.OriginalSlot.AssetKind == WorkspaceAssetKind.StillImage
                ? 0L
                : ExportTimecodeHelper.SecondsToFrames(slot.SourceInSeconds, prepared.ExactFps);

            if (slot.OriginalSlot.AssetKind == WorkspaceAssetKind.Video && slot.SourceTotalDurationSeconds > 0.0)
            {
                long sourceTotalFrames = Math.Max(1L, ExportTimecodeHelper.SecondsToFrames(slot.SourceTotalDurationSeconds, prepared.ExactFps));
                if (srcInFrames + spanFrames > sourceTotalFrames)
                {
                    spanFrames = Math.Max(1L, sourceTotalFrames - srcInFrames);
                    recOutFrames = recInFrames + spanFrames;
                }
            }

            long srcOutFrames = srcInFrames + spanFrames;

            string srcIn = ExportTimecodeHelper.FormatNdfTimecodeFromFrames(srcInFrames, prepared.FrameRate);
            string srcOut = ExportTimecodeHelper.FormatNdfTimecodeFromFrames(srcOutFrames, prepared.FrameRate);
            string recIn = ExportTimecodeHelper.FormatNdfTimecodeFromFrames(recInFrames, prepared.FrameRate);
            string recOut = ExportTimecodeHelper.FormatNdfTimecodeFromFrames(recOutFrames, prepared.FrameRate);

            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "{0:D3}  {1,-8} V     C        {2} {3} {4} {5}",
                eventNumber++,
                reelName,
                srcIn,
                srcOut,
                recIn,
                recOut));

            sb.AppendLine($"* FROM CLIP NAME: {slot.OriginalSlot.AssetDisplayName}");
            sb.AppendLine($"* SOURCE FILE: {Path.GetFullPath(slot.OriginalSlot.AssetFilePath.Trim())}");
            if (slot.OriginalSlot.AssetKind == WorkspaceAssetKind.StillImage)
            {
                sb.AppendLine("* NOTE: STILL IMAGE EVENT");
            }

            sb.AppendLine();
        }

        includedMusicEvent = false;
        if (!string.IsNullOrWhiteSpace(prepared.AudioTrackPath) &&
            prepared.AudioPlayDurationSeconds > 0.05 &&
            eventNumber <= MaxCmx3600Events)
        {
            if (ExportTimecodeHelper.ContainsNonAscii(prepared.AudioTrackPath))
            {
                hasNonAsciiPaths = true;
            }

            long musicSpanFrames = Math.Max(1L, ExportTimecodeHelper.SecondsToFrames(prepared.AudioPlayDurationSeconds, prepared.ExactFps));
            long musicSrcInFrames = ExportTimecodeHelper.SecondsToFrames(prepared.AudioStartOffsetSeconds, prepared.ExactFps);
            long musicSrcOutFrames = musicSrcInFrames + musicSpanFrames;

            string srcIn = ExportTimecodeHelper.FormatNdfTimecodeFromFrames(musicSrcInFrames, prepared.FrameRate);
            string srcOut = ExportTimecodeHelper.FormatNdfTimecodeFromFrames(musicSrcOutFrames, prepared.FrameRate);
            string recIn = ExportTimecodeHelper.FormatNdfTimecodeFromFrames(0L, prepared.FrameRate);
            string recOut = ExportTimecodeHelper.FormatNdfTimecodeFromFrames(musicSpanFrames, prepared.FrameRate);

            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "{0:D3}  MUS001   AA    C        {1} {2} {3} {4}",
                eventNumber,
                srcIn,
                srcOut,
                recIn,
                recOut));
            sb.AppendLine($"* FROM CLIP NAME: {Path.GetFileName(prepared.AudioTrackPath)}");
            sb.AppendLine($"* SOURCE FILE: {Path.GetFullPath(prepared.AudioTrackPath.Trim())}");
            sb.AppendLine();
            includedMusicEvent = true;
        }

        // Emit explicit, transparent format-limitation advisories for VEGAS Pro 19 users.
        if (hasStillImages)
        {
            warnings.Add(
                "CMX 3600 limitation: Timeline contains still image(s) (.jpg/.png/.bmp). Classic CMX 3600 EDL has limited still-image support in NLEs — use 'FCP7 XML (.xml)' or 'VEGAS Pro Text EDL (.txt)' for full fidelity.");
        }

        if (hasNonAsciiPaths)
        {
            warnings.Add(
                "CMX 3600 limitation: One or more media paths contain non-ASCII (e.g. Polish) characters. Some legacy CMX 3600 parsers do not support UTF-8 paths — use 'FCP7 XML (.xml)' or 'VEGAS Pro Text EDL (.txt)' for guaranteed Polish path handling.");
        }

        if (hasClipAudio && prepared.MuteOriginalClipAudio)
        {
            warnings.Add(
                "CMX 3600 limitation: Classic CMX 3600 cannot encode muted-but-linked original clip audio tracks alongside a separate music track. Export to 'FCP7 XML (.xml)', 'VEGAS Pro Text EDL (.txt)', or 'AAF (.aaf)' to preserve muted original clip audio tracks.");
        }

        return sb.ToString();
    }

    private static string BuildEightCharReelName(WorkspaceAssetKind kind, int index)
    {
        string prefix = kind == WorkspaceAssetKind.StillImage ? "IMG" : "AX";
        return $"{prefix}{index:D4}";
    }

    private static string SanitizeAsciiTitle(string rawTitle)
    {
        var sb = new StringBuilder();
        foreach (char ch in rawTitle.Trim())
        {
            if (ch is >= ' ' and <= '~')
            {
                sb.Append(char.ToUpperInvariant(ch));
            }
            else
            {
                sb.Append('_');
            }

            if (sb.Length >= 64)
            {
                break;
            }
        }

        return sb.Length > 0 ? sb.ToString() : "ROLLKOMAT_REEL";
    }
}
