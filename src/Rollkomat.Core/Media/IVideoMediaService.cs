using Rollkomat.Core.Domain.Scanning;

namespace Rollkomat.Core.Media;

/// <summary>
/// Read-only video inspection and frame-sampling contract (implemented using FFprobe and FFmpeg).
/// Implementations MUST NEVER modify, rename, overwrite, or delete source media files.
/// </summary>
public interface IVideoMediaService
{
    /// <summary>
    /// Reads video stream technical metadata (FPS, resolution, duration, H.264/H.265 codec) without modifying the file.
    /// </summary>
    Task<VideoTechnicalMetadata> ProbeMetadataAsync(string videoFilePath, CancellationToken cancellationToken);

    /// <summary>
    /// Extracts downscaled temporary JPEG frames into <paramref name="tempOutputDirectory"/> strictly read-only.
    /// </summary>
    Task<IReadOnlyList<SampledFrame>> SampleFramesAsync(
        string videoFilePath,
        VideoTechnicalMetadata metadata,
        IReadOnlyList<double> timestampsSeconds,
        string tempOutputDirectory,
        CancellationToken cancellationToken);
}
