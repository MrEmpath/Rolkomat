using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rollkomat.Core.Scanning;

namespace Rollkomat.Core.Media;

/// <summary>
/// Read-only FFmpeg/FFprobe implementation that extracts 25%, 50%, and 75% video thumbnails
/// and caches them in a single sidecar file (<c>&lt;clip&gt;.rollkomat.thumbs</c>) next to the video,
/// falling back cleanly to <c>%LocalAppData%\Rollkomat\ThumbCache</c> when the source folder is read-only.
/// Original video files are never modified.
/// </summary>
public sealed class FfmpegWorkspaceThumbnailService : IWorkspaceThumbnailService
{
    public const string ThumbnailCacheSuffix = ".rollkomat.thumbs";
    private const string CurrentSchemaVersion = "1.0";
    private const int ThumbnailWidthPixels = 272;
    private const int MaxBase64BytesPerThumb = 512 * 1024;
    private static readonly TimeSpan PerCommandTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;
    private readonly string _fallbackCacheDirectory;

    public FfmpegWorkspaceThumbnailService(
        string ffmpegPath = "ffmpeg",
        string ffprobePath = "ffprobe",
        string? fallbackCacheDirectory = null)
    {
        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath) ? "ffmpeg" : ffmpegPath.Trim();
        _ffprobePath = string.IsNullOrWhiteSpace(ffprobePath) ? "ffprobe" : ffprobePath.Trim();
        _fallbackCacheDirectory = string.IsNullOrWhiteSpace(fallbackCacheDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Rollkomat",
                "ThumbCache")
            : fallbackCacheDirectory.Trim();
    }

    /// <summary>
    /// Computes the collision-free thumbnail cache path stored next to a source video clip
    /// (for example, <c>clip01.mp4</c> -> <c>clip01.mp4.rollkomat.thumbs</c>).
    /// </summary>
    public static string GetSidecarThumbnailCachePath(string videoFilePath)
    {
        ValidateVideoPathOrThrow(videoFilePath);
        return videoFilePath.Trim() + ThumbnailCacheSuffix;
    }

    /// <inheritdoc />
    public async Task<WorkspaceClipThumbnails?> GetOrGenerateVideoThumbnailsAsync(
        string videoFilePath,
        double? knownDurationSeconds,
        CancellationToken cancellationToken)
    {
        if (!TryValidateVideoPath(videoFilePath, out string normalizedPath))
        {
            return null;
        }

        if (!File.Exists(normalizedPath))
        {
            return null;
        }

        FileInfo sourceInfo;
        try
        {
            sourceInfo = new FileInfo(normalizedPath);
            if (!sourceInfo.Exists || sourceInfo.Length <= 0)
            {
                return null;
            }
        }
        catch (Exception)
        {
            return null;
        }

        long sourceSize = sourceInfo.Length;
        long sourceWriteTicks = sourceInfo.LastWriteTimeUtc.Ticks;

        string sidecarCachePath = normalizedPath + ThumbnailCacheSuffix;
        string fallbackCachePath = GetFallbackCachePath(normalizedPath);

        // Prefer the sidecar cache beside the video; fall back to %LocalAppData% cache if present.
        WorkspaceClipThumbnails? cached = await TryReadValidCacheAsync(sidecarCachePath, sourceSize, sourceWriteTicks, cancellationToken)
            ?? await TryReadValidCacheAsync(fallbackCachePath, sourceSize, sourceWriteTicks, cancellationToken);
        if (cached is not null)
        {
            return cached;
        }

        cancellationToken.ThrowIfCancellationRequested();

        double durationSeconds = knownDurationSeconds is > 0.05 && double.IsFinite(knownDurationSeconds.Value)
            ? knownDurationSeconds.Value
            : await ProbeDurationSecondsAsync(normalizedPath, cancellationToken);

        double[] timestamps = ComputeQuartileTimestamps(durationSeconds);
        string tempDir = Path.Combine(Path.GetTempPath(), "Rollkomat", $"thumbs-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(tempDir);

            byte[]? thumb25 = await ExtractSingleFrameJpegAsync(normalizedPath, timestamps[0], Path.Combine(tempDir, "t25.jpg"), cancellationToken);
            byte[]? thumb50 = await ExtractSingleFrameJpegAsync(normalizedPath, timestamps[1], Path.Combine(tempDir, "t50.jpg"), cancellationToken);
            byte[]? thumb75 = await ExtractSingleFrameJpegAsync(normalizedPath, timestamps[2], Path.Combine(tempDir, "t75.jpg"), cancellationToken);

            // If at least one frame decoded, backfill any missing slot from the nearest decoded frame
            // so ultra-short or unusual GOP clips still render cleanly.
            byte[]? fallback = thumb50 ?? thumb25 ?? thumb75;
            if (fallback is null)
            {
                return null;
            }

            thumb25 ??= fallback;
            thumb50 ??= fallback;
            thumb75 ??= fallback;

            double roundedDuration = double.IsFinite(durationSeconds) && durationSeconds > 0.0
                ? Math.Round(durationSeconds, 3)
                : 0.0;

            var cacheDocument = new ThumbnailCacheDocument
            {
                SchemaVersion = CurrentSchemaVersion,
                SourceFileSize = sourceSize,
                SourceLastWriteUtcTicks = sourceWriteTicks,
                DurationSeconds = roundedDuration,
                Thumb25Base64 = Convert.ToBase64String(thumb25),
                Thumb50Base64 = Convert.ToBase64String(thumb50),
                Thumb75Base64 = Convert.ToBase64String(thumb75)
            };

            await TryPersistCacheAsync(sidecarCachePath, fallbackCachePath, cacheDocument, cancellationToken);

            return new WorkspaceClipThumbnails(
                Thumb25JpegBytes: thumb25,
                Thumb50JpegBytes: thumb50,
                Thumb75JpegBytes: thumb75,
                DurationSeconds: roundedDuration,
                LoadedFromCache: false);
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    internal static double[] ComputeQuartileTimestamps(double durationSeconds)
    {
        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0.1)
        {
            return [0.0, 0.0, 0.0];
        }

        double maxSeek = Math.Max(0.0, durationSeconds - 0.05);
        return
        [
            Math.Round(Math.Clamp(durationSeconds * 0.25, 0.0, maxSeek), 3),
            Math.Round(Math.Clamp(durationSeconds * 0.50, 0.0, maxSeek), 3),
            Math.Round(Math.Clamp(durationSeconds * 0.75, 0.0, maxSeek), 3)
        ];
    }

    private async Task<double> ProbeDurationSecondsAsync(string videoFilePath, CancellationToken cancellationToken)
    {
        string[] arguments =
        [
            "-v", "error",
            "-select_streams", "v:0",
            "-show_entries", "stream=duration",
            "-show_entries", "format=duration",
            "-of", "json",
            videoFilePath
        ];

        ProcessResult result = await RunProcessAsync(_ffprobePath, arguments, cancellationToken);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return 0.0;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(result.StandardOutput);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("format", out JsonElement formatElement))
            {
                double formatDuration = ReadPositiveDouble(formatElement, "duration");
                if (formatDuration > 0.0)
                {
                    return formatDuration;
                }
            }

            if (root.TryGetProperty("streams", out JsonElement streams) &&
                streams.ValueKind == JsonValueKind.Array &&
                streams.GetArrayLength() > 0)
            {
                double streamDuration = ReadPositiveDouble(streams[0], "duration");
                if (streamDuration > 0.0)
                {
                    return streamDuration;
                }
            }
        }
        catch (JsonException)
        {
            // Fall back to 0s timestamp when probe output cannot be parsed.
        }

        return 0.0;
    }

    private async Task<byte[]?> ExtractSingleFrameJpegAsync(
        string videoFilePath,
        double timestampSeconds,
        string outputPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Fast input seek (-ss before -i) minimizes decode cost on 4K H.264/HEVC clips.
        string[] arguments =
        [
            "-nostdin",
            "-hide_banner",
            "-loglevel", "error",
            "-ss", Math.Max(0.0, timestampSeconds).ToString("0.###", CultureInfo.InvariantCulture),
            "-i", videoFilePath,
            "-frames:v", "1",
            "-vf", $"scale='min({ThumbnailWidthPixels},iw)':-2,format=yuvj420p",
            "-q:v", "4",
            "-y",
            outputPath
        ];

        ProcessResult result = await RunProcessAsync(_ffmpegPath, arguments, cancellationToken);
        if (result.ExitCode == 0 && File.Exists(outputPath))
        {
            byte[] bytes = await File.ReadAllBytesAsync(outputPath, cancellationToken);
            if (bytes.Length > 0)
            {
                return bytes;
            }
        }

        // Fallback to first decodable frame when keyframe seek lands past the final GOP.
        if (timestampSeconds > 0.0)
        {
            string[] fallbackArgs =
            [
                "-nostdin",
                "-hide_banner",
                "-loglevel", "error",
                "-i", videoFilePath,
                "-frames:v", "1",
                "-vf", $"scale='min({ThumbnailWidthPixels},iw)':-2,format=yuvj420p",
                "-q:v", "4",
                "-y",
                outputPath
            ];

            result = await RunProcessAsync(_ffmpegPath, fallbackArgs, cancellationToken);
            if (result.ExitCode == 0 && File.Exists(outputPath))
            {
                byte[] bytes = await File.ReadAllBytesAsync(outputPath, cancellationToken);
                if (bytes.Length > 0)
                {
                    return bytes;
                }
            }
        }

        return null;
    }

    private static async Task<WorkspaceClipThumbnails?> TryReadValidCacheAsync(
        string cacheFilePath,
        long expectedSourceSize,
        long expectedSourceWriteTicks,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(cacheFilePath))
        {
            return null;
        }

        try
        {
            string json = await File.ReadAllTextAsync(cacheFilePath, Encoding.UTF8, cancellationToken);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            ThumbnailCacheDocument? doc = JsonSerializer.Deserialize<ThumbnailCacheDocument>(json, SerializerOptions);
            if (doc is null ||
                !string.Equals(doc.SchemaVersion, CurrentSchemaVersion, StringComparison.Ordinal) ||
                doc.SourceFileSize != expectedSourceSize ||
                doc.SourceLastWriteUtcTicks != expectedSourceWriteTicks)
            {
                return null;
            }

            if (!TryDecodeJpegBase64(doc.Thumb25Base64, out byte[] thumb25) ||
                !TryDecodeJpegBase64(doc.Thumb50Base64, out byte[] thumb50) ||
                !TryDecodeJpegBase64(doc.Thumb75Base64, out byte[] thumb75))
            {
                return null;
            }

            double duration = double.IsFinite(doc.DurationSeconds) && doc.DurationSeconds >= 0.0
                ? doc.DurationSeconds
                : 0.0;

            return new WorkspaceClipThumbnails(thumb25, thumb50, thumb75, duration, LoadedFromCache: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Corrupted or unreadable cache files are transparently regenerated.
            return null;
        }
    }

    private static async Task TryPersistCacheAsync(
        string sidecarCachePath,
        string fallbackCachePath,
        ThumbnailCacheDocument document,
        CancellationToken cancellationToken)
    {
        string json = JsonSerializer.Serialize(document, SerializerOptions);

        if (await TryWriteAtomicUtf8Async(sidecarCachePath, json, cancellationToken))
        {
            return;
        }

        // Source directory may be read-only (e.g., SD card or network share); persist to %LocalAppData% fallback.
        await TryWriteAtomicUtf8Async(fallbackCachePath, json, cancellationToken);
    }

    private static async Task<bool> TryWriteAtomicUtf8Async(
        string targetPath,
        string content,
        CancellationToken cancellationToken)
    {
        string? directory = Path.GetDirectoryName(targetPath);
        string tempPath = targetPath + $".{Guid.NewGuid():N}.tmp";

        try
        {
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
            File.Move(tempPath, targetPath, overwrite: true);
            return true;
        }
        catch (OperationCanceledException)
        {
            SafeDeleteFile(tempPath);
            throw;
        }
        catch (Exception)
        {
            SafeDeleteFile(tempPath);
            return false;
        }
    }

    private string GetFallbackCachePath(string normalizedVideoPath)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedVideoPath.ToUpperInvariant()));
        string hex = Convert.ToHexString(hash).ToLowerInvariant();
        return Path.Combine(_fallbackCacheDirectory, hex + ThumbnailCacheSuffix);
    }

    private static bool TryDecodeJpegBase64(string? base64, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(base64) || base64.Length > MaxBase64BytesPerThumb * 2)
        {
            return false;
        }

        try
        {
            byte[] decoded = Convert.FromBase64String(base64);
            if (decoded.Length < 4 || decoded.Length > MaxBase64BytesPerThumb)
            {
                return false;
            }

            // Basic JPEG SOI header verification (FF D8) to reject corrupt cache entries.
            if (decoded[0] != 0xFF || decoded[1] != 0xD8)
            {
                return false;
            }

            bytes = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void ValidateVideoPathOrThrow(string videoFilePath)
    {
        if (!TryValidateVideoPath(videoFilePath, out _))
        {
            throw new ArgumentException("A valid supported source video path is required.", nameof(videoFilePath));
        }
    }

    private static bool TryValidateVideoPath(string? videoFilePath, out string normalizedPath)
    {
        normalizedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(videoFilePath) || videoFilePath.Length > 2048)
        {
            return false;
        }

        string trimmed = videoFilePath.Trim();
        if (trimmed.Any(char.IsControl) || ContainsParentTraversal(trimmed))
        {
            return false;
        }

        string extension = Path.GetExtension(trimmed);
        if (!VideoFileDiscoveryService.SupportedVideoExtensions.Contains(extension))
        {
            return false;
        }

        try
        {
            normalizedPath = Path.GetFullPath(trimmed);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool ContainsParentTraversal(string path)
    {
        string[] segments = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(segment => string.Equals(segment, "..", StringComparison.Ordinal));
    }

    private static double ReadPositiveDouble(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement prop))
        {
            return 0.0;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double num) && double.IsFinite(num) && num > 0.0)
        {
            return num;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed) &&
            parsed > 0.0)
        {
            return parsed;
        }

        return 0.0;
    }

    private static async Task<ProcessResult> RunProcessAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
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
                return new ProcessResult(-1, string.Empty, $"Failed to start '{executablePath}'.");
            }
        }
        catch (Win32Exception ex)
        {
            return new ProcessResult(-1, string.Empty, ex.Message);
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(PerCommandTimeout);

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

            return new ProcessResult(-1, string.Empty, "Timed out.");
        }

        string stdout = await stdoutTask;
        string stderr = await stderrTask;
        return new ProcessResult(process.ExitCode, stdout, stderr);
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

    private static void SafeDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // Best-effort temp cleanup.
        }
    }

    private static void SafeDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception)
        {
            // Best-effort temp cleanup.
        }
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

    private sealed class ThumbnailCacheDocument
    {
        [JsonPropertyName("schema_version")]
        public string SchemaVersion { get; set; } = CurrentSchemaVersion;

        [JsonPropertyName("source_file_size")]
        public long SourceFileSize { get; set; }

        [JsonPropertyName("source_last_write_utc_ticks")]
        public long SourceLastWriteUtcTicks { get; set; }

        [JsonPropertyName("duration_seconds")]
        public double DurationSeconds { get; set; }

        [JsonPropertyName("thumb_25_base64")]
        public string Thumb25Base64 { get; set; } = string.Empty;

        [JsonPropertyName("thumb_50_base64")]
        public string Thumb50Base64 { get; set; } = string.Empty;

        [JsonPropertyName("thumb_75_base64")]
        public string Thumb75Base64 { get; set; } = string.Empty;
    }
}
