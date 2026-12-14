namespace Rollkomat.Core.Media;

/// <summary>
/// Computes representative frame timestamps across both ultra-short and multi-minute HD/4K clips.
/// Ensures short clips still yield 1-2 representative frames and long clips are sampled evenly end-to-end.
/// </summary>
public static class SamplingPlanCalculator
{
    /// <summary>
    /// Builds an ordered list of timestamps (in seconds) strictly within the readable duration of a clip.
    /// </summary>
    public static IReadOnlyList<double> CalculateTimestamps(
        double durationSeconds,
        double intervalSeconds,
        int maxFramesPerClip)
    {
        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0.0)
        {
            return [0.0];
        }

        double safeInterval = double.IsFinite(intervalSeconds) && intervalSeconds >= 0.25
            ? intervalSeconds
            : 2.0;

        int safeMaxFrames = Math.Clamp(maxFramesPerClip, 1, 200);

        // Keep timestamps safely inside the stream to prevent FFmpeg empty seeks at exact EOF.
        double endMargin = Math.Min(0.25, durationSeconds * 0.1);
        double usableEnd = Math.Max(0.0, durationSeconds - endMargin);

        if (safeMaxFrames == 1 || durationSeconds < 1.0)
        {
            return [Math.Round(durationSeconds * 0.5, 3)];
        }

        // Guarantee at least 2 representative frames (near start and near end) for short clips.
        if (durationSeconds <= safeInterval)
        {
            double first = Math.Round(durationSeconds * 0.2, 3);
            double second = Math.Round(Math.Min(usableEnd, durationSeconds * 0.75), 3);
            return second > first + 0.05 ? [first, second] : [first];
        }

        double startOffset = Math.Min(0.5, durationSeconds * 0.05);
        double span = Math.Max(0.0, usableEnd - startOffset);
        int estimatedCount = (int)Math.Floor(span / safeInterval) + 1;

        var timestamps = new List<double>();

        if (estimatedCount <= safeMaxFrames)
        {
            for (int i = 0; i < estimatedCount; i++)
            {
                double ts = Math.Min(usableEnd, startOffset + (i * safeInterval));
                timestamps.Add(Math.Round(ts, 3));
            }
        }
        else
        {
            // Spread samples evenly from start to end so multi-minute clips are covered completely.
            double evenStep = span / (safeMaxFrames - 1);
            for (int i = 0; i < safeMaxFrames; i++)
            {
                double ts = Math.Min(usableEnd, startOffset + (i * evenStep));
                timestamps.Add(Math.Round(ts, 3));
            }
        }

        return timestamps;
    }
}
