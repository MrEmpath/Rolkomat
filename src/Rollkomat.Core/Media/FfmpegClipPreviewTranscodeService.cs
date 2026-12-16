using System.ComponentModel;
using System.Diagnostics;
using System.Text;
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
    private static readonly TimeSpan TranscodeTimeout = TimeSpan.FromMinutes(3);
    private readonly string _ffmpegPath;

    public FfmpegClipPreviewTranscodeService(string ffmpegPath = "ffmpeg")
    {
        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath) ? "ffmpeg" : ffmpegPath.Trim();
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
            (int exitCode, string stderr) = await RunFfmpegAsync(arguments, cancellationToken);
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

    private async Task<(int ExitCode, string StandardError)> RunFfmpegAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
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
                throw new InvalidOperationException($"Failed to start FFmpeg ('{_ffmpegPath}').");
            }
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                $"FFmpeg executable '{_ffmpegPath}' could not be started. Ensure FFmpeg is installed and configured.",
                ex);
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TranscodeTimeout);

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

            throw new TimeoutException("FFmpeg temporary clip preview transcoding timed out.");
        }

        await stdoutTask;
        string stderr = await stderrTask;
        return (process.ExitCode, stderr);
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
