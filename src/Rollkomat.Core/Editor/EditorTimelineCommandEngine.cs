using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Editor;
using Rollkomat.Core.Editor.Engine;
using Rollkomat.Core.Validation;

namespace Rollkomat.Core.Editor;

/// <summary>
/// Result returned by mutating operations on <see cref="EditorTimelineCommandEngine"/>.
/// </summary>
public sealed record EditorCommandResult(
    bool Succeeded,
    string Message,
    string? AffectedClipId = null,
    string? SecondaryClipId = null);

/// <summary>
/// Pure, deterministic, WPF-free editing engine managing the Module 3 multi-track timeline,
/// source-bound clamping, beat/edge snapping, ripple editing, and bounded Undo/Redo history.
/// </summary>
public sealed class EditorTimelineCommandEngine
{
    private readonly LinkedList<EditorTimelineDocument> _undoStack = new();
    private readonly Stack<EditorTimelineDocument> _redoStack = new();
    private EditorTimelineDocument? _liveEditBaseline;
    private int _undoHistoryLimit;

    public EditorTimelineCommandEngine(EditorTimelineDocument? initialDocument = null, int undoHistoryLimit = 80)
    {
        _undoHistoryLimit = Math.Clamp(undoHistoryLimit, 20, 200);
        CurrentDocument = initialDocument ?? EditorTimelineDocument.CreateStarter();
    }

    /// <summary>
    /// Current immutable timeline snapshot.
    /// </summary>
    public EditorTimelineDocument CurrentDocument { get; private set; }

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public int UndoCount => _undoStack.Count;
    public int RedoCount => _redoStack.Count;

    /// <summary>
    /// Updates the maximum number of retained Undo snapshots.
    /// </summary>
    public void SetUndoHistoryLimit(int limit)
    {
        _undoHistoryLimit = Math.Clamp(limit, 20, 200);
        while (_undoStack.Count > _undoHistoryLimit)
        {
            _undoStack.RemoveFirst();
        }
    }

    /// <summary>
    /// Replaces the active timeline document (for project load, new project, or Module 2 handoff).
    /// </summary>
    public void LoadDocument(EditorTimelineDocument document, bool clearHistory = true)
    {
        ArgumentNullException.ThrowIfNull(document);
        _liveEditBaseline = null;
        if (clearHistory)
        {
            _undoStack.Clear();
            _redoStack.Clear();
        }
        else
        {
            PushUndoSnapshot();
        }

        CurrentDocument = NormalizeTrackOrdering(document);
    }

    /// <summary>
    /// Updates non-undoable viewport state (playhead, zoom, snap/ripple toggles) without polluting Undo history.
    /// </summary>
    public void UpdateViewportState(
        double? playheadSeconds = null,
        double? zoomPixelsPerSecond = null,
        bool? snapToBeats = null,
        bool? rippleEdit = null)
    {
        double nextPlayhead = playheadSeconds.HasValue && double.IsFinite(playheadSeconds.Value)
            ? Math.Max(0.0, Math.Round(playheadSeconds.Value, 3))
            : CurrentDocument.PlayheadSeconds;

        double nextZoom = zoomPixelsPerSecond.HasValue && double.IsFinite(zoomPixelsPerSecond.Value)
            ? Math.Clamp(zoomPixelsPerSecond.Value, EditorTimelineValidator.MinZoomPixelsPerSecond, EditorTimelineValidator.MaxZoomPixelsPerSecond)
            : CurrentDocument.ZoomPixelsPerSecond;

        CurrentDocument = CurrentDocument with
        {
            PlayheadSeconds = nextPlayhead,
            ZoomPixelsPerSecond = nextZoom,
            SnapToBeats = snapToBeats ?? CurrentDocument.SnapToBeats,
            RippleEdit = rippleEdit ?? CurrentDocument.RippleEdit
        };
    }

    /// <summary>
    /// Updates timeline metadata (project name, resolution, orientation, FPS, scaling) as an undoable edit.
    /// </summary>
    public EditorCommandResult UpdateDocumentProperties(Func<EditorTimelineDocument, EditorTimelineDocument> updater)
    {
        ArgumentNullException.ThrowIfNull(updater);
        EditorTimelineDocument next = updater(CurrentDocument);
        if (ReferenceEquals(next, CurrentDocument) || next == CurrentDocument)
        {
            return new EditorCommandResult(false, "No timeline properties changed.");
        }

        Commit(next);
        return new EditorCommandResult(true, "Updated timeline properties.");
    }

    /// <summary>
    /// Adds a new Video, Audio, or Text track to the timeline.
    /// </summary>
    public EditorCommandResult AddTrack(EditorTrackKind kind, string? customName = null)
    {
        if (!Enum.IsDefined(kind))
        {
            return new EditorCommandResult(false, "Unsupported track kind.");
        }

        if (CurrentDocument.Tracks.Count >= EditorTimelineValidator.MaxTrackCount)
        {
            return new EditorCommandResult(false, $"Cannot add more than {EditorTimelineValidator.MaxTrackCount} tracks.");
        }

        int sameKindCount = CurrentDocument.Tracks.Count(t => t.Kind == kind);
        string prefix = kind switch
        {
            EditorTrackKind.Text => $"T{sameKindCount + 1} Text",
            EditorTrackKind.Video => $"V{sameKindCount + 1} Video",
            EditorTrackKind.Audio => $"A{sameKindCount + 1} Audio",
            _ => $"Track {CurrentDocument.Tracks.Count + 1}"
        };

        string name = string.IsNullOrWhiteSpace(customName) ? prefix : customName.Trim();
        double height = kind switch
        {
            EditorTrackKind.Text => 42.0,
            EditorTrackKind.Video => 64.0,
            _ => 50.0
        };

        var tracks = CurrentDocument.Tracks.OrderBy(t => t.OrderIndex).ToList();
        int insertIndex = kind switch
        {
            // Keep Text tracks on top, Video tracks in the middle, Audio tracks at the bottom.
            EditorTrackKind.Text => tracks.FindIndex(t => t.Kind != EditorTrackKind.Text),
            EditorTrackKind.Video => tracks.FindIndex(t => t.Kind == EditorTrackKind.Audio),
            _ => -1
        };

        var newTrack = new EditorTrack(
            Id: $"track-{Guid.NewGuid():N}",
            Name: name,
            Kind: kind,
            OrderIndex: insertIndex < 0 ? tracks.Count : insertIndex,
            HeightPixels: height);

        if (insertIndex < 0)
        {
            tracks.Add(newTrack);
        }
        else
        {
            tracks.Insert(insertIndex, newTrack);
        }

        Commit(NormalizeTrackOrdering(CurrentDocument with { Tracks = tracks }));
        return new EditorCommandResult(true, $"Added track '{name}'.");
    }

