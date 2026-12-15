using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Rollkomat.Core.Validation;

namespace Rollkomat.Core.Media;

/// <summary>
/// 100% local, offline, read-only .mp3 duration inspector and BPM estimator.
/// Decodes an in-memory mono PCM stream via FFmpeg pipe (never writing temporary audio files
/// and never modifying source .mp3 tracks) and runs pure-C# onset autocorrelation tempo detection.
/// </summary>
public sealed class FfmpegAudioBpmService : IAudioBpmService
{
    private const int AnalysisSampleRate = 11025;
    private const int MaxPcmBytesToRead = AnalysisSampleRate * 90 * sizeof(float); // Cap at 90s mono float32 (~3.9 MB)
    private const double MaxWaveformDurationSeconds = 3600.0; // Cap streaming full-track decode at 60 minutes
    private const int MinWaveformBuckets = 20;
    private const int MaxWaveformBuckets = 1200;
    private const int DefaultWaveformBuckets = 320;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan FullTrackCommandTimeout = TimeSpan.FromSeconds(90);

    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;

    public FfmpegAudioBpmService(string ffmpegPath = "ffmpeg", string ffprobePath = "ffprobe")
    {
        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath) ? "ffmpeg" : ffmpegPath.Trim();
        _ffprobePath = string.IsNullOrWhiteSpace(ffprobePath) ? "ffprobe" : ffprobePath.Trim();
    }

    /// <inheritdoc />
    public async Task<double> ProbeAudioDurationAsync(string audioFilePath, CancellationToken cancellationToken)
    {
        ValidateAudioPath(audioFilePath);

        string[] args =
        [
            "-v", "error",
            "-show_entries", "format=duration",
            "-of", "json",
            audioFilePath.Trim()
        ];

        (int exitCode, string stdout, string stderr) = await RunTextProcessAsync(_ffprobePath, args, cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"FFprobe could not inspect audio track (exit code {exitCode}): {Truncate(stderr, 250)}");
        }

        double duration = ParseAudioDurationJson(stdout);
        if (duration <= 0.0)
        {
            throw new InvalidOperationException("Could not determine a valid audio duration for this .mp3 file.");
        }

        return Math.Round(duration, 3);
    }

    /// <inheritdoc />
    public async Task<AudioBpmDetectionResult> DetectBpmAsync(
        string audioFilePath,
        double startOffsetSeconds,
        double analysisWindowSeconds,
        CancellationToken cancellationToken)
    {
        double totalDuration = await ProbeAudioDurationAsync(audioFilePath, cancellationToken);

        double safeStart = double.IsFinite(startOffsetSeconds) && startOffsetSeconds > 0.0
            ? Math.Min(startOffsetSeconds, Math.Max(0.0, totalDuration - 1.0))
            : 0.0;

        double safeWindow = double.IsFinite(analysisWindowSeconds) && analysisWindowSeconds >= 4.0
            ? Math.Min(analysisWindowSeconds, 60.0)
            : 45.0;

        // Decode a mono 11025 Hz float32 PCM stream straight to stdout without touching disk or source audio.
        string[] args =
        [
            "-nostdin",
            "-hide_banner",
            "-loglevel", "error",
            "-ss", safeStart.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", audioFilePath.Trim(),
            "-t", safeWindow.ToString("0.###", CultureInfo.InvariantCulture),
            "-vn",
            "-ac", "1",
            "-ar", AnalysisSampleRate.ToString(CultureInfo.InvariantCulture),
            "-f", "f32le",
            "pipe:1"
        ];

        byte[] pcmBytes = await RunBinaryStdoutProcessAsync(_ffmpegPath, args, cancellationToken);
        int sampleCount = pcmBytes.Length / sizeof(float);
        if (sampleCount < AnalysisSampleRate * 2)
        {
            throw new InvalidOperationException(
                "Audio segment is too short or unreadable to estimate BPM reliably (minimum ~2 seconds of audio required).");
        }

        var samples = new float[sampleCount];
        Buffer.BlockCopy(pcmBytes, 0, samples, 0, sampleCount * sizeof(float));

        (double bpm, double beatOffset, double confidence) = BpmDetectorMath.EstimateTempo(samples, AnalysisSampleRate);
        return new AudioBpmDetectionResult(
            DetectedBpm: Math.Round(bpm, 1),
            SuggestedBeatOffsetSeconds: Math.Round(beatOffset, 3),
            AudioDurationSeconds: totalDuration,
            Confidence: Math.Round(confidence, 3));
    }

    /// <inheritdoc />
    public async Task<AudioBpmDetectionResult> DetectBeatOffsetForKnownBpmAsync(
        string audioFilePath,
        double startOffsetSeconds,
        double analysisWindowSeconds,
        double knownBpm,
        CancellationToken cancellationToken)
    {
        if (!double.IsFinite(knownBpm) || knownBpm < 30.0 || knownBpm > 300.0)
        {
            throw new ArgumentOutOfRangeException(nameof(knownBpm), "Known BPM must be between 30 and 300.");
        }

        double totalDuration = await ProbeAudioDurationAsync(audioFilePath, cancellationToken);

        double safeStart = double.IsFinite(startOffsetSeconds) && startOffsetSeconds > 0.0
            ? Math.Min(startOffsetSeconds, Math.Max(0.0, totalDuration - 1.0))
            : 0.0;

        double safeWindow = double.IsFinite(analysisWindowSeconds) && analysisWindowSeconds >= 4.0
            ? Math.Min(analysisWindowSeconds, 60.0)
            : 45.0;

        string[] args =
        [
            "-nostdin",
            "-hide_banner",
            "-loglevel", "error",
            "-ss", safeStart.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", audioFilePath.Trim(),
            "-t", safeWindow.ToString("0.###", CultureInfo.InvariantCulture),
            "-vn",
            "-ac", "1",
            "-ar", AnalysisSampleRate.ToString(CultureInfo.InvariantCulture),
            "-f", "f32le",
            "pipe:1"
        ];

        byte[] pcmBytes = await RunBinaryStdoutProcessAsync(_ffmpegPath, args, cancellationToken);
        int sampleCount = pcmBytes.Length / sizeof(float);
        if (sampleCount < AnalysisSampleRate)
        {
            return new AudioBpmDetectionResult(
                DetectedBpm: Math.Round(knownBpm, 1),
                SuggestedBeatOffsetSeconds: 0.0,
                AudioDurationSeconds: totalDuration,
                Confidence: 0.0);
        }

        var samples = new float[sampleCount];
        Buffer.BlockCopy(pcmBytes, 0, samples, 0, sampleCount * sizeof(float));

        double beatOffset = BpmDetectorMath.EstimateBeatOffsetForKnownBpm(samples, AnalysisSampleRate, knownBpm);
        return new AudioBpmDetectionResult(
            DetectedBpm: Math.Round(knownBpm, 1),
            SuggestedBeatOffsetSeconds: Math.Round(beatOffset, 3),
            AudioDurationSeconds: totalDuration,
            Confidence: 1.0);
    }

    /// <inheritdoc />
    public async Task<AudioWaveformData> ExtractWaveformAsync(
        string audioFilePath,
        int bucketCount,
        CancellationToken cancellationToken)
    {
        double totalDuration = await ProbeAudioDurationAsync(audioFilePath, cancellationToken);
        int safeBuckets = ClampBucketCount(bucketCount);
        (AudioWaveformData waveform, _) = await StreamFullTrackPcmAsync(
            audioFilePath,
            totalDuration,
            safeBuckets,
            captureBpmSlice: false,
            sliceStartSeconds: 0.0,
            sliceWindowSeconds: 0.0,
            cancellationToken);

        return waveform;
    }

    /// <inheritdoc />
    public async Task<AudioTrackAnalysisResult> AnalyzeTrackAsync(
        string audioFilePath,
        double startOffsetSeconds,
        double analysisWindowSeconds,
        int waveformBucketCount,
        CancellationToken cancellationToken)
    {
        double totalDuration = await ProbeAudioDurationAsync(audioFilePath, cancellationToken);
        int safeBuckets = ClampBucketCount(waveformBucketCount);

        double safeStart = double.IsFinite(startOffsetSeconds) && startOffsetSeconds > 0.0
            ? Math.Min(startOffsetSeconds, Math.Max(0.0, totalDuration - 1.0))
            : 0.0;

        double safeWindow = double.IsFinite(analysisWindowSeconds) && analysisWindowSeconds >= 4.0
            ? Math.Min(analysisWindowSeconds, 60.0)
            : 45.0;

        bool sliceInsideStreamCap = safeStart + Math.Min(safeWindow, 2.0) <= MaxWaveformDurationSeconds;
        (AudioWaveformData waveform, float[]? sliceSamples) = await StreamFullTrackPcmAsync(
            audioFilePath,
            totalDuration,
            safeBuckets,
            captureBpmSlice: sliceInsideStreamCap,
            sliceStartSeconds: safeStart,
            sliceWindowSeconds: safeWindow,
            cancellationToken);

        AudioBpmDetectionResult bpmResult;
        if (sliceSamples is not null && sliceSamples.Length >= AnalysisSampleRate * 2)
        {
            (double bpm, double beatOffset, double confidence) = BpmDetectorMath.EstimateTempo(sliceSamples, AnalysisSampleRate);
            bpmResult = new AudioBpmDetectionResult(
                DetectedBpm: Math.Round(bpm, 1),
                SuggestedBeatOffsetSeconds: Math.Round(beatOffset, 3),
                AudioDurationSeconds: totalDuration,
                Confidence: Math.Round(confidence, 3));
        }
        else if (!sliceInsideStreamCap)
        {
            bpmResult = await DetectBpmAsync(audioFilePath, safeStart, safeWindow, cancellationToken);
        }
        else
        {
            // Very short track (< 2s): return clean fallback BPM while preserving the extracted waveform.
            bpmResult = new AudioBpmDetectionResult(
                DetectedBpm: 120.0,
                SuggestedBeatOffsetSeconds: 0.0,
                AudioDurationSeconds: totalDuration,
                Confidence: 0.0);
        }

        return new AudioTrackAnalysisResult(waveform, bpmResult);
    }

    private static int ClampBucketCount(int bucketCount) =>
        bucketCount <= 0
            ? DefaultWaveformBuckets
            : Math.Clamp(bucketCount, MinWaveformBuckets, MaxWaveformBuckets);

    private async Task<(AudioWaveformData Waveform, float[]? BpmSliceSamples)> StreamFullTrackPcmAsync(
        string audioFilePath,
        double totalDurationSeconds,
        int bucketCount,
        bool captureBpmSlice,
        double sliceStartSeconds,
        double sliceWindowSeconds,
        CancellationToken cancellationToken)
    {
        double decodedDurationCap = Math.Min(totalDurationSeconds, MaxWaveformDurationSeconds);
        long expectedTotalSamples = Math.Max(1L, (long)Math.Ceiling(decodedDurationCap * AnalysisSampleRate));
        long maxStreamBytes = (long)Math.Ceiling(MaxWaveformDurationSeconds * AnalysisSampleRate) * sizeof(float);

        var accumulator = new WaveformEnvelopeAccumulator(bucketCount, expectedTotalSamples);

        long sliceStartSample = captureBpmSlice ? (long)Math.Floor(sliceStartSeconds * AnalysisSampleRate) : 0L;
        int maxSliceSamples = captureBpmSlice
            ? Math.Min(MaxPcmBytesToRead / sizeof(float), (int)Math.Ceiling(sliceWindowSeconds * AnalysisSampleRate))
            : 0;
        float[]? sliceBuffer = captureBpmSlice && maxSliceSamples > 0 ? new float[maxSliceSamples] : null;
        int sliceCollected = 0;

        string[] args =
        [
            "-nostdin",
            "-hide_banner",
            "-loglevel", "error",
            "-i", audioFilePath.Trim(),
            "-t", MaxWaveformDurationSeconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-vn",
            "-ac", "1",
            "-ar", AnalysisSampleRate.ToString(CultureInfo.InvariantCulture),
            "-f", "f32le",
            "pipe:1"
        ];

        using Process process = StartConfiguredProcess(_ffmpegPath, args);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(FullTrackCommandTimeout);

        Task<string> stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);
        Stream stdoutStream = process.StandardOutput.BaseStream;

        byte[] readBuffer = new byte[16384];
        byte[] leftoverBytes = new byte[sizeof(float)];
        int leftoverCount = 0;
        float[] chunkSamples = new float[readBuffer.Length / sizeof(float) + 1];

        long totalBytesRead = 0;
        long sampleCursor = 0;
        bool reachedByteCap = false;

        while (true)
        {
            int bytesRead = await stdoutStream.ReadAsync(readBuffer, linkedCts.Token);
            if (bytesRead <= 0)
            {
                break;
            }

            long remaining = maxStreamBytes - totalBytesRead;
            if (remaining <= 0)
            {
                reachedByteCap = true;
                break;
            }

            int usableBytes = (int)Math.Min(bytesRead, remaining);
            totalBytesRead += usableBytes;

            // Combine any trailing partial float32 bytes from the previous read with the new chunk.
            int sampleCount = DecodeFloat32Chunk(readBuffer, usableBytes, leftoverBytes, ref leftoverCount, chunkSamples);
            if (sampleCount > 0)
            {
                ReadOnlySpan<float> span = chunkSamples.AsSpan(0, sampleCount);
                accumulator.AppendSamples(span);

                if (sliceBuffer is not null && sliceCollected < sliceBuffer.Length)
                {
                    long chunkEndSample = sampleCursor + sampleCount;
                    long sliceEndSample = sliceStartSample + sliceBuffer.Length;
                    if (chunkEndSample > sliceStartSample && sampleCursor < sliceEndSample)
                    {
                        int srcOffset = (int)Math.Max(0L, sliceStartSample - sampleCursor);
                        int available = sampleCount - srcOffset;
                        int toCopy = Math.Min(available, sliceBuffer.Length - sliceCollected);
                        if (toCopy > 0)
                        {
                            span.Slice(srcOffset, toCopy).CopyTo(sliceBuffer.AsSpan(sliceCollected, toCopy));
                            sliceCollected += toCopy;
                        }
                    }
                }

                sampleCursor += sampleCount;
            }

            if (totalBytesRead >= maxStreamBytes)
            {
                reachedByteCap = true;
                break;
            }
        }

        if (reachedByteCap)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
                // Process may have exited concurrently.
            }

            try
            {
                await process.WaitForExitAsync(linkedCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Ignore timeout after explicit kill on cap completion.
            }

            // Observe stderrTask cleanly so no unobserved task exception can escape.
            try
            {
                await stderrTask;
            }
            catch (Exception)
            {
                // Ignored after intentional cap termination.
            }
        }
        else
        {
            await WaitOrKillAsync(process, _ffmpegPath, cancellationToken, linkedCts.Token);
            string stderr = await stderrTask;
            if (process.ExitCode != 0 && sampleCursor == 0)
            {
                throw new InvalidOperationException(
                    $"FFmpeg failed to decode .mp3 audio for waveform analysis (exit code {process.ExitCode}): {Truncate(stderr, 250)}");
            }
        }

        AudioWaveformData waveform = accumulator.Build(totalDurationSeconds);
        float[]? trimmedSlice = null;
        if (sliceBuffer is not null && sliceCollected > 0)
        {
            trimmedSlice = sliceCollected == sliceBuffer.Length
                ? sliceBuffer
                : sliceBuffer[..sliceCollected];
        }

        return (waveform, trimmedSlice);
    }

    private static int DecodeFloat32Chunk(
        byte[] source,
        int sourceLength,
        byte[] leftoverBytes,
        ref int leftoverCount,
        float[] destination)
    {
        int totalSamples = 0;
        int offset = 0;

        if (leftoverCount > 0)
        {
            int needed = sizeof(float) - leftoverCount;
            if (sourceLength < needed)
            {
                Buffer.BlockCopy(source, 0, leftoverBytes, leftoverCount, sourceLength);
                leftoverCount += sourceLength;
                return 0;
            }

            Buffer.BlockCopy(source, 0, leftoverBytes, leftoverCount, needed);
            destination[totalSamples++] = BitConverter.ToSingle(leftoverBytes, 0);
            leftoverCount = 0;
            offset = needed;
        }

        int remaining = sourceLength - offset;
        int wholeSamples = remaining / sizeof(float);
        if (wholeSamples > 0)
        {
            Buffer.BlockCopy(source, offset, destination, totalSamples * sizeof(float), wholeSamples * sizeof(float));
            totalSamples += wholeSamples;
            offset += wholeSamples * sizeof(float);
        }

        int tail = sourceLength - offset;
        if (tail > 0)
        {
            Buffer.BlockCopy(source, offset, leftoverBytes, 0, tail);
            leftoverCount = tail;
        }

        return totalSamples;
    }

    internal static double ParseAudioDurationJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return 0.0;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("format", out JsonElement format) ||
                format.ValueKind != JsonValueKind.Object ||
                !format.TryGetProperty("duration", out JsonElement durationProp))
            {
                return 0.0;
            }

            if (durationProp.ValueKind == JsonValueKind.Number &&
                durationProp.TryGetDouble(out double num) &&
                double.IsFinite(num) && num > 0)
            {
                return num;
            }

            if (durationProp.ValueKind == JsonValueKind.String &&
                double.TryParse(durationProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
                double.IsFinite(parsed) && parsed > 0)
            {
                return parsed;
            }

            return 0.0;
        }
        catch (JsonException)
        {
            return 0.0;
        }
    }

    private static void ValidateAudioPath(string audioFilePath)
    {
        if (!ReelProjectValidator.IsSafeAbsolutePath(audioFilePath, out string reason))
        {
            throw new ArgumentException($"Audio track path is invalid: {reason}", nameof(audioFilePath));
        }

        string trimmed = audioFilePath.Trim();
        if (!ReelProjectValidator.SupportedAudioExtensions.Contains(Path.GetExtension(trimmed)))
        {
            throw new ArgumentException("Audio track must be an .mp3 file.", nameof(audioFilePath));
        }

        if (!File.Exists(trimmed))
        {
            throw new FileNotFoundException("Audio track file was not found.", trimmed);
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunTextProcessAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        using Process process = StartConfiguredProcess(executable, arguments);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(CommandTimeout);

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(linkedCts.Token);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);

        await WaitOrKillAsync(process, executable, cancellationToken, linkedCts.Token);
        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static async Task<byte[]> RunBinaryStdoutProcessAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        using Process process = StartConfiguredProcess(executable, arguments);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(CommandTimeout);

        Task<string> stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);
        using var memory = new MemoryStream();

        byte[] buffer = new byte[16384];
        Stream stdoutStream = process.StandardOutput.BaseStream;
        bool reachedByteCap = false;

        while (true)
        {
            int bytesRead = await stdoutStream.ReadAsync(buffer, linkedCts.Token);
            if (bytesRead <= 0)
            {
                break;
            }

            int remaining = MaxPcmBytesToRead - (int)memory.Length;
            if (remaining <= 0)
            {
                reachedByteCap = true;
                break;
            }

            memory.Write(buffer, 0, Math.Min(bytesRead, remaining));
            if (memory.Length >= MaxPcmBytesToRead)
            {
                reachedByteCap = true;
                break;
            }
        }

        if (reachedByteCap)
        {
            // Terminate FFmpeg cleanly once we have captured our bounded PCM analysis buffer
            // so stdout backpressure cannot block WaitForExitAsync until timeout.
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
                // Process may have exited concurrently.
            }

            try
            {
                await process.WaitForExitAsync(linkedCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Ignore timeout after explicit kill on cap completion.
            }

            return memory.ToArray();
        }

        await WaitOrKillAsync(process, executable, cancellationToken, linkedCts.Token);
        string stderr = await stderrTask;

        if (process.ExitCode != 0 && memory.Length == 0)
        {
            throw new InvalidOperationException(
                $"FFmpeg failed to decode .mp3 audio for BPM detection (exit code {process.ExitCode}): {Truncate(stderr, 250)}");
        }

        return memory.ToArray();
    }

    private static Process StartConfiguredProcess(string executable, IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                throw new InvalidOperationException($"Failed to start external process '{executable}'.");
            }

            return process;
        }
        catch (Win32Exception ex)
        {
            process.Dispose();
            throw new InvalidOperationException(
                $"Could not execute '{executable}'. Verify FFmpeg/FFprobe is installed and available on PATH.",
                ex);
        }
    }

    private static async Task WaitOrKillAsync(
        Process process,
        string executable,
        CancellationToken callerToken,
        CancellationToken effectiveToken)
    {
        try
        {
            await process.WaitForExitAsync(effectiveToken);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
                // Ignore if process exited concurrently.
            }

            if (callerToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(callerToken);
            }

            throw new TimeoutException(
                $"Audio analysis process '{executable}' timed out after {CommandTimeout.TotalSeconds:0} seconds.");
        }
    }

    private static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "No diagnostic output.";
        }

        string clean = text.Trim();
        return clean.Length <= maxLength ? clean : clean[..maxLength] + "...";
    }
}

