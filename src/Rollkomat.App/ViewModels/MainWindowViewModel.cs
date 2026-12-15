using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using Microsoft.Win32;
using Rollkomat.App.Services;
using Rollkomat.Core.Ai;
using Rollkomat.Core.Assembly;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Export;
using Rollkomat.Core.Domain.Scanning;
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
    private readonly AafTimelineExporter _aafTimelineExporter;

    private readonly AsyncRelayCommand _testConnectionCommand;
    private readonly AsyncRelayCommand _checkAafEnvironmentCommand;
    private readonly RelayCommand _saveAiSettingsCommand;
    private readonly RelayCommand _clearBearerTokenCommand;
    private readonly RelayCommand _resetFrameMasterPromptCommand;
    private readonly RelayCommand _resetSummaryMasterPromptCommand;
    private readonly RelayCommand _resetAssemblyMasterPromptCommand;
    private readonly RelayCommand _resetVarietyPresetsCommand;
    private readonly AsyncRelayCommand _startScanCommand;
    private readonly RelayCommand _cancelScanCommand;

    private CancellationTokenSource? _scanCts;
    private bool _isUpdatingPresetFields;
    private bool _disposed;

    // --- LM Studio Settings & Master Prompts ---
    private string _localAiBaseUrl;
    private string _selectedModelId;
    private string _selectedModule2ModelId;
    private string _bearerTokenInput;
    private bool _hasSavedBearerToken;
    private string _frameAnalysisMasterPrompt;
    private string _clipSummaryMasterPrompt;
    private string _reelAssemblyMasterPrompt;
    private bool _isTestingConnection;
    private bool _isCheckingAaf;
    private string _settingsStatusText = "Configure your LM Studio URL, preferred Module 1 / Module 2 models, optional Bearer Token, and Master Prompts.";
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
        IModule2DialogService module2DialogService)
    {
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _aiSettingsStore = aiSettingsStore ?? throw new ArgumentNullException(nameof(aiSettingsStore));
        _aiSettingsValidator = aiSettingsValidator ?? throw new ArgumentNullException(nameof(aiSettingsValidator));
        _scanValidator = scanValidator ?? throw new ArgumentNullException(nameof(scanValidator));
        _discoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
        _aiClient = aiClient ?? throw new ArgumentNullException(nameof(aiClient));
        _scannerOrchestrator = scannerOrchestrator ?? throw new ArgumentNullException(nameof(scannerOrchestrator));
        _existingSidecarDialogService = existingSidecarDialogService ?? throw new ArgumentNullException(nameof(existingSidecarDialogService));
        _aafTimelineExporter = aafTimelineExporter ?? throw new ArgumentNullException(nameof(aafTimelineExporter));

        LocalAiUserSettings loadedAi = _aiSettingsStore.Load(settings);
        _localAiBaseUrl = loadedAi.BaseUrl;
        _selectedModelId = loadedAi.ModelId;
        _selectedModule2ModelId = loadedAi.Module2ModelId;
        _bearerTokenInput = loadedAi.ApiBearerToken;
        _hasSavedBearerToken = loadedAi.HasBearerToken;
        _frameAnalysisMasterPrompt = loadedAi.EffectiveFrameAnalysisPrompt;
        _clipSummaryMasterPrompt = loadedAi.EffectiveClipSummaryPrompt;
        _reelAssemblyMasterPrompt = loadedAi.EffectiveReelAssemblyPrompt;

        LoadVarietyPresetRows(loadedAi.EffectiveVarietyPresets);

        AddModelIfMissing(_selectedModelId);
        AddModelIfMissing(_selectedModule2ModelId);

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
            dialogService: module2DialogService);

        ReelBuilder.BusyStateChanged += OnReelBuilderBusyChanged;

        _testConnectionCommand = new AsyncRelayCommand(
            TestConnectionAndLoadModelsAsync,
            canExecute: () => !IsAnyOperationBusy,
            onException: ex => SettingsStatusText = $"Connection test failed: {ex.Message}");

        _checkAafEnvironmentCommand = new AsyncRelayCommand(
            CheckAafEnvironmentAsync,
            canExecute: () => !IsAnyOperationBusy,
            onException: ex => AafEnvironmentStatusText = $"AAF check failed: {ex.Message}");

        _saveAiSettingsCommand = new RelayCommand(SaveAiSettings, canExecute: () => !IsAnyOperationBusy);
        _clearBearerTokenCommand = new RelayCommand(ClearBearerToken, canExecute: () => !IsAnyOperationBusy);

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

    public AppSettings Settings { get; }

    public ReelBuilderViewModel ReelBuilder { get; }

    public string LocalSettingsFilePath => _aiSettingsStore.SettingsFilePath;

    public ObservableCollection<string> AvailableModels { get; } = [];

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
    /// Preferred LM Studio model for Module 1 (Video Analysis / Vision).
    /// </summary>
    public string SelectedModelId
    {
        get => _selectedModelId;
        set
        {
            if (SetProperty(ref _selectedModelId, value))
            {
                OnPropertyChanged(nameof(ActiveAiSummary));
            }
        }
    }

    /// <summary>
    /// Optional preferred LM Studio model for Module 2 (Reel Assembly / Text LLM).
    /// Falls back to <see cref="SelectedModelId"/> when empty.
    /// </summary>
    public string SelectedModule2ModelId
    {
        get => _selectedModule2ModelId;
        set
        {
            if (SetProperty(ref _selectedModule2ModelId, value))
            {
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
            string m1 = string.IsNullOrWhiteSpace(SelectedModelId) ? "(not set)" : SelectedModelId.Trim();
            string m2 = string.IsNullOrWhiteSpace(SelectedModule2ModelId)
                ? $"{m1} (fallback)"
                : SelectedModule2ModelId.Trim();
            string authLabel = !string.IsNullOrWhiteSpace(_bearerTokenInput) ? "Bearer ON" : "No Auth";
            return $"LM Studio: {LocalAiBaseUrl}  |  M1 Model: {m1}  |  M2 Model: {m2}  |  Auth: {authLabel}";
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
    public ICommand CheckAafEnvironmentCommand => _checkAafEnvironmentCommand;
    public ICommand SaveAiSettingsCommand => _saveAiSettingsCommand;
    public ICommand ClearBearerTokenCommand => _clearBearerTokenCommand;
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

        return new LocalAiUserSettings(
            BaseUrl: LocalAiBaseUrl?.Trim() ?? string.Empty,
            ModelId: SelectedModelId?.Trim() ?? string.Empty,
            ApiBearerToken: _bearerTokenInput?.Trim() ?? string.Empty,
            Module2ModelId: SelectedModule2ModelId?.Trim() ?? string.Empty,
            FrameAnalysisMasterPrompt: frameOverride,
            ClipSummaryMasterPrompt: summaryOverride,
            ReelAssemblyMasterPrompt: assemblyOverride,
            VarietyPresets: presets);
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

    private async Task TestConnectionAndLoadModelsAsync()
    {
        LocalAiUserSettings candidate = BuildCurrentAiSettings();
        ValidationResult validation = _aiSettingsValidator.Validate(candidate, requireModelId: false);
        if (!validation.IsValid)
        {
            SettingsStatusText = "Invalid settings:\n" + string.Join(Environment.NewLine, validation.Errors.Select(e => $"- {e}"));
            return;
        }

        IsTestingConnection = true;
        SettingsStatusText = $"Connecting to {candidate.BaseUrl} and querying local models...";

        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            LocalAiConnectionResult result = await _aiClient.TestConnectionAndListModelsAsync(candidate, timeoutCts.Token);

            if (result.IsSuccess)
            {
                string previousM1 = SelectedModelId;
                string previousM2 = SelectedModule2ModelId;

                AvailableModels.Clear();
                foreach (string model in result.Models)
                {
                    AvailableModels.Add(model);
                }

                string? matchedM1 = !string.IsNullOrWhiteSpace(previousM1)
                    ? AvailableModels.FirstOrDefault(m => string.Equals(m, previousM1.Trim(), StringComparison.OrdinalIgnoreCase))
                    : null;

                if (matchedM1 is not null)
                {
                    SelectedModelId = matchedM1;
                }
                else if (!string.IsNullOrWhiteSpace(previousM1))
                {
                    AddModelIfMissing(previousM1);
                    SelectedModelId = previousM1.Trim();
                }
                else if (AvailableModels.Count > 0)
                {
                    SelectedModelId = AvailableModels[0];
                }

                string? matchedM2 = !string.IsNullOrWhiteSpace(previousM2)
                    ? AvailableModels.FirstOrDefault(m => string.Equals(m, previousM2.Trim(), StringComparison.OrdinalIgnoreCase))
                    : null;

                if (matchedM2 is not null)
                {
                    SelectedModule2ModelId = matchedM2;
                }
                else if (!string.IsNullOrWhiteSpace(previousM2))
                {
                    AddModelIfMissing(previousM2);
                    SelectedModule2ModelId = previousM2.Trim();
                }
            }

            SettingsStatusText = result.Message;
        }
        finally
        {
            IsTestingConnection = false;
        }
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
            SettingsStatusText = candidate.HasBearerToken
                ? $"Settings, Variety Presets & Master Prompts saved to '{LocalSettingsFilePath}' (Bearer token encrypted via Windows DPAPI)."
                : $"Settings, Variety Presets & Master Prompts saved to '{LocalSettingsFilePath}' (no Bearer token stored).";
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

        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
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
        ScanStatusText = update.Message;

        if (update.TotalClips > 0)
        {
            double clipBase = (double)Math.Max(0, update.CurrentClipIndex - 1) / update.TotalClips;
            double frameFraction = update.TotalFramesInClip > 0
                ? (double)update.CurrentFrameIndex / update.TotalFramesInClip
                : 0.0;
            double totalFraction = Math.Clamp(clipBase + (frameFraction / update.TotalClips), 0.0, 1.0);
            ScanProgressPercent = Math.Round(totalFraction * 100.0, 1);
        }

        string prefix = update.IsError ? "[ERROR]" : (update.IsWarning ? "[WARN]" : "[INFO]");
        AppendScanLog($"{prefix} {update.Message}");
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
        _checkAafEnvironmentCommand.RaiseCanExecuteChanged();
        _saveAiSettingsCommand.RaiseCanExecuteChanged();
        _clearBearerTokenCommand.RaiseCanExecuteChanged();
        _resetFrameMasterPromptCommand.RaiseCanExecuteChanged();
        _resetSummaryMasterPromptCommand.RaiseCanExecuteChanged();
        _resetAssemblyMasterPromptCommand.RaiseCanExecuteChanged();
        _resetVarietyPresetsCommand.RaiseCanExecuteChanged();
        (BrowseScanFolderCommand as RelayCommand)?.RaiseCanExecuteChanged();
        ReelBuilder.RefreshCommandStates();
    }

    private void AddModelIfMissing(string? modelId)
    {
        if (!string.IsNullOrWhiteSpace(modelId) &&
            !AvailableModels.Contains(modelId.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            AvailableModels.Add(modelId.Trim());
        }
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
        ReelBuilder.BusyStateChanged -= OnReelBuilderBusyChanged;
        ReelBuilder.Dispose();

        try
        {
            _scanCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore during shutdown.
        }

        _scanCts?.Dispose();
        _scanCts = null;
    }
}
