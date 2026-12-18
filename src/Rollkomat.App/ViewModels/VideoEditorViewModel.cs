using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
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
    private EditorProxyState _proxyState;

    public EditorMediaBinItemViewModel(EditorMediaBinItem item, EditorProxyState proxyState = EditorProxyState.None)
    {
        Item = item ?? throw new ArgumentNullException(nameof(item));
        IsFileAvailable = File.Exists(item.FilePath);
        _proxyState = proxyState;
    }

    public EditorMediaBinItem Item { get; }
    public string Id => Item.Id;
    public string FilePath => Item.FilePath;
    public string DisplayName => Item.DisplayName;
    public EditorClipKind Kind => Item.Kind;
    public bool IsFileAvailable { get; }

    public EditorProxyState ProxyState
    {
        get => _proxyState;
        set
        {
            if (SetProperty(ref _proxyState, value))
            {
                OnPropertyChanged(nameof(ProxyBadgeText));
                OnPropertyChanged(nameof(HasProxyBadge));
            }
        }
    }

    public bool HasProxyBadge => _proxyState is EditorProxyState.Ready or EditorProxyState.Generating or EditorProxyState.Queued;

    public string ProxyBadgeText => _proxyState switch
    {
        EditorProxyState.Ready => "PROXY",
        EditorProxyState.Generating => "PROXY...",
        EditorProxyState.Queued => "QUEUE",
        _ => string.Empty
    };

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
                string codecText = !string.IsNullOrWhiteSpace(Item.VideoCodec) ? $" [{Item.VideoCodec.ToUpperInvariant()}]" : string.Empty;
                return $"{dur} | {Item.Width}x{Item.Height}{fpsText}{codecText}";
            }

            return Item.Kind == EditorClipKind.StillImage
                ? $"Still ({dur})"
                : dur;
        }
    }
}

/// <summary>
/// ViewModel for Module 3: Standalone Multi-Track Video Editor (Stage 3C Live Transitions, Audio Fades &amp; WSOLA).
/// Coordinates the multi-track timeline command engine, real-time FFmpeg.AutoGen + SkiaSharp + NAudio playback,
/// live transitions, per-sample audio fades/crossfades, real-time stereo WSOLA time-stretch,
/// live Inspector scrubbing with single-step Undo coalescing, Auto-Proxy / manual Generate Proxy,
/// J/K/L transport shortcuts, and unified .rkmproj v2.0 persistence.
/// </summary>
public sealed class VideoEditorViewModel : ObservableObject, IDisposable
{
    private readonly EditorTimelineCommandEngine _engine;
    private readonly IEditorFramePreviewService _probeService;
    private readonly EditorProxyService _proxyService;
    private readonly EditorRealtimePlaybackEngine _playbackEngine;
    private readonly Func<VideoEditorSettings> _getEditorSettings;
    private readonly Action<EditorPreviewQuality> _onQuickPreviewQualityChanged;
    private readonly Func<Task> _saveUnifiedProjectAsync;
    private readonly Func<Task> _loadUnifiedProjectAsync;
    private readonly IModule2DialogService _dialogService;
    private readonly Dispatcher _uiDispatcher;

    private readonly RelayCommand _addVideoTrackCommand;
    private readonly RelayCommand _addAudioTrackCommand;
    private readonly RelayCommand _addTextTrackCommand;
    private readonly RelayCommand _addTextClipCommand;
    private readonly AsyncRelayCommand _addMediaFilesCommand;
    private readonly RelayCommand _addSelectedBinItemToTimelineCommand;
    private readonly RelayCommand _generateSelectedProxyCommand;
    private readonly RelayCommand _removeSelectedBinItemCommand;
    private readonly RelayCommand _splitAtPlayheadCommand;
    private readonly RelayCommand _duplicateSelectedClipCommand;
    private readonly RelayCommand _deleteSelectedClipCommand;
    private readonly RelayCommand _undoCommand;
    private readonly RelayCommand _redoCommand;
    private readonly RelayCommand _togglePlayPauseCommand;
    private readonly RelayCommand _stopPlaybackCommand;
    private readonly RelayCommand _jumpToStartCommand;
    private readonly RelayCommand _jumpToEndCommand;
    private readonly RelayCommand _stepBackFrameCommand;
    private readonly RelayCommand _stepForwardFrameCommand;
    private readonly RelayCommand _shuttleReverseCommand;
    private readonly RelayCommand _shuttlePauseCommand;
    private readonly RelayCommand _shuttleForwardCommand;
    private readonly RelayCommand _newTimelineCommand;
    private readonly RelayCommand _applyInspectorChangesCommand;
    private readonly RelayCommand _resetAdjustmentsCommand;
    private readonly RelayCommand _useDefaultTransitionDurationCommand;
    private readonly RelayCommand _applyTransitionToTrackCutsCommand;
    private readonly RelayCommand _clearTrackTransitionsCommand;
    private readonly RelayCommand _audioCrossfadeClipCommand;
    private readonly RelayCommand _audioCrossfadeTrackCommand;
    private readonly AsyncRelayCommand _saveProjectCommand;
    private readonly AsyncRelayCommand _loadProjectCommand;

    private bool _isLoadingInspector;
    private bool _isBusyImporting;
    private bool _isUpdatingPlayheadFromEngine;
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
    private bool _isPlaying;
    private bool _isLooping;
    private double _activeShuttleRate = 1.0;
    private EditorPreviewQuality _quickPreviewQuality;
    private ImageSource? _previewFrameImage;
    private EditorPlaybackTelemetry _lastTelemetry;
    private string _previewOverlayMessage = "Timeline empty — drag media here, click '+ Text', or use 'Send to Video Editor' from Module 2.";
    private string _statusText = "Module 3 Video Editor (Stage 3C): Drag top clip corners for Fades/Transitions, Space to Play/Pause, J/K/L to shuttle, S to split, Ctrl+Z to undo.";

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
    private double _inspectorFadeInSeconds;
    private double _inspectorFadeOutSeconds;
    private EditorFadeCurve _inspectorFadeCurve = EditorFadeCurve.SmoothSCurve;
    private string _inspectorTextContent = string.Empty;
    private string _inspectorTextFontFamily = "Segoe UI";
    private string _inspectorTextFontSizeText = "56";
    private string _inspectorTextColorHex = "#FFFFFF";
    private string _inspectorTextBgColorHex = "#99000000";
    private string _inspectorTextOutlineColorHex = "#000000";
    private double _inspectorTextOutlineThickness = 2.0;
    private bool _inspectorTextBold = true;
    private double _inspectorTextPosX = 0.5;
    private double _inspectorTextPosY = 0.82;
    private double _inspectorBrightness;
    private double _inspectorContrast = 1.0;
    private double _inspectorSaturation = 1.0;
    private double _inspectorExposure;
    private double _inspectorTemperature;
    private double _inspectorTint;
    private double _inspectorScale = 1.0;
    private double _inspectorPositionX;
    private double _inspectorPositionY;
    private double _inspectorRotation;
    private double _inspectorOpacity = 1.0;
    private EditorTransitionKind _inspectorTransitionInKind = EditorTransitionKind.None;
    private double _inspectorTransitionInDuration = 0.4;
    private EditorTransitionKind _inspectorTransitionOutKind = EditorTransitionKind.None;
    private double _inspectorTransitionOutDuration = 0.4;

