using Rollkomat.Core.Configuration;
using Rollkomat.Core.Validation;

namespace Rollkomat.Core.Editor;

/// <summary>
/// Resolved standalone/system locations for FFmpeg CLI executables, FFmpeg Shared DLLs (for Stage 3B),
/// and the temporary preview/proxy cache directory.
/// </summary>
public sealed record PortableToolResolution(
    string FfmpegExecutablePath,
    string FfprobeExecutablePath,
    bool IsFfmpegPortable,
    string? FfmpegSharedDllDirectory,
    IReadOnlyList<string> FoundSharedDllNames,
    IReadOnlyList<string> MissingSharedDllPrefixes,
    string CacheDirectoryPath,
    bool IsCachePortable);

/// <summary>
/// Resolves companion video tooling in standalone-first priority order so Rollkomat can run
/// portably from a copied folder on any Windows machine (from RTX 3060 workstations to legacy GT 540M laptops).
/// </summary>
public static class PortableToolPathResolver
{
    /// <summary>
    /// Core shared library prefixes required by FFmpeg.AutoGen in Stage 3B.
    /// </summary>
    public static readonly IReadOnlyList<string> RequiredSharedDllPrefixes =
    [
        "avcodec",
        "avformat",
        "avutil",
        "swscale",
        "swresample"
    ];

    /// <summary>
    /// Resolves executables, shared DLLs, and cache directory without mutating any user or source files.
    /// Priority for binaries:
    /// 1. &lt;AppDir&gt;\ffmpeg\ (and &lt;AppDir&gt;\ffmpeg\bin\)
    /// 2. User-configured PortableFfmpegSharedPath in Video Editor Settings
    /// 3. %LocalAppData%\Rollkomat\ffmpeg-shared\
    /// 4. Configured AppSettings path / system PATH
    /// </summary>
    public static PortableToolResolution Resolve(
        AppSettings appSettings,
        VideoEditorSettings? editorSettings,
        string? appBaseDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(appSettings);
        VideoEditorSettings normalized = VideoEditorSettings.NormalizeOrDefault(editorSettings);
        string baseDir = string.IsNullOrWhiteSpace(appBaseDirectory)
            ? AppContext.BaseDirectory
            : appBaseDirectory.Trim();

        List<string> candidateDirs = BuildCandidateBinaryDirectories(baseDir, normalized.PortableFfmpegSharedPath);

        string ffmpegPath = ResolveExecutable(candidateDirs, "ffmpeg.exe", appSettings.FfmpegPath, "ffmpeg", out bool ffmpegPortable);
        string ffprobePath = ResolveExecutable(candidateDirs, "ffprobe.exe", appSettings.FfprobePath, "ffprobe", out _);

        (string? dllDir, IReadOnlyList<string> foundDlls, IReadOnlyList<string> missingPrefixes) =
            ResolveSharedDllDirectory(candidateDirs);

        (string cacheDir, bool isCachePortable) = ResolveCacheDirectory(baseDir, normalized);

        return new PortableToolResolution(
            FfmpegExecutablePath: ffmpegPath,
            FfprobeExecutablePath: ffprobePath,
            IsFfmpegPortable: ffmpegPortable,
            FfmpegSharedDllDirectory: dllDir,
            FoundSharedDllNames: foundDlls,
            MissingSharedDllPrefixes: missingPrefixes,
            CacheDirectoryPath: cacheDir,
            IsCachePortable: isCachePortable);
    }

    /// <summary>
    /// Returns the dedicated read-only proxy subfolder inside the active cache directory (<c>&lt;CacheDir&gt;\proxies\</c>).
    /// </summary>
    public static string ResolveProxyCacheDirectory(PortableToolResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        return Path.Combine(resolution.CacheDirectoryPath, "proxies");
    }

