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
            string appDataDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _settingsFilePath = Path.Combine(appDataDir, "Rollkomat", "local-settings.json");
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

            return new LocalAiUserSettings(
                BaseUrl: baseUrl,
                ModelId: modelId,
                ApiBearerToken: token,
                Module2ModelId: module2ModelId,
                FrameAnalysisMasterPrompt: persisted.FrameAnalysisMasterPrompt?.Trim() ?? string.Empty,
                ClipSummaryMasterPrompt: persisted.ClipSummaryMasterPrompt?.Trim() ?? string.Empty,
                ReelAssemblyMasterPrompt: persisted.ReelAssemblyMasterPrompt?.Trim() ?? string.Empty,
                VarietyPresets: ReelVarietyPresetDefaults.NormalizeOrDefault(persisted.VarietyPresets));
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

        var payload = new PersistedLocalAiSettings
        {
            LocalAiBaseUrl = settings.BaseUrl?.Trim() ?? string.Empty,
            ModelId = settings.ModelId?.Trim() ?? string.Empty,
            Module2ModelId = settings.Module2ModelId?.Trim() ?? string.Empty,
            ProtectedApiBearerToken = protectedToken,
            FrameAnalysisMasterPrompt = settings.FrameAnalysisMasterPrompt?.Trim() ?? string.Empty,
            ClipSummaryMasterPrompt = settings.ClipSummaryMasterPrompt?.Trim() ?? string.Empty,
            ReelAssemblyMasterPrompt = settings.ReelAssemblyMasterPrompt?.Trim() ?? string.Empty,
            VarietyPresets = settings.EffectiveVarietyPresets.ToList()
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
    }
}
