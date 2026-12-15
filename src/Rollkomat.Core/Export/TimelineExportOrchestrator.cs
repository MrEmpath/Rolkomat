using Rollkomat.Core.Assembly;
using Rollkomat.Core.Domain;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Export;
using Rollkomat.Core.Media;
using Rollkomat.Core.Validation;

namespace Rollkomat.Core.Export;

/// <summary>
/// Orchestrates VEGAS Pro 19 timeline export across all 4 interchange formats (FCP7 XML, VEGAS Text EDL,
/// CMX 3600 EDL, and external-link AAF): defensive validation -> overflow filtering -> cached read-only
/// FFprobe audio-stream &amp; duration inspection -> strict short-clip bounds clamping -> format dispatch.
/// </summary>
public sealed class TimelineExportOrchestrator
{
    private readonly TimelineExportValidator _validator;
    private readonly IExportMediaProbeService _mediaProbe;
    private readonly Fcp7XmlTimelineExporter _xmlExporter;
    private readonly VegasTextEdlTimelineExporter _vegasTextEdlExporter;
    private readonly Cmx3600EdlTimelineExporter _cmxEdlExporter;
    private readonly AafTimelineExporter _aafExporter;

    public TimelineExportOrchestrator(
        TimelineExportValidator validator,
        IExportMediaProbeService mediaProbe,
        Fcp7XmlTimelineExporter xmlExporter,
        VegasTextEdlTimelineExporter vegasTextEdlExporter,
        Cmx3600EdlTimelineExporter cmxEdlExporter,
        AafTimelineExporter aafExporter)
    {
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        _mediaProbe = mediaProbe ?? throw new ArgumentNullException(nameof(mediaProbe));
        _xmlExporter = xmlExporter ?? throw new ArgumentNullException(nameof(xmlExporter));
        _vegasTextEdlExporter = vegasTextEdlExporter ?? throw new ArgumentNullException(nameof(vegasTextEdlExporter));
        _cmxEdlExporter = cmxEdlExporter ?? throw new ArgumentNullException(nameof(cmxEdlExporter));
        _aafExporter = aafExporter ?? throw new ArgumentNullException(nameof(aafExporter));
    }

