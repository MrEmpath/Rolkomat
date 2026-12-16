using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Rollkomat.Core.Scanning;

namespace Rollkomat.Core.Media;

/// <summary>
/// Read-only FFmpeg fallback transcoder for the Workspace Clip Preview window.
/// Invoked only when native WPF MediaElement cannot decode a source video's codec or container.
/// Original source clips are never modified.
/// </summary>
public sealed class FfmpegClipPreviewTranscodeService : IClipPreviewTranscodeService
{
    private const int MaxPreviewWidthPixels = 960;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TranscodeTimeout = TimeSpan.FromMinutes(3);
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;

    public FfmpegClipPreviewTranscodeService(string ffmpegPath = "ffmpeg", string ffprobePath = "ffprobe")
    {
        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath) ? "ffmpeg" : ffmpegPath.Trim();
        _ffprobePath = string.IsNullOrWhiteSpace(ffprobePath) ? "ffprobe" : ffprobePath.Trim();
    }

    /// <inheritdoc />
    public async Task<VideoDisplayOrientation> ProbeDisplayOrientationAsync(
        string sourceVideoPath,
        CancellationToken cancellationToken)
    {
        string normalizedPath;
        try
        {
            normalizedPath = ValidateSourceVideoPath(sourceVideoPath);
        }
        catch (ArgumentException)
        {
            return new VideoDisplayOrientation(0, 0, 0);
        }

        if (!File.Exists(normalizedPath))
        {
            return new VideoDisplayOrientation(0, 0, 0);
        }

        string[] arguments =
        [
            "-v", "error",
            "-select_streams", "v:0",
            "-show_entries", "stream=width,height:stream_tags=rotate:stream_side_data=rotation",
            "-of", "json",
            normalizedPath
        ];

        try
        {
            (int exitCode, string stdout, _) = await RunProcessAsync(_ffprobePath, arguments, ProbeTimeout, cancellationToken);
            if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                return new VideoDisplayOrientation(0, 0, 0);
            }

            return ParseOrientationJson(stdout);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new VideoDisplayOrientation(0, 0, 0);
        }
    }

    internal static VideoDisplayOrientation ParseOrientationJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new VideoDisplayOrientation(0, 0, 0);
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("streams", out JsonElement streams) ||
                streams.ValueKind != JsonValueKind.Array ||
                streams.GetArrayLength() == 0)
            {
                return new VideoDisplayOrientation(0, 0, 0);
            }

            JsonElement stream = streams[0];
            int width = ReadInt(stream, "width");
            int height = ReadInt(stream, "height");

            // FFprobe displaymatrix side_data rotation is counter-clockwise (e.g., -90 means rotate +90 deg clockwise to display upright).
            if (stream.TryGetProperty("side_data_list", out JsonElement sideDataList) &&
                sideDataList.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in sideDataList.EnumerateArray())
                {
                    if (TryReadDouble(item, "rotation", out double ccwRotation))
                    {
                        int clockwise = NormalizeRightAngleDegrees(-ccwRotation);
                        return new VideoDisplayOrientation(width, height, clockwise);
                    }
                }
            }

            // Legacy container tag "rotate" stores clockwise degrees directly.
            if (stream.TryGetProperty("tags", out JsonElement tags) &&
                tags.ValueKind == JsonValueKind.Object &&
                TryReadDouble(tags, "rotate", out double cwTagRotation))
            {
                int clockwise = NormalizeRightAngleDegrees(cwTagRotation);
                return new VideoDisplayOrientation(width, height, clockwise);
            }

            return new VideoDisplayOrientation(width, height, 0);
        }
        catch (JsonException)
        {
            return new VideoDisplayOrientation(0, 0, 0);
        }
    }

    private static int NormalizeRightAngleDegrees(double degrees)
    {
        if (!double.IsFinite(degrees))
        {
            return 0;
        }

        int rounded = (int)Math.Round(degrees / 90.0, MidpointRounding.AwayFromZero) * 90;
        int normalized = ((rounded % 360) + 360) % 360;
        return normalized is 90 or 180 or 270 ? normalized : 0;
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

        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return 0;
    }

    private static bool TryReadDouble(JsonElement element, string propertyName, out double value)
    {
        value = 0.0;
        if (!element.TryGetProperty(propertyName, out JsonElement prop))
        {
            return false;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double num) && double.IsFinite(num))
        {
            value = num;
            return true;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<ClipPreviewTranscodeResult> TranscodeCompatiblePreviewAsync(
        string sourceVideoPath,
        CancellationToken cancellationToken)
    {
        string normalizedPath = ValidateSourceVideoPath(sourceVideoPath);
        if (!File.Exists(normalizedPath))
        {
            throw new FileNotFoundException("Source video file was not found on disk.", normalizedPath);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "Rollkomat", $"clip-preview-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string outputPath = Path.Combine(tempDir, "clip_preview.mp4");

        // Transcode strictly read-only to baseline 8-bit H.264 + optional AAC with faststart
        // so Windows Media Foundation / WPF MediaElement can play any FFmpeg-decodable format.
        string[] arguments =
        [
            "-nostdin",
            "-hide_banner",
            "-loglevel", "error",
            "-i", normalizedPath,
            "-map", "0:v:0",
            "-map", "0:a:0?",
            "-vf", $"scale='min({MaxPreviewWidthPixels},iw)':-2,format=yuv420p",
            "-c:v", "libx264",
            "-preset", "ultrafast",
            "-crf", "25",
            "-pix_fmt", "yuv420p",
            "-c:a", "aac",
            "-b:a", "128k",
            "-movflags", "+faststart",
            "-y",
            outputPath
        ];

        try
        {
            (int exitCode, _, string stderr) = await RunProcessAsync(_ffmpegPath, arguments, TranscodeTimeout, cancellationToken);
            if (exitCode != 0 || !File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
            {
                string detail = string.IsNullOrWhiteSpace(stderr)
                    ? $"exit code {exitCode}"
                    : stderr.Trim();
                throw new InvalidOperationException($"FFmpeg could not prepare a compatible preview: {detail}");
            }

            return new ClipPreviewTranscodeResult(outputPath, tempDir);
        }
        catch (Exception)
        {
            SafeDeleteTempDirectory(tempDir);
            throw;
        }
    }

    /// <inheritdoc />
    public void SafeDeleteTempDirectory(string? tempDirectory)
    {
        if (string.IsNullOrWhiteSpace(tempDirectory))
        {
            return;
        }

        try
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
        catch (Exception)
        {
            // Best-effort temp cleanup.
        }
    }

    private static string ValidateSourceVideoPath(string sourceVideoPath)
    {
        if (string.IsNullOrWhiteSpace(sourceVideoPath) || sourceVideoPath.Length > 2048)
        {
            throw new ArgumentException("Source video path cannot be empty.", nameof(sourceVideoPath));
        }

        string trimmed = sourceVideoPath.Trim();
        if (trimmed.Any(char.IsControl))
        {
            throw new ArgumentException("Source video path contains invalid control characters.", nameof(sourceVideoPath));
        }

        string[] segments = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => string.Equals(s, "..", StringComparison.Ordinal)))
        {
            throw new ArgumentException("Source video path cannot contain parent directory traversal ('..').", nameof(sourceVideoPath));
        }

        string extension = Path.GetExtension(trimmed);
        if (!VideoFileDiscoveryService.SupportedVideoExtensions.Contains(extension))
        {
            throw new ArgumentException($"Unsupported video extension '{extension}'.", nameof(sourceVideoPath));
        }

        return Path.GetFullPath(trimmed);
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunProcessAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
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
                throw new InvalidOperationException($"Failed to start '{executablePath}'.");
            }
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                $"Executable '{executablePath}' could not be started. Ensure FFmpeg/FFprobe is installed and configured.",
                ex);
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException($"Process '{executablePath}' timed out.");
        }

        string stdout = await stdoutTask;
        string stderr = await stderrTask;
        return (process.ExitCode, stdout, stderr);
    }

    private static void TryKillProcess(Process process)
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
            // Ignore race conditions when the process exits concurrently.
        }
    }
}
