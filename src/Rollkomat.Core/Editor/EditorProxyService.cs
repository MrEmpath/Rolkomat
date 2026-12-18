using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Editor;
using Rollkomat.Core.Validation;

namespace Rollkomat.Core.Editor;

/// <summary>
/// Lifecycle status of a lightweight non-destructive playback proxy for one source video clip.
/// </summary>
public enum EditorProxyState
{
    None = 0,
    Queued = 1,
    Generating = 2,
    Ready = 3,
    Failed = 4
}

/// <summary>
/// Disk usage summary for Rollkomat's Module 3 proxy cache directory (<c>&lt;CacheDir&gt;\proxies\</c>).
/// </summary>
public sealed record ProxyCacheStats(
    int FileCount,
    long TotalBytes,
    string ProxyDirectory)
{
    public double TotalMegabytes => TotalBytes / (1024.0 * 1024.0);
}

/// <summary>
/// Notification emitted whenever a clip's proxy generation state changes.
/// </summary>
public sealed record ProxyStatusChangedEventArgs(
    string SourceFilePath,
    EditorProxyState State,
    string? ProxyFilePath,
    string Message);

/// <summary>
/// Strictly non-destructive background proxy generator for Module 3 (4K / HEVC auto-proxy and manual Generate Proxy).
/// Writes lightweight fast-seek H.264 proxies exclusively inside <c>&lt;CacheDir&gt;\proxies\</c>, never beside or over source media.
/// </summary>
public sealed class EditorProxyService : IDisposable
{
    private readonly AppSettings _appSettings;
    private readonly Func<VideoEditorSettings> _getEditorSettings;
    private readonly object _stateLock = new();
    private readonly Dictionary<string, EditorProxyState> _activeStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<ProxyJob> _queue = Channel.CreateUnbounded<ProxyJob>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });

    private CancellationTokenSource _disposeCts = new();
    private CancellationTokenSource? _activeJobCts;
    private readonly Task _workerTask;
    private bool _disposed;

    private sealed record ProxyJob(string SourceFilePath, int TargetHeight);

    public EditorProxyService(
        AppSettings appSettings,
        Func<VideoEditorSettings> getEditorSettings)
    {
        _appSettings = appSettings ?? throw new ArgumentNullException(nameof(appSettings));
        _getEditorSettings = getEditorSettings ?? throw new ArgumentNullException(nameof(getEditorSettings));
        _workerTask = Task.Run(ProcessQueueLoopAsync);
    }

    /// <summary>
    /// Raised from a background thread whenever a source file enters Queued, Generating, Ready, or Failed state.
    /// </summary>
    public event EventHandler<ProxyStatusChangedEventArgs>? ProxyStatusChanged;

    /// <summary>
    /// Returns true when a video clip qualifies for automatic background proxy generation under <c>AutoProxy4KClips</c>:
    /// resolution &gt;= 2160p (width &gt;= 3840 or height &gt;= 2160) OR HEVC/H.265 codec.
    /// </summary>
    public static bool ShouldAutoProxy(EditorMediaBinItem? item)
    {
        if (item is null || item.Kind != EditorClipKind.Video)
        {
            return false;
        }

        return item.Width >= 3840 || item.Height >= 2160 || IsHevcCodec(item.VideoCodec);
    }

    /// <summary>
    /// Returns true when the probed codec string represents HEVC / H.265.
    /// </summary>
    public static bool IsHevcCodec(string? codecName)
    {
        if (string.IsNullOrWhiteSpace(codecName))
        {
            return false;
        }

        string c = codecName.Trim();
        return c.Equals("hevc", StringComparison.OrdinalIgnoreCase) ||
               c.Equals("h265", StringComparison.OrdinalIgnoreCase) ||
               c.Equals("h.265", StringComparison.OrdinalIgnoreCase) ||
               c.Equals("x265", StringComparison.OrdinalIgnoreCase) ||
               c.Contains("hevc", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves the target vertical height for proxy transcodes based on current Preview Quality (360p for Draft, 540p otherwise).
    /// </summary>
    public int GetTargetProxyHeight()
    {
        VideoEditorSettings settings = _getEditorSettings();
        return settings.PreviewQuality == EditorPreviewQuality.Draft360p ? 360 : 540;
    }

    /// <summary>
    /// Returns the deterministic cache path inside <paramref name="proxyDirectory"/> keyed by source path,
    /// file size, last-write timestamp, and target height (automatically invalidates if source changes).
    /// </summary>
    public static string? ComputeProxyFilePath(string sourceFilePath, int targetHeight, string proxyDirectory)
    {
        if (!ReelProjectValidator.IsSafeAbsolutePath(sourceFilePath, out _))
        {
            return null;
        }

        string normalized = Path.GetFullPath(sourceFilePath.Trim());
        FileInfo info;
        try
        {
            info = new FileInfo(normalized);
            if (!info.Exists)
            {
                return null;
            }
        }
        catch (Exception)
        {
            return null;
        }

        string keyInput = string.Create(
            CultureInfo.InvariantCulture,
            $"{normalized.ToUpperInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{targetHeight}");
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(keyInput));
        string hex = Convert.ToHexString(hash)[..20].ToLowerInvariant();
        return Path.Combine(proxyDirectory, $"proxy_{targetHeight}p_{hex}.mp4");
    }

    /// <summary>
    /// Checks whether a valid, up-to-date proxy already exists on disk inside <c>&lt;CacheDir&gt;\proxies\</c>.
    /// </summary>
    public bool TryGetReadyProxyPath(string? sourceFilePath, out string proxyPath)
    {
        proxyPath = string.Empty;
        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            return false;
        }

        string proxyDir = GetProxyDirectory();
        if (!Directory.Exists(proxyDir))
        {
            return false;
        }

        int preferredHeight = GetTargetProxyHeight();
        int alternateHeight = preferredHeight == 360 ? 540 : 360;

        string? preferred = ComputeProxyFilePath(sourceFilePath, preferredHeight, proxyDir);
        if (!string.IsNullOrWhiteSpace(preferred) && IsValidProxyFile(preferred))
        {
            proxyPath = preferred;
            return true;
        }

        // Reuse an already-generated proxy of the other supported preview height rather than re-transcoding needlessly.
        string? alternate = ComputeProxyFilePath(sourceFilePath, alternateHeight, proxyDir);
        if (!string.IsNullOrWhiteSpace(alternate) && IsValidProxyFile(alternate))
        {
            proxyPath = alternate;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns the current proxy status for <paramref name="sourceFilePath"/>.
    /// </summary>
    public EditorProxyState GetProxyState(string? sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            return EditorProxyState.None;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(sourceFilePath.Trim());
        }
        catch (Exception)
        {
            return EditorProxyState.None;
        }

        if (TryGetReadyProxyPath(normalized, out _))
        {
            return EditorProxyState.Ready;
        }

        lock (_stateLock)
        {
            return _activeStates.TryGetValue(normalized, out EditorProxyState state)
                ? state
                : EditorProxyState.None;
        }
    }

    /// <summary>
    /// Queues a single read-only video file for background proxy generation inside <c>&lt;CacheDir&gt;\proxies\</c>.
    /// Returns true if a new job was queued; false if already ready, queued, or invalid.
    /// </summary>
    public bool EnqueueProxyGeneration(string sourceFilePath)
    {
        if (_disposed ||
            !EditorTimelineValidator.TryClassifyMediaPath(sourceFilePath, out EditorClipKind kind) ||
            kind != EditorClipKind.Video)
        {
            return false;
        }

        string normalized = Path.GetFullPath(sourceFilePath.Trim());
        if (!File.Exists(normalized))
        {
            return false;
        }

        if (TryGetReadyProxyPath(normalized, out string existingProxy))
        {
            NotifyState(normalized, EditorProxyState.Ready, existingProxy, $"Proxy ready for '{Path.GetFileName(normalized)}'.");
            return false;
        }

        lock (_stateLock)
        {
            if (_activeStates.TryGetValue(normalized, out EditorProxyState existing) &&
                existing is EditorProxyState.Queued or EditorProxyState.Generating)
            {
                return false;
            }

            _activeStates[normalized] = EditorProxyState.Queued;
        }

        int targetHeight = GetTargetProxyHeight();
        NotifyState(normalized, EditorProxyState.Queued, null, $"Queued {targetHeight}p proxy for '{Path.GetFileName(normalized)}'...");
        return _queue.Writer.TryWrite(new ProxyJob(normalized, targetHeight));
    }

    /// <summary>
    /// Cancels any currently running or queued background proxy transcodes cleanly.
    /// </summary>
    public void CancelPendingJobs()
    {
        while (_queue.Reader.TryRead(out _))
        {
            // Drain queued items.
        }

        lock (_stateLock)
        {
            try
            {
                _activeJobCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore race during disposal.
            }

            _activeStates.Clear();
        }
    }

    /// <summary>
    /// Inspects current disk usage of <c>&lt;CacheDir&gt;\proxies\</c>.
    /// </summary>
    public ProxyCacheStats GetCacheStats()
    {
        string proxyDir = GetProxyDirectory();
        if (!Directory.Exists(proxyDir))
        {
            return new ProxyCacheStats(0, 0, proxyDir);
        }

        try
        {
            int count = 0;
            long totalBytes = 0;
            foreach (string file in Directory.EnumerateFiles(proxyDir, "*.mp4", SearchOption.TopDirectoryOnly))
            {
                var info = new FileInfo(file);
                if (info.Exists)
                {
                    count++;
                    totalBytes += info.Length;
                }
            }

            return new ProxyCacheStats(count, totalBytes, proxyDir);
        }
        catch (Exception)
        {
            return new ProxyCacheStats(0, 0, proxyDir);
        }
    }

    /// <summary>
    /// Cancels active proxy jobs and deletes only proxy files inside <c>&lt;CacheDir&gt;\proxies\</c> (source media untouched).
    /// </summary>
    public int ClearProxyCache()
    {
        CancelPendingJobs();
        string proxyDir = GetProxyDirectory();
        if (!Directory.Exists(proxyDir))
        {
            return 0;
        }

        int deleted = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(proxyDir, "*", SearchOption.TopDirectoryOnly))
            {
                string ext = Path.GetExtension(file);
                if (!ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch (Exception)
                {
                    // Skip any file momentarily in use.
                }
            }
        }
        catch (Exception)
        {
            // Ignore inaccessible directory errors cleanly.
        }

        return deleted;
    }

    private string GetProxyDirectory()
    {
        PortableToolResolution resolution = PortableToolPathResolver.Resolve(_appSettings, _getEditorSettings());
        return PortableToolPathResolver.ResolveProxyCacheDirectory(resolution);
    }

    private async Task ProcessQueueLoopAsync()
    {
        try
        {
            await foreach (ProxyJob job in _queue.Reader.ReadAllAsync(_disposeCts.Token))
            {
                await ExecuteSingleJobAsync(job);
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown.
        }
    }

    private async Task ExecuteSingleJobAsync(ProxyJob job)
    {
        CancellationTokenSource jobCts;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _activeJobCts?.Dispose();
            _activeJobCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            jobCts = _activeJobCts;
            _activeStates[job.SourceFilePath] = EditorProxyState.Generating;
        }

        string proxyDir = GetProxyDirectory();
        string? finalProxyPath = ComputeProxyFilePath(job.SourceFilePath, job.TargetHeight, proxyDir);
        if (string.IsNullOrWhiteSpace(finalProxyPath))
        {
            SetState(job.SourceFilePath, EditorProxyState.Failed);
            NotifyState(job.SourceFilePath, EditorProxyState.Failed, null, $"Source file missing for proxy: '{Path.GetFileName(job.SourceFilePath)}'.");
            return;
        }

        if (IsValidProxyFile(finalProxyPath))
        {
            SetState(job.SourceFilePath, EditorProxyState.Ready);
            NotifyState(job.SourceFilePath, EditorProxyState.Ready, finalProxyPath, $"Proxy ready for '{Path.GetFileName(job.SourceFilePath)}'.");
            return;
        }

        string tempPath = finalProxyPath + $".{Guid.NewGuid():N}.tmp.mp4";
        NotifyState(job.SourceFilePath, EditorProxyState.Generating, null, $"Generating {job.TargetHeight}p proxy for '{Path.GetFileName(job.SourceFilePath)}'...");

        try
        {
            Directory.CreateDirectory(proxyDir);
            PortableToolResolution resolution = PortableToolPathResolver.Resolve(_appSettings, _getEditorSettings());

            using var process = new Process();
            process.StartInfo = new ProcessStartInfo
            {
                FileName = resolution.FfmpegExecutablePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            // Strictly read-only input (-i), video-only fast-seek H.264 proxy with dense keyframes (-g 15) for snappy scrubbing.
            string[] args =
            [
                "-nostdin",
                "-hide_banner",
                "-loglevel", "error",
                "-y",
                "-i", job.SourceFilePath,
                "-map", "0:v:0",
                "-an",
                "-vf", $"scale=-2:'min({job.TargetHeight},ih)'",
                "-c:v", "libx264",
                "-preset", "ultrafast",
                "-crf", "24",
                "-g", "15",
                "-keyint_min", "15",
                "-pix_fmt", "yuv420p",
                "-movflags", "+faststart",
                tempPath
            ];

            foreach (string arg in args)
            {
                process.StartInfo.ArgumentList.Add(arg);
            }

            try
            {
                process.Start();
                try
                {
                    process.PriorityClass = ProcessPriorityClass.BelowNormal;
                }
                catch (Exception)
                {
                    // Process priority adjustment is best-effort.
                }
            }
            catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
            {
                SetState(job.SourceFilePath, EditorProxyState.Failed);
                NotifyState(job.SourceFilePath, EditorProxyState.Failed, null, $"FFmpeg unavailable for proxy generation: {ex.Message}");
                return;
            }

            Task<string> stdOutTask = process.StandardOutput.ReadToEndAsync(jobCts.Token);
            Task<string> stdErrTask = process.StandardError.ReadToEndAsync(jobCts.Token);

            try
            {
                await process.WaitForExitAsync(jobCts.Token);
            }
            catch (OperationCanceledException)
            {
                TryKillProcess(process);
                SetState(job.SourceFilePath, EditorProxyState.None);
                NotifyState(job.SourceFilePath, EditorProxyState.None, null, $"Cancelled proxy generation for '{Path.GetFileName(job.SourceFilePath)}'.");
                return;
            }

            _ = await stdOutTask;
            string stdErr = await stdErrTask;

            if (process.ExitCode == 0 && IsValidProxyFile(tempPath))
            {
                File.Move(tempPath, finalProxyPath, overwrite: true);
                SetState(job.SourceFilePath, EditorProxyState.Ready);
                NotifyState(
                    job.SourceFilePath,
                    EditorProxyState.Ready,
                    finalProxyPath,
                    $"Proxy ready ({job.TargetHeight}p) for '{Path.GetFileName(job.SourceFilePath)}'.");
            }
            else
            {
                SetState(job.SourceFilePath, EditorProxyState.Failed);
                string errSnippet = string.IsNullOrWhiteSpace(stdErr) ? $"exit {process.ExitCode}" : stdErr.Trim();
                if (errSnippet.Length > 160)
                {
                    errSnippet = errSnippet[..160] + "...";
                }

                NotifyState(job.SourceFilePath, EditorProxyState.Failed, null, $"Proxy failed for '{Path.GetFileName(job.SourceFilePath)}': {errSnippet}");
            }
        }
        catch (Exception ex)
        {
            SetState(job.SourceFilePath, EditorProxyState.Failed);
            NotifyState(job.SourceFilePath, EditorProxyState.Failed, null, $"Proxy error for '{Path.GetFileName(job.SourceFilePath)}': {ex.Message}");
        }
        finally
        {
            TryDeleteFileQuietly(tempPath);
        }
    }

    private void SetState(string normalizedPath, EditorProxyState state)
    {
        lock (_stateLock)
        {
            if (state == EditorProxyState.None)
            {
                _activeStates.Remove(normalizedPath);
            }
            else
            {
                _activeStates[normalizedPath] = state;
            }
        }
    }

    private void NotifyState(string sourcePath, EditorProxyState state, string? proxyPath, string message)
    {
        ProxyStatusChanged?.Invoke(this, new ProxyStatusChangedEventArgs(sourcePath, state, proxyPath, message));
    }

    private static bool IsValidProxyFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 1024;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void TryDeleteFileQuietly(string path)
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
            // Ignore temp cleanup failure.
        }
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
            // Already exited.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _queue.Writer.TryComplete();
        try
        {
            _activeJobCts?.Cancel();
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore during shutdown.
        }

        try
        {
            _workerTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
            // Best-effort worker join on app exit.
        }

        _activeJobCts?.Dispose();
        _disposeCts.Dispose();
    }
}
