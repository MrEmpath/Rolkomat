using System.Globalization;
using System.IO;
using System.Windows.Input;
using Microsoft.Win32;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Editor;
using Rollkomat.Core.Validation;

namespace Rollkomat.App.ViewModels;

/// <summary>
/// Display wrapper pairing a strongly typed enum value with a clear UI label in ComboBoxes.
/// </summary>
public sealed record EditorSettingOption<T>(T Value, string DisplayName);

/// <summary>
/// ViewModel for the dedicated "Video Editor Settings" tab, exposing standalone/portable paths,
/// RTX 3060 vs. Legacy/Low-End GPU (e.g. GT 540M) hardware presets, preview/audio/export tuning,
/// and read-only FFmpeg / GPU diagnostics.
/// </summary>
public sealed class VideoEditorSettingsViewModel : ObservableObject
{
    private readonly AppSettings _appSettings;
    private readonly VideoEditorSettingsValidator _validator;
    private readonly VideoEngineDiagnosticsService _diagnosticsService;
    private readonly Func<VideoEditorSettings, string?> _persistSettings;
    private readonly Func<bool> _isExternalBusy;

    private readonly AsyncRelayCommand _runDiagnosticsCommand;
    private readonly RelayCommand _applyRtxPresetCommand;
    private readonly RelayCommand _applyLegacyGpuPresetCommand;
    private readonly RelayCommand _applyAutoPresetCommand;
    private readonly RelayCommand _applyRecommendedProfileCommand;
    private readonly RelayCommand _saveCommand;
    private readonly RelayCommand _resetDefaultsCommand;

    private EditorHardwareProfile _hardwareProfile;
    private EditorPreviewQuality _previewQuality;
    private EditorPreviewFpsMode _previewFpsMode;
    private EditorHardwareDecoderMode _hardwareDecoderMode;
    private EditorSkiaBackendMode _skiaBackendMode;
    private string _decodeThreadsText = "0";
    private string _frameCacheSizeMbText = "512";
    private bool _autoProxy4KClips;
    private EditorAudioBackend _audioBackend;
    private string _audioLatencyMsText = "80";
    private int _audioSampleRate = 48000;
    private EditorSpeedAudioPolicy _speedAudioPolicy;
    private EditorExportEncoderMode _defaultExportEncoder;
    private EditorExportQualityPreset _defaultExportQuality;
    private bool _startMaximizedWidescreen = true;
    private bool _defaultSnapToBeats = true;
    private bool _defaultRippleEdit;
    private string _defaultTransitionDurationText = "0.4";
    private string _defaultStillDurationText = "3";
    private string _undoHistoryLimitText = "80";
    private string _portableFfmpegSharedPath = string.Empty;
    private string _portableCacheDirectory = string.Empty;
    private bool _preferPortableCache = true;
    private bool _isRunningDiagnostics;
    private EditorHardwareProfile? _lastRecommendedProfile;
    private string _statusText = "Tune Module 3 Video Editor performance for your GPU (RTX 3060 or legacy GT 540M CPU fallback) and portable standalone paths.";
    private string _diagnosticsReportText = "Click 'Check Video Engine & Portable Tools' to inspect portable FFmpeg, Shared DLLs (Stage 3B), hardware decoders, and NVENC encoders.";
    private string _resolvedPathsSummary = string.Empty;

