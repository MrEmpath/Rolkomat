using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Export;
using Rollkomat.Core.Scanning;
using Rollkomat.Core.Validation;

namespace Rollkomat.Core.Media;

/// <summary>
/// Read-only FFprobe implementation inspecting source video clips, still images, and .mp3 tracks
/// prior to VEGAS Pro 19 timeline export (detecting actual durations and audio-stream presence safely).
/// </summary>
public sealed class FfmpegExportMediaProbeService : IExportMediaProbeService
{
    private static readonly TimeSpan PerProbeTimeout = TimeSpan.FromSeconds(30);
    private readonly string _ffprobePath;

    public FfmpegExportMediaProbeService(string ffprobePath = "ffprobe")
    {
        _ffprobePath = string.IsNullOrWhiteSpace(ffprobePath) ? "ffprobe" : ffprobePath.Trim();
    }

    /// <inheritdoc />
    public async Task<ExportMediaProbeInfo> ProbeAssetAsync(
        string filePath,
        WorkspaceAssetKind kind,
        int fallbackWidth,
        int fallbackHeight,
        double fallbackFps,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), "Unsupported workspace asset kind.");
        }

        if (!ReelProjectValidator.IsSafeAbsolutePath(filePath, out string reason))
        {
            throw new ArgumentException($"Invalid source media path: {reason}", nameof(filePath));
        }

        string trimmed = filePath.Trim();
        string ext = Path.GetExtension(trimmed);
        if (kind == WorkspaceAssetKind.Video && !VideoFileDiscoveryService.SupportedVideoExtensions.Contains(ext))
        {
            throw new ArgumentException($"Unsupported video file extension '{ext}'.", nameof(filePath));
        }

        if (kind == WorkspaceAssetKind.StillImage && !ReelProjectValidator.SupportedImageExtensions.Contains(ext))
        {
            throw new ArgumentException($"Unsupported still image file extension '{ext}'.", nameof(filePath));
        }

        if (!File.Exists(trimmed))
        {
            throw new FileNotFoundException("Source media file was not found.", trimmed);
        }

        string[] args =
        [
            "-v", "error",
            "-show_entries", "stream=codec_type,width,height,channels,sample_rate,avg_frame_rate,r_frame_rate,duration",
            "-show_entries", "format=duration",
            "-of", "json",
            trimmed
        ];

        (int exitCode, string stdout, string stderr) = await RunFfprobeAsync(args, cancellationToken);
        if (exitCode != 0)
        {
            if (kind == WorkspaceAssetKind.StillImage)
            {
                // Gracefully fall back to project target dimensions if ffprobe cannot parse an unusual image container.
                return new ExportMediaProbeInfo(
                    FilePath: trimmed,
                    HasAudioStream: false,
                    AudioChannels: 0,
                    AudioSampleRate: 0,
                    ActualDurationSeconds: 0.0,
                    Width: Math.Max(16, fallbackWidth),
                    Height: Math.Max(16, fallbackHeight),
                    SourceFps: Math.Max(1.0, fallbackFps));
            }

            throw new InvalidOperationException(
                $"FFprobe could not inspect source video '{Path.GetFileName(trimmed)}' (exit code {exitCode}): {Truncate(stderr, 220)}");
        }

        return ParseProbeResponse(trimmed, kind, stdout, fallbackWidth, fallbackHeight, fallbackFps);
    }

    /// <inheritdoc />
    public async Task<ExportMediaProbeInfo> ProbeAudioTrackAsync(
        string audioFilePath,
        CancellationToken cancellationToken)
    {
        if (!ReelProjectValidator.IsSafeAbsolutePath(audioFilePath, out string reason))
        {
            throw new ArgumentException($"Invalid audio track path: {reason}", nameof(audioFilePath));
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

        string[] args =
        [
            "-v", "error",
            "-show_entries", "stream=codec_type,channels,sample_rate,duration",
            "-show_entries", "format=duration",
            "-of", "json",
            trimmed
        ];

        (int exitCode, string stdout, string stderr) = await RunFfprobeAsync(args, cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"FFprobe could not inspect audio track '{Path.GetFileName(trimmed)}' (exit code {exitCode}): {Truncate(stderr, 220)}");
        }

        ExportMediaProbeInfo info = ParseProbeResponse(trimmed, WorkspaceAssetKind.Video, stdout, 0, 0, 30.0);
        if (info.ActualDurationSeconds <= 0.0)
        {
            throw new InvalidOperationException($"Audio track '{Path.GetFileName(trimmed)}' has no readable duration.");
        }

        return info with
        {
            HasAudioStream = true,
            AudioChannels = info.AudioChannels > 0 ? info.AudioChannels : 2,
            AudioSampleRate = info.AudioSampleRate > 0 ? info.AudioSampleRate : 44100
        };
    }

    internal static ExportMediaProbeInfo ParseProbeResponse(
        string filePath,
        WorkspaceAssetKind kind,
        string json,
        int fallbackWidth,
        int fallbackHeight,
        double fallbackFps)
    {
        int width = Math.Max(0, fallbackWidth);
        int height = Math.Max(0, fallbackHeight);
        double fps = fallbackFps > 0.1 ? fallbackFps : 30.0;
        double duration = 0.0;
        bool hasAudio = false;
        int audioChannels = 0;
        int audioSampleRate = 0;

        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;

                if (root.TryGetProperty("format", out JsonElement format) && format.ValueKind == JsonValueKind.Object)
                {
                    duration = ReadPositiveDouble(format, "duration");
                }

                if (root.TryGetProperty("streams", out JsonElement streams) && streams.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement stream in streams.EnumerateArray())
                    {
                        if (stream.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        string codecType = stream.TryGetProperty("codec_type", out JsonElement ct) && ct.ValueKind == JsonValueKind.String
                            ? ct.GetString()?.Trim().ToLowerInvariant() ?? string.Empty
                            : string.Empty;

                        if (codecType == "video")
                        {
                            int w = ReadPositiveInt(stream, "width");
                            int h = ReadPositiveInt(stream, "height");
                            if (w > 0 && h > 0)
                            {
                                width = w;
                                height = h;
                            }

                            if (kind == WorkspaceAssetKind.Video)
                            {
                                double streamFps = ParseFrameRate(stream, "avg_frame_rate");
                                if (streamFps <= 0.1)
                                {
                                    streamFps = ParseFrameRate(stream, "r_frame_rate");
                                }

                                if (streamFps is > 0.1 and <= 240.0)
                                {
                                    fps = Math.Round(streamFps, 3);
                                }

                                if (duration <= 0.0)
                                {
                                    duration = ReadPositiveDouble(stream, "duration");
                                }
                            }
                        }
                        else if (codecType == "audio" && kind != WorkspaceAssetKind.StillImage)
                        {
                            hasAudio = true;
                            int ch = ReadPositiveInt(stream, "channels");
                            int sr = ReadPositiveInt(stream, "sample_rate");
                            if (ch > 0 && audioChannels == 0)
                            {
                                audioChannels = ch;
                            }

                            if (sr > 0 && audioSampleRate == 0)
                            {
                                audioSampleRate = sr;
                            }

                            if (duration <= 0.0)
                            {
                                duration = ReadPositiveDouble(stream, "duration");
                            }
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Fall back to safe defaults; TimelineExportOrchestrator falls back to validated slot bounds if probe duration is 0.
            }
        }

        if (kind == WorkspaceAssetKind.StillImage)
        {
            hasAudio = false;
            audioChannels = 0;
            audioSampleRate = 0;
            duration = 0.0;
        }
        else if (hasAudio)
        {
            if (audioChannels <= 0) audioChannels = 2;
            if (audioSampleRate <= 0) audioSampleRate = 48000;
        }

        return new ExportMediaProbeInfo(
            FilePath: filePath,
            HasAudioStream: hasAudio,
            AudioChannels: audioChannels,
            AudioSampleRate: audioSampleRate,
            ActualDurationSeconds: Math.Round(duration, 3),
            Width: width,
            Height: height,
            SourceFps: fps);
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunFfprobeAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _ffprobePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"Failed to start '{_ffprobePath}'.");
            }
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not execute '{_ffprobePath}'. Verify FFmpeg/FFprobe is installed and available on PATH.",
                ex);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(PerProbeTimeout);

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(linkedCts.Token);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token);
            string stdout = await stdoutTask;
            string stderr = await stderrTask;
            return (process.ExitCode, stdout, stderr);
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
                // Ignore concurrent exit.
            }

            _ = stdoutTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = stderrTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            throw new TimeoutException($"FFprobe timed out after {PerProbeTimeout.TotalSeconds:0} seconds.");
        }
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

        int slash = raw.IndexOf('/');
        if (slash > 0)
        {
            if (double.TryParse(raw[..slash], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
                double.TryParse(raw[(slash + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
                num > 0.0 && den > 0.0)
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

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "No diagnostic output.";
        }

        string clean = value.Trim();
        return clean.Length <= maxLength ? clean : clean[..maxLength] + "...";
    }
}
