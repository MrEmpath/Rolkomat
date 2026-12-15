using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Rollkomat.App.Themes;

/// <summary>
/// Enables native Windows 10/11 dark title bars (DWM immersive dark mode and optional Windows 11 caption tint)
/// on WPF windows with safe no-op fallback on unsupported OS builds.
/// </summary>
public static class WindowChromeHelper
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int attr,
        ref int attrValue,
        int attrSize);

    /// <summary>
    /// Attaches dark title bar styling to <paramref name="window"/> immediately if its HWND exists,
    /// or automatically once <see cref="Window.SourceInitialized"/> fires.
    /// </summary>
    public static void EnableDarkTitleBar(Window window, Color? captionColor = null, Color? borderColor = null)
    {
        ArgumentNullException.ThrowIfNull(window);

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
}
