using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using Microsoft.Win32;
using Rollkomat.App.Services;
using Rollkomat.Core.Ai;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain;
using Rollkomat.Core.Domain.Scanning;
using Rollkomat.Core.Scanning;
using Rollkomat.Core.Validation;

namespace Rollkomat.App.ViewModels;

/// <summary>
/// Main WPF ViewModel coordinating Module 1 (Local AI Video Scanner), LM Studio token/model settings,
/// and the starter Project Input Validation demo without blocking the UI thread.
/// </summary>
public sealed class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly LocalAiSettingsStore _aiSettingsStore;
    private readonly LocalAiSettingsValidator _aiSettingsValidator;
    private readonly ProjectInputValidator _projectValidator;
    private readonly VideoScanValidator _scanValidator;
    private readonly VideoFileDiscoveryService _discoveryService;
    private readonly ILocalAiClient _aiClient;
    private readonly VideoScannerOrchestrator _scannerOrchestrator;
    private readonly IExistingSidecarDialogService _existingSidecarDialogService;

    private readonly AsyncRelayCommand _testConnectionCommand;
    private readonly RelayCommand _saveAiSettingsCommand;
    private readonly RelayCommand _clearBearerTokenCommand;
    private readonly AsyncRelayCommand _startScanCommand;
    private readonly RelayCommand _cancelScanCommand;

    private CancellationTokenSource? _scanCts;
    private bool _isUpdatingPresetFields;
    private bool _disposed;

    // --- LM Studio Settings fields ---
    private string _localAiBaseUrl;
    private string _selectedModelId;
    private string _bearerTokenInput;
    private bool _hasSavedBearerToken;
    private bool _isTestingConnection;
    private string _settingsStatusText = "Configure your LM Studio URL, optional API Bearer Token, and test the connection.";

    // --- Module 1 Video Scanner fields ---
    private string _scanFolderPath = string.Empty;
    private bool _includeSubfolders = true;
    private string _scanPrompt = "Analyze these clips for sharp shots, energetic movement, and usable moments for a short-form reel.";
    private SamplingPreset _selectedSamplingPreset = SamplingPreset.Balanced;
    private string _samplingIntervalText = "2";
    private string _maxFramesPerClipText = "20";
    private bool _isScanning;
    private double _scanProgressPercent;
    private string _scanStatusText = "Select a folder with video clips, enter your prompt, and click 'Start Scan'.";

    // --- Starter Project Setup Validation fields ---
    private string _projectName = "SampleReel";
    private string _sourceFolderPath = string.Empty;
    private VideoResolutionPreset _selectedResolution = VideoResolutionPreset.FullHd1080p;
    private ExportFormat _selectedExportFormat = ExportFormat.Xml;
    private string _targetBpmText = string.Empty;
    private string _audioTrackPath = string.Empty;
    private string _editorPrompt = "Find sharp, dynamic shots and match pacing to the music.";
    private string _validationSummary = "Fill in project inputs and click 'Validate Project Input' to run defensive checks.";
    private bool _isLastValidationValid;

    public MainWindowViewModel(
        AppSettings settings,
        LocalAiSettingsStore aiSettingsStore,
        LocalAiSettingsValidator aiSettingsValidator,
        ProjectInputValidator projectValidator,
        VideoScanValidator scanValidator,
        VideoFileDiscoveryService discoveryService,
        ILocalAiClient aiClient,
        VideoScannerOrchestrator scannerOrchestrator,
        IExistingSidecarDialogService existingSidecarDialogService)
    {
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _aiSettingsStore = aiSettingsStore ?? throw new ArgumentNullException(nameof(aiSettingsStore));
        _aiSettingsValidator = aiSettingsValidator ?? throw new ArgumentNullException(nameof(aiSettingsValidator));
        _projectValidator = projectValidator ?? throw new ArgumentNullException(nameof(projectValidator));
        _scanValidator = scanValidator ?? throw new ArgumentNullException(nameof(scanValidator));
        _discoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
        _aiClient = aiClient ?? throw new ArgumentNullException(nameof(aiClient));
        _scannerOrchestrator = scannerOrchestrator ?? throw new ArgumentNullException(nameof(scannerOrchestrator));
        _existingSidecarDialogService = existingSidecarDialogService ?? throw new ArgumentNullException(nameof(existingSidecarDialogService));

        LocalAiUserSettings loadedAi = _aiSettingsStore.Load(settings);
        _localAiBaseUrl = loadedAi.BaseUrl;
        _selectedModelId = loadedAi.ModelId;
        _bearerTokenInput = loadedAi.ApiBearerToken;
        _hasSavedBearerToken = loadedAi.HasBearerToken;

        if (!string.IsNullOrWhiteSpace(_selectedModelId))
        {
            AvailableModels.Add(_selectedModelId);
        }

        _testConnectionCommand = new AsyncRelayCommand(
            TestConnectionAndLoadModelsAsync,
            canExecute: () => !IsTestingConnection && !IsScanning,
            onException: ex => SettingsStatusText = $"Connection test failed: {ex.Message}");

        _saveAiSettingsCommand = new RelayCommand(SaveAiSettings, canExecute: () => !IsTestingConnection && !IsScanning);
        _clearBearerTokenCommand = new RelayCommand(ClearBearerToken, canExecute: () => !IsTestingConnection && !IsScanning);

        BrowseScanFolderCommand = new RelayCommand(BrowseScanFolder, canExecute: () => !IsScanning);
        _startScanCommand = new AsyncRelayCommand(
            StartScanAsync,
            canExecute: () => !IsScanning && !IsTestingConnection,
            onException: ex =>
            {
                ScanStatusText = $"Unexpected scanner error: {ex.Message}";
                AppendScanLog($"[ERROR] {ex.Message}");
            });
        _cancelScanCommand = new RelayCommand(CancelScan, canExecute: () => IsScanning);

        BrowseFolderCommand = new RelayCommand(BrowseSourceFolder);
        BrowseAudioCommand = new RelayCommand(BrowseAudioTrack);
        ValidateCommand = new RelayCommand(ValidateInputs);
    }

    /// <summary>
    /// Raised when the user clears the saved Bearer token so the WPF PasswordBox clears immediately.
    /// </summary>
    public event EventHandler? BearerTokenCleared;

    public AppSettings Settings { get; }

    public string LocalSettingsFilePath => _aiSettingsStore.SettingsFilePath;

    public ObservableCollection<string> AvailableModels { get; } = [];

    public ObservableCollection<string> ScanLogEntries { get; } = [];

    public IReadOnlyList<SamplingPreset> AvailableSamplingPresets { get; } =
        Enum.GetValues<SamplingPreset>();

    public IReadOnlyList<VideoResolutionPreset> AvailableResolutions { get; } =
        Enum.GetValues<VideoResolutionPreset>();

    public IReadOnlyList<ExportFormat> AvailableExportFormats { get; } =
        Enum.GetValues<ExportFormat>();

    // =========================================================================
    // LM Studio Settings Properties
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
            string modelLabel = string.IsNullOrWhiteSpace(SelectedModelId) ? "(no model selected)" : SelectedModelId.Trim();
            string authLabel = !string.IsNullOrWhiteSpace(_bearerTokenInput) ? "Bearer Token ON" : "No Auth Token";
            return $"LM Studio: {LocalAiBaseUrl}  |  Model: {modelLabel}  |  Auth: {authLabel}";
        }
    }

    public bool IsTestingConnection
    {
        get => _isTestingConnection;
        private set
        {
            if (SetProperty(ref _isTestingConnection, value))
            {
                _testConnectionCommand.RaiseCanExecuteChanged();
                _saveAiSettingsCommand.RaiseCanExecuteChanged();
                _clearBearerTokenCommand.RaiseCanExecuteChanged();
                _startScanCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string SettingsStatusText
    {
        get => _settingsStatusText;
        private set => SetProperty(ref _settingsStatusText, value);
    }

    public ICommand TestConnectionCommand => _testConnectionCommand;
    public ICommand SaveAiSettingsCommand => _saveAiSettingsCommand;
    public ICommand ClearBearerTokenCommand => _clearBearerTokenCommand;

    /// <summary>
    /// Supplies the initially loaded token to populate the masked WPF PasswordBox on startup.
    /// </summary>
    public string GetInitialBearerToken() => _bearerTokenInput;

    /// <summary>
    /// Updates the in-memory Bearer token whenever the user edits the masked WPF PasswordBox.
    /// </summary>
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
                _startScanCommand.RaiseCanExecuteChanged();
                _cancelScanCommand.RaiseCanExecuteChanged();
                _testConnectionCommand.RaiseCanExecuteChanged();
                _saveAiSettingsCommand.RaiseCanExecuteChanged();
                _clearBearerTokenCommand.RaiseCanExecuteChanged();
                (BrowseScanFolderCommand as RelayCommand)?.RaiseCanExecuteChanged();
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
    // Starter Project Setup Validation Properties
    // =========================================================================

    public string ProjectName
    {
        get => _projectName;
        set => SetProperty(ref _projectName, value);
    }

    public string SourceFolderPath
    {
        get => _sourceFolderPath;
        set => SetProperty(ref _sourceFolderPath, value);
    }

    public VideoResolutionPreset SelectedResolution
    {
        get => _selectedResolution;
        set => SetProperty(ref _selectedResolution, value);
    }

    public ExportFormat SelectedExportFormat
    {
        get => _selectedExportFormat;
        set => SetProperty(ref _selectedExportFormat, value);
    }

    public string TargetBpmText
    {
        get => _targetBpmText;
        set => SetProperty(ref _targetBpmText, value);
    }

    public string AudioTrackPath
    {
        get => _audioTrackPath;
        set => SetProperty(ref _audioTrackPath, value);
    }

    public string EditorPrompt
    {
        get => _editorPrompt;
        set => SetProperty(ref _editorPrompt, value);
    }

    public string ValidationSummary
    {
        get => _validationSummary;
        private set => SetProperty(ref _validationSummary, value);
    }

    public bool IsLastValidationValid
    {
        get => _isLastValidationValid;
        private set => SetProperty(ref _isLastValidationValid, value);
    }

    public ICommand BrowseFolderCommand { get; }
    public ICommand BrowseAudioCommand { get; }
    public ICommand ValidateCommand { get; }

    // =========================================================================
    // LM Studio Settings Handlers
    // =========================================================================

    private LocalAiUserSettings BuildCurrentAiSettings() =>
        new(
            BaseUrl: LocalAiBaseUrl?.Trim() ?? string.Empty,
            ModelId: SelectedModelId?.Trim() ?? string.Empty,
            ApiBearerToken: _bearerTokenInput?.Trim() ?? string.Empty);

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
        SettingsStatusText = $"Connecting to {candidate.BaseUrl.TrimEnd('/')}/models...";

        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            LocalAiConnectionResult result = await _aiClient.TestConnectionAndListModelsAsync(candidate, timeoutCts.Token);

            if (result.IsSuccess)
            {
                string previousSelection = SelectedModelId;
                AvailableModels.Clear();

                foreach (string model in result.Models)
                {
                    AvailableModels.Add(model);
                }

                if (!string.IsNullOrWhiteSpace(previousSelection) &&
                    AvailableModels.Contains(previousSelection))
                {
                    SelectedModelId = previousSelection;
                }
                else if (AvailableModels.Count > 0)
                {
                    SelectedModelId = AvailableModels[0];
                }
            }

            SettingsStatusText = result.Message;
        }
        finally
        {
            IsTestingConnection = false;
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
            SettingsStatusText = candidate.HasBearerToken
                ? $"Settings saved to '{LocalSettingsFilePath}' (Bearer token encrypted with Windows DPAPI)."
                : $"Settings saved to '{LocalSettingsFilePath}' (no Bearer token stored).";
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
            AppendScanLog("[VALIDATION] Configure LM Studio Settings (URL & Vision model) before scanning.");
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
            double clipBase = (double)(Math.Max(0, update.CurrentClipIndex - 1)) / update.TotalClips;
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
        string timestamped = $"{DateTime.Now:HH:mm:ss} {line}";
        ScanLogEntries.Add(timestamped);
    }

    // =========================================================================
    // Starter Project Setup Validation Handlers
    // =========================================================================

    private void BrowseSourceFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select folder containing source video clips (read-only)"
        };

        if (dialog.ShowDialog() == true)
        {
            SourceFolderPath = dialog.FolderName;
        }
    }

    private void BrowseAudioTrack()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select MP3 audio track",
            Filter = "MP3 Audio (*.mp3)|*.mp3"
        };

        if (dialog.ShowDialog() == true)
        {
            AudioTrackPath = dialog.FileName;
        }
    }

    private void ValidateInputs()
    {
        double? parsedBpm = null;
        if (!string.IsNullOrWhiteSpace(TargetBpmText))
        {
            if (!TryParseDecimalInput(TargetBpmText, out double bpmValue))
            {
                IsLastValidationValid = false;
                ValidationSummary = "Validation failed:\n- Target BPM must be a valid number (for example, 120 or 128.5).";
                return;
            }

            parsedBpm = bpmValue;
        }

        var request = new ProjectInputRequest(
            ProjectName: ProjectName,
            SourceFolderPath: SourceFolderPath,
            ResolutionPreset: SelectedResolution,
            ExportFormat: SelectedExportFormat,
            EditorPrompt: EditorPrompt,
            TargetBpm: parsedBpm,
            AudioTrackPath: string.IsNullOrWhiteSpace(AudioTrackPath) ? null : AudioTrackPath);

        ValidationResult result = _projectValidator.Validate(request, requireExistingPaths: true);
        IsLastValidationValid = result.IsValid;

        if (result.IsValid)
        {
            ValidationSummary =
                $"Validation passed. Ready for future Module 2 execution ({SelectedResolution}, {SelectedExportFormat}). Source video files remain strictly read-only.";
        }
        else
        {
            string formattedErrors = string.Join(Environment.NewLine, result.Errors.Select(error => $"- {error}"));
            ValidationSummary = $"Validation failed:{Environment.NewLine}{formattedErrors}";
        }
    }

    private static bool TryParseDecimalInput(string? rawInput, out double value)
    {
        value = 0.0;
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return false;
        }

        // Support both '.' and Polish locale ',' decimal separators without allowing ambiguous thousand separators.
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
            _scanCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed during shutdown.
        }

        _scanCts?.Dispose();
        _scanCts = null;
    }
}
