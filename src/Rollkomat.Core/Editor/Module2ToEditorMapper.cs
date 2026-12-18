using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Editor;
using Rollkomat.Core.Validation;

namespace Rollkomat.Core.Editor;

/// <summary>
/// Read-only technical metadata summary supplied optionally during one-way Module 2 -> Module 3 handoff.
/// </summary>
public sealed record EditorSourceMediaMetadata(
    double DurationSeconds,
    bool HasAudioStream,
    int Width = 0,
    int Height = 0,
    double Fps = 0.0,
    string VideoCodec = "");

/// <summary>
/// Performs strictly one-way conversion from a Module 2 <see cref="ReelProjectDocument"/>
/// into an independent Module 3 <see cref="EditorTimelineDocument"/> without mutating or syncing back to Module 2.
/// </summary>
public static class Module2ToEditorMapper
{
    /// <summary>
    /// Builds a multi-track Module 3 timeline (T1 Text, V1 Video/Stills, A1 Linked Clip Audio, A2 Music Track)
    /// and copies Module 2's beat grid metadata as a read-only snapping reference.
    /// </summary>
    public static EditorTimelineDocument MapFromModule2(
        ReelProjectDocument module2Project,
        IReadOnlyDictionary<string, EditorSourceMediaMetadata>? mediaMetadataByPath = null,
        bool defaultSnapToBeats = true,
        bool defaultRippleEdit = false)
    {
        ArgumentNullException.ThrowIfNull(module2Project);

        const string textTrackId = "track-t1";
        const string videoTrackId = "track-v1";
        const string clipAudioTrackId = "track-a1";
        const string musicTrackId = "track-a2";

        var tracks = new List<EditorTrack>
        {
            new(textTrackId, "T1 Text", EditorTrackKind.Text, 0, HeightPixels: 42.0),
            new(videoTrackId, "V1 Video", EditorTrackKind.Video, 1, HeightPixels: 64.0),
            new(clipAudioTrackId, "A1 Clip Audio", EditorTrackKind.Audio, 2, IsMuted: module2Project.MuteOriginalClipAudio, HeightPixels: 50.0),
            new(musicTrackId, "A2 Music", EditorTrackKind.Audio, 3, HeightPixels: 50.0)
        };

        var mediaBin = new List<EditorMediaBinItem>();
        var seenBinPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddBinItem(string? rawPath, EditorClipKind kind, double fallbackDuration, bool fallbackHasAudio)
        {
            if (string.IsNullOrWhiteSpace(rawPath) || !ReelProjectValidator.IsSafeAbsolutePath(rawPath, out _))
            {
                return;
            }

            string normalizedPath = Path.GetFullPath(rawPath.Trim());
            if (!seenBinPaths.Add(normalizedPath))
            {
                return;
            }

            EditorSourceMediaMetadata? probed = TryFindMetadata(mediaMetadataByPath, normalizedPath);
            double duration = probed is { DurationSeconds: > 0.05 }
                ? Math.Round(probed.DurationSeconds, 3)
                : Math.Max(EditorTimelineValidator.MinClipDurationSeconds, Math.Round(fallbackDuration, 3));

            mediaBin.Add(new EditorMediaBinItem(
                Id: $"bin-{Guid.NewGuid():N}",
                FilePath: normalizedPath,
                DisplayName: Path.GetFileName(normalizedPath),
                Kind: kind,
                DurationSeconds: duration,
                HasAudioStream: probed?.HasAudioStream ?? fallbackHasAudio,
                Width: probed?.Width ?? 0,
                Height: probed?.Height ?? 0,
                Fps: probed?.Fps ?? 0.0,
                VideoCodec: probed?.VideoCodec ?? string.Empty));
        }

        foreach (WorkspaceAsset asset in module2Project.WorkspaceAssets)
        {
            EditorClipKind kind = asset.Kind == WorkspaceAssetKind.StillImage
                ? EditorClipKind.StillImage
                : EditorClipKind.Video;
            double fallbackDur = asset.Kind == WorkspaceAssetKind.StillImage
                ? Math.Clamp(asset.StillDurationSeconds, 0.5, 120.0)
                : 10.0;
            TryAddBinItem(asset.FilePath, kind, fallbackDur, fallbackHasAudio: kind == EditorClipKind.Video);
        }

        var clips = new List<EditorClip>();
        double maxTimelineEnd = 0.0;

        foreach (TimelineSlot slot in module2Project.TimelineSlots.OrderBy(s => s.TimelineStartSeconds))
        {
            if (!ReelProjectValidator.IsSafeAbsolutePath(slot.AssetFilePath, out _))
            {
                continue;
            }

            string normalizedPath = Path.GetFullPath(slot.AssetFilePath.Trim());
            EditorClipKind kind = slot.AssetKind == WorkspaceAssetKind.StillImage
                ? EditorClipKind.StillImage
                : EditorClipKind.Video;

            double start = Math.Max(0.0, Math.Round(slot.TimelineStartSeconds, 3));
            double duration = Math.Max(EditorTimelineValidator.MinClipDurationSeconds, Math.Round(slot.DurationSeconds, 3));
            double sourceIn = kind == EditorClipKind.StillImage ? 0.0 : Math.Max(0.0, Math.Round(slot.SourceInSeconds, 3));
            double sourceOut = kind == EditorClipKind.StillImage
                ? duration
                : Math.Max(sourceIn + EditorTimelineValidator.MinClipDurationSeconds, Math.Round(slot.SourceOutSeconds, 3));

            EditorSourceMediaMetadata? probed = TryFindMetadata(mediaMetadataByPath, normalizedPath);
            double sourceTotal = kind == EditorClipKind.StillImage
                ? Math.Max(duration, 60.0)
                : Math.Max(sourceOut, probed is { DurationSeconds: > 0.05 } ? Math.Round(probed.DurationSeconds, 3) : sourceOut);

            // Clamp sourceOut to probed total duration when available so trimmed bounds never exceed actual media.
            if (kind == EditorClipKind.Video && probed is { DurationSeconds: > 0.05 } && sourceOut > probed.DurationSeconds)
            {
                sourceOut = Math.Max(sourceIn + EditorTimelineValidator.MinClipDurationSeconds, Math.Round(probed.DurationSeconds, 3));
                sourceTotal = Math.Max(sourceOut, Math.Round(probed.DurationSeconds, 3));
                duration = Math.Max(EditorTimelineValidator.MinClipDurationSeconds, Math.Round(sourceOut - sourceIn, 3));
            }

            bool hasAudio = kind == EditorClipKind.Video && (probed?.HasAudioStream ?? true);
            string displayName = string.IsNullOrWhiteSpace(slot.AssetDisplayName)
                ? Path.GetFileName(normalizedPath)
                : slot.AssetDisplayName.Trim();

            TryAddBinItem(normalizedPath, kind, sourceTotal, hasAudio);

            string? linkGroupId = hasAudio ? $"link-{Guid.NewGuid():N}" : null;

            clips.Add(new EditorClip(
                Id: $"clip-{Guid.NewGuid():N}",
                TrackId: videoTrackId,
                DisplayName: displayName,
                Kind: kind,
                SourceFilePath: normalizedPath,
                TimelineStartSeconds: start,
                DurationSeconds: duration,
                SourceInSeconds: sourceIn,
                SourceOutSeconds: sourceOut,
                SourceTotalDurationSeconds: sourceTotal,
                HasAudioStream: hasAudio,
                IsMuted: false,
                Speed: 1.0,
                Volume: 1.0,
                LinkedClipGroupId: linkGroupId));

            if (hasAudio)
            {
                clips.Add(new EditorClip(
                    Id: $"clip-{Guid.NewGuid():N}",
                    TrackId: clipAudioTrackId,
                    DisplayName: $"{displayName} (Audio)",
                    Kind: EditorClipKind.Audio,
                    SourceFilePath: normalizedPath,
                    TimelineStartSeconds: start,
                    DurationSeconds: duration,
                    SourceInSeconds: sourceIn,
                    SourceOutSeconds: sourceOut,
                    SourceTotalDurationSeconds: sourceTotal,
                    HasAudioStream: true,
                    IsMuted: slot.OriginalAudioMuted || module2Project.MuteOriginalClipAudio,
                    Speed: 1.0,
                    Volume: 1.0,
                    LinkedClipGroupId: linkGroupId));
            }

            maxTimelineEnd = Math.Max(maxTimelineEnd, start + duration);
        }

        // Map Module 2 .mp3 soundtrack onto A2 Music starting at timeline 0.0s with AudioStartOffsetSeconds.
        if (!string.IsNullOrWhiteSpace(module2Project.AudioTrackPath) &&
            ReelProjectValidator.IsSafeAbsolutePath(module2Project.AudioTrackPath, out _))
        {
            string normalizedAudio = Path.GetFullPath(module2Project.AudioTrackPath.Trim());
            EditorSourceMediaMetadata? probedAudio = TryFindMetadata(mediaMetadataByPath, normalizedAudio);

            double audioStart = Math.Max(0.0, Math.Round(module2Project.AudioStartOffsetSeconds, 3));
            double desiredDuration = maxTimelineEnd > EditorTimelineValidator.MinClipDurationSeconds
                ? maxTimelineEnd
                : Math.Max(EditorTimelineValidator.MinClipDurationSeconds, module2Project.TargetDurationSeconds);

            double audioTotal = probedAudio is { DurationSeconds: > 0.05 }
                ? Math.Round(probedAudio.DurationSeconds, 3)
                : Math.Round(audioStart + desiredDuration, 3);

            double clampedAudioStart = Math.Min(audioStart, Math.Max(0.0, audioTotal - EditorTimelineValidator.MinClipDurationSeconds));
            double availableDuration = Math.Max(EditorTimelineValidator.MinClipDurationSeconds, Math.Round(audioTotal - clampedAudioStart, 3));
            double clipDuration = Math.Min(desiredDuration, availableDuration);
            double audioOut = Math.Round(clampedAudioStart + clipDuration, 3);

            TryAddBinItem(normalizedAudio, EditorClipKind.Audio, audioTotal, fallbackHasAudio: true);

            clips.Add(new EditorClip(
                Id: $"clip-{Guid.NewGuid():N}",
                TrackId: musicTrackId,
                DisplayName: Path.GetFileName(normalizedAudio),
                Kind: EditorClipKind.Audio,
                SourceFilePath: normalizedAudio,
                TimelineStartSeconds: 0.0,
                DurationSeconds: Math.Round(clipDuration, 3),
                SourceInSeconds: Math.Round(clampedAudioStart, 3),
                SourceOutSeconds: audioOut,
                SourceTotalDurationSeconds: Math.Max(audioOut, audioTotal),
                HasAudioStream: true,
                IsMuted: false,
                Speed: 1.0,
                Volume: 1.0));
        }

        EditorBeatGridReference? beatGrid = null;
        if (module2Project.EffectiveBpm is double bpm &&
            double.IsFinite(bpm) &&
            bpm >= ReelProjectValidator.MinBpm &&
            bpm <= ReelProjectValidator.MaxBpm)
        {
            beatGrid = new EditorBeatGridReference(
                Bpm: Math.Round(bpm, 2),
                BeatOffsetSeconds: Math.Clamp(module2Project.BeatOffsetSeconds, 0.0, ReelProjectValidator.MaxBeatOffsetSeconds),
                AudioStartOffsetSeconds: Math.Max(0.0, module2Project.AudioStartOffsetSeconds));
        }

        return new EditorTimelineDocument(
            ProjectName: string.IsNullOrWhiteSpace(module2Project.ProjectName) ? "UntitledReel" : module2Project.ProjectName.Trim(),
            ResolutionPreset: module2Project.ResolutionPreset,
            Orientation: module2Project.Orientation,
            FrameRate: module2Project.FrameRate,
            ScalingMode: module2Project.ScalingMode,
            BeatGrid: beatGrid,
            MediaBin: mediaBin,
            Tracks: tracks,
            Clips: clips,
            PlayheadSeconds: 0.0,
            SnapToBeats: defaultSnapToBeats,
            RippleEdit: defaultRippleEdit,
            ZoomPixelsPerSecond: 48.0);
    }

    private static EditorSourceMediaMetadata? TryFindMetadata(
        IReadOnlyDictionary<string, EditorSourceMediaMetadata>? metadataMap,
        string normalizedPath)
    {
        if (metadataMap is null || metadataMap.Count == 0)
        {
            return null;
        }

        if (metadataMap.TryGetValue(normalizedPath, out EditorSourceMediaMetadata? exact))
        {
            return exact;
        }

        foreach (KeyValuePair<string, EditorSourceMediaMetadata> entry in metadataMap)
        {
            if (string.Equals(entry.Key, normalizedPath, StringComparison.OrdinalIgnoreCase))
            {
                return entry.Value;
            }
        }

        return null;
    }
}
