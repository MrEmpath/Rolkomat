namespace Rollkomat.Core.Domain.Scanning;

/// <summary>
/// Frame-sampling density presets for Module 1 video clip analysis.
/// </summary>
public enum SamplingPreset
{
    /// <summary>
    /// Fast overview scan: 1 frame every 5 seconds, maximum 12 frames per clip.
    /// </summary>
    Fast = 0,

    /// <summary>
    /// Balanced default scan: 1 frame every 2 seconds, maximum 20 frames per clip.
    /// </summary>
    Balanced = 1,

    /// <summary>
    /// Detailed scan: 1 frame every 1 second, maximum 40 frames per clip.
    /// </summary>
    Detailed = 2,

    /// <summary>
    /// User-specified custom interval and frame cap.
    /// </summary>
    Custom = 3
}

/// <summary>
/// Provides canonical sampling parameters for built-in presets.
/// </summary>
public static class SamplingPresetDefaults
{
    public static (double IntervalSeconds, int MaxFramesPerClip) GetDefaults(SamplingPreset preset) =>
        preset switch
        {
            SamplingPreset.Fast => (5.0, 12),
            SamplingPreset.Balanced => (2.0, 20),
            SamplingPreset.Detailed => (1.0, 40),
            _ => (2.0, 20)
        };
}
