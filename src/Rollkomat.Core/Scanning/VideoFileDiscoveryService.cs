using Rollkomat.Core.Domain.Scanning;

namespace Rollkomat.Core.Scanning;

/// <summary>
/// Discovers supported source video clips strictly read-only and computes their paired sidecar paths.
/// </summary>
public sealed class VideoFileDiscoveryService
{
    public const string SidecarSuffix = ".rollkomat.json";

    /// <summary>
    /// Approved video container extensions (supporting H.264/AVC, H.265/HEVC, and other FFmpeg-decodable codecs).
    /// </summary>
    public static readonly IReadOnlySet<string> SupportedVideoExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4",
            ".mov",
            ".mkv",
            ".avi",
            ".mts",
            ".m2ts",
            ".mxf",
            ".wmv"
        };

    /// <summary>
    /// Builds the collision-free sidecar path next to a source video clip
    /// (for example, 'party.mp4' -> 'party.mp4.rollkomat.json').
    /// Keeping the original extension prevents sidecar collisions when 'clip.mp4' and 'clip.mov' coexist.
    /// </summary>
    public static string GetSidecarPath(string videoFilePath)
    {
        if (string.IsNullOrWhiteSpace(videoFilePath))
        {
            throw new ArgumentException("Video file path cannot be empty.", nameof(videoFilePath));
        }

        return videoFilePath + SidecarSuffix;
    }

    /// <summary>
    /// Enumerates supported video clips in <paramref name="rootFolderPath"/> (and optionally subfolders).
    /// </summary>
    public IReadOnlyList<DiscoveredVideoClip> DiscoverClips(string rootFolderPath, bool includeSubfolders)
    {
        if (string.IsNullOrWhiteSpace(rootFolderPath) || !Directory.Exists(rootFolderPath))
        {
            return Array.Empty<DiscoveredVideoClip>();
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = includeSubfolders,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.Hidden
        };

        var discovered = new List<DiscoveredVideoClip>();

        foreach (string filePath in Directory.EnumerateFiles(rootFolderPath, "*", options))
        {
            string extension = Path.GetExtension(filePath);
            if (!SupportedVideoExtensions.Contains(extension))
            {
                continue;
            }

            string sidecarPath = GetSidecarPath(filePath);
            discovered.Add(new DiscoveredVideoClip(
                VideoFilePath: filePath,
                SidecarFilePath: sidecarPath,
                HasExistingSidecar: File.Exists(sidecarPath)));
        }

        discovered.Sort((left, right) =>
            StringComparer.OrdinalIgnoreCase.Compare(left.VideoFilePath, right.VideoFilePath));

        return discovered;
    }
}