/// <summary>
/// Pure-C# onset-strength envelope and autocorrelation BPM estimator.
/// Separated from FFmpeg I/O so tempo estimation can be deterministically verified in isolation.
/// </summary>
public static class BpmDetectorMath
{
    private const double MinSearchBpm = 60.0;
    private const double MaxSearchBpm = 185.0;

    /// <summary>
    /// Estimates musical tempo (BPM), first-beat phase offset (seconds), and relative peak confidence [0..1]
    /// from mono PCM samples.
    /// </summary>
    public static (double Bpm, double BeatOffsetSeconds, double Confidence) EstimateTempo(
        ReadOnlySpan<float> monoSamples,
        int sampleRate)
    {
        if (!TryBuildOnsetEnvelope(monoSamples, sampleRate, out double[] onset, out double envelopeRate, out double zeroLagEnergy))
        {
            return (120.0, 0.0, 0.0);
        }

        int frameCount = onset.Length;
        int minLag = Math.Max(1, (int)Math.Floor(envelopeRate * 60.0 / MaxSearchBpm));
        int maxLag = Math.Min(frameCount / 2, (int)Math.Ceiling(envelopeRate * 60.0 / MinSearchBpm));
        if (maxLag <= minLag)
        {
            return (120.0, 0.0, 0.0);
        }

        var rawCorr = new double[maxLag + 1];
        double bestWeightedScore = -1.0;
        int bestLag = minLag;

        for (int lag = minLag; lag <= maxLag; lag++)
        {
            double dot = 0.0;
            int limit = frameCount - lag;
            for (int i = 0; i < limit; i++)
            {
                dot += onset[i] * onset[i + lag];
            }

            double normalized = dot / (zeroLagEnergy * ((double)limit / frameCount));
            rawCorr[lag] = normalized;

            // Gentle perceptual tempo prior centered near 118 BPM (log-normal) to reduce octave confusion
            // while still allowing strong peaks across the full 60-185 BPM range to win.
            double candidateBpm = 60.0 * envelopeRate / lag;
            double logRatio = Math.Log(candidateBpm / 118.0, 2.0);
            double tempoPrior = Math.Exp(-0.5 * Math.Pow(logRatio / 0.85, 2.0));
            double weightedScore = normalized * (0.75 + 0.25 * tempoPrior);

            if (weightedScore > bestWeightedScore)
            {
                bestWeightedScore = weightedScore;
                bestLag = lag;
            }
        }

        // Parabolic interpolation around bestLag for sub-frame BPM precision.
        double refinedLag = bestLag;
        if (bestLag > minLag && bestLag < maxLag)
        {
            double left = rawCorr[bestLag - 1];
            double center = rawCorr[bestLag];
            double right = rawCorr[bestLag + 1];
            double denominator = left - 2.0 * center + right;
            if (Math.Abs(denominator) > 1e-12)
            {
                double delta = 0.5 * (left - right) / denominator;
                refinedLag += Math.Clamp(delta, -0.5, 0.5);
            }
        }

        double detectedBpm = Math.Clamp(60.0 * envelopeRate / refinedLag, 30.0, 300.0);
        double beatOffsetSeconds = EstimateBestPhaseOffsetSeconds(onset, envelopeRate, detectedBpm);
        double confidence = Math.Clamp(rawCorr[bestLag], 0.0, 1.0);
        return (detectedBpm, beatOffsetSeconds, confidence);
    }

