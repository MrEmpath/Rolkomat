using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Editor;

namespace Rollkomat.Core.Editor.Engine;

/// <summary>
/// Pure <c>Rollkomat.Core</c> real-time multi-track stereo float32 PCM audio mixer and Audio Master Clock.
/// Mixes all audible clips on <c>A1..An</c> honoring track <c>Mute</c>/<c>Solo</c>, clip <c>Mute</c>/<c>Volume</c>,
/// <see cref="EditorSpeedAudioPolicy"/>, and shuttle playback rate while advancing a sample-accurate master clock.
/// </summary>
public sealed class EditorTimelineAudioMixer : IDisposable
{
    public const int Channels = 2;
    private const int MaxOpenAudioReaders = 8;

    private readonly object _syncLock = new();
    private readonly Dictionary<string, FfmpegNativeAudioTrackReader> _readersByClipId = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _readerLruOrder = new();

    private EditorTimelineDocument _document = EditorTimelineDocument.CreateStarter();
    private EditorSpeedAudioPolicy _speedAudioPolicy = EditorSpeedAudioPolicy.AutoMuteWhenNotNormal;
    private int _sampleRate = 48000;
    private double _currentTimelineSeconds;
    private double _playbackRate = 1.0;
    private bool _isLooping;
    private bool _hasReachedEnd;
    private float[] _scratchBuffer = new float[8192];
    private bool _disposed;

    public int SampleRate
    {
        get
        {
            lock (_syncLock)
            {
                return _sampleRate;
            }
        }
    }

    public double CurrentTimelineSeconds
    {
        get
        {
            lock (_syncLock)
            {
                return _currentTimelineSeconds;
            }
        }
    }

    public bool HasReachedEnd
    {
        get
        {
            lock (_syncLock)
            {
                return _hasReachedEnd;
            }
        }
    }

    /// <summary>
    /// Updates the timeline snapshot, speed audio policy, and target sample rate cleanly.
    /// </summary>
    public void Configure(
        EditorTimelineDocument document,
        VideoEditorSettings settings,
        double playbackRate = 1.0,
        bool isLooping = false)
    {
        ArgumentNullException.ThrowIfNull(document);
        VideoEditorSettings normalized = VideoEditorSettings.NormalizeOrDefault(settings);

        lock (_syncLock)
        {
            bool sampleRateChanged = _sampleRate != normalized.AudioSampleRate;
            _document = document;
            _speedAudioPolicy = normalized.SpeedAudioPolicy;
            _sampleRate = normalized.AudioSampleRate;
            _playbackRate = double.IsFinite(playbackRate) ? Math.Clamp(playbackRate, -4.0, 4.0) : 1.0;
            _isLooping = isLooping;

            if (sampleRateChanged)
            {
                ReleaseReadersLocked();
            }
        }
    }

    /// <summary>
    /// Updates the timeline document snapshot live (for example, while dragging Volume or toggling Mute/Solo).
    /// </summary>
    public void UpdateDocument(EditorTimelineDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        lock (_syncLock)
        {
            _document = document;
        }
    }

    public void SetPlaybackParameters(double playbackRate, bool isLooping)
    {
        lock (_syncLock)
        {
            _playbackRate = double.IsFinite(playbackRate) ? Math.Clamp(playbackRate, -4.0, 4.0) : 1.0;
            _isLooping = isLooping;
            if (_playbackRate != 0.0)
            {
                _hasReachedEnd = false;
            }
        }
    }

    /// <summary>
    /// Moves the Audio Master Clock to <paramref name="timelineSeconds"/>.
    /// </summary>
    public void Seek(double timelineSeconds)
    {
        lock (_syncLock)
        {
            _currentTimelineSeconds = double.IsFinite(timelineSeconds) ? Math.Max(0.0, timelineSeconds) : 0.0;
            _hasReachedEnd = false;
        }
    }

