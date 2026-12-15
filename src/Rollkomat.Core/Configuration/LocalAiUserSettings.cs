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
    IReadOnlyList<ReelVarietyPreset>? VarietyPresets = null)
{
    /// <summary>
    /// True when a non-whitespace Bearer token is configured and should be sent as an Authorization header.
    /// </summary>
    public bool HasBearerToken => !string.IsNullOrWhiteSpace(ApiBearerToken);

    /// <summary>
    /// Preferred model ID for Module 1 (Video Analysis / Vision).
    /// </summary>
    public string EffectiveModule1ModelId => ModelId?.Trim() ?? string.Empty;

    /// <summary>
    /// Preferred model ID for Module 2 (Reel Assembly / Text LLM).
    /// Falls back to <see cref="EffectiveModule1ModelId"/> when left blank.
    /// </summary>
    public string EffectiveModule2ModelId =>
        !string.IsNullOrWhiteSpace(Module2ModelId)
            ? Module2ModelId.Trim()
            : EffectiveModule1ModelId;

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
}
