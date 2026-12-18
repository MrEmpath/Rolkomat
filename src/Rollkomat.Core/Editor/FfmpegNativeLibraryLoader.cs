using FFmpeg.AutoGen;

namespace Rollkomat.Core.Editor;

/// <summary>
/// Outcome of probing and binding native FFmpeg Shared DLLs for Stage 3B's <c>FFmpeg.AutoGen</c> engine.
/// </summary>
public sealed record FfmpegNativeLoadResult(
    bool IsReady,
    string? LoadedDirectory,
    string? NativeVersionSummary,
    bool IsAbiMismatch,
    string StatusMessage);

/// <summary>
/// Thread-safe validator and loader for native FFmpeg Shared DLLs.
/// Guarantees strict ABI major-version parity before any unsafe FFmpeg call executes so missing or
/// mismatched libraries degrade gracefully to Stage 3A frame preview instead of crashing natively.
/// </summary>
public static class FfmpegNativeLibraryLoader
{
    private static readonly object SyncRoot = new();
    private static FfmpegNativeLoadResult? _cachedReadyResult;

    /// <summary>
    /// Checks whether the native FFmpeg shared runtime is already bound and verified in this process.
    /// </summary>
    public static bool IsInitialized
    {
        get
        {
            lock (SyncRoot)
            {
                return _cachedReadyResult is { IsReady: true };
            }
        }
    }

    /// <summary>
    /// Validates a resolved portable/local FFmpeg Shared DLL directory and initializes <c>FFmpeg.AutoGen</c>
    /// when all required ABI-matched libraries are present. Never throws on missing or mismatched DLLs.
    /// </summary>
    public static FfmpegNativeLoadResult TryEnsureInitialized(PortableToolResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        return TryEnsureInitializedFromDirectory(resolution.FfmpegSharedDllDirectory);
    }