    /// <summary>
    /// Renders interleaved stereo float32 PCM samples into <paramref name="buffer"/> and advances the Audio Master Clock.
    /// Always returns <paramref name="count"/> so the NAudio output stream stays glitch-free even across timeline gaps.
    /// </summary>
    public int ReadSamples(float[] buffer, int offset, int count)
    {
        if (count <= 0)
        {
            return 0;
        }

        Array.Clear(buffer, offset, count);

        lock (_syncLock)
        {
            if (_disposed || Math.Abs(_playbackRate) < 0.001)
            {
                return count;
            }

            int frameCount = count / Channels;
            if (frameCount <= 0)
            {
                return count;
            }

            double totalDuration = _document.TotalDurationSeconds;
            double blockTimelineDuration = (frameCount / (double)_sampleRate) * _playbackRate;

            if (totalDuration <= 0.001)
            {
                _hasReachedEnd = true;
                return count;
            }

            // Reverse shuttle (J key): keep audio muted cleanly while advancing the master clock backward.
            if (_playbackRate < 0.0)
            {
                _currentTimelineSeconds = Math.Max(0.0, _currentTimelineSeconds + blockTimelineDuration);
                if (_currentTimelineSeconds <= 0.0001)
                {
                    _hasReachedEnd = true;
                }

                return count;
            }

            if (_currentTimelineSeconds >= totalDuration)
            {
                if (_isLooping)
                {
                    _currentTimelineSeconds = 0.0;
                }
                else
                {
                    _hasReachedEnd = true;
                    return count;
                }
            }

            double windowStart = _currentTimelineSeconds;
            double windowEnd = windowStart + blockTimelineDuration;

            if (FfmpegNativeLibraryLoader.IsInitialized)
            {
                IReadOnlyList<EditorClip> audibleClips = EditorTimelineCommandEngine.GetAudibleAudioClipsInWindow(
                    _document,
                    windowStart,
                    windowEnd);

                foreach (EditorClip clip in audibleClips)
                {
                    MixSingleClipLocked(clip, buffer, offset, frameCount, windowStart, _playbackRate);
                }

                // Soft-clamp final mixed output so overlapping audio tracks never clip harshly.
                for (int i = 0; i < frameCount * Channels; i++)
                {
                    float sample = buffer[offset + i];
                    if (sample > 1.0f || sample < -1.0f)
                    {
                        buffer[offset + i] = MathF.Tanh(sample);
                    }
                }
            }

            _currentTimelineSeconds = windowEnd;
            if (_currentTimelineSeconds >= totalDuration)
            {
                if (_isLooping)
                {
                    _currentTimelineSeconds %= totalDuration;
                }
                else
                {
                    _currentTimelineSeconds = totalDuration;
                    _hasReachedEnd = true;
                }
            }

            return count;
        }
    }

    /// <summary>
    /// Pure helper applying linear speed resampling when <paramref name="effectiveRate"/> differs from 1.0x
    /// (Stage 3B simplified speed audio; full pitch-preserving WSOLA/atempo is tracked for Stage 3C).
    /// </summary>
    public static void MixResampledStereo(
        float[] sourceStereo,
        int sourceFrameCount,
        float[] destinationStereo,
        int destinationStartSampleOffset,
        int destinationFrameCount,
        double effectiveRate,
        float volumeGain)
    {
        if (sourceFrameCount <= 0 || destinationFrameCount <= 0 || volumeGain <= 0.0001f)
        {
            return;
        }

        if (Math.Abs(effectiveRate - 1.0) < 0.001)
        {
            int copyFrames = Math.Min(sourceFrameCount, destinationFrameCount);
            for (int f = 0; f < copyFrames; f++)
            {
                int srcIdx = f * Channels;
                int dstIdx = destinationStartSampleOffset + (f * Channels);
                destinationStereo[dstIdx] += sourceStereo[srcIdx] * volumeGain;
                destinationStereo[dstIdx + 1] += sourceStereo[srcIdx + 1] * volumeGain;
            }

            return;
        }

        double maxSrcIndex = sourceFrameCount - 1;
        for (int f = 0; f < destinationFrameCount; f++)
        {
            double srcPos = f * effectiveRate;
            if (srcPos > maxSrcIndex)
            {
                break;
            }

            int idx0 = (int)Math.Floor(srcPos);
            int idx1 = Math.Min(idx0 + 1, sourceFrameCount - 1);
            float frac = (float)(srcPos - idx0);

            float left = sourceStereo[idx0 * Channels] + ((sourceStereo[idx1 * Channels] - sourceStereo[idx0 * Channels]) * frac);
            float right = sourceStereo[(idx0 * Channels) + 1] + ((sourceStereo[(idx1 * Channels) + 1] - sourceStereo[(idx0 * Channels) + 1]) * frac);

            int dstIdx = destinationStartSampleOffset + (f * Channels);
            destinationStereo[dstIdx] += left * volumeGain;
            destinationStereo[dstIdx + 1] += right * volumeGain;
        }
    }

