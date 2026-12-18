using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using Rollkomat.App.Services;
using Rollkomat.App.Themes;
using Rollkomat.Core.Ai;
using Rollkomat.Core.Assembly;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Editor;
using Rollkomat.Core.Domain.Export;
using Rollkomat.Core.Domain.Scanning;
using Rollkomat.Core.Editor;
using Rollkomat.Core.Export;
using Rollkomat.Core.Media;
using Rollkomat.Core.Scanning;
using Rollkomat.Core.Validation;

namespace Rollkomat.App.ViewModels;

/// <summary>
/// Main WPF ViewModel coordinating Module 1 (Local AI Video Scanner), Module 2 (Reel Builder via child ViewModel),
/// LM Studio dual preferred models, Bearer Token settings, and editable Master Skill prompts without blocking the UI thread.
/// </summary>
public sealed class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly LocalAiSettingsStore _aiSettingsStore;
    private readonly LocalAiSettingsValidator _aiSettingsValidator;
    private readonly VideoScanValidator _scanValidator;
    private readonly VideoFileDiscoveryService _discoveryService;
    private readonly ILocalAiClient _aiClient;
    private readonly VideoScannerOrchestrator _scannerOrchestrator;
    private readonly IExistingSidecarDialogService _existingSidecarDialogService;
    private readonly IModule2DialogService _dialogService;
    private readonly AafTimelineExporter _aafTimelineExporter;
    private readonly IEditorFramePreviewService _editorFramePreviewService;
    private readonly EditorProxyService _editorProxyService;
    private readonly EditorRealtimePlaybackEngine _editorPlaybackEngine;

    private readonly AsyncRelayCommand _testConnectionCommand;
    private readonly AsyncRelayCommand _refreshAllModelsCommand;
    private readonly AsyncRelayCommand _checkAafEnvironmentCommand;
    private readonly RelayCommand _saveAiSettingsCommand;
    private readonly RelayCommand _clearBearerTokenCommand;
    private readonly RelayCommand _addNetworkModelCommand;
    private readonly RelayCommand _resetFrameMasterPromptCommand;
    private readonly RelayCommand _resetSummaryMasterPromptCommand;
    private readonly RelayCommand _resetAssemblyMasterPromptCommand;
    private readonly RelayCommand _resetVarietyPresetsCommand;
    private readonly AsyncRelayCommand _startScanCommand;
    private readonly RelayCommand _cancelScanCommand;

    private readonly List<LocalAiModelInfo> _localDiscoveredModels = [];

    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _refreshCts;
    private bool _isUpdatingPresetFields;
    private bool _isRebuildingModelChoices;
    private bool _disposed;

    // --- LM Studio & Network AI Settings & Master Prompts ---
    private string _localAiBaseUrl;
    private string _selectedModelId;
    private string _selectedModule2ModelId;
    private string _selectedModule1NetworkProfileId;
    private string _selectedModule2NetworkProfileId;
    private ModelChoiceItem? _selectedModule1Choice;
    private ModelChoiceItem? _selectedModule2Choice;
    private string _bearerTokenInput;
    private bool _hasSavedBearerToken;
    private string _frameAnalysisMasterPrompt;
    private string _clipSummaryMasterPrompt;
    private string _reelAssemblyMasterPrompt;
    private bool _isTestingConnection;
    private bool _isCheckingAaf;
    private string _settingsStatusText = "Configure your LM Studio connection, optional network models (e.g., OpenRouter), preferred M1/M2 models, and Master Prompts.";
    private string _aafEnvironmentStatusText = "Click 'Check Python / pyaaf2' to verify local binary AAF export readiness.";

    // --- Module 1 Video Scanner ---
    private string _scanFolderPath = string.Empty;
    private bool _includeSubfolders = true;
    private string _scanPrompt = "Analyze these clips for sharp shots, energetic movement, and usable moments for a short-form reel.";
    private SamplingPreset _selectedSamplingPreset = SamplingPreset.Balanced;
    private string _samplingIntervalText = "2";
    private string _maxFramesPerClipText = "20";
    private bool _isScanning;
    private double _scanProgressPercent;
    private string _scanStatusText = "Select a folder with video clips, enter your prompt, and click 'Start Scan'.";
    private string _scanTelemetryText = "AI Metrics: ready (live generation speed & token usage appear after the first frame).";
    private AppTheme _selectedTheme = AppThemeCatalog.DefaultTheme;
    private int _selectedTabIndex;
    private VideoEditorSettings _activeVideoEditorSettings = Rollkomat.Core.Configuration.VideoEditorSettings.CreateDefault();

    public MainWindowViewModel(
        AppSettings settings,
        LocalAiSettingsStore aiSettingsStore,
        LocalAiSettingsValidator aiSettingsValidator,
        VideoScanValidator scanValidator,
        VideoFileDiscoveryService discoveryService,
        ILocalAiClient aiClient,
        VideoScannerOrchestrator scannerOrchestrator,
        IExistingSidecarDialogService existingSidecarDialogService,
        ReelProjectValidator reelProjectValidator,
        WorkspaceAssetLoader workspaceAssetLoader,
        IAudioBpmService audioBpmService,
        ReelAssemblyOrchestrator reelAssemblyOrchestrator,
        IPreviewRenderService previewRenderService,
        ReelProjectStore reelProjectStore,
        TimelineExportValidator timelineExportValidator,
        TimelineExportOrchestrator timelineExportOrchestrator,
        AafTimelineExporter aafTimelineExporter,
        IWorkspaceThumbnailService workspaceThumbnailService,
        IClipPreviewTranscodeService clipPreviewTranscodeService,
        IModule2DialogService module2DialogService,
        VideoEditorSettingsValidator videoEditorSettingsValidator,
        VideoEngineDiagnosticsService videoEngineDiagnosticsService,
        IEditorFramePreviewService editorFramePreviewService,
        EditorProxyService editorProxyService,
        FfmpegSharedDownloaderService ffmpegSharedDownloaderService)
    {
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _aiSettingsStore = aiSettingsStore ?? throw new ArgumentNullException(nameof(aiSettingsStore));
        _aiSettingsValidator = aiSettingsValidator ?? throw new ArgumentNullException(nameof(aiSettingsValidator));
        _scanValidator = scanValidator ?? throw new ArgumentNullException(nameof(scanValidator));
        _discoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
        _aiClient = aiClient ?? throw new ArgumentNullException(nameof(aiClient));
        _scannerOrchestrator = scannerOrchestrator ?? throw new ArgumentNullException(nameof(scannerOrchestrator));
        _existingSidecarDialogService = existingSidecarDialogService ?? throw new ArgumentNullException(nameof(existingSidecarDialogService));
        _dialogService = module2DialogService ?? throw new ArgumentNullException(nameof(module2DialogService));
        _aafTimelineExporter = aafTimelineExporter ?? throw new ArgumentNullException(nameof(aafTimelineExporter));
        _editorFramePreviewService = editorFramePreviewService ?? throw new ArgumentNullException(nameof(editorFramePreviewService));
        _editorProxyService = editorProxyService ?? throw new ArgumentNullException(nameof(editorProxyService));
        ArgumentNullException.ThrowIfNull(videoEditorSettingsValidator);
        ArgumentNullException.ThrowIfNull(videoEngineDiagnosticsService);
        ArgumentNullException.ThrowIfNull(ffmpegSharedDownloaderService);

        LocalAiUserSettings loadedAi = _aiSettingsStore.Load(settings);
        _localAiBaseUrl = loadedAi.BaseUrl;
        _selectedModelId = loadedAi.ModelId;
        _selectedModule2ModelId = loadedAi.Module2ModelId;
        _selectedModule1NetworkProfileId = loadedAi.Module1NetworkProfileId;
        _selectedModule2NetworkProfileId = loadedAi.Module2NetworkProfileId;
        _bearerTokenInput = loadedAi.ApiBearerToken;
        _hasSavedBearerToken = loadedAi.HasBearerToken;
        _frameAnalysisMasterPrompt = loadedAi.EffectiveFrameAnalysisPrompt;
        _clipSummaryMasterPrompt = loadedAi.EffectiveClipSummaryPrompt;
        _reelAssemblyMasterPrompt = loadedAi.EffectiveReelAssemblyPrompt;
        _selectedTheme = AppThemeCatalog.NormalizeOrDefault(loadedAi.SelectedTheme);
        _activeVideoEditorSettings = loadedAi.EffectiveVideoEditorSettings;
        ThemeManager.ApplyTheme(_selectedTheme);

        LoadVarietyPresetRows(loadedAi.EffectiveVarietyPresets);
        LoadNetworkModelRows(loadedAi.EffectiveNetworkModels);
        RebuildModelChoiceLists();

        _editorPlaybackEngine = new EditorRealtimePlaybackEngine(
            appSettings: settings,
            getEditorSettings: () => _activeVideoEditorSettings,
            proxyService: _editorProxyService,
            fallbackFrameService: _editorFramePreviewService,
            uiDispatcher: Dispatcher.CurrentDispatcher);

        VideoEditorSettings = new VideoEditorSettingsViewModel(
            appSettings: settings,
            initialSettings: _activeVideoEditorSettings,
            validator: videoEditorSettingsValidator,
            diagnosticsService: videoEngineDiagnosticsService,
            proxyService: _editorProxyService,
            sharedDownloaderService: ffmpegSharedDownloaderService,
            dialogService: module2DialogService,
            persistSettings: PersistVideoEditorSettings,
            isExternalBusy: () => IsAnyOperationBusy,
            onSharedDllsInstalled: () => VideoEditor?.NotifyNativeRuntimeUpdated(),
            onBeforeClearProxyCache: () => _editorPlaybackEngine.ReleaseMediaHandles());

        VideoEditorSettings.SettingsSaved += OnVideoEditorSettingsSaved;

        VideoEditor = new VideoEditorViewModel(
            previewService: _editorFramePreviewService,
            proxyService: _editorProxyService,
            playbackEngine: _editorPlaybackEngine,
            getEditorSettings: () => _activeVideoEditorSettings,
            onQuickPreviewQualityChanged: q => VideoEditorSettings.UpdatePreviewQualityQuick(q),
            saveUnifiedProjectAsync: () => ReelBuilder!.SaveProjectFromAnyModuleAsync(VideoEditor!.ProjectName),
            loadUnifiedProjectAsync: () => ReelBuilder!.LoadProjectFromAnyModuleAsync(),
            dialogService: module2DialogService);

        ReelBuilder = new ReelBuilderViewModel(
            appSettings: settings,
            getCurrentAiSettings: BuildCurrentAiSettings,
            getModule1ScanDefaults: BuildCurrentModule1ScanDefaults,
            isExternalBusy: () => IsScanning || IsTestingConnection || IsCheckingAaf,
            projectValidator: reelProjectValidator,
            aiSettingsValidator: aiSettingsValidator,
            workspaceLoader: workspaceAssetLoader,
            audioBpmService: audioBpmService,
            assemblyOrchestrator: reelAssemblyOrchestrator,
            previewRenderService: previewRenderService,
            projectStore: reelProjectStore,
            scannerOrchestrator: scannerOrchestrator,
            exportValidator: timelineExportValidator,
            exportOrchestrator: timelineExportOrchestrator,
            workspaceThumbnailService: workspaceThumbnailService,
            clipPreviewTranscodeService: clipPreviewTranscodeService,
            dialogService: module2DialogService,
            getVideoEditorTimelineForSave: () => VideoEditor.GetDocumentForPersistence(),
            onVideoEditorTimelineLoaded: doc => VideoEditor.LoadTimelineDocument(
                doc,
                doc is null
                    ? "Loaded legacy v1.0 .rkmproj — Module 3 timeline initialized empty."
                    : $"Loaded Module 3 timeline ({doc.Clips.Count} clip(s), {doc.Tracks.Count} track(s)) from .rkmproj v2.0."),
            onSendToVideoEditorRequested: SendModule2ProjectToVideoEditorAsync);

        ReelBuilder.BusyStateChanged += OnReelBuilderBusyChanged;

        _testConnectionCommand = new AsyncRelayCommand(
            () => RefreshAllModelsAsync(isStartup: false),
            canExecute: () => !IsAnyOperationBusy,
            onException: ex => SettingsStatusText = $"Connection test failed: {ex.Message}");

        _refreshAllModelsCommand = new AsyncRelayCommand(
            () => RefreshAllModelsAsync(isStartup: false),
            canExecute: () => !IsAnyOperationBusy,
            onException: ex => SettingsStatusText = $"Model refresh failed: {ex.Message}");

        _checkAafEnvironmentCommand = new AsyncRelayCommand(
            CheckAafEnvironmentAsync,
            canExecute: () => !IsAnyOperationBusy,
            onException: ex => AafEnvironmentStatusText = $"AAF check failed: {ex.Message}");

        _saveAiSettingsCommand = new RelayCommand(SaveAiSettings, canExecute: () => !IsAnyOperationBusy);
        _clearBearerTokenCommand = new RelayCommand(ClearBearerToken, canExecute: () => !IsAnyOperationBusy);
        _addNetworkModelCommand = new RelayCommand(AddNetworkModelRow, canExecute: () => !IsAnyOperationBusy);

        _resetFrameMasterPromptCommand = new RelayCommand(
            () =>
            {
                FrameAnalysisMasterPrompt = MasterSkillPrompts.FrameAnalysisSystemPrompt;
                SettingsStatusText = "Module 1 Frame Analysis master prompt restored to built-in default (click 'Save Settings' to persist).";
            },
            canExecute: () => !IsAnyOperationBusy);

        _resetSummaryMasterPromptCommand = new RelayCommand(
            () =>
            {
                ClipSummaryMasterPrompt = MasterSkillPrompts.ClipSummarySystemPrompt;
                SettingsStatusText = "Module 1 Clip Summary master prompt restored to built-in default (click 'Save Settings' to persist).";
            },
            canExecute: () => !IsAnyOperationBusy);

        _resetAssemblyMasterPromptCommand = new RelayCommand(
            () =>
            {
                ReelAssemblyMasterPrompt = MasterSkillPrompts.ReelAssemblySystemPrompt;
                SettingsStatusText = "Module 2 Reel Assembly master prompt restored to built-in default (click 'Save Settings' to persist).";
            },
            canExecute: () => !IsAnyOperationBusy);

        _resetVarietyPresetsCommand = new RelayCommand(
            () =>
            {
                LoadVarietyPresetRows(ReelVarietyPresetDefaults.CreateDefaults());
                ReelBuilder.RefreshVarietyPresetOptions();
                SettingsStatusText = "Module 2 variety presets restored to defaults (click 'Save Settings & Master Prompts' to persist).";
            },
            canExecute: () => !IsAnyOperationBusy);

        BrowseScanFolderCommand = new RelayCommand(BrowseScanFolder, canExecute: () => !IsAnyOperationBusy);
        _startScanCommand = new AsyncRelayCommand(
            StartScanAsync,
            canExecute: () => !IsAnyOperationBusy,
            onException: ex =>
            {
                ScanStatusText = $"Unexpected scanner error: {ex.Message}";
                AppendScanLog($"[ERROR] {ex.Message}");
            });
        _cancelScanCommand = new RelayCommand(CancelScan, canExecute: () => IsScanning);
    }

    /// <summary>
    /// Raised when the user clears the saved Bearer token so the WPF PasswordBox clears immediately.
    /// </summary>
    public event EventHandler? BearerTokenCleared;

    public IReadOnlyList<AppThemeOption> AvailableThemes => AppThemeCatalog.All;

    public AppThemeOption SelectedThemeOption
    {
        get => AppThemeCatalog.GetOption(_selectedTheme);
        set
        {
            if (value is null)
            {
                return;
            }

            AppTheme nextTheme = AppThemeCatalog.NormalizeOrDefault(value.Theme);
            if (_selectedTheme == nextTheme)
            {
                return;
            }

            _selectedTheme = nextTheme;
            ThemeManager.ApplyTheme(_selectedTheme);
            OnPropertyChanged();
            PersistThemeSelection(_selectedTheme);
        }
    }

    public AppSettings Settings { get; }

    public ReelBuilderViewModel ReelBuilder { get; }

    public VideoEditorViewModel VideoEditor { get; }

    public VideoEditorSettingsViewModel VideoEditorSettings { get; }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            int previous = _selectedTabIndex;
            if (SetProperty(ref _selectedTabIndex, value))
            {
                if (previous == 2 && value != 2)
                {
                    VideoEditor.PauseFromExternalPlayer();
                }

                if (value == 3)
                {
                    VideoEditorSettings.RefreshProxyCacheSummary();
                }
            }
        }
    }

    public bool ShouldStartMaximizedWidescreen => _activeVideoEditorSettings.StartMaximizedWidescreen;

    public string LocalSettingsFilePath => _aiSettingsStore.SettingsFilePath;

    public ObservableCollection<ModelChoiceItem> AvailableModule1Models { get; } = [];

    public ObservableCollection<ModelChoiceItem> AvailableModule2Models { get; } = [];

    public ObservableCollection<NetworkModelItemViewModel> NetworkModels { get; } = [];

    public ObservableCollection<VarietyPresetItemViewModel> VarietyPresets { get; } = [];

    public ObservableCollection<string> ScanLogEntries { get; } = [];

    public IReadOnlyList<SamplingPreset> AvailableSamplingPresets { get; } =
        Enum.GetValues<SamplingPreset>();

    private bool IsAnyOperationBusy => IsScanning || IsTestingConnection || IsCheckingAaf || ReelBuilder.IsBusy;

    // =========================================================================
    // LM Studio Settings & Master Prompts Properties
    // =========================================================================

    public string LocalAiBaseUrl
    {
        get => _localAiBaseUrl;
        set
        {
            if (SetProperty(ref _localAiBaseUrl, value))
            {
                OnPropertyChanged(nameof(ActiveAiSummary));
            }
        }
    }

    /// <summary>
    /// Selected Module 1 model choice (either a local LM Studio model or a manually added online network profile).
    /// </summary>
    public ModelChoiceItem? SelectedModule1Choice
    {
        get => _selectedModule1Choice;
        set
        {
            if (_isRebuildingModelChoices)
            {
                return;
            }

            if (SetProperty(ref _selectedModule1Choice, value))
            {
                if (value is null)
                {
                    _selectedModelId = string.Empty;
                    _selectedModule1NetworkProfileId = string.Empty;
                }
                else if (value.IsOnline)
                {
                    _selectedModule1NetworkProfileId = value.NetworkProfileId ?? string.Empty;
                }
                else
                {
                    _selectedModule1NetworkProfileId = string.Empty;
                    _selectedModelId = value.ModelId;
                }

                OnPropertyChanged(nameof(ActiveAiSummary));
            }
        }
    }

    /// <summary>
    /// Selected Module 2 model choice (fallback to Module 1, a local LM Studio model, or an online network profile).
    /// </summary>
    public ModelChoiceItem? SelectedModule2Choice
    {
        get => _selectedModule2Choice;
        set
        {
            if (_isRebuildingModelChoices)
            {
                return;
            }

            if (SetProperty(ref _selectedModule2Choice, value))
            {
                if (value is null || value.IsFallback)
                {
                    _selectedModule2ModelId = string.Empty;
                    _selectedModule2NetworkProfileId = string.Empty;
                }
                else if (value.IsOnline)
                {
                    _selectedModule2NetworkProfileId = value.NetworkProfileId ?? string.Empty;
                    _selectedModule2ModelId = string.Empty;
                }
                else
                {
                    _selectedModule2NetworkProfileId = string.Empty;
                    _selectedModule2ModelId = value.ModelId;
                }

                OnPropertyChanged(nameof(ActiveAiSummary));
            }
        }
    }

    public string FrameAnalysisMasterPrompt
    {
        get => _frameAnalysisMasterPrompt;
        set => SetProperty(ref _frameAnalysisMasterPrompt, value);
    }

    public string ClipSummaryMasterPrompt
    {
        get => _clipSummaryMasterPrompt;
        set => SetProperty(ref _clipSummaryMasterPrompt, value);
    }

    public string ReelAssemblyMasterPrompt
    {
        get => _reelAssemblyMasterPrompt;
        set => SetProperty(ref _reelAssemblyMasterPrompt, value);
    }

    public bool HasSavedBearerToken
    {
        get => _hasSavedBearerToken;
        private set
        {
            if (SetProperty(ref _hasSavedBearerToken, value))
            {
                OnPropertyChanged(nameof(TokenStatusSummary));
                OnPropertyChanged(nameof(ActiveAiSummary));
            }
        }
    }

    public string TokenStatusSummary =>
        !string.IsNullOrWhiteSpace(_bearerTokenInput)
            ? (HasSavedBearerToken
                ? "Bearer token configured (stored encrypted via Windows DPAPI outside Git)."
                : "Bearer token entered (click 'Save Settings' to persist encrypted via Windows DPAPI).")
            : "No Bearer token configured (requests will omit the Authorization header).";

    public string ActiveAiSummary
    {
        get
        {
            LocalAiUserSettings current = BuildCurrentAiSettings();
            ResolvedAiEndpoint m1 = current.ResolveModule1Endpoint();
            ResolvedAiEndpoint m2 = current.ResolveModule2Endpoint();
            bool m2IsFallback = string.IsNullOrWhiteSpace(current.Module2ModelId) &&
                                string.IsNullOrWhiteSpace(current.Module2NetworkProfileId);
            string m2Text = m2IsFallback ? $"{m2.DisplayLabel} (fallback)" : m2.DisplayLabel;
            return $"M1: {m1.DisplayLabel}  |  M2: {m2Text}  |  Network Profiles: {NetworkModels.Count}";
        }
    }

    public bool IsTestingConnection
    {
        get => _isTestingConnection;
        private set
        {
            if (SetProperty(ref _isTestingConnection, value))
            {
                RefreshGlobalCommands();
            }
        }
    }

    public bool IsCheckingAaf
    {
        get => _isCheckingAaf;
        private set
        {
            if (SetProperty(ref _isCheckingAaf, value))
            {
                RefreshGlobalCommands();
            }
        }
    }

    public string SettingsStatusText
    {
        get => _settingsStatusText;
        private set => SetProperty(ref _settingsStatusText, value);
    }

    public string AafEnvironmentStatusText
    {
        get => _aafEnvironmentStatusText;
        private set => SetProperty(ref _aafEnvironmentStatusText, value);
    }

    public ICommand TestConnectionCommand => _testConnectionCommand;
    public ICommand RefreshAllModelsCommand => _refreshAllModelsCommand;
    public ICommand CheckAafEnvironmentCommand => _checkAafEnvironmentCommand;
    public ICommand SaveAiSettingsCommand => _saveAiSettingsCommand;
    public ICommand ClearBearerTokenCommand => _clearBearerTokenCommand;
    public ICommand AddNetworkModelCommand => _addNetworkModelCommand;
    public ICommand ResetFrameMasterPromptCommand => _resetFrameMasterPromptCommand;
    public ICommand ResetSummaryMasterPromptCommand => _resetSummaryMasterPromptCommand;
    public ICommand ResetAssemblyMasterPromptCommand => _resetAssemblyMasterPromptCommand;
    public ICommand ResetVarietyPresetsCommand => _resetVarietyPresetsCommand;

    public string GetInitialBearerToken() => _bearerTokenInput;

    public void SetBearerTokenInput(string token)
    {
        _bearerTokenInput = token ?? string.Empty;
        OnPropertyChanged(nameof(TokenStatusSummary));
        OnPropertyChanged(nameof(ActiveAiSummary));
    }

    // =========================================================================
    // Module 1 Video Scanner Properties
    // =========================================================================

    public string ScanFolderPath
    {
        get => _scanFolderPath;
        set => SetProperty(ref _scanFolderPath, value);
    }

    public bool IncludeSubfolders
    {
        get => _includeSubfolders;
        set => SetProperty(ref _includeSubfolders, value);
    }

    public string ScanPrompt
    {
        get => _scanPrompt;
        set => SetProperty(ref _scanPrompt, value);
    }

    public SamplingPreset SelectedSamplingPreset
    {
        get => _selectedSamplingPreset;
        set
        {
            if (SetProperty(ref _selectedSamplingPreset, value) && value != SamplingPreset.Custom)
            {
                _isUpdatingPresetFields = true;
                try
                {
                    (double interval, int maxFrames) = SamplingPresetDefaults.GetDefaults(value);
                    SamplingIntervalText = interval.ToString("0.##", CultureInfo.InvariantCulture);
                    MaxFramesPerClipText = maxFrames.ToString(CultureInfo.InvariantCulture);
                }
                finally
                {
                    _isUpdatingPresetFields = false;
                }
            }
        }
    }

    public string SamplingIntervalText
    {
        get => _samplingIntervalText;
        set
        {
            if (SetProperty(ref _samplingIntervalText, value) && !_isUpdatingPresetFields)
            {
                SelectedSamplingPreset = SamplingPreset.Custom;
            }
        }
    }

    public string MaxFramesPerClipText
    {
        get => _maxFramesPerClipText;
        set
        {
            if (SetProperty(ref _maxFramesPerClipText, value) && !_isUpdatingPresetFields)
            {
                SelectedSamplingPreset = SamplingPreset.Custom;
            }
        }
    }

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetProperty(ref _isScanning, value))
            {
                OnPropertyChanged(nameof(IsNotScanning));
                RefreshGlobalCommands();
            }
        }
    }

    public bool IsNotScanning => !IsScanning;

    public double ScanProgressPercent
    {
        get => _scanProgressPercent;
        private set => SetProperty(ref _scanProgressPercent, value);
    }

    public string ScanStatusText
    {
        get => _scanStatusText;
        private set => SetProperty(ref _scanStatusText, value);
    }

    public string ScanTelemetryText
    {
        get => _scanTelemetryText;
        private set => SetProperty(ref _scanTelemetryText, value);
    }

    public ICommand BrowseScanFolderCommand { get; }
    public ICommand StartScanCommand => _startScanCommand;
    public ICommand CancelScanCommand => _cancelScanCommand;

    // =========================================================================
    // LM Studio Settings Handlers
    // =========================================================================

    private LocalAiUserSettings BuildCurrentAiSettings()
    {
        // Persist empty string when unchanged from built-in default so future default upgrades apply cleanly.
        string frameOverride = IsDefaultPrompt(FrameAnalysisMasterPrompt, MasterSkillPrompts.FrameAnalysisSystemPrompt)
            ? string.Empty
            : (FrameAnalysisMasterPrompt?.Trim() ?? string.Empty);

        string summaryOverride = IsDefaultPrompt(ClipSummaryMasterPrompt, MasterSkillPrompts.ClipSummarySystemPrompt)
            ? string.Empty
            : (ClipSummaryMasterPrompt?.Trim() ?? string.Empty);

        string assemblyOverride = IsDefaultPrompt(ReelAssemblyMasterPrompt, MasterSkillPrompts.ReelAssemblySystemPrompt)
            ? string.Empty
            : (ReelAssemblyMasterPrompt?.Trim() ?? string.Empty);

        IReadOnlyList<ReelVarietyPreset> presets = VarietyPresets.Count > 0
            ? VarietyPresets.Select(p => p.ToPresetForValidation()).ToArray()
            : ReelVarietyPresetDefaults.CreateDefaults();

        IReadOnlyList<NetworkModelProfile> networkProfiles = NetworkModels
            .Select(n => n.ToProfile())
            .ToArray();

        return new LocalAiUserSettings(
            BaseUrl: LocalAiBaseUrl?.Trim() ?? string.Empty,
            ModelId: _selectedModelId?.Trim() ?? string.Empty,
            ApiBearerToken: _bearerTokenInput?.Trim() ?? string.Empty,
            Module2ModelId: _selectedModule2ModelId?.Trim() ?? string.Empty,
            FrameAnalysisMasterPrompt: frameOverride,
            ClipSummaryMasterPrompt: summaryOverride,
            ReelAssemblyMasterPrompt: assemblyOverride,
            VarietyPresets: presets,
            NetworkModels: networkProfiles,
            Module1NetworkProfileId: _selectedModule1NetworkProfileId?.Trim() ?? string.Empty,
            Module2NetworkProfileId: _selectedModule2NetworkProfileId?.Trim() ?? string.Empty,
            SelectedTheme: _selectedTheme,
            VideoEditorSettings: _activeVideoEditorSettings);
    }

    private string? PersistVideoEditorSettings(VideoEditorSettings updatedSettings)
    {
        _activeVideoEditorSettings = Rollkomat.Core.Configuration.VideoEditorSettings.NormalizeOrDefault(updatedSettings);
        try
        {
            LocalAiUserSettings candidate = BuildCurrentAiSettings();
            ValidationResult validation = _aiSettingsValidator.Validate(candidate, requireModelId: false);
            LocalAiUserSettings toSave = validation.IsValid
                ? candidate
                : _aiSettingsStore.Load(Settings) with { VideoEditorSettings = _activeVideoEditorSettings };
            _aiSettingsStore.Save(toSave);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private void OnVideoEditorSettingsSaved(object? sender, VideoEditorSettings updated)
    {
        _activeVideoEditorSettings = Rollkomat.Core.Configuration.VideoEditorSettings.NormalizeOrDefault(updated);
        VideoEditor.ApplyEditorSettings(_activeVideoEditorSettings);
    }

    private async Task SendModule2ProjectToVideoEditorAsync(ReelProjectDocument module2Project)
    {
        if (VideoEditor.HasAnyClips)
        {
            bool confirm = _dialogService.ConfirmYesNo(
                "Replace Module 3 Video Editor Timeline?",
                "Module 3 already contains clips. Sending the Module 2 reel will replace the Module 3 timeline (one-way copy; Module 2 remains independent and source files are untouched). Continue?");
            if (!confirm)
            {
                return;
            }
        }

        // Gather read-only source durations & audio-stream presence off the UI thread so linked A1 and A2 tracks have exact bounds.
        var pathsToProbe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (TimelineSlot slot in module2Project.TimelineSlots)
        {
            if (slot.AssetKind == WorkspaceAssetKind.Video &&
                !string.IsNullOrWhiteSpace(slot.AssetFilePath) &&
                System.IO.File.Exists(slot.AssetFilePath))
            {
                pathsToProbe.Add(System.IO.Path.GetFullPath(slot.AssetFilePath.Trim()));
            }
        }

        if (!string.IsNullOrWhiteSpace(module2Project.AudioTrackPath) &&
            System.IO.File.Exists(module2Project.AudioTrackPath))
        {
            pathsToProbe.Add(System.IO.Path.GetFullPath(module2Project.AudioTrackPath.Trim()));
        }

        var metadataMap = new Dictionary<string, EditorSourceMediaMetadata>(StringComparer.OrdinalIgnoreCase);
        double defaultStillDur = _activeVideoEditorSettings.DefaultStillDurationSeconds;

        await Task.Run(async () =>
        {
            foreach (string path in pathsToProbe)
            {
                try
                {
                    EditorProbedMediaInfo info = await _editorFramePreviewService.ProbeMediaAsync(path, defaultStillDur, CancellationToken.None);
                    metadataMap[path] = new EditorSourceMediaMetadata(
                        DurationSeconds: info.DurationSeconds,
                        HasAudioStream: info.HasAudioStream,
                        Width: info.Width,
                        Height: info.Height,
                        Fps: info.Fps,
                        VideoCodec: info.VideoCodec);
                }
                catch (Exception)
                {
                    // Non-fatal: mapper falls back safely to slot/project durations if FFprobe is unavailable.
                }
            }
        });

        EditorTimelineDocument mapped = Module2ToEditorMapper.MapFromModule2(
            module2Project,
            mediaMetadataByPath: metadataMap,
            defaultSnapToBeats: _activeVideoEditorSettings.DefaultSnapToBeats,
            defaultRippleEdit: _activeVideoEditorSettings.DefaultRippleEdit);

        VideoEditor.LoadTimelineDocument(
            mapped,
            $"Imported one-way copy from Module 2 ('{mapped.ProjectName}': {mapped.Clips.Count} clip(s){(mapped.BeatGrid is not null ? $", Beat Grid {mapped.BeatGrid.Bpm:0.#} BPM" : string.Empty)}).");
        SelectedTabIndex = 2;
    }

    private void PersistThemeSelection(AppTheme theme)
    {
        try
        {
            // Persist immediately on live switch. If other unsaved Settings fields are mid-edit and invalid,
            // update only SelectedTheme on the last valid persisted snapshot so theme choice is never lost.
            LocalAiUserSettings candidate = BuildCurrentAiSettings();
            ValidationResult validation = _aiSettingsValidator.Validate(candidate, requireModelId: false);
            LocalAiUserSettings toSave = validation.IsValid
                ? candidate
                : _aiSettingsStore.Load(Settings) with { SelectedTheme = theme };

            _aiSettingsStore.Save(toSave);
            SettingsStatusText = $"Theme switched to '{AppThemeCatalog.GetOption(theme).DisplayName}' and saved.";
        }
        catch (Exception ex)
        {
            SettingsStatusText = $"Theme applied for this session, but saving preference failed: {ex.Message}";
        }
    }

    /// <summary>
    /// Refreshes local LM Studio models and configured network model endpoints in the background at application startup
    /// without blocking the UI or showing modal error popups if servers are offline.
    /// </summary>
    public Task RefreshAllModelsAtStartupAsync() => RefreshAllModelsAsync(isStartup: true);

    private void LoadNetworkModelRows(IReadOnlyList<NetworkModelProfile> profiles)
    {
        NetworkModels.Clear();
        foreach (NetworkModelProfile profile in profiles)
        {
            NetworkModels.Add(CreateNetworkModelRow(profile));
        }
    }

    private NetworkModelItemViewModel CreateNetworkModelRow(NetworkModelProfile profile) =>
        new(
            profile: profile,
            onProfileChanged: () =>
            {
                RebuildModelChoiceLists();
                OnPropertyChanged(nameof(ActiveAiSummary));
            },
            fetchCatalogAsync: FetchSingleNetworkModelCatalogAsync,
            removeRow: RemoveNetworkModelRow,
            canMutate: () => !IsAnyOperationBusy);

    private void AddNetworkModelRow()
    {
        if (NetworkModels.Count >= NetworkModelProfile.MaxNetworkProfiles)
        {
            SettingsStatusText = $"Maximum of {NetworkModelProfile.MaxNetworkProfiles} network model profiles reached.";
            return;
        }

        var profile = new NetworkModelProfile(
            Id: Guid.NewGuid().ToString("N"),
            DisplayName: string.Empty,
            BaseUrl: NetworkModelProfile.DefaultOpenRouterBaseUrl,
            ApiBearerToken: string.Empty,
            ModelId: string.Empty);

        NetworkModels.Add(CreateNetworkModelRow(profile));
        RebuildModelChoiceLists();
        OnPropertyChanged(nameof(ActiveAiSummary));
        SettingsStatusText = "Added new network model row. Enter your API Token, click 'Fetch' to browse/filter models (or type a Model ID), and click 'Save Settings'.";
    }

    private void RemoveNetworkModelRow(NetworkModelItemViewModel row)
    {
        if (!NetworkModels.Remove(row))
        {
            return;
        }

        bool resetSelection = false;
        if (string.Equals(_selectedModule1NetworkProfileId, row.Id, StringComparison.OrdinalIgnoreCase))
        {
            _selectedModule1NetworkProfileId = string.Empty;
            resetSelection = true;
        }

        if (string.Equals(_selectedModule2NetworkProfileId, row.Id, StringComparison.OrdinalIgnoreCase))
        {
            _selectedModule2NetworkProfileId = string.Empty;
            resetSelection = true;
        }

        RebuildModelChoiceLists();
        OnPropertyChanged(nameof(ActiveAiSummary));
        SettingsStatusText = resetSelection
            ? "Removed network model profile and cleared its module selection (click 'Save Settings' to persist)."
            : "Removed network model profile (click 'Save Settings' to persist).";
    }

    private async Task FetchSingleNetworkModelCatalogAsync(NetworkModelItemViewModel row)
    {
        NetworkModelProfile profile = row.ToProfile();
        ValidationResult validation = _aiSettingsValidator.ValidateNetworkProfile(profile, requireModelId: false);
        if (!validation.IsValid)
        {
            row.StatusText = string.Join(" ", validation.Errors);
            return;
        }

        row.IsFetching = true;
        row.StatusText = $"Fetching models from {profile.HostDisplay}...";
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            RemoteEndpointCheckResult result = await _aiClient.QueryRemoteModelsAsync(
                profile.BaseUrl,
                profile.ApiBearerToken,
                timeoutCts.Token);

            row.ApplyCatalogResult(result);
            RebuildModelChoiceLists();
        }
        finally
        {
            row.IsFetching = false;
        }
    }

    private void RebuildModelChoiceLists()
    {
        _isRebuildingModelChoices = true;
        try
        {
            var localChoices = new List<ModelChoiceItem>();
            var seenLocalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (LocalAiModelInfo discovered in _localDiscoveredModels)
            {
                if (!string.IsNullOrWhiteSpace(discovered.Id) && seenLocalIds.Add(discovered.Id.Trim()))
                {
                    localChoices.Add(ModelChoiceItem.CreateLocal(discovered.Id, discovered.IsLoaded));
                }
            }

            // Preserve saved local default models even when LM Studio is offline at startup.
            if (!string.IsNullOrWhiteSpace(_selectedModelId) && seenLocalIds.Add(_selectedModelId.Trim()))
            {
                localChoices.Add(ModelChoiceItem.CreateLocal(_selectedModelId, isLoaded: false));
            }

            if (!string.IsNullOrWhiteSpace(_selectedModule2ModelId) && seenLocalIds.Add(_selectedModule2ModelId.Trim()))
            {
                localChoices.Add(ModelChoiceItem.CreateLocal(_selectedModule2ModelId, isLoaded: false));
            }

            var onlineChoices = new List<ModelChoiceItem>();
            foreach (NetworkModelItemViewModel row in NetworkModels)
            {
                NetworkModelProfile profile = row.ToProfile();
                onlineChoices.Add(ModelChoiceItem.CreateOnline(
                    profile.Id,
                    profile.ModelId,
                    profile.DropdownDisplayName));
            }

            AvailableModule1Models.Clear();
            foreach (ModelChoiceItem item in localChoices)
            {
                AvailableModule1Models.Add(item);
            }

            foreach (ModelChoiceItem item in onlineChoices)
            {
                AvailableModule1Models.Add(item);
            }

            AvailableModule2Models.Clear();
            ModelChoiceItem fallbackChoice = ModelChoiceItem.CreateModule2Fallback();
            AvailableModule2Models.Add(fallbackChoice);
            foreach (ModelChoiceItem item in localChoices)
            {
                AvailableModule2Models.Add(item);
            }

            foreach (ModelChoiceItem item in onlineChoices)
            {
                AvailableModule2Models.Add(item);
            }

            // Restore M1 selection cleanly.
            ModelChoiceItem? matchedM1 = null;
            if (!string.IsNullOrWhiteSpace(_selectedModule1NetworkProfileId))
            {
                string targetKey = ModelChoiceItem.BuildOnlineKey(_selectedModule1NetworkProfileId);
                matchedM1 = AvailableModule1Models.FirstOrDefault(
                    c => string.Equals(c.SelectionKey, targetKey, StringComparison.OrdinalIgnoreCase));
            }
            else if (!string.IsNullOrWhiteSpace(_selectedModelId))
            {
                string targetKey = ModelChoiceItem.BuildLocalKey(_selectedModelId);
                matchedM1 = AvailableModule1Models.FirstOrDefault(
                    c => string.Equals(c.SelectionKey, targetKey, StringComparison.OrdinalIgnoreCase));
            }

            if (matchedM1 is null && AvailableModule1Models.Count > 0 && string.IsNullOrWhiteSpace(_selectedModule1NetworkProfileId) && string.IsNullOrWhiteSpace(_selectedModelId))
            {
                matchedM1 = AvailableModule1Models[0];
                _selectedModelId = matchedM1.IsOnline ? string.Empty : matchedM1.ModelId;
                _selectedModule1NetworkProfileId = matchedM1.IsOnline ? (matchedM1.NetworkProfileId ?? string.Empty) : string.Empty;
            }

            _selectedModule1Choice = matchedM1;
            OnPropertyChanged(nameof(SelectedModule1Choice));

            // Restore M2 selection cleanly (defaults to Module 1 fallback when blank).
            ModelChoiceItem matchedM2 = fallbackChoice;
            if (!string.IsNullOrWhiteSpace(_selectedModule2NetworkProfileId))
            {
                string targetKey = ModelChoiceItem.BuildOnlineKey(_selectedModule2NetworkProfileId);
                matchedM2 = AvailableModule2Models.FirstOrDefault(
                    c => string.Equals(c.SelectionKey, targetKey, StringComparison.OrdinalIgnoreCase)) ?? fallbackChoice;
            }
            else if (!string.IsNullOrWhiteSpace(_selectedModule2ModelId))
            {
                string targetKey = ModelChoiceItem.BuildLocalKey(_selectedModule2ModelId);
                matchedM2 = AvailableModule2Models.FirstOrDefault(
                    c => string.Equals(c.SelectionKey, targetKey, StringComparison.OrdinalIgnoreCase)) ?? fallbackChoice;
            }

            _selectedModule2Choice = matchedM2;
            OnPropertyChanged(nameof(SelectedModule2Choice));
            OnPropertyChanged(nameof(ActiveAiSummary));
        }
        finally
        {
            _isRebuildingModelChoices = false;
        }
    }

    private void LoadVarietyPresetRows(IReadOnlyList<ReelVarietyPreset> presets)
    {
        VarietyPresets.Clear();
        foreach (ReelVarietyPreset preset in presets)
        {
            VarietyPresets.Add(new VarietyPresetItemViewModel(
                preset,
                onChanged: () => ReelBuilder?.RefreshVarietyPresetOptions()));
        }
    }

    private VideoScanRequest BuildCurrentModule1ScanDefaults()
    {
        double interval = TryParseDecimalInput(SamplingIntervalText, out double parsedInterval) && parsedInterval >= 0.25
            ? parsedInterval
            : 2.0;

        int maxFrames = int.TryParse(MaxFramesPerClipText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMax) &&
                        parsedMax is >= 1 and <= 200
            ? parsedMax
            : 20;

        string prompt = string.IsNullOrWhiteSpace(ScanPrompt)
            ? "Analyze these clips for sharp shots, movement, lighting, and usable moments for a short-form reel."
            : ScanPrompt.Trim();

        return new VideoScanRequest(
            SourceFolderPath: string.IsNullOrWhiteSpace(ScanFolderPath) ? Environment.CurrentDirectory : ScanFolderPath.Trim(),
            UserPrompt: prompt,
            IncludeSubfolders: IncludeSubfolders,
            SamplingIntervalSeconds: interval,
            MaxFramesPerClip: maxFrames,
            ExistingSidecarPolicy: ExistingSidecarPolicy.SkipExisting);
    }

    private async Task RefreshAllModelsAsync(bool isStartup)
    {
        if (_disposed)
        {
            return;
        }

        LocalAiUserSettings candidate = BuildCurrentAiSettings();
        if (!isStartup)
        {
            ValidationResult validation = _aiSettingsValidator.Validate(candidate, requireModelId: false);
            if (!validation.IsValid)
            {
                SettingsStatusText = "Invalid settings:\n" + string.Join(Environment.NewLine, validation.Errors.Select(e => $"- {e}"));
                return;
            }
        }

        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = new CancellationTokenSource(isStartup ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(20));
        CancellationToken ct = _refreshCts.Token;

        IsTestingConnection = true;
        SettingsStatusText = isStartup
            ? "Startup refresh: checking LM Studio and configured network models..."
            : "Refreshing LM Studio local models and configured network models...";

        try
        {
            // Query LM Studio and all configured network endpoints concurrently without blocking the UI thread.
            Task<LocalAiConnectionResult> lmStudioTask = _aiClient.TestConnectionAndListModelsAsync(candidate, ct);

            NetworkModelItemViewModel[] networkRows = NetworkModels.ToArray();
            var remoteTasks = new Task<(NetworkModelItemViewModel Row, RemoteEndpointCheckResult Result)>[networkRows.Length];
            for (int i = 0; i < networkRows.Length; i++)
            {
                NetworkModelItemViewModel row = networkRows[i];
                NetworkModelProfile profile = row.ToProfile();
                row.IsFetching = true;
                remoteTasks[i] = QuerySingleNetworkRowSafeAsync(row, profile, ct);
            }

            LocalAiConnectionResult lmResult = await lmStudioTask;
            (NetworkModelItemViewModel Row, RemoteEndpointCheckResult Result)[] remoteResults = await Task.WhenAll(remoteTasks);

            if (lmResult.IsSuccess)
            {
                _localDiscoveredModels.Clear();
                if (lmResult.DetailedModels is { Count: > 0 })
                {
                    _localDiscoveredModels.AddRange(lmResult.DetailedModels);
                }
                else
                {
                    foreach (string id in lmResult.Models)
                    {
                        _localDiscoveredModels.Add(new LocalAiModelInfo(id, IsLoaded: true, LoadedInstanceIds: [id]));
                    }
                }
            }

            int remoteOkCount = 0;
            foreach ((NetworkModelItemViewModel row, RemoteEndpointCheckResult res) in remoteResults)
            {
                row.IsFetching = false;
                row.ApplyCatalogResult(res);
                if (res.IsSuccess)
                {
                    remoteOkCount++;
                }
            }

            RebuildModelChoiceLists();

            string prefix = isStartup ? "Startup refresh: " : "Refresh complete: ";
            string lmSummary = lmResult.IsSuccess
                ? $"LM Studio online ({lmResult.Models.Count} local model(s))."
                : (isStartup
                    ? "LM Studio offline (defaults preserved — click 'Refresh Models' after starting LM Studio)."
                    : lmResult.Message);

            string remoteSummary = networkRows.Length > 0
                ? $" Network models: {remoteOkCount}/{networkRows.Length} reachable."
                : string.Empty;

            SettingsStatusText = prefix + lmSummary + remoteSummary;
        }
        catch (OperationCanceledException)
        {
            foreach (NetworkModelItemViewModel row in NetworkModels)
            {
                row.IsFetching = false;
            }

            if (!_disposed)
            {
                SettingsStatusText = isStartup
                    ? "Startup model refresh timed out (saved defaults preserved — click 'Refresh Models' to retry)."
                    : "Model refresh timed out.";
            }
        }
        finally
        {
            foreach (NetworkModelItemViewModel row in NetworkModels)
            {
                row.IsFetching = false;
            }

            IsTestingConnection = false;
        }
    }

    private async Task<(NetworkModelItemViewModel Row, RemoteEndpointCheckResult Result)> QuerySingleNetworkRowSafeAsync(
        NetworkModelItemViewModel row,
        NetworkModelProfile profile,
        CancellationToken cancellationToken)
    {
        ValidationResult validation = _aiSettingsValidator.ValidateNetworkProfile(profile, requireModelId: false);
        if (!validation.IsValid)
        {
            return (row, new RemoteEndpointCheckResult(
                IsSuccess: false,
                CatalogModels: Array.Empty<RemoteCatalogModelInfo>(),
                Message: string.Join(" ", validation.Errors)));
        }

        RemoteEndpointCheckResult result = await _aiClient.QueryRemoteModelsAsync(
            profile.BaseUrl,
            profile.ApiBearerToken,
            cancellationToken);
        return (row, result);
    }

    private async Task CheckAafEnvironmentAsync()
    {
        IsCheckingAaf = true;
        AafEnvironmentStatusText = "Checking local Python runtime and pyaaf2 via tools/aaf_bridge.py --check...";
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            AafEnvironmentCheckResult result = await Task.Run(
                () => _aafTimelineExporter.CheckEnvironmentAsync(timeoutCts.Token),
                CancellationToken.None);
            AafEnvironmentStatusText = result.Message;
        }
        catch (OperationCanceledException)
        {
            AafEnvironmentStatusText = "Python / pyaaf2 environment check timed out after 20 seconds.";
        }
        finally
        {
            IsCheckingAaf = false;
        }
    }

    private void SaveAiSettings()
    {
        LocalAiUserSettings candidate = BuildCurrentAiSettings();
        ValidationResult validation = _aiSettingsValidator.Validate(candidate, requireModelId: false);
        if (!validation.IsValid)
        {
            SettingsStatusText = "Cannot save settings:\n" + string.Join(Environment.NewLine, validation.Errors.Select(e => $"- {e}"));
            return;
        }

        try
        {
            _aiSettingsStore.Save(candidate);
            HasSavedBearerToken = candidate.HasBearerToken;
            ReelBuilder.RefreshVarietyPresetOptions();
            int encryptedTokenCount = (candidate.HasBearerToken ? 1 : 0) +
                                      candidate.EffectiveNetworkModels.Count(p => p.HasBearerToken);
            string tokenNote = encryptedTokenCount > 0
                ? $"{encryptedTokenCount} API token(s) encrypted via Windows DPAPI"
                : "no API tokens stored";
            SettingsStatusText =
                $"Settings, {candidate.EffectiveNetworkModels.Count} network model(s), Variety Presets & Master Prompts saved to '{LocalSettingsFilePath}' ({tokenNote}).";
            OnPropertyChanged(nameof(TokenStatusSummary));
            OnPropertyChanged(nameof(ActiveAiSummary));
        }
        catch (Exception ex)
        {
            SettingsStatusText = $"Failed to save settings: {ex.Message}";
        }
    }

    private void ClearBearerToken()
    {
        _bearerTokenInput = string.Empty;
        BearerTokenCleared?.Invoke(this, EventArgs.Empty);

        try
        {
            LocalAiUserSettings current = BuildCurrentAiSettings();
            ValidationResult validation = _aiSettingsValidator.Validate(current, requireModelId: false);
            if (validation.IsValid)
            {
                _aiSettingsStore.Save(current);
            }

            HasSavedBearerToken = false;
            SettingsStatusText = "Bearer token cleared. Subsequent LM Studio requests will omit the Authorization header.";
            OnPropertyChanged(nameof(TokenStatusSummary));
            OnPropertyChanged(nameof(ActiveAiSummary));
        }
        catch (Exception ex)
        {
            SettingsStatusText = $"Failed to clear saved token: {ex.Message}";
        }
    }

    // =========================================================================
    // Module 1 Video Scanner Handlers
    // =========================================================================

    private void BrowseScanFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select folder containing source video clips (read-only)"
        };

        if (dialog.ShowDialog() == true)
        {
            ScanFolderPath = dialog.FolderName;
        }
    }

    private async Task StartScanAsync()
    {
        ScanLogEntries.Clear();
        ScanProgressPercent = 0;

        LocalAiUserSettings aiSettings = BuildCurrentAiSettings();
        ValidationResult aiValidation = _aiSettingsValidator.Validate(aiSettings, requireModelId: true);
        if (!aiValidation.IsValid)
        {
            ScanStatusText = "LM Studio settings incomplete:\n" +
                             string.Join(Environment.NewLine, aiValidation.Errors.Select(e => $"- {e}"));
            AppendScanLog("[VALIDATION] Configure LM Studio Settings (URL & Module 1 Preferred Model) before scanning.");
            return;
        }

        if (!TryParseDecimalInput(SamplingIntervalText, out double intervalSeconds))
        {
            ScanStatusText = "Sampling interval must be a valid number (for example, 2 or 0.5).";
            return;
        }

        if (!int.TryParse(
                MaxFramesPerClipText?.Trim(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int maxFramesPerClip))
        {
            ScanStatusText = "Maximum frames per clip must be a valid whole number (1-200).";
            return;
        }

        var draftRequest = new VideoScanRequest(
            SourceFolderPath: ScanFolderPath,
            UserPrompt: ScanPrompt,
            IncludeSubfolders: IncludeSubfolders,
            SamplingIntervalSeconds: intervalSeconds,
            MaxFramesPerClip: maxFramesPerClip,
            ExistingSidecarPolicy: ExistingSidecarPolicy.SkipExisting);

        ValidationResult scanValidation = _scanValidator.Validate(draftRequest, requireExistingFolder: true);
        if (!scanValidation.IsValid)
        {
            ScanStatusText = "Invalid scan input:\n" +
                             string.Join(Environment.NewLine, scanValidation.Errors.Select(e => $"- {e}"));
            return;
        }

        ScanStatusText = "Discovering video clips (read-only)...";
        IReadOnlyList<DiscoveredVideoClip> discoveredClips = await Task.Run(() =>
            _discoveryService.DiscoverClips(draftRequest.SourceFolderPath.Trim(), draftRequest.IncludeSubfolders));

        if (discoveredClips.Count == 0)
        {
            ScanStatusText = "No supported video clips (.mp4, .mov, .mkv, .avi, .mts, .m2ts, .mxf, .wmv) were found in the selected folder.";
            AppendScanLog("[INFO] 0 video clips discovered.");
            return;
        }

        ExistingSidecarPolicy policy = ExistingSidecarPolicy.SkipExisting;
        int existingCount = discoveredClips.Count(c => c.HasExistingSidecar);
        if (existingCount > 0)
        {
            ExistingSidecarUserChoice userChoice = _existingSidecarDialogService.PromptUser(
                existingCount,
                discoveredClips.Count);

            if (userChoice == ExistingSidecarUserChoice.Cancel)
            {
                ScanStatusText = "Scan cancelled by user prior to processing existing sidecars.";
                AppendScanLog("[INFO] Scan cancelled at existing-sidecar confirmation prompt.");
                return;
            }

            policy = userChoice == ExistingSidecarUserChoice.OverwriteExisting
                ? ExistingSidecarPolicy.OverwriteExisting
                : ExistingSidecarPolicy.SkipExisting;
        }

        VideoScanRequest finalRequest = draftRequest with { ExistingSidecarPolicy = policy };

        // Require explicit user confirmation (with abort) whenever the active Module 1 model is an online network profile.
        ResolvedAiEndpoint m1Endpoint = aiSettings.ResolveModule1Endpoint();
        if (m1Endpoint.IsOnline)
        {
            bool proceedOnline = _dialogService.ConfirmOnlineModelUsage(
                "Module 1: Video Clip Scan",
                m1Endpoint,
                "downscaled temporary JPEG frames (max 1024 px) and your scan prompt (original video files are NEVER uploaded)");
            if (!proceedOnline)
            {
                ScanStatusText = "Scan aborted by user before sending frames to online model.";
                AppendScanLog("[INFO] Scan aborted at online model confirmation prompt.");
                return;
            }
        }

        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        ScanTelemetryText = "AI Metrics: waiting for first AI request...";
        IsScanning = true;

        AppendScanLog(
            $"[START] Found {discoveredClips.Count} clip(s) ({existingCount} existing sidecars; policy: {policy}). Source media is strictly read-only.");

        var progress = new Progress<ScanProgressUpdate>(HandleScanProgressUpdate);

        try
        {
            ScanBatchSummary summary = await Task.Run(
                () => _scannerOrchestrator.ScanClipsAsync(
                    finalRequest,
                    discoveredClips,
                    aiSettings,
                    progress,
                    _scanCts.Token),
                CancellationToken.None);

            ScanProgressPercent = summary.WasCancelled ? ScanProgressPercent : 100.0;
            ScanStatusText = summary.WasCancelled
                ? $"Scan cancelled. Processed: {summary.ProcessedCount}, Skipped: {summary.SkippedCount}, Failed: {summary.FailedCount}."
                : $"Scan finished. Processed: {summary.ProcessedCount}, Skipped: {summary.SkippedCount}, Failed: {summary.FailedCount} (out of {summary.TotalDiscovered}).";

            if (summary.Telemetry is { RequestCount: > 0 })
            {
                ScanTelemetryText = summary.Telemetry.FormatCompactDisplay();
                AppendScanLog($"[METRICS] {ScanTelemetryText}");
            }

            AppendScanLog($"[DONE] {ScanStatusText}");
        }
        finally
        {
            IsScanning = false;
            _scanCts?.Dispose();
            _scanCts = null;
        }
    }

    private void CancelScan()
    {
        if (_scanCts is { IsCancellationRequested: false })
        {
            ScanStatusText = "Cancelling scan and cleaning up temporary frames...";
            AppendScanLog("[CANCEL] Cancellation requested by user...");
            _scanCts.Cancel();
        }
    }

    private void HandleScanProgressUpdate(ScanProgressUpdate update)
    {
        if (update.Telemetry is not null)
        {
            ScanTelemetryText = update.Telemetry.FormatCompactDisplay();
        }

        if (update.TotalClips > 0)
        {
            double clipBase = (double)Math.Max(0, update.CurrentClipIndex - 1) / update.TotalClips;
            double frameFraction = update.TotalFramesInClip > 0
                ? (double)update.CurrentFrameIndex / update.TotalFramesInClip
                : 0.0;
            double totalFraction = Math.Clamp(clipBase + (frameFraction / update.TotalClips), 0.0, 1.0);
            ScanProgressPercent = Math.Round(totalFraction * 100.0, 1);
        }

        if (!string.IsNullOrWhiteSpace(update.Message))
        {
            ScanStatusText = update.Message;
            string prefix = update.IsError ? "[ERROR]" : (update.IsWarning ? "[WARN]" : "[INFO]");
            AppendScanLog($"{prefix} {update.Message}");
        }
    }

    private void AppendScanLog(string line)
    {
        ScanLogEntries.Add($"{DateTime.Now:HH:mm:ss} {line}");
    }

    private void OnReelBuilderBusyChanged(object? sender, EventArgs e) => RefreshGlobalCommands();

    private void RefreshGlobalCommands()
    {
        _startScanCommand.RaiseCanExecuteChanged();
        _cancelScanCommand.RaiseCanExecuteChanged();
        _testConnectionCommand.RaiseCanExecuteChanged();
        _refreshAllModelsCommand.RaiseCanExecuteChanged();
        _checkAafEnvironmentCommand.RaiseCanExecuteChanged();
        _saveAiSettingsCommand.RaiseCanExecuteChanged();
        _clearBearerTokenCommand.RaiseCanExecuteChanged();
        _addNetworkModelCommand.RaiseCanExecuteChanged();
        _resetFrameMasterPromptCommand.RaiseCanExecuteChanged();
        _resetSummaryMasterPromptCommand.RaiseCanExecuteChanged();
        _resetAssemblyMasterPromptCommand.RaiseCanExecuteChanged();
        _resetVarietyPresetsCommand.RaiseCanExecuteChanged();
        (BrowseScanFolderCommand as RelayCommand)?.RaiseCanExecuteChanged();
        foreach (NetworkModelItemViewModel row in NetworkModels)
        {
            row.RaiseCommandStates();
        }
        ReelBuilder.RefreshCommandStates();
        VideoEditorSettings.RaiseCommandStates();
    }

    private static bool IsDefaultPrompt(string? value, string builtInDefault) =>
        string.IsNullOrWhiteSpace(value) ||
        string.Equals(
            value.Replace("\r\n", "\n").Trim(),
            builtInDefault.Replace("\r\n", "\n").Trim(),
            StringComparison.Ordinal);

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
        VideoEditorSettings.CancelPendingDownloadOnShutdown();
        VideoEditorSettings.SettingsSaved -= OnVideoEditorSettingsSaved;
        VideoEditor.Dispose();
        _editorProxyService.Dispose();
        ReelBuilder.BusyStateChanged -= OnReelBuilderBusyChanged;
        ReelBuilder.Dispose();

        try
        {
            _scanCts?.Cancel();
            _refreshCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore during shutdown.
        }

        _scanCts?.Dispose();
        _scanCts = null;
        _refreshCts?.Dispose();
        _refreshCts = null;
    }
}