    /// <summary>
    /// Determines the default target folder when staging <c>FFmpeg Shared DLLs</c>:
    /// custom configured folder (if set) -> <c>&lt;AppDir&gt;\ffmpeg\</c> (if <c>portable.mode</c> exists)
    /// -> <c>%LocalAppData%\Rollkomat\ffmpeg-shared\</c>.
    /// </summary>
    public static string ResolveRecommendedSharedDllInstallDirectory(
        VideoEditorSettings? editorSettings,
        string? appBaseDirectory = null)
    {
        VideoEditorSettings normalized = VideoEditorSettings.NormalizeOrDefault(editorSettings);
        string baseDir = string.IsNullOrWhiteSpace(appBaseDirectory)
            ? AppContext.BaseDirectory
            : appBaseDirectory.Trim();

        if (!string.IsNullOrWhiteSpace(normalized.PortableFfmpegSharedPath) &&
            ReelProjectValidator.IsSafeAbsolutePath(normalized.PortableFfmpegSharedPath, out _))
        {
            return Path.GetFullPath(normalized.PortableFfmpegSharedPath.Trim());
        }

        if (File.Exists(Path.Combine(baseDir, "portable.mode")))
        {
            return Path.Combine(baseDir, "ffmpeg");
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return !string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(localAppData, "Rollkomat", "ffmpeg-shared")
            : Path.Combine(baseDir, "ffmpeg");
    }

    private static List<string> BuildCandidateBinaryDirectories(string baseDir, string customPortablePath)
    {
        var dirs = new List<string>();
        void TryAdd(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                string full = Path.GetFullPath(path);
                if (!dirs.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    dirs.Add(full);
                }
            }
            catch (Exception)
            {
                // Ignore malformed candidate paths safely.
            }
        }

        TryAdd(Path.Combine(baseDir, "ffmpeg"));
        TryAdd(Path.Combine(baseDir, "ffmpeg", "bin"));
        TryAdd(Path.Combine(baseDir, "ffmpeg-shared"));
        TryAdd(Path.Combine(baseDir, "ffmpeg-shared", "bin"));
        TryAdd(Path.Combine(baseDir, "runtimes", "win-x64", "native"));

        if (!string.IsNullOrWhiteSpace(customPortablePath) &&
            ReelProjectValidator.IsSafeAbsolutePath(customPortablePath, out _))
        {
            TryAdd(customPortablePath.Trim());
            TryAdd(Path.Combine(customPortablePath.Trim(), "bin"));
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            TryAdd(Path.Combine(localAppData, "Rollkomat", "ffmpeg-shared"));
            TryAdd(Path.Combine(localAppData, "Rollkomat", "ffmpeg-shared", "bin"));
            TryAdd(Path.Combine(localAppData, "Rollkomat", "ffmpeg"));
        }

        return dirs;
    }

    private static string ResolveExecutable(
        IReadOnlyList<string> candidateDirs,
        string executableFileName,
        string configuredFallback,
        string defaultCommandName,
        out bool isPortable)
    {
        foreach (string dir in candidateDirs)
        {
            string candidate = Path.Combine(dir, executableFileName);
            if (File.Exists(candidate))
            {
                isPortable = true;
                return candidate;
            }
        }

        isPortable = false;
        return string.IsNullOrWhiteSpace(configuredFallback)
            ? defaultCommandName
            : configuredFallback.Trim();
    }

    private static (string? Directory, IReadOnlyList<string> FoundDlls, IReadOnlyList<string> MissingPrefixes)
        ResolveSharedDllDirectory(IReadOnlyList<string> candidateDirs)
    {
        IReadOnlyDictionary<string, int> expectedMajors = FfmpegSharedRuntimeCatalog.GetExpectedLibraryMajorVersions();
        string? bestDir = null;
        List<string> bestFound = [];
        List<string> bestMissing = [.. RequiredSharedDllPrefixes];
        int bestScore = -1;

        foreach (string dir in candidateDirs)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            string[] dllPaths;
            try
            {
                dllPaths = Directory.GetFiles(dir, "*.dll", SearchOption.TopDirectoryOnly);
            }
            catch (Exception)
            {
                continue;
            }

            if (dllPaths.Length == 0)
            {
                continue;
            }

            string[] dllNames = dllPaths.Select(Path.GetFileName).Where(n => n is not null).Cast<string>().ToArray();
            var found = new List<string>();
            var missing = new List<string>();
            int exactAbiMatches = 0;

            foreach (string prefix in RequiredSharedDllPrefixes)
            {
                string? exactMatch = expectedMajors.TryGetValue(prefix, out int expectedMajor)
                    ? dllNames.FirstOrDefault(name =>
                        name.Equals($"{prefix}-{expectedMajor}.dll", StringComparison.OrdinalIgnoreCase))
                    : null;

                if (exactMatch is not null)
                {
                    found.Add(exactMatch);
                    exactAbiMatches++;
                    continue;
                }

                string? anyMatch = dllNames.FirstOrDefault(name =>
                    name.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(prefix + ".dll", StringComparison.OrdinalIgnoreCase));
                if (anyMatch is not null)
                {
                    found.Add(anyMatch);
                }
                else
                {
                    missing.Add(prefix);
                }
            }

            // Strongly prefer a directory whose DLL major versions match FFmpeg.AutoGen exactly.
            int score = (exactAbiMatches * 10) + found.Count;
            if (score > bestScore && found.Count > 0)
            {
                bestScore = score;
                bestDir = dir;
                bestFound = found;
                bestMissing = missing;
                if (exactAbiMatches == RequiredSharedDllPrefixes.Count)
                {
                    break;
                }
            }
        }

        return (bestDir, bestFound, bestMissing);
    }

    private static (string CacheDir, bool IsPortable) ResolveCacheDirectory(string baseDir, VideoEditorSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.PortableCacheDirectory) &&
            ReelProjectValidator.IsSafeAbsolutePath(settings.PortableCacheDirectory, out _))
        {
            return (Path.GetFullPath(settings.PortableCacheDirectory.Trim()), true);
        }

        if (settings.PreferPortableCache)
        {
            return (Path.Combine(baseDir, "cache"), true);
        }

        return (Path.Combine(Path.GetTempPath(), "Rollkomat", "EditorCache"), false);
    }
}
