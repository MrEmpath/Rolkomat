using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using Rollkomat.App.Services;
using Rollkomat.Core.Assembly;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Export;
using Rollkomat.Core.Domain.Scanning;
using Rollkomat.Core.Export;
using Rollkomat.Core.Media;
using Rollkomat.Core.Scanning;
using Rollkomat.Core.Validation;

namespace Rollkomat.App.ViewModels;

/// <summary>
/// Display wrapper for SupportedFrameRate entries in WPF ComboBox bindings.
/// </summary>
public sealed record FrameRateOption(SupportedFrameRate Value, string DisplayName);

/// <summary>
/// Display wrapper for CutCadenceMode entries in WPF ComboBox bindings.
/// </summary>
public sealed record CutCadenceOption(CutCadenceMode Value, string DisplayName);

/// <summary>
/// Display wrapper for ExportFormat entries in WPF ComboBox bindings.
/// </summary>
public sealed record ExportFormatOption(ExportFormat Value, string DisplayName);

/// <summary>
/// Display wrapper for ReelSelectionMode entries in WPF ComboBox bindings.
/// </summary>
public sealed record SelectionModeOption(ReelSelectionMode Value, string DisplayName);

/// <summary>
/// Display wrapper for user-configured Module 2 Variety Presets in WPF ComboBox bindings.
/// </summary>
public sealed record VarietyPresetOption(ReelVarietyLevel Level, string DisplayName, string ParameterSummary);