    public VideoEditorSettingsViewModel(
        AppSettings appSettings,
        VideoEditorSettings initialSettings,
        VideoEditorSettingsValidator validator,
        VideoEngineDiagnosticsService diagnosticsService,
        Func<VideoEditorSettings, string?> persistSettings,
        Func<bool> isExternalBusy)
    {
        _appSettings = appSettings ?? throw new ArgumentNullException(nameof(appSettings));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        _diagnosticsService = diagnosticsService ?? throw new ArgumentNullException(nameof(diagnosticsService));
        _persistSettings = persistSettings ?? throw new ArgumentNullException(nameof(persistSettings));
        _isExternalBusy = isExternalBusy ?? throw new ArgumentNullException(nameof(isExternalBusy));

        AvailableHardwareProfiles =
        [
            new(EditorHardwareProfile.AutoDetect, "Auto-Detect (Balanced Workstation)"),
            new(EditorHardwareProfile.HighPerformanceRtx, "High Performance (NVIDIA RTX 3060 / Modern GPU)"),
            new(EditorHardwareProfile.LegacyLowEndGpuSafe, "Legacy / Low-End GPU Safe Mode (CPU Fallback — e.g. GT 540M)")
        ];

        AvailablePreviewQualities =
        [
            new(EditorPreviewQuality.Draft360p, "Draft (360p — Fastest / Legacy GPUs)"),
            new(EditorPreviewQuality.Half540p, "Half (540p — Balanced Default)"),
            new(EditorPreviewQuality.Hd720p, "HD (720p — Recommended for RTX 3060)"),
            new(EditorPreviewQuality.Full1080p, "Full (1080p — Sharpest Preview)")
        ];

        AvailablePreviewFpsModes =
        [
            new(EditorPreviewFpsMode.Fps15LowEnd, "15 FPS (Low-End CPU / GT 540M Safe)"),
            new(EditorPreviewFpsMode.Fps24, "24 FPS"),
            new(EditorPreviewFpsMode.Fps30, "30 FPS (Balanced)"),
            new(EditorPreviewFpsMode.MatchProjectFps, "Match Project FPS (Up to 60 FPS)")
        ];

        AvailableHardwareDecoders =
        [
            new(EditorHardwareDecoderMode.AutoD3D11ThenCpu, "Auto (D3D11VA GPU -> Automatic CPU Fallback)"),
            new(EditorHardwareDecoderMode.D3D11Va, "D3D11VA Hardware Decode"),
            new(EditorHardwareDecoderMode.CudaNvdec, "NVIDIA CUDA / NVDEC (RTX 3060)"),
            new(EditorHardwareDecoderMode.SoftwareCpuOnly, "Software CPU Only (Safest for GT 540M)")
        ];

        AvailableSkiaBackends =
        [
            new(EditorSkiaBackendMode.CpuRasterSafe, "CPU Raster (100% Compatible — Safe for GT 540M)"),
            new(EditorSkiaBackendMode.GpuHardware, "GPU Accelerated (Modern Direct3D/OpenGL GPUs)")
        ];

        AvailableAudioBackends =
        [
            new(EditorAudioBackend.WasapiShared, "WASAPI Shared (Low Latency Windows Audio)"),
            new(EditorAudioBackend.WaveOutFallback, "WaveOut Legacy Fallback (High Compatibility)")
        ];

        AvailableAudioSampleRates = [48000, 44100];

        AvailableSpeedAudioPolicies =
        [
            new(EditorSpeedAudioPolicy.AutoMuteWhenNotNormal, "Auto-Mute Original Audio when Speed != 1.0x"),
            new(EditorSpeedAudioPolicy.PitchPreservedTimeStretch, "Pitch-Preserved Time Stretch")
        ];

        AvailableExportEncoders =
        [
            new(EditorExportEncoderMode.AutoNvencThenCpu, "Auto (NVIDIA NVENC -> CPU libx264 Fallback)"),
            new(EditorExportEncoderMode.NvencH264, "NVIDIA NVENC H.264 (RTX 3060 Fastest)"),
            new(EditorExportEncoderMode.NvencHevc, "NVIDIA NVENC HEVC / H.265"),
            new(EditorExportEncoderMode.CpuLibx264, "CPU Software H.264 (libx264 — Works on Every PC)")
        ];

        AvailableExportQualities =
        [
            new(EditorExportQualityPreset.Balanced, "Balanced (Fast, Social Media Ready)"),
            new(EditorExportQualityPreset.High, "High Quality (Recommended)"),
            new(EditorExportQualityPreset.Archival, "Archival / Near-Lossless")
        ];

        LoadFromSettings(VideoEditorSettings.NormalizeOrDefault(initialSettings));

        _runDiagnosticsCommand = new AsyncRelayCommand(
            RunDiagnosticsAsync,
            canExecute: () => !IsRunningDiagnostics && !_isExternalBusy(),
            onException: ex => DiagnosticsReportText = $"Diagnostics failed: {ex.Message}");

        _applyRtxPresetCommand = new RelayCommand(
            () =>
            {
                LoadFromSettings(VideoEditorSettings.CreateHighPerformanceRtxPreset(BuildSettingsOrDefault()));
                StatusText = "Applied High Performance (RTX 3060) preset. Click 'Save Video Editor Settings' to persist.";
            },
            canExecute: () => !IsRunningDiagnostics);

        _applyLegacyGpuPresetCommand = new RelayCommand(
            () =>
            {
                LoadFromSettings(VideoEditorSettings.CreateLegacyLowEndGpuPreset(BuildSettingsOrDefault()));
                StatusText = "Applied Legacy / Low-End GPU Safe Mode (GT 540M CPU fallback) preset. Click 'Save Video Editor Settings' to persist.";
            },
            canExecute: () => !IsRunningDiagnostics);

        _applyAutoPresetCommand = new RelayCommand(
            () =>
            {
                LoadFromSettings(VideoEditorSettings.CreateDefault());
                StatusText = "Applied Auto-Detect balanced defaults. Click 'Save Video Editor Settings' to persist.";
            },
            canExecute: () => !IsRunningDiagnostics);

        _applyRecommendedProfileCommand = new RelayCommand(
            () =>
            {
                if (_lastRecommendedProfile == EditorHardwareProfile.HighPerformanceRtx)
                {
                    _applyRtxPresetCommand.Execute(null);
                }
                else
                {
                    _applyLegacyGpuPresetCommand.Execute(null);
                }
            },
            canExecute: () => !IsRunningDiagnostics && _lastRecommendedProfile.HasValue);

        _saveCommand = new RelayCommand(SaveSettings, canExecute: () => !IsRunningDiagnostics && !_isExternalBusy());
        _resetDefaultsCommand = new RelayCommand(
            () =>
            {
                LoadFromSettings(VideoEditorSettings.CreateDefault());
                StatusText = "Restored default Video Editor Settings. Click 'Save Video Editor Settings' to persist.";
            },
            canExecute: () => !IsRunningDiagnostics);

        BrowseFfmpegFolderCommand = new RelayCommand(BrowseFfmpegFolder, canExecute: () => !IsRunningDiagnostics);
        BrowseCacheFolderCommand = new RelayCommand(BrowseCacheFolder, canExecute: () => !IsRunningDiagnostics);
        ClearFfmpegFolderCommand = new RelayCommand(() => PortableFfmpegSharedPath = string.Empty, canExecute: () => !IsRunningDiagnostics);
        ClearCacheFolderCommand = new RelayCommand(() => PortableCacheDirectory = string.Empty, canExecute: () => !IsRunningDiagnostics);
    }

