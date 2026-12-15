using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Rollkomat.App.Themes;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Media;

namespace Rollkomat.App.Controls;

/// <summary>
/// Interactive, hardware-accelerated WPF amplitude waveform canvas for Module 2's Music Track.
/// Renders full-track normalized peak/RMS bars, a dynamic mm:ss time axis, the highlighted active reel window
/// [AudioStart .. AudioStart + TargetDuration], a distinct Audio Start marker, hover timestamp readout,
/// and a scrubbable playback playhead (clicking/dragging scrubs playback only without mutating Audio Start).
/// </summary>
public sealed class AudioWaveformControl : FrameworkElement
{
    private const double TimeAxisHeight = 20.0;
    private const double TopPadding = 4.0;

    private Brush BackgroundBrush = CreateFrozenBrush(Color.FromRgb(0x10, 0x12, 0x16));
    private Brush RulerBackgroundBrush = CreateFrozenBrush(Color.FromRgb(0x19, 0x1C, 0x21));
    private Brush ActiveWindowFillBrush = CreateFrozenBrush(Color.FromArgb(0x30, 0x4C, 0x8B, 0xF5));
    private Brush PeakInactiveBrush = CreateFrozenBrush(Color.FromArgb(0x88, 0x64, 0x74, 0x8B));
    private Brush RmsInactiveBrush = CreateFrozenBrush(Color.FromArgb(0xBB, 0x94, 0xA3, 0xB8));
    private Brush PeakActiveBrush = CreateFrozenBrush(Color.FromArgb(0xAA, 0x4C, 0x8B, 0xF5));
    private Brush RmsActiveBrush = CreateFrozenBrush(Color.FromArgb(0xEE, 0x6A, 0xA4, 0xFF));
    private Brush StartMarkerBrush = CreateFrozenBrush(Color.FromRgb(0x2E, 0xA0, 0x7B));
    private Brush PlayheadBrush = CreateFrozenBrush(Color.FromRgb(0xD9, 0x9B, 0x38));
    private Brush HoverPillBrush = CreateFrozenBrush(Color.FromArgb(0xE6, 0x10, 0x12, 0x16));
    private Brush RulerTextBrush = CreateFrozenBrush(Color.FromRgb(0x9A, 0xA1, 0xAE));
    private Brush PlaceholderTextBrush = CreateFrozenBrush(Color.FromRgb(0x9A, 0xA1, 0xAE));
    private Brush WhiteTextBrush = CreateFrozenBrush(Color.FromRgb(0xE6, 0xE8, 0xEC));

    private Pen BorderPen = CreateFrozenPen(Color.FromRgb(0x2E, 0x32, 0x3A), 1.0);
    private Pen CenterLinePen = CreateFrozenPen(Color.FromArgb(0x66, 0x47, 0x55, 0x69), 1.0);
    private Pen RulerDividerPen = CreateFrozenPen(Color.FromRgb(0x2E, 0x32, 0x3A), 1.0);
    private Pen RulerTickPen = CreateFrozenPen(Color.FromRgb(0x64, 0x74, 0x8B), 1.0);
    private Pen StartMarkerPen = CreateFrozenPen(Color.FromRgb(0x2E, 0xA0, 0x7B), 2.0);
    private Pen PlayheadPen = CreateFrozenPen(Color.FromRgb(0xD9, 0x9B, 0x38), 2.0);
    private Pen ActiveWindowBorderPen = CreateFrozenPen(Color.FromArgb(0x88, 0x4C, 0x8B, 0xF5), 1.0);
    private Pen TruncationEdgePen = CreateFrozenPen(Color.FromRgb(0xD9, 0x9B, 0x38), 2.0);
    private Pen HoverGuidePen = CreateFrozenPen(Color.FromArgb(0x70, 0xE2, 0xE8, 0xF0), 1.0);

    private static readonly Typeface RulerTypeface = new("Consolas");
    private static readonly Typeface UiTypeface = new("Segoe UI");

    private bool _isDragging;
    private double? _hoverX;

