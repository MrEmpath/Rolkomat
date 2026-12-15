namespace Rollkomat.Core.Domain.Assembly;

/// <summary>
/// Target output aspect orientation for a Module 2 reel project.
/// </summary>
public enum ReelOrientation
{
    /// <summary>
    /// Vertical 9:16 format (1080x1920 for Full HD, 2160x3840 for 4K).
    /// </summary>
    Portrait9x16 = 0,

    /// <summary>
    /// Horizontal 16:9 format (1920x1080 for Full HD, 3840x2160 for 4K).
    /// </summary>
    Landscape16x9 = 1
}

/// <summary>
/// Controls how clips or images whose aspect ratio differs from the target reel orientation are framed.
/// </summary>
public enum FrameScalingMode
{
    /// <summary>
    /// Scales the source to fill the target frame completely and center-crops excess edges (no black bars).
    /// </summary>
    FillCenterCrop = 0,

    /// <summary>
    /// Fits the entire source frame inside the target frame with black letterboxing/pillarboxing.
    /// </summary>
    FitLetterbox = 1
}

/// <summary>
/// Full VEGAS Pro 19-compatible timeline frame rates selectable per reel project.
/// </summary>
public enum SupportedFrameRate
{
    Fps23_976 = 0,
    Fps24 = 1,
    Fps25 = 2,
    Fps29_97 = 3,
    Fps30 = 4,
    Fps50 = 5,
    Fps59_94 = 6,
    Fps60 = 7
}

/// <summary>
/// Controls beat-grid cut cadence during Module 2 reel assembly.
/// Numeric values equal the exact beat count per cut; <see cref="AiAdaptive"/> lets the LLM pick musical multiples.
/// </summary>
public enum CutCadenceMode
{
    AiAdaptive = 0,
    Beats1 = 1,
    Beats2 = 2,
    Beats4 = 4,
    Beats8 = 8,
    Beats16 = 16,
    Beats32 = 32,
    Beats64 = 64,
    Beats128 = 128
}

/// <summary>
/// Distinguishes source video clips from manually inserted still images in the Module 2 workspace.
/// </summary>
public enum WorkspaceAssetKind
{
    Video = 0,
    StillImage = 1
}

/// <summary>
/// Readiness status of an asset inside the Module 2 workspace.
/// </summary>
public enum WorkspaceAssetStatus
{
    Ready = 0,
    NotAnalyzed = 1,
    MissingOnDisk = 2,
    InvalidSidecar = 3
}

/// <summary>
/// Optional placement hint for a manually added still image (for example, an intro title card or outro logo).
/// </summary>
public enum StillImagePlacement
{
    AutoByPrompt = 0,
    Start = 1,
    End = 2
}

/// <summary>
/// Controls how Module 2 draws candidate assets from the workspace during slot-by-slot iterative reel assembly.
/// </summary>
public enum ReelSelectionMode
{
    /// <summary>
    /// Draws 1 random scanned asset per LLM query and asks whether it matches the prompt (re-drawing on mismatch).
    /// </summary>
    SingleClipIterative = 0,

    /// <summary>
    /// Draws a small random mini-pool of scanned assets per slot so the LLM picks the best match in a single short query.
    /// </summary>
    MiniPoolIterative = 1
}

/// <summary>
/// Identifies one of the 4 user-configurable Module 2 variety presets stored in LM Studio Settings.
/// </summary>
public enum ReelVarietyLevel
{
    Preset1Low = 0,
    Preset2Balanced = 1,
    Preset3High = 2,
    Preset4Experimental = 3
}

/// <summary>
/// Controls how fallback or unpinned video slice start points (source_in) are chosen within a clip.
/// </summary>
public enum SourceSliceSelectionPolicy
{
    /// <summary>
    /// Always centers around the single sharpest analyzed frame.
    /// </summary>
    SharpestOnly = 0,

    /// <summary>
    /// Randomly picks among the top 3 sharpest analyzed frames.
    /// </summary>
    TopThreeSharp = 1,

    /// <summary>
    /// Randomly picks among all analyzed frames with sharpness >= 3 (or all frames if none qualify).
    /// </summary>
    WidePool = 2,

    /// <summary>
    /// Randomly picks any valid non-overlapping start timestamp across the clip duration.
    /// </summary>
    FullRandom = 3
}

