namespace Rollkomat.Core.Media;

/// <summary>
/// Result of 100% local, read-only audio duration inspection and BPM estimation for an .mp3 track.
/// </summary>
public sealed record AudioBpmDetectionResult(
    double DetectedBpm,
    double SuggestedBeatOffsetSeconds,
    double AudioDurationSeconds,
    double Confidence);

/// <summary>
/// Compact, normalized amplitude envelope (peak and RMS per time bucket) representing an entire .mp3 track
/// for interactive visual waveform preview without retaining raw PCM audio in memory.
/// </summary>
public sealed record AudioWaveformData(
    double AudioDurationSeconds,
    IReadOnlyList<double> NormalizedPeaks,
    IReadOnlyList<double> NormalizedRms)
{
    public int BucketCount => NormalizedPeaks.Count;
}

/// <summary>
/// Combined result of single-pass local audio analysis (full-track waveform envelope plus BPM/beat phase).
/// </summary>
public sealed record AudioTrackAnalysisResult(
    AudioWaveformData Waveform,
    AudioBpmDetectionResult Bpm);

/// <summary>
/// Read-only audio inspection, amplitude waveform extraction, and local BPM detection service
/// (implemented using FFprobe/FFmpeg + C# DSP).
/// Implementations MUST NEVER modify source audio files.
/// </summary>
public interface IAudioBpmService
{
    /// <summary>
    /// Reads the total duration of an .mp3 file strictly read-only via FFprobe.
    /// </summary>
    Task<double> ProbeAudioDurationAsync(string audioFilePath, CancellationToken cancellationToken);

    /// <summary>
    /// Decodes a read-only PCM slice of an .mp3 file via FFmpeg pipe and estimates BPM and beat phase offset locally.
    /// </summary>
    Task<AudioBpmDetectionResult> DetectBpmAsync(
        string audioFilePath,
        double startOffsetSeconds,
        double analysisWindowSeconds,
        CancellationToken cancellationToken);

    /// <summary>
    /// Decodes a read-only PCM slice starting at <paramref name="startOffsetSeconds"/> and estimates the best
    /// beat phase offset [0, beatDuration) aligned to a user-provided manual BPM without changing that BPM.
    /// </summary>
    Task<AudioBpmDetectionResult> DetectBeatOffsetForKnownBpmAsync(
        string audioFilePath,
        double startOffsetSeconds,
        double analysisWindowSeconds,
        double knownBpm,
        CancellationToken cancellationToken);

    /// <summary>
    /// Streams an entire .mp3 file strictly read-only via FFmpeg pipe into a bounded peak/RMS amplitude envelope
    /// suitable for visual waveform rendering.
    /// </summary>
    Task<AudioWaveformData> ExtractWaveformAsync(
        string audioFilePath,
        int bucketCount,
        CancellationToken cancellationToken);

    /// <summary>
    /// Performs a single-pass read-only local analysis of an .mp3 track, computing both the full-track
    /// amplitude waveform envelope and BPM/beat phase offset for the requested start window.
    /// </summary>
    Task<AudioTrackAnalysisResult> AnalyzeTrackAsync(
        string audioFilePath,
        double startOffsetSeconds,
        double analysisWindowSeconds,
        int waveformBucketCount,
        CancellationToken cancellationToken);
}
