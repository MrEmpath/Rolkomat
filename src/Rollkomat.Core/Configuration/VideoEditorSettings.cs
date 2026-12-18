using System.Text.Json.Serialization;

namespace Rollkomat.Core.Configuration;

/// <summary>
/// High-level hardware capability profile for Module 3 (Video Editor), enabling quick tuning
/// between modern NVIDIA GPUs (such as RTX 3060) and legacy/low-end GPUs (such as GeForce GT 540M).
/// </summary>
public enum EditorHardwareProfile
{
    AutoDetect = 0,
    HighPerformanceRtx = 1,
    LegacyLowEndGpuSafe = 2
}

/// <summary>
/// Target vertical resolution for live Module 3 preview rendering (final MP4 export always uses full project resolution).
/// </summary>
public enum EditorPreviewQuality
{
    Draft360p = 0,
    Half540p = 1,
    Hd720p = 2,
    Full1080p = 3
}

/// <summary>
/// Target frame rate cap for Module 3 live preview playback.
/// </summary>
public enum EditorPreviewFpsMode
{
    Fps15LowEnd = 0,
    Fps24 = 1,
    Fps30 = 2,
    MatchProjectFps = 3
}

/// <summary>
/// Hardware decoding strategy used by the Stage 3B FFmpeg.AutoGen real-time video engine.
/// </summary>
public enum EditorHardwareDecoderMode
{
    AutoD3D11ThenCpu = 0,
    D3D11Va = 1,
    CudaNvdec = 2,
    SoftwareCpuOnly = 3
}

/// <summary>
/// Rendering surface backend used by the Stage 3B SkiaSharp frame compositor.
/// </summary>
public enum EditorSkiaBackendMode
{
    CpuRasterSafe = 0,
    GpuHardware = 1
}

/// <summary>
/// Windows audio output API used by the Stage 3B NAudio multi-track mixer.
/// </summary>
public enum EditorAudioBackend
{
    WasapiShared = 0,
    WaveOutFallback = 1
}

/// <summary>
/// Behavior applied to a clip's original audio when its playback speed is changed from 1.0x.
/// </summary>
public enum EditorSpeedAudioPolicy
{
    AutoMuteWhenNotNormal = 0,
    PitchPreservedTimeStretch = 1
}

/// <summary>
/// Preferred video encoder for standalone MP4 exports in Stage 3D.
/// </summary>
public enum EditorExportEncoderMode
{
    AutoNvencThenCpu = 0,
    NvencH264 = 1,
    NvencHevc = 2,
    CpuLibx264 = 3
}

/// <summary>
/// Quality preset for standalone MP4 exports in Stage 3D.
/// </summary>
public enum EditorExportQualityPreset
{
    Balanced = 0,
    High = 1,
    Archival = 2
}

