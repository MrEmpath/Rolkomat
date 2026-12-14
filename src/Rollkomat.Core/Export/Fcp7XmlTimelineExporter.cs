using System.Text;
using System.Xml;
using System.Xml.Linq;
using Rollkomat.Core.Domain;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Export;

namespace Rollkomat.Core.Export;

/// <summary>
/// Exports a prepared reel timeline to Final Cut Pro 7 / Premiere XML (xmeml v4, .xml)
/// compatible with VEGAS Pro 19 (File -> Import -> Final Cut Pro 7/DaVinci Resolve (*.xml)).
/// Preserves V1 (video &amp; still images), A1 (linked original clip audio muted via &lt;enabled&gt;FALSE&lt;/enabled&gt;
/// when requested), A2 (.mp3 soundtrack), exact resolution/FPS/NTSC, NDF timecode, and Polish Windows paths.
/// </summary>
public sealed class Fcp7XmlTimelineExporter
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Generates the xmeml XML document and writes it atomically to <paramref name="outputFilePath"/>.
    /// </summary>
    public async Task<TimelineExportResult> ExportAsync(
        PreparedTimelineExport prepared,
        string outputFilePath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prepared);

        XDocument document = BuildXmlDocument(prepared, out int exportedClipAudioCount, out bool includedMusic);
        string xmlText = SerializeDocument(document);
        await ExportTimecodeHelper.WriteTextAtomicallyAsync(outputFilePath, xmlText, Utf8NoBom, cancellationToken);

        var warnings = new List<string>(prepared.PreExportWarnings);
        warnings.Add(
            "VEGAS Pro 19 tip: Import via File -> Import -> Final Cut Pro 7/DaVinci Resolve (*.xml). " +
            "Project dimensions and NDF timebase are embedded; fine Pan/Crop adjustments can be polished in VEGAS.");

        string summary =
            $"Exported FCP7/Premiere XML (.xml): {prepared.Slots.Count} video/still event(s), " +
            $"{exportedClipAudioCount} original clip audio event(s) ({(prepared.MuteOriginalClipAudio ? "muted/disabled" : "active")}), " +
            $"{(includedMusic ? "1 .mp3 music track" : "no music track")}.";

        return new TimelineExportResult(
            OutputFilePath: Path.GetFullPath(outputFilePath.Trim()),
            Format: ExportFormat.Xml,
            ExportedSlotCount: prepared.Slots.Count,
            ExportedClipAudioCount: exportedClipAudioCount,
            IncludedMusicTrack: includedMusic,
            TotalDurationSeconds: prepared.TotalTimelineDurationSeconds,
            Warnings: warnings,
            SummaryMessage: summary);
    }

    internal static XDocument BuildXmlDocument(
        PreparedTimelineExport prepared,
        out int exportedClipAudioCount,
        out bool includedMusic)
    {
        long totalSequenceFrames = Math.Max(1L, ExportTimecodeHelper.SecondsToFrames(prepared.TotalTimelineDurationSeconds, prepared.ExactFps));
        var fileIdByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var definedFileIds = new HashSet<string>(StringComparer.Ordinal);
        int nextFileCounter = 1;

        string GetOrCreateFileId(string filePath)
        {
            string key = Path.GetFullPath(filePath.Trim());
            if (!fileIdByPath.TryGetValue(key, out string? existing))
            {
                existing = $"file-{nextFileCounter++}";
                fileIdByPath[key] = existing;
            }

            return existing;
        }

        var videoTrack = new XElement("track");
        var clipAudioTrack = new XElement("track");
        exportedClipAudioCount = 0;

        // Precompute maximum required frame duration per unique source file so reused still images
        // or reused video clips never reference an <out> frame beyond the shared <file><duration>.
        var maxFileDurationFramesByPath = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var hasAudioByPath = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        foreach (PreparedExportSlot slot in prepared.Slots)
        {
            string key = Path.GetFullPath(slot.OriginalSlot.AssetFilePath.Trim());
            long sStart = ExportTimecodeHelper.SecondsToFrames(slot.TimelineStartSeconds, prepared.ExactFps);
            long sEnd = Math.Max(sStart + 1, ExportTimecodeHelper.SecondsToFrames(slot.TimelineEndSeconds, prepared.ExactFps));
            long sSpan = sEnd - sStart;
            long sIn = slot.OriginalSlot.AssetKind == WorkspaceAssetKind.StillImage
                ? 0L
                : ExportTimecodeHelper.SecondsToFrames(slot.SourceInSeconds, prepared.ExactFps);
            long sOut = sIn + sSpan;
            long sourceTotal = ExportTimecodeHelper.SecondsToFrames(slot.SourceTotalDurationSeconds, prepared.ExactFps);
            long requiredFrames = Math.Max(1L, Math.Max(sOut, sourceTotal));

            if (!maxFileDurationFramesByPath.TryGetValue(key, out long currentMax) || requiredFrames > currentMax)
            {
                maxFileDurationFramesByPath[key] = requiredFrames;
            }

            if (slot.OriginalSlot.AssetKind == WorkspaceAssetKind.Video && slot.HasAudioStream)
            {
                hasAudioByPath[key] = true;
            }
        }

        foreach (PreparedExportSlot slot in prepared.Slots)
        {
            string normalizedKey = Path.GetFullPath(slot.OriginalSlot.AssetFilePath.Trim());
            long fileDurationFrames = maxFileDurationFramesByPath[normalizedKey];

            long startFrame = ExportTimecodeHelper.SecondsToFrames(slot.TimelineStartSeconds, prepared.ExactFps);
            long endFrame = Math.Max(startFrame + 1, ExportTimecodeHelper.SecondsToFrames(slot.TimelineEndSeconds, prepared.ExactFps));
            long spanFrames = endFrame - startFrame;

            long inFrame = slot.OriginalSlot.AssetKind == WorkspaceAssetKind.StillImage
                ? 0L
                : ExportTimecodeHelper.SecondsToFrames(slot.SourceInSeconds, prepared.ExactFps);
            long outFrame = Math.Min(fileDurationFrames, inFrame + spanFrames);

            string fileId = GetOrCreateFileId(slot.OriginalSlot.AssetFilePath);
            string videoClipItemId = $"clipitem-v-{slot.ExportIndex}";
            string audioClipItemId = $"clipitem-a-{slot.ExportIndex}";
            bool includeAudioEvent = slot.OriginalSlot.AssetKind == WorkspaceAssetKind.Video && slot.HasAudioStream;

            XElement fileElement = BuildFileElement(
                fileId,
                slot.OriginalSlot.AssetFilePath,
                slot.OriginalSlot.AssetKind == WorkspaceAssetKind.StillImage,
                fileDurationFrames,
                slot.SourceWidth > 0 ? slot.SourceWidth : prepared.TargetWidth,
                slot.SourceHeight > 0 ? slot.SourceHeight : prepared.TargetHeight,
                hasAudioByPath.GetValueOrDefault(normalizedKey),
                slot.AudioChannels,
                slot.AudioSampleRate,
                prepared.NominalTimebase,
                prepared.IsNtsc,
                definedFileIds);

            var videoClipItem = new XElement("clipitem",
                new XAttribute("id", videoClipItemId),
                new XElement("name", slot.OriginalSlot.AssetDisplayName),
                new XElement("enabled", "TRUE"),
                new XElement("duration", fileDurationFrames),
                BuildRateElement(prepared.NominalTimebase, prepared.IsNtsc),
                new XElement("start", startFrame),
                new XElement("end", endFrame),
                new XElement("in", inFrame),
                new XElement("out", outFrame),
                fileElement);

            if (slot.OriginalSlot.AssetKind == WorkspaceAssetKind.StillImage)
            {
                videoClipItem.Add(new XElement("stillframe", "TRUE"));
            }

            if (includeAudioEvent)
            {
                videoClipItem.Add(
                    BuildLinkElement(videoClipItemId, "video", trackIndex: 1, clipIndex: slot.ExportIndex),
                    BuildLinkElement(audioClipItemId, "audio", trackIndex: 1, clipIndex: exportedClipAudioCount + 1));
            }

            videoTrack.Add(videoClipItem);

            if (includeAudioEvent)
            {
                exportedClipAudioCount++;
                var audioClipItem = new XElement("clipitem",
                    new XAttribute("id", audioClipItemId),
                    new XElement("name", slot.OriginalSlot.AssetDisplayName),
                    // Preserve original linked audio on A1 disabled/muted by default so VEGAS editors can unmute any shot in 1 click.
                    new XElement("enabled", prepared.MuteOriginalClipAudio ? "FALSE" : "TRUE"),
                    new XElement("duration", fileDurationFrames),
                    BuildRateElement(prepared.NominalTimebase, prepared.IsNtsc),
                    new XElement("start", startFrame),
                    new XElement("end", endFrame),
                    new XElement("in", inFrame),
                    new XElement("out", outFrame),
                    new XElement("file", new XAttribute("id", fileId)),
                    new XElement("sourcetrack",
                        new XElement("mediatype", "audio"),
                        new XElement("trackindex", 1)),
                    BuildLinkElement(videoClipItemId, "video", trackIndex: 1, clipIndex: slot.ExportIndex),
                    BuildLinkElement(audioClipItemId, "audio", trackIndex: 1, clipIndex: exportedClipAudioCount));

                clipAudioTrack.Add(audioClipItem);
            }
        }

        var audioSection = new XElement("audio",
            new XElement("numOutputChannels", 2),
            new XElement("format",
                new XElement("samplecharacteristics",
                    new XElement("depth", 16),
                    new XElement("samplerate", 48000))));

        if (exportedClipAudioCount > 0)
        {
            audioSection.Add(clipAudioTrack);
        }

        includedMusic = false;
        if (!string.IsNullOrWhiteSpace(prepared.AudioTrackPath) && prepared.AudioPlayDurationSeconds > 0.05)
        {
            long musicInFrame = ExportTimecodeHelper.SecondsToFrames(prepared.AudioStartOffsetSeconds, prepared.ExactFps);
            long musicSpanFrames = Math.Max(1L, ExportTimecodeHelper.SecondsToFrames(prepared.AudioPlayDurationSeconds, prepared.ExactFps));
            long musicTotalFrames = Math.Max(
                musicInFrame + musicSpanFrames,
                ExportTimecodeHelper.SecondsToFrames(prepared.AudioTotalDurationSeconds, prepared.ExactFps));

            string musicFileId = GetOrCreateFileId(prepared.AudioTrackPath);
            XElement musicFileElement = BuildAudioOnlyFileElement(
                musicFileId,
                prepared.AudioTrackPath,
                musicTotalFrames,
                prepared.AudioTrackChannels,
                prepared.AudioTrackSampleRate,
                prepared.NominalTimebase,
                prepared.IsNtsc,
                definedFileIds);

            var musicTrack = new XElement("track",
                new XElement("clipitem",
                    new XAttribute("id", "clipitem-music-1"),
                    new XElement("name", Path.GetFileName(prepared.AudioTrackPath)),
                    new XElement("enabled", "TRUE"),
                    new XElement("duration", musicTotalFrames),
                    BuildRateElement(prepared.NominalTimebase, prepared.IsNtsc),
                    new XElement("start", 0),
                    new XElement("end", musicSpanFrames),
                    new XElement("in", musicInFrame),
                    new XElement("out", musicInFrame + musicSpanFrames),
                    musicFileElement,
                    new XElement("sourcetrack",
                        new XElement("mediatype", "audio"),
                        new XElement("trackindex", 1))));

            audioSection.Add(musicTrack);
            includedMusic = true;
        }

        var sequenceElement = new XElement("sequence",
            new XAttribute("id", "sequence-1"),
            new XElement("name", prepared.ProjectName),
            new XElement("duration", totalSequenceFrames),
            BuildRateElement(prepared.NominalTimebase, prepared.IsNtsc),
            new XElement("timecode",
                BuildRateElement(prepared.NominalTimebase, prepared.IsNtsc),
                new XElement("string", "00:00:00:00"),
                new XElement("frame", 0),
                new XElement("displayformat", "NDF")),
            new XElement("media",
                new XElement("video",
                    new XElement("format",
                        new XElement("samplecharacteristics",
                            BuildRateElement(prepared.NominalTimebase, prepared.IsNtsc),
                            new XElement("width", prepared.TargetWidth),
                            new XElement("height", prepared.TargetHeight),
                            new XElement("anamorphic", "FALSE"),
                            new XElement("pixelaspectratio", "square"),
                            new XElement("fielddominance", "none"))),
                    videoTrack),
                audioSection));

        return new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XDocumentType("xmeml", null, null, null),
            new XElement("xmeml",
                new XAttribute("version", "4"),
                sequenceElement));
    }

    private static XElement BuildRateElement(int timebase, bool isNtsc) =>
        new("rate",
            new XElement("timebase", timebase),
            new XElement("ntsc", isNtsc ? "TRUE" : "FALSE"));

    private static XElement BuildLinkElement(string clipItemId, string mediaType, int trackIndex, int clipIndex) =>
        new("link",
            new XElement("linkclipref", clipItemId),
            new XElement("mediatype", mediaType),
            new XElement("trackindex", trackIndex),
            new XElement("clipindex", clipIndex));

    private static XElement BuildFileElement(
        string fileId,
        string filePath,
        bool isStillImage,
        long durationFrames,
        int width,
        int height,
        bool hasAudio,
        int audioChannels,
        int audioSampleRate,
        int timebase,
        bool isNtsc,
        HashSet<string> definedFileIds)
    {
        if (!definedFileIds.Add(fileId))
        {
            return new XElement("file", new XAttribute("id", fileId));
        }

        var mediaElement = new XElement("media",
            new XElement("video",
                new XElement("samplecharacteristics",
                    BuildRateElement(timebase, isNtsc),
                    new XElement("width", Math.Max(16, width)),
                    new XElement("height", Math.Max(16, height)))));

        if (hasAudio && !isStillImage)
        {
            mediaElement.Add(new XElement("audio",
                new XElement("samplecharacteristics",
                    new XElement("depth", 16),
                    new XElement("samplerate", audioSampleRate > 0 ? audioSampleRate : 48000)),
                new XElement("channelcount", Math.Clamp(audioChannels, 1, 2))));
        }

        var file = new XElement("file",
            new XAttribute("id", fileId),
            new XElement("name", Path.GetFileName(filePath)),
            new XElement("pathurl", ExportTimecodeHelper.ToFileUri(filePath, includeLocalhost: true)),
            BuildRateElement(timebase, isNtsc),
            new XElement("duration", Math.Max(1L, durationFrames)),
            new XElement("timecode",
                BuildRateElement(timebase, isNtsc),
                new XElement("string", "00:00:00:00"),
                new XElement("frame", 0),
                new XElement("displayformat", "NDF")),
            mediaElement);

        return file;
    }

    private static XElement BuildAudioOnlyFileElement(
        string fileId,
        string filePath,
        long durationFrames,
        int audioChannels,
        int audioSampleRate,
        int timebase,
        bool isNtsc,
        HashSet<string> definedFileIds)
    {
        if (!definedFileIds.Add(fileId))
        {
            return new XElement("file", new XAttribute("id", fileId));
        }

        return new XElement("file",
            new XAttribute("id", fileId),
            new XElement("name", Path.GetFileName(filePath)),
            new XElement("pathurl", ExportTimecodeHelper.ToFileUri(filePath, includeLocalhost: true)),
            BuildRateElement(timebase, isNtsc),
            new XElement("duration", Math.Max(1L, durationFrames)),
            new XElement("media",
                new XElement("audio",
                    new XElement("samplecharacteristics",
                        new XElement("depth", 16),
                        new XElement("samplerate", audioSampleRate > 0 ? audioSampleRate : 44100)),
                    new XElement("channelcount", Math.Clamp(audioChannels, 1, 2)))));
    }

    private static string SerializeDocument(XDocument document)
    {
        var settings = new XmlWriterSettings
        {
            Indent = true,
            IndentChars = "  ",
            Encoding = Utf8NoBom,
            OmitXmlDeclaration = false
        };

        using var ms = new MemoryStream();
        using (var writer = XmlWriter.Create(ms, settings))
        {
            document.Save(writer);
        }

        return Utf8NoBom.GetString(ms.ToArray());
    }
}