    public static readonly DependencyProperty WaveformDataProperty = DependencyProperty.Register(
        nameof(WaveformData),
        typeof(AudioWaveformData),
        typeof(AudioWaveformControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AudioStartSecondsProperty = DependencyProperty.Register(
        nameof(AudioStartSeconds),
        typeof(double),
        typeof(AudioWaveformControl),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TargetDurationSecondsProperty = DependencyProperty.Register(
        nameof(TargetDurationSeconds),
        typeof(double),
        typeof(AudioWaveformControl),
        new FrameworkPropertyMetadata(35.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PlayheadSecondsProperty = DependencyProperty.Register(
        nameof(PlayheadSeconds),
        typeof(double),
        typeof(AudioWaveformControl),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public AudioWaveformControl()
    {
        ClipToBounds = true;
        Cursor = Cursors.Hand;
        RefreshThemeBrushes();
        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        ThemeManager.ThemeChanged += OnThemeChanged;
        RefreshThemeBrushes();
        InvalidateVisual();
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, AppTheme theme)
    {
        RefreshThemeBrushes();
        InvalidateVisual();
    }

    private void RefreshThemeBrushes()
    {
        Color bg = ThemeManager.GetColor("WaveformBgColor", Color.FromRgb(0x10, 0x12, 0x16));
        Color rulerBg = ThemeManager.GetColor("WaveformRulerBgColor", Color.FromRgb(0x19, 0x1C, 0x21));
        Color accent = ThemeManager.GetColor("WaveformAccentColor", Color.FromRgb(0x4C, 0x8B, 0xF5));
        Color activeRms = ThemeManager.GetColor("WaveformActiveRmsColor", Color.FromRgb(0x6A, 0xA4, 0xFF));
        Color start = ThemeManager.GetColor("WaveformStartColor", Color.FromRgb(0x2E, 0xA0, 0x7B));
        Color playhead = ThemeManager.GetColor("WaveformPlayheadColor", Color.FromRgb(0xD9, 0x9B, 0x38));
        Color border = ThemeManager.GetColor("BorderColor", Color.FromRgb(0x2E, 0x32, 0x3A));
        Color muted = ThemeManager.GetColor("TextMutedColor", Color.FromRgb(0x9A, 0xA1, 0xAE));
        Color primary = ThemeManager.GetColor("TextPrimaryColor", Color.FromRgb(0xE6, 0xE8, 0xEC));
        Color warning = ThemeManager.GetColor("WarningColor", Color.FromRgb(0xD9, 0x9B, 0x38));

        BackgroundBrush = CreateFrozenBrush(bg);
        RulerBackgroundBrush = CreateFrozenBrush(rulerBg);
        ActiveWindowFillBrush = CreateFrozenBrush(Color.FromArgb(0x2E, accent.R, accent.G, accent.B));
        PeakInactiveBrush = CreateFrozenBrush(Color.FromArgb(0x78, muted.R, muted.G, muted.B));
        RmsInactiveBrush = CreateFrozenBrush(Color.FromArgb(0xB0, muted.R, muted.G, muted.B));
        PeakActiveBrush = CreateFrozenBrush(Color.FromArgb(0xAA, accent.R, accent.G, accent.B));
        RmsActiveBrush = CreateFrozenBrush(Color.FromArgb(0xEE, activeRms.R, activeRms.G, activeRms.B));
        StartMarkerBrush = CreateFrozenBrush(start);
        PlayheadBrush = CreateFrozenBrush(playhead);
        HoverPillBrush = CreateFrozenBrush(Color.FromArgb(0xE8, bg.R, bg.G, bg.B));
        RulerTextBrush = CreateFrozenBrush(muted);
        PlaceholderTextBrush = CreateFrozenBrush(muted);
        WhiteTextBrush = CreateFrozenBrush(primary);

        BorderPen = CreateFrozenPen(border, 1.0);
        CenterLinePen = CreateFrozenPen(Color.FromArgb(0x55, muted.R, muted.G, muted.B), 1.0);
        RulerDividerPen = CreateFrozenPen(border, 1.0);
        RulerTickPen = CreateFrozenPen(Color.FromArgb(0xAA, muted.R, muted.G, muted.B), 1.0);
        StartMarkerPen = CreateFrozenPen(start, 2.0);
        PlayheadPen = CreateFrozenPen(playhead, 2.0);
        ActiveWindowBorderPen = CreateFrozenPen(Color.FromArgb(0x99, accent.R, accent.G, accent.B), 1.0);
        TruncationEdgePen = CreateFrozenPen(warning, 2.0);
        HoverGuidePen = CreateFrozenPen(Color.FromArgb(0x70, primary.R, primary.G, primary.B), 1.0);
    }

    /// <summary>
    /// Raised when the user clicks or drags on the waveform to scrub the playback playhead.
    /// </summary>
    public event EventHandler<double>? ScrubRequested;

    public AudioWaveformData? WaveformData
    {
        get => (AudioWaveformData?)GetValue(WaveformDataProperty);
        set => SetValue(WaveformDataProperty, value);
    }

    public double AudioStartSeconds
    {
        get => (double)GetValue(AudioStartSecondsProperty);
        set => SetValue(AudioStartSecondsProperty, value);
    }

    public double TargetDurationSeconds
    {
        get => (double)GetValue(TargetDurationSecondsProperty);
        set => SetValue(TargetDurationSecondsProperty, value);
    }

    public double PlayheadSeconds
    {
        get => (double)GetValue(PlayheadSecondsProperty);
        set => SetValue(PlayheadSecondsProperty, value);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!TryGetValidDuration(out double duration))
        {
            return;
        }

        _isDragging = true;
        CaptureMouse();
        double x = e.GetPosition(this).X;
        _hoverX = x;
        RaiseScrubForX(x, duration);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        double x = e.GetPosition(this).X;
        _hoverX = x;

        if (_isDragging && TryGetValidDuration(out double duration))
        {
            RaiseScrubForX(x, duration);
        }

        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_isDragging)
        {
            _isDragging = false;
            ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverX = null;
        InvalidateVisual();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _isDragging = false;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width < 4.0 || height < TimeAxisHeight + 8.0)
        {
            return;
        }

        double waveHeight = height - TimeAxisHeight;
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Background & time axis ruler strip.
        dc.DrawRectangle(BackgroundBrush, null, new Rect(0, 0, width, waveHeight));
        dc.DrawRectangle(RulerBackgroundBrush, null, new Rect(0, waveHeight, width, TimeAxisHeight));
        dc.DrawLine(RulerDividerPen, new Point(0, waveHeight), new Point(width, waveHeight));

        AudioWaveformData? data = WaveformData;
        if (data is null || data.AudioDurationSeconds <= 0.0 || data.BucketCount == 0)
        {
            var placeholder = new FormattedText(
                "Load or drop an .mp3 track to view amplitude waveform, audition audio, and pick Audio Start.",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                11.5,
                PlaceholderTextBrush,
                pixelsPerDip);

            double textX = Math.Max(10.0, (width - placeholder.Width) / 2.0);
            double textY = Math.Max(4.0, (waveHeight - placeholder.Height) / 2.0);
            dc.DrawText(placeholder, new Point(textX, textY));
            dc.DrawRectangle(null, BorderPen, new Rect(0.5, 0.5, width - 1.0, height - 1.0));
            return;
        }

        double duration = data.AudioDurationSeconds;
        double safeStart = double.IsFinite(AudioStartSeconds) ? Math.Clamp(AudioStartSeconds, 0.0, duration) : 0.0;
        double safeTarget = double.IsFinite(TargetDurationSeconds) && TargetDurationSeconds > 0.0 ? TargetDurationSeconds : 0.0;
        double rawEnd = safeStart + safeTarget;
        bool isTruncated = rawEnd > duration + 0.05;
        double activeEnd = Math.Min(duration, rawEnd);

        double startX = TimeToX(safeStart, duration, width);
        double endX = TimeToX(activeEnd, duration, width);

        // Center zero-amplitude guide line.
        double centerY = TopPadding + (waveHeight - TopPadding * 2.0) / 2.0;
        dc.DrawLine(CenterLinePen, new Point(0, centerY), new Point(width, centerY));

        // Active reel window highlight [AudioStart .. min(AudioStart + TargetDuration, Duration)].
        if (endX > startX + 0.5)
        {
            var activeRect = new Rect(startX, 0, endX - startX, waveHeight);
            dc.DrawRectangle(ActiveWindowFillBrush, null, activeRect);
            dc.DrawLine(ActiveWindowBorderPen, new Point(startX, 0.5), new Point(endX, 0.5));
            dc.DrawLine(ActiveWindowBorderPen, new Point(endX, 0), new Point(endX, waveHeight));

            if (isTruncated)
            {
                dc.DrawLine(TruncationEdgePen, new Point(width - 1.5, 0), new Point(width - 1.5, waveHeight));
            }
        }

        // Mirrored peak + RMS amplitude bars.
        int count = data.BucketCount;
        double slotWidth = width / count;
        double barWidth = Math.Max(1.0, slotWidth - (slotWidth >= 3.0 ? 0.8 : 0.2));
        double maxHalfHeight = Math.Max(4.0, (waveHeight - TopPadding * 2.0) / 2.0);

        for (int i = 0; i < count; i++)
        {
            double x = i * slotWidth;
            double bucketMidTime = ((i + 0.5) / count) * duration;
            bool inActiveWindow = bucketMidTime >= safeStart && bucketMidTime <= activeEnd;

            double peak = Math.Clamp(data.NormalizedPeaks[i], 0.0, 1.0);
            double rms = i < data.NormalizedRms.Count ? Math.Clamp(data.NormalizedRms[i], 0.0, peak) : peak * 0.65;

            double peakHalf = Math.Max(1.0, peak * maxHalfHeight);
            dc.DrawRectangle(
                inActiveWindow ? PeakActiveBrush : PeakInactiveBrush,
                null,
                new Rect(x, centerY - peakHalf, barWidth, peakHalf * 2.0));

            if (rms > 0.01)
            {
                double rmsHalf = Math.Max(1.0, rms * maxHalfHeight);
                dc.DrawRectangle(
                    inActiveWindow ? RmsActiveBrush : RmsInactiveBrush,
                    null,
                    new Rect(x, centerY - rmsHalf, barWidth, rmsHalf * 2.0));
            }
        }

        // Dynamic mm:ss time axis ruler.
        DrawTimeAxis(dc, width, waveHeight, duration, pixelsPerDip);

        // Audio Start vertical marker + compact START pill.
        dc.DrawLine(StartMarkerPen, new Point(startX, 0), new Point(startX, waveHeight));
        var startBadgeText = new FormattedText(
            "START",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            RulerTypeface,
            8.5,
            WhiteTextBrush,
            pixelsPerDip);
        double badgeW = startBadgeText.Width + 6.0;
        double badgeH = startBadgeText.Height + 2.0;
        double badgeX = Math.Clamp(startX + 2.0, 2.0, Math.Max(2.0, width - badgeW - 2.0));
        dc.DrawRoundedRectangle(StartMarkerBrush, null, new Rect(badgeX, 2.0, badgeW, badgeH), 2.0, 2.0);
        dc.DrawText(startBadgeText, new Point(badgeX + 3.0, 3.0));

        // Playback playhead line + top pointer triangle.
        double safePlayhead = double.IsFinite(PlayheadSeconds) ? Math.Clamp(PlayheadSeconds, 0.0, duration) : 0.0;
        double playheadX = TimeToX(safePlayhead, duration, width);
        dc.DrawLine(PlayheadPen, new Point(playheadX, 0), new Point(playheadX, waveHeight));

        var triangle = new StreamGeometry();
        using (StreamGeometryContext ctx = triangle.Open())
        {
            ctx.BeginFigure(new Point(playheadX - 5.0, 0.0), isFilled: true, isClosed: true);
            ctx.LineTo(new Point(playheadX + 5.0, 0.0), isStroked: false, isSmoothJoin: false);
            ctx.LineTo(new Point(playheadX, 7.0), isStroked: false, isSmoothJoin: false);
        }

        triangle.Freeze();
        dc.DrawGeometry(PlayheadBrush, null, triangle);

        // Hover timestamp indicator.
        if (_hoverX.HasValue)
        {
            double hx = Math.Clamp(_hoverX.Value, 0.0, width);
            double hoverSeconds = (hx / width) * duration;
            dc.DrawLine(HoverGuidePen, new Point(hx, 0), new Point(hx, waveHeight));

            var hoverText = new FormattedText(
                FormatAxisTime(hoverSeconds, includeTenths: true),
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                RulerTypeface,
                10.0,
                WhiteTextBrush,
                pixelsPerDip);

            double pillW = hoverText.Width + 8.0;
            double pillH = hoverText.Height + 4.0;
            double pillX = hx + 6.0 + pillW <= width ? hx + 6.0 : Math.Max(2.0, hx - pillW - 6.0);
            double pillY = Math.Max(2.0, waveHeight - pillH - 4.0);
            dc.DrawRoundedRectangle(HoverPillBrush, HoverGuidePen, new Rect(pillX, pillY, pillW, pillH), 3.0, 3.0);
            dc.DrawText(hoverText, new Point(pillX + 4.0, pillY + 2.0));
        }

        // Outer frame border.
        dc.DrawRectangle(null, BorderPen, new Rect(0.5, 0.5, width - 1.0, height - 1.0));
    }

    private void DrawTimeAxis(
        DrawingContext dc,
        double width,
        double waveHeight,
        double duration,
        double pixelsPerDip)
    {
        double tickStepSeconds = ChooseTickIntervalSeconds(duration, width);
        for (double t = 0.0; t <= duration + 0.001; t += tickStepSeconds)
        {
            double x = TimeToX(t, duration, width);
            dc.DrawLine(RulerTickPen, new Point(x, waveHeight), new Point(x, waveHeight + 4.5));

            var label = new FormattedText(
                FormatAxisTime(t, includeTenths: false),
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                RulerTypeface,
                9.5,
                RulerTextBrush,
                pixelsPerDip);

            double labelX = x + 3.0;
            if (labelX + label.Width > width - 2.0)
            {
                labelX = Math.Max(2.0, x - label.Width - 3.0);
            }

            dc.DrawText(label, new Point(labelX, waveHeight + 4.0));
        }
    }

    private static double ChooseTickIntervalSeconds(double durationSeconds, double widthPixels)
    {
        double[] candidates = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600];
        const double minPixelsBetweenTicks = 64.0;
        double maxTicks = Math.Max(2.0, widthPixels / minPixelsBetweenTicks);
        double minStep = durationSeconds / maxTicks;

        foreach (double step in candidates)
        {
            if (step >= minStep)
            {
                return step;
            }
        }

        return 600.0;
    }

    private static string FormatAxisTime(double seconds, bool includeTenths)
    {
        double clamped = Math.Max(0.0, seconds);
        var ts = TimeSpan.FromSeconds(clamped);
        int totalMinutes = (int)ts.TotalMinutes;
        return includeTenths
            ? $"{totalMinutes:00}:{ts.Seconds:00}.{ts.Milliseconds / 100}"
            : $"{totalMinutes:00}:{ts.Seconds:00}";
    }

    private bool TryGetValidDuration(out double duration)
    {
        if (WaveformData is { AudioDurationSeconds: > 0.0 } data)
        {
            duration = data.AudioDurationSeconds;
            return true;
        }

        duration = 0.0;
        return false;
    }

    private void RaiseScrubForX(double x, double duration)
    {
        if (ActualWidth <= 0.0)
        {
            return;
        }

        double ratio = Math.Clamp(x / ActualWidth, 0.0, 1.0);
        double targetSeconds = Math.Round(ratio * duration, 3);
        ScrubRequested?.Invoke(this, targetSeconds);
    }

    private static double TimeToX(double seconds, double duration, double width) =>
        duration > 0.0 ? Math.Clamp(seconds / duration, 0.0, 1.0) * width : 0.0;

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen CreateFrozenPen(Color color, double thickness)
    {
        var pen = new Pen(CreateFrozenBrush(color), thickness);
        pen.Freeze();
        return pen;
    }
}
