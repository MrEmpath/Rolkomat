using Rollkomat.Core.Ai;
using Rollkomat.Core.Domain.Assembly;

namespace Rollkomat.Core.Configuration;

/// <summary>
/// Runtime user settings for connecting to LM Studio (or another OpenAI-compatible local server),
/// configuring preferred models per module, customizing Master Skill system prompts, and tuning Module 2 variety presets.
/// Stored outside Git in %LocalAppData%\Rollkomat\local-settings.json with DPAPI-encrypted token protection.
/// </summary>
public sealed record LocalAiUserSettings(
    string BaseUrl,
    string ModelId,
    string ApiBearerToken,
    string Module2ModelId = "",
    string FrameAnalysisMasterPrompt = "",
    string ClipSummaryMasterPrompt = "",
    string ReelAssemblyMasterPrompt = "",
    IReadOnlyList<ReelVarietyPreset>? VarietyPresets = null,
    IReadOnlyList<NetworkModelProfile>? NetworkModels = null,
    string Module1NetworkProfileId = "",
    string Module2NetworkProfileId = "",
    AppTheme SelectedTheme = AppTheme.StudioSlate,
    VideoEditorSettings? VideoEditorSettings = null)
{
    /// <summary>
    /// True when a non-whitespace Bearer token is configured and should be sent as an Authorization header.
    /// </summary>
    public bool HasBearerToken => !string.IsNullOrWhiteSpace(ApiBearerToken);

    /// <summary>
    /// Manually added remote/network OpenAI-compatible model profiles (empty when none configured).
    /// </summary>
    public IReadOnlyList<NetworkModelProfile> EffectiveNetworkModels =>
        NetworkModels ?? Array.Empty<NetworkModelProfile>();

    /// <summary>
    /// Preferred model ID for Module 1 (Video Analysis / Vision), resolving online profile when selected.
    /// </summary>
    public string EffectiveModule1ModelId => ResolveModule1Endpoint().ModelId;

    /// <summary>
    /// Preferred model ID for Module 2 (Reel Assembly / Text LLM), resolving online profile when selected
    /// and falling back to Module 1 (including its online endpoint/token) when left blank.
    /// </summary>
    public string EffectiveModule2ModelId => ResolveModule2Endpoint().ModelId;

    /// <summary>
    /// Resolves the active execution endpoint (local LM Studio or online network profile) for Module 1.
    /// </summary>
    public ResolvedAiEndpoint ResolveModule1Endpoint()
    {
        if (!string.IsNullOrWhiteSpace(Module1NetworkProfileId))
        {
            NetworkModelProfile? profile = FindNetworkProfile(Module1NetworkProfileId);
            if (profile is not null)
            {
                return new ResolvedAiEndpoint(
                    BaseUrl: profile.BaseUrl?.Trim() ?? string.Empty,
                    ApiBearerToken: profile.ApiBearerToken?.Trim() ?? string.Empty,
                    ModelId: profile.ModelId?.Trim() ?? string.Empty,
                    IsOnline: true,
                    DisplayLabel: profile.DropdownDisplayName,
                    NetworkProfileId: profile.Id);
            }
        }

        string localModel = ModelId?.Trim() ?? string.Empty;
        return new ResolvedAiEndpoint(
            BaseUrl: BaseUrl?.Trim() ?? string.Empty,
            ApiBearerToken: ApiBearerToken?.Trim() ?? string.Empty,
            ModelId: localModel,
            IsOnline: false,
            DisplayLabel: string.IsNullOrWhiteSpace(localModel) ? "(not set)" : $"[LM Studio] {localModel}",
            NetworkProfileId: null);
    }

    /// <summary>
    /// Resolves the active execution endpoint (local LM Studio or online network profile) for Module 2.
    /// Falls back to Module 1 (preserving its local or online endpoint) when no Module 2 model is configured.
    /// </summary>
    public ResolvedAiEndpoint ResolveModule2Endpoint()
    {
        if (!string.IsNullOrWhiteSpace(Module2NetworkProfileId))
        {
            NetworkModelProfile? profile = FindNetworkProfile(Module2NetworkProfileId);
            if (profile is not null)
            {
                return new ResolvedAiEndpoint(
                    BaseUrl: profile.BaseUrl?.Trim() ?? string.Empty,
                    ApiBearerToken: profile.ApiBearerToken?.Trim() ?? string.Empty,
                    ModelId: profile.ModelId?.Trim() ?? string.Empty,
                    IsOnline: true,
                    DisplayLabel: profile.DropdownDisplayName,
                    NetworkProfileId: profile.Id);
            }
        }

        if (!string.IsNullOrWhiteSpace(Module2ModelId))
        {
            string localModel = Module2ModelId.Trim();
            return new ResolvedAiEndpoint(
                BaseUrl: BaseUrl?.Trim() ?? string.Empty,
                ApiBearerToken: ApiBearerToken?.Trim() ?? string.Empty,
                ModelId: localModel,
                IsOnline: false,
                DisplayLabel: $"[LM Studio] {localModel}",
                NetworkProfileId: null);
        }

        return ResolveModule1Endpoint();
    }

    /// <summary>
    /// Finds a configured network model profile by its unique identifier (case-insensitive).
    /// </summary>
    public NetworkModelProfile? FindNetworkProfile(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return null;
        }

        string trimmed = profileId.Trim();
        return EffectiveNetworkModels.FirstOrDefault(
            p => string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Active Module 1 Frame Analysis system prompt (custom override or built-in default).
    /// </summary>
    public string EffectiveFrameAnalysisPrompt =>
        !string.IsNullOrWhiteSpace(FrameAnalysisMasterPrompt)
            ? FrameAnalysisMasterPrompt.Trim()
            : MasterSkillPrompts.FrameAnalysisSystemPrompt;

    /// <summary>
    /// Active Module 1 Clip Summary system prompt (custom override or built-in default).
    /// </summary>
    public string EffectiveClipSummaryPrompt =>
        !string.IsNullOrWhiteSpace(ClipSummaryMasterPrompt)
            ? ClipSummaryMasterPrompt.Trim()
            : MasterSkillPrompts.ClipSummarySystemPrompt;

    /// <summary>
    /// Active Module 2 Reel Assembly system prompt (custom override or built-in default).
    /// </summary>
    public string EffectiveReelAssemblyPrompt =>
        !string.IsNullOrWhiteSpace(ReelAssemblyMasterPrompt)
            ? ReelAssemblyMasterPrompt.Trim()
            : MasterSkillPrompts.ReelAssemblySystemPrompt;

    /// <summary>
    /// Effective ordered list of all 4 Module 2 variety presets (user overrides merged with built-in defaults).
    /// </summary>
    public IReadOnlyList<ReelVarietyPreset> EffectiveVarietyPresets =>
        ReelVarietyPresetDefaults.NormalizeOrDefault(VarietyPresets);

    /// <summary>
    /// Returns the configured variety preset matching <paramref name="level"/>.
    /// </summary>
    public ReelVarietyPreset GetVarietyPreset(ReelVarietyLevel level)
    {
        IReadOnlyList<ReelVarietyPreset> presets = EffectiveVarietyPresets;
        return presets.FirstOrDefault(p => p.Level == level) ?? presets[0];
    }

    /// <summary>
    /// Effective Module 3 Video Editor settings normalized with safe hardware defaults.
    /// </summary>
    public VideoEditorSettings EffectiveVideoEditorSettings =>
        VideoEditorSettings.NormalizeOrDefault(VideoEditorSettings);
}
