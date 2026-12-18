using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Editor;
using Rollkomat.Core.Editor;
using Rollkomat.Core.Validation;

namespace Rollkomat.Core.Media;

/// <summary>
/// Read-only FFmpeg/FFprobe implementation for Module 3 Stage 3A media probing and instant
/// playhead frame preview extraction using in-memory JPEG piping (zero temp files, read-only source access).
/// </summary>
public sealed class FfmpegEditorFramePreviewService : IEditorFramePreviewService
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);
    private readonly AppSettings _appSettings;
    private readonly Func<VideoEditorSettings> _getEditorSettings;

    public FfmpegEditorFramePreviewService(
        AppSettings appSettings,
        Func<VideoEditorSettings>? getEditorSettings = null)
    {
        _appSettings = appSettings ?? throw new ArgumentNullException(nameof(appSettings));
        _getEditorSettings = getEditorSettings ?? VideoEditorSettings.CreateDefault;
    }

    /// <inheritdoc />
    public async Task<EditorProbedMediaInfo> ProbeMediaAsync(
        string filePath,
        double defaultStillDurationSeconds,
        CancellationToken cancellationToken)
    {
        if (!ReelProjectValidator.IsSafeAbsolutePath(filePath, out string reason))
        {
            throw new ArgumentException($"Invalid media path: {reason}", nameof(filePath));
        }

        string normalized = Path.GetFullPath(filePath.Trim());
        if (!File.Exists(normalized))
        {
            throw new FileNotFoundException("Source media file was not found.", normalized);
        }

        if (!EditorTimelineValidator.TryClassifyMediaPath(normalized, out EditorClipKind kind))
        {
            throw new InvalidOperationException($"Unsupported media extension '{Path.GetExtension(normalized)}'.");
        }

        double safeStillDuration = double.IsFinite(defaultStillDurationSeconds)
            ? Math.Clamp(defaultStillDurationSeconds, 0.5, 30.0)
            : 3.0;

        if (kind == EditorClipKind.StillImage)
        {
            return new EditorProbedMediaInfo(
                FilePath: normalized,
                Kind: EditorClipKind.StillImage,
                DurationSeconds: safeStillDuration,
                HasAudioStream: false,
                Width: 0,
                Height: 0,
                Fps: 0.0);
        }

        PortableToolResolution resolution = PortableToolPathResolver.Resolve(_appSettings, _getEditorSettings());
        string[] args =
        [
            "-v", "error",
            "-show_entries", "stream=codec_type,codec_name,width,height,avg_frame_rate,r_frame_rate,duration",
            "-show_entries", "format=duration",
            "-of", "json",
            normalized
        ];

        (int exitCode, string stdOut, string stdErr) = await RunTextProcessAsync(resolution.FfprobeExecutablePath, args, cancellationToken);
        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdOut))
        {
            throw new InvalidOperationException(
                $"FFprobe could not inspect '{Path.GetFileName(normalized)}' (exit {exitCode}): {TrimError(stdErr)}");
        }

        return ParseProbeOutput(normalized, kind, stdOut);
    }

    /// <inheritdoc />
    public async Task<byte[]?> ExtractVideoFrameJpegAsync(
        string videoFilePath,
        double sourceTimestampSeconds,
        int maxWidthPixels,
        CancellationToken cancellationToken)
    {
        if (!ReelProjectValidator.IsSafeAbsolutePath(videoFilePath, out _))
        {
            return null;
        }

        string normalized = Path.GetFullPath(videoFilePath.Trim());
        if (!File.Exists(normalized))
        {
            return null;
        }

        int clampedWidth = Math.Clamp(maxWidthPixels, 240, 1920);
        double clampedTs = double.IsFinite(sourceTimestampSeconds) ? Math.Max(0.0, sourceTimestampSeconds) : 0.0;
        PortableToolResolution resolution = PortableToolPathResolver.Resolve(_appSettings, _getEditorSettings());

        byte[]? bytes = await TryExtractFrameBytesAsync(resolution.FfmpegExecutablePath, normalized, clampedTs, clampedWidth, cancellationToken);
        if ((bytes is null || bytes.Length == 0) && clampedTs > 0.25)
        {
            // Fast keyframe seek right at EOF can yield 0 frames on Long-GOP H.264/HEVC streams; retry slightly earlier.
            bytes = await TryExtractFrameBytesAsync(
                resolution.FfmpegExecutablePath,
                normalized,
                Math.Max(0.0, clampedTs - 0.5),
                clampedWidth,
                cancellationToken);
        }

        return bytes is { Length: > 0 } ? bytes : null;
    }

    private static async Task<byte[]?> TryExtractFrameBytesAsync(
        string ffmpegExecutable,
        string videoFilePath,
        double timestampSeconds,
        int maxWidthPixels,
        CancellationToken cancellationToken)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = ffmpegExecutable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        // Strictly read-only input (-i) piped as a single downscaled JPEG to stdout (pipe:1), writing zero files.
        string[] args =
        [
            "-nostdin",
            "-hide_banner",
            "-loglevel", "error",
            "-ss", timestampSeconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", videoFilePath,
            "-frames:v", "1",
            "-vf", $"scale='min({maxWidthPixels},iw)':-2,format=yuvj420p",
            "-f", "image2pipe",
            "-vcodec", "mjpeg",
            "-q:v", "4",
            "pipe:1"
        ];

        foreach (string arg in args)
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            return null;
        }

        using var memory = new MemoryStream();
        Task copyTask = process.StandardOutput.BaseStream.CopyToAsync(memory, cancellationToken);
        Task<string> errTask = process.StandardError.ReadToEndAsync(cancellationToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(CommandTimeout);

        try
        {
            await Task.WhenAll(copyTask, errTask, process.WaitForExitAsync(timeoutCts.Token));
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return null;
        }

        return process.ExitCode == 0 && memory.Length > 0 ? memory.ToArray() : null;
    }

    internal static EditorProbedMediaInfo ParseProbeOutput(string normalizedPath, EditorClipKind kind, string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        int width = 0;
        int height = 0;
        double fps = 0.0;
        string videoCodec = string.Empty;
        bool hasAudio = false;
        double streamDuration = 0.0;

        if (root.TryGetProperty("streams", out JsonElement streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement stream in streams.EnumerateArray())
            {
                string? codecType = stream.TryGetProperty("codec_type", out JsonElement ct) ? ct.GetString() : null;
                if (string.Equals(codecType, "video", StringComparison.OrdinalIgnoreCase) && width == 0)
                {
                    width = ReadInt(stream, "width");
                    height = ReadInt(stream, "height");
                    videoCodec = stream.TryGetProperty("codec_name", out JsonElement cn) && cn.ValueKind == JsonValueKind.String
                        ? (cn.GetString()?.Trim() ?? string.Empty)
                        : string.Empty;
                    fps = ParseRate(stream, "avg_frame_rate");
                    if (fps <= 0.1)
                    {
                        fps = ParseRate(stream, "r_frame_rate");
                    }

                    double d = ReadDouble(stream, "duration");
                    if (d > streamDuration)
                    {
                        streamDuration = d;
                    }
                }
                else if (string.Equals(codecType, "audio", StringComparison.OrdinalIgnoreCase))
                {
                    hasAudio = true;
                    double d = ReadDouble(stream, "duration");
                    if (d > streamDuration)
                    {
                        streamDuration = d;
                    }
                }
            }
        }

        double formatDuration = 0.0;
        if (root.TryGetProperty("format", out JsonElement format) && format.ValueKind == JsonValueKind.Object)
        {
            formatDuration = ReadDouble(format, "duration");
        }

        double finalDuration = formatDuration > 0.05 ? formatDuration : streamDuration;
        if (!double.IsFinite(finalDuration) || finalDuration <= 0.05)
        {
            finalDuration = 5.0;
        }

        return new EditorProbedMediaInfo(
            FilePath: normalizedPath,
            Kind: kind,
            DurationSeconds: Math.Round(finalDuration, 3),
            HasAudioStream: kind == EditorClipKind.Audio || hasAudio,
            Width: width,
            Height: height,
            Fps: fps > 0.1 && fps <= 240.0 ? Math.Round(fps, 3) : 0.0,
            VideoCodec: videoCodec);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunTextProcessAsync(
        string executable,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (string arg in args)
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            return (-1, string.Empty, $"Executable '{executable}' was not found.");
        }

        Task<string> outTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> errTask = process.StandardError.ReadToEndAsync(cancellationToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(CommandTimeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return (-2, string.Empty, "FFprobe timed out.");
        }

        return (process.ExitCode, await outTask, await errTask);
    }

    private static int ReadInt(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement prop))
        {
            return 0;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int num))
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return 0;
    }

    private static double ReadDouble(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement prop))
        {
            return 0.0;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double num) && double.IsFinite(num))
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed))
        {
            return parsed;
        }

        return 0.0;
    }

    private static double ParseRate(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind != JsonValueKind.String)
        {
            return 0.0;
        }

        string? raw = prop.GetString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0.0;
        }

        string[] parts = raw.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
            den > 0.0)
        {
            double rate = num / den;
            return double.IsFinite(rate) ? rate : 0.0;
        }

        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double plain) && double.IsFinite(plain)
            ? plain
            : 0.0;
    }

    private static string TrimError(string error)
    {
        string trimmed = string.IsNullOrWhiteSpace(error) ? "unknown error" : error.Trim();
        return trimmed.Length <= 240 ? trimmed : trimmed[..240] + "...";
    }

    private static void TryKill(Process process)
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
            // Ignore already-exited processes.
        }
    }
}