    public VideoEditorViewModel(
        IEditorFramePreviewService previewService,
        EditorProxyService proxyService,
        EditorRealtimePlaybackEngine playbackEngine,
        Func<VideoEditorSettings> getEditorSettings,
        Action<EditorPreviewQuality> onQuickPreviewQualityChanged,
        Func<Task> saveUnifiedProjectAsync,
        Func<Task> loadUnifiedProjectAsync,
        IModule2DialogService dialogService)
    {
        _probeService = previewService ?? throw new ArgumentNullException(nameof(previewService));
        _proxyService = proxyService ?? throw new ArgumentNullException(nameof(proxyService));
        _playbackEngine = playbackEngine ?? throw new ArgumentNullException(nameof(playbackEngine));
        _getEditorSettings = getEditorSettings ?? throw new ArgumentNullException(nameof(getEditorSettings));
        _onQuickPreviewQualityChanged = onQuickPreviewQualityChanged ?? throw new ArgumentNullException(nameof(onQuickPreviewQualityChanged));
        _saveUnifiedProjectAsync = saveUnifiedProjectAsync ?? throw new ArgumentNullException(nameof(saveUnifiedProjectAsync));
        _loadUnifiedProjectAsync = loadUnifiedProjectAsync ?? throw new ArgumentNullException(nameof(loadUnifiedProjectAsync));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _uiDispatcher = Dispatcher.CurrentDispatcher;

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
        _lastTelemetry = _playbackEngine.BuildTelemetry();

        _playbackEngine.FramePresented += OnEngineFramePresented;
        _playbackEngine.PlayheadTicked += OnEnginePlayheadTicked;
        _playbackEngine.PlaybackStateChanged += OnEnginePlaybackStateChanged;
        _proxyService.ProxyStatusChanged += OnProxyStatusChanged;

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
        AvailableFadeCurves =
        [
            new(EditorFadeCurve.SmoothSCurve, "Smooth S-Curve (Cosine)"),
            new(EditorFadeCurve.EqualPower, "Equal-Power (Constant Volume)"),
            new(EditorFadeCurve.Linear, "Linear Ramp")
        ];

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
        _generateSelectedProxyCommand = new RelayCommand(
            GenerateProxyForSelectedBinItem,
            canExecute: () => SelectedMediaBinItem is { IsFileAvailable: true, Kind: EditorClipKind.Video });
        _removeSelectedBinItemCommand = new RelayCommand(
            RemoveSelectedBinItem,
            canExecute: () => SelectedMediaBinItem is not null);

        _splitAtPlayheadCommand = new RelayCommand(SplitAtPlayhead, canExecute: CanSplitAtPlayhead);
        _duplicateSelectedClipCommand = new RelayCommand(DuplicateSelectedClip, canExecute: () => HasSelectedClip);
        _deleteSelectedClipCommand = new RelayCommand(DeleteSelectedClip, canExecute: () => HasSelectedClip);
        _undoCommand = new RelayCommand(Undo, canExecute: () => _engine.CanUndo);
        _redoCommand = new RelayCommand(Redo, canExecute: () => _engine.CanRedo);
        _togglePlayPauseCommand = new RelayCommand(TogglePlayPause, canExecute: () => HasAnyClips);
        _stopPlaybackCommand = new RelayCommand(StopPlayback, canExecute: () => IsPlaying || _playheadSeconds > 0.0);
        _jumpToStartCommand = new RelayCommand(() => SetPlayheadSeconds(0.0));
        _jumpToEndCommand = new RelayCommand(() => SetPlayheadSeconds(_timelineDocument.TotalDurationSeconds));
        _stepBackFrameCommand = new RelayCommand(() => StepPlayheadByFrames(-1));
        _stepForwardFrameCommand = new RelayCommand(() => StepPlayheadByFrames(1));
        _shuttleReverseCommand = new RelayCommand(ShuttleReverse, canExecute: () => HasAnyClips);
        _shuttlePauseCommand = new RelayCommand(PausePlayback);
        _shuttleForwardCommand = new RelayCommand(ShuttleForward, canExecute: () => HasAnyClips);
        _newTimelineCommand = new RelayCommand(ResetToNewTimeline);
        _applyInspectorChangesCommand = new RelayCommand(ApplyInspectorChanges, canExecute: () => HasSelectedClip);
        _resetAdjustmentsCommand = new RelayCommand(ResetSelectedClipAdjustments, canExecute: () => HasSelectedVideoOrStillClip);
        _useDefaultTransitionDurationCommand = new RelayCommand(UseDefaultTransitionDuration, canExecute: () => HasSelectedTransitionCapableClip);
        _applyTransitionToTrackCutsCommand = new RelayCommand(ApplyTransitionToTrackCuts, canExecute: () => HasSelectedTransitionCapableClip);
        _clearTrackTransitionsCommand = new RelayCommand(ClearTrackTransitions, canExecute: () => HasSelectedTransitionCapableClip);
        _audioCrossfadeClipCommand = new RelayCommand(() => ApplyAudioCrossfade(allTrackCuts: false), canExecute: () => HasSelectedAudioClip);
        _audioCrossfadeTrackCommand = new RelayCommand(() => ApplyAudioCrossfade(allTrackCuts: true), canExecute: () => HasSelectedAudioClip);
        _saveProjectCommand = new AsyncRelayCommand(_saveUnifiedProjectAsync, canExecute: () => !IsBusyImporting);
        _loadProjectCommand = new AsyncRelayCommand(_loadUnifiedProjectAsync, canExecute: () => !IsBusyImporting);
    }

    /// <summary>
    /// Raised whenever Module 3 starts real-time playback so Module 2 players auto-pause cleanly.
    /// </summary>
    public event EventHandler? PlaybackStarted;

    public ObservableCollection<EditorMediaBinItemViewModel> MediaBinItems { get; } = [];