    /// <summary>
    /// Estimates the optimal beat phase offset [0, beatDuration) in seconds for a caller-supplied BPM,
    /// allowing manual BPM overrides to remain aligned after changing Audio Start.
    /// </summary>
    public static double EstimateBeatOffsetForKnownBpm(
        ReadOnlySpan<float> monoSamples,
        int sampleRate,
        double knownBpm)
    {
        if (!double.IsFinite(knownBpm) || knownBpm < 30.0 || knownBpm > 300.0)
        {
            return 0.0;
        }

        if (!TryBuildOnsetEnvelope(monoSamples, sampleRate, out double[] onset, out double envelopeRate, out _))
        {
            return 0.0;
        }

        return EstimateBestPhaseOffsetSeconds(onset, envelopeRate, knownBpm);
    }

    private static bool TryBuildOnsetEnvelope(
        ReadOnlySpan<float> monoSamples,
        int sampleRate,
        out double[] onset,
        out double envelopeRate,
        out double zeroLagEnergy)
    {
        onset = [];
        envelopeRate = 0.0;
        zeroLagEnergy = 0.0;

        if (sampleRate <= 0 || monoSamples.Length < sampleRate)
        {
            return false;
        }

        // Compute ~10ms hop RMS energy envelope (~100 Hz envelope sampling rate).
        int hopSize = Math.Max(1, sampleRate / 100);
        int windowSize = hopSize * 2;
        int frameCount = Math.Max(0, (monoSamples.Length - windowSize) / hopSize);
        if (frameCount < 32)
        {
            return false;
        }

        envelopeRate = (double)sampleRate / hopSize;
        var logEnergy = new double[frameCount];
        double totalRms = 0.0;

        for (int frame = 0; frame < frameCount; frame++)
        {
            int start = frame * hopSize;
            double sumSquares = 0.0;
            for (int i = 0; i < windowSize; i++)
            {
                double sample = monoSamples[start + i];
                sumSquares += sample * sample;
            }

            double rms = Math.Sqrt(sumSquares / windowSize);
            totalRms += rms;
            logEnergy[frame] = Math.Log(1.0 + 1000.0 * rms);
        }

        // Near-silent audio fallback to a clean default tempo.
        if (totalRms / frameCount < 1e-4)
        {
            return false;
        }

        // Half-wave rectified first-difference onset strength envelope.
        onset = new double[frameCount];
        double onsetMean = 0.0;
        for (int i = 1; i < frameCount; i++)
        {
            double diff = logEnergy[i] - logEnergy[i - 1];
            onset[i] = diff > 0.0 ? diff : 0.0;
            onsetMean += onset[i];
        }

        onsetMean /= frameCount;
        for (int i = 0; i < frameCount; i++)
        {
            double centered = Math.Max(0.0, onset[i] - onsetMean * 0.5);
            onset[i] = centered;
            zeroLagEnergy += centered * centered;
        }

        return zeroLagEnergy > 1e-9;
    }

