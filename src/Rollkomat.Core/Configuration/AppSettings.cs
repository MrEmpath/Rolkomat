namespace Rollkomat.Core.Configuration;

/// <summary>
/// Holds local, non-secret runtime settings for Rollkomat integrations.
/// Loaded from appsettings.json at startup.
/// </summary>
public sealed class AppSettings
{
    /// <summary>
    /// Base URL of a local OpenAI-compatible inference server (LM Studio by default).
    /// </summary>
    public string LocalAiBaseUrl { get; set; } = "http://localhost:1234/v1";

    /// <summary>
    /// Optional default local model identifier; leave empty to use the server's loaded model.
    /// </summary>
    public string DefaultModelId { get; set; } = string.Empty;

    /// <summary>
    /// Executable name or absolute path for FFmpeg (used strictly read-only on source clips).
    /// </summary>
    public string FfmpegPath { get; set; } = "ffmpeg";

    /// <summary>
    /// Executable name or absolute path for FFprobe (used to inspect clip metadata).
    /// </summary>
    public string FfprobePath { get; set; } = "ffprobe";

    /// <summary>
    /// Relative or absolute path to the local Python executable with pyaaf2 installed.
    /// </summary>
    public string PythonExecutablePath { get; set; } = ".venv\\Scripts\\python.exe";

    /// <summary>
    /// Relative or absolute path to the local AAF export bridge script.
    /// </summary>
    public string AafBridgeScriptPath { get; set; } = "tools\\aaf_bridge.py";

    /// <summary>
    /// Separate storage folder for project state files, kept apart from video sidecar files.
    /// When empty, defaults to %LocalAppData%\Rollkomat\Projects at runtime.
    /// </summary>
    public string ProjectDataDirectory { get; set; } = string.Empty;
}