    public IReadOnlyList<VideoResolutionPreset> AvailableResolutions { get; }
    public IReadOnlyList<ReelOrientation> AvailableOrientations { get; }
    public IReadOnlyList<FrameRateOption> AvailableFrameRates { get; }
    public IReadOnlyList<FrameScalingMode> AvailableScalingModes { get; }
    public IReadOnlyList<EditorSettingOption<EditorPreviewQuality>> AvailablePreviewQualities { get; }
    public IReadOnlyList<EditorTransitionKind> AvailableTransitionKinds { get; }
    public IReadOnlyList<EditorSettingOption<EditorFadeCurve>> AvailableFadeCurves { get; }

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
                SyncFromEngine(refreshPreview: true);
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
                SyncFromEngine(refreshPreview: true);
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
                SyncFromEngine(refreshPreview: true);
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
                RequestPreviewFrameRefresh(highQuality: !IsPlaying);
            }
        }
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (SetProperty(ref _isPlaying, value))
            {
                OnPropertyChanged(nameof(PlayPauseButtonText));
                RaiseCommandStates();
            }
        }
    }

    public string PlayPauseButtonText => IsPlaying
        ? (Math.Abs(_activeShuttleRate - 1.0) > 0.05 ? $"⏸ Pause ({_activeShuttleRate:+0.#;-0.#}x)" : "⏸ Pause")
        : "▶ Play";

    public bool IsLooping
    {
        get => _isLooping;
        set
        {
            if (SetProperty(ref _isLooping, value))
            {
                _playbackEngine.IsLooping = value;
            }
        }
    }

    public double PreviewAspectWidth => _timelineDocument.Orientation == ReelOrientation.Landscape16x9 ? 640.0 : 360.0;
    public double PreviewAspectHeight => _timelineDocument.Orientation == ReelOrientation.Landscape16x9 ? 360.0 : 640.0;

    public string PreviewCanvasHint
    {
        get
        {
            (int w, int h) = ReelFormatCatalog.GetTargetDimensions(_timelineDocument.ResolutionPreset, _timelineDocument.Orientation);
            string fps = ReelFormatCatalog.GetFrameRateDisplayName(_timelineDocument.FrameRate);
            EditorPlaybackTelemetry t = _lastTelemetry;

            if (!t.IsNativeEngineReady)
            {
                return $"{w}x{h} @ {fps} | Fallback Mode (Install FFmpeg 8.1 Shared DLLs in Video Editor Settings)";
            }

            string proxyTag = t.IsProxyActive ? " | PROXY" : string.Empty;
            string fpsLive = t.IsPlaying && t.MeasuredFps > 0.1 ? $" | {t.MeasuredFps:0.0} fps" : string.Empty;
            string audioPart = t.IsPlaying ? $" | {t.ActiveAudioBackendLabel}" : string.Empty;
            return $"{w}x{h} @ {fps} | Live: {t.ActiveDecoderLabel} + {t.ActiveSkiaBackendLabel}{proxyTag}{fpsLive}{audioPart}";
        }
    }

    public string? SelectedClipId
    {
        get => _selectedClipId;
        set
        {
            if (!string.Equals(_selectedClipId, value, StringComparison.OrdinalIgnoreCase))
            {
                _engine.CommitLiveClipEdit();
            }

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
    public bool HasSelectedTransitionCapableClip => GetSelectedClip()?.Kind is EditorClipKind.Video or EditorClipKind.StillImage or EditorClipKind.Text;
    public bool HasSelectedAudioCapableClip => GetSelectedClip() is { } c && (c.Kind == EditorClipKind.Audio || c.HasAudioStream);
    public bool HasSelectedAudioClip => GetSelectedClip()?.Kind == EditorClipKind.Audio;
    public double InspectorMaxFadeSeconds => GetSelectedClip() is { } c ? Math.Max(0.1, Math.Round(c.DurationSeconds * 0.5, 2)) : 5.0;
    public bool HasActiveTransitionIn => _inspectorTransitionInKind != EditorTransitionKind.None;
    public bool HasActiveTransitionOut => _inspectorTransitionOutKind != EditorTransitionKind.None;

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

    // --- Inspector Properties (Live Preview + Coalesced Undo) ---
    public string InspectorClipName { get => _inspectorClipName; set => SetProperty(ref _inspectorClipName, value); }
    public string InspectorClipKindLabel { get => _inspectorClipKindLabel; private set => SetProperty(ref _inspectorClipKindLabel, value); }
    public string InspectorSourcePath { get => _inspectorSourcePath; private set => SetProperty(ref _inspectorSourcePath, value); }
    public bool InspectorIsOffline { get => _inspectorIsOffline; private set => SetProperty(ref _inspectorIsOffline, value); }
    public string InspectorStartText { get => _inspectorStartText; set => SetProperty(ref _inspectorStartText, value); }
    public string InspectorDurationText { get => _inspectorDurationText; set => SetProperty(ref _inspectorDurationText, value); }
    public string InspectorSourceRangeText { get => _inspectorSourceRangeText; private set => SetProperty(ref _inspectorSourceRangeText, value); }
    public double InspectorFadeInSeconds
    {
        get => _inspectorFadeInSeconds;
        set { if (SetProperty(ref _inspectorFadeInSeconds, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: true); }
    }

    public double InspectorFadeOutSeconds
    {
        get => _inspectorFadeOutSeconds;
        set { if (SetProperty(ref _inspectorFadeOutSeconds, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: true); }
    }

    public EditorSettingOption<EditorFadeCurve> SelectedInspectorFadeCurveOption
    {
        get => AvailableFadeCurves.FirstOrDefault(c => c.Value == _inspectorFadeCurve) ?? AvailableFadeCurves[0];
        set
        {
            if (value is not null && SetProperty(ref _inspectorFadeCurve, value.Value))
            {
                OnPropertyChanged();
                if (!_isLoadingInspector)
                {
                    ApplyLiveInspectorUpdate(refreshTimelineUi: true);
                    CommitInspectorLiveGesture($"Set audio fade curve to {value.DisplayName}.");
                }
            }
        }
    }

    public EditorTransitionKind InspectorTransitionInKind
    {
        get => _inspectorTransitionInKind;
        set
        {
            if (SetProperty(ref _inspectorTransitionInKind, value))
            {
                OnPropertyChanged(nameof(HasActiveTransitionIn));
                if (!_isLoadingInspector)
                {
                    if (value != EditorTransitionKind.None && _inspectorTransitionInDuration <= 0.05)
                    {
                        _inspectorTransitionInDuration = _getEditorSettings().DefaultTransitionDurationSeconds;
                        OnPropertyChanged(nameof(InspectorTransitionInDuration));
                    }

                    ApplyLiveInspectorUpdate(refreshTimelineUi: true);
                    CommitInspectorLiveGesture($"Set Transition In to {value}.");
                }
            }
        }
    }

    public double InspectorTransitionInDuration
    {
        get => _inspectorTransitionInDuration;
        set
        {
            if (SetProperty(ref _inspectorTransitionInDuration, value) && !_isLoadingInspector)
            {
                ApplyLiveInspectorUpdate(refreshTimelineUi: true);
            }
        }
    }

    public EditorTransitionKind InspectorTransitionOutKind
    {
        get => _inspectorTransitionOutKind;
        set
        {
            if (SetProperty(ref _inspectorTransitionOutKind, value))
            {
                OnPropertyChanged(nameof(HasActiveTransitionOut));
                if (!_isLoadingInspector)
                {
                    if (value != EditorTransitionKind.None && _inspectorTransitionOutDuration <= 0.05)
                    {
                        _inspectorTransitionOutDuration = _getEditorSettings().DefaultTransitionDurationSeconds;
                        OnPropertyChanged(nameof(InspectorTransitionOutDuration));
                    }

                    ApplyLiveInspectorUpdate(refreshTimelineUi: true);
                    CommitInspectorLiveGesture($"Set Transition Out to {value}.");
                }
            }
        }
    }

    public double InspectorTransitionOutDuration
    {
        get => _inspectorTransitionOutDuration;
        set
        {
            if (SetProperty(ref _inspectorTransitionOutDuration, value) && !_isLoadingInspector)
            {
                ApplyLiveInspectorUpdate(refreshTimelineUi: true);
            }
        }
    }

    public double InspectorSpeed
    {
        get => _inspectorSpeed;
        set { if (SetProperty(ref _inspectorSpeed, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: true); }
    }

    public double InspectorVolume
    {
        get => _inspectorVolume;
        set { if (SetProperty(ref _inspectorVolume, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public bool InspectorIsMuted
    {
        get => _inspectorIsMuted;
        set
        {
            if (SetProperty(ref _inspectorIsMuted, value))
            {
                ApplyLiveInspectorUpdate(refreshTimelineUi: true);
                CommitInspectorLiveGesture("Toggled clip mute.");
            }
        }
    }

    public string InspectorTextContent
    {
        get => _inspectorTextContent;
        set { if (SetProperty(ref _inspectorTextContent, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public string InspectorTextFontFamily
    {
        get => _inspectorTextFontFamily;
        set { if (SetProperty(ref _inspectorTextFontFamily, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public string InspectorTextFontSizeText
    {
        get => _inspectorTextFontSizeText;
        set { if (SetProperty(ref _inspectorTextFontSizeText, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public string InspectorTextColorHex
    {
        get => _inspectorTextColorHex;
        set { if (SetProperty(ref _inspectorTextColorHex, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public string InspectorTextBgColorHex
    {
        get => _inspectorTextBgColorHex;
        set { if (SetProperty(ref _inspectorTextBgColorHex, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public string InspectorTextOutlineColorHex
    {
        get => _inspectorTextOutlineColorHex;
        set { if (SetProperty(ref _inspectorTextOutlineColorHex, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public double InspectorTextOutlineThickness
    {
        get => _inspectorTextOutlineThickness;
        set { if (SetProperty(ref _inspectorTextOutlineThickness, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public bool InspectorTextBold
    {
        get => _inspectorTextBold;
        set
        {
            if (SetProperty(ref _inspectorTextBold, value))
            {
                ApplyLiveInspectorUpdate(refreshTimelineUi: false);
                CommitInspectorLiveGesture("Toggled bold text.");
            }
        }
    }

    public double InspectorTextPosX
    {
        get => _inspectorTextPosX;
        set { if (SetProperty(ref _inspectorTextPosX, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public double InspectorTextPosY
    {
        get => _inspectorTextPosY;
        set { if (SetProperty(ref _inspectorTextPosY, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public double InspectorBrightness
    {
        get => _inspectorBrightness;
        set { if (SetProperty(ref _inspectorBrightness, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public double InspectorContrast
    {
        get => _inspectorContrast;
        set { if (SetProperty(ref _inspectorContrast, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public double InspectorSaturation
    {
        get => _inspectorSaturation;
        set { if (SetProperty(ref _inspectorSaturation, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public double InspectorExposure
    {
        get => _inspectorExposure;
        set { if (SetProperty(ref _inspectorExposure, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public double InspectorTemperature
    {
        get => _inspectorTemperature;
        set { if (SetProperty(ref _inspectorTemperature, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public double InspectorTint
    {
        get => _inspectorTint;
        set { if (SetProperty(ref _inspectorTint, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public double InspectorScale
    {
        get => _inspectorScale;
        set { if (SetProperty(ref _inspectorScale, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public double InspectorPositionX
    {
        get => _inspectorPositionX;
        set { if (SetProperty(ref _inspectorPositionX, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public double InspectorPositionY
    {
        get => _inspectorPositionY;
        set { if (SetProperty(ref _inspectorPositionY, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public double InspectorRotation
    {
        get => _inspectorRotation;
        set { if (SetProperty(ref _inspectorRotation, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public double InspectorOpacity
    {
        get => _inspectorOpacity;
        set { if (SetProperty(ref _inspectorOpacity, value)) ApplyLiveInspectorUpdate(refreshTimelineUi: false); }
    }

    public ICommand AddVideoTrackCommand => _addVideoTrackCommand;
    public ICommand AddAudioTrackCommand => _addAudioTrackCommand;
    public ICommand AddTextTrackCommand => _addTextTrackCommand;
    public ICommand AddTextClipCommand => _addTextClipCommand;
    public ICommand AddMediaFilesCommand => _addMediaFilesCommand;
    public ICommand AddSelectedBinItemToTimelineCommand => _addSelectedBinItemToTimelineCommand;
    public ICommand GenerateSelectedProxyCommand => _generateSelectedProxyCommand;
    public ICommand RemoveSelectedBinItemCommand => _removeSelectedBinItemCommand;
    public ICommand SplitAtPlayheadCommand => _splitAtPlayheadCommand;
    public ICommand DuplicateSelectedClipCommand => _duplicateSelectedClipCommand;
    public ICommand DeleteSelectedClipCommand => _deleteSelectedClipCommand;
    public ICommand UndoCommand => _undoCommand;
    public ICommand RedoCommand => _redoCommand;
    public ICommand TogglePlayPauseCommand => _togglePlayPauseCommand;
    public ICommand StopPlaybackCommand => _stopPlaybackCommand;
    public ICommand JumpToStartCommand => _jumpToStartCommand;
    public ICommand JumpToEndCommand => _jumpToEndCommand;
    public ICommand StepBackFrameCommand => _stepBackFrameCommand;
    public ICommand StepForwardFrameCommand => _stepForwardFrameCommand;
    public ICommand ShuttleReverseCommand => _shuttleReverseCommand;
    public ICommand ShuttlePauseCommand => _shuttlePauseCommand;
    public ICommand ShuttleForwardCommand => _shuttleForwardCommand;
    public ICommand NewTimelineCommand => _newTimelineCommand;
    public ICommand ApplyInspectorChangesCommand => _applyInspectorChangesCommand;
    public ICommand ResetAdjustmentsCommand => _resetAdjustmentsCommand;
    public ICommand UseDefaultTransitionDurationCommand => _useDefaultTransitionDurationCommand;
    public ICommand ApplyTransitionToTrackCutsCommand => _applyTransitionToTrackCutsCommand;
    public ICommand ClearTrackTransitionsCommand => _clearTrackTransitionsCommand;
    public ICommand AudioCrossfadeClipCommand => _audioCrossfadeClipCommand;
    public ICommand AudioCrossfadeTrackCommand => _audioCrossfadeTrackCommand;
    public ICommand SaveProjectCommand => _saveProjectCommand;
    public ICommand LoadProjectCommand => _loadProjectCommand;

    /// <summary>
    /// Marks the start of a live slider drag or text edit gesture so Undo coalesces into one snapshot.
    /// </summary>
    public void BeginInspectorLiveGesture()
    {
        if (!_isLoadingInspector && HasSelectedClip)
        {
            _engine.BeginLiveClipEdit();
        }
    }

    /// <summary>
    /// Commits any pending live Inspector edits as a single Undo snapshot when the gesture ends.
    /// </summary>
    public void CommitInspectorLiveGesture(string? summaryMessage = null)
    {
        if (_isLoadingInspector)
        {
            return;
        }

        EditorCommandResult result = _engine.CommitLiveClipEdit(summaryMessage);
        if (result.Succeeded)
        {
            SyncFromEngine(refreshPreview: !IsPlaying);
            StatusText = result.Message;
        }
    }

    /// <summary>
    /// Pauses Module 3 playback cleanly when Module 2 starts playing or when switching tabs.
    /// </summary>
    public void PauseFromExternalPlayer()
    {
        if (IsPlaying)
        {
            _playbackEngine.Pause();
        }
    }

    /// <summary>
    /// Re-initializes the native FFmpeg Shared runtime immediately after DLLs are downloaded in Settings.
    /// </summary>
    public void NotifyNativeRuntimeUpdated()
    {
        FfmpegNativeLoadResult check = _playbackEngine.RefreshNativeRuntimeStatus();
        _lastTelemetry = _playbackEngine.BuildTelemetry();
        OnPropertyChanged(nameof(PreviewCanvasHint));
        if (check.IsReady)
        {
            StatusText = $"Real-time video engine activated: {check.NativeVersionSummary}";
            RequestPreviewFrameRefresh(highQuality: true);
        }
    }

    /// <summary>
    /// Applies updated Video Editor Settings from the Video Editor Settings tab without resetting the timeline.
    /// </summary>
    public void ApplyEditorSettings(VideoEditorSettings settings)
    {
        VideoEditorSettings normalized = VideoEditorSettings.NormalizeOrDefault(settings);
        _engine.SetUndoHistoryLimit(normalized.UndoHistoryLimit);
        _playbackEngine.ApplySettings(normalized);

        if (_quickPreviewQuality != normalized.PreviewQuality)
        {
            _quickPreviewQuality = normalized.PreviewQuality;
            OnPropertyChanged(nameof(SelectedQuickPreviewQuality));
        }

        if (normalized.AutoProxy4KClips)
        {
            TriggerAutoProxiesForDocument(_engine.CurrentDocument);
        }

        _lastTelemetry = _playbackEngine.BuildTelemetry();
        OnPropertyChanged(nameof(PreviewCanvasHint));
        RequestPreviewFrameRefresh(highQuality: !IsPlaying);
    }

    /// <summary>
    /// Returns the current immutable timeline snapshot for embedding into .rkmproj v2.0.
    /// </summary>
    public EditorTimelineDocument? GetDocumentForPersistence()
    {
        _engine.CommitLiveClipEdit();
        if (_timelineDocument.Clips.Count == 0 && _timelineDocument.MediaBin.Count == 0)
        {
            return null;
        }

        return _engine.CurrentDocument;
    }

    /// <summary>
    /// Loads a timeline document from .rkmproj v2.0 or a one-way Module 2 handoff.
    /// </summary>
    public void LoadTimelineDocument(EditorTimelineDocument? document, string statusMessage)
    {
        _playbackEngine.ReleaseMediaHandles();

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

        OnPropertyChanged(nameof(SelectedClipId));
        OnPropertyChanged(nameof(PlayheadSeconds));
        OnPropertyChanged(nameof(PlayheadTimecodeText));
        OnPropertyChanged(nameof(ZoomPixelsPerSecond));
        OnPropertyChanged(nameof(HorizontalOffsetSeconds));
        OnPropertyChanged(nameof(SnapToBeats));
        OnPropertyChanged(nameof(RippleEdit));

        SyncFromEngine(refreshPreview: true);
        if (settings.AutoProxy4KClips)
        {
            TriggerAutoProxiesForDocument(_engine.CurrentDocument);
        }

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
            int autoProxiesQueued = 0;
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
                        () => _probeService.ProbeMediaAsync(normalized, settings.DefaultStillDurationSeconds, CancellationToken.None));

                    binItem = new EditorMediaBinItem(
                        Id: $"bin-{Guid.NewGuid():N}",
                        FilePath: probed.FilePath,
                        DisplayName: Path.GetFileName(probed.FilePath),
                        Kind: probed.Kind,
                        DurationSeconds: probed.DurationSeconds,
                        HasAudioStream: probed.HasAudioStream,
                        Width: probed.Width,
                        Height: probed.Height,
                        Fps: probed.Fps,
                        VideoCodec: probed.VideoCodec);

                    EditorCommandResult binRes = _engine.AddMediaBinItem(binItem);
                    if (binRes.Succeeded)
                    {
                        addedToBin++;
                    }
                }

                if (settings.AutoProxy4KClips && EditorProxyService.ShouldAutoProxy(binItem))
                {
                    if (_proxyService.EnqueueProxyGeneration(binItem.FilePath))
                    {
                        autoProxiesQueued++;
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
            string proxySuffix = autoProxiesQueued > 0 ? $" | Queued {autoProxiesQueued} background 4K/HEVC proxy job(s)." : string.Empty;
            StatusText = (addToTimeline
                ? $"Placed {addedToTimelineCount} clip(s) on timeline ({addedToBin} new in Media Bin{(skippedCount > 0 ? $", {skippedCount} unsupported skipped" : string.Empty)})."
                : $"Added {addedToBin} media item(s) to Editor Media Bin{(skippedCount > 0 ? $" ({skippedCount} unsupported/duplicate skipped)" : string.Empty)}.")
                + proxySuffix;
        }
        finally
        {
            IsBusyImporting = false;
        }
    }

    // --- Transport Controls (Space, Stop, Loop, Home/End, J/K/L) ---
    private void TogglePlayPause()
    {
        if (IsPlaying)
        {
            PausePlayback();
            return;
        }

        StartPlaybackAtRate(1.0);
    }

    private void PausePlayback()
    {
        if (IsPlaying)
        {
            _playbackEngine.Pause();
            StatusText = $"Paused at {PlayheadTimecodeText}.";
        }
    }

    private void StopPlayback()
    {
        _playbackEngine.Stop();
        SetPlayheadSeconds(0.0);
        StatusText = "Stopped playback (00:00:00).";
    }

    private void ShuttleReverse()
    {
        if (!HasAnyClips)
        {
            return;
        }

        double nextRate = !IsPlaying || _activeShuttleRate >= 0.0
            ? -1.0
            : Math.Max(-4.0, _activeShuttleRate * 2.0);
        StartPlaybackAtRate(nextRate);
    }

    private void ShuttleForward()
    {
        if (!HasAnyClips)
        {
            return;
        }

        double nextRate = !IsPlaying || _activeShuttleRate <= 0.0
            ? 1.0
            : Math.Min(4.0, _activeShuttleRate * 2.0);
        StartPlaybackAtRate(nextRate);
    }

    private void StartPlaybackAtRate(double rate)
    {
        _engine.CommitLiveClipEdit();
        PlaybackStarted?.Invoke(this, EventArgs.Empty);

        if (IsPlaying)
        {
            _activeShuttleRate = rate;
            _playbackEngine.SetShuttleRate(_engine.CurrentDocument, _playheadSeconds, rate);
            OnPropertyChanged(nameof(PlayPauseButtonText));
            StatusText = $"Shuttle playback {rate:+0.#;-0.#}x.";
            return;
        }

        bool started = _playbackEngine.StartPlayback(_engine.CurrentDocument, _playheadSeconds, rate);
        if (!started)
        {
            string? fallbackReason = _playbackEngine.FallbackNotice;
            StatusText = !string.IsNullOrWhiteSpace(fallbackReason)
                ? $"Real-time playback unavailable: {fallbackReason}"
                : "Cannot start playback on an empty timeline.";
            return;
        }

        _activeShuttleRate = rate;
        StatusText = Math.Abs(rate - 1.0) < 0.05
            ? "Playing timeline in real time (Space to pause, J/K/L to shuttle)."
            : $"Shuttle playback {rate:+0.#;-0.#}x (K or Space to pause).";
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
        SyncFromEngine(refreshPreview: result.Succeeded);
    }

    public void HandleClipTrimmed(TimelineClipTrimmedEventArgs e)
    {
        double threshold = ComputeSnapThresholdSeconds();
        EditorCommandResult result = e.IsLeftEdge
            ? _engine.TrimClipLeft(e.ClipId, e.NewBoundarySeconds, SnapToBeats, threshold, _playheadSeconds)
            : _engine.TrimClipRight(e.ClipId, e.NewBoundarySeconds, SnapToBeats, threshold, _playheadSeconds, RippleEdit);

        StatusText = result.Message;
        SyncFromEngine(refreshPreview: result.Succeeded);
    }

    public void HandleClipFadeChanged(TimelineClipFadeChangedEventArgs e)
    {
        if (e.IsLivePreview)
        {
            _engine.BeginLiveClipEdit();
            EditorCommandResult liveRes = _engine.SetClipCornerFadeDuration(e.ClipId, e.IsLeftEdge, e.NewDurationSeconds, livePreview: true);
            if (!liveRes.Succeeded)
            {
                return;
            }

            TimelineDocument = _engine.CurrentDocument;
            _playbackEngine.UpdateDocument(_engine.CurrentDocument);
            if (string.Equals(_selectedClipId, e.ClipId, StringComparison.OrdinalIgnoreCase))
            {
                LoadSelectedClipIntoInspector();
            }

            if (!IsPlaying)
            {
                RequestPreviewFrameRefresh(highQuality: false);
            }

            return;
        }

        _engine.BeginLiveClipEdit();
        _engine.SetClipCornerFadeDuration(e.ClipId, e.IsLeftEdge, e.NewDurationSeconds, livePreview: true);
        string label = e.NewDurationSeconds <= 0.02
            ? $"Cleared {(e.IsLeftEdge ? "In" : "Out")} fade/transition."
            : $"Set {(e.IsLeftEdge ? "In" : "Out")} fade/transition to {e.NewDurationSeconds:0.##}s.";
        EditorCommandResult committed = _engine.CommitLiveClipEdit(label);
        if (committed.Succeeded)
        {
            StatusText = committed.Message;
        }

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

    private void GenerateProxyForSelectedBinItem()
    {
        if (SelectedMediaBinItem is not { IsFileAvailable: true, Kind: EditorClipKind.Video } binVm)
        {
            return;
        }

        if (_proxyService.TryGetReadyProxyPath(binVm.FilePath, out _))
        {
            binVm.ProxyState = EditorProxyState.Ready;
            StatusText = $"Lightweight proxy is already ready for '{binVm.DisplayName}'.";
            return;
        }

        bool queued = _proxyService.EnqueueProxyGeneration(binVm.FilePath);
        StatusText = queued
            ? $"Queued background proxy generation for '{binVm.DisplayName}' (stored strictly inside cache\\proxies; original untouched)."
            : $"Proxy for '{binVm.DisplayName}' is already queued or generating.";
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

    private void ApplyLiveInspectorUpdate(bool refreshTimelineUi)
    {
        if (_isLoadingInspector || string.IsNullOrWhiteSpace(_selectedClipId))
        {
            return;
        }

        EditorCommandResult res = _engine.UpdateClipPropertiesLive(_selectedClipId, BuildUpdatedClipFromLiveInspector);
        if (!res.Succeeded)
        {
            return;
        }

        _playbackEngine.UpdateDocument(_engine.CurrentDocument);
        if (refreshTimelineUi)
        {
            TimelineDocument = _engine.CurrentDocument;
            RefreshSelectedClipTimingSummary();
        }

        if (!IsPlaying)
        {
            RequestPreviewFrameRefresh(highQuality: false);
        }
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

        EditorCommandResult result = _engine.UpdateClipProperties(_selectedClipId, clip =>
        {
            EditorClip liveUpdated = BuildUpdatedClipFromLiveInspector(clip);
            return liveUpdated with
            {
                DisplayName = string.IsNullOrWhiteSpace(InspectorClipName) ? clip.DisplayName : InspectorClipName.Trim(),
                TimelineStartSeconds = startSec,
                DurationSeconds = durSec
            };
        });

        if (result.Succeeded)
        {
            StatusText = result.Message;
            SyncFromEngine(refreshPreview: true);
        }
        else if (!string.Equals(result.Message, "No clip properties changed.", StringComparison.Ordinal))
        {
            StatusText = result.Message;
        }
    }

    private EditorClip BuildUpdatedClipFromLiveInspector(EditorClip clip)
    {
        EditorTextOverlay? nextText = clip.TextOverlay;
        if (clip.Kind == EditorClipKind.Text)
        {
            double fontSize = TryParseDecimal(InspectorTextFontSizeText, out double fs) ? Math.Clamp(fs, 8.0, 300.0) : 56.0;
            string safeText = InspectorTextContent ?? string.Empty;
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
                OutlineColorHex: SanitizeHexColor(InspectorTextOutlineColorHex, "#000000"),
                OutlineThickness: Math.Clamp(InspectorTextOutlineThickness, 0.0, 20.0),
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
                Tint: Math.Clamp(InspectorTint, -1.0, 1.0),
                Scale: Math.Clamp(InspectorScale, 0.1, 5.0),
                PositionX: Math.Clamp(InspectorPositionX, -2.0, 2.0),
                PositionY: Math.Clamp(InspectorPositionY, -2.0, 2.0),
                RotationDegrees: Math.Clamp(InspectorRotation, -360.0, 360.0),
                Opacity: Math.Clamp(InspectorOpacity, 0.0, 1.0))
            : clip.Adjustments;

        EditorClipTransition? nextTransIn = clip.Kind is EditorClipKind.Video or EditorClipKind.StillImage or EditorClipKind.Text
            ? (InspectorTransitionInKind == EditorTransitionKind.None
                ? null
                : new EditorClipTransition(
                    InspectorTransitionInKind,
                    Math.Clamp(Math.Round(InspectorTransitionInDuration, 2), VideoEditorSettings.MinTransitionDurationSeconds, VideoEditorSettings.MaxTransitionDurationSeconds)))
            : clip.TransitionIn;

        EditorClipTransition? nextTransOut = clip.Kind is EditorClipKind.Video or EditorClipKind.StillImage or EditorClipKind.Text
            ? (InspectorTransitionOutKind == EditorTransitionKind.None
                ? null
                : new EditorClipTransition(
                    InspectorTransitionOutKind,
                    Math.Clamp(Math.Round(InspectorTransitionOutDuration, 2), VideoEditorSettings.MinTransitionDurationSeconds, VideoEditorSettings.MaxTransitionDurationSeconds)))
            : clip.TransitionOut;

        return clip with
        {
            Speed = InspectorSpeed,
            Volume = InspectorVolume,
            IsMuted = InspectorIsMuted,
            FadeInSeconds = Math.Max(0.0, Math.Round(InspectorFadeInSeconds, 2)),
            FadeOutSeconds = Math.Max(0.0, Math.Round(InspectorFadeOutSeconds, 2)),
            FadeCurve = _inspectorFadeCurve,
            TransitionIn = nextTransIn,
            TransitionOut = nextTransOut,
            TextOverlay = nextText,
            Adjustments = nextAdj
        };
    }

    private void UseDefaultTransitionDuration()
    {
        if (string.IsNullOrWhiteSpace(_selectedClipId))
        {
            return;
        }

        double defaultDur = _getEditorSettings().DefaultTransitionDurationSeconds;
        EditorCommandResult result = _engine.UpdateClipProperties(_selectedClipId, clip =>
        {
            EditorClipTransition? nextIn = clip.EffectiveTransitionIn.Kind != EditorTransitionKind.None
                ? clip.EffectiveTransitionIn with { DurationSeconds = defaultDur }
                : clip.TransitionIn;
            EditorClipTransition? nextOut = clip.EffectiveTransitionOut.Kind != EditorTransitionKind.None
                ? clip.EffectiveTransitionOut with { DurationSeconds = defaultDur }
                : clip.TransitionOut;
            return clip with { TransitionIn = nextIn, TransitionOut = nextOut };
        });

        _inspectorTransitionInDuration = defaultDur;
        _inspectorTransitionOutDuration = defaultDur;
        OnPropertyChanged(nameof(InspectorTransitionInDuration));
        OnPropertyChanged(nameof(InspectorTransitionOutDuration));
        StatusText = result.Succeeded
            ? $"Applied default transition duration ({defaultDur:0.##}s)."
            : $"Default transition duration ready ({defaultDur:0.##}s).";
        SyncFromEngine(refreshPreview: result.Succeeded);
    }

    private void ApplyTransitionToTrackCuts()
    {
        EditorClip? clip = GetSelectedClip();
        if (clip is null)
        {
            return;
        }

        EditorTransitionKind kind = InspectorTransitionInKind != EditorTransitionKind.None
            ? InspectorTransitionInKind
            : (InspectorTransitionOutKind != EditorTransitionKind.None
                ? InspectorTransitionOutKind
                : EditorTransitionKind.Crossfade);

        double duration = InspectorTransitionInKind != EditorTransitionKind.None
            ? InspectorTransitionInDuration
            : (InspectorTransitionOutKind != EditorTransitionKind.None
                ? InspectorTransitionOutDuration
                : _getEditorSettings().DefaultTransitionDurationSeconds);

        EditorCommandResult result = _engine.ApplyTransitionToTrackCuts(clip.TrackId, kind, duration);
        StatusText = result.Message;
        SyncFromEngine(refreshPreview: result.Succeeded);
    }

    private void ClearTrackTransitions()
    {
        EditorClip? clip = GetSelectedClip();
        if (clip is null)
        {
            return;
        }

        EditorCommandResult result = _engine.ClearTrackTransitions(clip.TrackId);
        StatusText = result.Message;
        SyncFromEngine(refreshPreview: result.Succeeded);
    }

    private void ApplyAudioCrossfade(bool allTrackCuts)
    {
        EditorClip? clip = GetSelectedClip();
        if (clip is null || clip.Kind != EditorClipKind.Audio)
        {
            return;
        }

        double defaultDur = _getEditorSettings().DefaultTransitionDurationSeconds;
        EditorCommandResult result = _engine.ApplyAudioCrossfadeOnTrack(
            clip.TrackId,
            defaultDur,
            targetClipId: allTrackCuts ? null : clip.Id);
        StatusText = result.Message;
        SyncFromEngine(refreshPreview: false);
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

            if (!_isUpdatingPlayheadFromEngine)
            {
                _playbackEngine.SeekTo(_engine.CurrentDocument, clamped);
            }
        }
    }

    private void StepPlayheadByFrames(int frameDelta)
    {
        if (IsPlaying)
        {
            _playbackEngine.Pause();
        }

        double fps = ReelFormatCatalog.ToFramesPerSecond(_timelineDocument.FrameRate);
        double stepSec = 1.0 / Math.Max(1.0, fps);
        SetPlayheadSeconds(_playheadSeconds + (frameDelta * stepSec));
    }

    private void SyncFromEngine(bool refreshPreview)
    {
        EditorTimelineDocument doc = _engine.CurrentDocument;
        TimelineDocument = doc;
        _playbackEngine.UpdateDocument(doc);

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

        string? prevBinId = SelectedMediaBinItem?.Id;
        MediaBinItems.Clear();
        foreach (EditorMediaBinItem item in doc.MediaBin)
        {
            EditorProxyState proxyState = item.Kind == EditorClipKind.Video
                ? _proxyService.GetProxyState(item.FilePath)
                : EditorProxyState.None;
            MediaBinItems.Add(new EditorMediaBinItemViewModel(item, proxyState));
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

        if (refreshPreview && !IsPlaying)
        {
            RequestPreviewFrameRefresh(highQuality: true);
        }
    }

    private void TriggerAutoProxiesForDocument(EditorTimelineDocument doc)
    {
        foreach (EditorMediaBinItem item in doc.MediaBin)
        {
            if (EditorProxyService.ShouldAutoProxy(item))
            {
                _proxyService.EnqueueProxyGeneration(item.FilePath);
            }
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
            OnPropertyChanged(nameof(HasSelectedTransitionCapableClip));
            OnPropertyChanged(nameof(HasSelectedAudioCapableClip));
            OnPropertyChanged(nameof(HasSelectedAudioClip));
            OnPropertyChanged(nameof(InspectorMaxFadeSeconds));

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
            InspectorFadeInSeconds = clip.FadeInSeconds;
            InspectorFadeOutSeconds = clip.FadeOutSeconds;
            _inspectorFadeCurve = Enum.IsDefined(clip.FadeCurve) ? clip.FadeCurve : EditorFadeCurve.SmoothSCurve;
            OnPropertyChanged(nameof(SelectedInspectorFadeCurveOption));

            EditorTextOverlay text = clip.EffectiveTextOverlay;
            InspectorTextContent = text.Text;
            InspectorTextFontFamily = text.FontFamily;
            InspectorTextFontSizeText = text.FontSize.ToString("0.#", CultureInfo.InvariantCulture);
            InspectorTextColorHex = text.TextColorHex;
            InspectorTextBgColorHex = text.BackgroundColorHex;
            InspectorTextOutlineColorHex = text.OutlineColorHex;
            InspectorTextOutlineThickness = text.OutlineThickness;
            InspectorTextBold = text.IsBold;
            InspectorTextPosX = text.PositionX;
            InspectorTextPosY = text.PositionY;

            EditorClipAdjustments adj = clip.EffectiveAdjustments;
            InspectorBrightness = adj.Brightness;
            InspectorContrast = adj.Contrast;
            InspectorSaturation = adj.Saturation;
            InspectorExposure = adj.Exposure;
            InspectorTemperature = adj.Temperature;
            InspectorTint = adj.Tint;
            InspectorScale = adj.Scale;
            InspectorPositionX = adj.PositionX;
            InspectorPositionY = adj.PositionY;
            InspectorRotation = adj.RotationDegrees;
            InspectorOpacity = adj.Opacity;

            double defaultTransDur = _getEditorSettings().DefaultTransitionDurationSeconds;
            InspectorTransitionInKind = clip.EffectiveTransitionIn.Kind;
            InspectorTransitionInDuration = clip.EffectiveTransitionIn.Kind != EditorTransitionKind.None
                ? clip.EffectiveTransitionIn.DurationSeconds
                : defaultTransDur;
            InspectorTransitionOutKind = clip.EffectiveTransitionOut.Kind;
            InspectorTransitionOutDuration = clip.EffectiveTransitionOut.Kind != EditorTransitionKind.None
                ? clip.EffectiveTransitionOut.DurationSeconds
                : defaultTransDur;
            OnPropertyChanged(nameof(HasActiveTransitionIn));
            OnPropertyChanged(nameof(HasActiveTransitionOut));
        }
        finally
        {
            _isLoadingInspector = false;
        }
    }

    private void RefreshSelectedClipTimingSummary()
    {
        EditorClip? clip = GetSelectedClip();
        if (clip is null)
        {
            return;
        }

        _isLoadingInspector = true;
        try
        {
            InspectorDurationText = clip.DurationSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            InspectorSourceRangeText = clip.Kind is EditorClipKind.Video or EditorClipKind.Audio
                ? $"Source In: {clip.SourceInSeconds:0.##}s  |  Out: {clip.SourceOutSeconds:0.##}s  |  Total: {clip.SourceTotalDurationSeconds:0.##}s"
                : $"Unbounded duration ({clip.Kind})";
            OnPropertyChanged(nameof(InspectorMaxFadeSeconds));
            InspectorFadeInSeconds = clip.FadeInSeconds;
            InspectorFadeOutSeconds = clip.FadeOutSeconds;
        }
        finally
        {
            _isLoadingInspector = false;
        }
    }

    private void RequestPreviewFrameRefresh(bool highQuality)
    {
        if (_disposed)
        {
            return;
        }

        _playbackEngine.RequestSingleFrameRender(
            _engine.CurrentDocument,
            _playheadSeconds,
            highQuality: highQuality,
            debounceMs: highQuality ? 15 : 0);
    }

    private void OnEngineFramePresented(ImageSource? bitmap, string overlayMessage, EditorPlaybackTelemetry telemetry)
    {
        if (_disposed)
        {
            return;
        }

        PreviewFrameImage = bitmap;
        PreviewOverlayMessage = overlayMessage;
        _lastTelemetry = telemetry;
        OnPropertyChanged(nameof(PreviewCanvasHint));
    }

    private void OnEnginePlayheadTicked(double timelineSeconds)
    {
        if (_disposed)
        {
            return;
        }

        _isUpdatingPlayheadFromEngine = true;
        try
        {
            SetPlayheadSeconds(timelineSeconds);
        }
        finally
        {
            _isUpdatingPlayheadFromEngine = false;
        }
    }

    private void OnEnginePlaybackStateChanged(bool isPlaying, double playbackRate)
    {
        if (_disposed)
        {
            return;
        }

        _activeShuttleRate = playbackRate;
        IsPlaying = isPlaying;
        _lastTelemetry = _playbackEngine.BuildTelemetry();
        OnPropertyChanged(nameof(PlayPauseButtonText));
        OnPropertyChanged(nameof(PreviewCanvasHint));
    }

    private void OnProxyStatusChanged(object? sender, ProxyStatusChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (e.State == EditorProxyState.Ready)
        {
            _playbackEngine.InvalidateSource(e.SourceFilePath);
        }

        _uiDispatcher.BeginInvoke(() =>
        {
            if (_disposed)
            {
                return;
            }

            foreach (EditorMediaBinItemViewModel row in MediaBinItems)
            {
                if (string.Equals(row.FilePath, e.SourceFilePath, StringComparison.OrdinalIgnoreCase))
                {
                    row.ProxyState = e.State;
                }
            }

            StatusText = e.Message;
            if (e.State == EditorProxyState.Ready && !IsPlaying)
            {
                RequestPreviewFrameRefresh(highQuality: true);
            }
        });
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
        _generateSelectedProxyCommand.RaiseCanExecuteChanged();
        _removeSelectedBinItemCommand.RaiseCanExecuteChanged();
        _splitAtPlayheadCommand.RaiseCanExecuteChanged();
        _duplicateSelectedClipCommand.RaiseCanExecuteChanged();
        _deleteSelectedClipCommand.RaiseCanExecuteChanged();
        _undoCommand.RaiseCanExecuteChanged();
        _redoCommand.RaiseCanExecuteChanged();
        _togglePlayPauseCommand.RaiseCanExecuteChanged();
        _stopPlaybackCommand.RaiseCanExecuteChanged();
        _shuttleReverseCommand.RaiseCanExecuteChanged();
        _shuttleForwardCommand.RaiseCanExecuteChanged();
        _applyInspectorChangesCommand.RaiseCanExecuteChanged();
        _resetAdjustmentsCommand.RaiseCanExecuteChanged();
        _useDefaultTransitionDurationCommand.RaiseCanExecuteChanged();
        _applyTransitionToTrackCutsCommand.RaiseCanExecuteChanged();
        _clearTrackTransitionsCommand.RaiseCanExecuteChanged();
        _audioCrossfadeClipCommand.RaiseCanExecuteChanged();
        _audioCrossfadeTrackCommand.RaiseCanExecuteChanged();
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
        _playbackEngine.FramePresented -= OnEngineFramePresented;
        _playbackEngine.PlayheadTicked -= OnEnginePlayheadTicked;
        _playbackEngine.PlaybackStateChanged -= OnEnginePlaybackStateChanged;
        _proxyService.ProxyStatusChanged -= OnProxyStatusChanged;
        _playbackEngine.Dispose();
    }
}