    /// <summary>
    /// Raised whenever validated Video Editor settings are saved so Module 3 and MainWindow update immediately.
    /// </summary>
    public event EventHandler<VideoEditorSettings>? SettingsSaved;

    public IReadOnlyList<EditorSettingOption<EditorHardwareProfile>> AvailableHardwareProfiles { get; }
    public IReadOnlyList<EditorSettingOption<EditorPreviewQuality>> AvailablePreviewQualities { get; }
    public IReadOnlyList<EditorSettingOption<EditorPreviewFpsMode>> AvailablePreviewFpsModes { get; }
    public IReadOnlyList<EditorSettingOption<EditorHardwareDecoderMode>> AvailableHardwareDecoders { get; }
    public IReadOnlyList<EditorSettingOption<EditorSkiaBackendMode>> AvailableSkiaBackends { get; }
    public IReadOnlyList<EditorSettingOption<EditorAudioBackend>> AvailableAudioBackends { get; }
    public IReadOnlyList<int> AvailableAudioSampleRates { get; }
    public IReadOnlyList<EditorSettingOption<EditorSpeedAudioPolicy>> AvailableSpeedAudioPolicies { get; }
    public IReadOnlyList<EditorSettingOption<EditorExportEncoderMode>> AvailableExportEncoders { get; }
    public IReadOnlyList<EditorSettingOption<EditorExportQualityPreset>> AvailableExportQualities { get; }

    public EditorSettingOption<EditorHardwareProfile> SelectedHardwareProfile
    {
        get => AvailableHardwareProfiles.First(o => o.Value == _hardwareProfile);
        set
        {
            if (value is not null && SetProperty(ref _hardwareProfile, value.Value))
            {
                OnPropertyChanged();
            }
        }
    }

    public EditorSettingOption<EditorPreviewQuality> SelectedPreviewQuality
    {
        get => AvailablePreviewQualities.First(o => o.Value == _previewQuality);
        set
        {
            if (value is not null && SetProperty(ref _previewQuality, value.Value))
            {
                OnPropertyChanged();
            }
        }
    }