/// <summary>
/// Helper utilities mapping <see cref="SupportedFrameRate"/>, <see cref="VideoResolutionPreset"/>,
/// and <see cref="ReelOrientation"/> to exact VEGAS Pro 19 / FFmpeg values and user-friendly labels.
/// </summary>
public static class ReelFormatCatalog
{
    /// <summary>
    /// Returns the exact floating-point frame rate for timecode and frame-snapping math.
    /// </summary>
    public static double ToFramesPerSecond(SupportedFrameRate frameRate) => frameRate switch
    {
        SupportedFrameRate.Fps23_976 => 24000.0 / 1001.0,
        SupportedFrameRate.Fps24 => 24.0,
        SupportedFrameRate.Fps25 => 25.0,
        SupportedFrameRate.Fps29_97 => 30000.0 / 1001.0,
        SupportedFrameRate.Fps30 => 30.0,
        SupportedFrameRate.Fps50 => 50.0,
        SupportedFrameRate.Fps59_94 => 60000.0 / 1001.0,
        SupportedFrameRate.Fps60 => 60.0,
        _ => 30.0
    };

    /// <summary>
    /// Returns the exact FFmpeg rational frame rate expression (for example, "30000/1001").
    /// </summary>
    public static string ToFfmpegRateString(SupportedFrameRate frameRate) => frameRate switch
    {
        SupportedFrameRate.Fps23_976 => "24000/1001",
        SupportedFrameRate.Fps24 => "24",
        SupportedFrameRate.Fps25 => "25",
        SupportedFrameRate.Fps29_97 => "30000/1001",
        SupportedFrameRate.Fps30 => "30",
        SupportedFrameRate.Fps50 => "50",
        SupportedFrameRate.Fps59_94 => "60000/1001",
        SupportedFrameRate.Fps60 => "60",
        _ => "30"
    };

    /// <summary>
    /// Returns a human-readable display string for UI selectors.
    /// </summary>
    public static string GetFrameRateDisplayName(SupportedFrameRate frameRate) => frameRate switch
    {
        SupportedFrameRate.Fps23_976 => "23.976 fps",
        SupportedFrameRate.Fps24 => "24 fps",
        SupportedFrameRate.Fps25 => "25 fps",
        SupportedFrameRate.Fps29_97 => "29.97 fps",
        SupportedFrameRate.Fps30 => "30 fps",
        SupportedFrameRate.Fps50 => "50 fps",
        SupportedFrameRate.Fps59_94 => "59.94 fps",
        SupportedFrameRate.Fps60 => "60 fps",
        _ => "30 fps"
    };

    /// <summary>
    /// Returns a human-readable display string for cut cadence choices.
    /// </summary>
    public static string GetCadenceDisplayName(CutCadenceMode cadence) => cadence switch
    {
        CutCadenceMode.AiAdaptive => "AI Mode (Adaptive beats)",
        CutCadenceMode.Beats1 => "1 beat",
        CutCadenceMode.Beats2 => "2 beats",
        CutCadenceMode.Beats4 => "4 beats",
        CutCadenceMode.Beats8 => "8 beats",
        CutCadenceMode.Beats16 => "16 beats",
        CutCadenceMode.Beats32 => "32 beats",
        CutCadenceMode.Beats64 => "64 beats",
        CutCadenceMode.Beats128 => "128 beats",
        _ => "AI Mode (Adaptive beats)"
    };

    /// <summary>
    /// Returns target output pixel dimensions for the selected resolution and orientation.
    /// </summary>
    public static (int Width, int Height) GetTargetDimensions(
        VideoResolutionPreset resolution,
        ReelOrientation orientation)
    {
        (int longEdge, int shortEdge) = resolution == VideoResolutionPreset.UltraHd4k
            ? (3840, 2160)
            : (1920, 1080);

        return orientation == ReelOrientation.Portrait9x16
            ? (shortEdge, longEdge)
            : (longEdge, shortEdge);
    }

    /// <summary>
    /// Returns lightweight 540p preview dimensions matching the selected orientation.
    /// </summary>
    public static (int Width, int Height) GetPreviewDimensions(ReelOrientation orientation) =>
        orientation == ReelOrientation.Portrait9x16
            ? (540, 960)
            : (960, 540);

    /// <summary>
    /// Returns a human-readable display string for iterative selection modes.
    /// </summary>
    public static string GetSelectionModeDisplayName(ReelSelectionMode mode) => mode switch
    {
        ReelSelectionMode.SingleClipIterative => "Single-Clip Iterative (1 random clip/query)",
        ReelSelectionMode.MiniPoolIterative => "Mini-Pool Iterative (random mini-pool/slot)",
        _ => "Mini-Pool Iterative (random mini-pool/slot)"
    };

    /// <summary>
    /// Returns a human-readable display string for source-slice selection policies.
    /// </summary>
    public static string GetSlicePolicyDisplayName(SourceSliceSelectionPolicy policy) => policy switch
    {
        SourceSliceSelectionPolicy.SharpestOnly => "Sharpest frame",
        SourceSliceSelectionPolicy.TopThreeSharp => "Top 3 sharp frames",
        SourceSliceSelectionPolicy.WidePool => "Wide usable frames",
        SourceSliceSelectionPolicy.FullRandom => "Full random range",
        _ => "Top 3 sharp frames"
    };
}
