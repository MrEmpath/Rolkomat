using System.Text.Json;

namespace Rollkomat.Core.Configuration;

/// <summary>
/// Persists user-specific LM Studio settings (including the DPAPI-protected Bearer Token,
/// Module 1/Module 2 preferred models, and optional Master Skill prompt overrides)
/// outside the Git repository under %LocalAppData%\Rollkomat\local-settings.json.
/// </summary>
public sealed class LocalAiSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _settingsFilePath;
    private readonly ITokenProtector _tokenProtector;

    public LocalAiSettingsStore(ITokenProtector tokenProtector, string? settingsFilePath = null)
    {
        _tokenProtector = tokenProtector ?? throw new ArgumentNullException(nameof(tokenProtector));

        if (!string.IsNullOrWhiteSpace(settingsFilePath))
        {
            _settingsFilePath = settingsFilePath;
        }
        else
        {
            // Portable standalone override: if a portable marker or settings file exists next to the executable,
            // store local settings inside <AppDir>\data\local-settings.json so the entire folder is self-contained.
            string portableDir = Path.Combine(AppContext.BaseDirectory, "data");
            string portableSettingsPath = Path.Combine(portableDir, "local-settings.json");
            string portableMarkerPath = Path.Combine(AppContext.BaseDirectory, "portable.mode");
            if (File.Exists(portableSettingsPath) || File.Exists(portableMarkerPath))
            {
                _settingsFilePath = portableSettingsPath;
            }
            else
            {
                string appDataDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                _settingsFilePath = Path.Combine(appDataDir, "Rollkomat", "local-settings.json");
            }
        }
    }

    /// <summary>
    /// Absolute path to the local user settings file outside the repository.
    /// </summary>
    public string SettingsFilePath => _settingsFilePath;

    /// <summary>
    /// Loads local overrides merged with non-secret defaults from <paramref name="defaults"/>.
    /// Falls back gracefully if the file is missing, malformed, or undecryptable.
    /// </summary>
    public LocalAiUserSettings Load(AppSettings defaults)
    {
        ArgumentNullException.ThrowIfNull(defaults);

        string fallbackUrl = string.IsNullOrWhiteSpace(defaults.LocalAiBaseUrl)
            ? "http://localhost:1234/v1"
            : defaults.LocalAiBaseUrl.Trim();
        string fallbackModel = defaults.DefaultModelId?.Trim() ?? string.Empty;

        if (!File.Exists(_settingsFilePath))
        {
            return new LocalAiUserSettings(fallbackUrl, fallbackModel, string.Empty);
        }

        try
        {
            string json = File.ReadAllText(_settingsFilePath);
            PersistedLocalAiSettings? persisted = JsonSerializer.Deserialize<PersistedLocalAiSettings>(json);
            if (persisted is null)
            {
                return new LocalAiUserSettings(fallbackUrl, fallbackModel, string.Empty);
            }

            string baseUrl = string.IsNullOrWhiteSpace(persisted.LocalAiBaseUrl)
                ? fallbackUrl
                : persisted.LocalAiBaseUrl.Trim();
            string modelId = persisted.ModelId?.Trim() ?? fallbackModel;
            string module2ModelId = persisted.Module2ModelId?.Trim() ?? string.Empty;

            string token = string.Empty;
            if (!string.IsNullOrWhiteSpace(persisted.ProtectedApiBearerToken))
            {
                try
                {
                    token = _tokenProtector.Unprotect(persisted.ProtectedApiBearerToken);
                }
                catch (Exception)
                {
                    // If the token was encrypted under a different Windows profile or corrupted,
                    // fall back cleanly to an empty token so the user can re-enter it in Settings.
                    token = string.Empty;
                }
            }

            var networkModels = new List<NetworkModelProfile>();
            if (persisted.NetworkModels is not null)
            {
                foreach (PersistedNetworkModelProfile? item in persisted.NetworkModels)
                {
                    if (item is null)
                    {
                        continue;
                    }

                    string profileToken = string.Empty;
                    if (!string.IsNullOrWhiteSpace(item.ProtectedApiBearerToken))
                    {
                        try
                        {
                            profileToken = _tokenProtector.Unprotect(item.ProtectedApiBearerToken);
                        }
                        catch (Exception)
                        {
                            // Fall back cleanly to empty token if encrypted under another Windows profile or corrupted.
                            profileToken = string.Empty;
                        }
                    }

                    string profileId = string.IsNullOrWhiteSpace(item.Id)
                        ? Guid.NewGuid().ToString("N")
                        : item.Id.Trim();

                    networkModels.Add(new NetworkModelProfile(
                        Id: profileId,
                        DisplayName: item.DisplayName?.Trim() ?? string.Empty,
                        BaseUrl: string.IsNullOrWhiteSpace(item.BaseUrl)
                            ? NetworkModelProfile.DefaultOpenRouterBaseUrl
                            : item.BaseUrl.Trim(),
                        ApiBearerToken: profileToken,
                        ModelId: item.ModelId?.Trim() ?? string.Empty));
                }
            }

            string m1NetworkId = persisted.Module1NetworkProfileId?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(m1NetworkId) &&
                !networkModels.Any(p => string.Equals(p.Id, m1NetworkId, StringComparison.OrdinalIgnoreCase)))
            {
                m1NetworkId = string.Empty;
            }

            string m2NetworkId = persisted.Module2NetworkProfileId?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(m2NetworkId) &&
                !networkModels.Any(p => string.Equals(p.Id, m2NetworkId, StringComparison.OrdinalIgnoreCase)))
            {
                m2NetworkId = string.Empty;
            }

            return new LocalAiUserSettings(
                BaseUrl: baseUrl,
                ModelId: modelId,
                ApiBearerToken: token,
                Module2ModelId: module2ModelId,
                FrameAnalysisMasterPrompt: persisted.FrameAnalysisMasterPrompt?.Trim() ?? string.Empty,
                ClipSummaryMasterPrompt: persisted.ClipSummaryMasterPrompt?.Trim() ?? string.Empty,
                ReelAssemblyMasterPrompt: persisted.ReelAssemblyMasterPrompt?.Trim() ?? string.Empty,
                VarietyPresets: ReelVarietyPresetDefaults.NormalizeOrDefault(persisted.VarietyPresets),
                NetworkModels: networkModels,
                Module1NetworkProfileId: m1NetworkId,
                Module2NetworkProfileId: m2NetworkId,
                SelectedTheme: AppThemeCatalog.ParseOrDefault(persisted.SelectedTheme),
                VideoEditorSettings: VideoEditorSettings.NormalizeOrDefault(persisted.VideoEditorSettings));
        }
        catch (Exception)
        {
            return new LocalAiUserSettings(fallbackUrl, fallbackModel, string.Empty);
        }
    }

    /// <summary>
    /// Saves LM Studio settings atomically using a temporary file and atomic replacement.
    /// </summary>
    public void Save(LocalAiUserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string? directory = Path.GetDirectoryName(_settingsFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string protectedToken = string.IsNullOrWhiteSpace(settings.ApiBearerToken)
            ? string.Empty
            : _tokenProtector.Protect(settings.ApiBearerToken.Trim());

        var persistedNetworkModels = new List<PersistedNetworkModelProfile>();
        foreach (NetworkModelProfile profile in settings.EffectiveNetworkModels)
        {
            string protectedProfileToken = string.IsNullOrWhiteSpace(profile.ApiBearerToken)
                ? string.Empty
                : _tokenProtector.Protect(profile.ApiBearerToken.Trim());

            persistedNetworkModels.Add(new PersistedNetworkModelProfile
            {
                Id = string.IsNullOrWhiteSpace(profile.Id) ? Guid.NewGuid().ToString("N") : profile.Id.Trim(),
                DisplayName = profile.DisplayName?.Trim() ?? string.Empty,
                BaseUrl = profile.BaseUrl?.Trim() ?? string.Empty,
                ProtectedApiBearerToken = protectedProfileToken,
                ModelId = profile.ModelId?.Trim() ?? string.Empty
            });
        }

        var payload = new PersistedLocalAiSettings
        {
            LocalAiBaseUrl = settings.BaseUrl?.Trim() ?? string.Empty,
            ModelId = settings.ModelId?.Trim() ?? string.Empty,
            Module2ModelId = settings.Module2ModelId?.Trim() ?? string.Empty,
            ProtectedApiBearerToken = protectedToken,
            FrameAnalysisMasterPrompt = settings.FrameAnalysisMasterPrompt?.Trim() ?? string.Empty,
            ClipSummaryMasterPrompt = settings.ClipSummaryMasterPrompt?.Trim() ?? string.Empty,
            ReelAssemblyMasterPrompt = settings.ReelAssemblyMasterPrompt?.Trim() ?? string.Empty,
            VarietyPresets = settings.EffectiveVarietyPresets.ToList(),
            NetworkModels = persistedNetworkModels,
            Module1NetworkProfileId = settings.Module1NetworkProfileId?.Trim() ?? string.Empty,
            Module2NetworkProfileId = settings.Module2NetworkProfileId?.Trim() ?? string.Empty,
            SelectedTheme = AppThemeCatalog.NormalizeOrDefault(settings.SelectedTheme).ToString(),
            VideoEditorSettings = settings.EffectiveVideoEditorSettings
        };

        string json = JsonSerializer.Serialize(payload, JsonOptions);
        string tempPath = $"{_settingsFilePath}.{Guid.NewGuid():N}.tmp";

        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _settingsFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException)
                {
                    // Best-effort cleanup of temp file.
                }
            }
        }
    }

    private sealed class PersistedLocalAiSettings
    {
        public string LocalAiBaseUrl { get; set; } = string.Empty;
        public string ModelId { get; set; } = string.Empty;
        public string Module2ModelId { get; set; } = string.Empty;
        public string ProtectedApiBearerToken { get; set; } = string.Empty;
        public string FrameAnalysisMasterPrompt { get; set; } = string.Empty;
        public string ClipSummaryMasterPrompt { get; set; } = string.Empty;
        public string ReelAssemblyMasterPrompt { get; set; } = string.Empty;
        public List<ReelVarietyPreset>? VarietyPresets { get; set; }
        public List<PersistedNetworkModelProfile>? NetworkModels { get; set; }
        public string Module1NetworkProfileId { get; set; } = string.Empty;
        public string Module2NetworkProfileId { get; set; } = string.Empty;
        public string SelectedTheme { get; set; } = string.Empty;
        public VideoEditorSettings? VideoEditorSettings { get; set; }
    }

    private sealed class PersistedNetworkModelProfile
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string BaseUrl { get; set; } = string.Empty;
        public string ProtectedApiBearerToken { get; set; } = string.Empty;
        public string ModelId { get; set; } = string.Empty;
    }
}
