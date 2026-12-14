namespace Rollkomat.Core.Domain;

/// <summary>
/// Timeline interchange formats supported for importing generated reels into VEGAS Pro 19.
/// </summary>
public enum ExportFormat
{
    /// <summary>
    /// CMX 3600 Edit Decision List (plain text). Best for simple cut-only timelines.
    /// </summary>
    Edl = 0,

    /// <summary>
    /// Final Cut Pro 7 / Premiere XML interchange format. Supports cuts, still images, and audio tracks.
    /// </summary>
    Xml = 1,

    /// <summary>
    /// Advanced Authoring Format (binary compound document generated via local pyaaf2 bridge).
    /// </summary>
    Aaf = 2
}
