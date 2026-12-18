using System.IO.Compression;
using Rollkomat.Core.Validation;

namespace Rollkomat.Core.Editor;

/// <summary>
/// Progress snapshot reported while downloading and staging official <c>FFmpeg Shared DLLs</c>.
/// </summary>
public sealed record FfmpegDownloadProgress(
    double Percent,
    long BytesReceived,
    long? TotalBytes,
    string StageMessage);

/// <summary>
/// Result returned after downloading and safely extracting <c>FFmpeg Shared DLLs</c>.
/// </summary>
public sealed record FfmpegDownloadResult(
    bool Succeeded,
    string TargetDirectory,
    int ExtractedFileCount,
    string Message);

/// <summary>
/// Downloads and safely stages ABI-matched Windows x64 <c>FFmpeg Shared DLLs</c> (plus portable
/// <c>ffmpeg.exe</c> / <c>ffprobe.exe</c>) from official <c>BtbN/FFmpeg-Builds</c> releases.
/// Enforces HTTPS host allow-listing, strict Zip-Slip protection, ABI verification, and atomic cleanup.
/// </summary>
public sealed class FfmpegSharedDownloaderService
{
    private readonly HttpClient _httpClient;

    public FfmpegSharedDownloaderService(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    /// <summary>
    /// Downloads the pinned FFmpeg Shared zip archive and extracts <c>bin/*.dll</c>, <c>ffmpeg.exe</c>,
    /// and <c>ffprobe.exe</c> safely into <paramref name="targetDirectory"/>.
    /// </summary>
    public async Task<FfmpegDownloadResult> DownloadAndInstallAsync(
        string targetDirectory,
        IProgress<FfmpegDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!ReelProjectValidator.IsSafeAbsolutePath(targetDirectory, out string pathError))
        {
            return new FfmpegDownloadResult(false, string.Empty, 0, $"Invalid destination directory: {pathError}");
        }

        if (!Uri.TryCreate(FfmpegSharedRuntimeCatalog.OfficialSharedArchiveUrl, UriKind.Absolute, out Uri? downloadUri) ||
            !FfmpegSharedRuntimeCatalog.IsAllowedDownloadUri(downloadUri))
        {
            return new FfmpegDownloadResult(false, string.Empty, 0, "Download URL failed HTTPS host allow-list validation.");
        }

        string normalizedTarget = Path.GetFullPath(targetDirectory.Trim());
        string tempRoot = Path.Combine(Path.GetTempPath(), "Rollkomat", $"ffmpeg-dl-{Guid.NewGuid():N}");
        string zipPath = Path.Combine(tempRoot, FfmpegSharedRuntimeCatalog.OfficialSharedArchiveFileName);
        string stagingDir = Path.Combine(tempRoot, "staged");

        try
        {
            Directory.CreateDirectory(tempRoot);
            Directory.CreateDirectory(stagingDir);

            progress?.Report(new FfmpegDownloadProgress(0.0, 0, null, $"Connecting to {downloadUri.Host}..."));

            using (var request = new HttpRequestMessage(HttpMethod.Get, downloadUri))
            {
                request.Headers.UserAgent.ParseAdd("Rollkomat-VideoEditor/1.0");
                using HttpResponseMessage response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    return new FfmpegDownloadResult(
                        false,
                        normalizedTarget,
                        0,
                        $"Download failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
                }

                if (response.RequestMessage?.RequestUri is Uri finalUri &&
                    !FfmpegSharedRuntimeCatalog.IsAllowedDownloadUri(finalUri))
                {
                    return new FfmpegDownloadResult(
                        false,
                        normalizedTarget,
                        0,
                        $"Download redirect to unapproved host '{finalUri.Host}' was blocked.");
                }

                long? totalBytes = response.Content.Headers.ContentLength;
                await using Stream remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var fileStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                byte[] buffer = new byte[81920];
                long totalRead = 0;
                int bytesRead;
                DateTime lastReportUtc = DateTime.MinValue;

                while ((bytesRead = await remoteStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    totalRead += bytesRead;

                    DateTime now = DateTime.UtcNow;
                    if ((now - lastReportUtc).TotalMilliseconds >= 120 || (totalBytes.HasValue && totalRead >= totalBytes.Value))
                    {
                        lastReportUtc = now;
                        double pct = totalBytes is > 0
                            ? Math.Clamp((double)totalRead / totalBytes.Value * 85.0, 0.0, 85.0)
                            : 25.0;
                        string sizeText = totalBytes is > 0
                            ? $"{totalRead / (1024.0 * 1024.0):0.0} / {totalBytes.Value / (1024.0 * 1024.0):0.0} MB"
                            : $"{totalRead / (1024.0 * 1024.0):0.0} MB";
                        progress?.Report(new FfmpegDownloadProgress(pct, totalRead, totalBytes, $"Downloading FFmpeg {FfmpegSharedRuntimeCatalog.ExpectedFfmpegVersionLabel} Shared ({sizeText})..."));
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new FfmpegDownloadProgress(88.0, 0, null, "Extracting binaries safely (Zip-Slip protected)..."));

            int extractedCount = ExtractBinariesSafely(zipPath, stagingDir, cancellationToken);
            if (extractedCount == 0)
            {
                return new FfmpegDownloadResult(
                    false,
                    normalizedTarget,
                    0,
                    "Archive did not contain expected FFmpeg Shared DLL files inside its bin/ directory.");
            }

            // Verify all ABI-matched DLLs exist in the staged folder before modifying targetDirectory.
            IReadOnlyList<string> expectedDlls = FfmpegSharedRuntimeCatalog.GetExpectedDllFileNames();
            List<string> missingStaged = expectedDlls
                .Where(dll => !File.Exists(Path.Combine(stagingDir, dll)))
                .ToList();

            if (missingStaged.Count > 0)
            {
                return new FfmpegDownloadResult(
                    false,
                    normalizedTarget,
                    0,
                    $"Downloaded archive does not match required FFmpeg {FfmpegSharedRuntimeCatalog.ExpectedFfmpegVersionLabel} ABI (missing: {string.Join(", ", missingStaged)}).");
            }

            progress?.Report(new FfmpegDownloadProgress(95.0, 0, null, $"Installing {extractedCount} file(s) into {normalizedTarget}..."));
            Directory.CreateDirectory(normalizedTarget);

            foreach (string stagedFile in Directory.GetFiles(stagingDir, "*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string fileName = Path.GetFileName(stagedFile);
                string destinationFile = Path.Combine(normalizedTarget, fileName);
                File.Copy(stagedFile, destinationFile, overwrite: true);
            }

            progress?.Report(new FfmpegDownloadProgress(100.0, 0, null, "FFmpeg Shared DLLs installed successfully."));

            return new FfmpegDownloadResult(
                Succeeded: true,
                TargetDirectory: normalizedTarget,
                ExtractedFileCount: extractedCount,
                Message: $"Installed {extractedCount} FFmpeg {FfmpegSharedRuntimeCatalog.ExpectedFfmpegVersionLabel} Shared file(s) into '{normalizedTarget}'.");
        }
        catch (OperationCanceledException)
        {
            return new FfmpegDownloadResult(false, normalizedTarget, 0, "Download cancelled by user.");
        }
        catch (Exception ex)
        {
            return new FfmpegDownloadResult(false, normalizedTarget, 0, $"FFmpeg Shared download failed: {ex.Message}");
        }
        finally
        {
            TryDeleteDirectoryQuietly(tempRoot);
        }
    }

    /// <summary>
    /// Safely extracts allow-listed executable and DLL files from the archive's <c>bin/</c> subtree,
    /// rejecting any path traversal (<c>..</c>), rooted paths, or destinations escaping <paramref name="stagingDirectory"/>.
    /// </summary>
    public static int ExtractBinariesSafely(
        string zipArchivePath,
        string stagingDirectory,
        CancellationToken cancellationToken = default)
    {
        string fullStagingRoot = Path.GetFullPath(stagingDirectory);
        string rootWithSep = fullStagingRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullStagingRoot
            : fullStagingRoot + Path.DirectorySeparatorChar;

        Directory.CreateDirectory(fullStagingRoot);
        int extracted = 0;

        using ZipArchive archive = ZipFile.OpenRead(zipArchivePath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.FullName))
            {
                continue;
            }

            string normalizedEntry = entry.FullName.Replace('\\', '/');
            if (IsSuspiciousZipEntryPath(normalizedEntry))
            {
                throw new InvalidDataException($"Archive entry '{entry.FullName}' contains unsafe path traversal.");
            }

            // Only extract files located inside a bin/ directory that are *.dll, ffmpeg.exe, or ffprobe.exe.
            bool inBinFolder = normalizedEntry.Contains("/bin/", StringComparison.OrdinalIgnoreCase) ||
                               normalizedEntry.StartsWith("bin/", StringComparison.OrdinalIgnoreCase);
            if (!inBinFolder)
            {
                continue;
            }

            string fileName = Path.GetFileName(entry.Name);
            bool isAllowedBinary =
                fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("ffprobe.exe", StringComparison.OrdinalIgnoreCase);

            if (!isAllowedBinary)
            {
                continue;
            }

            string destinationPath = Path.GetFullPath(Path.Combine(fullStagingRoot, fileName));
            if (!destinationPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Archive entry '{entry.FullName}' resolves outside staging directory.");
            }

            entry.ExtractToFile(destinationPath, overwrite: true);
            extracted++;
        }

        return extracted;
    }

    /// <summary>
    /// Rejects Zip-Slip traversal segments, drive-rooted paths, UNC prefixes, and control characters.
    /// </summary>
    public static bool IsSuspiciousZipEntryPath(string entryFullName)
    {
        if (string.IsNullOrWhiteSpace(entryFullName))
        {
            return true;
        }

        string normalized = entryFullName.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':'))
        {
            return true;
        }

        foreach (char ch in normalized)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(seg => seg == "..");
    }

    private static void TryDeleteDirectoryQuietly(string path)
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
            // Ignore locked temp directory cleanup failures.
        }
    }
}
