namespace Rollkomat.Core.Configuration;

/// <summary>
/// Built-in eye-friendly dark visual themes available in Rollkomat's Settings tab.
/// </summary>
public enum AppTheme
{
    /// <summary>
    /// Neutral NLE graphite palette inspired by DaVinci Resolve and modern VEGAS Pro (default).
    /// </summary>
    StudioSlate = 0,

    /// <summary>
    /// Warm dark charcoal with amber accents for low-blue-light evening editing comfort.
    /// </summary>
    MidnightAmber = 1,

    /// <summary>
    /// Soft matte blue-grey palette with low contrast harshness and glacial teal accents.
    /// </summary>
    NordicDusk = 2,

    /// <summary>
    /// Layered dark obsidian palette aligned with native Windows 11 / WinUI 3 aesthetics.
    /// </summary>
    FluentObsidian = 3,

    /// <summary>
    /// Deep charcoal infused with calming forest sage green accents for prolonged focus.
    /// </summary>
    ForestMoss = 4
}

/// <summary>
/// Descriptive metadata for displaying an <see cref="AppTheme"/> choice in the Settings UI.
/// </summary>
public sealed record AppThemeOption(
    AppTheme Theme,
    string DisplayName,
    string Subtitle,
    string PreviewBgHex,
    string PreviewSurfaceHex,
    string PreviewAccentHex,
    string PreviewSuccessHex);

/// <summary>
/// Catalog and defensive parser for Rollkomat's built-in dark themes.
/// </summary>
public static class AppThemeCatalog
{
    public const AppTheme DefaultTheme = AppTheme.StudioSlate;

    /// <summary>
    /// Ordered list of all 5 selectable dark themes.
    /// </summary>
    public static IReadOnlyList<AppThemeOption> All { get; } =
    [
        new AppThemeOption(
            AppTheme.StudioSlate,
            "1. Studio Slate (Default)",
            "Neutral NLE graphite + calm studio blue",
            "#141518", "#1C1E22", "#4C8BF5", "#2EA07B"),
        new AppThemeOption(
            AppTheme.MidnightAmber,
            "2. Midnight Amber",
            "Warm charcoal + amber gold (low blue light)",
            "#161514", "#1F1D1B", "#E09F3E", "#5B9A68"),
        new AppThemeOption(
            AppTheme.NordicDusk,
            "3. Nordic Dusk",
            "Matte blue-grey + glacial teal (soft contrast)",
            "#1B1F27", "#232933", "#5BB5C5", "#5EAB87"),
        new AppThemeOption(
            AppTheme.FluentObsidian,
            "4. Fluent Obsidian",
            "Windows 11 dark layers + soft indigo accent",
            "#18181B", "#202025", "#6E8EFB", "#34A87E"),
        new AppThemeOption(
            AppTheme.ForestMoss,
            "5. Forest Moss",
            "Organic dark charcoal + soothing sage green",
            "#141816", "#1B211E", "#58A67D", "#D4A359")
    ];

    /// <summary>
    /// Parses a persisted theme string safely, falling back to <see cref="DefaultTheme"/>
    /// whenever the input is null, empty, overly long, or unrecognized.
    /// </summary>
    public static AppTheme ParseOrDefault(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return DefaultTheme;
        }

        string trimmed = value.Trim();
        if (trimmed.Length > 64)
        {
            return DefaultTheme;
        }

        if (Enum.TryParse<AppTheme>(trimmed, ignoreCase: true, out AppTheme parsed) &&
            Enum.IsDefined(typeof(AppTheme), parsed))
        {
            return parsed;
        }

        return DefaultTheme;
    }

    /// <summary>
    /// Ensures an enum value is defined, falling back to <see cref="DefaultTheme"/> otherwise.
    /// </summary>
    public static AppTheme NormalizeOrDefault(AppTheme value) =>
        Enum.IsDefined(typeof(AppTheme), value) ? value : DefaultTheme;

    /// <summary>
    /// Returns the catalog metadata entry for <paramref name="theme"/>.
    /// </summary>
    public static AppThemeOption GetOption(AppTheme theme)
    {
        AppTheme safeTheme = NormalizeOrDefault(theme);
        return All.First(option => option.Theme == safeTheme);
    }
}
