using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Rollkomat.Core.Domain.Scanning;

namespace Rollkomat.Core.Media;

/// <summary>
/// Read-only FFmpeg/FFprobe implementation for inspecting video clips (including H.264 and H.265/HEVC
/// in HD and 4K) and extracting downscaled temporary JPEG frames for local Vision-LLM analysis.
/// </summary>
public sealed class FfmpegVideoMediaService : IVideoMediaService
{
    private const int MaxSampleWidthPixels = 1024;
    private static readonly TimeSpan PerCommandTimeout = TimeSpan.FromSeconds(45);
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;

    public FfmpegVideoMediaService(string ffmpegPath = "ffmpeg", string ffprobePath = "ffprobe")
    {
        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath) ? "ffmpeg" : ffmpegPath.Trim();
        _ffprobePath = string.IsNullOrWhiteSpace(ffprobePath) ? "ffprobe" : ffprobePath.Trim();
    }

    /// <inheritdoc />
    public async Task<VideoTechnicalMetadata> ProbeMetadataAsync(string videoFilePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(videoFilePath) || !File.Exists(videoFilePath))
        {
            throw new FileNotFoundException("Source video file was not found.", videoFilePath);
        }

        string[] arguments =
        [
            "-v", "error",
            "-select_streams", "v:0",
            "-show_entries", "stream=width,height,codec_name,avg_frame_rate,r_frame_rate,nb_frames,duration",
            "-show_entries", "format=duration",
            "-of", "json",
            videoFilePath
        ];

        ProcessExecutionResult result = await RunProcessAsync(_ffprobePath, arguments, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"FFprobe could not read video metadata (exit code {result.ExitCode}): {TruncateError(result.StandardError)}");
        }

        return ParseProbeJson(result.StandardOutput);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SampledFrame>> SampleFramesAsync(
        string videoFilePath,
        VideoTechnicalMetadata metadata,
        IReadOnlyList<double> timestampsSeconds,
        string tempOutputDirectory,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(videoFilePath) || !File.Exists(videoFilePath))
        {
            throw new FileNotFoundException("Source video file was not found.", videoFilePath);
        }

        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(timestampsSeconds);

        if (string.IsNullOrWhiteSpace(tempOutputDirectory))
        {
            throw new ArgumentException("Temporary output directory is required.", nameof(tempOutputDirectory));
        }

        Directory.CreateDirectory(tempOutputDirectory);

        var sampledFrames = new List<SampledFrame>(timestampsSeconds.Count);

        for (int i = 0; i < timestampsSeconds.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            double timestamp = Math.Max(0.0, timestampsSeconds[i]);
            string outputImagePath = Path.Combine(tempOutputDirectory, $"frame_{i + 1:D4}.jpg");

            // Convert 8-bit/10-bit H.264 and H.265/HEVC inputs to 8-bit JPEG <= 1024px wide
            // without touching the original file. Using -ss before -i enables fast keyframe seeking on 4K clips.
            string[] arguments =
            [
                "-nostdin",
                "-hide_banner",
                "-loglevel", "error",
                "-ss", timestamp.ToString("0.###", CultureInfo.InvariantCulture),
                "-i", videoFilePath,
                "-frames:v", "1",
                "-vf", $"scale='min({MaxSampleWidthPixels},iw)':-2,format=yuvj420p",
                "-q:v", "3",
                "-y",
                outputImagePath
            ];

            ProcessExecutionResult result = await RunProcessAsync(_ffmpegPath, arguments, cancellationToken);

            // If fast seeking near the end of an H.264/HEVC GOP produced no frame, retry at 0s only if no frames extracted yet.
            if ((result.ExitCode != 0 || !File.Exists(outputImagePath)) && i == 0 && timestamp > 0.0)
            {
                string[] fallbackArgs =
                [
                    "-nostdin",
                    "-hide_banner",
                    "-loglevel", "error",
                    "-i", videoFilePath,
                    "-frames:v", "1",
                    "-vf", $"scale='min({MaxSampleWidthPixels},iw)':-2,format=yuvj420p",
                    "-q:v", "3",
                    "-y",
                    outputImagePath
                ];

                result = await RunProcessAsync(_ffmpegPath, fallbackArgs, cancellationToken);
                timestamp = 0.0;
            }

            if (result.ExitCode == 0 && File.Exists(outputImagePath) && new FileInfo(outputImagePath).Length > 0)
            {
                (long frameNumber, string timecode) = TimecodeFormatter.Format(timestamp, metadata.Fps);
                sampledFrames.Add(new SampledFrame(frameNumber, Math.Round(timestamp, 3), timecode, outputImagePath));
            }
        }

        if (sampledFrames.Count == 0)
        {
            throw new InvalidOperationException(
                "FFmpeg could not extract any decodable frames from the video clip (file may be corrupt or unsupported).");
        }

        return sampledFrames;
    }

    internal static VideoTechnicalMetadata ParseProbeJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidOperationException("FFprobe returned an empty metadata response.");
        }

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        if (!root.TryGetProperty("streams", out JsonElement streams) ||
            streams.ValueKind != JsonValueKind.Array ||
            streams.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("No readable video stream was found in this file.");
        }

        JsonElement videoStream = streams[0];

        int width = ReadPositiveInt(videoStream, "width");
        int height = ReadPositiveInt(videoStream, "height");
        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException("Video stream has invalid dimensions.");
        }

        string codec = videoStream.TryGetProperty("codec_name", out JsonElement codecElement) &&
                       codecElement.ValueKind == JsonValueKind.String &&
                       !string.IsNullOrWhiteSpace(codecElement.GetString())
            ? codecElement.GetString()!.Trim().ToLowerInvariant()
            : "unknown";

        double fps = ParseFrameRate(videoStream, "avg_frame_rate");
        if (fps <= 0.1)
        {
            fps = ParseFrameRate(videoStream, "r_frame_rate");
        }

        if (fps <= 0.1 || fps > 240.0)
        {
            fps = 25.0;
        }

        double duration = ReadPositiveDouble(videoStream, "duration");
        if (duration <= 0.0 && root.TryGetProperty("format", out JsonElement formatElement))
        {
            duration = ReadPositiveDouble(formatElement, "duration");
        }

        long totalFrames = ReadPositiveLong(videoStream, "nb_frames");
        if (totalFrames <= 0 && duration > 0.0)
        {
            totalFrames = Math.Max(1L, (long)Math.Round(duration * fps, MidpointRounding.AwayFromZero));
        }

        if (duration <= 0.0 && totalFrames > 0)
        {
            duration = totalFrames / fps;
        }

        return new VideoTechnicalMetadata(
            DurationSeconds: Math.Round(duration, 3),
            Fps: Math.Round(fps, 3),
            Width: width,
            Height: height,
            TotalFrames: totalFrames,
            Codec: codec);
    }

    private static int ReadPositiveInt(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement prop))
        {
            return 0;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int num) && num > 0)
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
            parsed > 0)
        {
            return parsed;
        }

        return 0;
    }

    private static long ReadPositiveLong(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement prop))
        {
            return 0;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long num) && num > 0)
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) &&
            parsed > 0)
        {
            return parsed;
        }

        return 0;
    }

    private static double ReadPositiveDouble(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement prop))
        {
            return 0.0;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double num) && double.IsFinite(num) && num > 0)
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed) && parsed > 0)
        {
            return parsed;
        }

        return 0.0;
    }

    private static double ParseFrameRate(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind != JsonValueKind.String)
        {
            return 0.0;
        }

        string? raw = prop.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0.0;
        }

        int slashIndex = raw.IndexOf('/');
        if (slashIndex > 0)
        {
            if (double.TryParse(raw[..slashIndex], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
                double.TryParse(raw[(slashIndex + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
                den > 0.0 && num > 0.0)
            {
                double rate = num / den;
                return double.IsFinite(rate) ? rate : 0.0;
            }

            return 0.0;
        }

        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double direct) &&
               double.IsFinite(direct) && direct > 0.0
            ? direct
            : 0.0;
    }

    private static async Task<ProcessExecutionResult> RunProcessAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // Always use ArgumentList so spaces and Polish diacritics in Windows paths are passed safely
        // without shell interpolation or argument injection risks.
        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"Failed to start external process '{executable}'.");
            }
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not execute '{executable}'. Verify FFmpeg/FFprobe is installed and available on PATH (or configure its path in appsettings.json).",
                ex);
        }

        // Enforce a per-command safety timeout linked to the user's CancellationToken so a corrupt
        // video stream cannot hang FFmpeg/FFprobe indefinitely.
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(PerCommandTimeout);
        CancellationToken effectiveToken = linkedCts.Token;

        // Drain stdout and stderr concurrently to avoid OS pipe buffer deadlocks.
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(effectiveToken);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(effectiveToken);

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
                // Process may have exited between check and Kill.
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            throw new TimeoutException(
                $"External media command '{executable}' timed out after {PerCommandTimeout.TotalSeconds:0} seconds.");
        }

        string stdout = await stdoutTask;
        string stderr = await stderrTask;

        return new ProcessExecutionResult(process.ExitCode, stdout, stderr);
    }

    private static string TruncateError(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
        {
            return "No diagnostic output.";
        }

        string clean = stderr.Trim();
        return clean.Length <= 300 ? clean : clean[..300] + "...";
    }

    private sealed record ProcessExecutionResult(int ExitCode, string StandardOutput, string StandardError);
}
