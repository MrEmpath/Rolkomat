using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Rollkomat.App.Controls;
using Rollkomat.App.Services;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Editor;
using Rollkomat.Core.Editor;
using Rollkomat.Core.Media;
using Rollkomat.Core.Validation;

namespace Rollkomat.App.ViewModels;

/// <summary>
/// Presentation row for one read-only asset staged in the Module 3 Editor Media Bin.
/// </summary>
public sealed class EditorMediaBinItemViewModel : ObservableObject
{
    public EditorMediaBinItemViewModel(EditorMediaBinItem item)
    {
        Item = item ?? throw new ArgumentNullException(nameof(item));
        IsFileAvailable = File.Exists(item.FilePath);
    }

    public EditorMediaBinItem Item { get; }
    public string Id => Item.Id;
    public string FilePath => Item.FilePath;
    public string DisplayName => Item.DisplayName;
    public EditorClipKind Kind => Item.Kind;
    public bool IsFileAvailable { get; }

    public string KindBadge => Item.Kind switch
    {
        EditorClipKind.Video => "VID",
        EditorClipKind.StillImage => "IMG",
        EditorClipKind.Audio => "AUD",
        _ => "TXT"
    };

    public string MetaSummary
    {
        get
        {
            if (!IsFileAvailable)
            {
                return "OFFLINE (file missing)";
            }

            string dur = $"{Item.DurationSeconds:0.##}s";
            if (Item.Kind == EditorClipKind.Video && Item.Width > 0 && Item.Height > 0)
            {
                string fpsText = Item.Fps > 0.1 ? $" @ {Item.Fps:0.##}fps" : string.Empty;
                return $"{dur} | {Item.Width}x{Item.Height}{fpsText}";
            }

            return Item.Kind == EditorClipKind.StillImage
                ? $"Still ({dur})"
                : dur;
        }
    }
}

/// <summary>
/// Active text overlay rendered atop the Stage 3A preview canvas at the current playhead timestamp.
/// </summary>
public sealed class PreviewTextOverlayItem
{
    public PreviewTextOverlayItem(EditorClip clip)
    {
        EditorTextOverlay ov = clip.EffectiveTextOverlay;
        Text = ov.Text;
        FontFamily = new FontFamily(string.IsNullOrWhiteSpace(ov.FontFamily) ? "Segoe UI" : ov.FontFamily);
        // Scale 1080p-referenced font size proportionally for preview monitor readability.
        PreviewFontSize = Math.Clamp(ov.FontSize * 0.42, 12.0, 56.0);
        FontWeight = ov.IsBold ? FontWeights.Bold : FontWeights.Normal;
        Foreground = ParseBrush(ov.TextColorHex, Colors.White);
        Background = ParseBrush(ov.BackgroundColorHex, Color.FromArgb(0x99, 0x00, 0x00, 0x00));
        VerticalAlignment = ov.PositionY < 0.33
            ? VerticalAlignment.Top
            : (ov.PositionY > 0.66 ? VerticalAlignment.Bottom : VerticalAlignment.Center);
        HorizontalAlignment = ov.PositionX < 0.33
            ? HorizontalAlignment.Left
            : (ov.PositionX > 0.66 ? HorizontalAlignment.Right : HorizontalAlignment.Center);
    }

    public string Text { get; }
    public FontFamily FontFamily { get; }
    public double PreviewFontSize { get; }
    public FontWeight FontWeight { get; }
    public Brush Foreground { get; }
    public Brush Background { get; }
    public VerticalAlignment VerticalAlignment { get; }
    public HorizontalAlignment HorizontalAlignment { get; }

    private static Brush ParseBrush(string? hex, Color fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex))
            {
                object? converted = ColorConverter.ConvertFromString(hex.Trim());
                if (converted is Color parsed)
                {
                    var b = new SolidColorBrush(parsed);
                    b.Freeze();
                    return b;
                }
            }
        }
        catch (Exception)
        {
            // Fall back safely on malformed color strings.
        }

        var fb = new SolidColorBrush(fallback);
        fb.Freeze();
        return fb;
    }
}

/// <summary>
/// ViewModel for Module 3: Standalone Multi-Track Video Editor (Stage 3A foundation).
/// Coordinates the multi-track timeline command engine, read-only Media Bin, playhead frame preview,
/// clip/text/adjustment Inspector, and unified .rkmproj v2.0 persistence.
/// </summary>
public sealed class VideoEditorViewModel : ObservableObject, IDisposable
{
    private readonly EditorTimelineCommandEngine _engine;
    private readonly IEditorFramePreviewService _previewService;
    private readonly Func<VideoEditorSettings> _getEditorSettings;
    private readonly Action<EditorPreviewQuality> _onQuickPreviewQualityChanged;
    private readonly Func<Task> _saveUnifiedProjectAsync;
    private readonly Func<Task> _loadUnifiedProjectAsync;
    private readonly IModule2DialogService _dialogService;

    private readonly RelayCommand _addVideoTrackCommand;
    private readonly RelayCommand _addAudioTrackCommand;
    private readonly RelayCommand _addTextTrackCommand;
    private readonly RelayCommand _addTextClipCommand;
    private readonly AsyncRelayCommand _addMediaFilesCommand;
    private readonly RelayCommand _addSelectedBinItemToTimelineCommand;
    private readonly RelayCommand _removeSelectedBinItemCommand;
    private readonly RelayCommand _splitAtPlayheadCommand;
    private readonly RelayCommand _duplicateSelectedClipCommand;
    private readonly RelayCommand _deleteSelectedClipCommand;
    private readonly RelayCommand _undoCommand;
    private readonly RelayCommand _redoCommand;
    private readonly RelayCommand _jumpToStartCommand;
    private readonly RelayCommand _stepBackFrameCommand;
    private readonly RelayCommand _stepForwardFrameCommand;
    private readonly RelayCommand _newTimelineCommand;
    private readonly RelayCommand _applyInspectorChangesCommand;
    private readonly RelayCommand _resetAdjustmentsCommand;
    private readonly AsyncRelayCommand _saveProjectCommand;
    private readonly AsyncRelayCommand _loadProjectCommand;

    private CancellationTokenSource? _previewDebounceCts;
    private string? _lastPreviewCacheKey;
    private bool _isLoadingInspector;
    private bool _isBusyImporting;
    private bool _disposed;

    private EditorTimelineDocument _timelineDocument;
    private IReadOnlySet<string> _offlineClipIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private string? _selectedClipId;
    private EditorMediaBinItemViewModel? _selectedMediaBinItem;
    private double _playheadSeconds;
    private double _zoomPixelsPerSecond = 48.0;
    private double _horizontalOffsetSeconds;
    private bool _snapToBeats = true;
    private bool _rippleEdit;
    private EditorPreviewQuality _quickPreviewQuality;
    private ImageSource? _previewFrameImage;
    private string _previewOverlayMessage = "Timeline empty — drag media here, click '+ Text', or use 'Send to Video Editor' from Module 2.";
    private string _statusText = "Module 3 Video Editor (Stage 3A): ready. Drag clips onto tracks, trim edges, press 'S' to split, Ctrl+Z to undo.";

    // Inspector bound fields for selected clip.
    private string _inspectorClipName = string.Empty;
    private string _inspectorClipKindLabel = string.Empty;
    private string _inspectorSourcePath = string.Empty;
    private bool _inspectorIsOffline;
    private string _inspectorStartText = "0";
    private string _inspectorDurationText = "0";
    private string _inspectorSourceRangeText = string.Empty;
    private double _inspectorSpeed = 1.0;
    private double _inspectorVolume = 1.0;
    private bool _inspectorIsMuted;
    private string _inspectorFadeInText = "0";
    private string _inspectorFadeOutText = "0";
    private string _inspectorTextContent = string.Empty;
    private string _inspectorTextFontFamily = "Segoe UI";
    private string _inspectorTextFontSizeText = "56";
    private string _inspectorTextColorHex = "#FFFFFF";
    private string _inspectorTextBgColorHex = "#99000000";
    private bool _inspectorTextBold = true;
    private double _inspectorTextPosX = 0.5;
    private double _inspectorTextPosY = 0.82;
    private double _inspectorBrightness;
    private double _inspectorContrast = 1.0;
    private double _inspectorSaturation = 1.0;
    private double _inspectorExposure;
    private double _inspectorTemperature;
    private double _inspectorScale = 1.0;
    private double _inspectorRotation;
    private double _inspectorOpacity = 1.0;
    private EditorTransitionKind _inspectorTransitionInKind = EditorTransitionKind.None;
    private EditorTransitionKind _inspectorTransitionOutKind = EditorTransitionKind.None;
    private string _inspectorTransitionDurationText = "0.4";

