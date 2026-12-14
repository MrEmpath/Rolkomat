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
/// Read-only audio inspection and local BPM detection service (implemented using FFprobe/FFmpeg + C# DSP).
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
}