    /// <summary>
    /// Validates, probes read-only media streams, prepares clamped events, and writes the VEGAS Pro 19 export file.
    /// </summary>
    public async Task<TimelineExportResult> ExportAsync(
        TimelineExportRequest request,
        IProgress<ReelOperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        ValidationResult validation = _validator.Validate(request, requireExistingSourceFiles: true);
        if (!validation.IsValid)
        {
            throw new ArgumentException(string.Join(" ", validation.Errors), nameof(request));
        }

        progress?.Report(new ReelOperationProgress(5.0, "Preparing timeline slots and verifying source media (read-only)..."));

        double exactFps = ReelFormatCatalog.ToFramesPerSecond(request.FrameRate);
        (int nominalTimebase, bool isNtsc, _, _) = ExportTimecodeHelper.GetRateDescriptor(request.FrameRate);
        (int targetWidth, int targetHeight) = ReelFormatCatalog.GetTargetDimensions(request.ResolutionPreset, request.Orientation);

        IReadOnlyList<TimelineSlot> selectedSlots = request.IncludeOverflowSlots
            ? request.TimelineSlots
            : BeatGridCalculator.RecalculateContiguousTimeline(
                request.TimelineSlots.Where(s => !s.IsOverflow).ToArray(),
                exactFps,
                targetDurationSeconds: double.MaxValue);

        var warnings = new List<string>();
        var probeCache = new Dictionary<string, ExportMediaProbeInfo>(StringComparer.OrdinalIgnoreCase);

        // Probe each unique source asset read-only via FFprobe once to detect real audio streams and actual duration.
        string[] uniquePaths = selectedSlots
            .Select(s => Path.GetFullPath(s.AssetFilePath.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        for (int i = 0; i < uniquePaths.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = uniquePaths[i];
            WorkspaceAssetKind kind = selectedSlots.First(s =>
                string.Equals(Path.GetFullPath(s.AssetFilePath.Trim()), path, StringComparison.OrdinalIgnoreCase)).AssetKind;

            double pct = 10.0 + ((double)i / Math.Max(1, uniquePaths.Length)) * 55.0;
            progress?.Report(new ReelOperationProgress(
                Math.Round(pct, 1),
                $"Probing source media ({i + 1}/{uniquePaths.Length}): {Path.GetFileName(path)}..."));

            ExportMediaProbeInfo info = await _mediaProbe.ProbeAssetAsync(
                path,
                kind,
                targetWidth,
                targetHeight,
                exactFps,
                cancellationToken);
            probeCache[path] = info;
        }

        // Probe optional .mp3 music track read-only.
        string? normalizedAudioPath = string.IsNullOrWhiteSpace(request.AudioTrackPath)
            ? null
            : Path.GetFullPath(request.AudioTrackPath.Trim());
        ExportMediaProbeInfo? musicProbe = null;
        if (normalizedAudioPath is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new ReelOperationProgress(70.0, $"Inspecting .mp3 music track '{Path.GetFileName(normalizedAudioPath)}'..."));
            musicProbe = await _mediaProbe.ProbeAudioTrackAsync(normalizedAudioPath, cancellationToken);
        }

        // Build PreparedExportSlots enforcing strict non-out-of-bounds clamping for short clips.
        var preparedSlots = new List<PreparedExportSlot>(selectedSlots.Count);
        double maxTimelineEnd = 0.0;

        for (int i = 0; i < selectedSlots.Count; i++)
        {
            TimelineSlot slot = selectedSlots[i];
            string key = Path.GetFullPath(slot.AssetFilePath.Trim());
            ExportMediaProbeInfo probe = probeCache[key];

            double slotStart = Math.Max(0.0, slot.TimelineStartSeconds);
            double slotEnd = Math.Max(slotStart + 0.05, slot.TimelineEndSeconds);
            double slotDuration = slotEnd - slotStart;

            double clampedTimelineEnd = slotEnd;
            double srcIn = 0.0;
            double srcOut = slotDuration;
            double sourceTotalDuration = slotDuration;
            bool wasClamped = false;

            if (slot.AssetKind == WorkspaceAssetKind.Video)
            {
                double actualDuration = probe.ActualDurationSeconds > 0.05
                    ? probe.ActualDurationSeconds
                    : Math.Max(0.1, slot.SourceOutSeconds);

                sourceTotalDuration = actualDuration;
                srcIn = Math.Clamp(slot.SourceInSeconds, 0.0, Math.Max(0.0, actualDuration - 0.05));
                double maxAvailableFromIn = Math.Max(0.05, actualDuration - srcIn);

                // Always clamp BOTH timeline event end and SourceOut to maxAvailableFromIn so even sub-50ms
                // rounding differences never push XML/VEGAS EDL/AAF past the physical EOF of the clip.
                double effectiveDuration = Math.Min(slotDuration, maxAvailableFromIn);
                srcOut = Math.Round(Math.Min(actualDuration, srcIn + effectiveDuration), 3);
                clampedTimelineEnd = Math.Round(slotStart + effectiveDuration, 3);

                if (slotDuration > maxAvailableFromIn + 0.05)
                {
                    wasClamped = true;
                    warnings.Add(
                        $"Slot #{i + 1} ('{slot.AssetDisplayName}'): clip duration ({actualDuration:0.##}s from {srcIn:0.##}s) is shorter than the {slotDuration:0.##}s beat slot; clamped cleanly to {maxAvailableFromIn:0.##}s (leaving a beat-aligned gap before the next shot) to prevent media-out-of-bounds errors in VEGAS Pro 19.");
                }
            }

            if (slotEnd > maxTimelineEnd)
            {
                maxTimelineEnd = slotEnd;
            }

            preparedSlots.Add(new PreparedExportSlot(
                ExportIndex: i + 1,
                OriginalSlot: slot,
                TimelineStartSeconds: Math.Round(slotStart, 3),
                TimelineEndSeconds: Math.Round(clampedTimelineEnd, 3),
                SlotEndSeconds: Math.Round(slotEnd, 3),
                SourceInSeconds: Math.Round(srcIn, 3),
                SourceOutSeconds: Math.Round(srcOut, 3),
                HasAudioStream: slot.AssetKind == WorkspaceAssetKind.Video && probe.HasAudioStream,
                AudioChannels: probe.AudioChannels,
                AudioSampleRate: probe.AudioSampleRate,
                SourceWidth: probe.Width,
                SourceHeight: probe.Height,
                SourceFps: probe.SourceFps,
                SourceTotalDurationSeconds: Math.Round(sourceTotalDuration, 3),
                WasClampedToClipLength: wasClamped));
        }

        double audioPlayDuration = 0.0;
        double audioTotalDuration = musicProbe?.ActualDurationSeconds ?? 0.0;
        if (musicProbe is not null)
        {
            double remainingAudio = Math.Max(0.0, musicProbe.ActualDurationSeconds - request.AudioStartOffsetSeconds);
            if (remainingAudio <= 0.05)
            {
                warnings.Add(
                    $"Audio Start ({request.AudioStartOffsetSeconds:0.##}s) reaches or exceeds the .mp3 duration ({musicProbe.ActualDurationSeconds:0.##}s); music track omitted from export.");
            }
            else
            {
                audioPlayDuration = Math.Round(Math.Min(maxTimelineEnd, remainingAudio), 3);
                if (remainingAudio < maxTimelineEnd - 0.25)
                {
                    warnings.Add(
                        $"Music track ends at {audioPlayDuration:0.##}s while timeline ends at {maxTimelineEnd:0.##}s (trailing silence preserved).");
                }
            }
        }

        var prepared = new PreparedTimelineExport(
            ProjectName: request.ProjectName.Trim(),
            TargetWidth: targetWidth,
            TargetHeight: targetHeight,
            FrameRate: request.FrameRate,
            ExactFps: exactFps,
            NominalTimebase: nominalTimebase,
            IsNtsc: isNtsc,
            MuteOriginalClipAudio: request.MuteOriginalClipAudio,
            Slots: preparedSlots,
            AudioTrackPath: audioPlayDuration > 0.05 ? normalizedAudioPath : null,
            AudioStartOffsetSeconds: Math.Round(request.AudioStartOffsetSeconds, 3),
            AudioPlayDurationSeconds: audioPlayDuration,
            AudioTotalDurationSeconds: Math.Round(audioTotalDuration, 3),
            AudioTrackChannels: musicProbe?.AudioChannels ?? 2,
            AudioTrackSampleRate: musicProbe?.AudioSampleRate ?? 44100,
            TotalTimelineDurationSeconds: Math.Round(maxTimelineEnd, 3),
            PreExportWarnings: warnings);

        progress?.Report(new ReelOperationProgress(82.0, $"Writing {ExportFormatCatalog.GetDisplayName(request.Format)}..."));

        TimelineExportResult result = request.Format switch
        {
            ExportFormat.Xml => await _xmlExporter.ExportAsync(prepared, request.OutputFilePath, cancellationToken),
            ExportFormat.VegasTextEdl => await _vegasTextEdlExporter.ExportAsync(prepared, request.OutputFilePath, cancellationToken),
            ExportFormat.Edl => await _cmxEdlExporter.ExportAsync(prepared, request.OutputFilePath, cancellationToken),
            ExportFormat.Aaf => await _aafExporter.ExportAsync(prepared, request.OutputFilePath, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(request), $"Unsupported export format: {request.Format}")
        };

        progress?.Report(new ReelOperationProgress(100.0, result.SummaryMessage));
        return result;
    }
}