    private static double EstimateBestPhaseOffsetSeconds(double[] onset, double envelopeRate, double bpm)
    {
        int frameCount = onset.Length;
        double beatPeriodFrames = envelopeRate * 60.0 / bpm;

        // Estimate beat phase offset [0, beatDuration) maximizing onset alignment on the beat grid.
        int phaseSteps = Math.Max(1, (int)Math.Round(beatPeriodFrames));
        double bestPhaseScore = -1.0;
        int bestPhase = 0;

        for (int phase = 0; phase < phaseSteps; phase++)
        {
            double score = 0.0;
            int hits = 0;
            for (double pos = phase; pos < frameCount; pos += beatPeriodFrames)
            {
                int idx = (int)Math.Round(pos);
                if (idx >= 0 && idx < frameCount)
                {
                    score += onset[idx];
                    hits++;
                }
            }

            if (hits > 0)
            {
                score /= hits;
                if (score > bestPhaseScore)
                {
                    bestPhaseScore = score;
                    bestPhase = phase;
                }
            }
        }

        return bestPhase / envelopeRate;
    }
}

/// <summary>
/// Streaming O(bucketCount)-memory amplitude envelope accumulator for visual waveform rendering.
/// Computes normalized peak and RMS levels across evenly spaced time buckets without retaining raw PCM.
/// </summary>
public sealed class WaveformEnvelopeAccumulator
{
    private readonly int _bucketCount;
    private readonly double _samplesPerBucket;
    private readonly double[] _peaks;
    private readonly double[] _sumSquares;
    private readonly long[] _counts;
    private long _processedSamples;

