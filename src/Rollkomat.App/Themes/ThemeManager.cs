using System.Windows;
using System.Windows.Media;
using Rollkomat.Core.Configuration;

namespace Rollkomat.App.Themes;

/// <summary>
/// Manages live switching between Rollkomat's 5 built-in dark theme palettes without restarting the application.
/// Updates Application-level merged ResourceDictionaries, native Windows dark title bars, and notifies
/// custom-rendered views (such as AudioWaveformControl and UserGuideWindow).
/// </summary>
public static class ThemeManager
{
    private const string PaletteUriMarker = "Themes/Palette.";
    private static AppTheme _currentTheme = AppThemeCatalog.DefaultTheme;

    /// <summary>
    /// Raised on the UI thread immediately after a new theme palette has been applied.
    /// </summary>
    public static event EventHandler<AppTheme>? ThemeChanged;

    /// <summary>
    /// Currently active theme.
    /// </summary>
    public static AppTheme CurrentTheme => _currentTheme;

    /// <summary>
    /// Applies <paramref name="theme"/> immediately to the running WPF application and all open windows.
    /// </summary>
    public static void ApplyTheme(AppTheme theme)
    {
        AppTheme safeTheme = AppThemeCatalog.NormalizeOrDefault(theme);
        _currentTheme = safeTheme;

        Application? app = Application.Current;
        if (app is null)
        {
            return;
        }

        Uri paletteUri = new($"pack://application:,,,/Rollkomat.App;component/Themes/Palette.{safeTheme}.xaml", UriKind.Absolute);
        var newPalette = new ResourceDictionary { Source = paletteUri };

        var merged = app.Resources.MergedDictionaries;
        int existingIndex = -1;
        for (int i = 0; i < merged.Count; i++)
        {
            string? source = merged[i].Source?.OriginalString;
            if (!string.IsNullOrEmpty(source) &&
                source.Contains(PaletteUriMarker, StringComparison.OrdinalIgnoreCase))
            {
                existingIndex = i;
                break;
            }
        }

        if (existingIndex >= 0)
        {
            merged[existingIndex] = newPalette;
        }
        else
        {
            // Insert palette at index 0 so ModernControls.xaml DynamicResources resolve cleanly.
            merged.Insert(0, newPalette);
        }

        Color captionColor = GetColor("TitleBarColor", Color.FromRgb(0x10, 0x11, 0x14));
        Color borderColor = GetColor("BorderColor", Color.FromRgb(0x2E, 0x32, 0x3A));

        foreach (Window window in app.Windows)
        {
            WindowChromeHelper.EnableDarkTitleBar(window, captionColor, borderColor);
        }

        ThemeChanged?.Invoke(null, safeTheme);
    }

    /// <summary>
    /// Resolves a themed <see cref="Color"/> resource from Application resources with a safe fallback.
    /// </summary>
    public static Color GetColor(string resourceKey, Color fallback)
    {
        if (Application.Current?.TryFindResource(resourceKey) is Color color)
        {
            return color;
        }

        return fallback;
    }

    /// <summary>
    /// Resolves a themed <see cref="Brush"/> resource from Application resources with a safe fallback.
    /// </summary>
    public static Brush GetBrush(string resourceKey, Brush fallback)
    {
        if (Application.Current?.TryFindResource(resourceKey) is Brush brush)
        {
            return brush;
        }

        return fallback;
    }
}