    public VideoEditorViewModel(
        IEditorFramePreviewService previewService,
        Func<VideoEditorSettings> getEditorSettings,
        Action<EditorPreviewQuality> onQuickPreviewQualityChanged,
        Func<Task> saveUnifiedProjectAsync,
        Func<Task> loadUnifiedProjectAsync,
        IModule2DialogService dialogService)
    {
        _previewService = previewService ?? throw new ArgumentNullException(nameof(previewService));
        _getEditorSettings = getEditorSettings ?? throw new ArgumentNullException(nameof(getEditorSettings));
        _onQuickPreviewQualityChanged = onQuickPreviewQualityChanged ?? throw new ArgumentNullException(nameof(onQuickPreviewQualityChanged));
        _saveUnifiedProjectAsync = saveUnifiedProjectAsync ?? throw new ArgumentNullException(nameof(saveUnifiedProjectAsync));
        _loadUnifiedProjectAsync = loadUnifiedProjectAsync ?? throw new ArgumentNullException(nameof(loadUnifiedProjectAsync));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));

        VideoEditorSettings initialSettings = _getEditorSettings();
        _snapToBeats = initialSettings.DefaultSnapToBeats;
        _rippleEdit = initialSettings.DefaultRippleEdit;
        _quickPreviewQuality = initialSettings.PreviewQuality;

        _engine = new EditorTimelineCommandEngine(
            EditorTimelineDocument.CreateStarter(
                snapToBeats: _snapToBeats,
                rippleEdit: _rippleEdit),
            undoHistoryLimit: initialSettings.UndoHistoryLimit);
        _timelineDocument = _engine.CurrentDocument;

        AvailableResolutions = Enum.GetValues<VideoResolutionPreset>();
        AvailableOrientations = Enum.GetValues<ReelOrientation>();
        AvailableFrameRates = Enum.GetValues<SupportedFrameRate>()
            .Select(f => new FrameRateOption(f, ReelFormatCatalog.GetFrameRateDisplayName(f)))
            .ToArray();
        AvailableScalingModes = Enum.GetValues<FrameScalingMode>();
        AvailablePreviewQualities =
        [
            new(EditorPreviewQuality.Draft360p, "360p Draft"),
            new(EditorPreviewQuality.Half540p, "540p Half"),
            new(EditorPreviewQuality.Hd720p, "720p HD"),
            new(EditorPreviewQuality.Full1080p, "1080p Full")
        ];
        AvailableTransitionKinds = Enum.GetValues<EditorTransitionKind>();

        _addVideoTrackCommand = new RelayCommand(() => ExecuteTrackCommand(_engine.AddTrack(EditorTrackKind.Video)));
        _addAudioTrackCommand = new RelayCommand(() => ExecuteTrackCommand(_engine.AddTrack(EditorTrackKind.Audio)));
        _addTextTrackCommand = new RelayCommand(() => ExecuteTrackCommand(_engine.AddTrack(EditorTrackKind.Text)));
        _addTextClipCommand = new RelayCommand(AddTextClipAtPlayhead);
        _addMediaFilesCommand = new AsyncRelayCommand(
            AddMediaFilesAsync,
            canExecute: () => !IsBusyImporting,
            onException: ex => StatusText = $"Media import error: {ex.Message}");
        _addSelectedBinItemToTimelineCommand = new RelayCommand(
            AddSelectedBinItemToTimeline,
            canExecute: () => SelectedMediaBinItem is { IsFileAvailable: true });
        _removeSelectedBinItemCommand = new RelayCommand(
            RemoveSelectedBinItem,
            canExecute: () => SelectedMediaBinItem is not null);

        _splitAtPlayheadCommand = new RelayCommand(SplitAtPlayhead, canExecute: CanSplitAtPlayhead);
        _duplicateSelectedClipCommand = new RelayCommand(DuplicateSelectedClip, canExecute: () => HasSelectedClip);
        _deleteSelectedClipCommand = new RelayCommand(DeleteSelectedClip, canExecute: () => HasSelectedClip);
        _undoCommand = new RelayCommand(Undo, canExecute: () => _engine.CanUndo);
        _redoCommand = new RelayCommand(Redo, canExecute: () => _engine.CanRedo);
        _jumpToStartCommand = new RelayCommand(() => SetPlayheadSeconds(0.0));
        _stepBackFrameCommand = new RelayCommand(() => StepPlayheadByFrames(-1));
        _stepForwardFrameCommand = new RelayCommand(() => StepPlayheadByFrames(1));
        _newTimelineCommand = new RelayCommand(ResetToNewTimeline);
        _applyInspectorChangesCommand = new RelayCommand(ApplyInspectorChanges, canExecute: () => HasSelectedClip);
        _resetAdjustmentsCommand = new RelayCommand(ResetSelectedClipAdjustments, canExecute: () => HasSelectedVideoOrStillClip);
        _saveProjectCommand = new AsyncRelayCommand(_saveUnifiedProjectAsync, canExecute: () => !IsBusyImporting);
        _loadProjectCommand = new AsyncRelayCommand(_loadUnifiedProjectAsync, canExecute: () => !IsBusyImporting);
    }

    public ObservableCollection<EditorMediaBinItemViewModel> MediaBinItems { get; } = [];
    public ObservableCollection<PreviewTextOverlayItem> VisibleTextOverlays { get; } = [];

    public IReadOnlyList<VideoResolutionPreset> AvailableResolutions { get; }
    public IReadOnlyList<ReelOrientation> AvailableOrientations { get; }
    public IReadOnlyList<FrameRateOption> AvailableFrameRates { get; }
    public IReadOnlyList<FrameScalingMode> AvailableScalingModes { get; }
    public IReadOnlyList<EditorSettingOption<EditorPreviewQuality>> AvailablePreviewQualities { get; }
    public IReadOnlyList<EditorTransitionKind> AvailableTransitionKinds { get; }

    /// <summary>
    /// True when the timeline contains at least one clip (used to confirm before Module 2 handoff overwrites it).
    /// </summary>
    public bool HasAnyClips => _timelineDocument.Clips.Count > 0;

    public EditorTimelineDocument TimelineDocument
    {
        get => _timelineDocument;
        private set
        {
            if (SetProperty(ref _timelineDocument, value))
            {
                OnPropertyChanged(nameof(HasAnyClips));
                OnPropertyChanged(nameof(ProjectName));
                OnPropertyChanged(nameof(SelectedResolution));
                OnPropertyChanged(nameof(SelectedOrientation));
                OnPropertyChanged(nameof(SelectedFrameRateOption));
                OnPropertyChanged(nameof(SelectedScalingMode));
                OnPropertyChanged(nameof(TotalDurationText));
                OnPropertyChanged(nameof(TimelineHorizontalScrollMaxSeconds));
                OnPropertyChanged(nameof(BeatGridSummaryText));
                OnPropertyChanged(nameof(PreviewAspectWidth));
                OnPropertyChanged(nameof(PreviewAspectHeight));
                OnPropertyChanged(nameof(PreviewCanvasHint));
            }
        }
    }

    public IReadOnlySet<string> OfflineClipIds
    {
        get => _offlineClipIds;
        private set => SetProperty(ref _offlineClipIds, value);
    }

    public string ProjectName
    {
        get => _timelineDocument.ProjectName;
        set
        {
            string trimmed = string.IsNullOrWhiteSpace(value) ? "UntitledReel" : value.Trim();
            if (!string.Equals(_timelineDocument.ProjectName, trimmed, StringComparison.Ordinal))
            {
                _engine.UpdateDocumentProperties(d => d with { ProjectName = trimmed });
                SyncFromEngine(refreshPreview: false);
            }
        }
    }

    public VideoResolutionPreset SelectedResolution
    {
        get => _timelineDocument.ResolutionPreset;
        set
        {
            if (_timelineDocument.ResolutionPreset != value)
            {
                _engine.UpdateDocumentProperties(d => d with { ResolutionPreset = value });
                SyncFromEngine(refreshPreview: false);
            }
        }
    }

    public ReelOrientation SelectedOrientation
    {
        get => _timelineDocument.Orientation;
        set
        {
            if (_timelineDocument.Orientation != value)
            {
                _engine.UpdateDocumentProperties(d => d with { Orientation = value });
                SyncFromEngine(refreshPreview: false);
            }
        }
    }

    public FrameRateOption SelectedFrameRateOption
    {
        get => AvailableFrameRates.FirstOrDefault(f => f.Value == _timelineDocument.FrameRate) ?? AvailableFrameRates[4];
        set
        {
            if (value is not null && _timelineDocument.FrameRate != value.Value)
            {
                _engine.UpdateDocumentProperties(d => d with { FrameRate = value.Value });
                SyncFromEngine(refreshPreview: false);
            }
        }
    }

    public FrameScalingMode SelectedScalingMode
    {
        get => _timelineDocument.ScalingMode;
        set
        {
            if (_timelineDocument.ScalingMode != value)
            {
                _engine.UpdateDocumentProperties(d => d with { ScalingMode = value });
                SyncFromEngine(refreshPreview: false);
            }
        }
    }

    public EditorSettingOption<EditorPreviewQuality> SelectedQuickPreviewQuality
    {
        get => AvailablePreviewQualities.FirstOrDefault(q => q.Value == _quickPreviewQuality) ?? AvailablePreviewQualities[1];
        set
        {
            if (value is not null && SetProperty(ref _quickPreviewQuality, value.Value))
            {
                OnPropertyChanged();
                _onQuickPreviewQualityChanged(value.Value);
                _lastPreviewCacheKey = null;
                SchedulePlayheadPreviewRefresh();
            }
        }
    }

    /// <summary>
    /// Aspect ratio box dimensions for the Preview Monitor Viewbox (9:16 portrait vs. 16:9 landscape).
    /// </summary>
    public double PreviewAspectWidth => _timelineDocument.Orientation == ReelOrientation.Landscape16x9 ? 640.0 : 360.0;
    public double PreviewAspectHeight => _timelineDocument.Orientation == ReelOrientation.Landscape16x9 ? 360.0 : 640.0;

    public string PreviewCanvasHint
    {
        get
        {
            (int w, int h) = ReelFormatCatalog.GetTargetDimensions(_timelineDocument.ResolutionPreset, _timelineDocument.Orientation);
            string fps = ReelFormatCatalog.GetFrameRateDisplayName(_timelineDocument.FrameRate);
            return $"{w}x{h} @ {fps} | Stage 3A Playhead Frame Preview (Real-Time Option B Engine in Stage 3B)";
        }
    }

    public string? SelectedClipId
    {
        get => _selectedClipId;
        set
        {
            if (SetProperty(ref _selectedClipId, value))
            {
                LoadSelectedClipIntoInspector();
                RaiseCommandStates();
            }
        }
    }

    public bool HasSelectedClip => GetSelectedClip() is not null;
    public bool HasSelectedTextClip => GetSelectedClip()?.Kind == EditorClipKind.Text;
    public bool HasSelectedVideoOrStillClip => GetSelectedClip()?.Kind is EditorClipKind.Video or EditorClipKind.StillImage;
    public bool HasSelectedAudioCapableClip => GetSelectedClip() is { } c && (c.Kind == EditorClipKind.Audio || c.HasAudioStream);

    public EditorMediaBinItemViewModel? SelectedMediaBinItem
    {
        get => _selectedMediaBinItem;
        set
        {
            if (SetProperty(ref _selectedMediaBinItem, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public double PlayheadSeconds
    {
        get => _playheadSeconds;
        set => SetPlayheadSeconds(value);
    }

    public string PlayheadTimecodeText => FormatTimecode(_playheadSeconds, ReelFormatCatalog.ToFramesPerSecond(_timelineDocument.FrameRate));
    public string TotalDurationText => $"Total: {FormatTimecode(_timelineDocument.TotalDurationSeconds, ReelFormatCatalog.ToFramesPerSecond(_timelineDocument.FrameRate))} ({_timelineDocument.Clips.Count} clip(s), {_timelineDocument.Tracks.Count} track(s))";

    public string BeatGridSummaryText => _timelineDocument.BeatGrid is { Bpm: > 0 } bg
        ? $"Beat Grid: {bg.Bpm:0.#} BPM (offset {bg.BeatOffsetSeconds:0.##}s)"
        : "Beat Grid: none (load via Module 2 'Send to Video Editor' to snap to beats)";

    public double ZoomPixelsPerSecond
    {
        get => _zoomPixelsPerSecond;
        set
        {
            double clamped = Math.Clamp(value, EditorTimelineValidator.MinZoomPixelsPerSecond, EditorTimelineValidator.MaxZoomPixelsPerSecond);
            if (SetProperty(ref _zoomPixelsPerSecond, clamped))
            {
                _engine.UpdateViewportState(zoomPixelsPerSecond: clamped);
                TimelineDocument = _engine.CurrentDocument;
            }
        }
    }

    public double HorizontalOffsetSeconds
    {
        get => _horizontalOffsetSeconds;
        set => SetProperty(ref _horizontalOffsetSeconds, Math.Max(0.0, value));
    }

    public double TimelineHorizontalScrollMaxSeconds =>
        Math.Max(60.0, Math.Ceiling(_timelineDocument.TotalDurationSeconds + 30.0));

    public bool SnapToBeats
    {
        get => _snapToBeats;
        set
        {
            if (SetProperty(ref _snapToBeats, value))
            {
                _engine.UpdateViewportState(snapToBeats: value);
                TimelineDocument = _engine.CurrentDocument;
            }
        }
    }

    public bool RippleEdit
    {
        get => _rippleEdit;
        set
        {
            if (SetProperty(ref _rippleEdit, value))
            {
                _engine.UpdateViewportState(rippleEdit: value);
                TimelineDocument = _engine.CurrentDocument;
            }
        }
    }

    public bool IsBusyImporting
    {
        get => _isBusyImporting;
        private set
        {
            if (SetProperty(ref _isBusyImporting, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public ImageSource? PreviewFrameImage
    {
        get => _previewFrameImage;
        private set => SetProperty(ref _previewFrameImage, value);
    }

    public string PreviewOverlayMessage
    {
        get => _previewOverlayMessage;
        private set => SetProperty(ref _previewOverlayMessage, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    // --- Inspector Properties ---
    public string InspectorClipName { get => _inspectorClipName; set => SetProperty(ref _inspectorClipName, value); }
    public string InspectorClipKindLabel { get => _inspectorClipKindLabel; private set => SetProperty(ref _inspectorClipKindLabel, value); }
    public string InspectorSourcePath { get => _inspectorSourcePath; private set => SetProperty(ref _inspectorSourcePath, value); }
    public bool InspectorIsOffline { get => _inspectorIsOffline; private set => SetProperty(ref _inspectorIsOffline, value); }
    public string InspectorStartText { get => _inspectorStartText; set => SetProperty(ref _inspectorStartText, value); }
    public string InspectorDurationText { get => _inspectorDurationText; set => SetProperty(ref _inspectorDurationText, value); }
    public string InspectorSourceRangeText { get => _inspectorSourceRangeText; private set => SetProperty(ref _inspectorSourceRangeText, value); }
    public double InspectorSpeed { get => _inspectorSpeed; set => SetProperty(ref _inspectorSpeed, value); }
    public double InspectorVolume { get => _inspectorVolume; set => SetProperty(ref _inspectorVolume, value); }
    public bool InspectorIsMuted { get => _inspectorIsMuted; set => SetProperty(ref _inspectorIsMuted, value); }
    public string InspectorFadeInText { get => _inspectorFadeInText; set => SetProperty(ref _inspectorFadeInText, value); }
    public string InspectorFadeOutText { get => _inspectorFadeOutText; set => SetProperty(ref _inspectorFadeOutText, value); }
    public string InspectorTextContent { get => _inspectorTextContent; set => SetProperty(ref _inspectorTextContent, value); }
    public string InspectorTextFontFamily { get => _inspectorTextFontFamily; set => SetProperty(ref _inspectorTextFontFamily, value); }
    public string InspectorTextFontSizeText { get => _inspectorTextFontSizeText; set => SetProperty(ref _inspectorTextFontSizeText, value); }
    public string InspectorTextColorHex { get => _inspectorTextColorHex; set => SetProperty(ref _inspectorTextColorHex, value); }
    public string InspectorTextBgColorHex { get => _inspectorTextBgColorHex; set => SetProperty(ref _inspectorTextBgColorHex, value); }
    public bool InspectorTextBold { get => _inspectorTextBold; set => SetProperty(ref _inspectorTextBold, value); }
    public double InspectorTextPosX { get => _inspectorTextPosX; set => SetProperty(ref _inspectorTextPosX, value); }
    public double InspectorTextPosY { get => _inspectorTextPosY; set => SetProperty(ref _inspectorTextPosY, value); }
    public double InspectorBrightness { get => _inspectorBrightness; set => SetProperty(ref _inspectorBrightness, value); }
    public double InspectorContrast { get => _inspectorContrast; set => SetProperty(ref _inspectorContrast, value); }
    public double InspectorSaturation { get => _inspectorSaturation; set => SetProperty(ref _inspectorSaturation, value); }
    public double InspectorExposure { get => _inspectorExposure; set => SetProperty(ref _inspectorExposure, value); }
    public double InspectorTemperature { get => _inspectorTemperature; set => SetProperty(ref _inspectorTemperature, value); }
    public double InspectorScale { get => _inspectorScale; set => SetProperty(ref _inspectorScale, value); }
    public double InspectorRotation { get => _inspectorRotation; set => SetProperty(ref _inspectorRotation, value); }
    public double InspectorOpacity { get => _inspectorOpacity; set => SetProperty(ref _inspectorOpacity, value); }
    public EditorTransitionKind InspectorTransitionInKind { get => _inspectorTransitionInKind; set => SetProperty(ref _inspectorTransitionInKind, value); }
    public EditorTransitionKind InspectorTransitionOutKind { get => _inspectorTransitionOutKind; set => SetProperty(ref _inspectorTransitionOutKind, value); }
    public string InspectorTransitionDurationText { get => _inspectorTransitionDurationText; set => SetProperty(ref _inspectorTransitionDurationText, value); }

    public ICommand AddVideoTrackCommand => _addVideoTrackCommand;
    public ICommand AddAudioTrackCommand => _addAudioTrackCommand;
    public ICommand AddTextTrackCommand => _addTextTrackCommand;
    public ICommand AddTextClipCommand => _addTextClipCommand;
    public ICommand AddMediaFilesCommand => _addMediaFilesCommand;
    public ICommand AddSelectedBinItemToTimelineCommand => _addSelectedBinItemToTimelineCommand;
    public ICommand RemoveSelectedBinItemCommand => _removeSelectedBinItemCommand;
    public ICommand SplitAtPlayheadCommand => _splitAtPlayheadCommand;
    public ICommand DuplicateSelectedClipCommand => _duplicateSelectedClipCommand;
    public ICommand DeleteSelectedClipCommand => _deleteSelectedClipCommand;
    public ICommand UndoCommand => _undoCommand;
    public ICommand RedoCommand => _redoCommand;
    public ICommand JumpToStartCommand => _jumpToStartCommand;
    public ICommand StepBackFrameCommand => _stepBackFrameCommand;
    public ICommand StepForwardFrameCommand => _stepForwardFrameCommand;
    public ICommand NewTimelineCommand => _newTimelineCommand;
    public ICommand ApplyInspectorChangesCommand => _applyInspectorChangesCommand;
    public ICommand ResetAdjustmentsCommand => _resetAdjustmentsCommand;
    public ICommand SaveProjectCommand => _saveProjectCommand;
    public ICommand LoadProjectCommand => _loadProjectCommand;

    /// <summary>
    /// Applies updated Video Editor Settings from the Video Editor Settings tab without resetting the timeline.
    /// </summary>
    public void ApplyEditorSettings(VideoEditorSettings settings)
    {
        VideoEditorSettings normalized = VideoEditorSettings.NormalizeOrDefault(settings);
        _engine.SetUndoHistoryLimit(normalized.UndoHistoryLimit);
        if (_quickPreviewQuality != normalized.PreviewQuality)
        {
            _quickPreviewQuality = normalized.PreviewQuality;
            OnPropertyChanged(nameof(SelectedQuickPreviewQuality));
            _lastPreviewCacheKey = null;
            SchedulePlayheadPreviewRefresh();
        }
    }

    /// <summary>
    /// Returns the current immutable timeline snapshot for embedding into .rkmproj v2.0.
    /// </summary>
    public EditorTimelineDocument? GetDocumentForPersistence()
    {
        if (_timelineDocument.Clips.Count == 0 && _timelineDocument.MediaBin.Count == 0)
        {
            return null;
        }

        return _engine.CurrentDocument;
    }

    /// <summary>
    /// Loads a timeline document from .rkmproj v2.0 or a one-way Module 2 handoff.
    /// When <paramref name="document"/> is null (legacy v1.0 .rkmproj), resets Module 3 cleanly to an empty starter timeline.
    /// </summary>
    public void LoadTimelineDocument(EditorTimelineDocument? document, string statusMessage)
    {
        VideoEditorSettings settings = _getEditorSettings();
        EditorTimelineDocument target = document ?? EditorTimelineDocument.CreateStarter(
            snapToBeats: settings.DefaultSnapToBeats,
            rippleEdit: settings.DefaultRippleEdit);

        _engine.LoadDocument(target, clearHistory: true);
        _selectedClipId = null;
        _playheadSeconds = Math.Max(0.0, target.PlayheadSeconds);
        _zoomPixelsPerSecond = Math.Clamp(target.ZoomPixelsPerSecond, EditorTimelineValidator.MinZoomPixelsPerSecond, EditorTimelineValidator.MaxZoomPixelsPerSecond);
        _horizontalOffsetSeconds = 0.0;
        _snapToBeats = target.SnapToBeats;
        _rippleEdit = target.RippleEdit;
        _lastPreviewCacheKey = null;

        OnPropertyChanged(nameof(SelectedClipId));
        OnPropertyChanged(nameof(PlayheadSeconds));
        OnPropertyChanged(nameof(PlayheadTimecodeText));
        OnPropertyChanged(nameof(ZoomPixelsPerSecond));
        OnPropertyChanged(nameof(HorizontalOffsetSeconds));
        OnPropertyChanged(nameof(SnapToBeats));
        OnPropertyChanged(nameof(RippleEdit));

        SyncFromEngine(refreshPreview: true);
        StatusText = statusMessage;
    }

    /// <summary>
    /// Imports dropped or picked read-only media files into the Media Bin and optionally places them onto the timeline.
    /// </summary>
    public async Task ImportFilesAsync(
        IReadOnlyList<string> filePaths,
        bool addToTimeline = false,
        string? preferredTrackId = null,
        double? preferredStartSeconds = null)
    {
        if (filePaths is null || filePaths.Count == 0 || IsBusyImporting)
        {
            return;
        }

        IsBusyImporting = true;
        try
        {
            VideoEditorSettings settings = _getEditorSettings();
            int addedToBin = 0;
            int addedToTimelineCount = 0;
            int skippedCount = 0;
            double cursorStart = preferredStartSeconds ?? _playheadSeconds;

            foreach (string rawPath in filePaths)
            {
                if (!EditorTimelineValidator.TryClassifyMediaPath(rawPath, out _) || !File.Exists(rawPath.Trim()))
                {
                    skippedCount++;
                    continue;
                }

                string normalized = Path.GetFullPath(rawPath.Trim());
                EditorMediaBinItem? existing = _engine.CurrentDocument.MediaBin.FirstOrDefault(
                    m => string.Equals(m.FilePath, normalized, StringComparison.OrdinalIgnoreCase));

                EditorMediaBinItem binItem;
                if (existing is not null)
                {
                    binItem = existing;
                }
                else
                {
                    EditorProbedMediaInfo probed = await Task.Run(
                        () => _previewService.ProbeMediaAsync(normalized, settings.DefaultStillDurationSeconds, CancellationToken.None));

                    binItem = new EditorMediaBinItem(
                        Id: $"bin-{Guid.NewGuid():N}",
                        FilePath: probed.FilePath,
                        DisplayName: Path.GetFileName(probed.FilePath),
                        Kind: probed.Kind,
                        DurationSeconds: probed.DurationSeconds,
                        HasAudioStream: probed.HasAudioStream,
                        Width: probed.Width,
                        Height: probed.Height,
                        Fps: probed.Fps);

                    EditorCommandResult binRes = _engine.AddMediaBinItem(binItem);
                    if (binRes.Succeeded)
                    {
                        addedToBin++;
                    }
                }

                if (addToTimeline)
                {
                    EditorTrack? targetTrack = ResolveTargetTrackForKind(binItem.Kind, preferredTrackId);
                    if (targetTrack is not null)
                    {
                        double snapThreshold = ComputeSnapThresholdSeconds();
                        double startSec = SnapToBeats
                            ? _engine.ComputeSnappedTime(cursorStart, snapThreshold, _playheadSeconds)
                            : Math.Max(0.0, Math.Round(cursorStart, 3));

                        double dur = Math.Max(EditorTimelineValidator.MinClipDurationSeconds, binItem.DurationSeconds);
                        var clip = new EditorClip(
                            Id: $"clip-{Guid.NewGuid():N}",
                            TrackId: targetTrack.Id,
                            DisplayName: binItem.DisplayName,
                            Kind: binItem.Kind,
                            SourceFilePath: binItem.FilePath,
                            TimelineStartSeconds: startSec,
                            DurationSeconds: dur,
                            SourceInSeconds: 0.0,
                            SourceOutSeconds: dur,
                            SourceTotalDurationSeconds: binItem.Kind == EditorClipKind.StillImage ? Math.Max(dur, 60.0) : dur,
                            HasAudioStream: binItem.HasAudioStream,
                            IsMuted: false,
                            Speed: 1.0,
                            Volume: 1.0);

                        EditorCommandResult clipRes = _engine.AddClip(clip);
                        if (clipRes.Succeeded)
                        {
                            addedToTimelineCount++;
                            SelectedClipId = clipRes.AffectedClipId;
                            cursorStart = startSec + dur;
                        }
                    }
                }
            }

            SyncFromEngine(refreshPreview: true);
            StatusText = addToTimeline
                ? $"Placed {addedToTimelineCount} clip(s) on timeline ({addedToBin} new in Media Bin{(skippedCount > 0 ? $", {skippedCount} unsupported skipped" : string.Empty)})."
                : $"Added {addedToBin} media item(s) to Editor Media Bin{(skippedCount > 0 ? $" ({skippedCount} unsupported/duplicate skipped)" : string.Empty)}.";
        }
        finally
        {
            IsBusyImporting = false;
        }
    }

    // --- Event Handlers from MultiTrackTimelineControl ---
    public void HandlePlayheadScrub(double seconds) => SetPlayheadSeconds(seconds);

    public void HandleClipSelected(string? clipId)
    {
        SelectedClipId = clipId;
        EditorClip? clip = GetSelectedClip();
        if (clip is not null)
        {
            StatusText = $"Selected '{clip.DisplayName}' ({clip.TimelineStartSeconds:0.##}s - {clip.TimelineEndSeconds:0.##}s, dur {clip.DurationSeconds:0.##}s).";
        }
    }

    public void HandleClipMoved(TimelineClipMovedEventArgs e)
    {
        EditorCommandResult result = _engine.MoveClip(
            e.ClipId,
            e.TargetTrackId,
            e.NewStartSeconds,
            snapEnabled: SnapToBeats,
            snapThresholdSeconds: ComputeSnapThresholdSeconds(),
            playheadSeconds: _playheadSeconds);

        StatusText = result.Message;
        SyncFromEngine(refreshPreview: true);
    }

    public void HandleClipTrimmed(TimelineClipTrimmedEventArgs e)
    {
        double threshold = ComputeSnapThresholdSeconds();
        EditorCommandResult result = e.IsLeftEdge
            ? _engine.TrimClipLeft(e.ClipId, e.NewBoundarySeconds, SnapToBeats, threshold, _playheadSeconds)
            : _engine.TrimClipRight(e.ClipId, e.NewBoundarySeconds, SnapToBeats, threshold, _playheadSeconds, RippleEdit);

        StatusText = result.Message;
        SyncFromEngine(refreshPreview: true);
    }

    public void HandleTrackMuteToggle(string trackId) => ExecuteTrackCommand(_engine.ToggleTrackMute(trackId));
    public void HandleTrackSoloToggle(string trackId) => ExecuteTrackCommand(_engine.ToggleTrackSolo(trackId));
    public void HandleTrackLockToggle(string trackId) => ExecuteTrackCommand(_engine.ToggleTrackLock(trackId));
    public void HandleTrackRemove(string trackId) => ExecuteTrackCommand(_engine.RemoveTrack(trackId));

    private void ExecuteTrackCommand(EditorCommandResult result)
    {
        StatusText = result.Message;
        SyncFromEngine(refreshPreview: true);
    }

    private async Task AddMediaFilesAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Add Read-Only Video, Still Images, or Audio to Module 3 Media Bin",
            Multiselect = true,
            Filter = "Supported Media (*.mp4;*.mov;*.mkv;*.avi;*.mts;*.m2ts;*.mxf;*.wmv;*.jpg;*.jpeg;*.png;*.bmp;*.mp3;*.wav)|" +
                     "*.mp4;*.mov;*.mkv;*.avi;*.mts;*.m2ts;*.mxf;*.wmv;*.jpg;*.jpeg;*.png;*.bmp;*.mp3;*.wav|" +
                     "Video Clips (*.mp4;*.mov;*.mkv;*.avi;*.mts;*.m2ts;*.mxf;*.wmv)|*.mp4;*.mov;*.mkv;*.avi;*.mts;*.m2ts;*.mxf;*.wmv|" +
                     "Still Images (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp|" +
                     "Audio (*.mp3;*.wav)|*.mp3;*.wav"
        };

        if (dialog.ShowDialog() == true && dialog.FileNames.Length > 0)
        {
            await ImportFilesAsync(dialog.FileNames, addToTimeline: false);
        }
    }

    private void AddSelectedBinItemToTimeline()
    {
        if (SelectedMediaBinItem is not { IsFileAvailable: true } binVm)
        {
            return;
        }

        EditorMediaBinItem item = binVm.Item;
        EditorTrack? targetTrack = ResolveTargetTrackForKind(item.Kind, preferredTrackId: null);
        if (targetTrack is null)
        {
            StatusText = $"No unlocked {item.Kind} track available. Add or unlock a compatible track first.";
            return;
        }

        double start = Math.Max(0.0, Math.Round(_playheadSeconds, 3));
        double dur = Math.Max(EditorTimelineValidator.MinClipDurationSeconds, item.DurationSeconds);
        var clip = new EditorClip(
            Id: $"clip-{Guid.NewGuid():N}",
            TrackId: targetTrack.Id,
            DisplayName: item.DisplayName,
            Kind: item.Kind,
            SourceFilePath: item.FilePath,
            TimelineStartSeconds: start,
            DurationSeconds: dur,
            SourceInSeconds: 0.0,
            SourceOutSeconds: dur,
            SourceTotalDurationSeconds: item.Kind == EditorClipKind.StillImage ? Math.Max(dur, 60.0) : dur,
            HasAudioStream: item.HasAudioStream);

        EditorCommandResult result = _engine.AddClip(clip);
        StatusText = result.Message;
        if (result.Succeeded)
        {
            _selectedClipId = result.AffectedClipId;
            OnPropertyChanged(nameof(SelectedClipId));
        }

        SyncFromEngine(refreshPreview: true);
    }

    private void RemoveSelectedBinItem()
    {
        if (SelectedMediaBinItem is null)
        {
            return;
        }

        EditorCommandResult result = _engine.RemoveMediaBinItem(SelectedMediaBinItem.Id);
        SelectedMediaBinItem = null;
        StatusText = result.Message;
        SyncFromEngine(refreshPreview: false);
    }

    private void AddTextClipAtPlayhead()
    {
        EditorTrack? textTrack = ResolveTargetTrackForKind(EditorClipKind.Text, preferredTrackId: null);
        if (textTrack is null)
        {
            _engine.AddTrack(EditorTrackKind.Text);
            textTrack = ResolveTargetTrackForKind(EditorClipKind.Text, preferredTrackId: null);
        }

        if (textTrack is null)
        {
            StatusText = "Could not locate an unlocked Text track.";
            return;
        }

        double defaultDur = _getEditorSettings().DefaultStillDurationSeconds;
        var clip = new EditorClip(
            Id: $"clip-{Guid.NewGuid():N}",
            TrackId: textTrack.Id,
            DisplayName: "Title Overlay",
            Kind: EditorClipKind.Text,
            SourceFilePath: null,
            TimelineStartSeconds: Math.Max(0.0, Math.Round(_playheadSeconds, 3)),
            DurationSeconds: defaultDur,
            SourceInSeconds: 0.0,
            SourceOutSeconds: defaultDur,
            SourceTotalDurationSeconds: 600.0,
            TextOverlay: new EditorTextOverlay(Text: "Your Caption Here"));

        EditorCommandResult result = _engine.AddClip(clip);
        StatusText = result.Message;
        if (result.Succeeded)
        {
            _selectedClipId = result.AffectedClipId;
            OnPropertyChanged(nameof(SelectedClipId));
        }

        SyncFromEngine(refreshPreview: true);
    }

    private bool CanSplitAtPlayhead()
    {
        EditorClip? clip = ResolveSplitTargetClip();
        if (clip is null)
        {
            return false;
        }

        return _playheadSeconds >= clip.TimelineStartSeconds + EditorTimelineValidator.MinClipDurationSeconds &&
               _playheadSeconds <= clip.TimelineEndSeconds - EditorTimelineValidator.MinClipDurationSeconds;
    }

    private void SplitAtPlayhead()
    {
        EditorClip? target = ResolveSplitTargetClip();
        if (target is null)
        {
            StatusText = "Position the playhead inside a clip (or select a clip under the playhead) before clicking Split (S).";
            return;
        }

        EditorCommandResult result = _engine.SplitClipAtTime(target.Id, _playheadSeconds);
        StatusText = result.Message;
        if (result.Succeeded && !string.IsNullOrWhiteSpace(result.SecondaryClipId))
        {
            _selectedClipId = result.SecondaryClipId;
            OnPropertyChanged(nameof(SelectedClipId));
        }

        SyncFromEngine(refreshPreview: true);
    }

    private EditorClip? ResolveSplitTargetClip()
    {
        EditorClip? selected = GetSelectedClip();
        if (selected is not null &&
            _playheadSeconds > selected.TimelineStartSeconds &&
            _playheadSeconds < selected.TimelineEndSeconds)
        {
            return selected;
        }

        return _engine.GetVisibleVideoClipAtTime(_playheadSeconds)
               ?? _engine.CurrentDocument.Clips.FirstOrDefault(c =>
                   _playheadSeconds > c.TimelineStartSeconds && _playheadSeconds < c.TimelineEndSeconds);
    }

    private void DuplicateSelectedClip()
    {
        if (string.IsNullOrWhiteSpace(_selectedClipId))
        {
            return;
        }

        EditorCommandResult result = _engine.DuplicateClip(_selectedClipId);
        StatusText = result.Message;
        if (result.Succeeded && !string.IsNullOrWhiteSpace(result.AffectedClipId))
        {
            _selectedClipId = result.AffectedClipId;
            OnPropertyChanged(nameof(SelectedClipId));
        }

        SyncFromEngine(refreshPreview: true);
    }

    private void DeleteSelectedClip()
    {
        if (string.IsNullOrWhiteSpace(_selectedClipId))
        {
            return;
        }

        EditorCommandResult result = _engine.DeleteClip(_selectedClipId, RippleEdit);
        StatusText = result.Message;
        if (result.Succeeded)
        {
            _selectedClipId = null;
            OnPropertyChanged(nameof(SelectedClipId));
        }

        SyncFromEngine(refreshPreview: true);
    }

    private void Undo()
    {
        EditorCommandResult result = _engine.Undo();
        StatusText = result.Message;
        SyncFromEngine(refreshPreview: true);
    }

    private void Redo()
    {
        EditorCommandResult result = _engine.Redo();
        StatusText = result.Message;
        SyncFromEngine(refreshPreview: true);
    }

    private void ResetToNewTimeline()
    {
        if (HasAnyClips &&
            !_dialogService.ConfirmYesNo(
                "Start New Empty Editor Timeline?",
                "This clears the current Module 3 multi-track timeline (Module 2 and all source files remain untouched). Continue?"))
        {
            return;
        }

        LoadTimelineDocument(null, "Created a new empty Module 3 timeline.");
    }

    private void ApplyInspectorChanges()
    {
        if (_isLoadingInspector || string.IsNullOrWhiteSpace(_selectedClipId))
        {
            return;
        }

        if (!TryParseDecimal(InspectorStartText, out double startSec) || startSec < 0.0)
        {
            StatusText = "Clip Start (s) must be a valid non-negative number.";
            return;
        }

        if (!TryParseDecimal(InspectorDurationText, out double durSec) || durSec < EditorTimelineValidator.MinClipDurationSeconds)
        {
            StatusText = $"Clip Duration (s) must be at least {EditorTimelineValidator.MinClipDurationSeconds:0.#}s.";
            return;
        }

        double fadeIn = TryParseDecimal(InspectorFadeInText, out double fi) && fi >= 0.0 ? fi : 0.0;
        double fadeOut = TryParseDecimal(InspectorFadeOutText, out double fo) && fo >= 0.0 ? fo : 0.0;
        double transDur = TryParseDecimal(InspectorTransitionDurationText, out double td) && td >= 0.0 ? Math.Clamp(td, 0.0, 5.0) : 0.4;

        EditorCommandResult result = _engine.UpdateClipProperties(_selectedClipId, clip =>
        {
            EditorTextOverlay? nextText = clip.TextOverlay;
            if (clip.Kind == EditorClipKind.Text)
            {
                double fontSize = TryParseDecimal(InspectorTextFontSizeText, out double fs) ? Math.Clamp(fs, 8.0, 300.0) : 56.0;
                string safeText = (InspectorTextContent ?? string.Empty);
                if (safeText.Length > EditorTimelineValidator.MaxTextLength)
                {
                    safeText = safeText[..EditorTimelineValidator.MaxTextLength];
                }

                nextText = new EditorTextOverlay(
                    Text: string.IsNullOrWhiteSpace(safeText) ? "Title" : safeText,
                    FontFamily: string.IsNullOrWhiteSpace(InspectorTextFontFamily) ? "Segoe UI" : InspectorTextFontFamily.Trim(),
                    FontSize: fontSize,
                    TextColorHex: SanitizeHexColor(InspectorTextColorHex, "#FFFFFF"),
                    BackgroundColorHex: SanitizeHexColor(InspectorTextBgColorHex, "#99000000"),
                    OutlineColorHex: clip.EffectiveTextOverlay.OutlineColorHex,
                    OutlineThickness: clip.EffectiveTextOverlay.OutlineThickness,
                    IsBold: InspectorTextBold,
                    PositionX: Math.Clamp(InspectorTextPosX, 0.0, 1.0),
                    PositionY: Math.Clamp(InspectorTextPosY, 0.0, 1.0));
            }

            EditorClipAdjustments? nextAdj = clip.Kind is EditorClipKind.Video or EditorClipKind.StillImage
                ? new EditorClipAdjustments(
                    Brightness: Math.Clamp(InspectorBrightness, -1.0, 1.0),
                    Contrast: Math.Clamp(InspectorContrast, 0.0, 3.0),
                    Saturation: Math.Clamp(InspectorSaturation, 0.0, 3.0),
                    Exposure: Math.Clamp(InspectorExposure, -2.0, 2.0),
                    Temperature: Math.Clamp(InspectorTemperature, -1.0, 1.0),
                    Tint: clip.EffectiveAdjustments.Tint,
                    Scale: Math.Clamp(InspectorScale, 0.1, 5.0),
                    PositionX: clip.EffectiveAdjustments.PositionX,
                    PositionY: clip.EffectiveAdjustments.PositionY,
                    RotationDegrees: Math.Clamp(InspectorRotation, -360.0, 360.0),
                    Opacity: Math.Clamp(InspectorOpacity, 0.0, 1.0))
                : clip.Adjustments;

            EditorClipTransition? nextTransIn = clip.Kind is EditorClipKind.Video or EditorClipKind.StillImage
                ? new EditorClipTransition(InspectorTransitionInKind, transDur)
                : clip.TransitionIn;

            EditorClipTransition? nextTransOut = clip.Kind is EditorClipKind.Video or EditorClipKind.StillImage
                ? new EditorClipTransition(InspectorTransitionOutKind, transDur)
                : clip.TransitionOut;

            return clip with
            {
                DisplayName = string.IsNullOrWhiteSpace(InspectorClipName) ? clip.DisplayName : InspectorClipName.Trim(),
                TimelineStartSeconds = startSec,
                DurationSeconds = durSec,
                Speed = InspectorSpeed,
                Volume = InspectorVolume,
                IsMuted = InspectorIsMuted,
                FadeInSeconds = fadeIn,
                FadeOutSeconds = fadeOut,
                TextOverlay = nextText,
                Adjustments = nextAdj,
                TransitionIn = nextTransIn,
                TransitionOut = nextTransOut
            };
        });

        StatusText = result.Message;
        SyncFromEngine(refreshPreview: true);
    }

    private void ResetSelectedClipAdjustments()
    {
        if (string.IsNullOrWhiteSpace(_selectedClipId))
        {
            return;
        }

        EditorCommandResult result = _engine.UpdateClipProperties(
            _selectedClipId,
            clip => clip with { Adjustments = EditorClipAdjustments.Neutral });

        StatusText = result.Succeeded ? "Reset clip color & geometry adjustments to neutral." : result.Message;
        SyncFromEngine(refreshPreview: true);
    }

    private void SetPlayheadSeconds(double seconds)
    {
        double clamped = double.IsFinite(seconds) ? Math.Max(0.0, Math.Round(seconds, 3)) : 0.0;
        if (SetProperty(ref _playheadSeconds, clamped, nameof(PlayheadSeconds)))
        {
            _engine.UpdateViewportState(playheadSeconds: clamped);
            OnPropertyChanged(nameof(PlayheadTimecodeText));
            RaiseCommandStates();
            SchedulePlayheadPreviewRefresh();
        }
    }

    private void StepPlayheadByFrames(int frameDelta)
    {
        double fps = ReelFormatCatalog.ToFramesPerSecond(_timelineDocument.FrameRate);
        double stepSec = 1.0 / Math.Max(1.0, fps);
        SetPlayheadSeconds(_playheadSeconds + (frameDelta * stepSec));
    }

    private void SyncFromEngine(bool refreshPreview)
    {
        EditorTimelineDocument doc = _engine.CurrentDocument;
        TimelineDocument = doc;

        // Reconcile offline source media files cleanly without crashing.
        var offline = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (EditorClip clip in doc.Clips)
        {
            if (clip.Kind != EditorClipKind.Text &&
                (string.IsNullOrWhiteSpace(clip.SourceFilePath) || !File.Exists(clip.SourceFilePath)))
            {
                offline.Add(clip.Id);
            }
        }

        OfflineClipIds = offline;

        // Rebuild Media Bin rows preserving selection if present.
        string? prevBinId = SelectedMediaBinItem?.Id;
        MediaBinItems.Clear();
        foreach (EditorMediaBinItem item in doc.MediaBin)
        {
            MediaBinItems.Add(new EditorMediaBinItemViewModel(item));
        }

        if (!string.IsNullOrWhiteSpace(prevBinId))
        {
            SelectedMediaBinItem = MediaBinItems.FirstOrDefault(b => string.Equals(b.Id, prevBinId, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(_selectedClipId) &&
            !doc.Clips.Any(c => string.Equals(c.Id, _selectedClipId, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedClipId = null;
            OnPropertyChanged(nameof(SelectedClipId));
        }

        LoadSelectedClipIntoInspector();
        RaiseCommandStates();

        if (refreshPreview)
        {
            SchedulePlayheadPreviewRefresh();
        }
    }

    private void LoadSelectedClipIntoInspector()
    {
        _isLoadingInspector = true;
        try
        {
            EditorClip? clip = GetSelectedClip();
            OnPropertyChanged(nameof(HasSelectedClip));
            OnPropertyChanged(nameof(HasSelectedTextClip));
            OnPropertyChanged(nameof(HasSelectedVideoOrStillClip));
            OnPropertyChanged(nameof(HasSelectedAudioCapableClip));

            if (clip is null)
            {
                InspectorClipName = string.Empty;
                InspectorClipKindLabel = "No clip selected";
                InspectorSourcePath = string.Empty;
                InspectorIsOffline = false;
                InspectorStartText = "0";
                InspectorDurationText = "0";
                InspectorSourceRangeText = string.Empty;
                return;
            }

            EditorTrack? track = _timelineDocument.Tracks.FirstOrDefault(
                t => string.Equals(t.Id, clip.TrackId, StringComparison.OrdinalIgnoreCase));
            InspectorClipName = clip.DisplayName;
            InspectorClipKindLabel = $"{clip.Kind} on {track?.Name ?? clip.TrackId}";
            InspectorSourcePath = clip.SourceFilePath ?? "(Generated Text Clip)";
            InspectorIsOffline = OfflineClipIds.Contains(clip.Id);
            InspectorStartText = clip.TimelineStartSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            InspectorDurationText = clip.DurationSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            InspectorSourceRangeText = clip.Kind is EditorClipKind.Video or EditorClipKind.Audio
                ? $"Source In: {clip.SourceInSeconds:0.##}s  |  Out: {clip.SourceOutSeconds:0.##}s  |  Total: {clip.SourceTotalDurationSeconds:0.##}s"
                : $"Unbounded duration ({clip.Kind})";
            InspectorSpeed = clip.Speed;
            InspectorVolume = clip.Volume;
            InspectorIsMuted = clip.IsMuted;
            InspectorFadeInText = clip.FadeInSeconds.ToString("0.##", CultureInfo.InvariantCulture);
            InspectorFadeOutText = clip.FadeOutSeconds.ToString("0.##", CultureInfo.InvariantCulture);

            EditorTextOverlay text = clip.EffectiveTextOverlay;
            InspectorTextContent = text.Text;
            InspectorTextFontFamily = text.FontFamily;
            InspectorTextFontSizeText = text.FontSize.ToString("0.#", CultureInfo.InvariantCulture);
            InspectorTextColorHex = text.TextColorHex;
            InspectorTextBgColorHex = text.BackgroundColorHex;
            InspectorTextBold = text.IsBold;
            InspectorTextPosX = text.PositionX;
            InspectorTextPosY = text.PositionY;

            EditorClipAdjustments adj = clip.EffectiveAdjustments;
            InspectorBrightness = adj.Brightness;
            InspectorContrast = adj.Contrast;
            InspectorSaturation = adj.Saturation;
            InspectorExposure = adj.Exposure;
            InspectorTemperature = adj.Temperature;
            InspectorScale = adj.Scale;
            InspectorRotation = adj.RotationDegrees;
            InspectorOpacity = adj.Opacity;

            InspectorTransitionInKind = clip.EffectiveTransitionIn.Kind;
            InspectorTransitionOutKind = clip.EffectiveTransitionOut.Kind;
            double activeTransDur = clip.EffectiveTransitionIn.Kind != EditorTransitionKind.None
                ? clip.EffectiveTransitionIn.DurationSeconds
                : (clip.EffectiveTransitionOut.Kind != EditorTransitionKind.None
                    ? clip.EffectiveTransitionOut.DurationSeconds
                    : _getEditorSettings().DefaultTransitionDurationSeconds);
            InspectorTransitionDurationText = activeTransDur.ToString("0.##", CultureInfo.InvariantCulture);
        }
        finally
        {
            _isLoadingInspector = false;
        }
    }

    private void SchedulePlayheadPreviewRefresh()
    {
        if (_disposed)
        {
            return;
        }

        // Update text overlays instantaneously on the UI thread.
        IReadOnlyList<EditorClip> visibleTexts = _engine.GetVisibleTextClipsAtTime(_playheadSeconds);
        VisibleTextOverlays.Clear();
        foreach (EditorClip textClip in visibleTexts)
        {
            VisibleTextOverlays.Add(new PreviewTextOverlayItem(textClip));
        }

        EditorClip? activeVisual = _engine.GetVisibleVideoClipAtTime(_playheadSeconds);
        if (activeVisual is null)
        {
            CancelPendingPreviewTask();
            _lastPreviewCacheKey = null;
            PreviewFrameImage = null;
            PreviewOverlayMessage = _timelineDocument.Clips.Count == 0
                ? "Timeline empty — drag media here, click '+ Text', or use 'Send to Video Editor' from Module 2."
                : $"No active video/still clip at {PlayheadTimecodeText}.";
            return;
        }

        if (string.IsNullOrWhiteSpace(activeVisual.SourceFilePath) || !File.Exists(activeVisual.SourceFilePath))
        {
            CancelPendingPreviewTask();
            _lastPreviewCacheKey = null;
            PreviewFrameImage = null;
            PreviewOverlayMessage = $"[OFFLINE] Source file missing: '{activeVisual.DisplayName}'.";
            return;
        }

        double sourceTs = activeVisual.MapTimelineToSourceSeconds(_playheadSeconds);
        int maxWidth = _getEditorSettings().GetPreviewMaxWidthPixels();
        // Quantize video scrub cache key to 40ms buckets to avoid re-invoking FFmpeg on micro-movements.
        string cacheKey = activeVisual.Kind == EditorClipKind.StillImage
            ? $"IMG|{activeVisual.SourceFilePath}"
            : $"VID|{activeVisual.SourceFilePath}|{Math.Round(sourceTs * 25.0) / 25.0:0.##}|{maxWidth}";

        if (string.Equals(_lastPreviewCacheKey, cacheKey, StringComparison.Ordinal) && PreviewFrameImage is not null)
        {
            PreviewOverlayMessage = string.Empty;
            return;
        }

        CancelPendingPreviewTask();
        _previewDebounceCts = new CancellationTokenSource();
        CancellationToken ct = _previewDebounceCts.Token;
        _ = LoadPlayheadFrameAsync(activeVisual, sourceTs, maxWidth, cacheKey, ct);
    }

    private async Task LoadPlayheadFrameAsync(
        EditorClip clip,
        double sourceTimestampSeconds,
        int maxWidthPixels,
        string cacheKey,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(55, cancellationToken);

            byte[]? imageBytes;
            if (clip.Kind == EditorClipKind.StillImage)
            {
                // Read into memory buffer so source still image files are never locked by WPF BitmapImage.
                imageBytes = await File.ReadAllBytesAsync(clip.SourceFilePath!, cancellationToken);
            }
            else
            {
                imageBytes = await _previewService.ExtractVideoFrameJpegAsync(
                    clip.SourceFilePath!,
                    sourceTimestampSeconds,
                    maxWidthPixels,
                    cancellationToken);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (imageBytes is null || imageBytes.Length == 0)
            {
                PreviewFrameImage = null;
                PreviewOverlayMessage = $"Could not decode frame for '{clip.DisplayName}' at {sourceTimestampSeconds:0.##}s.";
                return;
            }

            BitmapImage? bitmap = await Task.Run(() => DecodeFrozenBitmap(imageBytes, maxWidthPixels), cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            _lastPreviewCacheKey = cacheKey;
            PreviewFrameImage = bitmap;
            PreviewOverlayMessage = bitmap is null ? $"Could not render preview frame for '{clip.DisplayName}'." : string.Empty;
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer scrub position.
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                PreviewFrameImage = null;
                PreviewOverlayMessage = $"Preview frame error: {ex.Message}";
            }
        }
    }

    private static BitmapImage? DecodeFrozenBitmap(byte[] bytes, int decodePixelWidth)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = Math.Clamp(decodePixelWidth, 240, 1920);
            bitmap.StreamSource = ms;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void CancelPendingPreviewTask()
    {
        if (_previewDebounceCts is not null)
        {
            try
            {
                _previewDebounceCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            _previewDebounceCts.Dispose();
            _previewDebounceCts = null;
        }
    }

    private EditorTrack? ResolveTargetTrackForKind(EditorClipKind clipKind, string? preferredTrackId)
    {
        if (!string.IsNullOrWhiteSpace(preferredTrackId))
        {
            EditorTrack? preferred = _timelineDocument.Tracks.FirstOrDefault(t =>
                string.Equals(t.Id, preferredTrackId, StringComparison.OrdinalIgnoreCase) &&
                !t.IsLocked &&
                EditorTimelineValidator.IsClipCompatibleWithTrack(clipKind, t.Kind));
            if (preferred is not null)
            {
                return preferred;
            }
        }

        return _timelineDocument.Tracks
            .OrderBy(t => t.OrderIndex)
            .FirstOrDefault(t => !t.IsLocked && EditorTimelineValidator.IsClipCompatibleWithTrack(clipKind, t.Kind));
    }

    private EditorClip? GetSelectedClip()
    {
        if (string.IsNullOrWhiteSpace(_selectedClipId))
        {
            return null;
        }

        return _timelineDocument.Clips.FirstOrDefault(
            c => string.Equals(c.Id, _selectedClipId, StringComparison.OrdinalIgnoreCase));
    }

    private double ComputeSnapThresholdSeconds() =>
        Math.Clamp(10.0 / Math.Max(8.0, _zoomPixelsPerSecond), 0.04, 0.35);

    private void RaiseCommandStates()
    {
        _addMediaFilesCommand.RaiseCanExecuteChanged();
        _addSelectedBinItemToTimelineCommand.RaiseCanExecuteChanged();
        _removeSelectedBinItemCommand.RaiseCanExecuteChanged();
        _splitAtPlayheadCommand.RaiseCanExecuteChanged();
        _duplicateSelectedClipCommand.RaiseCanExecuteChanged();
        _deleteSelectedClipCommand.RaiseCanExecuteChanged();
        _undoCommand.RaiseCanExecuteChanged();
        _redoCommand.RaiseCanExecuteChanged();
        _applyInspectorChangesCommand.RaiseCanExecuteChanged();
        _resetAdjustmentsCommand.RaiseCanExecuteChanged();
        _saveProjectCommand.RaiseCanExecuteChanged();
        _loadProjectCommand.RaiseCanExecuteChanged();
    }

    private static string FormatTimecode(double seconds, double fps)
    {
        double safeSec = Math.Max(0.0, double.IsFinite(seconds) ? seconds : 0.0);
        int wholeSeconds = (int)Math.Floor(safeSec);
        int minutes = wholeSeconds / 60;
        int secs = wholeSeconds % 60;
        int frames = (int)Math.Floor((safeSec - wholeSeconds) * Math.Max(1.0, fps));
        return $"{minutes:00}:{secs:00}:{frames:00}";
    }

    private static bool TryParseDecimal(string? raw, out double value)
    {
        value = 0.0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string normalized = raw.Trim().Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    private static string SanitizeHexColor(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        string trimmed = raw.Trim();
        if (!trimmed.StartsWith('#'))
        {
            trimmed = "#" + trimmed;
        }

        return (trimmed.Length == 7 || trimmed.Length == 9) &&
               trimmed.Skip(1).All(Uri.IsHexDigit)
            ? trimmed.ToUpperInvariant()
            : fallback;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPendingPreviewTask();
    }
}