/// <summary>
/// ViewModel for the Module 2: Reel Builder workspace (Stage 2A &amp; Stage 2B):
/// project configuration, Drag &amp; Drop workspace with grayed-out unanalyzed clips + on-demand scanning,
/// local FFmpeg/C# BPM detection + manual correction, beat-aware AI timeline assembly,
/// Must-include overflow handling, Lock/Unlock/Regenerate/Remove, 540p FFmpeg preview, .rkmproj Save/Load,
/// and VEGAS Pro 19 timeline export (XML, VEGAS Text EDL, CMX 3600 EDL, AAF).
/// </summary>
public sealed class ReelBuilderViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _appSettings;
    private readonly Func<LocalAiUserSettings> _getCurrentAiSettings;
    private readonly Func<VideoScanRequest> _getModule1ScanDefaults;
    private readonly Func<bool> _isExternalBusy;
    private readonly ReelProjectValidator _projectValidator;
    private readonly LocalAiSettingsValidator _aiSettingsValidator;
    private readonly WorkspaceAssetLoader _workspaceLoader;
    private readonly IAudioBpmService _audioBpmService;
    private readonly ReelAssemblyOrchestrator _assemblyOrchestrator;
    private readonly IPreviewRenderService _previewRenderService;
    private readonly ReelProjectStore _projectStore;
    private readonly VideoScannerOrchestrator _scannerOrchestrator;
    private readonly TimelineExportValidator _exportValidator;
    private readonly TimelineExportOrchestrator _exportOrchestrator;
    private readonly IModule2DialogService _dialogService;

    private readonly AsyncRelayCommand _addFilesCommand;
    private readonly AsyncRelayCommand _addFolderCommand;
    private readonly AsyncRelayCommand _analyzeMissingClipsCommand;
    private readonly RelayCommand _removeSelectedAssetCommand;
    private readonly RelayCommand _clearWorkspaceCommand;
    private readonly AsyncRelayCommand _browseAudioCommand;
    private readonly RelayCommand _clearAudioCommand;
    private readonly AsyncRelayCommand _detectBpmCommand;
    private readonly AsyncRelayCommand _generateReelCommand;
    private readonly AsyncRelayCommand _regenerateUnlockedCommand;
    private readonly AsyncRelayCommand _renderPreviewCommand;
    private readonly RelayCommand _cancelOperationCommand;
    private readonly AsyncRelayCommand _saveProjectCommand;
    private readonly AsyncRelayCommand _loadProjectCommand;
    private readonly AsyncRelayCommand _exportTimelineCommand;
    private readonly RelayCommand<TimelineSlotItemViewModel> _removeSlotCommand;
    private readonly RelayCommand _copyStatusCommand;
    private readonly RelayCommand _copyActivityLogCommand;

    private CancellationTokenSource? _operationCts;
    private readonly List<string> _pendingPreviewCleanupDirs = [];
    private readonly HashSet<string> _lastRunAssetPaths = new(StringComparer.OrdinalIgnoreCase);
    private string? _activePreviewTempDir;
    private string? _activePreviewVideoPath;
    private string? _lastDiagnosticReport;
    private double? _probedAudioDurationSeconds;
    private double? _detectedBpmValue;
    private bool _isBusy;
    private bool _disposed;

    // --- Project Configuration ---
    private string _projectName = "MyReel";
    private VideoResolutionPreset _selectedResolution = VideoResolutionPreset.FullHd1080p;
    private ReelOrientation _selectedOrientation = ReelOrientation.Portrait9x16;
    private FrameRateOption _selectedFrameRateOption;
    private FrameScalingMode _selectedScalingMode = FrameScalingMode.FillCenterCrop;
    private ExportFormatOption _selectedExportFormatOption;
    private string _targetDurationText = "35";
    private string _minRepeatGapText = "8";
    private bool _muteOriginalClipAudio = true;

    // --- Audio & Rhythm ---
    private string _audioTrackPath = string.Empty;
    private string _audioStartOffsetText = "0";
    private string _manualBpmText = string.Empty;
    private string _beatOffsetText = "0";
    private CutCadenceOption _selectedCutCadenceOption;

    // --- Iterative Selection & Variety ---
    private SelectionModeOption _selectedSelectionModeOption;
    private VarietyPresetOption _selectedVarietyPresetOption;
    private string _randomSeedInputText = string.Empty;
    private string _lastUsedSeedText = "Auto";

    // --- Prompt, Preview & Status ---
    private string _assemblyPrompt = "Assemble an engaging, sharp reel matching the music rhythm with smooth pacing and dynamic highlights.";
    private bool _autoRenderPreview;
    private double _operationProgressPercent;
    private string _statusText = "Drag & drop clips/images or add folders into the Workspace, configure BPM/prompt, and click 'Generate Reel'.";
    private WorkspaceAssetItemViewModel? _selectedWorkspaceAsset;
    private TimelineSlotItemViewModel? _selectedTimelineSlot;

    public ReelBuilderViewModel(
        AppSettings appSettings,
        Func<LocalAiUserSettings> getCurrentAiSettings,
        Func<VideoScanRequest> getModule1ScanDefaults,
        Func<bool> isExternalBusy,
        ReelProjectValidator projectValidator,
        LocalAiSettingsValidator aiSettingsValidator,
        WorkspaceAssetLoader workspaceLoader,
        IAudioBpmService audioBpmService,
        ReelAssemblyOrchestrator assemblyOrchestrator,
        IPreviewRenderService previewRenderService,
        ReelProjectStore projectStore,
        VideoScannerOrchestrator scannerOrchestrator,
        TimelineExportValidator exportValidator,
        TimelineExportOrchestrator exportOrchestrator,
        IModule2DialogService dialogService)
    {
        _appSettings = appSettings ?? throw new ArgumentNullException(nameof(appSettings));
        _getCurrentAiSettings = getCurrentAiSettings ?? throw new ArgumentNullException(nameof(getCurrentAiSettings));
        _getModule1ScanDefaults = getModule1ScanDefaults ?? throw new ArgumentNullException(nameof(getModule1ScanDefaults));
        _isExternalBusy = isExternalBusy ?? throw new ArgumentNullException(nameof(isExternalBusy));
        _projectValidator = projectValidator ?? throw new ArgumentNullException(nameof(projectValidator));
        _aiSettingsValidator = aiSettingsValidator ?? throw new ArgumentNullException(nameof(aiSettingsValidator));
        _workspaceLoader = workspaceLoader ?? throw new ArgumentNullException(nameof(workspaceLoader));
        _audioBpmService = audioBpmService ?? throw new ArgumentNullException(nameof(audioBpmService));
        _assemblyOrchestrator = assemblyOrchestrator ?? throw new ArgumentNullException(nameof(assemblyOrchestrator));
        _previewRenderService = previewRenderService ?? throw new ArgumentNullException(nameof(previewRenderService));
        _projectStore = projectStore ?? throw new ArgumentNullException(nameof(projectStore));
        _scannerOrchestrator = scannerOrchestrator ?? throw new ArgumentNullException(nameof(scannerOrchestrator));
        _exportValidator = exportValidator ?? throw new ArgumentNullException(nameof(exportValidator));
        _exportOrchestrator = exportOrchestrator ?? throw new ArgumentNullException(nameof(exportOrchestrator));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));

        AvailableFrameRates = Enum.GetValues<SupportedFrameRate>()
            .Select(f => new FrameRateOption(f, ReelFormatCatalog.GetFrameRateDisplayName(f)))
            .ToArray();
        _selectedFrameRateOption = AvailableFrameRates.First(o => o.Value == SupportedFrameRate.Fps30);

        AvailableExportFormats =
        [
            new ExportFormatOption(ExportFormat.VegasTextEdl, ExportFormatCatalog.GetDisplayName(ExportFormat.VegasTextEdl)),
            new ExportFormatOption(ExportFormat.Xml, ExportFormatCatalog.GetDisplayName(ExportFormat.Xml)),
            new ExportFormatOption(ExportFormat.Edl, ExportFormatCatalog.GetDisplayName(ExportFormat.Edl)),
            new ExportFormatOption(ExportFormat.Aaf, ExportFormatCatalog.GetDisplayName(ExportFormat.Aaf))
        ];
        _selectedExportFormatOption = AvailableExportFormats[0];

        AvailableCutCadences = Enum.GetValues<CutCadenceMode>()
            .Select(c => new CutCadenceOption(c, ReelFormatCatalog.GetCadenceDisplayName(c)))
            .ToArray();
        _selectedCutCadenceOption = AvailableCutCadences.First(o => o.Value == CutCadenceMode.AiAdaptive);

        AvailableSelectionModes =
        [
            new SelectionModeOption(ReelSelectionMode.MiniPoolIterative, ReelFormatCatalog.GetSelectionModeDisplayName(ReelSelectionMode.MiniPoolIterative)),
            new SelectionModeOption(ReelSelectionMode.SingleClipIterative, ReelFormatCatalog.GetSelectionModeDisplayName(ReelSelectionMode.SingleClipIterative))
        ];
        _selectedSelectionModeOption = AvailableSelectionModes[0];

        AvailableVarietyPresets = [];
        _selectedVarietyPresetOption = new VarietyPresetOption(
            ReelVarietyLevel.Preset2Balanced,
            "Level 2 - Balanced",
            string.Empty);
        RefreshVarietyPresetOptions(ReelVarietyLevel.Preset2Balanced);

        _addFilesCommand = new AsyncRelayCommand(AddFilesAsync, CanRunWhenIdle, HandleCommandError);
        _addFolderCommand = new AsyncRelayCommand(AddFolderAsync, CanRunWhenIdle, HandleCommandError);
        _analyzeMissingClipsCommand = new AsyncRelayCommand(
            AnalyzeMissingClipsAsync,
            () => CanRunWhenIdle() && UnanalyzedClipCount > 0,
            HandleCommandError);
        _removeSelectedAssetCommand = new RelayCommand(
            RemoveSelectedAsset,
            () => CanRunWhenIdle() && SelectedWorkspaceAsset is not null);
        _clearWorkspaceCommand = new RelayCommand(
            ClearWorkspace,
            () => CanRunWhenIdle() && WorkspaceAssets.Count > 0);

        _browseAudioCommand = new AsyncRelayCommand(BrowseAudioTrackAsync, CanRunWhenIdle, HandleCommandError);
        _clearAudioCommand = new RelayCommand(
            ClearAudioTrack,
            () => CanRunWhenIdle() && !string.IsNullOrWhiteSpace(AudioTrackPath));
        _detectBpmCommand = new AsyncRelayCommand(
            DetectBpmAsync,
            () => CanRunWhenIdle() && !string.IsNullOrWhiteSpace(AudioTrackPath),
            HandleCommandError);

        _generateReelCommand = new AsyncRelayCommand(
            () => RunAssemblyAsync(regenerateUnlockedOnly: false),
            () => CanRunWhenIdle() && ReadyAssetCount > 0,
            HandleCommandError);
        _regenerateUnlockedCommand = new AsyncRelayCommand(
            () => RunAssemblyAsync(regenerateUnlockedOnly: true),
            () => CanRunWhenIdle() && TimelineSlots.Count > 0,
            HandleCommandError);
        _renderPreviewCommand = new AsyncRelayCommand(
            RenderPreviewAsync,
            () => CanRunWhenIdle() && TimelineSlots.Count > 0,
            HandleCommandError);
        _cancelOperationCommand = new RelayCommand(CancelActiveOperation, () => IsBusy);

        _saveProjectCommand = new AsyncRelayCommand(SaveProjectAsync, CanRunWhenIdle, HandleCommandError);
        _loadProjectCommand = new AsyncRelayCommand(LoadProjectAsync, CanRunWhenIdle, HandleCommandError);
        _exportTimelineCommand = new AsyncRelayCommand(
            ExportTimelineAsync,
            () => CanRunWhenIdle() && TimelineSlots.Count > 0,
            HandleCommandError);
        _removeSlotCommand = new RelayCommand<TimelineSlotItemViewModel>(
            RemoveTimelineSlot,
            slot => CanRunWhenIdle() && slot is not null);
        _copyStatusCommand = new RelayCommand(CopyStatusOrDiagnosticReport);
        _copyActivityLogCommand = new RelayCommand(CopyActivityLog, () => ActivityLogEntries.Count > 0);
    }

    /// <summary>
    /// Raised whenever Module 2 enters or exits an async operation so parent ViewModel stays synchronized.
    /// </summary>
    public event EventHandler? BusyStateChanged;

    /// <summary>
    /// Raised immediately before old preview files are deleted so the WPF MediaElement releases its handle.
    /// </summary>
    public event EventHandler? PreviewMediaCleared;

    /// <summary>
    /// Raised once a new temporary preview .mp4 is ready to load into the WPF MediaElement.
    /// </summary>
    public event EventHandler<string>? PreviewMediaReady;

    /// <summary>
    /// Raised when the user clicks a timeline slot row to seek the preview player to that slot's start time.
    /// </summary>
    public event EventHandler<double>? SeekPreviewRequested;

    public ObservableCollection<WorkspaceAssetItemViewModel> WorkspaceAssets { get; } = [];
    public ObservableCollection<TimelineSlotItemViewModel> TimelineSlots { get; } = [];
    public ObservableCollection<string> ActivityLogEntries { get; } = [];

    public IReadOnlyList<VideoResolutionPreset> AvailableResolutions { get; } = Enum.GetValues<VideoResolutionPreset>();
    public IReadOnlyList<ReelOrientation> AvailableOrientations { get; } = Enum.GetValues<ReelOrientation>();
    public IReadOnlyList<FrameRateOption> AvailableFrameRates { get; }
    public IReadOnlyList<FrameScalingMode> AvailableScalingModes { get; } = Enum.GetValues<FrameScalingMode>();
    public IReadOnlyList<ExportFormatOption> AvailableExportFormats { get; }
    public IReadOnlyList<CutCadenceOption> AvailableCutCadences { get; }
    public IReadOnlyList<SelectionModeOption> AvailableSelectionModes { get; }
    public ObservableCollection<VarietyPresetOption> AvailableVarietyPresets { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(IsNotBusy));
                RefreshCommandStates();
                BusyStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public bool IsNotBusy => !IsBusy;

    public string ProjectName
    {
        get => _projectName;
        set => SetProperty(ref _projectName, value);
    }

    public VideoResolutionPreset SelectedResolution
    {
        get => _selectedResolution;
        set => SetProperty(ref _selectedResolution, value);
    }

    public ReelOrientation SelectedOrientation
    {
        get => _selectedOrientation;
        set => SetProperty(ref _selectedOrientation, value);
    }

    public FrameRateOption SelectedFrameRateOption
    {
        get => _selectedFrameRateOption;
        set => SetProperty(ref _selectedFrameRateOption, value);
    }

    public FrameScalingMode SelectedScalingMode
    {
        get => _selectedScalingMode;
        set => SetProperty(ref _selectedScalingMode, value);
    }

    public ExportFormatOption SelectedExportFormatOption
    {
        get => _selectedExportFormatOption;
        set
        {
            if (value is not null && SetProperty(ref _selectedExportFormatOption, value))
            {
                OnPropertyChanged(nameof(SelectedExportFormat));
                OnPropertyChanged(nameof(ExportButtonLabel));
            }
        }
    }

    public ExportFormat SelectedExportFormat => SelectedExportFormatOption.Value;

    public string ExportButtonLabel => SelectedExportFormat switch
    {
        ExportFormat.Xml => "Export XML to VEGAS Pro 19",
        ExportFormat.VegasTextEdl => "Export VEGAS Text EDL (.txt)",
        ExportFormat.Edl => "Export CMX 3600 EDL (.edl)",
        ExportFormat.Aaf => "Export AAF (.aaf)",
        _ => "Export to VEGAS Pro 19"
    };

    public string TargetDurationText
    {
        get => _targetDurationText;
        set => SetProperty(ref _targetDurationText, value);
    }

    public string MinRepeatGapText
    {
        get => _minRepeatGapText;
        set => SetProperty(ref _minRepeatGapText, value);
    }

    public bool MuteOriginalClipAudio
    {
        get => _muteOriginalClipAudio;
        set
        {
            if (SetProperty(ref _muteOriginalClipAudio, value))
            {
                foreach (TimelineSlotItemViewModel slotVm in TimelineSlots)
                {
                    slotVm.UpdateOriginalAudioMuted(value);
                }

                OnPropertyChanged(nameof(TimelineSummaryText));
            }
        }
    }

    public string AudioTrackPath
    {
        get => _audioTrackPath;
        set
        {
            if (SetProperty(ref _audioTrackPath, value))
            {
                _probedAudioDurationSeconds = null;
                _detectedBpmValue = null;
                OnPropertyChanged(nameof(AudioInfoSummary));
                _clearAudioCommand.RaiseCanExecuteChanged();
                _detectBpmCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string AudioStartOffsetText
    {
        get => _audioStartOffsetText;
        set => SetProperty(ref _audioStartOffsetText, value);
    }

    public string ManualBpmText
    {
        get => _manualBpmText;
        set => SetProperty(ref _manualBpmText, value);
    }

    public string BeatOffsetText
    {
        get => _beatOffsetText;
        set => SetProperty(ref _beatOffsetText, value);
    }

    public CutCadenceOption SelectedCutCadenceOption
    {
        get => _selectedCutCadenceOption;
        set => SetProperty(ref _selectedCutCadenceOption, value);
    }

    public SelectionModeOption SelectedSelectionModeOption
    {
        get => _selectedSelectionModeOption;
        set => SetProperty(ref _selectedSelectionModeOption, value);
    }

    public VarietyPresetOption SelectedVarietyPresetOption
    {
        get => _selectedVarietyPresetOption;
        set
        {
            if (value is not null && SetProperty(ref _selectedVarietyPresetOption, value))
            {
                OnPropertyChanged(nameof(ActiveVarietyParametersSummary));
            }
        }
    }

    public string ActiveVarietyParametersSummary =>
        SelectedVarietyPresetOption?.ParameterSummary ?? string.Empty;

    public string RandomSeedInputText
    {
        get => _randomSeedInputText;
        set => SetProperty(ref _randomSeedInputText, value);
    }

    public string LastUsedSeedText
    {
        get => _lastUsedSeedText;
        private set => SetProperty(ref _lastUsedSeedText, value);
    }

    /// <summary>
    /// Synchronizes the Reel Builder variety preset dropdown with the user's configured presets in LM Studio Settings.
    /// </summary>
    public void RefreshVarietyPresetOptions(ReelVarietyLevel? preferredLevel = null)
    {
        ReelVarietyLevel keepLevel = preferredLevel ?? _selectedVarietyPresetOption?.Level ?? ReelVarietyLevel.Preset2Balanced;
        IReadOnlyList<ReelVarietyPreset> presets = _getCurrentAiSettings().EffectiveVarietyPresets;

        AvailableVarietyPresets.Clear();
        foreach (ReelVarietyPreset preset in presets)
        {
            AvailableVarietyPresets.Add(new VarietyPresetOption(
                preset.Level,
                preset.Name,
                preset.FormatParameterSummary()));
        }

        VarietyPresetOption selected = AvailableVarietyPresets.FirstOrDefault(o => o.Level == keepLevel)
                                       ?? AvailableVarietyPresets[0];
        SelectedVarietyPresetOption = selected;
        OnPropertyChanged(nameof(ActiveVarietyParametersSummary));
    }

    public string AudioInfoSummary =>
        string.IsNullOrWhiteSpace(AudioTrackPath)
            ? "No .mp3 track loaded (reel will use target duration & manual/default BPM)."
            : (_probedAudioDurationSeconds.HasValue
                ? $"Track duration: {TimelineSlotItemViewModel.FormatShortTime(_probedAudioDurationSeconds.Value)} ({_probedAudioDurationSeconds.Value:0.##}s)" +
                  (_detectedBpmValue.HasValue ? $"  |  Detected BPM: {_detectedBpmValue.Value:0.#}" : "  |  BPM not detected yet")
                : "Audio track selected (click 'Detect BPM' to analyze locally).");

    public string AssemblyPrompt
    {
        get => _assemblyPrompt;
        set => SetProperty(ref _assemblyPrompt, value);
    }

    public bool AutoRenderPreview
    {
        get => _autoRenderPreview;
        set => SetProperty(ref _autoRenderPreview, value);
    }

    public double OperationProgressPercent
    {
        get => _operationProgressPercent;
        private set => SetProperty(ref _operationProgressPercent, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public WorkspaceAssetItemViewModel? SelectedWorkspaceAsset
    {
        get => _selectedWorkspaceAsset;
        set
        {
            if (SetProperty(ref _selectedWorkspaceAsset, value))
            {
                _removeSelectedAssetCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public TimelineSlotItemViewModel? SelectedTimelineSlot
    {
        get => _selectedTimelineSlot;
        set
        {
            if (SetProperty(ref _selectedTimelineSlot, value) && value is not null)
            {
                SeekPreviewRequested?.Invoke(this, value.TimelineStartSeconds);
            }
        }
    }

    public int ReadyAssetCount => WorkspaceAssets.Count(a => a.IsReady);
    public int UnanalyzedClipCount => WorkspaceAssets.Count(a => a.IsNotAnalyzed);

    public string WorkspaceSummaryText
    {
        get
        {
            int readyVideos = WorkspaceAssets.Count(a => a.IsReady && a.IsVideo);
            int readyImages = WorkspaceAssets.Count(a => a.IsReady && a.IsStillImage);
            int unanalyzed = UnanalyzedClipCount;
            int missing = WorkspaceAssets.Count(a => a.Status == WorkspaceAssetStatus.MissingOnDisk || a.Status == WorkspaceAssetStatus.InvalidSidecar);
            return $"Workspace: {readyVideos} ready video(s), {readyImages} image(s) | {unanalyzed} unanalyzed (grayed-out) | {missing} missing/invalid";
        }
    }

    public string TimelineSummaryText
    {
        get
        {
            if (TimelineSlots.Count == 0)
            {
                return "Timeline: empty (click 'Generate Reel' to build a beat-aligned sequence).";
            }

            double total = TimelineSlots[^1].TimelineEndSeconds;
            int locked = TimelineSlots.Count(s => s.IsLocked);
            int overflow = TimelineSlots.Count(s => s.IsOverflow);
            string audioNote = MuteOriginalClipAudio
                ? "Original clip audio: muted (tracks preserved for VEGAS 19)"
                : "Original clip audio: active";
            return $"Timeline: {TimelineSlots.Count} slot(s) ({locked} locked, {overflow} overflow) | Total: {total:0.##}s | {audioNote}";
        }
    }

    public string? ActivePreviewVideoPath => _activePreviewVideoPath;

    public ICommand AddFilesCommand => _addFilesCommand;
    public ICommand AddFolderCommand => _addFolderCommand;
    public ICommand AnalyzeMissingClipsCommand => _analyzeMissingClipsCommand;
    public ICommand RemoveSelectedAssetCommand => _removeSelectedAssetCommand;
    public ICommand ClearWorkspaceCommand => _clearWorkspaceCommand;
    public ICommand BrowseAudioCommand => _browseAudioCommand;
    public ICommand ClearAudioCommand => _clearAudioCommand;
    public ICommand DetectBpmCommand => _detectBpmCommand;
    public ICommand GenerateReelCommand => _generateReelCommand;
    public ICommand RegenerateUnlockedCommand => _regenerateUnlockedCommand;
    public ICommand RenderPreviewCommand => _renderPreviewCommand;
    public ICommand CancelOperationCommand => _cancelOperationCommand;
    public ICommand SaveProjectCommand => _saveProjectCommand;
    public ICommand LoadProjectCommand => _loadProjectCommand;
    public ICommand ExportTimelineCommand => _exportTimelineCommand;
    public ICommand RemoveSlotCommand => _removeSlotCommand;
    public ICommand CopyStatusCommand => _copyStatusCommand;
    public ICommand CopyActivityLogCommand => _copyActivityLogCommand;

    /// <summary>
    /// Refreshes command enabled states whenever parent busy state (e.g. Module 1 scan) changes.
    /// </summary>
    public void RefreshCommandStates()
    {
        _addFilesCommand.RaiseCanExecuteChanged();
        _addFolderCommand.RaiseCanExecuteChanged();
        _analyzeMissingClipsCommand.RaiseCanExecuteChanged();
        _removeSelectedAssetCommand.RaiseCanExecuteChanged();
        _clearWorkspaceCommand.RaiseCanExecuteChanged();
        _browseAudioCommand.RaiseCanExecuteChanged();
        _clearAudioCommand.RaiseCanExecuteChanged();
        _detectBpmCommand.RaiseCanExecuteChanged();
        _generateReelCommand.RaiseCanExecuteChanged();
        _regenerateUnlockedCommand.RaiseCanExecuteChanged();
        _renderPreviewCommand.RaiseCanExecuteChanged();
        _cancelOperationCommand.RaiseCanExecuteChanged();
        _saveProjectCommand.RaiseCanExecuteChanged();
        _loadProjectCommand.RaiseCanExecuteChanged();
        _exportTimelineCommand.RaiseCanExecuteChanged();
        _removeSlotCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// Imports dropped or selected paths (individual clips, still images, or recursive folders),
    /// deduplicates them, grays out unanalyzed video clips, and prompts for on-demand Module 1 analysis.
    /// </summary>
    public async Task ImportPathsAsync(IReadOnlyList<string> candidatePaths)
    {
        if (!CanRunWhenIdle() || candidatePaths is null || candidatePaths.Count == 0)
        {
            return;
        }

        string[] existingPaths = WorkspaceAssets.Select(a => a.FilePath).ToArray();
        WorkspaceImportResult importResult;

        BeginOperation();
        try
        {
            StatusText = "Inspecting added files/folders (read-only)...";
            importResult = await Task.Run(
                () => _workspaceLoader.ImportPaths(candidatePaths, existingPaths, includeSubfolders: true),
                CancellationToken.None);

            foreach (LoadedWorkspaceAsset loaded in importResult.AddedAssets)
            {
                WorkspaceAssets.Add(new WorkspaceAssetItemViewModel(loaded));
            }

            NotifyWorkspaceChanged();

            string summary =
                $"Added {importResult.AddedAssets.Count} asset(s) ({importResult.UnanalyzedVideoCount} unanalyzed video(s)); " +
                $"skipped {importResult.DuplicateCount} duplicate(s), {importResult.UnsupportedOrSkippedCount} unsupported.";
            StatusText = summary;
            AppendLog($"[WORKSPACE] {summary}");
        }
        finally
        {
            EndOperation();
        }

        if (importResult.UnanalyzedVideoCount > 0)
        {
            LocalAiUserSettings aiSettings = _getCurrentAiSettings();
            ResolvedAiEndpoint m1Endpoint = aiSettings.ResolveModule1Endpoint();
            bool shouldAnalyze = _dialogService.ConfirmAnalyzeMissingClips(
                importResult.UnanalyzedVideoCount,
                m1Endpoint.DisplayLabel,
                m1Endpoint.IsOnline);

            if (shouldAnalyze)
            {
                await AnalyzeMissingClipsAsync();
            }
        }
    }

    private async Task AddFilesAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Add video clips or still images to Workspace (read-only)",
            Multiselect = true,
            Filter = "Supported Media (*.mp4;*.mov;*.mkv;*.avi;*.mts;*.m2ts;*.mxf;*.wmv;*.jpg;*.jpeg;*.png;*.bmp)|" +
                     "*.mp4;*.mov;*.mkv;*.avi;*.mts;*.m2ts;*.mxf;*.wmv;*.jpg;*.jpeg;*.png;*.bmp|" +
                     "Video Clips (*.mp4;*.mov;*.mkv;*.avi;*.mts;*.m2ts;*.mxf;*.wmv)|*.mp4;*.mov;*.mkv;*.avi;*.mts;*.m2ts;*.mxf;*.wmv|" +
                     "Still Images (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp"
        };

        if (dialog.ShowDialog() == true && dialog.FileNames.Length > 0)
        {
            await ImportPathsAsync(dialog.FileNames);
        }
    }

    private async Task AddFolderAsync()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Add folder of video clips / images to Workspace (recursive, read-only)"
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            await ImportPathsAsync([dialog.FolderName]);
        }
    }

    private async Task AnalyzeMissingClipsAsync()
    {
        var unanalyzedRows = WorkspaceAssets
            .Where(a => a.IsNotAnalyzed && File.Exists(a.FilePath))
            .ToList();

        if (unanalyzedRows.Count == 0)
        {
            StatusText = "All video clips in the workspace already have sidecar descriptions.";
            return;
        }

        LocalAiUserSettings aiSettings = _getCurrentAiSettings();
        ValidationResult aiValidation = _aiSettingsValidator.Validate(aiSettings, requireModelId: true);
        if (!aiValidation.IsValid)
        {
            StatusText = "Cannot analyze missing clips — configure Module 1 Preferred Model in LM Studio Settings:\n" +
                         string.Join(Environment.NewLine, aiValidation.Errors.Select(e => $"- {e}"));
            AppendLog("[VALIDATION] Module 1 Preferred Model is required to analyze missing workspace clips.");
            return;
        }

        ResolvedAiEndpoint m1Endpoint = aiSettings.ResolveModule1Endpoint();
        if (m1Endpoint.IsOnline)
        {
            bool proceedOnline = _dialogService.ConfirmOnlineModelUsage(
                "Module 1: On-Demand Clip Analysis",
                m1Endpoint,
                "downscaled temporary JPEG frames (max 1024 px) and your scan prompt (original video files are NEVER uploaded)");
            if (!proceedOnline)
            {
                StatusText = "On-demand clip analysis aborted by user before sending data to online model.";
                AppendLog("[INFO] On-demand analysis aborted at online model confirmation prompt.");
                return;
            }
        }

        VideoScanRequest module1Defaults = _getModule1ScanDefaults();
        string firstDir = Path.GetDirectoryName(unanalyzedRows[0].FilePath) ?? Environment.CurrentDirectory;
        var scanRequest = module1Defaults with
        {
            SourceFolderPath = firstDir,
            ExistingSidecarPolicy = ExistingSidecarPolicy.SkipExisting
        };

        IReadOnlyList<DiscoveredVideoClip> clipsToScan = unanalyzedRows
            .Select(r => new DiscoveredVideoClip(
                VideoFilePath: r.FilePath,
                SidecarFilePath: VideoFileDiscoveryService.GetSidecarPath(r.FilePath),
                HasExistingSidecar: false))
            .ToArray();

        BeginOperation();
        try
        {
            AppendLog($"[SCAN] Starting on-demand Module 1 analysis for {clipsToScan.Count} unanalyzed workspace clip(s) using model '{aiSettings.EffectiveModule1ModelId}'...");
            var progress = new Progress<ScanProgressUpdate>(update =>
            {
                StatusText = update.Message;
                if (update.TotalClips > 0)
                {
                    double clipBase = (double)Math.Max(0, update.CurrentClipIndex - 1) / update.TotalClips;
                    double frameFrac = update.TotalFramesInClip > 0
                        ? (double)update.CurrentFrameIndex / update.TotalFramesInClip
                        : 0.0;
                    OperationProgressPercent = Math.Round(Math.Clamp(clipBase + frameFrac / update.TotalClips, 0.0, 1.0) * 100.0, 1);
                }

                string tag = update.IsError ? "[ERROR]" : (update.IsWarning ? "[WARN]" : "[SCAN]");
                AppendLog($"{tag} {update.Message}");
            });

            ScanBatchSummary summary = await Task.Run(
                () => _scannerOrchestrator.ScanSpecificClipsAsync(
                    scanRequest,
                    clipsToScan,
                    aiSettings,
                    progress,
                    _operationCts!.Token),
                CancellationToken.None);

            // Re-hydrate analyzed rows in place so completed clips become active immediately.
            foreach (WorkspaceAssetItemViewModel row in unanalyzedRows)
            {
                LoadedWorkspaceAsset refreshed = _workspaceLoader.HydrateAsset(row.ToWorkspaceAsset());
                row.RefreshFromLoaded(refreshed);
            }

            NotifyWorkspaceChanged();
            OperationProgressPercent = summary.WasCancelled ? OperationProgressPercent : 100.0;
            StatusText = summary.WasCancelled
                ? $"On-demand analysis cancelled. Analyzed: {summary.ProcessedCount}, Failed: {summary.FailedCount}."
                : $"On-demand analysis complete. Analyzed: {summary.ProcessedCount}/{summary.TotalDiscovered}, Failed: {summary.FailedCount}.";
            AppendLog($"[SCAN] {StatusText}");
        }
        finally
        {
            EndOperation();
        }
    }

    private void RemoveSelectedAsset()
    {
        if (SelectedWorkspaceAsset is null)
        {
            return;
        }

        string name = SelectedWorkspaceAsset.FileName;
        WorkspaceAssets.Remove(SelectedWorkspaceAsset);
        SelectedWorkspaceAsset = null;
        NotifyWorkspaceChanged();
        StatusText = $"Removed '{name}' from Workspace (original file on disk untouched).";
    }

    private void ClearWorkspace()
    {
        WorkspaceAssets.Clear();
        SelectedWorkspaceAsset = null;
        NotifyWorkspaceChanged();
        StatusText = "Workspace cleared (all source files on disk remain untouched).";
    }

    private async Task BrowseAudioTrackAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select MP3 music track (read-only)",
            Filter = "MP3 Audio (*.mp3)|*.mp3"
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        AudioTrackPath = dialog.FileName;
        _detectedBpmValue = null;
        _probedAudioDurationSeconds = null;

        ValidationResult audioValidation = _projectValidator.ValidateAudioTrackForAnalysis(AudioTrackPath);
        if (!audioValidation.IsValid)
        {
            StatusText = string.Join(" ", audioValidation.Errors);
            OnPropertyChanged(nameof(AudioInfoSummary));
            return;
        }

        BeginOperation();
        try
        {
            StatusText = "Inspecting .mp3 duration (read-only)...";
            double duration = await Task.Run(
                () => _audioBpmService.ProbeAudioDurationAsync(AudioTrackPath, _operationCts!.Token),
                CancellationToken.None);

            _probedAudioDurationSeconds = duration;
            OnPropertyChanged(nameof(AudioInfoSummary));
            StatusText = $"Loaded '{Path.GetFileName(AudioTrackPath)}' ({duration:0.##}s). Click 'Detect BPM' or enter BPM manually.";
            AppendLog($"[AUDIO] Loaded '{Path.GetFileName(AudioTrackPath)}' ({duration:0.##}s).");
        }
        catch (OperationCanceledException) when (_operationCts?.IsCancellationRequested == true)
        {
            StatusText = "Audio probe cancelled.";
        }
        finally
        {
            EndOperation();
        }
    }

    private void ClearAudioTrack()
    {
        AudioTrackPath = string.Empty;
        _probedAudioDurationSeconds = null;
        _detectedBpmValue = null;
        OnPropertyChanged(nameof(AudioInfoSummary));
        StatusText = "Audio track removed from project (original .mp3 untouched).";
    }

    private async Task DetectBpmAsync()
    {
        ValidationResult audioValidation = _projectValidator.ValidateAudioTrackForAnalysis(AudioTrackPath);
        if (!audioValidation.IsValid)
        {
            StatusText = string.Join(" ", audioValidation.Errors);
            return;
        }

        if (!TryParseDecimalInput(AudioStartOffsetText, out double audioStart) || audioStart < 0.0)
        {
            StatusText = "Audio start offset must be a non-negative number (seconds).";
            return;
        }

        BeginOperation();
        try
        {
            OperationProgressPercent = 25.0;
            StatusText = "Analyzing .mp3 tempo locally via FFmpeg PCM pipe...";
            AppendLog($"[BPM] Detecting BPM for '{Path.GetFileName(AudioTrackPath)}' starting at {audioStart:0.##}s...");

            AudioBpmDetectionResult result = await Task.Run(
                () => _audioBpmService.DetectBpmAsync(AudioTrackPath, audioStart, 45.0, _operationCts!.Token),
                CancellationToken.None);

            _probedAudioDurationSeconds = result.AudioDurationSeconds;
            _detectedBpmValue = result.DetectedBpm;
            ManualBpmText = result.DetectedBpm.ToString("0.#", CultureInfo.InvariantCulture);
            BeatOffsetText = result.SuggestedBeatOffsetSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            OnPropertyChanged(nameof(AudioInfoSummary));

            OperationProgressPercent = 100.0;
            StatusText = $"Detected {result.DetectedBpm:0.#} BPM (beat offset {result.SuggestedBeatOffsetSeconds:0.###}s, confidence {result.Confidence:0.00}). You can adjust BPM manually at any time.";
            AppendLog($"[BPM] {StatusText}");
        }
        catch (OperationCanceledException) when (_operationCts?.IsCancellationRequested == true)
        {
            StatusText = "BPM detection cancelled.";
            AppendLog("[BPM] Cancelled by user.");
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task RunAssemblyAsync(bool regenerateUnlockedOnly)
    {
        if (!TryBuildAssemblyRequest(regenerateUnlockedOnly, allowOverflow: false, out ReelAssemblyRequest? request, out string error))
        {
            StatusText = error;
            return;
        }

        LocalAiUserSettings aiSettings = _getCurrentAiSettings();
        ValidationResult aiValidation = _aiSettingsValidator.Validate(aiSettings, requireModelId: false, requireModule2ModelId: true);
        if (!aiValidation.IsValid)
        {
            StatusText = "LM Studio settings incomplete for Module 2:\n" +
                         string.Join(Environment.NewLine, aiValidation.Errors.Select(e => $"- {e}"));
            AppendLog("[VALIDATION] Configure a Module 2 (or Module 1 fallback) model in LM Studio Settings.");
            return;
        }

        ResolvedAiEndpoint m2Endpoint = aiSettings.ResolveModule2Endpoint();
        if (m2Endpoint.IsOnline)
        {
            string opName = regenerateUnlockedOnly ? "Module 2: Regenerate Unlocked Slots" : "Module 2: Generate Reel";
            bool proceedOnline = _dialogService.ConfirmOnlineModelUsage(
                opName,
                m2Endpoint,
                "text clip descriptions (.rollkomat.json metadata) and your reel editorial prompt (no video or audio files are uploaded)");
            if (!proceedOnline)
            {
                StatusText = $"{opName} aborted by user before sending data to online model.";
                AppendLog($"[INFO] {opName} aborted at online model confirmation prompt.");
                return;
            }
        }

        // Pre-flight checks & user confirmations for full timeline generation.
        bool allowOverflow = false;
        if (!regenerateUnlockedOnly)
        {
            int lockedCount = TimelineSlots.Count(s => s.IsLocked);
            if (lockedCount > 0 && !_dialogService.ConfirmResetLockedSlots(lockedCount))
            {
                StatusText = "Generation cancelled (existing locked slots preserved).";
                return;
            }

            ReelCapacityAnalysis capacity = BeatGridCalculator.AnalyzeCapacity(request!);
            if (capacity.HasMustIncludeOverflow)
            {
                bool proceedOverflow = _dialogService.ConfirmMustIncludeOverflow(
                    capacity.MustIncludeCount,
                    capacity.NormalSlotCount,
                    request!.TargetDurationSeconds);

                if (!proceedOverflow)
                {
                    StatusText = "Generation cancelled due to Must-include overflow. Uncheck extra files or increase target duration.";
                    return;
                }

                allowOverflow = true;
            }

            if (capacity.HasShortClipConflictForFixedCadence && !string.IsNullOrWhiteSpace(capacity.AdvisoryMessage))
            {
                bool proceedShort = _dialogService.ConfirmYesNo(
                    "Long Beat Cadence Warning",
                    $"{capacity.AdvisoryMessage}\n\nContinue anyway (clips will clamp to their actual length)?");
                if (!proceedShort)
                {
                    StatusText = "Generation cancelled so you can adjust cut cadence.";
                    return;
                }
            }

            if (!string.IsNullOrWhiteSpace(request!.AudioTrackPath) && _probedAudioDurationSeconds.HasValue)
            {
                double remainingAudio = Math.Max(0.0, _probedAudioDurationSeconds.Value - request.AudioStartOffsetSeconds);
                if (remainingAudio < request.TargetDurationSeconds - 0.25)
                {
                    bool proceedShortAudio = _dialogService.ConfirmYesNo(
                        "Audio Track Shorter Than Reel",
                        $"After Audio Start ({request.AudioStartOffsetSeconds:0.##}s), only {remainingAudio:0.##}s of audio remains in '{Path.GetFileName(request.AudioTrackPath)}', " +
                        $"which is shorter than your Target Duration ({request.TargetDurationSeconds:0.##}s).\n\n" +
                        $"Continue with trailing silence at the end of the reel?");
                    if (!proceedShortAudio)
                    {
                        StatusText = $"Cancelled. Tip: set Target Duration to {Math.Floor(remainingAudio):0}s or lower Audio Start.";
                        return;
                    }
                }
            }
        }

        ReelAssemblyRequest finalRequest = request! with { AllowMustIncludeOverflow = allowOverflow };

        BeginOperation();
        _lastDiagnosticReport = null;
        bool shouldAutoRender = false;
        try
        {
            string modeLabel = regenerateUnlockedOnly ? "Regenerate Unlocked" : "Generate Reel";
            AppendLog($"[AI] Starting '{modeLabel}' ({SelectedSelectionModeOption.DisplayName}, {SelectedVarietyPresetOption.DisplayName}) via Module 2 model '{aiSettings.EffectiveModule2ModelId}'...");

            var progress = new Progress<ReelOperationProgress>(update =>
            {
                OperationProgressPercent = update.Percent;
                StatusText = update.Message;
                string tag = update.IsError ? "[ERROR]" : (update.IsWarning ? "[WARN]" : "[AI]");
                AppendLog($"{tag} {update.Message}");
            });

            ReelAssemblyResult result = await Task.Run(
                () => _assemblyOrchestrator.AssembleReelAsync(
                    finalRequest,
                    aiSettings,
                    progress,
                    _operationCts!.Token),
                CancellationToken.None);

            ApplyTimelineSlots(result.Slots);
            LastUsedSeedText = result.SeedUsed > 0
                ? result.SeedUsed.ToString(CultureInfo.InvariantCulture)
                : "Auto";

            _lastRunAssetPaths.Clear();
            foreach (TimelineSlot slot in result.Slots)
            {
                _lastRunAssetPaths.Add(Path.GetFullPath(slot.AssetFilePath.Trim()));
            }

            foreach (string warning in result.Warnings)
            {
                AppendLog($"[WARN] {warning}");
            }

            _lastDiagnosticReport = result.DiagnosticReport;

            int defectCount = result.Defects?.Count ?? 0;
            if (defectCount > 0 && !string.IsNullOrWhiteSpace(result.DiagnosticReport))
            {
                StatusText =
                    $"Timeline generated ({result.Slots.Count} slots, Seed: {LastUsedSeedText}) using '{result.ModelUsed}', " +
                    $"with {defectCount} defective/problematic file(s) auto-substituted.\n{result.DiagnosticReport}";
            }
            else
            {
                StatusText = result.Warnings.Count > 0
                    ? $"Timeline generated ({result.Slots.Count} slots, Seed: {LastUsedSeedText}) using '{result.ModelUsed}' with {result.Warnings.Count} note(s). See activity log."
                    : $"Timeline generated ({result.Slots.Count} slots, Seed: {LastUsedSeedText}) using '{result.ModelUsed}'. Click 'Render Preview' to watch.";
            }

            shouldAutoRender = AutoRenderPreview && result.Slots.Count > 0;
        }
        catch (ReelAssemblyFaultException faultEx)
        {
            _lastDiagnosticReport = faultEx.FullDiagnosticReport;
            StatusText = $"{faultEx.Message}\n{faultEx.FullDiagnosticReport}";
            AppendLog($"[ERROR] {faultEx.Message}");
            foreach (AssemblyDefectRecord defect in faultEx.Defects)
            {
                AppendLog($"[DEFECT] {defect.ToDiagnosticLine()}");
            }
        }
        catch (OperationCanceledException) when (_operationCts?.IsCancellationRequested == true)
        {
            StatusText = "Reel generation cancelled by user.";
            AppendLog("[CANCEL] Reel generation cancelled.");
        }
        finally
        {
            EndOperation();
        }

        if (shouldAutoRender)
        {
            await RenderPreviewAsync();
        }
    }

    private async Task RenderPreviewAsync()
    {
        if (TimelineSlots.Count == 0)
        {
            StatusText = "Generate a timeline first before rendering a preview.";
            return;
        }

        if (!TryParseDecimalInput(AudioStartOffsetText, out double audioStart) || audioStart < 0.0)
        {
            StatusText = "Audio start offset must be a valid non-negative number (seconds) before rendering preview.";
            return;
        }

        // Validate syntax/settings first; per-slot disk/FFmpeg errors are handled inside the bounded recovery loop below.
        var initialRequest = new PreviewRenderRequest(
            Orientation: SelectedOrientation,
            FrameRate: SelectedFrameRateOption.Value,
            ScalingMode: SelectedScalingMode,
            MuteOriginalClipAudio: MuteOriginalClipAudio,
            AudioTrackPath: string.IsNullOrWhiteSpace(AudioTrackPath) ? null : AudioTrackPath.Trim(),
            AudioStartOffsetSeconds: audioStart,
            TimelineSlots: TimelineSlots.Select(s => s.Slot).ToArray());

        ValidationResult previewValidation = _projectValidator.ValidatePreviewRequest(initialRequest, requireExistingPaths: false);
        if (!previewValidation.IsValid)
        {
            StatusText = "Cannot render preview:\n" + string.Join(Environment.NewLine, previewValidation.Errors.Select(e => $"- {e}"));
            return;
        }

        if (!string.IsNullOrWhiteSpace(initialRequest.AudioTrackPath) && !File.Exists(initialRequest.AudioTrackPath))
        {
            string audioErr = $"Cannot render preview: audio track file not found on disk: '{initialRequest.AudioTrackPath}'.";
            _lastDiagnosticReport = audioErr;
            StatusText = audioErr;
            AppendLog($"[ERROR] {audioErr}");
            return;
        }

        // Release any active WPF MediaElement file handle before removing previous temporary preview files.
        ClearActivePreviewMedia();

        BeginOperation();
        _lastDiagnosticReport = null;
        try
        {
            const int maxAutoSubstitutions = 5;
            var excludedDefectivePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var previewDefects = new List<AssemblyDefectRecord>();
            var substitutionRng = new Random();
            double minRepeatGap = TryParseDecimalInput(MinRepeatGapText, out double parsedGap) && parsedGap >= 0.0
                ? parsedGap
                : 8.0;

            PreviewRenderResult? result = null;
            for (int attempt = 0; attempt <= maxAutoSubstitutions; attempt++)
            {
                IReadOnlyList<TimelineSlot> currentSlots = TimelineSlots.Select(s => s.Slot).ToArray();
                var renderRequest = initialRequest with { TimelineSlots = currentSlots };

                AppendLog($"[PREVIEW] Rendering lightweight 540p temporary preview for {currentSlots.Count} slot(s) (source media read-only)...");
                var progress = new Progress<ReelOperationProgress>(update =>
                {
                    OperationProgressPercent = update.Percent;
                    StatusText = update.Message;
                });

                try
                {
                    result = await Task.Run(
                        () => _previewRenderService.RenderPreviewAsync(renderRequest, progress, _operationCts!.Token),
                        CancellationToken.None);
                    break;
                }
                catch (PreviewSlotRenderException slotEx)
                {
                    string normalizedFailedPath = Path.GetFullPath(slotEx.AssetFilePath.Trim());
                    bool isMustInclude = WorkspaceAssets.Any(a =>
                        a.IsMustInclude &&
                        string.Equals(Path.GetFullPath(a.FilePath.Trim()), normalizedFailedPath, StringComparison.OrdinalIgnoreCase));

                    // HARD RULE: Must-include or Locked defective files MUST abort rendering with a full copyable report.
                    if (slotEx.IsLocked || isMustInclude)
                    {
                        var fatalDefect = new AssemblyDefectRecord(
                            Stage: $"Preview Render Slot #{slotEx.SlotIndex}",
                            AssetDisplayName: slotEx.AssetDisplayName,
                            AssetFilePath: normalizedFailedPath,
                            IsMustInclude: isMustInclude,
                            IsLocked: slotEx.IsLocked,
                            Reason: slotEx.FfmpegError,
                            WasAutoSubstituted: false);
                        previewDefects.Add(fatalDefect);

                        string report = BuildPreviewDiagnosticReport(previewDefects);
                        _lastDiagnosticReport = report;
                        StatusText = $"Preview render aborted: required/locked file '{slotEx.AssetDisplayName}' failed.\n{report}";
                        AppendLog($"[ERROR] {fatalDefect.ToDiagnosticLine()}");
                        return;
                    }

                    excludedDefectivePaths.Add(normalizedFailedPath);

                    if (attempt >= maxAutoSubstitutions)
                    {
                        var exhaustedDefect = new AssemblyDefectRecord(
                            Stage: $"Preview Render Slot #{slotEx.SlotIndex}",
                            AssetDisplayName: slotEx.AssetDisplayName,
                            AssetFilePath: normalizedFailedPath,
                            IsMustInclude: false,
                            IsLocked: false,
                            Reason: slotEx.FfmpegError,
                            WasAutoSubstituted: false);
                        previewDefects.Add(exhaustedDefect);

                        string report = BuildPreviewDiagnosticReport(previewDefects);
                        _lastDiagnosticReport = report;
                        StatusText = $"Preview render aborted after {maxAutoSubstitutions} auto-substitutions.\n{report}";
                        AppendLog($"[ERROR] {exhaustedDefect.ToDiagnosticLine()}");
                        return;
                    }

                    // Automatically draw a healthy, already-scanned substitute clip from Workspace without prompting.
                    TimelineSlot? replacementSlot = TryBuildPreviewSubstituteSlot(
                        slotEx.SlotIndex,
                        currentSlots,
                        excludedDefectivePaths,
                        minRepeatGap,
                        substitutionRng);

                    if (replacementSlot is null)
                    {
                        var noSubDefect = new AssemblyDefectRecord(
                            Stage: $"Preview Render Slot #{slotEx.SlotIndex}",
                            AssetDisplayName: slotEx.AssetDisplayName,
                            AssetFilePath: normalizedFailedPath,
                            IsMustInclude: false,
                            IsLocked: false,
                            Reason: $"{slotEx.FfmpegError} (No healthy scanned substitute clip available in Workspace.)",
                            WasAutoSubstituted: false);
                        previewDefects.Add(noSubDefect);

                        string report = BuildPreviewDiagnosticReport(previewDefects);
                        _lastDiagnosticReport = report;
                        StatusText = $"Preview render aborted: '{slotEx.AssetDisplayName}' failed and no healthy substitute exists.\n{report}";
                        AppendLog($"[ERROR] {noSubDefect.ToDiagnosticLine()}");
                        return;
                    }

                    var subDefect = new AssemblyDefectRecord(
                        Stage: $"Preview Render Slot #{slotEx.SlotIndex}",
                        AssetDisplayName: slotEx.AssetDisplayName,
                        AssetFilePath: normalizedFailedPath,
                        IsMustInclude: false,
                        IsLocked: false,
                        Reason: slotEx.FfmpegError,
                        WasAutoSubstituted: true,
                        SubstitutedWithDisplayName: replacementSlot.AssetDisplayName);
                    previewDefects.Add(subDefect);
                    AppendLog($"[WARN] {subDefect.ToDiagnosticLine()}");

                    var updatedList = currentSlots.ToList();
                    int replaceIdx = updatedList.FindIndex(s => s.SlotIndex == slotEx.SlotIndex);
                    if (replaceIdx >= 0)
                    {
                        updatedList[replaceIdx] = replacementSlot;
                        ApplyTimelineSlots(updatedList);
                    }

                    StatusText = $"Defective file '{slotEx.AssetDisplayName}' auto-substituted with '{replacementSlot.AssetDisplayName}'. Resuming preview render...";
                }
            }

            if (result is null)
            {
                return;
            }

            _activePreviewTempDir = result.TempDirectoryPath;
            _activePreviewVideoPath = result.PreviewVideoPath;
            OnPropertyChanged(nameof(ActivePreviewVideoPath));

            PreviewMediaReady?.Invoke(this, result.PreviewVideoPath);
            if (previewDefects.Count > 0)
            {
                string report = BuildPreviewDiagnosticReport(previewDefects);
                _lastDiagnosticReport = report;
                StatusText = $"Preview ready ({result.TotalDurationSeconds:0.##}s) with {previewDefects.Count} defective file(s) auto-substituted.\n{report}";
            }
            else
            {
                StatusText = $"Preview ready ({result.TotalDurationSeconds:0.##}s). Click any timeline slot row to jump directly to that shot.";
            }

            AppendLog($"[PREVIEW] Temporary preview ready ({result.TotalDurationSeconds:0.##}s).");
        }
        catch (OperationCanceledException) when (_operationCts?.IsCancellationRequested == true)
        {
            StatusText = "Preview render cancelled. Temporary files cleaned up.";
            AppendLog("[CANCEL] Preview render cancelled.");
        }
        finally
        {
            EndOperation();
        }
    }

    private void RemoveTimelineSlot(TimelineSlotItemViewModel? slotVm)
    {
        if (slotVm is null || !TimelineSlots.Contains(slotVm))
        {
            return;
        }

        string removedName = slotVm.AssetDisplayName;
        int removedIdx = slotVm.SlotIndex;

        var remaining = TimelineSlots
            .Where(s => !ReferenceEquals(s, slotVm))
            .Select(s => s.Slot)
            .ToArray();

        double fps = ReelFormatCatalog.ToFramesPerSecond(SelectedFrameRateOption.Value);
        double targetDuration = TryParseDecimalInput(TargetDurationText, out double parsedDuration) && parsedDuration > 0
            ? parsedDuration
            : 35.0;

        IReadOnlyList<TimelineSlot> recalculated = BeatGridCalculator.RecalculateContiguousTimeline(
            remaining,
            fps,
            targetDuration);

        ApplyTimelineSlots(recalculated);
        StatusText = $"Removed slot #{removedIdx} ('{removedName}'). Timeline updated ({recalculated.Count} slots) — re-render preview to see changes.";
        AppendLog($"[TIMELINE] Manually removed slot #{removedIdx} ('{removedName}').");
    }

    private async Task SaveProjectAsync()
    {
        if (!TryBuildProjectDocument(out ReelProjectDocument? document, out string error))
        {
            StatusText = error;
            return;
        }

        string defaultDir = ReelProjectStore.GetDefaultProjectsDirectory(_appSettings);
        Directory.CreateDirectory(defaultDir);

        string safeBaseName = string.IsNullOrWhiteSpace(ProjectName) ? "MyReel" : ProjectName.Trim();
        var dialog = new SaveFileDialog
        {
            Title = "Save Rollkomat Reel Project (.rkmproj — kept separate from video sidecars)",
            InitialDirectory = defaultDir,
            FileName = $"{safeBaseName}{ReelProjectValidator.ProjectFileExtension}",
            Filter = "Rollkomat Reel Project (*.rkmproj)|*.rkmproj",
            DefaultExt = ReelProjectValidator.ProjectFileExtension
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        await _projectStore.SaveAsync(dialog.FileName, document!, CancellationToken.None);
        StatusText = $"Saved reel project to '{dialog.FileName}'.";
        AppendLog($"[PROJECT] Saved '{dialog.FileName}'.");
    }

    private async Task LoadProjectAsync()
    {
        string defaultDir = ReelProjectStore.GetDefaultProjectsDirectory(_appSettings);
        var dialog = new OpenFileDialog
        {
            Title = "Load Rollkomat Reel Project (.rkmproj)",
            InitialDirectory = Directory.Exists(defaultDir) ? defaultDir : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Filter = "Rollkomat Reel Project (*.rkmproj)|*.rkmproj"
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        BeginOperation();
        try
        {
            StatusText = $"Loading project '{Path.GetFileName(dialog.FileName)}'...";
            ReelProjectDocument doc = await _projectStore.LoadAsync(dialog.FileName, _operationCts!.Token);

            // Hydrate workspace assets off the UI thread and deduplicate normalized paths defensively.
            IReadOnlyList<LoadedWorkspaceAsset> hydratedAssets = await Task.Run(() =>
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var list = new List<LoadedWorkspaceAsset>(doc.WorkspaceAssets.Count);
                foreach (WorkspaceAsset asset in doc.WorkspaceAssets)
                {
                    string normalized = Path.GetFullPath(asset.FilePath.Trim());
                    if (seen.Add(normalized))
                    {
                        list.Add(_workspaceLoader.HydrateAsset(asset with { FilePath = normalized }));
                    }
                }

                return (IReadOnlyList<LoadedWorkspaceAsset>)list;
            }, _operationCts.Token);

            double? probedAudioDuration = null;
            if (!string.IsNullOrWhiteSpace(doc.AudioTrackPath) && File.Exists(doc.AudioTrackPath))
            {
                try
                {
                    probedAudioDuration = await Task.Run(
                        () => _audioBpmService.ProbeAudioDurationAsync(doc.AudioTrackPath, _operationCts.Token),
                        CancellationToken.None);
                }
                catch (OperationCanceledException) when (_operationCts.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Non-fatal on project load; user can re-probe or reselect audio.
                }
            }

            ClearActivePreviewMedia();

            ProjectName = doc.ProjectName;
            SelectedResolution = doc.ResolutionPreset;
            SelectedOrientation = doc.Orientation;
            SelectedFrameRateOption = AvailableFrameRates.FirstOrDefault(f => f.Value == doc.FrameRate) ?? AvailableFrameRates[4];
            SelectedScalingMode = doc.ScalingMode;
            SelectedExportFormatOption = AvailableExportFormats.FirstOrDefault(e => e.Value == doc.ExportFormat) ?? AvailableExportFormats[0];
            TargetDurationText = doc.TargetDurationSeconds.ToString("0.##", CultureInfo.InvariantCulture);
            MinRepeatGapText = doc.MinRepeatGapSeconds.ToString("0.##", CultureInfo.InvariantCulture);
            MuteOriginalClipAudio = doc.MuteOriginalClipAudio;
            AudioTrackPath = doc.AudioTrackPath ?? string.Empty;
            AudioStartOffsetText = doc.AudioStartOffsetSeconds.ToString("0.##", CultureInfo.InvariantCulture);
            _detectedBpmValue = doc.DetectedBpm;
            _probedAudioDurationSeconds = probedAudioDuration;
            ManualBpmText = (doc.ManualBpm ?? doc.DetectedBpm)?.ToString("0.#", CultureInfo.InvariantCulture) ?? string.Empty;
            BeatOffsetText = doc.BeatOffsetSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            SelectedCutCadenceOption = AvailableCutCadences.FirstOrDefault(c => c.Value == doc.CutCadence) ?? AvailableCutCadences[0];
            AssemblyPrompt = doc.AssemblyPrompt;

            WorkspaceAssets.Clear();
            foreach (LoadedWorkspaceAsset hydrated in hydratedAssets)
            {
                WorkspaceAssets.Add(new WorkspaceAssetItemViewModel(hydrated));
            }

            NotifyWorkspaceChanged();
            ApplyTimelineSlots(doc.TimelineSlots);

            OnPropertyChanged(nameof(AudioInfoSummary));
            OperationProgressPercent = 100.0;
            StatusText = $"Loaded project '{doc.ProjectName}' ({WorkspaceAssets.Count} workspace asset(s), {TimelineSlots.Count} timeline slot(s)).";
            AppendLog($"[PROJECT] Loaded '{dialog.FileName}'.");
        }
        catch (OperationCanceledException) when (_operationCts?.IsCancellationRequested == true)
        {
            StatusText = "Project load cancelled.";
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task ExportTimelineAsync()
    {
        if (TimelineSlots.Count == 0)
        {
            StatusText = "Generate a timeline first before exporting for VEGAS Pro 19.";
            return;
        }

        if (!TryParseDecimalInput(AudioStartOffsetText, out double audioStart) || audioStart < 0.0)
        {
            StatusText = "Audio start offset must be a valid non-negative number (seconds) before exporting.";
            return;
        }

        bool includeOverflow = true;
        int overflowCount = TimelineSlots.Count(s => s.IsOverflow);
        if (overflowCount > 0)
        {
            OverflowExportChoice choice = _dialogService.PromptOverflowExportChoice(overflowCount, TimelineSlots.Count);
            if (choice == OverflowExportChoice.Cancel)
            {
                StatusText = "Timeline export cancelled by user.";
                return;
            }

            includeOverflow = choice == OverflowExportChoice.ExportAll;
            if (!includeOverflow && overflowCount >= TimelineSlots.Count)
            {
                StatusText = "Cannot skip [Overflow] slots because all slots on the timeline are marked [Overflow].";
                return;
            }
        }

        ExportFormat format = SelectedExportFormat;
        string defaultDir = TimelineExportValidator.GetDefaultExportsDirectory(_appSettings);
        Directory.CreateDirectory(defaultDir);

        var saveDialog = new SaveFileDialog
        {
            Title = $"Export VEGAS Pro 19 Timeline ({ExportFormatCatalog.GetDisplayName(format)})",
            InitialDirectory = defaultDir,
            FileName = ExportFormatCatalog.GetSuggestedFileName(ProjectName, format),
            Filter = ExportFormatCatalog.GetSaveDialogFilter(format),
            DefaultExt = ExportFormatCatalog.GetFileExtension(format)
        };

        if (saveDialog.ShowDialog() != true || string.IsNullOrWhiteSpace(saveDialog.FileName))
        {
            return;
        }

        IReadOnlyList<TimelineSlot> slots = TimelineSlots.Select(s => s.Slot).ToArray();
        var request = new TimelineExportRequest(
            ProjectName: ProjectName,
            Format: format,
            OutputFilePath: saveDialog.FileName,
            ResolutionPreset: SelectedResolution,
            Orientation: SelectedOrientation,
            FrameRate: SelectedFrameRateOption.Value,
            MuteOriginalClipAudio: MuteOriginalClipAudio,
            AudioTrackPath: string.IsNullOrWhiteSpace(AudioTrackPath) ? null : AudioTrackPath.Trim(),
            AudioStartOffsetSeconds: audioStart,
            TimelineSlots: slots,
            IncludeOverflowSlots: includeOverflow);

        ValidationResult validation = _exportValidator.Validate(request, requireExistingSourceFiles: true);
        if (!validation.IsValid)
        {
            StatusText = "Cannot export timeline:\n" + string.Join(Environment.NewLine, validation.Errors.Select(e => $"- {e}"));
            AppendLog("[EXPORT-VALIDATION] " + string.Join(" | ", validation.Errors));
            return;
        }

        BeginOperation();
        TimelineExportResult? exportResult = null;
        try
        {
            AppendLog($"[EXPORT] Starting {format} export to '{saveDialog.FileName}' (source media strictly read-only)...");
            var progress = new Progress<ReelOperationProgress>(update =>
            {
                OperationProgressPercent = update.Percent;
                StatusText = update.Message;
            });

            exportResult = await Task.Run(
                () => _exportOrchestrator.ExportAsync(request, progress, _operationCts!.Token),
                CancellationToken.None);

            StatusText = exportResult.SummaryMessage;
            AppendLog($"[EXPORT] {exportResult.SummaryMessage}");
            foreach (string warn in exportResult.Warnings)
            {
                AppendLog($"[EXPORT-NOTE] {warn}");
            }
        }
        catch (OperationCanceledException) when (_operationCts?.IsCancellationRequested == true)
        {
            StatusText = "Timeline export cancelled by user.";
            AppendLog("[CANCEL] Timeline export cancelled.");
        }
        finally
        {
            EndOperation();
        }

        if (exportResult is not null)
        {
            _dialogService.ShowExportSummary(exportResult);
        }
    }

    private void CancelActiveOperation()
    {
        if (_operationCts is { IsCancellationRequested: false })
        {
            StatusText = "Cancelling active Module 2 operation...";
            AppendLog("[CANCEL] Cancellation requested by user...");
            _operationCts.Cancel();
        }
    }

    private bool TryBuildAssemblyRequest(
        bool regenerateUnlockedOnly,
        bool allowOverflow,
        out ReelAssemblyRequest? request,
        out string error)
    {
        request = null;

        if (!TryParseDecimalInput(TargetDurationText, out double targetDuration))
        {
            error = "Target reel duration must be a valid number (3-600 seconds).";
            return false;
        }

        if (!TryParseDecimalInput(MinRepeatGapText, out double minRepeatGap))
        {
            error = "Minimum clip repeat gap must be a valid number (0-300 seconds).";
            return false;
        }

        if (!TryParseDecimalInput(AudioStartOffsetText, out double audioStart))
        {
            error = "Audio start offset must be a valid number (seconds, >= 0).";
            return false;
        }

        if (!TryParseDecimalInput(BeatOffsetText, out double beatOffset))
        {
            error = "Beat offset must be a valid number (0-60 seconds).";
            return false;
        }

        double? effectiveBpm = _detectedBpmValue;
        if (!string.IsNullOrWhiteSpace(ManualBpmText))
        {
            if (!TryParseDecimalInput(ManualBpmText, out double parsedBpm))
            {
                error = "Manual BPM must be a valid number (30-300).";
                return false;
            }

            effectiveBpm = parsedBpm;
        }

        WorkspaceAssetItemViewModel? invalidStill = WorkspaceAssets.FirstOrDefault(a => a.IsStillImage && !a.HasValidStillDuration);
        if (invalidStill is not null)
        {
            error = $"Still image '{invalidStill.FileName}' has an invalid duration ('{invalidStill.StillDurationText}'). Enter a value between {ReelProjectValidator.MinStillDurationSeconds:0.#} and {ReelProjectValidator.MaxStillDurationSeconds:0} seconds.";
            return false;
        }

        int? parsedSeed = null;
        if (!string.IsNullOrWhiteSpace(RandomSeedInputText))
        {
            if (!int.TryParse(RandomSeedInputText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int seedVal) || seedVal <= 0)
            {
                error = "Random Seed must be a positive integer (or leave blank for automatic random seed).";
                return false;
            }

            parsedSeed = seedVal;
        }

        IReadOnlyList<LoadedWorkspaceAsset> allWorkspaceAssets = WorkspaceAssets
            .Select(a => a.ToLoadedWorkspaceAsset())
            .ToArray();

        IReadOnlyList<LoadedWorkspaceAsset> readyAssets = allWorkspaceAssets
            .Where(a => a.Status == WorkspaceAssetStatus.Ready)
            .ToArray();

        IReadOnlyList<TimelineSlot>? existingSlots = regenerateUnlockedOnly
            ? TimelineSlots.Select(s => s.Slot).ToArray()
            : null;

        var candidate = new ReelAssemblyRequest(
            ProjectName: ProjectName,
            ResolutionPreset: SelectedResolution,
            Orientation: SelectedOrientation,
            FrameRate: SelectedFrameRateOption.Value,
            ScalingMode: SelectedScalingMode,
            ExportFormat: SelectedExportFormat,
            TargetDurationSeconds: targetDuration,
            MinRepeatGapSeconds: minRepeatGap,
            MuteOriginalClipAudio: MuteOriginalClipAudio,
            AudioTrackPath: string.IsNullOrWhiteSpace(AudioTrackPath) ? null : AudioTrackPath.Trim(),
            AudioStartOffsetSeconds: audioStart,
            EffectiveBpm: effectiveBpm,
            BeatOffsetSeconds: beatOffset,
            CutCadence: SelectedCutCadenceOption.Value,
            AssemblyPrompt: AssemblyPrompt,
            ReadyAssets: readyAssets,
            ExistingSlots: existingSlots,
            RegenerateUnlockedOnly: regenerateUnlockedOnly,
            AllowMustIncludeOverflow: allowOverflow,
            SelectionMode: SelectedSelectionModeOption.Value,
            VarietyLevel: SelectedVarietyPresetOption.Level,
            RandomSeed: parsedSeed,
            PreviouslyUsedAssetPaths: _lastRunAssetPaths.Count > 0 ? _lastRunAssetPaths.ToHashSet(StringComparer.OrdinalIgnoreCase) : null,
            AllWorkspaceAssets: allWorkspaceAssets);

        // Validate syntax, ranges, enums, and path safety here; disk existence & sidecar health are verified
        // inside ReelAssemblyOrchestrator so optional defective files are logged and auto-substituted.
        ValidationResult validation = _projectValidator.ValidateAssemblyRequest(candidate, requireExistingPaths: false);
        if (!validation.IsValid)
        {
            error = "Invalid project settings:\n" + string.Join(Environment.NewLine, validation.Errors.Select(e => $"- {e}"));
            return false;
        }

        request = candidate;
        error = string.Empty;
        return true;
    }

    private bool TryBuildProjectDocument(out ReelProjectDocument? document, out string error)
    {
        document = null;

        if (!TryParseDecimalInput(TargetDurationText, out double targetDuration))
        {
            error = "Target reel duration must be a valid number (3-600 seconds).";
            return false;
        }

        if (!TryParseDecimalInput(MinRepeatGapText, out double minRepeatGap))
        {
            error = "Minimum clip repeat gap must be a valid number (0-300 seconds).";
            return false;
        }

        if (!TryParseDecimalInput(AudioStartOffsetText, out double audioStart))
        {
            error = "Audio start offset must be a valid number (>= 0).";
            return false;
        }

        if (!TryParseDecimalInput(BeatOffsetText, out double beatOffset))
        {
            error = "Beat offset must be a valid number (0-60 seconds).";
            return false;
        }

        double? manualBpm = null;
        if (!string.IsNullOrWhiteSpace(ManualBpmText))
        {
            if (!TryParseDecimalInput(ManualBpmText, out double parsedBpm))
            {
                error = "Manual BPM must be a valid number (30-300).";
                return false;
            }

            manualBpm = parsedBpm;
        }

        WorkspaceAssetItemViewModel? invalidStill = WorkspaceAssets.FirstOrDefault(a => a.IsStillImage && !a.HasValidStillDuration);
        if (invalidStill is not null)
        {
            error = $"Still image '{invalidStill.FileName}' has an invalid duration ('{invalidStill.StillDurationText}'). Enter a value between {ReelProjectValidator.MinStillDurationSeconds:0.#} and {ReelProjectValidator.MaxStillDurationSeconds:0} seconds.";
            return false;
        }

        var candidate = new ReelProjectDocument(
            SchemaVersion: ReelProjectDocument.CurrentSchemaVersion,
            SavedAtUtc: DateTimeOffset.UtcNow,
            ProjectName: ProjectName?.Trim() ?? string.Empty,
            ResolutionPreset: SelectedResolution,
            Orientation: SelectedOrientation,
            FrameRate: SelectedFrameRateOption.Value,
            ScalingMode: SelectedScalingMode,
            ExportFormat: SelectedExportFormat,
            TargetDurationSeconds: targetDuration,
            MinRepeatGapSeconds: minRepeatGap,
            MuteOriginalClipAudio: MuteOriginalClipAudio,
            AudioTrackPath: string.IsNullOrWhiteSpace(AudioTrackPath) ? null : AudioTrackPath.Trim(),
            AudioStartOffsetSeconds: audioStart,
            DetectedBpm: _detectedBpmValue,
            ManualBpm: manualBpm,
            BeatOffsetSeconds: beatOffset,
            CutCadence: SelectedCutCadenceOption.Value,
            AssemblyPrompt: AssemblyPrompt ?? string.Empty,
            WorkspaceAssets: WorkspaceAssets.Select(a => a.ToWorkspaceAsset()).ToArray(),
            TimelineSlots: TimelineSlots.Select(s => s.Slot).ToArray());

        ValidationResult validation = _projectValidator.ValidateProjectDocument(candidate);
        if (!validation.IsValid)
        {
            error = "Cannot save project:\n" + string.Join(Environment.NewLine, validation.Errors.Select(e => $"- {e}"));
            return false;
        }

        document = candidate;
        error = string.Empty;
        return true;
    }

    private void ApplyTimelineSlots(IReadOnlyList<TimelineSlot> slots)
    {
        TimelineSlots.Clear();
        foreach (TimelineSlot slot in slots)
        {
            TimelineSlots.Add(new TimelineSlotItemViewModel(slot, onLockChanged: () =>
            {
                OnPropertyChanged(nameof(TimelineSummaryText));
                _regenerateUnlockedCommand.RaiseCanExecuteChanged();
            }));
        }

        OnPropertyChanged(nameof(TimelineSummaryText));
        RefreshCommandStates();
    }

    private void NotifyWorkspaceChanged()
    {
        OnPropertyChanged(nameof(ReadyAssetCount));
        OnPropertyChanged(nameof(UnanalyzedClipCount));
        OnPropertyChanged(nameof(WorkspaceSummaryText));
        RefreshCommandStates();
    }

    private bool CanRunWhenIdle() => !IsBusy && !_isExternalBusy();

    private void BeginOperation()
    {
        _operationCts?.Dispose();
        _operationCts = new CancellationTokenSource();
        OperationProgressPercent = 0.0;
        IsBusy = true;
    }

    private void EndOperation()
    {
        IsBusy = false;
        _operationCts?.Dispose();
        _operationCts = null;
    }

    private void HandleCommandError(Exception ex)
    {
        _lastDiagnosticReport = ex.Message;
        StatusText = $"Error: {ex.Message}";
        AppendLog($"[ERROR] {ex.Message}");
    }

    private void CopyStatusOrDiagnosticReport()
    {
        string textToCopy = !string.IsNullOrWhiteSpace(_lastDiagnosticReport)
            ? _lastDiagnosticReport
            : (StatusText ?? string.Empty);

        if (string.IsNullOrWhiteSpace(textToCopy))
        {
            return;
        }

        try
        {
            Clipboard.SetText(textToCopy);
            AppendLog("[UI] Copied status/diagnostic report to clipboard.");
        }
        catch (Exception ex)
        {
            AppendLog($"[WARN] Could not copy to clipboard: {ex.Message}");
        }
    }

    private void CopyActivityLog()
    {
        if (ActivityLogEntries.Count == 0)
        {
            return;
        }

        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, ActivityLogEntries));
            AppendLog("[UI] Copied Module 2 activity log to clipboard.");
        }
        catch (Exception ex)
        {
            AppendLog($"[WARN] Could not copy activity log to clipboard: {ex.Message}");
        }
    }

    private TimelineSlot? TryBuildPreviewSubstituteSlot(
        int failedSlotIndex,
        IReadOnlyList<TimelineSlot> currentSlots,
        HashSet<string> excludedPaths,
        double minRepeatGapSeconds,
        Random rng)
    {
        int slotIdx = -1;
        for (int i = 0; i < currentSlots.Count; i++)
        {
            if (currentSlots[i].SlotIndex == failedSlotIndex)
            {
                slotIdx = i;
                break;
            }
        }

        if (slotIdx < 0)
        {
            return null;
        }

        TimelineSlot failedSlot = currentSlots[slotIdx];
        List<LoadedWorkspaceAsset> candidates = WorkspaceAssets
            .Where(a => a.IsReady)
            .Select(a => a.ToLoadedWorkspaceAsset())
            .Where(a => !excludedPaths.Contains(Path.GetFullPath(a.Asset.FilePath.Trim())) && File.Exists(a.Asset.FilePath))
            .ToList();

        if (candidates.Count == 0)
        {
            return null;
        }

        for (int i = candidates.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (candidates[i], candidates[j]) = (candidates[j], candidates[i]);
        }

        LoadedWorkspaceAsset chosen = candidates.FirstOrDefault(
            a => !ReelAssemblyOrchestrator.ViolatesRepeatGap(currentSlots, slotIdx, a.Asset.FilePath, minRepeatGapSeconds))
            ?? candidates[0];

        double slotDuration = Math.Max(0.15, failedSlot.DurationSeconds);
        double sourceIn = 0.0;
        double sourceOut = Math.Round(slotDuration, 3);

        if (chosen.Asset.Kind == WorkspaceAssetKind.Video)
        {
            double clipDuration = Math.Max(0.15, chosen.DurationSeconds);
            double effectiveSpan = Math.Min(slotDuration, clipDuration);
            double maxStart = Math.Max(0.0, clipDuration - effectiveSpan);
            sourceIn = maxStart > 0.05 ? Math.Round(rng.NextDouble() * maxStart, 3) : 0.0;
            sourceOut = Math.Round(Math.Min(clipDuration, sourceIn + effectiveSpan), 3);
        }

        return failedSlot with
        {
            AssetFilePath = chosen.Asset.FilePath,
            AssetDisplayName = chosen.DisplayName,
            AssetKind = chosen.Asset.Kind,
            SourceInSeconds = sourceIn,
            SourceOutSeconds = sourceOut,
            AiRationale = $"Auto-substituted '{chosen.DisplayName}' after '{failedSlot.AssetDisplayName}' failed preview rendering."
        };
    }

    private static string BuildPreviewDiagnosticReport(IReadOnlyList<AssemblyDefectRecord> defects)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== Rollkomat Preview Render Diagnostic Report ===");
        for (int i = 0; i < defects.Count; i++)
        {
            sb.AppendLine($"{i + 1}. {defects[i].ToDiagnosticLine()}");
        }

        return sb.ToString().TrimEnd();
    }

    private void AppendLog(string line)
    {
        ActivityLogEntries.Add($"{DateTime.Now:HH:mm:ss} {line}");
        while (ActivityLogEntries.Count > 200)
        {
            ActivityLogEntries.RemoveAt(0);
        }

        _copyActivityLogCommand.RaiseCanExecuteChanged();
    }

    private void ClearActivePreviewMedia()
    {
        PreviewMediaCleared?.Invoke(this, EventArgs.Empty);

        if (!string.IsNullOrWhiteSpace(_activePreviewTempDir))
        {
            if (!FfmpegPreviewRenderService.SafeDeleteDirectory(_activePreviewTempDir))
            {
                _pendingPreviewCleanupDirs.Add(_activePreviewTempDir);
            }

            _activePreviewTempDir = null;
        }

        // Retry deleting any previously locked temp preview folders now that handles have had time to release.
        for (int i = _pendingPreviewCleanupDirs.Count - 1; i >= 0; i--)
        {
            if (FfmpegPreviewRenderService.SafeDeleteDirectory(_pendingPreviewCleanupDirs[i]))
            {
                _pendingPreviewCleanupDirs.RemoveAt(i);
            }
        }

        _activePreviewVideoPath = null;
        OnPropertyChanged(nameof(ActivePreviewVideoPath));
    }

    private static bool TryParseDecimalInput(string? rawInput, out double value)
    {
        value = 0.0;
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return false;
        }

        string normalized = rawInput.Trim();
        if (normalized.Contains(',') && !normalized.Contains('.'))
        {
            normalized = normalized.Replace(',', '.');
        }

        const NumberStyles strictStyle = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        return double.TryParse(normalized, strictStyle, CultureInfo.InvariantCulture, out value) &&
               double.IsFinite(value);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _operationCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore during shutdown.
        }

        _operationCts?.Dispose();
        _operationCts = null;
        ClearActivePreviewMedia();
    }
}
