using System.Globalization;
using System.Text;
using Rollkomat.Core.Domain.Assembly;

namespace Rollkomat.Core.Export;

/// <summary>
/// Shared timecode, frame-conversion, RFC-3986 Windows file URI encoding, and atomic write helpers
/// used across all VEGAS Pro 19 timeline exporters (XML, VEGAS Text EDL, CMX 3600 EDL, AAF).
/// </summary>
public static class ExportTimecodeHelper
{
    /// <summary>
    /// Returns the FCP7 XML integer timebase, NTSC boolean flag, and exact rational rate for a supported frame rate.
    /// </summary>
    public static (int Timebase, bool IsNtsc, int RationalNum, int RationalDen) GetRateDescriptor(SupportedFrameRate frameRate) =>
        frameRate switch
        {
            SupportedFrameRate.Fps23_976 => (24, true, 24000, 1001),
            SupportedFrameRate.Fps24 => (24, false, 24, 1),
            SupportedFrameRate.Fps25 => (25, false, 25, 1),
            SupportedFrameRate.Fps29_97 => (30, true, 30000, 1001),
            SupportedFrameRate.Fps30 => (30, false, 30, 1),
            SupportedFrameRate.Fps50 => (50, false, 50, 1),
            SupportedFrameRate.Fps59_94 => (60, true, 60000, 1001),
            SupportedFrameRate.Fps60 => (60, false, 60, 1),
            _ => (30, false, 30, 1)
        };

    /// <summary>
    /// Converts a non-negative timestamp in seconds to an integer frame count at <paramref name="exactFps"/>.
    /// </summary>
    public static long SecondsToFrames(double seconds, double exactFps)
    {
        if (!double.IsFinite(seconds) || seconds <= 0.0 || !double.IsFinite(exactFps) || exactFps <= 0.1)
        {
            return 0L;
        }

        return Math.Max(0L, (long)Math.Round(seconds * exactFps, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Formats a non-negative timestamp into pure Non-Drop-Frame (NDF) SMPTE timecode (HH:MM:SS:FF).
    /// </summary>
    public static string FormatNdfTimecode(double seconds, SupportedFrameRate frameRate)
    {
        double exactFps = ReelFormatCatalog.ToFramesPerSecond(frameRate);
        long totalFrames = SecondsToFrames(seconds, exactFps);
        return FormatNdfTimecodeFromFrames(totalFrames, frameRate);
    }

    /// <summary>
    /// Formats an exact non-negative frame count directly into pure Non-Drop-Frame (NDF) SMPTE timecode (HH:MM:SS:FF)
    /// so source and record durations stay mathematically identical to the exact frame.
    /// </summary>
    public static string FormatNdfTimecodeFromFrames(long totalFrames, SupportedFrameRate frameRate)
    {
        (int nominalTimebase, _, _, _) = GetRateDescriptor(frameRate);
        long safeFrames = Math.Max(0L, totalFrames);

        long totalWholeSeconds = safeFrames / nominalTimebase;
        int frameRemainder = (int)(safeFrames % nominalTimebase);

        long hours = totalWholeSeconds / 3600;
        long minutes = (totalWholeSeconds % 3600) / 60;
        long secs = totalWholeSeconds % 60;

        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:D2}:{1:D2}:{2:D2}:{3:D2}",
            hours,
            minutes,
            secs,
            frameRemainder);
    }

    /// <summary>
    /// Converts a fully qualified local or UNC Windows path into an RFC-3986 UTF-8 percent-encoded file URI
    /// (preserving drive colons like C: while safely encoding spaces and Polish diacritics).
    /// </summary>
    public static string ToFileUri(string absoluteWindowsPath, bool includeLocalhost)
    {
        string normalized = Path.GetFullPath(absoluteWindowsPath.Trim()).Replace('\\', '/');

        // Handle UNC paths (\\server\share\folder\file -> //server/share/folder/file -> file://server/share/...)
        if (normalized.StartsWith("//", StringComparison.Ordinal))
        {
            string[] uncParts = normalized[2..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            string encodedUnc = string.Join("/", uncParts.Select(Uri.EscapeDataString));
            return $"file://{encodedUnc}";
        }

        string[] segments = normalized.Split('/');
        var encodedSegments = new List<string>(segments.Length);

        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (i == 0 && seg.Length == 2 && char.IsAsciiLetter(seg[0]) && seg[1] == ':')
            {
                // Preserve Windows drive designator ("C:") unescaped for VEGAS Pro 19 & FCP7 XML / AAF compatibility.
                encodedSegments.Add(seg);
            }
            else if (string.IsNullOrEmpty(seg))
            {
                continue;
            }
            else
            {
                encodedSegments.Add(Uri.EscapeDataString(seg));
            }
        }

        string joined = string.Join("/", encodedSegments);
        return includeLocalhost
            ? $"file://localhost/{joined}"
            : $"file:///{joined}";
    }

    /// <summary>
    /// Returns true if any character in <paramref name="value"/> falls outside standard 7-bit printable ASCII.
    /// </summary>
    public static bool ContainsNonAscii(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (char ch in value)
        {
            if (ch > 0x7E)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Writes a text export file atomically via a temp sibling file and atomic replacement so partial
    /// or corrupted export files are never left behind on I/O failure or cancellation.
    /// </summary>
    public static async Task WriteTextAtomicallyAsync(
        string outputFilePath,
        string content,
        Encoding encoding,
        CancellationToken cancellationToken)
    {
        string normalized = Path.GetFullPath(outputFilePath.Trim());
        string? directory = Path.GetDirectoryName(normalized);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{normalized}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, content, encoding, cancellationToken);
            File.Move(tempPath, normalized, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort cleanup of temp file.
                }
            }
        }
    }
}