    /// <summary>
    /// Validates a specific directory for ABI-matched FFmpeg Shared DLLs and binds <see cref="ffmpeg.RootPath"/>.
    /// </summary>
    public static FfmpegNativeLoadResult TryEnsureInitializedFromDirectory(string? dllDirectory)
    {
        lock (SyncRoot)
        {
            if (_cachedReadyResult is { IsReady: true })
            {
                return _cachedReadyResult;
            }

            if (string.IsNullOrWhiteSpace(dllDirectory) || !Directory.Exists(dllDirectory))
            {
                return new FfmpegNativeLoadResult(
                    IsReady: false,
                    LoadedDirectory: null,
                    NativeVersionSummary: null,
                    IsAbiMismatch: false,
                    StatusMessage:
                        $"FFmpeg {FfmpegSharedRuntimeCatalog.ExpectedFfmpegVersionLabel} Shared DLLs not found. " +
                        "Use 'Download FFmpeg Shared DLLs' in Video Editor Settings or run scripts\\setup-tools.ps1.");
            }

            string normalizedDir = Path.GetFullPath(dllDirectory.Trim());
            IReadOnlyDictionary<string, int> expectedVersions = FfmpegSharedRuntimeCatalog.GetExpectedLibraryMajorVersions();
            var missingExact = new List<string>();
            var mismatchedFound = new List<string>();

            string[] existingDllNames;
            try
            {
                existingDllNames = Directory.GetFiles(normalizedDir, "*.dll", SearchOption.TopDirectoryOnly)
                    .Select(Path.GetFileName)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Cast<string>()
                    .ToArray();
            }
            catch (Exception ex)
            {
                return new FfmpegNativeLoadResult(
                    IsReady: false,
                    LoadedDirectory: null,
                    NativeVersionSummary: null,
                    IsAbiMismatch: false,
                    StatusMessage: $"Could not inspect FFmpeg Shared DLL folder '{normalizedDir}': {ex.Message}");
            }

            foreach (KeyValuePair<string, int> kvp in expectedVersions)
            {
                string expectedFile = $"{kvp.Key}-{kvp.Value}.dll";
                bool hasExact = existingDllNames.Any(n => n.Equals(expectedFile, StringComparison.OrdinalIgnoreCase));
                if (!hasExact)
                {
                    missingExact.Add(expectedFile);
                    string? otherMatch = existingDllNames.FirstOrDefault(n =>
                        n.StartsWith(kvp.Key + "-", StringComparison.OrdinalIgnoreCase));
                    if (otherMatch is not null)
                    {
                        mismatchedFound.Add($"{otherMatch} (expected {expectedFile})");
                    }
                }
            }

            if (missingExact.Count > 0)
            {
                bool abiMismatch = mismatchedFound.Count > 0;
                string message = abiMismatch
                    ? $"FFmpeg Shared DLL ABI mismatch in '{normalizedDir}': found {string.Join(", ", mismatchedFound)}. " +
                      $"Stage 3B requires FFmpeg {FfmpegSharedRuntimeCatalog.ExpectedFfmpegVersionLabel} Shared DLLs."
                    : $"Missing FFmpeg {FfmpegSharedRuntimeCatalog.ExpectedFfmpegVersionLabel} Shared DLLs in '{normalizedDir}': " +
                      $"{string.Join(", ", missingExact)}.";

                return new FfmpegNativeLoadResult(
                    IsReady: false,
                    LoadedDirectory: null,
                    NativeVersionSummary: null,
                    IsAbiMismatch: abiMismatch,
                    StatusMessage: message);
            }

            try
            {
                ffmpeg.RootPath = normalizedDir;

                // Invoke lightweight version entry points across all 5 core libraries to prove ABI compatibility.
                int avutilMajor = (int)(ffmpeg.avutil_version() >> 16);
                int avcodecMajor = (int)(ffmpeg.avcodec_version() >> 16);
                int avformatMajor = (int)(ffmpeg.avformat_version() >> 16);
                int swscaleMajor = (int)(ffmpeg.swscale_version() >> 16);
                int swresampleMajor = (int)(ffmpeg.swresample_version() >> 16);
                string versionInfo = ffmpeg.av_version_info() ?? FfmpegSharedRuntimeCatalog.ExpectedFfmpegVersionLabel;

                var runtimeMajors = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                {
                    ["avutil"] = avutilMajor,
                    ["avcodec"] = avcodecMajor,
                    ["avformat"] = avformatMajor,
                    ["swscale"] = swscaleMajor,
                    ["swresample"] = swresampleMajor
                };

                var runtimeMismatches = new List<string>();
                foreach (KeyValuePair<string, int> kvp in expectedVersions)
                {
                    if (runtimeMajors.TryGetValue(kvp.Key, out int actualMajor) && actualMajor != kvp.Value)
                    {
                        runtimeMismatches.Add($"{kvp.Key} v{actualMajor} != expected v{kvp.Value}");
                    }
                }

                if (runtimeMismatches.Count > 0)
                {
                    return new FfmpegNativeLoadResult(
                        IsReady: false,
                        LoadedDirectory: null,
                        NativeVersionSummary: versionInfo,
                        IsAbiMismatch: true,
                        StatusMessage: $"Loaded FFmpeg runtime ABI mismatch: {string.Join(", ", runtimeMismatches)}.");
                }

                // Keep FFmpeg stderr quiet during live real-time decoding.
                ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);

                string summary =
                    $"FFmpeg {versionInfo} (avcodec-{avcodecMajor}, avformat-{avformatMajor}, avutil-{avutilMajor}, swscale-{swscaleMajor}, swresample-{swresampleMajor})";

                _cachedReadyResult = new FfmpegNativeLoadResult(
                    IsReady: true,
                    LoadedDirectory: normalizedDir,
                    NativeVersionSummary: summary,
                    IsAbiMismatch: false,
                    StatusMessage: $"Ready: {summary}");

                return _cachedReadyResult;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or NotSupportedException or TypeInitializationException)
            {
                return new FfmpegNativeLoadResult(
                    IsReady: false,
                    LoadedDirectory: null,
                    NativeVersionSummary: null,
                    IsAbiMismatch: true,
                    StatusMessage: $"Could not load FFmpeg Shared DLLs from '{normalizedDir}': {ex.Message}");
            }
        }
    }
}