    /// <summary>
    /// Removes an unlocked track and its clips (never removes the final track on the timeline).
    /// </summary>
    public EditorCommandResult RemoveTrack(string trackId)
    {
        EditorTrack? target = FindTrack(trackId);
        if (target is null)
        {
            return new EditorCommandResult(false, "Track not found.");
        }

        if (target.IsLocked)
        {
            return new EditorCommandResult(false, $"Track '{target.Name}' is locked. Unlock it before removing.");
        }

        if (CurrentDocument.Tracks.Count <= 1)
        {
            return new EditorCommandResult(false, "Cannot remove the last remaining track on the timeline.");
        }

        var remainingTracks = CurrentDocument.Tracks
            .Where(t => !string.Equals(t.Id, target.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var remainingClips = CurrentDocument.Clips
            .Where(c => !string.Equals(c.TrackId, target.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        Commit(NormalizeTrackOrdering(CurrentDocument with { Tracks = remainingTracks, Clips = remainingClips }));
        return new EditorCommandResult(true, $"Removed track '{target.Name}'.");
    }

    public EditorCommandResult ToggleTrackMute(string trackId) =>
        UpdateTrackFlag(trackId, t => t with { IsMuted = !t.IsMuted }, t => t.IsMuted ? $"Muted '{t.Name}'." : $"Unmuted '{t.Name}'.");

    public EditorCommandResult ToggleTrackSolo(string trackId) =>
        UpdateTrackFlag(trackId, t => t with { IsSolo = !t.IsSolo }, t => t.IsSolo ? $"Soloed '{t.Name}'." : $"Cleared solo on '{t.Name}'.");

    public EditorCommandResult ToggleTrackLock(string trackId) =>
        UpdateTrackFlag(trackId, t => t with { IsLocked = !t.IsLocked }, t => t.IsLocked ? $"Locked '{t.Name}'." : $"Unlocked '{t.Name}'.");

    /// <summary>
    /// Adds a read-only media item to the Editor Media Bin (deduplicated by normalized file path).
    /// </summary>
    public EditorCommandResult AddMediaBinItem(EditorMediaBinItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!ReelProjectValidator.IsSafeAbsolutePath(item.FilePath, out string reason))
        {
            return new EditorCommandResult(false, $"Invalid media path: {reason}");
        }

        string normalizedPath = Path.GetFullPath(item.FilePath.Trim());
        if (CurrentDocument.MediaBin.Any(m => string.Equals(m.FilePath, normalizedPath, StringComparison.OrdinalIgnoreCase)))
        {
            return new EditorCommandResult(false, $"'{item.DisplayName}' is already in the Editor Media Bin.");
        }

        var nextBin = CurrentDocument.MediaBin.ToList();
        nextBin.Add(item with { FilePath = normalizedPath });
        Commit(CurrentDocument with { MediaBin = nextBin });
        return new EditorCommandResult(true, $"Added '{item.DisplayName}' to Editor Media Bin.");
    }

    /// <summary>
    /// Removes an item from the Editor Media Bin without modifying source files or existing timeline clips.
    /// </summary>
    public EditorCommandResult RemoveMediaBinItem(string itemId)
    {
        EditorMediaBinItem? existing = CurrentDocument.MediaBin.FirstOrDefault(
            m => string.Equals(m.Id, itemId, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            return new EditorCommandResult(false, "Media bin item not found.");
        }

        var nextBin = CurrentDocument.MediaBin
            .Where(m => !string.Equals(m.Id, itemId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Commit(CurrentDocument with { MediaBin = nextBin });
        return new EditorCommandResult(true, $"Removed '{existing.DisplayName}' from Media Bin (original file untouched).");
    }

    /// <summary>
    /// Places a new clip onto a compatible unlocked track.
    /// </summary>
    public EditorCommandResult AddClip(EditorClip clip)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (CurrentDocument.Clips.Count >= EditorTimelineValidator.MaxClipCount)
        {
            return new EditorCommandResult(false, $"Timeline clip limit ({EditorTimelineValidator.MaxClipCount}) reached.");
        }

        EditorTrack? track = FindTrack(clip.TrackId);
        if (track is null)
        {
            return new EditorCommandResult(false, "Target track was not found.");
        }

        if (track.IsLocked)
        {
            return new EditorCommandResult(false, $"Track '{track.Name}' is locked.");
        }

        if (!EditorTimelineValidator.IsClipCompatibleWithTrack(clip.Kind, track.Kind))
        {
            return new EditorCommandResult(false, $"Cannot place a {clip.Kind} clip on {track.Kind} track '{track.Name}'.");
        }

        double safeStart = Math.Max(0.0, Math.Round(clip.TimelineStartSeconds, 3));
        double safeDuration = Math.Clamp(Math.Round(clip.DurationSeconds, 3), EditorTimelineValidator.MinClipDurationSeconds, EditorTimelineValidator.MaxClipDurationSeconds);

        EditorClip sanitized = clip with
        {
            Id = string.IsNullOrWhiteSpace(clip.Id) ? $"clip-{Guid.NewGuid():N}" : clip.Id.Trim(),
            TimelineStartSeconds = safeStart,
            DurationSeconds = safeDuration
        };

        var nextClips = CurrentDocument.Clips.ToList();
        nextClips.Add(sanitized);
        Commit(CurrentDocument with { Clips = nextClips });
        return new EditorCommandResult(true, $"Added '{sanitized.DisplayName}' to '{track.Name}' at {safeStart:0.##}s.", sanitized.Id);
    }

    /// <summary>
    /// Moves a clip horizontally in time and optionally across compatible unlocked tracks, with optional snapping.
    /// </summary>
    public EditorCommandResult MoveClip(
        string clipId,
        string targetTrackId,
        double requestedStartSeconds,
        bool snapEnabled,
        double snapThresholdSeconds,
        double playheadSeconds)
    {
        EditorClip? clip = FindClip(clipId);
        if (clip is null)
        {
            return new EditorCommandResult(false, "Clip not found.");
        }

        EditorTrack? sourceTrack = FindTrack(clip.TrackId);
        if (sourceTrack is { IsLocked: true })
        {
            return new EditorCommandResult(false, $"Track '{sourceTrack.Name}' is locked.");
        }

        EditorTrack? targetTrack = FindTrack(targetTrackId);
        if (targetTrack is null)
        {
            return new EditorCommandResult(false, "Target track not found.");
        }

        if (targetTrack.IsLocked)
        {
            return new EditorCommandResult(false, $"Track '{targetTrack.Name}' is locked.");
        }

        if (!EditorTimelineValidator.IsClipCompatibleWithTrack(clip.Kind, targetTrack.Kind))
        {
            // Keep clip on its original compatible track if dragged over an incompatible track type.
            targetTrack = sourceTrack ?? targetTrack;
            if (!EditorTimelineValidator.IsClipCompatibleWithTrack(clip.Kind, targetTrack.Kind))
            {
                return new EditorCommandResult(false, $"Clip '{clip.DisplayName}' cannot be moved to track '{targetTrack.Name}'.");
            }
        }

        double candidateStart = double.IsFinite(requestedStartSeconds) ? Math.Max(0.0, requestedStartSeconds) : clip.TimelineStartSeconds;
        if (snapEnabled)
        {
            double snappedStart = ComputeSnappedTime(candidateStart, snapThresholdSeconds, playheadSeconds, excludedClipId: clip.Id);
            double snappedEnd = ComputeSnappedTime(candidateStart + clip.DurationSeconds, snapThresholdSeconds, playheadSeconds, excludedClipId: clip.Id);
            double startDelta = Math.Abs(snappedStart - candidateStart);
            double endDelta = Math.Abs(snappedEnd - (candidateStart + clip.DurationSeconds));

            if (startDelta <= endDelta && startDelta <= snapThresholdSeconds)
            {
                candidateStart = snappedStart;
            }
            else if (endDelta <= snapThresholdSeconds)
            {
                candidateStart = Math.Max(0.0, snappedEnd - clip.DurationSeconds);
            }
        }

        candidateStart = Math.Max(0.0, Math.Round(candidateStart, 3));
        if (Math.Abs(candidateStart - clip.TimelineStartSeconds) < 0.001 &&
            string.Equals(targetTrack.Id, clip.TrackId, StringComparison.OrdinalIgnoreCase))
        {
            return new EditorCommandResult(false, "Clip position unchanged.", clip.Id);
        }

        EditorClip moved = clip with
        {
            TrackId = targetTrack.Id,
            TimelineStartSeconds = candidateStart
        };

        ReplaceClipAndCommit(clip.Id, moved);
        return new EditorCommandResult(true, $"Moved '{moved.DisplayName}' to '{targetTrack.Name}' at {candidateStart:0.##}s.", moved.Id);
    }

    /// <summary>
    /// Trims the left edge of a clip while strictly clamping source media bounds [0, SourceOut).
    /// </summary>
    public EditorCommandResult TrimClipLeft(
        string clipId,
        double requestedStartSeconds,
        bool snapEnabled,
        double snapThresholdSeconds,
        double playheadSeconds)
    {
        EditorClip? clip = FindClip(clipId);
        if (clip is null)
        {
            return new EditorCommandResult(false, "Clip not found.");
        }

        EditorTrack? track = FindTrack(clip.TrackId);
        if (track is { IsLocked: true })
        {
            return new EditorCommandResult(false, $"Track '{track.Name}' is locked.");
        }

        double candidateStart = double.IsFinite(requestedStartSeconds) ? Math.Max(0.0, requestedStartSeconds) : clip.TimelineStartSeconds;
        if (snapEnabled)
        {
            candidateStart = ComputeSnappedTime(candidateStart, snapThresholdSeconds, playheadSeconds, excludedClipId: clip.Id);
        }

        double originalEnd = clip.TimelineStartSeconds + clip.DurationSeconds;
        double maxStart = originalEnd - EditorTimelineValidator.MinClipDurationSeconds;
        double clampedStart = Math.Clamp(candidateStart, 0.0, Math.Max(0.0, maxStart));

        double deltaTimeline = clampedStart - clip.TimelineStartSeconds;
        double speed = Math.Clamp(clip.Speed, EditorTimelineValidator.MinSpeed, EditorTimelineValidator.MaxSpeed);

        double newSourceIn = clip.SourceInSeconds;
        double newSourceOut = clip.SourceOutSeconds;

        if (clip.Kind is EditorClipKind.Video or EditorClipKind.Audio)
        {
            // Prevent extending left past source media time 0.0s.
            double maxNegativeTimelineDelta = -(clip.SourceInSeconds / speed);
            if (deltaTimeline < maxNegativeTimelineDelta)
            {
                deltaTimeline = maxNegativeTimelineDelta;
                clampedStart = Math.Max(0.0, clip.TimelineStartSeconds + deltaTimeline);
            }

            newSourceIn = Math.Max(0.0, Math.Round(clip.SourceInSeconds + (deltaTimeline * speed), 3));
            double minSourceSpan = EditorTimelineValidator.MinClipDurationSeconds * speed;
            if (newSourceIn > clip.SourceOutSeconds - minSourceSpan)
            {
                newSourceIn = Math.Max(0.0, Math.Round(clip.SourceOutSeconds - minSourceSpan, 3));
            }
        }

        double newDuration = Math.Max(EditorTimelineValidator.MinClipDurationSeconds, Math.Round(originalEnd - clampedStart, 3));
        clampedStart = Math.Max(0.0, Math.Round(originalEnd - newDuration, 3));

        if (clip.Kind is EditorClipKind.StillImage or EditorClipKind.Text)
        {
            newSourceIn = 0.0;
            newSourceOut = newDuration;
        }

        if (Math.Abs(clampedStart - clip.TimelineStartSeconds) < 0.001 &&
            Math.Abs(newDuration - clip.DurationSeconds) < 0.001)
        {
            return new EditorCommandResult(false, "Left edge reached media bound.", clip.Id);
        }

        double maxFade = Math.Max(0.0, Math.Round(newDuration / 2.0, 3));
        EditorClip trimmed = clip with
        {
            TimelineStartSeconds = clampedStart,
            DurationSeconds = newDuration,
            SourceInSeconds = newSourceIn,
            SourceOutSeconds = newSourceOut,
            FadeInSeconds = Math.Min(clip.FadeInSeconds, maxFade),
            FadeOutSeconds = Math.Min(clip.FadeOutSeconds, maxFade)
        };

        ReplaceClipAndCommit(clip.Id, trimmed);
        return new EditorCommandResult(true, $"Trimmed start of '{trimmed.DisplayName}' to {clampedStart:0.##}s (dur {newDuration:0.##}s).", trimmed.Id);
    }

    /// <summary>
    /// Trims the right edge of a clip while strictly clamping SourceOut &lt;= SourceTotalDurationSeconds
    /// for bounded video/audio clips, optionally shifting downstream clips when <paramref name="applyRipple"/> is true.
    /// </summary>
    public EditorCommandResult TrimClipRight(
        string clipId,
        double requestedEndSeconds,
        bool snapEnabled,
        double snapThresholdSeconds,
        double playheadSeconds,
        bool applyRipple)
    {
        EditorClip? clip = FindClip(clipId);
        if (clip is null)
        {
            return new EditorCommandResult(false, "Clip not found.");
        }

        EditorTrack? track = FindTrack(clip.TrackId);
        if (track is { IsLocked: true })
        {
            return new EditorCommandResult(false, $"Track '{track.Name}' is locked.");
        }

        double originalEnd = clip.TimelineStartSeconds + clip.DurationSeconds;
        double candidateEnd = double.IsFinite(requestedEndSeconds) ? requestedEndSeconds : originalEnd;
        if (snapEnabled)
        {
            candidateEnd = ComputeSnappedTime(candidateEnd, snapThresholdSeconds, playheadSeconds, excludedClipId: clip.Id);
        }

        double minEnd = clip.TimelineStartSeconds + EditorTimelineValidator.MinClipDurationSeconds;
        double speed = Math.Clamp(clip.Speed, EditorTimelineValidator.MinSpeed, EditorTimelineValidator.MaxSpeed);
        double maxDuration;
        if (clip.Kind is EditorClipKind.Video or EditorClipKind.Audio)
        {
            double remainingSource = Math.Max(
                EditorTimelineValidator.MinClipDurationSeconds * speed,
                clip.SourceTotalDurationSeconds - clip.SourceInSeconds);
            maxDuration = Math.Min(EditorTimelineValidator.MaxClipDurationSeconds, remainingSource / speed);
        }
        else
        {
            maxDuration = EditorTimelineValidator.MaxClipDurationSeconds;
        }

        double maxEnd = clip.TimelineStartSeconds + Math.Max(EditorTimelineValidator.MinClipDurationSeconds, maxDuration);
        double clampedEnd = Math.Clamp(candidateEnd, minEnd, maxEnd);
        double newDuration = Math.Max(EditorTimelineValidator.MinClipDurationSeconds, Math.Round(clampedEnd - clip.TimelineStartSeconds, 3));
        double endDelta = (clip.TimelineStartSeconds + newDuration) - originalEnd;

        if (Math.Abs(newDuration - clip.DurationSeconds) < 0.001)
        {
            return new EditorCommandResult(false, "Right edge reached media bound.", clip.Id);
        }

        double newSourceOut = clip.Kind is EditorClipKind.Video or EditorClipKind.Audio
            ? Math.Min(clip.SourceTotalDurationSeconds, Math.Round(clip.SourceInSeconds + (newDuration * speed), 3))
            : newDuration;

        double maxFade = Math.Max(0.0, Math.Round(newDuration / 2.0, 3));
        EditorClip trimmed = clip with
        {
            DurationSeconds = newDuration,
            SourceOutSeconds = Math.Max(clip.SourceInSeconds + 0.01, newSourceOut),
            FadeInSeconds = Math.Min(clip.FadeInSeconds, maxFade),
            FadeOutSeconds = Math.Min(clip.FadeOutSeconds, maxFade)
        };

        var nextClips = new List<EditorClip>(CurrentDocument.Clips.Count);
        foreach (EditorClip existing in CurrentDocument.Clips)
        {
            if (string.Equals(existing.Id, clip.Id, StringComparison.OrdinalIgnoreCase))
            {
                nextClips.Add(trimmed);
            }
            else if (applyRipple &&
                     string.Equals(existing.TrackId, clip.TrackId, StringComparison.OrdinalIgnoreCase) &&
                     existing.TimelineStartSeconds >= originalEnd - 0.005)
            {
                nextClips.Add(existing with
                {
                    TimelineStartSeconds = Math.Max(0.0, Math.Round(existing.TimelineStartSeconds + endDelta, 3))
                });
            }
            else
            {
                nextClips.Add(existing);
            }
        }

        Commit(CurrentDocument with { Clips = nextClips });
        return new EditorCommandResult(
            true,
            $"Trimmed end of '{trimmed.DisplayName}' to {trimmed.TimelineEndSeconds:0.##}s (dur {newDuration:0.##}s).",
            trimmed.Id);
    }

    /// <summary>
    /// Splits a clip at <paramref name="splitTimeSeconds"/> into left and right clips preserving exact source continuity.
    /// </summary>
    public EditorCommandResult SplitClipAtTime(string clipId, double splitTimeSeconds)
    {
        EditorClip? clip = FindClip(clipId);
        if (clip is null)
        {
            return new EditorCommandResult(false, "Select a clip under the playhead to split.");
        }

        EditorTrack? track = FindTrack(clip.TrackId);
        if (track is { IsLocked: true })
        {
            return new EditorCommandResult(false, $"Track '{track.Name}' is locked.");
        }

        if (!double.IsFinite(splitTimeSeconds))
        {
            return new EditorCommandResult(false, "Invalid split timestamp.");
        }

        double leftDuration = Math.Round(splitTimeSeconds - clip.TimelineStartSeconds, 3);
        double rightDuration = Math.Round((clip.TimelineStartSeconds + clip.DurationSeconds) - splitTimeSeconds, 3);
        if (leftDuration < EditorTimelineValidator.MinClipDurationSeconds ||
            rightDuration < EditorTimelineValidator.MinClipDurationSeconds)
        {
            return new EditorCommandResult(
                false,
                $"Playhead ({splitTimeSeconds:0.##}s) must sit at least {EditorTimelineValidator.MinClipDurationSeconds:0.#}s inside '{clip.DisplayName}' to split.");
        }

        double speed = Math.Clamp(clip.Speed, EditorTimelineValidator.MinSpeed, EditorTimelineValidator.MaxSpeed);
        double splitSourceTime;
        if (clip.Kind is EditorClipKind.Video or EditorClipKind.Audio)
        {
            double minSource = clip.SourceInSeconds;
            double maxSource = Math.Max(minSource, clip.SourceOutSeconds);
            double desiredSource = Math.Round(clip.SourceInSeconds + (leftDuration * speed), 3);
            double span = maxSource - minSource;
            double margin = Math.Min(0.01, span * 0.25);
            splitSourceTime = span > 0.002
                ? Math.Clamp(desiredSource, minSource + margin, maxSource - margin)
                : minSource;
        }
        else
        {
            splitSourceTime = leftDuration;
        }

        EditorClip leftClip = clip with
        {
            DurationSeconds = leftDuration,
            SourceOutSeconds = clip.Kind is EditorClipKind.Video or EditorClipKind.Audio ? splitSourceTime : leftDuration,
            FadeOutSeconds = 0.0,
            TransitionOut = null
        };

        EditorClip rightClip = clip with
        {
            Id = $"clip-{Guid.NewGuid():N}",
            TimelineStartSeconds = Math.Round(clip.TimelineStartSeconds + leftDuration, 3),
            DurationSeconds = rightDuration,
            SourceInSeconds = clip.Kind is EditorClipKind.Video or EditorClipKind.Audio ? splitSourceTime : 0.0,
            SourceOutSeconds = clip.Kind is EditorClipKind.Video or EditorClipKind.Audio ? clip.SourceOutSeconds : rightDuration,
            FadeInSeconds = 0.0,
            TransitionIn = null,
            LinkedClipGroupId = null
        };

        var nextClips = new List<EditorClip>(CurrentDocument.Clips.Count + 1);
        foreach (EditorClip existing in CurrentDocument.Clips)
        {
            if (string.Equals(existing.Id, clip.Id, StringComparison.OrdinalIgnoreCase))
            {
                nextClips.Add(leftClip);
                nextClips.Add(rightClip);
            }
            else
            {
                nextClips.Add(existing);
            }
        }

        Commit(CurrentDocument with { Clips = nextClips });
        return new EditorCommandResult(
            true,
            $"Split '{clip.DisplayName}' at {splitTimeSeconds:0.##}s into two clips.",
            leftClip.Id,
            rightClip.Id);
    }

    /// <summary>
    /// Duplicates a clip immediately after its timeline end on the same unlocked track.
    /// </summary>
    public EditorCommandResult DuplicateClip(string clipId)
    {
        EditorClip? clip = FindClip(clipId);
        if (clip is null)
        {
            return new EditorCommandResult(false, "Select a clip to duplicate.");
        }

        EditorTrack? track = FindTrack(clip.TrackId);
        if (track is { IsLocked: true })
        {
            return new EditorCommandResult(false, $"Track '{track.Name}' is locked.");
        }

        EditorClip copy = clip with
        {
            Id = $"clip-{Guid.NewGuid():N}",
            TimelineStartSeconds = clip.TimelineEndSeconds,
            LinkedClipGroupId = null
        };

        var nextClips = CurrentDocument.Clips.ToList();
        nextClips.Add(copy);
        Commit(CurrentDocument with { Clips = nextClips });
        return new EditorCommandResult(true, $"Duplicated '{clip.DisplayName}' at {copy.TimelineStartSeconds:0.##}s.", copy.Id);
    }

    /// <summary>
    /// Removes a clip from an unlocked track, optionally closing the gap with Ripple Edit.
    /// </summary>
    public EditorCommandResult DeleteClip(string clipId, bool applyRipple)
    {
        EditorClip? clip = FindClip(clipId);
        if (clip is null)
        {
            return new EditorCommandResult(false, "Clip not found.");
        }

        EditorTrack? track = FindTrack(clip.TrackId);
        if (track is { IsLocked: true })
        {
            return new EditorCommandResult(false, $"Track '{track.Name}' is locked.");
        }

        double removedEnd = clip.TimelineEndSeconds;
        double shiftAmount = clip.DurationSeconds;

        var nextClips = new List<EditorClip>(Math.Max(0, CurrentDocument.Clips.Count - 1));
        foreach (EditorClip existing in CurrentDocument.Clips)
        {
            if (string.Equals(existing.Id, clip.Id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (applyRipple &&
                string.Equals(existing.TrackId, clip.TrackId, StringComparison.OrdinalIgnoreCase) &&
                existing.TimelineStartSeconds >= removedEnd - 0.005)
            {
                nextClips.Add(existing with
                {
                    TimelineStartSeconds = Math.Max(0.0, Math.Round(existing.TimelineStartSeconds - shiftAmount, 3))
                });
            }
            else
            {
                nextClips.Add(existing);
            }
        }

        Commit(CurrentDocument with { Clips = nextClips });
        return new EditorCommandResult(
            true,
            applyRipple
                ? $"Removed '{clip.DisplayName}' and rippled downstream clips left by {shiftAmount:0.##}s (source file untouched)."
                : $"Removed '{clip.DisplayName}' from timeline (source file untouched).");
    }

    /// <summary>
    /// Applies validated Inspector edits (timing, speed, volume, mute, text overlay, adjustments) to an unlocked clip.
    /// </summary>
    public EditorCommandResult UpdateClipProperties(string clipId, Func<EditorClip, EditorClip> updater)
    {
        ArgumentNullException.ThrowIfNull(updater);
        EditorClip? clip = FindClip(clipId);
        if (clip is null)
        {
            return new EditorCommandResult(false, "Clip not found.");
        }

        EditorTrack? track = FindTrack(clip.TrackId);
        if (track is { IsLocked: true })
        {
            return new EditorCommandResult(false, $"Track '{track.Name}' is locked.");
        }

        EditorClip updated = updater(clip);
        updated = ClampClipInvariants(updated);

        if (updated == clip)
        {
            return new EditorCommandResult(false, "No clip properties changed.", clip.Id);
        }

        ReplaceClipAndCommit(clip.Id, updated);
        return new EditorCommandResult(true, $"Updated '{updated.DisplayName}'.", updated.Id);
    }

    /// <summary>
    /// Captures the pre-gesture timeline snapshot so live slider scrubbing updates preview immediately
    /// while recording a single Undo step when <see cref="CommitLiveClipEdit"/> is called.
    /// </summary>
    public void BeginLiveClipEdit()
    {
        _liveEditBaseline ??= CurrentDocument;
    }

    /// <summary>
    /// Applies validated live Inspector edits immediately without pushing an Undo step per tick.
    /// Evaluates <paramref name="updater"/> against the pre-gesture baseline clip when available so
    /// clamping during continuous Speed drags recovers original beat-aligned duration when dragged back.
    /// Call <see cref="CommitLiveClipEdit"/> when the drag or edit gesture completes.
    /// </summary>
    public EditorCommandResult UpdateClipPropertiesLive(string clipId, Func<EditorClip, EditorClip> updater)
    {
        ArgumentNullException.ThrowIfNull(updater);
        EditorClip? currentClip = FindClip(clipId);
        if (currentClip is null)
        {
            return new EditorCommandResult(false, "Clip not found.");
        }

        EditorTrack? track = FindTrack(currentClip.TrackId);
        if (track is { IsLocked: true })
        {
            return new EditorCommandResult(false, $"Track '{track.Name}' is locked.");
        }

        _liveEditBaseline ??= CurrentDocument;
        EditorClip baseClip = _liveEditBaseline.Clips.FirstOrDefault(
            c => string.Equals(c.Id, currentClip.Id, StringComparison.OrdinalIgnoreCase)) ?? currentClip;

        EditorClip updated = ClampClipInvariants(updater(baseClip));
        if (updated == currentClip)
        {
            return new EditorCommandResult(false, "No clip properties changed.", currentClip.Id);
        }

        var nextClips = CurrentDocument.Clips
            .Select(c => string.Equals(c.Id, currentClip.Id, StringComparison.OrdinalIgnoreCase) ? updated : c)
            .ToList();
        CurrentDocument = CurrentDocument with { Clips = nextClips };
        return new EditorCommandResult(true, $"Live preview updated for '{updated.DisplayName}'.", updated.Id);
    }

    /// <summary>
    /// Commits any pending live Inspector edits as a single Undo snapshot if the document changed.
    /// </summary>
    public EditorCommandResult CommitLiveClipEdit(string? summaryMessage = null)
    {
        if (_liveEditBaseline is null)
        {
            return new EditorCommandResult(false, "No pending live edit.");
        }

        EditorTimelineDocument baseline = _liveEditBaseline;
        _liveEditBaseline = null;

        if (ReferenceEquals(baseline, CurrentDocument) || baseline == CurrentDocument)
        {
            return new EditorCommandResult(false, "No clip properties changed.");
        }

        PushSnapshot(baseline);
        _redoStack.Clear();
        return new EditorCommandResult(true, string.IsNullOrWhiteSpace(summaryMessage) ? "Applied live Inspector changes." : summaryMessage);
    }

    /// <summary>
    /// Updates a clip's left or right corner fade/transition duration (used by VEGAS-style draggable
    /// top-corner timeline handles). On Audio clips, updates <c>FadeInSeconds</c>/<c>FadeOutSeconds</c>;
    /// on Video/Still/Text clips, updates <c>TransitionIn</c>/<c>TransitionOut</c> (auto-promoting
    /// <see cref="EditorTransitionKind.None"/> to <see cref="EditorTransitionKind.Crossfade"/> on drag,
    /// and clearing to <see cref="EditorTransitionKind.None"/> when dragged back to 0s).
    /// </summary>
    public EditorCommandResult SetClipCornerFadeDuration(
        string clipId,
        bool isLeftEdge,
        double requestedDurationSeconds,
        bool livePreview)
    {
        double rawDuration = double.IsFinite(requestedDurationSeconds) ? Math.Max(0.0, Math.Round(requestedDurationSeconds, 3)) : 0.0;

        EditorClip Mutate(EditorClip clip)
        {
            if (clip.Kind == EditorClipKind.Audio)
            {
                double maxFade = Math.Max(0.0, Math.Round(clip.DurationSeconds * 0.5, 3));
                double clampedFade = Math.Clamp(rawDuration, 0.0, maxFade);
                return isLeftEdge
                    ? clip with { FadeInSeconds = clampedFade }
                    : clip with { FadeOutSeconds = clampedFade };
            }

            double maxTrans = Math.Min(VideoEditorSettings.MaxTransitionDurationSeconds, clip.DurationSeconds);
            if (rawDuration <= 0.02)
            {
                return isLeftEdge
                    ? clip with { TransitionIn = null }
                    : clip with { TransitionOut = null };
            }

            double clampedTrans = Math.Clamp(rawDuration, 0.05, Math.Max(0.05, maxTrans));
            EditorClipTransition existing = isLeftEdge ? clip.EffectiveTransitionIn : clip.EffectiveTransitionOut;
            EditorTransitionKind targetKind = existing.Kind != EditorTransitionKind.None
                ? existing.Kind
                : EditorTransitionKind.Crossfade;
            var updatedTransition = new EditorClipTransition(targetKind, Math.Round(clampedTrans, 2));

            return isLeftEdge
                ? clip with { TransitionIn = updatedTransition }
                : clip with { TransitionOut = updatedTransition };
        }

        return livePreview
            ? UpdateClipPropertiesLive(clipId, Mutate)
            : UpdateClipProperties(clipId, Mutate);
    }

    /// <summary>
    /// Applies a transition to every abutting or overlapping cut on an unlocked Video or Text track
    /// in a single Undo step, setting <c>TransitionIn</c> on each incoming clip and clearing any
    /// conflicting <c>TransitionOut</c> on the outgoing clip at interior cuts.
    /// </summary>
    public EditorCommandResult ApplyTransitionToTrackCuts(
        string trackId,
        EditorTransitionKind kind,
        double durationSeconds)
    {
        EditorTrack? track = FindTrack(trackId);
        if (track is null)
        {
            return new EditorCommandResult(false, "Target track was not found.");
        }

        if (track.IsLocked)
        {
            return new EditorCommandResult(false, $"Track '{track.Name}' is locked.");
        }

        if (track.Kind == EditorTrackKind.Audio)
        {
            return new EditorCommandResult(false, "Video/Text transitions cannot be applied to an Audio track.");
        }

        if (!Enum.IsDefined(kind) || kind == EditorTransitionKind.None)
        {
            return new EditorCommandResult(false, "Select a transition type (other than None) to apply to track cuts.");
        }

        double safeDuration = double.IsFinite(durationSeconds)
            ? Math.Clamp(Math.Round(durationSeconds, 2), VideoEditorSettings.MinTransitionDurationSeconds, VideoEditorSettings.MaxTransitionDurationSeconds)
            : 0.4;

        List<EditorClip> trackClips = EditorTransitionResolver.SortTrackClips(
            CurrentDocument.Clips
                .Where(c => string.Equals(c.TrackId, track.Id, StringComparison.OrdinalIgnoreCase))
                .ToList());

        if (trackClips.Count < 2)
        {
            return new EditorCommandResult(false, $"Track '{track.Name}' needs at least 2 adjacent clips to apply cut transitions.");
        }

        var updatesById = new Dictionary<string, EditorClip>(StringComparer.OrdinalIgnoreCase);
        int appliedCuts = 0;

        for (int i = 0; i < trackClips.Count - 1; i++)
        {
            EditorClip outgoing = updatesById.TryGetValue(trackClips[i].Id, out EditorClip? outCur) ? outCur : trackClips[i];
            EditorClip incoming = updatesById.TryGetValue(trackClips[i + 1].Id, out EditorClip? inCur) ? inCur : trackClips[i + 1];

            if (incoming.TimelineStartSeconds <= outgoing.TimelineEndSeconds + EditorTransitionResolver.AbutToleranceSeconds)
            {
                updatesById[outgoing.Id] = outgoing with { TransitionOut = null };
                updatesById[incoming.Id] = incoming with
                {
                    TransitionIn = new EditorClipTransition(kind, safeDuration)
                };
                appliedCuts++;
            }
        }

        if (appliedCuts == 0)
        {
            return new EditorCommandResult(false, $"No adjacent cuts found on track '{track.Name}'.");
        }

        var nextClips = CurrentDocument.Clips
            .Select(c => updatesById.TryGetValue(c.Id, out EditorClip? rep) ? ClampClipInvariants(rep) : c)
            .ToList();

        Commit(CurrentDocument with { Clips = nextClips });
        return new EditorCommandResult(true, $"Applied {kind} ({safeDuration:0.##}s) to {appliedCuts} cut(s) on '{track.Name}'.");
    }

    /// <summary>
    /// Clears all <c>TransitionIn</c> and <c>TransitionOut</c> metadata from an unlocked Video or Text track
    /// in a single Undo step.
    /// </summary>
    public EditorCommandResult ClearTrackTransitions(string trackId)
    {
        EditorTrack? track = FindTrack(trackId);
        if (track is null)
        {
            return new EditorCommandResult(false, "Target track was not found.");
        }

        if (track.IsLocked)
        {
            return new EditorCommandResult(false, $"Track '{track.Name}' is locked.");
        }

        int cleared = 0;
        var nextClips = new List<EditorClip>(CurrentDocument.Clips.Count);
        foreach (EditorClip clip in CurrentDocument.Clips)
        {
            if (string.Equals(clip.TrackId, track.Id, StringComparison.OrdinalIgnoreCase) &&
                (clip.EffectiveTransitionIn.Kind != EditorTransitionKind.None ||
                 clip.EffectiveTransitionOut.Kind != EditorTransitionKind.None))
            {
                nextClips.Add(clip with { TransitionIn = null, TransitionOut = null });
                cleared++;
            }
            else
            {
                nextClips.Add(clip);
            }
        }

        if (cleared == 0)
        {
            return new EditorCommandResult(false, $"Track '{track.Name}' has no transitions to clear.");
        }

        Commit(CurrentDocument with { Clips = nextClips });
        return new EditorCommandResult(true, $"Cleared transitions from {cleared} clip(s) on '{track.Name}'.");
    }

    /// <summary>
    /// Creates beat-preserving Equal-Power audio crossfades on abutting cuts of an unlocked Audio track
    /// by expanding available source media handles by <c>±D/2</c> without shifting video timing or audio sync.
    /// Falls back safely to click-preventing micro-fades when both clips lack handle media.
    /// </summary>
    public EditorCommandResult ApplyAudioCrossfadeOnTrack(
        string trackId,
        double durationSeconds,
        string? targetClipId = null)
    {
        EditorTrack? track = FindTrack(trackId);
        if (track is null)
        {
            return new EditorCommandResult(false, "Target audio track was not found.");
        }

        if (track.IsLocked)
        {
            return new EditorCommandResult(false, $"Track '{track.Name}' is locked.");
        }

        if (track.Kind != EditorTrackKind.Audio)
        {
            return new EditorCommandResult(false, "Audio Crossfade applies only to Audio tracks (A1..An).");
        }

        double safeDuration = double.IsFinite(durationSeconds)
            ? Math.Clamp(Math.Round(durationSeconds, 2), VideoEditorSettings.MinTransitionDurationSeconds, VideoEditorSettings.MaxTransitionDurationSeconds)
            : 0.4;

        List<EditorClip> trackClips = EditorTransitionResolver.SortTrackClips(
            CurrentDocument.Clips
                .Where(c => c.Kind == EditorClipKind.Audio &&
                            string.Equals(c.TrackId, track.Id, StringComparison.OrdinalIgnoreCase))
                .ToList());

        if (trackClips.Count < 2)
        {
            return new EditorCommandResult(false, $"Track '{track.Name}' needs at least 2 adjacent audio clips to crossfade.");
        }

        var working = trackClips.ToList();
        int overlappedCuts = 0;
        int microFadeCuts = 0;

        for (int i = 0; i < working.Count - 1; i++)
        {
            EditorClip a = working[i];
            EditorClip b = working[i + 1];

            if (!string.IsNullOrWhiteSpace(targetClipId) &&
                !string.Equals(a.Id, targetClipId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(b.Id, targetClipId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Skip already-overlapping pairs or large gaps.
            if (b.TimelineStartSeconds < a.TimelineEndSeconds - 0.005 ||
                b.TimelineStartSeconds > a.TimelineEndSeconds + EditorTransitionResolver.AbutToleranceSeconds)
            {
                continue;
            }

            double halfDesired = Math.Min(
                safeDuration * 0.5,
                Math.Min(a.DurationSeconds * 0.4, b.DurationSeconds * 0.4));

            double speedA = Math.Clamp(a.Speed, EditorTimelineValidator.MinSpeed, EditorTimelineValidator.MaxSpeed);
            double speedB = Math.Clamp(b.Speed, EditorTimelineValidator.MinSpeed, EditorTimelineValidator.MaxSpeed);

            double availTailA = Math.Max(0.0, (a.SourceTotalDurationSeconds - a.SourceOutSeconds) / speedA);
            double availHeadB = Math.Max(0.0, b.SourceInSeconds / speedB);

            // Prevent extending past neighboring clips or timeline start 0.0s.
            double maxExtendLeftB = Math.Min(b.TimelineStartSeconds, halfDesired);
            if (i > 0)
            {
                maxExtendLeftB = Math.Min(maxExtendLeftB, Math.Max(0.0, (b.TimelineStartSeconds - a.TimelineStartSeconds) - EditorTimelineValidator.MinClipDurationSeconds));
            }

            double extendA = Math.Round(Math.Min(halfDesired, availTailA), 3);
            double extendB = Math.Round(Math.Min(maxExtendLeftB, availHeadB), 3);

            if (extendA + extendB >= 0.02)
            {
                if (extendA >= 0.005)
                {
                    double nextDurA = Math.Round(a.DurationSeconds + extendA, 3);
                    double nextOutA = Math.Min(a.SourceTotalDurationSeconds, Math.Round(a.SourceInSeconds + (nextDurA * speedA), 3));
                    a = a with
                    {
                        DurationSeconds = nextDurA,
                        SourceOutSeconds = Math.Max(a.SourceInSeconds + 0.01, nextOutA)
                    };
                }

                if (extendB >= 0.005)
                {
                    double nextStartB = Math.Max(0.0, Math.Round(b.TimelineStartSeconds - extendB, 3));
                    double actualDeltaB = b.TimelineStartSeconds - nextStartB;
                    double nextInB = Math.Max(0.0, Math.Round(b.SourceInSeconds - (actualDeltaB * speedB), 3));
                    double nextDurB = Math.Round(b.DurationSeconds + actualDeltaB, 3);
                    b = b with
                    {
                        TimelineStartSeconds = nextStartB,
                        DurationSeconds = nextDurB,
                        SourceInSeconds = nextInB
                    };
                }

                working[i] = a;
                working[i + 1] = b;
                overlappedCuts++;
            }
            else
            {
                // Zero handle media on both sides: apply a smooth click-preventing micro-fade without shifting timing.
                double microFade = Math.Round(Math.Min(0.05, Math.Min(a.DurationSeconds * 0.25, b.DurationSeconds * 0.25)), 3);
                if (microFade >= 0.01)
                {
                    working[i] = a with
                    {
                        FadeOutSeconds = Math.Max(a.FadeOutSeconds, microFade),
                        FadeCurve = EditorFadeCurve.EqualPower
                    };
                    working[i + 1] = b with
                    {
                        FadeInSeconds = Math.Max(b.FadeInSeconds, microFade),
                        FadeCurve = EditorFadeCurve.EqualPower
                    };
                    microFadeCuts++;
                }
            }
        }

        if (overlappedCuts == 0 && microFadeCuts == 0)
        {
            return new EditorCommandResult(false, $"No abutting audio cuts needed crossfading on '{track.Name}'.");
        }

        var updatedMap = working.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var nextClips = CurrentDocument.Clips
            .Select(c => updatedMap.TryGetValue(c.Id, out EditorClip? rep) ? ClampClipInvariants(rep) : c)
            .ToList();

        Commit(CurrentDocument with { Clips = nextClips });
        string summary = overlappedCuts > 0 && microFadeCuts > 0
            ? $"Created {overlappedCuts} Equal-Power handle crossfade(s) and {microFadeCuts} micro-fade(s) on '{track.Name}'."
            : overlappedCuts > 0
                ? $"Created {overlappedCuts} beat-preserving Equal-Power Audio Crossfade(s) on '{track.Name}'."
                : $"Applied {microFadeCuts} anti-click micro-fade(s) on '{track.Name}' (source clips had no extra handles).";
        return new EditorCommandResult(true, summary);
    }

    /// <summary>
    /// Reverts the timeline to the previous snapshot in Undo history.
    /// </summary>
    public EditorCommandResult Undo()
    {
        CommitLiveClipEdit();
        if (_undoStack.Count == 0)
        {
            return new EditorCommandResult(false, "Nothing to undo.");
        }

        _redoStack.Push(CurrentDocument);
        CurrentDocument = _undoStack.Last!.Value;
        _undoStack.RemoveLast();
        return new EditorCommandResult(true, $"Undid last edit ({_undoStack.Count} undo step(s) remaining).");
    }

    /// <summary>
    /// Reapplies the most recently undone timeline edit.
    /// </summary>
    public EditorCommandResult Redo()
    {
        CommitLiveClipEdit();
        if (_redoStack.Count == 0)
        {
            return new EditorCommandResult(false, "Nothing to redo.");
        }

        PushUndoSnapshot();
        CurrentDocument = _redoStack.Pop();
        return new EditorCommandResult(true, $"Redid edit ({_redoStack.Count} redo step(s) remaining).");
    }

    /// <summary>
    /// Snaps <paramref name="rawSeconds"/> to 0.0s, the playhead, adjacent clip edges, or beat grid lines
    /// whenever a candidate lies within <paramref name="thresholdSeconds"/>.
    /// </summary>
    public double ComputeSnappedTime(
        double rawSeconds,
        double thresholdSeconds,
        double playheadSeconds,
        string? excludedClipId = null)
    {
        if (!double.IsFinite(rawSeconds))
        {
            return 0.0;
        }

        double candidate = Math.Max(0.0, rawSeconds);
        double threshold = Math.Max(0.01, thresholdSeconds);
        double best = candidate;
        double bestDist = threshold + 0.0001;

        void Consider(double snapPoint)
        {
            if (!double.IsFinite(snapPoint) || snapPoint < 0.0)
            {
                return;
            }

            double dist = Math.Abs(candidate - snapPoint);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = snapPoint;
            }
        }

        Consider(0.0);
        Consider(playheadSeconds);

        foreach (EditorClip clip in CurrentDocument.Clips)
        {
            if (!string.IsNullOrWhiteSpace(excludedClipId) &&
                string.Equals(clip.Id, excludedClipId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Consider(clip.TimelineStartSeconds);
            Consider(clip.TimelineEndSeconds);
        }

        if (CurrentDocument.SnapToBeats && CurrentDocument.BeatGrid is { BeatIntervalSeconds: > 0.05 } beatGrid)
        {
            double interval = beatGrid.BeatIntervalSeconds;
            double offset = beatGrid.BeatOffsetSeconds;
            double nearestIndex = Math.Round((candidate - offset) / interval);
            double beatTime = offset + (nearestIndex * interval);
            if (beatTime >= 0.0)
            {
                Consider(beatTime);
            }
        }

        return Math.Max(0.0, Math.Round(best, 3));
    }

    /// <summary>
    /// Resolves all visible video/still clips covering <paramref name="timeSeconds"/> ordered bottom-to-top
    /// for multi-layer VEGAS Pro Z-Order compositing (higher OrderIndex painted first; top track V1 painted last on top),
    /// respecting track Mute and Solo flags.
    /// </summary>
    public IReadOnlyList<EditorClip> GetVisibleVisualClipsAtTime(double timeSeconds) =>
        GetVisibleVisualClipsAtTime(CurrentDocument, timeSeconds);

    /// <summary>
    /// Stateless helper resolving all visible video/still clips on <paramref name="document"/> at <paramref name="timeSeconds"/>
    /// ordered bottom-to-top for VEGAS Pro Z-Order compositing (top track V1 covers V2).
    /// </summary>
    public static IReadOnlyList<EditorClip> GetVisibleVisualClipsAtTime(EditorTimelineDocument document, double timeSeconds)
    {
        ArgumentNullException.ThrowIfNull(document);
        var videoTracks = document.Tracks
            .Where(t => t.Kind == EditorTrackKind.Video)
            .OrderByDescending(t => t.OrderIndex)
            .ToList();

        bool anySolo = videoTracks.Any(t => t.IsSolo);
        var visible = new List<EditorClip>();

        foreach (EditorTrack track in videoTracks)
        {
            if (track.IsMuted || (anySolo && !track.IsSolo))
            {
                continue;
            }

            foreach (EditorClip clip in document.Clips)
            {
                if (clip.Kind is EditorClipKind.Video or EditorClipKind.StillImage &&
                    string.Equals(clip.TrackId, track.Id, StringComparison.OrdinalIgnoreCase) &&
                    timeSeconds >= clip.TimelineStartSeconds - 0.001 &&
                    timeSeconds < clip.TimelineEndSeconds - 0.001)
                {
                    visible.Add(clip);
                }
            }
        }

        return visible;
    }

    /// <summary>
    /// Resolves the top-most visible video/still clip covering <paramref name="timeSeconds"/>,
    /// respecting track order (lower OrderIndex = higher visual layer), Mute, and Solo flags.
    /// </summary>
    public EditorClip? GetVisibleVideoClipAtTime(double timeSeconds)
    {
        IReadOnlyList<EditorClip> layers = GetVisibleVisualClipsAtTime(CurrentDocument, timeSeconds);
        return layers.Count > 0 ? layers[^1] : null;
    }

    /// <summary>
    /// Resolves all visible Text clips covering <paramref name="timeSeconds"/> (ordered bottom-to-top for painting).
    /// </summary>
    public IReadOnlyList<EditorClip> GetVisibleTextClipsAtTime(double timeSeconds) =>
        GetVisibleTextClipsAtTime(CurrentDocument, timeSeconds);

    /// <summary>
    /// Stateless helper resolving all visible Text clips on <paramref name="document"/> at <paramref name="timeSeconds"/>
    /// ordered bottom-to-top for VEGAS Pro Z-Order compositing (T1 covers T2; all T* paint above V*).
    /// </summary>
    public static IReadOnlyList<EditorClip> GetVisibleTextClipsAtTime(EditorTimelineDocument document, double timeSeconds)
    {
        ArgumentNullException.ThrowIfNull(document);
        var textTracks = document.Tracks
            .Where(t => t.Kind == EditorTrackKind.Text)
            .OrderByDescending(t => t.OrderIndex)
            .ToList();

        bool anySolo = textTracks.Any(t => t.IsSolo);
        var visible = new List<EditorClip>();

        foreach (EditorTrack track in textTracks)
        {
            if (track.IsMuted || (anySolo && !track.IsSolo))
            {
                continue;
            }

            foreach (EditorClip clip in document.Clips)
            {
                if (clip.Kind == EditorClipKind.Text &&
                    string.Equals(clip.TrackId, track.Id, StringComparison.OrdinalIgnoreCase) &&
                    timeSeconds >= clip.TimelineStartSeconds - 0.001 &&
                    timeSeconds < clip.TimelineEndSeconds - 0.001)
                {
                    visible.Add(clip);
                }
            }
        }

        return visible;
    }

    /// <summary>
    /// Resolves all audible audio clips on <paramref name="document"/> overlapping the interval
    /// [<paramref name="windowStartSeconds"/>, <paramref name="windowEndSeconds"/>), honoring track Mute/Solo and clip Mute/Volume.
    /// </summary>
    public static IReadOnlyList<EditorClip> GetAudibleAudioClipsInWindow(
        EditorTimelineDocument document,
        double windowStartSeconds,
        double windowEndSeconds)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!double.IsFinite(windowStartSeconds) || !double.IsFinite(windowEndSeconds) || windowEndSeconds <= windowStartSeconds)
        {
            return Array.Empty<EditorClip>();
        }

        var audioTracks = document.Tracks
            .Where(t => t.Kind == EditorTrackKind.Audio)
            .ToList();

        bool anySolo = audioTracks.Any(t => t.IsSolo);
        var activeTrackIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (EditorTrack track in audioTracks)
        {
            if (!track.IsMuted && (!anySolo || track.IsSolo))
            {
                activeTrackIds.Add(track.Id);
            }
        }

        if (activeTrackIds.Count == 0)
        {
            return Array.Empty<EditorClip>();
        }

        var active = new List<EditorClip>();
        foreach (EditorClip clip in document.Clips)
        {
            if (clip.Kind != EditorClipKind.Audio ||
                clip.IsMuted ||
                clip.Volume <= 0.0001 ||
                string.IsNullOrWhiteSpace(clip.SourceFilePath) ||
                !activeTrackIds.Contains(clip.TrackId))
            {
                continue;
            }

            if (clip.TimelineEndSeconds > windowStartSeconds && clip.TimelineStartSeconds < windowEndSeconds)
            {
                active.Add(clip);
            }
        }

        return active;
    }

    private EditorTrack? FindTrack(string? trackId)
    {
        if (string.IsNullOrWhiteSpace(trackId))
        {
            return null;
        }

        return CurrentDocument.Tracks.FirstOrDefault(
            t => string.Equals(t.Id, trackId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private EditorClip? FindClip(string? clipId)
    {
        if (string.IsNullOrWhiteSpace(clipId))
        {
            return null;
        }

        return CurrentDocument.Clips.FirstOrDefault(
            c => string.Equals(c.Id, clipId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private EditorCommandResult UpdateTrackFlag(
        string trackId,
        Func<EditorTrack, EditorTrack> mutator,
        Func<EditorTrack, string> messageBuilder)
    {
        EditorTrack? track = FindTrack(trackId);
        if (track is null)
        {
            return new EditorCommandResult(false, "Track not found.");
        }

        EditorTrack updated = mutator(track);
        var nextTracks = CurrentDocument.Tracks
            .Select(t => string.Equals(t.Id, track.Id, StringComparison.OrdinalIgnoreCase) ? updated : t)
            .ToList();

        Commit(CurrentDocument with { Tracks = nextTracks });
        return new EditorCommandResult(true, messageBuilder(updated));
    }

    private void ReplaceClipAndCommit(string clipId, EditorClip replacement)
    {
        var nextClips = CurrentDocument.Clips
            .Select(c => string.Equals(c.Id, clipId, StringComparison.OrdinalIgnoreCase) ? replacement : c)
            .ToList();
        Commit(CurrentDocument with { Clips = nextClips });
    }

    private void Commit(EditorTimelineDocument nextDocument)
    {
        if (_liveEditBaseline is not null)
        {
            PushSnapshot(_liveEditBaseline);
            _liveEditBaseline = null;
        }
        else
        {
            PushUndoSnapshot();
        }

        _redoStack.Clear();
        CurrentDocument = nextDocument;
    }

    private void PushUndoSnapshot() => PushSnapshot(CurrentDocument);

    private void PushSnapshot(EditorTimelineDocument snapshot)
    {
        _undoStack.AddLast(snapshot);
        while (_undoStack.Count > _undoHistoryLimit)
        {
            _undoStack.RemoveFirst();
        }
    }

    private static EditorTimelineDocument NormalizeTrackOrdering(EditorTimelineDocument document)
    {
        var ordered = document.Tracks
            .OrderBy(t => t.OrderIndex)
            .Select((t, idx) => t with { OrderIndex = idx })
            .ToList();

        return document with { Tracks = ordered };
    }

    private static EditorClip ClampClipInvariants(EditorClip clip)
    {
        double start = double.IsFinite(clip.TimelineStartSeconds)
            ? Math.Max(0.0, Math.Round(clip.TimelineStartSeconds, 3))
            : 0.0;
        double speed = double.IsFinite(clip.Speed)
            ? Math.Clamp(Math.Round(clip.Speed, 2), EditorTimelineValidator.MinSpeed, EditorTimelineValidator.MaxSpeed)
            : 1.0;
        double volume = double.IsFinite(clip.Volume)
            ? Math.Clamp(Math.Round(clip.Volume, 2), EditorTimelineValidator.MinVolume, EditorTimelineValidator.MaxVolume)
            : 1.0;
        double duration = double.IsFinite(clip.DurationSeconds)
            ? Math.Clamp(Math.Round(clip.DurationSeconds, 3), EditorTimelineValidator.MinClipDurationSeconds, EditorTimelineValidator.MaxClipDurationSeconds)
            : 1.0;

        double sourceIn = clip.SourceInSeconds;
        double sourceOut = clip.SourceOutSeconds;

        if (clip.Kind is EditorClipKind.Video or EditorClipKind.Audio)
        {
            double total = Math.Max(EditorTimelineValidator.MinClipDurationSeconds, clip.SourceTotalDurationSeconds);
            sourceIn = Math.Clamp(Math.Round(sourceIn, 3), 0.0, Math.Max(0.0, total - EditorTimelineValidator.MinClipDurationSeconds));
            double maxDur = Math.Max(EditorTimelineValidator.MinClipDurationSeconds, (total - sourceIn) / speed);
            duration = Math.Clamp(duration, EditorTimelineValidator.MinClipDurationSeconds, Math.Round(maxDur, 3));
            sourceOut = Math.Min(total, Math.Round(sourceIn + (duration * speed), 3));
        }
        else
        {
            sourceIn = 0.0;
            sourceOut = duration;
        }

        double maxFade = Math.Max(0.0, Math.Round(duration / 2.0, 3));
        double fadeIn = double.IsFinite(clip.FadeInSeconds) ? Math.Clamp(Math.Round(clip.FadeInSeconds, 3), 0.0, maxFade) : 0.0;
        double fadeOut = double.IsFinite(clip.FadeOutSeconds) ? Math.Clamp(Math.Round(clip.FadeOutSeconds, 3), 0.0, maxFade) : 0.0;
        EditorFadeCurve fadeCurve = Enum.IsDefined(clip.FadeCurve) ? clip.FadeCurve : EditorFadeCurve.SmoothSCurve;

        EditorClipTransition? sanitizedTransIn = SanitizeTransition(clip.TransitionIn, clip.Kind);
        EditorClipTransition? sanitizedTransOut = SanitizeTransition(clip.TransitionOut, clip.Kind);

        string cleanedName = StripControlCharacters(clip.DisplayName);
        string safeName = string.IsNullOrWhiteSpace(cleanedName)
            ? "Clip"
            : cleanedName[..Math.Min(cleanedName.Length, EditorTimelineValidator.MaxDisplayNameLength)];

        EditorTextOverlay? sanitizedText = clip.TextOverlay;
        if (sanitizedText is not null)
        {
            string cleanedText = StripControlCharacters(sanitizedText.Text, allowNewLines: true);
            if (cleanedText.Length > EditorTimelineValidator.MaxTextLength)
            {
                cleanedText = cleanedText[..EditorTimelineValidator.MaxTextLength];
            }

            string cleanedFont = StripControlCharacters(sanitizedText.FontFamily);
            if (string.IsNullOrWhiteSpace(cleanedFont))
            {
                cleanedFont = "Segoe UI";
            }
            else if (cleanedFont.Length > 100)
            {
                cleanedFont = cleanedFont[..100];
            }

            sanitizedText = sanitizedText with
            {
                Text = cleanedText,
                FontFamily = cleanedFont,
                FontSize = double.IsFinite(sanitizedText.FontSize) ? Math.Clamp(sanitizedText.FontSize, 8.0, 300.0) : 56.0,
                OutlineThickness = double.IsFinite(sanitizedText.OutlineThickness) ? Math.Clamp(sanitizedText.OutlineThickness, 0.0, 20.0) : 2.0,
                PositionX = double.IsFinite(sanitizedText.PositionX) ? Math.Clamp(sanitizedText.PositionX, 0.0, 1.0) : 0.5,
                PositionY = double.IsFinite(sanitizedText.PositionY) ? Math.Clamp(sanitizedText.PositionY, 0.0, 1.0) : 0.82
            };
        }

        EditorClipAdjustments? sanitizedAdj = clip.Adjustments;
        if (sanitizedAdj is not null)
        {
            sanitizedAdj = new EditorClipAdjustments(
                Brightness: double.IsFinite(sanitizedAdj.Brightness) ? Math.Clamp(Math.Round(sanitizedAdj.Brightness, 3), -1.0, 1.0) : 0.0,
                Contrast: double.IsFinite(sanitizedAdj.Contrast) ? Math.Clamp(Math.Round(sanitizedAdj.Contrast, 3), 0.0, 3.0) : 1.0,
                Saturation: double.IsFinite(sanitizedAdj.Saturation) ? Math.Clamp(Math.Round(sanitizedAdj.Saturation, 3), 0.0, 3.0) : 1.0,
                Exposure: double.IsFinite(sanitizedAdj.Exposure) ? Math.Clamp(Math.Round(sanitizedAdj.Exposure, 3), -2.0, 2.0) : 0.0,
                Temperature: double.IsFinite(sanitizedAdj.Temperature) ? Math.Clamp(Math.Round(sanitizedAdj.Temperature, 3), -1.0, 1.0) : 0.0,
                Tint: double.IsFinite(sanitizedAdj.Tint) ? Math.Clamp(Math.Round(sanitizedAdj.Tint, 3), -1.0, 1.0) : 0.0,
                Scale: double.IsFinite(sanitizedAdj.Scale) ? Math.Clamp(Math.Round(sanitizedAdj.Scale, 3), 0.1, 5.0) : 1.0,
                PositionX: double.IsFinite(sanitizedAdj.PositionX) ? Math.Clamp(Math.Round(sanitizedAdj.PositionX, 3), -2.0, 2.0) : 0.0,
                PositionY: double.IsFinite(sanitizedAdj.PositionY) ? Math.Clamp(Math.Round(sanitizedAdj.PositionY, 3), -2.0, 2.0) : 0.0,
                RotationDegrees: double.IsFinite(sanitizedAdj.RotationDegrees) ? Math.Clamp(Math.Round(sanitizedAdj.RotationDegrees, 2), -360.0, 360.0) : 0.0,
                Opacity: double.IsFinite(sanitizedAdj.Opacity) ? Math.Clamp(Math.Round(sanitizedAdj.Opacity, 3), 0.0, 1.0) : 1.0);
        }

        return clip with
        {
            DisplayName = safeName,
            TimelineStartSeconds = start,
            DurationSeconds = duration,
            SourceInSeconds = sourceIn,
            SourceOutSeconds = Math.Max(sourceIn + 0.01, sourceOut),
            Speed = speed,
            Volume = volume,
            FadeInSeconds = fadeIn,
            FadeOutSeconds = fadeOut,
            FadeCurve = fadeCurve,
            TransitionIn = sanitizedTransIn,
            TransitionOut = sanitizedTransOut,
            Adjustments = sanitizedAdj,
            TextOverlay = sanitizedText
        };
    }

    private static EditorClipTransition? SanitizeTransition(EditorClipTransition? transition, EditorClipKind clipKind)
    {
        if (transition is null || clipKind == EditorClipKind.Audio)
        {
            return null;
        }

        if (!Enum.IsDefined(transition.Kind) || transition.Kind == EditorTransitionKind.None)
        {
            return null;
        }

        double dur = double.IsFinite(transition.DurationSeconds)
            ? Math.Clamp(Math.Round(transition.DurationSeconds, 2), 0.0, VideoEditorSettings.MaxTransitionDurationSeconds)
            : 0.4;
        return dur <= 0.001 ? null : new EditorClipTransition(transition.Kind, dur);
    }

    private static string StripControlCharacters(string? input, bool allowNewLines = false)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var chars = new char[input.Length];
        int count = 0;
        foreach (char ch in input)
        {
            if (!char.IsControl(ch) || (allowNewLines && ch is '\r' or '\n'))
            {
                chars[count++] = ch;
            }
        }

        return new string(chars, 0, count).Trim();
    }
}
