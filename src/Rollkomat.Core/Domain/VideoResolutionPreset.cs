namespace Rollkomat.Core.Domain;

/// <summary>
/// Target output resolution preset selectable when creating a reel project.
/// </summary>
public enum VideoResolutionPreset
{
    /// <summary>
    /// Full HD (1920x1080 or vertical 1080x1920 depending on future orientation settings).
    /// </summary>
    FullHd1080p = 0,

    /// <summary>
    /// Ultra HD 4K (3840x2160 or vertical 2160x3840 depending on future orientation settings).
    /// </summary>
    UltraHd4k = 1
}
