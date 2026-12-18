using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Rollkomat.App.Themes;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Editor;
using Rollkomat.Core.Editor.Engine;
using Rollkomat.Core.Validation;

namespace Rollkomat.App.Controls;

/// <summary>
/// Event payload emitted when the user finishes moving a clip horizontally and/or across tracks.
/// </summary>
public sealed class TimelineClipMovedEventArgs : EventArgs
{
    public TimelineClipMovedEventArgs(string clipId, string targetTrackId, double newStartSeconds)
    {
        ClipId = clipId;
        TargetTrackId = targetTrackId;
        NewStartSeconds = newStartSeconds;
    }

    public string ClipId { get; }
    public string TargetTrackId { get; }
    public double NewStartSeconds { get; }
}

/// <summary>
/// Event payload emitted when the user finishes trimming a clip's left or right edge.
/// </summary>
public sealed class TimelineClipTrimmedEventArgs : EventArgs
{
    public TimelineClipTrimmedEventArgs(string clipId, double newBoundarySeconds, bool isLeftEdge)
    {
        ClipId = clipId;
        NewBoundarySeconds = newBoundarySeconds;
        IsLeftEdge = isLeftEdge;
    }

    public string ClipId { get; }
    public double NewBoundarySeconds { get; }
    public bool IsLeftEdge { get; }
}

/// <summary>
/// Event payload emitted while dragging or committing a VEGAS-style top-corner Fade / Transition handle.
/// </summary>
public sealed class TimelineClipFadeChangedEventArgs : EventArgs
{
    public TimelineClipFadeChangedEventArgs(string clipId, bool isLeftEdge, double newDurationSeconds, bool isLivePreview)
    {
        ClipId = clipId;
        IsLeftEdge = isLeftEdge;
        NewDurationSeconds = newDurationSeconds;
        IsLivePreview = isLivePreview;
    }

    public string ClipId { get; }
    public bool IsLeftEdge { get; }
    public double NewDurationSeconds { get; }
    public bool IsLivePreview { get; }
}

/// <summary>
/// Event payload emitted when files or Media Bin items are dropped onto the timeline at a specific track &amp; time.
/// </summary>
public sealed class TimelineExternalDropEventArgs : EventArgs
{
    public TimelineExternalDropEventArgs(IReadOnlyList<string> filePaths, string? targetTrackId, double targetStartSeconds)
    {
        FilePaths = filePaths;
        TargetTrackId = targetTrackId;
        TargetStartSeconds = targetStartSeconds;
    }

    public IReadOnlyList<string> FilePaths { get; }
    public string? TargetTrackId { get; }
    public double TargetStartSeconds { get; }
}

/// <summary>
/// Custom hardware-accelerated WPF multi-track NLE timeline canvas for Module 3.
/// Renders track headers (Mute/Solo/Lock/Remove), a dynamic time ruler with beat-grid snapping lines,
/// color-coded video/image/audio/text clips with offline badges, Stage 3C audio fade curves,
/// video/text transition wedges &amp; beat-centered ribbons, VEGAS-style overlap <c>X</c> crossfades,
/// draggable top-corner Fade/Transition handles separate from lower-edge Trim handles,
/// smooth drag previews, playhead scrubbing, and Ctrl+Wheel zoom.
/// </summary>
public sealed class MultiTrackTimelineControl : FrameworkElement
{
    private const double TrackHeaderWidth = 178.0;
    private const double RulerHeight = 28.0;
    private const double TrackSpacing = 3.0;
    private const double TrimHandleHitWidth = 9.0;
    private const double CornerFadeHandleWidth = 13.0;
    private const double CornerFadeHandleHeight = 14.0;
    private const double ClipVerticalInset = 4.0;

    private static readonly Typeface UiTypeface = new("Segoe UI");
    private static readonly Typeface BoldUiTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface MonoTypeface = new("Consolas");

    private enum DragMode
    {
        None,
        ScrubPlayhead,
        MoveClip,
        TrimLeft,
        TrimRight,
        FadeLeft,
        FadeRight
    }

    private enum HeaderButtonKind
    {
        Mute,
        Solo,
        Lock,
        Remove
    }

    private readonly record struct TrackLayout(EditorTrack Track, double Top, double Height);
    private readonly record struct HeaderButtonRect(string TrackId, HeaderButtonKind Kind, Rect Bounds);
    private readonly record struct ClipLayout(EditorClip Clip, Rect Bounds, bool IsOffline);

    private readonly List<TrackLayout> _trackLayouts = [];
    private readonly List<HeaderButtonRect> _headerButtons = [];
    private readonly List<ClipLayout> _clipLayouts = [];

    private DragMode _dragMode = DragMode.None;
    private EditorClip? _dragClip;
    private Point _dragStartPoint;
    private bool _hasExceededDragThreshold;
    private double _dragPointerOffsetSeconds;
    private double _dragPreviewStartSeconds;
    private double _dragPreviewEndSeconds;
    private double _dragPreviewFadeSeconds;
    private string? _dragPreviewTrackId;

