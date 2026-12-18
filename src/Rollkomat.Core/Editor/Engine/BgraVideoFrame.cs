namespace Rollkomat.Core.Editor.Engine;

/// <summary>
/// Decoded raw BGRA8888 video frame held in managed memory for SkiaSharp compositing and LRU caching.
/// </summary>
public sealed record BgraVideoFrame(
    int Width,
    int Height,
    int Stride,
    byte[] Pixels,
    double SourceTimestampSeconds,
    string DecoderLabel,
    bool IsProxy);

/// <summary>
/// Fully composited BGRA8888 preview frame ready to copy directly into a WPF <c>WriteableBitmap</c>.
/// </summary>
public sealed record ComposedPreviewFrame(
    int Width,
    int Height,
    int Stride,
    byte[] Pixels,
    string ActiveDecoderLabel,
    string ActiveSkiaBackendLabel,
    bool IsProxyUsed,
    bool HasVisibleContent,
    string? OfflineClipName = null);