/// <summary>
/// Persisted configuration for Module 3 (Video Editor), portable runtime resolution,
/// hardware performance adaptation (RTX 3060 to legacy GT 540M), audio engine, and timeline defaults.
/// </summary>
public sealed record VideoEditorSettings(
    [property: JsonPropertyName("hardware_profile")] EditorHardwareProfile HardwareProfile = EditorHardwareProfile.AutoDetect,
    [property: JsonPropertyName("preview_quality")] EditorPreviewQuality PreviewQuality = EditorPreviewQuality.Half540p,
    [property: JsonPropertyName("preview_fps_mode")] EditorPreviewFpsMode PreviewFpsMode = EditorPreviewFpsMode.Fps30,
    [property: JsonPropertyName("hardware_decoder_mode")] EditorHardwareDecoderMode HardwareDecoderMode = EditorHardwareDecoderMode.AutoD3D11ThenCpu,
    [property: JsonPropertyName("skia_backend_mode")] EditorSkiaBackendMode SkiaBackendMode = EditorSkiaBackendMode.CpuRasterSafe,
    [property: JsonPropertyName("decode_threads")] int DecodeThreads = 0,
    [property: JsonPropertyName("frame_cache_size_mb")] int FrameCacheSizeMb = 512,
    [property: JsonPropertyName("auto_proxy_4k_clips")] bool AutoProxy4KClips = false,
    [property: JsonPropertyName("audio_backend")] EditorAudioBackend AudioBackend = EditorAudioBackend.WasapiShared,
    [property: JsonPropertyName("audio_latency_ms")] int AudioLatencyMs = 80,
    [property: JsonPropertyName("audio_sample_rate")] int AudioSampleRate = 48000,
    [property: JsonPropertyName("speed_audio_policy")] EditorSpeedAudioPolicy SpeedAudioPolicy = EditorSpeedAudioPolicy.AutoMuteWhenNotNormal,
    [property: JsonPropertyName("default_export_encoder")] EditorExportEncoderMode DefaultExportEncoder = EditorExportEncoderMode.AutoNvencThenCpu,
    [property: JsonPropertyName("default_export_quality")] EditorExportQualityPreset DefaultExportQuality = EditorExportQualityPreset.High,
    [property: JsonPropertyName("start_maximized_widescreen")] bool StartMaximizedWidescreen = true,
    [property: JsonPropertyName("default_snap_to_beats")] bool DefaultSnapToBeats = true,
    [property: JsonPropertyName("default_ripple_edit")] bool DefaultRippleEdit = false,
    [property: JsonPropertyName("default_transition_duration_seconds")] double DefaultTransitionDurationSeconds = 0.4,
    [property: JsonPropertyName("default_still_duration_seconds")] double DefaultStillDurationSeconds = 3.0,
    [property: JsonPropertyName("undo_history_limit")] int UndoHistoryLimit = 80,
    [property: JsonPropertyName("portable_ffmpeg_shared_path")] string PortableFfmpegSharedPath = "",
    [property: JsonPropertyName("portable_cache_directory")] string PortableCacheDirectory = "",
    [property: JsonPropertyName("prefer_portable_cache")] bool PreferPortableCache = true)
{
    public const int MinDecodeThreads = 0;
    public const int MaxDecodeThreads = 32;
    public const int MinFrameCacheSizeMb = 64;
    public const int MaxFrameCacheSizeMb = 2048;
    public const int MinAudioLatencyMs = 40;
    public const int MaxAudioLatencyMs = 250;
    public const double MinTransitionDurationSeconds = 0.1;
    public const double MaxTransitionDurationSeconds = 5.0;
    public const double MinStillDurationSeconds = 0.5;
    public const double MaxStillDurationSeconds = 30.0;
    public const int MinUndoHistoryLimit = 20;
    public const int MaxUndoHistoryLimit = 200;

    /// <summary>
    /// Creates balanced default Video Editor settings suitable for general Windows workstations.
    /// </summary>
    public static VideoEditorSettings CreateDefault() => new();

    /// <summary>
    /// Creates an RTX 3060 / modern NVIDIA GPU preset prioritizing smooth 720p/1080p preview and NVENC export.
    /// </summary>
    public static VideoEditorSettings CreateHighPerformanceRtxPreset(VideoEditorSettings? existing = null)
    {
        VideoEditorSettings baseSettings = existing ?? CreateDefault();
        return baseSettings with
        {
            HardwareProfile = EditorHardwareProfile.HighPerformanceRtx,
            PreviewQuality = EditorPreviewQuality.Hd720p,
            PreviewFpsMode = EditorPreviewFpsMode.MatchProjectFps,
            HardwareDecoderMode = EditorHardwareDecoderMode.CudaNvdec,
            SkiaBackendMode = EditorSkiaBackendMode.GpuHardware,
            DecodeThreads = 0,
            FrameCacheSizeMb = 1024,
            AutoProxy4KClips = false,
            AudioBackend = EditorAudioBackend.WasapiShared,
            AudioLatencyMs = 50,
            AudioSampleRate = 48000,
            DefaultExportEncoder = EditorExportEncoderMode.NvencH264,
            DefaultExportQuality = EditorExportQualityPreset.High
        };
    }

    /// <summary>
    /// Creates a conservative CPU-fallback preset for legacy/low-end GPUs (such as GeForce GT 540M)
    /// that lack NVENC and modern HEVC hardware decoding.
    /// </summary>
    public static VideoEditorSettings CreateLegacyLowEndGpuPreset(VideoEditorSettings? existing = null)
    {
        VideoEditorSettings baseSettings = existing ?? CreateDefault();
        return baseSettings with
        {
            HardwareProfile = EditorHardwareProfile.LegacyLowEndGpuSafe,
            PreviewQuality = EditorPreviewQuality.Draft360p,
            PreviewFpsMode = EditorPreviewFpsMode.Fps15LowEnd,
            HardwareDecoderMode = EditorHardwareDecoderMode.SoftwareCpuOnly,
            SkiaBackendMode = EditorSkiaBackendMode.CpuRasterSafe,
            DecodeThreads = 4,
            FrameCacheSizeMb = 256,
            AutoProxy4KClips = true,
            AudioBackend = EditorAudioBackend.WaveOutFallback,
            AudioLatencyMs = 150,
            AudioSampleRate = 44100,
            DefaultExportEncoder = EditorExportEncoderMode.CpuLibx264,
            DefaultExportQuality = EditorExportQualityPreset.Balanced
        };
    }

    /// <summary>
    /// Returns a normalized copy with all enum and numeric values safely clamped to supported ranges.
    /// </summary>
    public static VideoEditorSettings NormalizeOrDefault(VideoEditorSettings? raw)
    {
        if (raw is null)
        {
            return CreateDefault();
        }

        int sampleRate = raw.AudioSampleRate is 44100 or 48000 ? raw.AudioSampleRate : 48000;
        double transitionDuration = double.IsFinite(raw.DefaultTransitionDurationSeconds)
            ? Math.Clamp(raw.DefaultTransitionDurationSeconds, MinTransitionDurationSeconds, MaxTransitionDurationSeconds)
            : 0.4;
        double stillDuration = double.IsFinite(raw.DefaultStillDurationSeconds)
            ? Math.Clamp(raw.DefaultStillDurationSeconds, MinStillDurationSeconds, MaxStillDurationSeconds)
            : 3.0;

        return new VideoEditorSettings(
            HardwareProfile: Enum.IsDefined(raw.HardwareProfile) ? raw.HardwareProfile : EditorHardwareProfile.AutoDetect,
            PreviewQuality: Enum.IsDefined(raw.PreviewQuality) ? raw.PreviewQuality : EditorPreviewQuality.Half540p,
            PreviewFpsMode: Enum.IsDefined(raw.PreviewFpsMode) ? raw.PreviewFpsMode : EditorPreviewFpsMode.Fps30,
            HardwareDecoderMode: Enum.IsDefined(raw.HardwareDecoderMode) ? raw.HardwareDecoderMode : EditorHardwareDecoderMode.AutoD3D11ThenCpu,
            SkiaBackendMode: Enum.IsDefined(raw.SkiaBackendMode) ? raw.SkiaBackendMode : EditorSkiaBackendMode.CpuRasterSafe,
            DecodeThreads: Math.Clamp(raw.DecodeThreads, MinDecodeThreads, MaxDecodeThreads),
            FrameCacheSizeMb: Math.Clamp(raw.FrameCacheSizeMb, MinFrameCacheSizeMb, MaxFrameCacheSizeMb),
            AutoProxy4KClips: raw.AutoProxy4KClips,
            AudioBackend: Enum.IsDefined(raw.AudioBackend) ? raw.AudioBackend : EditorAudioBackend.WasapiShared,
            AudioLatencyMs: Math.Clamp(raw.AudioLatencyMs, MinAudioLatencyMs, MaxAudioLatencyMs),
            AudioSampleRate: sampleRate,
            SpeedAudioPolicy: Enum.IsDefined(raw.SpeedAudioPolicy) ? raw.SpeedAudioPolicy : EditorSpeedAudioPolicy.AutoMuteWhenNotNormal,
            DefaultExportEncoder: Enum.IsDefined(raw.DefaultExportEncoder) ? raw.DefaultExportEncoder : EditorExportEncoderMode.AutoNvencThenCpu,
            DefaultExportQuality: Enum.IsDefined(raw.DefaultExportQuality) ? raw.DefaultExportQuality : EditorExportQualityPreset.High,
            StartMaximizedWidescreen: raw.StartMaximizedWidescreen,
            DefaultSnapToBeats: raw.DefaultSnapToBeats,
            DefaultRippleEdit: raw.DefaultRippleEdit,
            DefaultTransitionDurationSeconds: Math.Round(transitionDuration, 2),
            DefaultStillDurationSeconds: Math.Round(stillDuration, 2),
            UndoHistoryLimit: Math.Clamp(raw.UndoHistoryLimit, MinUndoHistoryLimit, MaxUndoHistoryLimit),
            PortableFfmpegSharedPath: raw.PortableFfmpegSharedPath?.Trim() ?? string.Empty,
            PortableCacheDirectory: raw.PortableCacheDirectory?.Trim() ?? string.Empty,
            PreferPortableCache: raw.PreferPortableCache);
    }

    /// <summary>
    /// Maps <see cref="PreviewQuality"/> to a maximum preview frame width in pixels for read-only decoding.
    /// </summary>
    public int GetPreviewMaxWidthPixels() => PreviewQuality switch
    {
        EditorPreviewQuality.Draft360p => 640,
        EditorPreviewQuality.Half540p => 960,
        EditorPreviewQuality.Hd720p => 1280,
        EditorPreviewQuality.Full1080p => 1920,
        _ => 960
    };
}