    public EditorSettingOption<EditorPreviewFpsMode> SelectedPreviewFpsMode
    {
        get => AvailablePreviewFpsModes.First(o => o.Value == _previewFpsMode);
        set
        {
            if (value is not null && SetProperty(ref _previewFpsMode, value.Value))
            {
                OnPropertyChanged();
            }
        }
    }

    public EditorSettingOption<EditorHardwareDecoderMode> SelectedHardwareDecoder
    {
        get => AvailableHardwareDecoders.First(o => o.Value == _hardwareDecoderMode);
        set
        {
            if (value is not null && SetProperty(ref _hardwareDecoderMode, value.Value))
            {
                OnPropertyChanged();
            }
        }
    }

    public EditorSettingOption<EditorSkiaBackendMode> SelectedSkiaBackend
    {
        get => AvailableSkiaBackends.First(o => o.Value == _skiaBackendMode);
        set
        {
            if (value is not null && SetProperty(ref _skiaBackendMode, value.Value))
            {
                OnPropertyChanged();
            }
        }
    }

    public string DecodeThreadsText
    {
        get => _decodeThreadsText;
        set => SetProperty(ref _decodeThreadsText, value);
    }

    public string FrameCacheSizeMbText
    {
        get => _frameCacheSizeMbText;
        set => SetProperty(ref _frameCacheSizeMbText, value);
    }

    public bool AutoProxy4KClips
    {
        get => _autoProxy4KClips;
        set => SetProperty(ref _autoProxy4KClips, value);
    }

    public EditorSettingOption<EditorAudioBackend> SelectedAudioBackend
    {
        get => AvailableAudioBackends.First(o => o.Value == _audioBackend);
        set
        {
            if (value is not null && SetProperty(ref _audioBackend, value.Value))
            {
                OnPropertyChanged();
            }
        }
    }

    public string AudioLatencyMsText
    {
        get => _audioLatencyMsText;
        set => SetProperty(ref _audioLatencyMsText, value);
    }

    public int AudioSampleRate
    {
        get => _audioSampleRate;
        set => SetProperty(ref _audioSampleRate, value);
    }

    public EditorSettingOption<EditorSpeedAudioPolicy> SelectedSpeedAudioPolicy
    {
        get => AvailableSpeedAudioPolicies.First(o => o.Value == _speedAudioPolicy);
        set
        {
            if (value is not null && SetProperty(ref _speedAudioPolicy, value.Value))
            {
                OnPropertyChanged();
            }
        }
    }

    public EditorSettingOption<EditorExportEncoderMode> SelectedExportEncoder
    {
        get => AvailableExportEncoders.First(o => o.Value == _defaultExportEncoder);
        set
        {
            if (value is not null && SetProperty(ref _defaultExportEncoder, value.Value))
            {
                OnPropertyChanged();
            }
        }
    }

    public EditorSettingOption<EditorExportQualityPreset> SelectedExportQuality
    {
        get => AvailableExportQualities.First(o => o.Value == _defaultExportQuality);
        set
        {
            if (value is not null && SetProperty(ref _defaultExportQuality, value.Value))
            {
                OnPropertyChanged();
            }
        }
    }

    public bool StartMaximizedWidescreen
    {
        get => _startMaximizedWidescreen;
        set => SetProperty(ref _startMaximizedWidescreen, value);
    }

    public bool DefaultSnapToBeats
    {
        get => _defaultSnapToBeats;
        set => SetProperty(ref _defaultSnapToBeats, value);
    }

    public bool DefaultRippleEdit
    {
        get => _defaultRippleEdit;
        set => SetProperty(ref _defaultRippleEdit, value);
    }

    public string DefaultTransitionDurationText
    {
        get => _defaultTransitionDurationText;
        set => SetProperty(ref _defaultTransitionDurationText, value);
    }

    public string DefaultStillDurationText
    {
        get => _defaultStillDurationText;
        set => SetProperty(ref _defaultStillDurationText, value);
    }

    public string UndoHistoryLimitText
    {
        get => _undoHistoryLimitText;
        set => SetProperty(ref _undoHistoryLimitText, value);
    }

    public string PortableFfmpegSharedPath
    {
        get => _portableFfmpegSharedPath;
        set
        {
            if (SetProperty(ref _portableFfmpegSharedPath, value))
            {
                RefreshResolvedPathsSummary();
            }
        }
    }