    public WaveformEnvelopeAccumulator(int bucketCount, long expectedTotalSamples)
    {
        if (bucketCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketCount), "Bucket count must be positive.");
        }

        _bucketCount = bucketCount;
        _samplesPerBucket = Math.Max(1.0, (double)Math.Max(1L, expectedTotalSamples) / bucketCount);
        _peaks = new double[bucketCount];
        _sumSquares = new double[bucketCount];
        _counts = new long[bucketCount];
    }

    /// <summary>
    /// Feeds a chunk of mono float32 PCM samples into the streaming waveform buckets.
    /// </summary>
    public void AppendSamples(ReadOnlySpan<float> samples)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            float raw = samples[i];
            double abs = float.IsFinite(raw) ? Math.Min(1.0, Math.Abs((double)raw)) : 0.0;
            int bucket = (int)Math.Min(_bucketCount - 1, _processedSamples / _samplesPerBucket);

            if (abs > _peaks[bucket])
            {
                _peaks[bucket] = abs;
            }

            _sumSquares[bucket] += abs * abs;
            _counts[bucket]++;
            _processedSamples++;
        }
    }

    /// <summary>
    /// Finalizes and normalizes peak and RMS arrays to [0.0, 1.0].
    /// </summary>
    public AudioWaveformData Build(double audioDurationSeconds)
    {
        var normalizedPeaks = new double[_bucketCount];
        var normalizedRms = new double[_bucketCount];

        double maxPeak = 0.0;
        for (int i = 0; i < _bucketCount; i++)
        {
            if (_peaks[i] > maxPeak)
            {
                maxPeak = _peaks[i];
            }
        }

        double scale = maxPeak > 1e-6 ? 1.0 / maxPeak : 0.0;
        for (int i = 0; i < _bucketCount; i++)
        {
            double peak = Math.Clamp(_peaks[i] * scale, 0.0, 1.0);
            double rmsRaw = _counts[i] > 0 ? Math.Sqrt(_sumSquares[i] / _counts[i]) : 0.0;
            double rms = Math.Clamp(rmsRaw * scale, 0.0, peak);

            normalizedPeaks[i] = Math.Round(peak, 4);
            normalizedRms[i] = Math.Round(rms, 4);
        }

        return new AudioWaveformData(
            AudioDurationSeconds: Math.Round(Math.Max(0.0, audioDurationSeconds), 3),
            NormalizedPeaks: normalizedPeaks,
            NormalizedRms: normalizedRms);
    }
}
