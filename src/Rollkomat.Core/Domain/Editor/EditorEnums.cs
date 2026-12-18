namespace Rollkomat.Core.Domain.Editor;

/// <summary>
/// Category of a timeline track inside Module 3 (Video Editor).
/// </summary>
public enum EditorTrackKind
{
    Video = 0,
    Audio = 1,
    Text = 2
}

/// <summary>
/// Media/content type of an individual clip placed on the Module 3 multi-track timeline.
/// </summary>
public enum EditorClipKind
{
    Video = 0,
    StillImage = 1,
    Audio = 2,
    Text = 3
}

/// <summary>
/// Video transition type applied at the start or end of a video/image clip (live rendering in Stage 3C).
/// </summary>
public enum EditorTransitionKind
{
    None = 0,
    Crossfade = 1,
    FadeToBlack = 2,
    FadeToWhite = 3,
    SlideLeft = 4,
    SlideRight = 5,
    SlideUp = 6,
    SlideDown = 7,
    WipeLeft = 8,
    WipeRight = 9,
    ZoomIn = 10,
    ZoomOut = 11
}

/// <summary>
/// Gain envelope curve shape applied to audio Fade In / Fade Out and crossfades (Stage 3C).
/// </summary>
public enum EditorFadeCurve
{
    SmoothSCurve = 0,
    EqualPower = 1,
    Linear = 2
}