    public string PortableCacheDirectory
    {
        get => _portableCacheDirectory;
        set
        {
            if (SetProperty(ref _portableCacheDirectory, value))
            {
                RefreshResolvedPathsSummary();
            }
        }
    }

    public bool PreferPortableCache
    {
        get => _preferPortableCache;
        set
        {
            if (SetProperty(ref _preferPortableCache, value))
            {
                RefreshResolvedPathsSummary();
            }
        }
    }

    public bool IsRunningDiagnostics
    {
        get => _isRunningDiagnostics;
        private set
        {
            if (SetProperty(ref _isRunningDiagnostics, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string DiagnosticsReportText
    {
        get => _diagnosticsReportText;
        private set => SetProperty(ref _diagnosticsReportText, value);
    }

    public string ResolvedPathsSummary
    {
        get => _resolvedPathsSummary;
        private set => SetProperty(ref _resolvedPathsSummary, value);
    }

    public ICommand RunDiagnosticsCommand => _runDiagnosticsCommand;
    public ICommand ApplyRtxPresetCommand => _applyRtxPresetCommand;
    public ICommand ApplyLegacyGpuPresetCommand => _applyLegacyGpuPresetCommand;
    public ICommand ApplyAutoPresetCommand => _applyAutoPresetCommand;
    public ICommand ApplyRecommendedProfileCommand => _applyRecommendedProfileCommand;
    public ICommand SaveCommand => _saveCommand;
    public ICommand ResetDefaultsCommand => _resetDefaultsCommand;
    public ICommand BrowseFfmpegFolderCommand { get; }
    public ICommand BrowseCacheFolderCommand { get; }
    public ICommand ClearFfmpegFolderCommand { get; }
    public ICommand ClearCacheFolderCommand { get; }

    /// <summary>
    /// Builds a validated <see cref="VideoEditorSettings"/> snapshot from current UI inputs,
    /// falling back to safe normalized defaults if an unedited field is currently malformed.
    /// </summary>
    public VideoEditorSettings BuildSettingsOrDefault()
    {
        TryBuildSettings(out VideoEditorSettings? built, out _);
        return VideoEditorSettings.NormalizeOrDefault(built);
    }

    /// <summary>
    /// Updates preview quality cleanly when changed from Module 3's quick preview toolbar.
    /// </summary>
    public void UpdatePreviewQualityQuick(EditorPreviewQuality quality)
    {
        if (!Enum.IsDefined(quality) || _previewQuality == quality)
        {
            return;
        }

        _previewQuality = quality;
        OnPropertyChanged(nameof(SelectedPreviewQuality));
        VideoEditorSettings updated = BuildSettingsOrDefault();
        _persistSettings(updated);
        SettingsSaved?.Invoke(this, updated);
    }

    public void RaiseCommandStates()
    {
        _runDiagnosticsCommand.RaiseCanExecuteChanged();
        _applyRtxPresetCommand.RaiseCanExecuteChanged();
        _applyLegacyGpuPresetCommand.RaiseCanExecuteChanged();
        _applyAutoPresetCommand.RaiseCanExecuteChanged();
        _applyRecommendedProfileCommand.RaiseCanExecuteChanged();
        _saveCommand.RaiseCanExecuteChanged();
        _resetDefaultsCommand.RaiseCanExecuteChanged();
    }

    private void LoadFromSettings(VideoEditorSettings settings)
    {
        _hardwareProfile = settings.HardwareProfile;
        _previewQuality = settings.PreviewQuality;
        _previewFpsMode = settings.PreviewFpsMode;
        _hardwareDecoderMode = settings.HardwareDecoderMode;
        _skiaBackendMode = settings.SkiaBackendMode;
        _decodeThreadsText = settings.DecodeThreads.ToString(CultureInfo.InvariantCulture);
        _frameCacheSizeMbText = settings.FrameCacheSizeMb.ToString(CultureInfo.InvariantCulture);
        _autoProxy4KClips = settings.AutoProxy4KClips;
        _audioBackend = settings.AudioBackend;
        _audioLatencyMsText = settings.AudioLatencyMs.ToString(CultureInfo.InvariantCulture);
        _audioSampleRate = settings.AudioSampleRate;
        _speedAudioPolicy = settings.SpeedAudioPolicy;
        _defaultExportEncoder = settings.DefaultExportEncoder;
        _defaultExportQuality = settings.DefaultExportQuality;
        _startMaximizedWidescreen = settings.StartMaximizedWidescreen;
        _defaultSnapToBeats = settings.DefaultSnapToBeats;
        _defaultRippleEdit = settings.DefaultRippleEdit;
        _defaultTransitionDurationText = settings.DefaultTransitionDurationSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        _defaultStillDurationText = settings.DefaultStillDurationSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        _undoHistoryLimitText = settings.UndoHistoryLimit.ToString(CultureInfo.InvariantCulture);
        _portableFfmpegSharedPath = settings.PortableFfmpegSharedPath;
        _portableCacheDirectory = settings.PortableCacheDirectory;
        _preferPortableCache = settings.PreferPortableCache;

        OnPropertyChanged(nameof(SelectedHardwareProfile));
        OnPropertyChanged(nameof(SelectedPreviewQuality));
        OnPropertyChanged(nameof(SelectedPreviewFpsMode));
        OnPropertyChanged(nameof(SelectedHardwareDecoder));
        OnPropertyChanged(nameof(SelectedSkiaBackend));
        OnPropertyChanged(nameof(DecodeThreadsText));
        OnPropertyChanged(nameof(FrameCacheSizeMbText));
        OnPropertyChanged(nameof(AutoProxy4KClips));
        OnPropertyChanged(nameof(SelectedAudioBackend));
        OnPropertyChanged(nameof(AudioLatencyMsText));
        OnPropertyChanged(nameof(AudioSampleRate));
        OnPropertyChanged(nameof(SelectedSpeedAudioPolicy));
        OnPropertyChanged(nameof(SelectedExportEncoder));
        OnPropertyChanged(nameof(SelectedExportQuality));
        OnPropertyChanged(nameof(StartMaximizedWidescreen));
        OnPropertyChanged(nameof(DefaultSnapToBeats));
        OnPropertyChanged(nameof(DefaultRippleEdit));
        OnPropertyChanged(nameof(DefaultTransitionDurationText));
        OnPropertyChanged(nameof(DefaultStillDurationText));
        OnPropertyChanged(nameof(UndoHistoryLimitText));
        OnPropertyChanged(nameof(PortableFfmpegSharedPath));
        OnPropertyChanged(nameof(PortableCacheDirectory));
        OnPropertyChanged(nameof(PreferPortableCache));

        RefreshResolvedPathsSummary();
    }

    private bool TryBuildSettings(out VideoEditorSettings? settings, out List<string> parseErrors)
    {
        parseErrors = [];

        if (!int.TryParse(DecodeThreadsText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int decodeThreads))
        {
            parseErrors.Add("Decode threads must be an integer (0 = Auto, 1-32).");
        }

        if (!int.TryParse(FrameCacheSizeMbText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int frameCacheMb))
        {
            parseErrors.Add("Frame cache size (MB) must be an integer (64-2048).");
        }

        if (!int.TryParse(AudioLatencyMsText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int audioLatencyMs))
        {
            parseErrors.Add("Audio latency (ms) must be an integer (40-250).");
        }

        if (!TryParseDecimal(DefaultTransitionDurationText, out double transitionDur))
        {
            parseErrors.Add("Default transition duration (s) must be a valid decimal number.");
        }

        if (!TryParseDecimal(DefaultStillDurationText, out double stillDur))
        {
            parseErrors.Add("Default still image duration (s) must be a valid decimal number.");
        }

        if (!int.TryParse(UndoHistoryLimitText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int undoLimit))
        {
            parseErrors.Add("Undo history limit must be an integer (20-200).");
        }

        settings = new VideoEditorSettings(
            HardwareProfile: _hardwareProfile,
            PreviewQuality: _previewQuality,
            PreviewFpsMode: _previewFpsMode,
            HardwareDecoderMode: _hardwareDecoderMode,
            SkiaBackendMode: _skiaBackendMode,
            DecodeThreads: decodeThreads,
            FrameCacheSizeMb: frameCacheMb,
            AutoProxy4KClips: _autoProxy4KClips,
            AudioBackend: _audioBackend,
            AudioLatencyMs: audioLatencyMs,
            AudioSampleRate: _audioSampleRate,
            SpeedAudioPolicy: _speedAudioPolicy,
            DefaultExportEncoder: _defaultExportEncoder,
            DefaultExportQuality: _defaultExportQuality,
            StartMaximizedWidescreen: _startMaximizedWidescreen,
            DefaultSnapToBeats: _defaultSnapToBeats,
            DefaultRippleEdit: _defaultRippleEdit,
            DefaultTransitionDurationSeconds: transitionDur,
            DefaultStillDurationSeconds: stillDur,
            UndoHistoryLimit: undoLimit,
            PortableFfmpegSharedPath: _portableFfmpegSharedPath?.Trim() ?? string.Empty,
            PortableCacheDirectory: _portableCacheDirectory?.Trim() ?? string.Empty,
            PreferPortableCache: _preferPortableCache);

        return parseErrors.Count == 0;
    }

    private void SaveSettings()
    {
        if (!TryBuildSettings(out VideoEditorSettings? candidate, out List<string> parseErrors))
        {
            StatusText = "Cannot save Video Editor Settings:\n" + string.Join(Environment.NewLine, parseErrors.Select(e => $"- {e}"));
            return;
        }

        ValidationResult result = _validator.Validate(candidate);
        if (!result.IsValid)
        {
            StatusText = "Cannot save Video Editor Settings:\n" + string.Join(Environment.NewLine, result.Errors.Select(e => $"- {e}"));
            return;
        }

        VideoEditorSettings normalized = VideoEditorSettings.NormalizeOrDefault(candidate);
        string? persistError = _persistSettings(normalized);
        SettingsSaved?.Invoke(this, normalized);
        RefreshResolvedPathsSummary();
        StatusText = string.IsNullOrWhiteSpace(persistError)
            ? $"Saved Video Editor Settings ({SelectedHardwareProfile.DisplayName}, Preview {SelectedPreviewQuality.DisplayName})."
            : $"Applied settings for this session, but saving to disk failed: {persistError}";
    }

    private async Task RunDiagnosticsAsync()
    {
        IsRunningDiagnostics = true;
        DiagnosticsReportText = "Inspecting portable FFmpeg binaries, Shared DLLs, and GPU acceleration capabilities...";
        try
        {
            VideoEditorSettings current = BuildSettingsOrDefault();
            VideoEngineDiagnosticsReport report = await Task.Run(
                () => _diagnosticsService.RunDiagnosticsAsync(_appSettings, current, CancellationToken.None));

            _lastRecommendedProfile = report.RecommendedProfile;
            DiagnosticsReportText = report.FormattedReport;
            RefreshResolvedPathsSummary();
            StatusText = report.IsFfmpegAvailable
                ? "Video Engine diagnostics complete."
                : "FFmpeg was not detected — place portable binaries in <AppDir>\\ffmpeg\\ or install FFmpeg in PATH.";
        }
        finally
        {
            IsRunningDiagnostics = false;
        }
    }

    private void BrowseFfmpegFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select portable FFmpeg / FFmpeg Shared DLL folder (optional)"
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            PortableFfmpegSharedPath = dialog.FolderName;
        }
    }

    private void BrowseCacheFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select custom portable cache/proxy directory (optional)"
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            PortableCacheDirectory = dialog.FolderName;
        }
    }

    private void RefreshResolvedPathsSummary()
    {
        PortableToolResolution resolved = PortableToolPathResolver.Resolve(_appSettings, BuildSettingsOrDefault());
        string dllStatus = resolved.MissingSharedDllPrefixes.Count == 0 && !string.IsNullOrWhiteSpace(resolved.FfmpegSharedDllDirectory)
            ? $"Ready ({resolved.FfmpegSharedDllDirectory})"
            : $"Not staged yet (Stage 3B — place DLLs in {Path.Combine(AppContext.BaseDirectory, "ffmpeg")})";

        ResolvedPathsSummary =
            $"Active FFmpeg: {resolved.FfmpegExecutablePath} ({(resolved.IsFfmpegPortable ? "Portable" : "System/Config")})\n" +
            $"Active FFprobe: {resolved.FfprobeExecutablePath}\n" +
            $"FFmpeg Shared DLLs: {dllStatus}\n" +
            $"Active Cache Dir: {resolved.CacheDirectoryPath} ({(resolved.IsCachePortable ? "Portable" : "System Temp")})";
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
}
