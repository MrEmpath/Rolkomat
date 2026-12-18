using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Rollkomat.Core.Configuration;

namespace Rollkomat.Core.Editor;

/// <summary>
/// Diagnostic snapshot reporting portable FFmpeg availability, FFmpeg Shared DLL readiness (Stage 3B),
/// detected hardware decode/NVENC support, and a recommended Video Editor hardware profile.
/// </summary>
public sealed record VideoEngineDiagnosticsReport(
    PortableToolResolution Resolution,
    bool IsFfmpegAvailable,
    string FfmpegVersionSummary,
    bool IsFfprobeAvailable,
    bool HasAllSharedDlls,
    bool HasD3D11VaDecoder,
    bool HasCudaDecoder,
    bool HasNvencH264Encoder,
    bool HasNvencHevcEncoder,
    bool HasLibx264Encoder,
    EditorHardwareProfile RecommendedProfile,
    string FormattedReport,
    bool IsSharedDllAbiCompatible = false,
    string? SharedDllRuntimeSummary = null,
    int ProxyFileCount = 0,
    long ProxyCacheSizeBytes = 0);

/// <summary>
/// Probes local/portable FFmpeg binaries, shared libraries, and hardware decoder/encoder capabilities
/// strictly read-only via <see cref="ProcessStartInfo.ArgumentList"/>.
/// </summary>
public sealed class VideoEngineDiagnosticsService
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Runs a read-only hardware and portable toolchain diagnostic check.
    /// </summary>
    public async Task<VideoEngineDiagnosticsReport> RunDiagnosticsAsync(
        AppSettings appSettings,
        VideoEditorSettings? editorSettings,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(appSettings);
        PortableToolResolution resolution = PortableToolPathResolver.Resolve(appSettings, editorSettings);

        (bool ffmpegOk, string ffmpegOut) = await RunCommandAsync(resolution.FfmpegExecutablePath, ["-version"], cancellationToken);
        (bool ffprobeOk, _) = await RunCommandAsync(resolution.FfprobeExecutablePath, ["-version"], cancellationToken);

        string versionLine = ffmpegOk
            ? ffmpegOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "FFmpeg detected"
            : "FFmpeg not found (configure portable <AppDir>\\ffmpeg\\ or install FFmpeg in PATH).";

        bool hasD3D11Va = false;
        bool hasCuda = false;
        bool hasNvencH264 = false;
        bool hasNvencHevc = false;
        bool hasLibx264 = false;

        if (ffmpegOk)
        {
            (bool hwOk, string hwOut) = await RunCommandAsync(resolution.FfmpegExecutablePath, ["-hide_banner", "-hwaccels"], cancellationToken);
            if (hwOk)
            {
                string[] hwLines = hwOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                hasD3D11Va = hwLines.Any(l => l.Trim().Equals("d3d11va", StringComparison.OrdinalIgnoreCase));
                hasCuda = hwLines.Any(l => l.Trim().Equals("cuda", StringComparison.OrdinalIgnoreCase));
            }

            (bool encOk, string encOut) = await RunCommandAsync(resolution.FfmpegExecutablePath, ["-hide_banner", "-encoders"], cancellationToken);
            if (encOk)
            {
                hasNvencH264 = encOut.Contains("h264_nvenc", StringComparison.OrdinalIgnoreCase);
                hasNvencHevc = encOut.Contains("hevc_nvenc", StringComparison.OrdinalIgnoreCase);
                hasLibx264 = encOut.Contains("libx264", StringComparison.OrdinalIgnoreCase);
            }
        }

        FfmpegNativeLoadResult nativeCheck = FfmpegNativeLibraryLoader.TryEnsureInitialized(resolution);
        bool hasAllSharedDlls = nativeCheck.IsReady;

        string proxyDir = PortableToolPathResolver.ResolveProxyCacheDirectory(resolution);
        (int proxyFileCount, long proxyCacheBytes) = InspectProxyDirectory(proxyDir);

        // Recommend High Performance when modern CUDA/NVENC capabilities are compiled into FFmpeg;
        // otherwise recommend Legacy/Low-End GPU Safe Mode (e.g., for GT 540M or CPU-only setups).
        EditorHardwareProfile recommended = (hasCuda && hasNvencH264)
            ? EditorHardwareProfile.HighPerformanceRtx
            : EditorHardwareProfile.LegacyLowEndGpuSafe;

        var sb = new StringBuilder();
        sb.AppendLine($"FFmpeg CLI: {(ffmpegOk ? "OK" : "MISSING")} ({(resolution.IsFfmpegPortable ? "Portable" : "System/Configured")}: {resolution.FfmpegExecutablePath})");
        sb.AppendLine($"  Version: {versionLine}");
        sb.AppendLine($"FFprobe CLI: {(ffprobeOk ? "OK" : "MISSING")} ({resolution.FfprobeExecutablePath})");
        sb.AppendLine($"FFmpeg Shared DLLs (Stage 3B Real-Time Engine — FFmpeg {FfmpegSharedRuntimeCatalog.ExpectedFfmpegVersionLabel} ABI): {(nativeCheck.IsReady ? $"READY ({nativeCheck.LoadedDirectory})" : (nativeCheck.IsAbiMismatch ? "ABI MISMATCH" : "NOT STAGED"))}");
        sb.AppendLine($"  Runtime Check: {nativeCheck.StatusMessage}");
        if (!nativeCheck.IsReady && resolution.MissingSharedDllPrefixes.Count > 0)
        {
            sb.AppendLine($"  Missing DLL prefixes: {string.Join(", ", resolution.MissingSharedDllPrefixes)}");
        }

        sb.AppendLine($"Hardware Acceleration Flags: D3D11VA={(hasD3D11Va ? "Yes" : "No")} | CUDA/NVDEC={(hasCuda ? "Yes" : "No")} | NVENC H.264={(hasNvencH264 ? "Yes" : "No")} | NVENC HEVC={(hasNvencHevc ? "Yes" : "No")} | CPU libx264={(hasLibx264 ? "Yes" : "No")}");
        sb.AppendLine($"Cache Directory: {resolution.CacheDirectoryPath} ({(resolution.IsCachePortable ? "Portable" : "System Temp")})");
        sb.AppendLine($"Proxy Cache: {proxyFileCount} file(s), {proxyCacheBytes / (1024.0 * 1024.0):0.0} MB ({proxyDir})");
        sb.AppendLine($"Suggested Profile: {(recommended == EditorHardwareProfile.HighPerformanceRtx ? "High Performance (RTX 3060 / Modern GPU) — use Legacy Safe Mode on older GPUs like GT 540M" : "Legacy / Low-End GPU Safe Mode (CPU Fallback — safe for GT 540M)")}");

        return new VideoEngineDiagnosticsReport(
            Resolution: resolution,
            IsFfmpegAvailable: ffmpegOk,
            FfmpegVersionSummary: versionLine,
            IsFfprobeAvailable: ffprobeOk,
            HasAllSharedDlls: hasAllSharedDlls,
            HasD3D11VaDecoder: hasD3D11Va,
            HasCudaDecoder: hasCuda,
            HasNvencH264Encoder: hasNvencH264,
            HasNvencHevcEncoder: hasNvencHevc,
            HasLibx264Encoder: hasLibx264,
            RecommendedProfile: recommended,
            FormattedReport: sb.ToString().TrimEnd(),
            IsSharedDllAbiCompatible: nativeCheck.IsReady,
            SharedDllRuntimeSummary: nativeCheck.NativeVersionSummary,
            ProxyFileCount: proxyFileCount,
            ProxyCacheSizeBytes: proxyCacheBytes);
    }

    private static (int FileCount, long TotalBytes) InspectProxyDirectory(string proxyDirectory)
    {
        if (!Directory.Exists(proxyDirectory))
        {
            return (0, 0);
        }

        try
        {
            int count = 0;
            long bytes = 0;
            foreach (string path in Directory.EnumerateFiles(proxyDirectory, "*.mp4", SearchOption.TopDirectoryOnly))
            {
                var info = new FileInfo(path);
                if (info.Exists)
                {
                    count++;
                    bytes += info.Length;
                }
            }

            return (count, bytes);
        }
        catch (Exception)
        {
            return (0, 0);
        }
    }

    private static async Task<(bool Success, string Output)> RunCommandAsync(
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
            return (false, string.Empty);
        }

        Task<string> stdOutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stdErrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ProbeTimeout);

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

            return (false, string.Empty);
        }

        string stdOut = await stdOutTask;
        string stdErr = await stdErrTask;
        string combined = string.IsNullOrWhiteSpace(stdOut) ? stdErr : stdOut;
        return (process.ExitCode == 0, combined);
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
            // Process already exited or inaccessible.
        }
    }
}