    // Theme-synced frozen brushes and pens.
    private Brush _bgBrush = CreateBrush(Color.FromRgb(0x10, 0x12, 0x16));
    private Brush _rulerBgBrush = CreateBrush(Color.FromRgb(0x19, 0x1C, 0x21));
    private Brush _headerBgBrush = CreateBrush(Color.FromRgb(0x1C, 0x1E, 0x22));
    private Brush _trackBgBrush = CreateBrush(Color.FromRgb(0x16, 0x18, 0x1D));
    private Brush _trackAltBgBrush = CreateBrush(Color.FromRgb(0x19, 0x1C, 0x22));
    private Brush _trackLockedOverlayBrush = CreateBrush(Color.FromArgb(0x45, 0x0A, 0x0B, 0x0E));
    private Brush _textPrimaryBrush = CreateBrush(Color.FromRgb(0xE6, 0xE8, 0xEC));
    private Brush _textMutedBrush = CreateBrush(Color.FromRgb(0x9A, 0xA1, 0xAE));
    private Brush _playheadBrush = CreateBrush(Color.FromRgb(0xD9, 0x9B, 0x38));
    private Brush _videoClipBrush = CreateBrush(Color.FromRgb(0x27, 0x4C, 0x7E));
    private Brush _stillClipBrush = CreateBrush(Color.FromRgb(0x1E, 0x5E, 0x5B));
    private Brush _audioClipBrush = CreateBrush(Color.FromRgb(0x22, 0x5B, 0x45));
    private Brush _textClipBrush = CreateBrush(Color.FromRgb(0x5A, 0x3E, 0x7A));
    private Brush _mutedClipOverlayBrush = CreateBrush(Color.FromArgb(0x75, 0x10, 0x12, 0x16));
    private Brush _buttonIdleBrush = CreateBrush(Color.FromRgb(0x28, 0x2C, 0x34));
    private Brush _muteActiveBrush = CreateBrush(Color.FromRgb(0xB8, 0x45, 0x45));
    private Brush _soloActiveBrush = CreateBrush(Color.FromRgb(0xC9, 0x8F, 0x2C));
    private Brush _lockActiveBrush = CreateBrush(Color.FromRgb(0x4C, 0x8B, 0xF5));
    private Brush _offlineBadgeBrush = CreateBrush(Color.FromRgb(0xB8, 0x45, 0x45));
    private Brush _handleGripBrush = CreateBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF));
    private Brush _fadeShadeBrush = CreateBrush(Color.FromArgb(0x78, 0x08, 0x0A, 0x0E));
    private Brush _transitionRibbonBrush = CreateBrush(Color.FromArgb(0x88, 0xD9, 0x9B, 0x38));
    private Brush _audioOverlapBrush = CreateBrush(Color.FromArgb(0x66, 0x2E, 0xA0, 0x7B));
    private Brush _transitionBadgeBgBrush = CreateBrush(Color.FromArgb(0xD8, 0x14, 0x17, 0x1D));
    private Brush _cornerHandleBrush = CreateBrush(Color.FromArgb(0xCC, 0xF5, 0xC4, 0x51));

    private Pen _borderPen = CreatePen(Color.FromRgb(0x2E, 0x32, 0x3A), 1.0);
    private Pen _rulerTickPen = CreatePen(Color.FromArgb(0xA0, 0x9A, 0xA1, 0xAE), 1.0);
    private Pen _beatGridPen = CreatePen(Color.FromArgb(0x32, 0x4C, 0x8B, 0xF5), 1.0);
    private Pen _beatBarPen = CreatePen(Color.FromArgb(0x60, 0x4C, 0x8B, 0xF5), 1.2);
    private Pen _playheadPen = CreatePen(Color.FromRgb(0xD9, 0x9B, 0x38), 2.0);
    private Pen _clipBorderPen = CreatePen(Color.FromArgb(0xAA, 0xFF, 0xFF, 0xFF), 1.0);
    private Pen _selectedClipPen = CreatePen(Color.FromRgb(0xF5, 0xC4, 0x51), 2.2);
    private Pen _offlineClipPen = CreatePen(Color.FromRgb(0xE0, 0x52, 0x52), 2.0);
    private Pen _fadeCurvePen = CreatePen(Color.FromArgb(0xDD, 0xF5, 0xC4, 0x51), 1.6);
    private Pen _crossfadeLinePen = CreatePen(Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF), 1.5);
    private Pen _transitionRibbonBorderPen = CreatePen(Color.FromArgb(0xCC, 0xF5, 0xC4, 0x51), 1.2);

    public static readonly DependencyProperty TimelineDocumentProperty = DependencyProperty.Register(
        nameof(TimelineDocument),
        typeof(EditorTimelineDocument),
        typeof(MultiTrackTimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectedClipIdProperty = DependencyProperty.Register(
        nameof(SelectedClipId),
        typeof(string),
        typeof(MultiTrackTimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PlayheadSecondsProperty = DependencyProperty.Register(
        nameof(PlayheadSeconds),
        typeof(double),
        typeof(MultiTrackTimelineControl),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ZoomPixelsPerSecondProperty = DependencyProperty.Register(
        nameof(ZoomPixelsPerSecond),
        typeof(double),
        typeof(MultiTrackTimelineControl),
        new FrameworkPropertyMetadata(48.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty HorizontalOffsetSecondsProperty = DependencyProperty.Register(
        nameof(HorizontalOffsetSeconds),
        typeof(double),
        typeof(MultiTrackTimelineControl),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty OfflineClipIdsProperty = DependencyProperty.Register(
        nameof(OfflineClipIds),
        typeof(IReadOnlySet<string>),
        typeof(MultiTrackTimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public MultiTrackTimelineControl()
    {
        ClipToBounds = true;
        AllowDrop = true;
        Focusable = true;
        RefreshThemeBrushes();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public EditorTimelineDocument? TimelineDocument
    {
        get => (EditorTimelineDocument?)GetValue(TimelineDocumentProperty);
        set => SetValue(TimelineDocumentProperty, value);
    }

    public string? SelectedClipId
    {
        get => (string?)GetValue(SelectedClipIdProperty);
        set => SetValue(SelectedClipIdProperty, value);
    }

    public double PlayheadSeconds
    {
        get => (double)GetValue(PlayheadSecondsProperty);
        set => SetValue(PlayheadSecondsProperty, value);
    }

    public double ZoomPixelsPerSecond
    {
        get => (double)GetValue(ZoomPixelsPerSecondProperty);
        set => SetValue(ZoomPixelsPerSecondProperty, value);
    }

    public double HorizontalOffsetSeconds
    {
        get => (double)GetValue(HorizontalOffsetSecondsProperty);
        set => SetValue(HorizontalOffsetSecondsProperty, value);
    }

    public IReadOnlySet<string>? OfflineClipIds
    {
        get => (IReadOnlySet<string>?)GetValue(OfflineClipIdsProperty);
        set => SetValue(OfflineClipIdsProperty, value);
    }

    public event EventHandler<double>? PlayheadScrubbed;
    public event EventHandler<string?>? ClipSelected;
    public event EventHandler<TimelineClipMovedEventArgs>? ClipMoved;
    public event EventHandler<TimelineClipTrimmedEventArgs>? ClipTrimmed;
    public event EventHandler<TimelineClipFadeChangedEventArgs>? ClipFadeChanged;
    public event EventHandler<double>? ZoomChanged;
    public event EventHandler<double>? HorizontalOffsetChanged;
    public event EventHandler<string>? TrackMuteToggled;
    public event EventHandler<string>? TrackSoloToggled;
    public event EventHandler<string>? TrackLockToggled;
    public event EventHandler<string>? TrackRemoveRequested;
    public event EventHandler<TimelineExternalDropEventArgs>? ExternalFilesDropped;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        ThemeManager.ThemeChanged += OnThemeChanged;
        RefreshThemeBrushes();
        InvalidateVisual();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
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
        Color ruler = ThemeManager.GetColor("WaveformRulerBgColor", Color.FromRgb(0x19, 0x1C, 0x21));
        Color surface = ThemeManager.GetColor("SurfaceColor", Color.FromRgb(0x1C, 0x1E, 0x22));
        Color surfaceAlt = ThemeManager.GetColor("SurfaceAltColor", Color.FromRgb(0x24, 0x27, 0x2D));
        Color border = ThemeManager.GetColor("BorderColor", Color.FromRgb(0x2E, 0x32, 0x3A));
        Color primary = ThemeManager.GetColor("TextPrimaryColor", Color.FromRgb(0xE6, 0xE8, 0xEC));
        Color muted = ThemeManager.GetColor("TextMutedColor", Color.FromRgb(0x9A, 0xA1, 0xAE));
        Color accent = ThemeManager.GetColor("AccentColor", Color.FromRgb(0x4C, 0x8B, 0xF5));
        Color teal = ThemeManager.GetColor("TealColor", Color.FromRgb(0x1F, 0x8A, 0x82));
        Color success = ThemeManager.GetColor("SuccessColor", Color.FromRgb(0x2E, 0xA0, 0x7B));
        Color warning = ThemeManager.GetColor("WarningColor", Color.FromRgb(0xD9, 0x9B, 0x38));
        Color danger = ThemeManager.GetColor("DangerColor", Color.FromRgb(0xD1, 0x55, 0x55));
        Color playhead = ThemeManager.GetColor("WaveformPlayheadColor", warning);

        _bgBrush = CreateBrush(bg);
        _rulerBgBrush = CreateBrush(ruler);
        _headerBgBrush = CreateBrush(surface);
        _trackBgBrush = CreateBrush(Color.FromRgb((byte)Math.Min(255, bg.R + 5), (byte)Math.Min(255, bg.G + 5), (byte)Math.Min(255, bg.B + 7)));
        _trackAltBgBrush = CreateBrush(Color.FromRgb((byte)Math.Min(255, bg.R + 10), (byte)Math.Min(255, bg.G + 11), (byte)Math.Min(255, bg.B + 14)));
        _textPrimaryBrush = CreateBrush(primary);
        _textMutedBrush = CreateBrush(muted);
        _playheadBrush = CreateBrush(playhead);

        _videoClipBrush = CreateBrush(BlendColor(accent, bg, 0.58));
        _stillClipBrush = CreateBrush(BlendColor(teal, bg, 0.60));
        _audioClipBrush = CreateBrush(BlendColor(success, bg, 0.56));
        _textClipBrush = CreateBrush(BlendColor(Color.FromRgb(0x9B, 0x6B, 0xE8), bg, 0.58));
        _buttonIdleBrush = CreateBrush(surfaceAlt);
        _muteActiveBrush = CreateBrush(danger);
        _soloActiveBrush = CreateBrush(warning);
        _lockActiveBrush = CreateBrush(accent);
        _offlineBadgeBrush = CreateBrush(danger);
        _transitionRibbonBrush = CreateBrush(Color.FromArgb(0x66, warning.R, warning.G, warning.B));
        _audioOverlapBrush = CreateBrush(Color.FromArgb(0x55, success.R, success.G, success.B));
        _transitionBadgeBgBrush = CreateBrush(Color.FromArgb(0xDC, bg.R, bg.G, bg.B));
        _cornerHandleBrush = CreateBrush(Color.FromArgb(0xD8, warning.R, warning.G, warning.B));

        _borderPen = CreatePen(border, 1.0);
        _rulerTickPen = CreatePen(Color.FromArgb(0xA0, muted.R, muted.G, muted.B), 1.0);
        _beatGridPen = CreatePen(Color.FromArgb(0x2C, accent.R, accent.G, accent.B), 1.0);
        _beatBarPen = CreatePen(Color.FromArgb(0x5C, accent.R, accent.G, accent.B), 1.2);
        _playheadPen = CreatePen(playhead, 2.0);
        _clipBorderPen = CreatePen(Color.FromArgb(0x70, primary.R, primary.G, primary.B), 1.0);
        _selectedClipPen = CreatePen(warning, 2.2);
        _offlineClipPen = CreatePen(danger, 2.0);
        _fadeCurvePen = CreatePen(Color.FromArgb(0xE8, warning.R, warning.G, warning.B), 1.6);
        _crossfadeLinePen = CreatePen(Color.FromArgb(0xE8, primary.R, primary.G, primary.B), 1.4);
        _transitionRibbonBorderPen = CreatePen(Color.FromArgb(0xCC, warning.R, warning.G, warning.B), 1.2);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 1000.0 : availableSize.Width;
        double desiredHeight = RulerHeight + 16.0;
        if (TimelineDocument is not null)
        {
            foreach (EditorTrack track in TimelineDocument.Tracks)
            {
                desiredHeight += Math.Clamp(track.HeightPixels, 34.0, 140.0) + TrackSpacing;
            }
        }
        else
        {
            desiredHeight = 240.0;
        }

        double height = double.IsInfinity(availableSize.Height)
            ? Math.Max(200.0, desiredHeight)
            : Math.Max(desiredHeight, Math.Min(availableSize.Height, Math.Max(desiredHeight, 220.0)));
        return new Size(Math.Max(320.0, width), Math.Max(180.0, height));
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 10.0 || height <= 10.0)
        {
            return;
        }

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double pps = Math.Clamp(ZoomPixelsPerSecond, EditorTimelineValidator.MinZoomPixelsPerSecond, EditorTimelineValidator.MaxZoomPixelsPerSecond);
        double offsetSec = Math.Max(0.0, HorizontalOffsetSeconds);
        double trackAreaWidth = Math.Max(1.0, width - TrackHeaderWidth);

        dc.DrawRectangle(_bgBrush, null, new Rect(0, 0, width, height));

        _trackLayouts.Clear();
        _headerButtons.Clear();
        _clipLayouts.Clear();

        EditorTimelineDocument? doc = TimelineDocument;
        if (doc is null)
        {
            DrawEmptyPrompt(dc, width, height, dpi);
            return;
        }

        // 1. Compute track vertical layout rows.
        double currentY = RulerHeight + 2.0;
        IReadOnlyList<EditorTrack> orderedTracks = doc.Tracks.OrderBy(t => t.OrderIndex).ToList();
        for (int i = 0; i < orderedTracks.Count; i++)
        {
            EditorTrack track = orderedTracks[i];
            double rowHeight = Math.Clamp(track.HeightPixels, 34.0, 140.0);
            _trackLayouts.Add(new TrackLayout(track, currentY, rowHeight));
            currentY += rowHeight + TrackSpacing;
        }

        // 2. Draw track rows (left headers + right lane backgrounds).
        for (int i = 0; i < _trackLayouts.Count; i++)
        {
            TrackLayout layout = _trackLayouts[i];
            Brush laneBrush = i % 2 == 0 ? _trackBgBrush : _trackAltBgBrush;
            dc.DrawRectangle(laneBrush, null, new Rect(TrackHeaderWidth, layout.Top, trackAreaWidth, layout.Height));
            dc.DrawLine(_borderPen, new Point(0, layout.Top + layout.Height + 1.0), new Point(width, layout.Top + layout.Height + 1.0));

            if (layout.Track.IsLocked)
            {
                dc.DrawRectangle(_trackLockedOverlayBrush, null, new Rect(TrackHeaderWidth, layout.Top, trackAreaWidth, layout.Height));
            }
        }

        // 3. Draw vertical Beat Grid lines behind clips when BPM is set.
        if (doc.BeatGrid is { BeatIntervalSeconds: > 0.05 } beatGrid)
        {
            DrawBeatGrid(dc, beatGrid, offsetSec, pps, width, height);
        }

        // 4. Draw clips, fade curves, transition wedges, and crossfade overlaps inside clipped right timeline region.
        var timelineViewportClip = new RectangleGeometry(new Rect(TrackHeaderWidth, RulerHeight, trackAreaWidth, Math.Max(0.0, height - RulerHeight)));
        dc.PushClip(timelineViewportClip);
        try
        {
            DrawClips(dc, doc, offsetSec, pps, width, dpi);
            DrawTrackTransitionAndOverlapOverlays(dc, doc, offsetSec, pps, width, dpi);
            DrawActiveCornerFadeDragPill(dc, offsetSec, pps, width, dpi);
        }
        finally
        {
            dc.Pop();
        }

        // 5. Draw top Time Ruler & left Track Headers on top of clips so headers never bleed.
        dc.DrawRectangle(_rulerBgBrush, null, new Rect(0, 0, width, RulerHeight));
        dc.DrawLine(_borderPen, new Point(0, RulerHeight), new Point(width, RulerHeight));
        DrawTimeRuler(dc, offsetSec, pps, width, dpi);

        dc.DrawRectangle(_headerBgBrush, null, new Rect(0, 0, TrackHeaderWidth, RulerHeight));
        var cornerText = new FormattedText(
            "TRACKS",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            BoldUiTypeface,
            10.5,
            _textMutedBrush,
            dpi);
        dc.DrawText(cornerText, new Point(10, (RulerHeight - cornerText.Height) / 2.0));

        foreach (TrackLayout layout in _trackLayouts)
        {
            DrawTrackHeader(dc, layout, dpi);
        }

        dc.DrawLine(_borderPen, new Point(TrackHeaderWidth, 0), new Point(TrackHeaderWidth, height));

        // 6. Draw Playhead needle across ruler + all tracks.
        double playheadX = TimeToX(PlayheadSeconds, offsetSec, pps);
        if (playheadX >= TrackHeaderWidth && playheadX <= width)
        {
            dc.DrawLine(_playheadPen, new Point(playheadX, 0), new Point(playheadX, height));
            var head = new StreamGeometry();
            using (StreamGeometryContext ctx = head.Open())
            {
                ctx.BeginFigure(new Point(playheadX - 6, 0), true, true);
                ctx.LineTo(new Point(playheadX + 6, 0), true, false);
                ctx.LineTo(new Point(playheadX + 6, 8), true, false);
                ctx.LineTo(new Point(playheadX, 15), true, false);
                ctx.LineTo(new Point(playheadX - 6, 8), true, false);
            }

            head.Freeze();
            dc.DrawGeometry(_playheadBrush, null, head);
        }

        dc.DrawRectangle(null, _borderPen, new Rect(0.5, 0.5, width - 1.0, height - 1.0));
    }

    private void DrawEmptyPrompt(DrawingContext dc, double width, double height, double dpi)
    {
        var text = new FormattedText(
            "Multi-Track Timeline — Drag & drop clips here or click 'Send to Video Editor' from Module 2",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            UiTypeface,
            13.0,
            _textMutedBrush,
            dpi);
        dc.DrawText(text, new Point(Math.Max(16, (width - text.Width) / 2.0), Math.Max(16, (height - text.Height) / 2.0)));
    }

    private void DrawBeatGrid(DrawingContext dc, EditorBeatGridReference beatGrid, double offsetSec, double pps, double width, double height)
    {
        double interval = beatGrid.BeatIntervalSeconds;
        double visibleEnd = XToTime(width, offsetSec, pps);
        int firstIndex = Math.Max(0, (int)Math.Floor((offsetSec - beatGrid.BeatOffsetSeconds) / interval));
        int maxIterations = 2000;

        for (int i = firstIndex, count = 0; count < maxIterations; i++, count++)
        {
            double beatTime = beatGrid.BeatOffsetSeconds + (i * interval);
            if (beatTime > visibleEnd + interval)
            {
                break;
            }

            if (beatTime < offsetSec)
            {
                continue;
            }

            double x = TimeToX(beatTime, offsetSec, pps);
            if (x < TrackHeaderWidth || x > width)
            {
                continue;
            }

            bool isBarDownbeat = i % 4 == 0;
            dc.DrawLine(isBarDownbeat ? _beatBarPen : _beatGridPen, new Point(x, RulerHeight), new Point(x, height));
        }
    }

    private void DrawTimeRuler(DrawingContext dc, double offsetSec, double pps, double width, double dpi)
    {
        double majorStep = ChooseRulerStepSeconds(pps);
        double minorStep = majorStep / 4.0;
        double visibleEnd = XToTime(width, offsetSec, pps);

        double startMinor = Math.Floor(offsetSec / minorStep) * minorStep;
        int safety = 0;
        for (double t = Math.Max(0.0, startMinor); t <= visibleEnd + minorStep && safety < 2500; t += minorStep, safety++)
        {
            double x = TimeToX(t, offsetSec, pps);
            if (x < TrackHeaderWidth || x > width)
            {
                continue;
            }

            bool isMajor = Math.Abs((t / majorStep) - Math.Round(t / majorStep)) < 0.01;
            double tickTop = isMajor ? RulerHeight - 11.0 : RulerHeight - 5.0;
            dc.DrawLine(_rulerTickPen, new Point(x, tickTop), new Point(x, RulerHeight));

            if (isMajor)
            {
                string label = FormatRulerTimestamp(t, majorStep < 1.0);
                var ft = new FormattedText(
                    label,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    MonoTypeface,
                    10.5,
                    _textMutedBrush,
                    dpi);
                if (x + ft.Width + 4 < width)
                {
                    dc.DrawText(ft, new Point(x + 3.0, 3.0));
                }
            }
        }
    }

    private void DrawTrackHeader(DrawingContext dc, TrackLayout layout, double dpi)
    {
        EditorTrack track = layout.Track;
        var rect = new Rect(0, layout.Top, TrackHeaderWidth, layout.Height);
        dc.DrawRectangle(_headerBgBrush, null, rect);

        Brush stripeBrush = track.Kind switch
        {
            EditorTrackKind.Video => _videoClipBrush,
            EditorTrackKind.Audio => _audioClipBrush,
            _ => _textClipBrush
        };
        dc.DrawRectangle(stripeBrush, null, new Rect(0, layout.Top, 5.0, layout.Height));

        var nameText = new FormattedText(
            track.Name,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            BoldUiTypeface,
            11.5,
            track.IsMuted ? _textMutedBrush : _textPrimaryBrush,
            dpi)
        {
            MaxTextWidth = TrackHeaderWidth - 18.0,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };
        dc.DrawText(nameText, new Point(10.0, layout.Top + 4.0));

        double btnSize = 18.0;
        double btnY = layout.Top + Math.Max(20.0, layout.Height - btnSize - 4.0);
        double x = 10.0;

        DrawHeaderMiniButton(dc, track.Id, HeaderButtonKind.Mute, "M", new Rect(x, btnY, btnSize, btnSize), track.IsMuted, _muteActiveBrush, dpi);
        x += btnSize + 4.0;
        DrawHeaderMiniButton(dc, track.Id, HeaderButtonKind.Solo, "S", new Rect(x, btnY, btnSize, btnSize), track.IsSolo, _soloActiveBrush, dpi);
        x += btnSize + 4.0;
        DrawHeaderMiniButton(dc, track.Id, HeaderButtonKind.Lock, "L", new Rect(x, btnY, btnSize, btnSize), track.IsLocked, _lockActiveBrush, dpi);

        double removeX = TrackHeaderWidth - btnSize - 8.0;
        DrawHeaderMiniButton(dc, track.Id, HeaderButtonKind.Remove, "×", new Rect(removeX, btnY, btnSize, btnSize), false, _muteActiveBrush, dpi);
    }

    private void DrawHeaderMiniButton(
        DrawingContext dc,
        string trackId,
        HeaderButtonKind kind,
        string glyph,
        Rect bounds,
        bool isActive,
        Brush activeBrush,
        double dpi)
    {
        _headerButtons.Add(new HeaderButtonRect(trackId, kind, bounds));
        dc.DrawRoundedRectangle(isActive ? activeBrush : _buttonIdleBrush, _borderPen, bounds, 3.0, 3.0);

        var ft = new FormattedText(
            glyph,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            BoldUiTypeface,
            10.0,
            isActive ? Brushes.White : _textMutedBrush,
            dpi);
        dc.DrawText(ft, new Point(bounds.X + (bounds.Width - ft.Width) / 2.0, bounds.Y + (bounds.Height - ft.Height) / 2.0));
    }

    private void DrawClips(
        DrawingContext dc,
        EditorTimelineDocument doc,
        double offsetSec,
        double pps,
        double width,
        double dpi)
    {
        IReadOnlySet<string>? offlineIds = OfflineClipIds;

        foreach (EditorClip clip in doc.Clips)
        {
            bool isDraggedMoveOrTrim = _dragClip is not null &&
                                       string.Equals(_dragClip.Id, clip.Id, StringComparison.OrdinalIgnoreCase) &&
                                       _dragMode is DragMode.MoveClip or DragMode.TrimLeft or DragMode.TrimRight;

            string effectiveTrackId = isDraggedMoveOrTrim && !string.IsNullOrWhiteSpace(_dragPreviewTrackId)
                ? _dragPreviewTrackId
                : clip.TrackId;

            TrackLayout? trackLayout = FindTrackLayoutById(effectiveTrackId);
            if (trackLayout is null)
            {
                continue;
            }

            double startSec = isDraggedMoveOrTrim ? _dragPreviewStartSeconds : clip.TimelineStartSeconds;
            double endSec = isDraggedMoveOrTrim ? _dragPreviewEndSeconds : clip.TimelineEndSeconds;
            double x1 = TimeToX(startSec, offsetSec, pps);
            double x2 = TimeToX(endSec, offsetSec, pps);
            double clipWidth = Math.Max(6.0, x2 - x1);

            if (x2 < TrackHeaderWidth - 10.0 || x1 > width + 10.0)
            {
                continue;
            }

            var bounds = new Rect(
                x1,
                trackLayout.Value.Top + ClipVerticalInset,
                clipWidth,
                Math.Max(14.0, trackLayout.Value.Height - (ClipVerticalInset * 2.0)));

            bool isOffline = offlineIds is not null && offlineIds.Contains(clip.Id);
            _clipLayouts.Add(new ClipLayout(clip, bounds, isOffline));

            Brush fillBrush = clip.Kind switch
            {
                EditorClipKind.Video => _videoClipBrush,
                EditorClipKind.StillImage => _stillClipBrush,
                EditorClipKind.Audio => _audioClipBrush,
                _ => _textClipBrush
            };

            bool isSelected = !string.IsNullOrWhiteSpace(SelectedClipId) &&
                              string.Equals(SelectedClipId, clip.Id, StringComparison.OrdinalIgnoreCase);

            Pen borderPen = isSelected
                ? _selectedClipPen
                : (isOffline ? _offlineClipPen : _clipBorderPen);

            dc.DrawRoundedRectangle(fillBrush, borderPen, bounds, 4.0, 4.0);

            if (clip.IsMuted || trackLayout.Value.Track.IsMuted)
            {
                dc.DrawRoundedRectangle(_mutedClipOverlayBrush, null, bounds, 4.0, 4.0);
            }

            // Draw per-clip Stage 3C fade curves (Audio) or standalone transition wedges (Video/Still/Text).
            DrawClipFadeAndTransitionWedges(dc, clip, bounds, pps, isSelected, dpi);

            // Lower left & right trim grip bars (kept below top-corner fade zones for clear visual separation).
            if (bounds.Width >= 22.0)
            {
                double gripTop = bounds.Y + Math.Min(CornerFadeHandleHeight, bounds.Height * 0.35);
                double gripHeight = Math.Max(4.0, bounds.Bottom - gripTop - 5.0);
                dc.DrawRectangle(_handleGripBrush, null, new Rect(bounds.X + 2.0, gripTop, 2.0, gripHeight));
                dc.DrawRectangle(_handleGripBrush, null, new Rect(bounds.Right - 4.0, gripTop, 2.0, gripHeight));
            }

            // Subtle VEGAS-style top-left / top-right draggable corner fade/transition grips on selected or wide clips.
            if (bounds.Width >= 26.0 && !trackLayout.Value.Track.IsLocked && isSelected)
            {
                DrawCornerFadeGripTriangle(dc, bounds.TopLeft, isLeft: true);
                DrawCornerFadeGripTriangle(dc, bounds.TopRight, isLeft: false);
            }

            if (bounds.Width >= 28.0)
            {
                string prefix = isOffline ? "[OFFLINE] " : (clip.IsMuted ? "[M] " : string.Empty);
                string speedTag = Math.Abs(clip.Speed - 1.0) > 0.01 ? $" ({clip.Speed:0.##}x)" : string.Empty;
                string labelText = clip.Kind == EditorClipKind.Text
                    ? $"T: {clip.EffectiveTextOverlay.Text}"
                    : $"{prefix}{clip.DisplayName}{speedTag}";

                var titleFt = new FormattedText(
                    labelText,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    BoldUiTypeface,
                    11.0,
                    _textPrimaryBrush,
                    dpi)
                {
                    MaxTextWidth = Math.Max(8.0, bounds.Width - 16.0),
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };
                dc.DrawText(titleFt, new Point(bounds.X + 8.0, bounds.Y + 3.0));

                if (bounds.Height >= 34.0 && bounds.Width >= 56.0)
                {
                    double dur = Math.Max(0.0, endSec - startSec);
                    string meta = clip.Kind == EditorClipKind.Audio && (clip.FadeInSeconds > 0.01 || clip.FadeOutSeconds > 0.01)
                        ? $"{dur:0.##}s | F:{clip.FadeInSeconds:0.#}/{clip.FadeOutSeconds:0.#}s"
                        : $"{dur:0.##}s";
                    var metaFt = new FormattedText(
                        meta,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        MonoTypeface,
                        9.5,
                        _textMutedBrush,
                        dpi)
                    {
                        MaxTextWidth = Math.Max(8.0, bounds.Width - 14.0),
                        MaxLineCount = 1,
                        Trimming = TextTrimming.CharacterEllipsis
                    };
                    dc.DrawText(metaFt, new Point(bounds.X + 8.0, bounds.Bottom - metaFt.Height - 3.0));
                }
            }
        }
    }

    private void DrawClipFadeAndTransitionWedges(
        DrawingContext dc,
        EditorClip clip,
        Rect bounds,
        double pps,
        bool isSelected,
        double dpi)
    {
        bool isFadeDragTarget = _dragClip is not null &&
                                string.Equals(_dragClip.Id, clip.Id, StringComparison.OrdinalIgnoreCase) &&
                                _dragMode is DragMode.FadeLeft or DragMode.FadeRight;

        if (clip.Kind == EditorClipKind.Audio)
        {
            double fadeInSec = isFadeDragTarget && _dragMode == DragMode.FadeLeft ? _dragPreviewFadeSeconds : clip.FadeInSeconds;
            double fadeOutSec = isFadeDragTarget && _dragMode == DragMode.FadeRight ? _dragPreviewFadeSeconds : clip.FadeOutSeconds;

            if (fadeInSec > 0.01)
            {
                double fadePx = Math.Min(bounds.Width * 0.5, fadeInSec * pps);
                DrawAudioFadeCurveShape(dc, bounds, fadePx, clip.FadeCurve, isFadeOut: false);
                if (isSelected && fadePx >= 4.0)
                {
                    dc.DrawEllipse(_cornerHandleBrush, null, new Point(bounds.X + fadePx, bounds.Y + 2.5), 3.2, 3.2);
                }
            }

            if (fadeOutSec > 0.01)
            {
                double fadePx = Math.Min(bounds.Width * 0.5, fadeOutSec * pps);
                DrawAudioFadeCurveShape(dc, bounds, fadePx, clip.FadeCurve, isFadeOut: true);
                if (isSelected && fadePx >= 4.0)
                {
                    dc.DrawEllipse(_cornerHandleBrush, null, new Point(bounds.Right - fadePx, bounds.Y + 2.5), 3.2, 3.2);
                }
            }

            return;
        }

        // Video, StillImage, and Text transition wedges along left/right edges.
        EditorClipTransition inTrans = clip.EffectiveTransitionIn;
        EditorClipTransition outTrans = clip.EffectiveTransitionOut;

        double inDur = isFadeDragTarget && _dragMode == DragMode.FadeLeft
            ? _dragPreviewFadeSeconds
            : (inTrans.Kind != EditorTransitionKind.None ? inTrans.DurationSeconds : 0.0);
        double outDur = isFadeDragTarget && _dragMode == DragMode.FadeRight
            ? _dragPreviewFadeSeconds
            : (outTrans.Kind != EditorTransitionKind.None ? outTrans.DurationSeconds : 0.0);

        if (inDur > 0.01)
        {
            double wedgePx = Math.Min(bounds.Width * 0.5, inDur * pps);
            DrawAudioFadeCurveShape(dc, bounds, wedgePx, EditorFadeCurve.Linear, isFadeOut: false);
            EditorTransitionKind kind = inTrans.Kind != EditorTransitionKind.None ? inTrans.Kind : EditorTransitionKind.Crossfade;
            if (wedgePx >= 18.0)
            {
                DrawSmallBadge(dc, EditorTransitionResolver.GetShortBadgeLabel(kind), bounds.X + 4.0, bounds.Bottom - 16.0, dpi);
            }

            if (isSelected && wedgePx >= 4.0)
            {
                dc.DrawEllipse(_cornerHandleBrush, null, new Point(bounds.X + wedgePx, bounds.Y + 2.5), 3.2, 3.2);
            }
        }

        if (outDur > 0.01)
        {
            double wedgePx = Math.Min(bounds.Width * 0.5, outDur * pps);
            DrawAudioFadeCurveShape(dc, bounds, wedgePx, EditorFadeCurve.Linear, isFadeOut: true);
            EditorTransitionKind kind = outTrans.Kind != EditorTransitionKind.None ? outTrans.Kind : EditorTransitionKind.Crossfade;
            if (wedgePx >= 18.0)
            {
                DrawSmallBadge(dc, EditorTransitionResolver.GetShortBadgeLabel(kind), bounds.Right - 28.0, bounds.Bottom - 16.0, dpi);
            }

            if (isSelected && wedgePx >= 4.0)
            {
                dc.DrawEllipse(_cornerHandleBrush, null, new Point(bounds.Right - wedgePx, bounds.Y + 2.5), 3.2, 3.2);
            }
        }
    }

    private void DrawAudioFadeCurveShape(
        DrawingContext dc,
        Rect bounds,
        double fadePx,
        EditorFadeCurve curve,
        bool isFadeOut)
    {
        if (fadePx <= 1.5 || bounds.Height <= 6.0)
        {
            return;
        }

        const int segments = 10;
        var fillGeo = new StreamGeometry();
        var strokeGeo = new StreamGeometry();

        using (StreamGeometryContext fillCtx = fillGeo.Open())
        using (StreamGeometryContext strokeCtx = strokeGeo.Open())
        {
            double startX = isFadeOut ? bounds.Right - fadePx : bounds.X;
            Point cornerAnchor = isFadeOut ? new Point(bounds.Right, bounds.Y) : new Point(bounds.X, bounds.Y);

            Point firstCurvePt = ComputeCurvePoint(bounds, startX, fadePx, 0.0, curve, isFadeOut);
            fillCtx.BeginFigure(cornerAnchor, isFilled: true, isClosed: true);
            fillCtx.LineTo(firstCurvePt, isStroked: false, isSmoothJoin: false);
            strokeCtx.BeginFigure(firstCurvePt, isFilled: false, isClosed: false);

            for (int i = 1; i <= segments; i++)
            {
                double t = i / (double)segments;
                Point pt = ComputeCurvePoint(bounds, startX, fadePx, t, curve, isFadeOut);
                fillCtx.LineTo(pt, isStroked: false, isSmoothJoin: true);
                strokeCtx.LineTo(pt, isStroked: true, isSmoothJoin: true);
            }
        }

        fillGeo.Freeze();
        strokeGeo.Freeze();
        dc.DrawGeometry(_fadeShadeBrush, null, fillGeo);
        dc.DrawGeometry(null, _fadeCurvePen, strokeGeo);
    }

    private static Point ComputeCurvePoint(
        Rect bounds,
        double startX,
        double fadePx,
        double t,
        EditorFadeCurve curve,
        bool isFadeOut)
    {
        double x = startX + (t * fadePx);
        double gain = EditorAudioEnvelopeCalculator.EvaluateFadeMultiplier(t, curve, isFadeOut);
        double y = bounds.Bottom - (gain * bounds.Height);
        return new Point(x, y);
    }

    private void DrawTrackTransitionAndOverlapOverlays(
        DrawingContext dc,
        EditorTimelineDocument doc,
        double offsetSec,
        double pps,
        double width,
        double dpi)
    {
        foreach (TrackLayout layout in _trackLayouts)
        {
            double laneTop = layout.Top + ClipVerticalInset;
            double laneHeight = Math.Max(14.0, layout.Height - (ClipVerticalInset * 2.0));

            if (layout.Track.Kind == EditorTrackKind.Audio)
            {
                List<EditorClip> audioClips = doc.Clips
                    .Where(c => c.Kind == EditorClipKind.Audio &&
                                string.Equals(c.TrackId, layout.Track.Id, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                IReadOnlyList<ResolvedAudioOverlapZone> overlaps = EditorAudioEnvelopeCalculator.ResolveAudioOverlapsOnTrack(audioClips);
                foreach (ResolvedAudioOverlapZone zone in overlaps)
                {
                    double x1 = TimeToX(zone.OverlapStartSeconds, offsetSec, pps);
                    double x2 = TimeToX(zone.OverlapEndSeconds, offsetSec, pps);
                    if (x2 < TrackHeaderWidth || x1 > width || x2 - x1 < 2.0)
                    {
                        continue;
                    }

                    var rect = new Rect(x1, laneTop, x2 - x1, laneHeight);
                    dc.DrawRectangle(_audioOverlapBrush, _transitionRibbonBorderPen, rect);
                    DrawCrossfadeX(dc, rect);
                    if (rect.Width >= 24.0)
                    {
                        DrawSmallBadge(dc, "XF", rect.X + ((rect.Width - 20.0) * 0.5), rect.Y + 3.0, dpi);
                    }
                }

                continue;
            }

            // Video and Text tracks: draw beat-centered cut transition ribbons and VEGAS-style overlap X zones.
            List<EditorClip> visualOrTextClips = doc.Clips
                .Where(c => string.Equals(c.TrackId, layout.Track.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();

            IReadOnlyList<ResolvedPairTransition> pairs = EditorTransitionResolver.ResolvePairTransitionsOnTrack(visualOrTextClips);
            foreach (ResolvedPairTransition pair in pairs)
            {
                double x1 = TimeToX(pair.WindowStartSeconds, offsetSec, pps);
                double x2 = TimeToX(pair.WindowEndSeconds, offsetSec, pps);
                if (x2 < TrackHeaderWidth || x1 > width || x2 - x1 < 2.0)
                {
                    continue;
                }

                var rect = new Rect(x1, laneTop, x2 - x1, laneHeight);
                dc.DrawRectangle(_transitionRibbonBrush, _transitionRibbonBorderPen, rect);

                if (pair.IsPhysicalOverlap)
                {
                    DrawCrossfadeX(dc, rect);
                }
                else
                {
                    double cutX = TimeToX(pair.CutAnchorSeconds, offsetSec, pps);
                    dc.DrawLine(_crossfadeLinePen, new Point(cutX, rect.Top), new Point(cutX, rect.Bottom));
                }

                string badge = EditorTransitionResolver.GetShortBadgeLabel(pair.Kind);
                if (!string.IsNullOrEmpty(badge) && rect.Width >= 20.0)
                {
                    string text = rect.Width >= 56.0 ? $"{badge} {pair.DurationSeconds:0.##}s" : badge;
                    DrawSmallBadge(dc, text, rect.X + 3.0, rect.Y + ((rect.Height - 14.0) * 0.5), dpi);
                }
            }
        }
    }

    private void DrawActiveCornerFadeDragPill(
        DrawingContext dc,
        double offsetSec,
        double pps,
        double width,
        double dpi)
    {
        if (_dragClip is null || !_hasExceededDragThreshold || _dragMode is not (DragMode.FadeLeft or DragMode.FadeRight))
        {
            return;
        }

        TrackLayout? trackLayout = FindTrackLayoutById(_dragClip.TrackId);
        if (trackLayout is null)
        {
            return;
        }

        double edgeSec = _dragMode == DragMode.FadeLeft
            ? _dragClip.TimelineStartSeconds + _dragPreviewFadeSeconds
            : _dragClip.TimelineEndSeconds - _dragPreviewFadeSeconds;
        double x = Math.Clamp(TimeToX(edgeSec, offsetSec, pps), TrackHeaderWidth + 4.0, width - 92.0);
        double y = Math.Max(RulerHeight + 2.0, trackLayout.Value.Top - 16.0);

        string prefix = _dragClip.Kind == EditorClipKind.Audio
            ? (_dragMode == DragMode.FadeLeft ? "Fade In" : "Fade Out")
            : (_dragMode == DragMode.FadeLeft ? "Trans In" : "Trans Out");
        string label = _dragPreviewFadeSeconds <= 0.02
            ? $"{prefix}: None"
            : $"{prefix}: {_dragPreviewFadeSeconds:0.##}s";

        DrawSmallBadge(dc, label, x, y, dpi);
    }

    private void DrawCrossfadeX(DrawingContext dc, Rect rect)
    {
        dc.DrawLine(_crossfadeLinePen, new Point(rect.Left, rect.Bottom), new Point(rect.Right, rect.Top));
        dc.DrawLine(_crossfadeLinePen, new Point(rect.Left, rect.Top), new Point(rect.Right, rect.Bottom));
    }

    private void DrawCornerFadeGripTriangle(DrawingContext dc, Point corner, bool isLeft)
    {
        const double size = 7.5;
        var geo = new StreamGeometry();
        using (StreamGeometryContext ctx = geo.Open())
        {
            ctx.BeginFigure(corner, isFilled: true, isClosed: true);
            ctx.LineTo(new Point(isLeft ? corner.X + size : corner.X - size, corner.Y), false, false);
            ctx.LineTo(new Point(corner.X, corner.Y + size), false, false);
        }

        geo.Freeze();
        dc.DrawGeometry(_cornerHandleBrush, null, geo);
    }

    private void DrawSmallBadge(DrawingContext dc, string text, double x, double y, double dpi)
    {
        var ft = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            MonoTypeface,
            9.2,
            _textPrimaryBrush,
            dpi);
        var pill = new Rect(x, y, ft.Width + 6.0, ft.Height + 2.0);
        dc.DrawRoundedRectangle(_transitionBadgeBgBrush, _borderPen, pill, 3.0, 3.0);
        dc.DrawText(ft, new Point(pill.X + 3.0, pill.Y + 1.0));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        Point pt = e.GetPosition(this);

        // 1. Check track header mini buttons first.
        foreach (HeaderButtonRect btn in _headerButtons)
        {
            if (btn.Bounds.Contains(pt))
            {
                switch (btn.Kind)
                {
                    case HeaderButtonKind.Mute:
                        TrackMuteToggled?.Invoke(this, btn.TrackId);
                        break;
                    case HeaderButtonKind.Solo:
                        TrackSoloToggled?.Invoke(this, btn.TrackId);
                        break;
                    case HeaderButtonKind.Lock:
                        TrackLockToggled?.Invoke(this, btn.TrackId);
                        break;
                    case HeaderButtonKind.Remove:
                        TrackRemoveRequested?.Invoke(this, btn.TrackId);
                        break;
                }

                e.Handled = true;
                return;
            }
        }

        if (pt.X < TrackHeaderWidth)
        {
            return;
        }

        double pps = Math.Clamp(ZoomPixelsPerSecond, EditorTimelineValidator.MinZoomPixelsPerSecond, EditorTimelineValidator.MaxZoomPixelsPerSecond);
        double offsetSec = Math.Max(0.0, HorizontalOffsetSeconds);

        // 2. Clicking the top ruler scrubs the playhead.
        if (pt.Y <= RulerHeight)
        {
            _dragMode = DragMode.ScrubPlayhead;
            CaptureMouse();
            EmitPlayheadScrub(XToTime(pt.X, offsetSec, pps));
            e.Handled = true;
            return;
        }

        // 3. Hit-test clips (top-most drawn last -> iterate backwards).
        ClipLayout? hit = HitTestClip(pt);
        if (hit is not null)
        {
            EditorClip clip = hit.Value.Clip;
            SelectedClipId = clip.Id;
            ClipSelected?.Invoke(this, clip.Id);

            TrackLayout? trackLayout = FindTrackLayoutById(clip.TrackId);
            if (trackLayout is { Track.IsLocked: true })
            {
                e.Handled = true;
                return;
            }

            _dragClip = clip;
            _dragStartPoint = pt;
            _hasExceededDragThreshold = false;
            _dragPreviewTrackId = clip.TrackId;
            _dragPreviewStartSeconds = clip.TimelineStartSeconds;
            _dragPreviewEndSeconds = clip.TimelineEndSeconds;

            DragMode cornerHit = HitTestCornerFadeHandle(hit.Value, pt, pps);
            if (cornerHit != DragMode.None)
            {
                _dragMode = cornerHit;
                _dragPreviewFadeSeconds = GetCurrentClipEdgeFadeSeconds(clip, isLeft: cornerHit == DragMode.FadeLeft);
            }
            else if (pt.X <= hit.Value.Bounds.X + TrimHandleHitWidth && hit.Value.Bounds.Width >= 16.0)
            {
                _dragMode = DragMode.TrimLeft;
            }
            else if (pt.X >= hit.Value.Bounds.Right - TrimHandleHitWidth && hit.Value.Bounds.Width >= 16.0)
            {
                _dragMode = DragMode.TrimRight;
            }
            else
            {
                _dragMode = DragMode.MoveClip;
                double clickTime = XToTime(pt.X, offsetSec, pps);
                _dragPointerOffsetSeconds = Math.Max(0.0, clickTime - clip.TimelineStartSeconds);
            }

            CaptureMouse();
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        // 4. Clicking empty timeline lane scrubs playhead & clears clip selection.
        SelectedClipId = null;
        ClipSelected?.Invoke(this, null);
        _dragMode = DragMode.ScrubPlayhead;
        CaptureMouse();
        EmitPlayheadScrub(XToTime(pt.X, offsetSec, pps));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point pt = e.GetPosition(this);
        double pps = Math.Clamp(ZoomPixelsPerSecond, EditorTimelineValidator.MinZoomPixelsPerSecond, EditorTimelineValidator.MaxZoomPixelsPerSecond);
        double offsetSec = Math.Max(0.0, HorizontalOffsetSeconds);

        if (_dragMode == DragMode.None)
        {
            UpdateHoverCursor(pt, pps);
            return;
        }

        if (_dragMode == DragMode.ScrubPlayhead)
        {
            EmitPlayheadScrub(XToTime(Math.Max(TrackHeaderWidth, pt.X), offsetSec, pps));
            return;
        }

        if (_dragClip is null)
        {
            return;
        }

        if (!_hasExceededDragThreshold)
        {
            if (Math.Abs(pt.X - _dragStartPoint.X) < 2.0 && Math.Abs(pt.Y - _dragStartPoint.Y) < 2.0)
            {
                return;
            }

            _hasExceededDragThreshold = true;
        }

        double pointerSec = XToTime(Math.Max(TrackHeaderWidth, pt.X), offsetSec, pps);

        if (_dragMode == DragMode.MoveClip)
        {
            double nextStart = Math.Max(0.0, pointerSec - _dragPointerOffsetSeconds);
            _dragPreviewStartSeconds = nextStart;
            _dragPreviewEndSeconds = nextStart + _dragClip.DurationSeconds;

            TrackLayout? hoveredTrack = FindTrackLayoutAtY(pt.Y);
            if (hoveredTrack is not null &&
                !hoveredTrack.Value.Track.IsLocked &&
                EditorTimelineValidator.IsClipCompatibleWithTrack(_dragClip.Kind, hoveredTrack.Value.Track.Kind))
            {
                _dragPreviewTrackId = hoveredTrack.Value.Track.Id;
            }

            InvalidateVisual();
        }
        else if (_dragMode == DragMode.TrimLeft)
        {
            double maxStart = _dragClip.TimelineEndSeconds - EditorTimelineValidator.MinClipDurationSeconds;
            _dragPreviewStartSeconds = Math.Clamp(pointerSec, 0.0, Math.Max(0.0, maxStart));
            _dragPreviewEndSeconds = _dragClip.TimelineEndSeconds;
            InvalidateVisual();
        }
        else if (_dragMode == DragMode.TrimRight)
        {
            double minEnd = _dragClip.TimelineStartSeconds + EditorTimelineValidator.MinClipDurationSeconds;
            _dragPreviewStartSeconds = _dragClip.TimelineStartSeconds;
            _dragPreviewEndSeconds = Math.Max(minEnd, pointerSec);
            InvalidateVisual();
        }
        else if (_dragMode is DragMode.FadeLeft or DragMode.FadeRight)
        {
            bool isLeft = _dragMode == DragMode.FadeLeft;
            double maxAllowed = _dragClip.Kind == EditorClipKind.Audio
                ? Math.Max(0.0, _dragClip.DurationSeconds * 0.5)
                : Math.Min(VideoEditorSettings.MaxTransitionDurationSeconds, _dragClip.DurationSeconds);

            double rawDur = isLeft
                ? pointerSec - _dragClip.TimelineStartSeconds
                : _dragClip.TimelineEndSeconds - pointerSec;
            double clampedDur = Math.Clamp(Math.Round(rawDur, 2), 0.0, maxAllowed);
            if (clampedDur <= 0.02)
            {
                clampedDur = 0.0;
            }

            if (Math.Abs(clampedDur - _dragPreviewFadeSeconds) >= 0.01)
            {
                _dragPreviewFadeSeconds = clampedDur;
                ClipFadeChanged?.Invoke(this, new TimelineClipFadeChangedEventArgs(_dragClip.Id, isLeft, clampedDur, isLivePreview: true));
            }

            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragMode == DragMode.None)
        {
            return;
        }

        DragMode completedMode = _dragMode;
        EditorClip? clip = _dragClip;
        bool didActuallyDrag = _hasExceededDragThreshold;
        string? targetTrackId = _dragPreviewTrackId;
        double startSec = _dragPreviewStartSeconds;
        double endSec = _dragPreviewEndSeconds;
        double fadeSec = _dragPreviewFadeSeconds;

        _dragMode = DragMode.None;
        _dragClip = null;
        _dragPreviewTrackId = null;
        _hasExceededDragThreshold = false;
        ReleaseMouseCapture();

        if (clip is not null && didActuallyDrag)
        {
            if (completedMode == DragMode.MoveClip && !string.IsNullOrWhiteSpace(targetTrackId))
            {
                ClipMoved?.Invoke(this, new TimelineClipMovedEventArgs(clip.Id, targetTrackId, startSec));
            }
            else if (completedMode == DragMode.TrimLeft)
            {
                ClipTrimmed?.Invoke(this, new TimelineClipTrimmedEventArgs(clip.Id, startSec, isLeftEdge: true));
            }
            else if (completedMode == DragMode.TrimRight)
            {
                ClipTrimmed?.Invoke(this, new TimelineClipTrimmedEventArgs(clip.Id, endSec, isLeftEdge: false));
            }
            else if (completedMode is DragMode.FadeLeft or DragMode.FadeRight)
            {
                ClipFadeChanged?.Invoke(
                    this,
                    new TimelineClipFadeChangedEventArgs(clip.Id, completedMode == DragMode.FadeLeft, fadeSec, isLivePreview: false));
            }
        }

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            double factor = e.Delta > 0 ? 1.18 : (1.0 / 1.18);
            double nextZoom = Math.Clamp(
                ZoomPixelsPerSecond * factor,
                EditorTimelineValidator.MinZoomPixelsPerSecond,
                EditorTimelineValidator.MaxZoomPixelsPerSecond);
            ZoomChanged?.Invoke(this, Math.Round(nextZoom, 1));
            e.Handled = true;
            return;
        }

        double pps = Math.Clamp(ZoomPixelsPerSecond, EditorTimelineValidator.MinZoomPixelsPerSecond, EditorTimelineValidator.MaxZoomPixelsPerSecond);
        double deltaSec = -(e.Delta / 120.0) * (110.0 / pps);
        double nextOffset = Math.Max(0.0, Math.Round(HorizontalOffsetSeconds + deltaSec, 2));
        HorizontalOffsetChanged?.Invoke(this, nextOffset);
        e.Handled = true;
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        if (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent("RollkomatMediaBinFilePath"))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    protected override void OnDrop(DragEventArgs e)
    {
        base.OnDrop(e);
        Point pt = e.GetPosition(this);
        double pps = Math.Clamp(ZoomPixelsPerSecond, EditorTimelineValidator.MinZoomPixelsPerSecond, EditorTimelineValidator.MaxZoomPixelsPerSecond);
        double offsetSec = Math.Max(0.0, HorizontalOffsetSeconds);
        double targetTime = Math.Max(0.0, Math.Round(XToTime(Math.Max(TrackHeaderWidth, pt.X), offsetSec, pps), 3));
        string? trackId = FindTrackLayoutAtY(pt.Y)?.Track.Id;

        if (e.Data.GetDataPresent("RollkomatMediaBinFilePath") &&
            e.Data.GetData("RollkomatMediaBinFilePath") is string binFilePath &&
            !string.IsNullOrWhiteSpace(binFilePath))
        {
            ExternalFilesDropped?.Invoke(this, new TimelineExternalDropEventArgs([binFilePath], trackId, targetTime));
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] droppedPaths &&
            droppedPaths.Length > 0)
        {
            ExternalFilesDropped?.Invoke(this, new TimelineExternalDropEventArgs(droppedPaths, trackId, targetTime));
            e.Handled = true;
        }
    }

    private DragMode HitTestCornerFadeHandle(ClipLayout clipLayout, Point pt, double pps)
    {
        Rect bounds = clipLayout.Bounds;
        if (bounds.Width < 26.0 || pt.Y > bounds.Y + CornerFadeHandleHeight)
        {
            return DragMode.None;
        }

        EditorClip clip = clipLayout.Clip;
        double leftDur = GetCurrentClipEdgeFadeSeconds(clip, isLeft: true);
        double rightDur = GetCurrentClipEdgeFadeSeconds(clip, isLeft: false);
        double leftApexX = bounds.X + Math.Min(bounds.Width * 0.5, leftDur * pps);
        double rightApexX = bounds.Right - Math.Min(bounds.Width * 0.5, rightDur * pps);

        // Allow grabbing either the top-left corner or the active left fade/transition apex dot.
        if (pt.X <= bounds.X + CornerFadeHandleWidth ||
            (leftDur > 0.01 && Math.Abs(pt.X - leftApexX) <= 7.0))
        {
            return DragMode.FadeLeft;
        }

        // Allow grabbing either the top-right corner or the active right fade/transition apex dot.
        if (pt.X >= bounds.Right - CornerFadeHandleWidth ||
            (rightDur > 0.01 && Math.Abs(pt.X - rightApexX) <= 7.0))
        {
            return DragMode.FadeRight;
        }

        return DragMode.None;
    }

    private static double GetCurrentClipEdgeFadeSeconds(EditorClip clip, bool isLeft)
    {
        if (clip.Kind == EditorClipKind.Audio)
        {
            return isLeft ? clip.FadeInSeconds : clip.FadeOutSeconds;
        }

        EditorClipTransition trans = isLeft ? clip.EffectiveTransitionIn : clip.EffectiveTransitionOut;
        return trans.Kind != EditorTransitionKind.None ? trans.DurationSeconds : 0.0;
    }

    private void UpdateHoverCursor(Point pt, double pps)
    {
        if (pt.X < TrackHeaderWidth)
        {
            Cursor = _headerButtons.Any(b => b.Bounds.Contains(pt)) ? Cursors.Hand : Cursors.Arrow;
            return;
        }

        if (pt.Y <= RulerHeight)
        {
            Cursor = Cursors.Hand;
            return;
        }

        ClipLayout? hit = HitTestClip(pt);
        if (hit is not null)
        {
            TrackLayout? track = FindTrackLayoutById(hit.Value.Clip.TrackId);
            if (track is { Track.IsLocked: true })
            {
                Cursor = Cursors.No;
                return;
            }

            if (HitTestCornerFadeHandle(hit.Value, pt, pps) != DragMode.None)
            {
                Cursor = Cursors.Hand;
                return;
            }

            if (hit.Value.Bounds.Width >= 16.0 &&
                (pt.X <= hit.Value.Bounds.X + TrimHandleHitWidth || pt.X >= hit.Value.Bounds.Right - TrimHandleHitWidth))
            {
                Cursor = Cursors.SizeWE;
                return;
            }

            Cursor = Cursors.SizeAll;
            return;
        }

        Cursor = Cursors.Arrow;
    }

    private ClipLayout? HitTestClip(Point pt)
    {
        for (int i = _clipLayouts.Count - 1; i >= 0; i--)
        {
            if (_clipLayouts[i].Bounds.Contains(pt))
            {
                return _clipLayouts[i];
            }
        }

        return null;
    }

    private TrackLayout? FindTrackLayoutById(string trackId)
    {
        foreach (TrackLayout layout in _trackLayouts)
        {
            if (string.Equals(layout.Track.Id, trackId, StringComparison.OrdinalIgnoreCase))
            {
                return layout;
            }
        }

        return null;
    }

    private TrackLayout? FindTrackLayoutAtY(double y)
    {
        foreach (TrackLayout layout in _trackLayouts)
        {
            if (y >= layout.Top && y <= layout.Top + layout.Height + TrackSpacing)
            {
                return layout;
            }
        }

        return null;
    }

    private void EmitPlayheadScrub(double seconds)
    {
        double clamped = Math.Max(0.0, Math.Round(seconds, 3));
        PlayheadSeconds = clamped;
        PlayheadScrubbed?.Invoke(this, clamped);
    }

    private static double TimeToX(double seconds, double offsetSec, double pps) =>
        TrackHeaderWidth + ((seconds - offsetSec) * pps);

    private static double XToTime(double x, double offsetSec, double pps) =>
        Math.Max(0.0, offsetSec + ((x - TrackHeaderWidth) / pps));

    private static double ChooseRulerStepSeconds(double pps)
    {
        double[] steps = [0.25, 0.5, 1.0, 2.0, 5.0, 10.0, 15.0, 30.0, 60.0];
        foreach (double step in steps)
        {
            if (step * pps >= 72.0)
            {
                return step;
            }
        }

        return 60.0;
    }

    private static string FormatRulerTimestamp(double seconds, bool showTenths)
    {
        TimeSpan ts = TimeSpan.FromSeconds(Math.Max(0.0, seconds));
        return showTenths
            ? $"{(int)ts.TotalMinutes:00}:{ts.Seconds:00}.{ts.Milliseconds / 100}"
            : $"{(int)ts.TotalMinutes:00}:{ts.Seconds:00}";
    }

    private static Color BlendColor(Color fg, Color bg, double alpha)
    {
        byte r = (byte)Math.Clamp((fg.R * alpha) + (bg.R * (1.0 - alpha)), 0, 255);
        byte g = (byte)Math.Clamp((fg.G * alpha) + (bg.G * (1.0 - alpha)), 0, 255);
        byte b = (byte)Math.Clamp((fg.B * alpha) + (bg.B * (1.0 - alpha)), 0, 255);
        return Color.FromRgb(r, g, b);
    }

    private static SolidColorBrush CreateBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen CreatePen(Color color, double thickness)
    {
        var pen = new Pen(CreateBrush(color), thickness);
        pen.Freeze();
        return pen;
    }
}
