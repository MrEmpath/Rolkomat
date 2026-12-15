namespace Rollkomat.Core.Domain;

/// <summary>
/// Timeline interchange formats supported for importing generated reels into VEGAS Pro 19.
/// Existing numeric values are preserved for backward compatibility with saved .rkmproj files.
/// </summary>
public enum ExportFormat
{
    /// <summary>
    /// CMX 3600 Edit Decision List (.edl plain text). Standard broadcast cut list with known limitations
    /// for still images, non-ASCII paths, and multi-track muted audio.
    /// </summary>
    Edl = 0,

    /// <summary>
    /// Final Cut Pro 7 / Premiere XML interchange format (.xml, xmeml v4). Universal NLE format
    /// supporting cuts, still images, muted linked clip audio tracks, .mp3 music, and UTF-8 Polish paths.
    /// </summary>
    Xml = 1,

    /// <summary>
    /// Advanced Authoring Format (.aaf binary compound document generated via local Python pyaaf2 bridge).
    /// </summary>
    Aaf = 2,

    /// <summary>
    /// Native VEGAS Pro 30-column Text EDL (.txt, default recommended format opened directly via File -> Open in VEGAS Pro 19).
    /// Natively supports full Windows paths with Polish diacritics, still images, muted audio gain (SustainGain=0), and .mp3 tracks.
    /// </summary>
    VegasTextEdl = 3
}

/// <summary>
/// Metadata helpers mapping <see cref="ExportFormat"/> to extensions, dialog filters, and UI labels.
/// </summary>
public static class ExportFormatCatalog
{
    public static string GetFileExtension(ExportFormat format) => format switch
    {
        ExportFormat.VegasTextEdl => ".txt",
        ExportFormat.Xml => ".xml",
        ExportFormat.Edl => ".edl",
        ExportFormat.Aaf => ".aaf",
        _ => ".txt"
    };

    public static string GetDisplayName(ExportFormat format) => format switch
    {
        ExportFormat.VegasTextEdl => "VEGAS Pro Text EDL (.txt) — Recommended",
        ExportFormat.Xml => "FCP7 / Premiere XML (.xml)",
        ExportFormat.Edl => "CMX 3600 EDL (.edl) — Basic Cuts",
        ExportFormat.Aaf => "AAF (.aaf via local pyaaf2)",
        _ => format.ToString()
    };

    public static string GetSaveDialogFilter(ExportFormat format) => format switch
    {
        ExportFormat.Xml => "Final Cut Pro 7 / Premiere XML (*.xml)|*.xml",
        ExportFormat.VegasTextEdl => "VEGAS Pro Text EDL (*.txt)|*.txt",
        ExportFormat.Edl => "CMX 3600 Edit Decision List (*.edl)|*.edl",
        ExportFormat.Aaf => "Advanced Authoring Format (*.aaf)|*.aaf",
        _ => "All Files (*.*)|*.*"
    };

    public static string GetSuggestedFileName(string? projectName, ExportFormat format)
    {
        string raw = projectName?.Trim() ?? string.Empty;
        char[] invalidChars = Path.GetInvalidFileNameChars();
        string cleaned = new string(raw
            .Where(ch => !char.IsControl(ch) && Array.IndexOf(invalidChars, ch) < 0)
            .ToArray())
            .Trim('.', ' ');

        string safeBase = string.IsNullOrWhiteSpace(cleaned) ? "RollkomatReel" : cleaned;
        return $"{safeBase}_VEGAS{GetFileExtension(format)}";
    }
}
