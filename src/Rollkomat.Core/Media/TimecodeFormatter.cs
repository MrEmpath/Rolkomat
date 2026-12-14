using System.Globalization;

namespace Rollkomat.Core.Media;

/// <summary>
/// Converts timestamps and frame rates into frame numbers and VEGAS Pro 19-compatible HH:MM:SS:FF timecodes.
/// </summary>
public static class TimecodeFormatter
{
    /// <summary>
    /// Computes the zero-based frame index and non-drop-frame timecode (HH:MM:SS:FF) for a timestamp.
    /// </summary>
    public static (long FrameNumber, string Timecode) Format(double timestampSeconds, double fps)
    {
        double safeTimestamp = double.IsFinite(timestampSeconds) && timestampSeconds > 0
            ? timestampSeconds
            : 0.0;

        double safeFps = double.IsFinite(fps) && fps > 0.1 && fps <= 240.0
            ? fps
            : 25.0;

        long frameNumber = (long)Math.Round(safeTimestamp * safeFps, MidpointRounding.AwayFromZero);
        int nominalTimebase = Math.Max(1, (int)Math.Round(safeFps, MidpointRounding.AwayFromZero));

        long totalWholeSeconds = frameNumber / nominalTimebase;
        int frameRemainder = (int)(frameNumber % nominalTimebase);

        long hours = totalWholeSeconds / 3600;
        long minutes = (totalWholeSeconds % 3600) / 60;
        long seconds = totalWholeSeconds % 60;

        string timecode = string.Format(
            CultureInfo.InvariantCulture,
            "{0:D2}:{1:D2}:{2:D2}:{3:D2}",
            hours,
            minutes,
            seconds,
            frameRemainder);

        return (frameNumber, timecode);
    }
}