    private void MixSingleClipLocked(
        EditorClip clip,
        float[] destination,
        int destinationOffset,
        int totalBlockFrames,
        double windowStartSeconds,
        double transportRate)
    {
        double clipSpeed = Math.Clamp(clip.Speed, 0.25, 4.0);
        if (_speedAudioPolicy == EditorSpeedAudioPolicy.AutoMuteWhenNotNormal &&
            Math.Abs(clipSpeed - 1.0) > 0.001)
        {
            return;
        }

        double windowDuration = (totalBlockFrames / (double)_sampleRate) * transportRate;
        double windowEndSeconds = windowStartSeconds + windowDuration;

        double overlapStart = Math.Max(windowStartSeconds, clip.TimelineStartSeconds);
        double overlapEnd = Math.Min(windowEndSeconds, clip.TimelineEndSeconds);
        if (overlapEnd <= overlapStart + 0.00001)
        {
            return;
        }

        int dstFrameOffset = Math.Clamp(
            (int)Math.Round(((overlapStart - windowStartSeconds) / transportRate) * _sampleRate),
            0,
            totalBlockFrames);
        int dstFramesToFill = Math.Clamp(
            (int)Math.Round(((overlapEnd - overlapStart) / transportRate) * _sampleRate),
            0,
            totalBlockFrames - dstFrameOffset);

        if (dstFramesToFill <= 0)
        {
            return;
        }

        FfmpegNativeAudioTrackReader? reader = GetOrCreateReaderLocked(clip);
        if (reader is null)
        {
            return;
        }

        double effectiveRate = clipSpeed * transportRate;
        double sourceStart = clip.MapTimelineToSourceSeconds(overlapStart);
        // Request exact frame counts at 1.0x so sequential audio decoding stays sample-locked with zero drift.
        int sourceFramesNeeded = Math.Abs(effectiveRate - 1.0) < 0.001
            ? dstFramesToFill
            : Math.Max(1, (int)Math.Ceiling(dstFramesToFill * effectiveRate) + 2);
        int neededFloats = sourceFramesNeeded * Channels;
        if (_scratchBuffer.Length < neededFloats)
        {
            _scratchBuffer = new float[neededFloats];
        }

        int decodedFrames = reader.ReadStereoFramesAt(sourceStart, _scratchBuffer, sourceFramesNeeded);
        if (decodedFrames <= 0)
        {
            return;
        }

        float gain = Math.Clamp((float)clip.Volume, 0.0f, 2.0f);
        MixResampledStereo(
            _scratchBuffer,
            decodedFrames,
            destination,
            destinationOffset + (dstFrameOffset * Channels),
            dstFramesToFill,
            effectiveRate,
            gain);
    }

    private FfmpegNativeAudioTrackReader? GetOrCreateReaderLocked(EditorClip clip)
    {
        if (string.IsNullOrWhiteSpace(clip.SourceFilePath) || !File.Exists(clip.SourceFilePath))
        {
            return null;
        }

        if (_readersByClipId.TryGetValue(clip.Id, out FfmpegNativeAudioTrackReader? existing))
        {
            if (string.Equals(existing.FilePath, Path.GetFullPath(clip.SourceFilePath.Trim()), StringComparison.OrdinalIgnoreCase) &&
                existing.OutputSampleRate == _sampleRate)
            {
                return existing;
            }

            existing.Dispose();
            _readersByClipId.Remove(clip.Id);
            _readerLruOrder.Remove(clip.Id);
        }

        FfmpegNativeAudioTrackReader created;
        try
        {
            created = new FfmpegNativeAudioTrackReader(clip.SourceFilePath, _sampleRate);
        }
        catch (Exception)
        {
            return null;
        }

        _readersByClipId[clip.Id] = created;
        _readerLruOrder.AddFirst(clip.Id);

        while (_readersByClipId.Count > MaxOpenAudioReaders && _readerLruOrder.Last is { } oldest)
        {
            string oldestId = oldest.Value;
            _readerLruOrder.RemoveLast();
            if (_readersByClipId.TryGetValue(oldestId, out FfmpegNativeAudioTrackReader? evicted))
            {
                evicted.Dispose();
                _readersByClipId.Remove(oldestId);
            }
        }

        return created;
    }

    /// <summary>
    /// Releases all open native audio file handles so source files are never locked when stopped or idle.
    /// </summary>
    public void ReleaseReaders()
    {
        lock (_syncLock)
        {
            ReleaseReadersLocked();
        }
    }

    private void ReleaseReadersLocked()
    {
        foreach (FfmpegNativeAudioTrackReader reader in _readersByClipId.Values)
        {
            reader.Dispose();
        }

        _readersByClipId.Clear();
        _readerLruOrder.Clear();
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ReleaseReadersLocked();
        }
    }
}
