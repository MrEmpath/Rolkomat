using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Export;

namespace Rollkomat.Core.Media;

/// <summary>
/// Read-only media inspection service invoked before timeline export to detect exact source durations,
/// video dimensions, and whether each source video clip actually contains an audio stream.
/// Implementations MUST NEVER modify source media files.
/// </summary>
public interface IExportMediaProbeService
{
    /// <summary>
    /// Inspects a source video clip or still image read-only via FFprobe.
    /// </summary>
    Task<ExportMediaProbeInfo> ProbeAssetAsync(
        string filePath,
        WorkspaceAssetKind kind,
        int fallbackWidth,
        int fallbackHeight,
        double fallbackFps,
        CancellationToken cancellationToken);

    /// <summary>
    /// Inspects an optional .mp3 music track read-only via FFprobe for duration, channels, and sample rate.
    /// </summary>
    Task<ExportMediaProbeInfo> ProbeAudioTrackAsync(
        string audioFilePath,
        CancellationToken cancellationToken);
}
