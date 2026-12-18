using FFmpeg.AutoGen;

namespace Rollkomat.Core.Editor;

/// <summary>
/// Central version contract pinning Rollkomat's <c>FFmpeg.AutoGen</c> NuGet bindings (8.1.0)
/// to the ABI-matched <c>BtbN/FFmpeg-Builds</c> Windows x64 GPL Shared archive.
/// </summary>
public static class FfmpegSharedRuntimeCatalog
{
    public const string ExpectedFfmpegVersionLabel = "8.1";

    public const string OfficialSharedArchiveFileName = "ffmpeg-n8.1-latest-win64-gpl-shared-8.1.zip";

    public const string OfficialSharedArchiveUrl =
        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n8.1-latest-win64-gpl-shared-8.1.zip";

    public static readonly IReadOnlyList<string> CoreLibraryNames =
    [
        "avcodec",
        "avformat",
        "avutil",
        "swscale",
        "swresample"
    ];

    /// <summary>
    /// Returns the exact native DLL major version numbers expected by the compiled <c>FFmpeg.AutoGen</c> bindings.
    /// </summary>
    public static IReadOnlyDictionary<string, int> GetExpectedLibraryMajorVersions()
    {
        var expected = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string lib in CoreLibraryNames)
        {
            if (ffmpeg.LibraryVersionMap.TryGetValue(lib, out int majorVersion) && majorVersion > 0)
            {
                expected[lib] = majorVersion;
            }
        }

        return expected;
    }

    /// <summary>
    /// Formats the exact Windows shared DLL filename expected for a core FFmpeg library prefix (for example, <c>avcodec-62.dll</c>).
    /// </summary>
    public static string GetExpectedDllFileName(string libraryPrefix)
    {
        if (ffmpeg.LibraryVersionMap.TryGetValue(libraryPrefix, out int majorVersion) && majorVersion > 0)
        {
            return $"{libraryPrefix}-{majorVersion}.dll";
        }

        return $"{libraryPrefix}.dll";
    }

    /// <summary>
    /// Returns a human-readable list of all ABI-matched DLL filenames expected by Stage 3B.
    /// </summary>
    public static IReadOnlyList<string> GetExpectedDllFileNames() =>
        CoreLibraryNames.Select(GetExpectedDllFileName).ToArray();

    /// <summary>
    /// Validates that a download URI uses HTTPS on an official GitHub / GitHub release CDN host.
    /// </summary>
    public static bool IsAllowedDownloadUri(Uri? uri)
    {
        if (uri is null || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string host = uri.Host;
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }
}
