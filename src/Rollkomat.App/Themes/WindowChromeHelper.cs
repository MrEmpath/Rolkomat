using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Rollkomat.App.Themes;

/// <summary>
/// Enables native Windows 10/11 dark title bars (DWM immersive dark mode and optional Windows 11 caption tint)
/// and applies the Rollkomat application icon consistently across WPF windows with safe no-op fallback.
/// </summary>
public static class WindowChromeHelper
{
    private const string AppIconPackUri = "pack://application:,,,/Assets/Rollkomat.ico";
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;

    private static readonly Lazy<ImageSource?> CachedAppIcon = new(LoadAppIconSafe);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int attr,
        ref int attrValue,
        int attrSize);

    /// <summary>
    /// Attaches the Rollkomat application icon to <paramref name="window"/> if no explicit icon is already set.
    /// </summary>
    public static void ApplyAppIcon(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        if (window.Icon is not null)
        {
            return;
        }

        ImageSource? appIcon = CachedAppIcon.Value;
        if (appIcon is not null)
        {
            window.Icon = appIcon;
        }
    }

    /// <summary>
    /// Attaches dark title bar styling and the Rollkomat application icon to <paramref name="window"/> immediately
    /// if its HWND exists, or automatically once <see cref="Window.SourceInitialized"/> fires.
    /// </summary>
    public static void EnableDarkTitleBar(Window window, Color? captionColor = null, Color? borderColor = null)
    {
        ArgumentNullException.ThrowIfNull(window);

        ApplyAppIcon(window);

        var helper = new WindowInteropHelper(window);
        if (helper.Handle != IntPtr.Zero)
        {
            ApplyToHandle(helper.Handle, captionColor, borderColor);
            return;
        }

        void OnSourceInitialized(object? sender, EventArgs args)
        {
            window.SourceInitialized -= OnSourceInitialized;
            IntPtr handle = new WindowInteropHelper(window).Handle;
            if (handle != IntPtr.Zero)
            {
                Color effectiveCaption = captionColor ?? ThemeManager.GetColor("TitleBarColor", Color.FromRgb(0x10, 0x11, 0x14));
                Color effectiveBorder = borderColor ?? ThemeManager.GetColor("BorderColor", Color.FromRgb(0x2E, 0x32, 0x3A));
                ApplyToHandle(handle, effectiveCaption, effectiveBorder);
            }
        }

        window.SourceInitialized += OnSourceInitialized;
    }

    private static void ApplyToHandle(IntPtr hwnd, Color? captionColor, Color? borderColor)
    {
        try
        {
            int useDarkMode = 1;
            int hr = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDarkMode, sizeof(int));
            if (hr != 0)
            {
                // Fallback attribute ID for pre-20H1 Windows 10 builds.
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref useDarkMode, sizeof(int));
            }

            if (captionColor.HasValue)
            {
                int colorRef = ToColorRef(captionColor.Value);
                _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref colorRef, sizeof(int));
            }

            if (borderColor.HasValue)
            {
                int borderRef = ToColorRef(borderColor.Value);
                _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderRef, sizeof(int));
            }
        }
        catch (Exception)
        {
            // Ignore on unsupported Windows versions; window still renders normally.
        }
    }

    /// <summary>
    /// Converts a WPF RGB color into a Win32 COLORREF (0x00BBGGRR).
    /// </summary>
    private static int ToColorRef(Color color) =>
        color.R | (color.G << 8) | (color.B << 16);

    private static ImageSource? LoadAppIconSafe()
    {
        try
        {
            // BitmapFrame preserves multi-resolution .ico entries so Windows picks crisp 16/24/32/48 px frames per DPI.
            BitmapFrame frame = BitmapFrame.Create(new Uri(AppIconPackUri, UriKind.Absolute));
            if (frame.CanFreeze)
            {
                frame.Freeze();
            }

            return frame;
        }
        catch (Exception)
        {
            // Safe fallback: window still opens with the default OS icon if the embedded resource cannot be decoded.
            return null;
        }
    }
}
