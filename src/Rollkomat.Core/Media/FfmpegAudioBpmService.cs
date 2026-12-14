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
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(45);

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
        if (sampleRate <= 0 || monoSamples.Length < sampleRate)
        {
            return (120.0, 0.0, 0.0);
        }

        // Compute ~10ms hop RMS energy envelope (~100 Hz envelope sampling rate).
        int hopSize = Math.Max(1, sampleRate / 100);
        int windowSize = hopSize * 2;
        int frameCount = Math.Max(0, (monoSamples.Length - windowSize) / hopSize);
        if (frameCount < 32)
        {
            return (120.0, 0.0, 0.0);
        }

        double envelopeRate = (double)sampleRate / hopSize;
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
            return (120.0, 0.0, 0.0);
        }

        // Half-wave rectified first-difference onset strength envelope.
        var onset = new double[frameCount];
        double onsetMean = 0.0;
        for (int i = 1; i < frameCount; i++)
        {
            double diff = logEnergy[i] - logEnergy[i - 1];
            onset[i] = diff > 0.0 ? diff : 0.0;
            onsetMean += onset[i];
        }

        onsetMean /= frameCount;
        double zeroLagEnergy = 0.0;
        for (int i = 0; i < frameCount; i++)
        {
            double centered = Math.Max(0.0, onset[i] - onsetMean * 0.5);
            onset[i] = centered;
            zeroLagEnergy += centered * centered;
        }

        if (zeroLagEnergy <= 1e-9)
        {
            return (120.0, 0.0, 0.0);
        }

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
        double beatPeriodFrames = envelopeRate * 60.0 / detectedBpm;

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

        double beatOffsetSeconds = bestPhase / envelopeRate;
        double confidence = Math.Clamp(rawCorr[bestLag], 0.0, 1.0);
        return (detectedBpm, beatOffsetSeconds, confidence);
    }
}
