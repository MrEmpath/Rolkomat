using Rollkomat.Core.Configuration;
using Rollkomat.Core.Media;
using SkiaSharp;

namespace Rollkomat.Core.Editor.Engine;

/// <summary>
/// Manages a bounded pool of read-only <see cref="FfmpegNativeVideoDecoder"/> instances,
/// read-only still-image <see cref="SKBitmap"/> caches (loaded from memory so files are never locked),
/// transparent proxy redirection, and a RAM-bounded <see cref="VideoFrameLruCache"/>.
/// </summary>
public sealed class VideoDecoderPool : IDisposable
{
    private const int MaxOpenVideoDecoders = 6;
    private const int MaxCachedStillImages = 24;

    private readonly object _poolLock = new();
    private readonly VideoFrameLruCache _frameCache = new(512);
    private readonly LinkedList<DecoderSlot> _decoders = new();
    private readonly Dictionary<string, LinkedListNode<DecoderSlot>> _decoderMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<StillSlot> _stills = new();
    private readonly Dictionary<string, LinkedListNode<StillSlot>> _stillMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly EditorProxyService? _proxyService;
    private readonly IEditorFramePreviewService? _fallbackFrameService;

    private EditorHardwareDecoderMode _activeDecoderMode = EditorHardwareDecoderMode.AutoD3D11ThenCpu;
    private int _activeDecodeThreads;
    private bool _disposed;

    private sealed record DecoderSlot(string MediaPath, FfmpegNativeVideoDecoder Decoder);
    private sealed record StillSlot(string MediaPath, long FileLength, long LastWriteTicks, SKBitmap Bitmap);

    public VideoDecoderPool(
        EditorProxyService? proxyService = null,
        IEditorFramePreviewService? fallbackFrameService = null)
    {
        _proxyService = proxyService;
        _fallbackFrameService = fallbackFrameService;
    }

    /// <summary>
    /// Updates frame cache budget and hardware decode configuration, releasing decoders if decode mode changed.
    /// </summary>
    public void ApplySettings(VideoEditorSettings settings)
    {
        VideoEditorSettings normalized = VideoEditorSettings.NormalizeOrDefault(settings);
        _frameCache.SetMaxSizeMb(normalized.FrameCacheSizeMb);

        lock (_poolLock)
        {
            if (_activeDecoderMode != normalized.HardwareDecoderMode ||
                _activeDecodeThreads != normalized.DecodeThreads)
            {
                _activeDecoderMode = normalized.HardwareDecoderMode;
                _activeDecodeThreads = normalized.DecodeThreads;
                ReleaseAllDecodersLocked();
            }
        }
    }

    /// <summary>
    /// Retrieves a decoded BGRA video frame from RAM cache, native <c>FFmpeg.AutoGen</c> decoder,
    /// or Stage 3A <c>ffmpeg.exe</c> fallback when Shared DLLs are unavailable.
    /// </summary>
    public BgraVideoFrame? GetVideoFrame(
        string sourceFilePath,
        double sourceTimestampSeconds,
        int maxWidthPixels,
        double projectFps,
        bool highQualityScale,
        out int displayRotationDegrees,
        CancellationToken cancellationToken = default)
    {
        displayRotationDegrees = 0;
        if (_disposed || string.IsNullOrWhiteSpace(sourceFilePath))
        {
            return null;
        }

        string normalizedSource = Path.GetFullPath(sourceFilePath.Trim());
        if (!File.Exists(normalizedSource))
        {
            return null;
        }

        bool isProxy = false;
        string effectivePath = normalizedSource;
        if (_proxyService is not null && _proxyService.TryGetReadyProxyPath(normalizedSource, out string proxyPath))
        {
            effectivePath = proxyPath;
            isProxy = true;
        }

        long bucket = VideoFrameLruCache.QuantizeTimestamp(sourceTimestampSeconds, projectFps);
        var cacheKey = new VideoFrameLruCache.FrameCacheKey(effectivePath, bucket, maxWidthPixels);
        if (_frameCache.TryGet(cacheKey, out BgraVideoFrame? cached) && cached is not null)
        {
            if (!isProxy && TryGetDecoderRotation(effectivePath, out int cachedRot))
            {
                displayRotationDegrees = cachedRot;
            }

            return cached;
        }

        if (FfmpegNativeLibraryLoader.IsInitialized)
        {
            FfmpegNativeVideoDecoder? decoder = GetOrCreateDecoder(effectivePath, isProxy);
            if (decoder is not null)
            {
                displayRotationDegrees = isProxy ? 0 : decoder.DisplayRotationDegrees;
                BgraVideoFrame? frame = decoder.DecodeFrameAt(sourceTimestampSeconds, maxWidthPixels, highQualityScale);
                if (frame is not null)
                {
                    _frameCache.Put(cacheKey, frame);
                    return frame;
                }
            }
        }

        // Graceful Stage 3A CLI fallback when FFmpeg Shared DLLs are missing or ABI-incompatible.
        if (_fallbackFrameService is not null && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                byte[]? jpegBytes = _fallbackFrameService
                    .ExtractVideoFrameJpegAsync(effectivePath, sourceTimestampSeconds, maxWidthPixels, cancellationToken)
                    .GetAwaiter()
                    .GetResult();

                if (jpegBytes is { Length: > 0 })
                {
                    BgraVideoFrame? fallback = DecodeImageBytesToBgra(jpegBytes, sourceTimestampSeconds, "CLI Fallback", isProxy);
                    if (fallback is not null)
                    {
                        _frameCache.Put(cacheKey, fallback);
                        return fallback;
                    }
                }
            }
            catch (Exception)
            {
                // Degrade safely without throwing into render loop.
            }
        }

        return null;
    }

    /// <summary>
    /// Loads a still image strictly read-only into an in-memory <see cref="SKBitmap"/> (preserving PNG alpha
    /// and never keeping an open file handle on disk).
    /// </summary>
    public SKBitmap? GetStillImageBitmap(string sourceFilePath)
    {
        if (_disposed || string.IsNullOrWhiteSpace(sourceFilePath))
        {
            return null;
        }

        string normalized = Path.GetFullPath(sourceFilePath.Trim());
        FileInfo info;
        try
        {
            info = new FileInfo(normalized);
            if (!info.Exists)
            {
                return null;
            }
        }
        catch (Exception)
        {
            return null;
        }

        lock (_poolLock)
        {
            if (_stillMap.TryGetValue(normalized, out LinkedListNode<StillSlot>? existing))
            {
                if (existing.Value.FileLength == info.Length &&
                    existing.Value.LastWriteTicks == info.LastWriteTimeUtc.Ticks)
                {
                    _stills.Remove(existing);
                    _stills.AddFirst(existing);
                    return existing.Value.Bitmap;
                }

                existing.Value.Bitmap.Dispose();
                _stills.Remove(existing);
                _stillMap.Remove(normalized);
            }
        }

        SKBitmap? decoded = null;
        try
        {
            byte[] rawBytes = File.ReadAllBytes(normalized);
            decoded = SKBitmap.Decode(rawBytes);
        }
        catch (Exception)
        {
            decoded?.Dispose();
            return null;
        }

        if (decoded is null)
        {
            return null;
        }

        lock (_poolLock)
        {
            if (_disposed)
            {
                decoded.Dispose();
                return null;
            }

            if (_stillMap.TryGetValue(normalized, out LinkedListNode<StillSlot>? raceExisting))
            {
                raceExisting.Value.Bitmap.Dispose();
                _stills.Remove(raceExisting);
                _stillMap.Remove(normalized);
            }

            var node = new LinkedListNode<StillSlot>(new StillSlot(normalized, info.Length, info.LastWriteTimeUtc.Ticks, decoded));
            _stills.AddFirst(node);
            _stillMap[normalized] = node;

            while (_stills.Count > MaxCachedStillImages && _stills.Last is { } oldest)
            {
                oldest.Value.Bitmap.Dispose();
                _stillMap.Remove(oldest.Value.MediaPath);
                _stills.RemoveLast();
            }
        }

        return decoded;
    }

    /// <summary>
    /// Drops cached frames and open decoders for a source file (for example, once its proxy becomes ready).
    /// </summary>
    public void InvalidateSource(string sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            return;
        }

        string normalized = Path.GetFullPath(sourceFilePath.Trim());
        _frameCache.InvalidatePath(normalized);

        lock (_poolLock)
        {
            if (_decoderMap.TryGetValue(normalized, out LinkedListNode<DecoderSlot>? node))
            {
                node.Value.Decoder.Dispose();
                _decoders.Remove(node);
                _decoderMap.Remove(normalized);
            }
        }
    }

    /// <summary>
    /// Releases all open native FFmpeg file handles so source/proxy media files are never locked while idle.
    /// </summary>
    public void ReleaseOpenDecoders()
    {
        lock (_poolLock)
        {
            ReleaseAllDecodersLocked();
        }
    }

    /// <summary>
    /// Clears all frame/image caches and closes all open decoders.
    /// </summary>
    public void ClearAll()
    {
        _frameCache.Clear();
        lock (_poolLock)
        {
            ReleaseAllDecodersLocked();
            ReleaseAllStillsLocked();
        }
    }

    private bool TryGetDecoderRotation(string mediaPath, out int rotationDegrees)
    {
        lock (_poolLock)
        {
            if (_decoderMap.TryGetValue(mediaPath, out LinkedListNode<DecoderSlot>? node))
            {
                rotationDegrees = node.Value.Decoder.DisplayRotationDegrees;
                return true;
            }
        }

        rotationDegrees = 0;
        return false;
    }

    private FfmpegNativeVideoDecoder? GetOrCreateDecoder(string mediaPath, bool isProxy)
    {
        lock (_poolLock)
        {
            if (_disposed)
            {
                return null;
            }

            if (_decoderMap.TryGetValue(mediaPath, out LinkedListNode<DecoderSlot>? existing))
            {
                _decoders.Remove(existing);
                _decoders.AddFirst(existing);
                return existing.Value.Decoder;
            }

            FfmpegNativeVideoDecoder created;
            try
            {
                created = new FfmpegNativeVideoDecoder(mediaPath, _activeDecoderMode, _activeDecodeThreads, isProxy);
            }
            catch (Exception)
            {
                return null;
            }

            var node = new LinkedListNode<DecoderSlot>(new DecoderSlot(mediaPath, created));
            _decoders.AddFirst(node);
            _decoderMap[mediaPath] = node;

            while (_decoders.Count > MaxOpenVideoDecoders && _decoders.Last is { } oldest)
            {
                oldest.Value.Decoder.Dispose();
                _decoderMap.Remove(oldest.Value.MediaPath);
                _decoders.RemoveLast();
            }

            return created;
        }
    }

    private static BgraVideoFrame? DecodeImageBytesToBgra(
        byte[] imageBytes,
        double timestampSeconds,
        string decoderLabel,
        bool isProxy)
    {
        using SKBitmap? decoded = SKBitmap.Decode(imageBytes);
        if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
        {
            return null;
        }

        using var target = new SKBitmap();
        if (!decoded.CopyTo(target, SKColorType.Bgra8888))
        {
            return null;
        }

        IntPtr srcPtr = target.GetPixels();
        int byteCount = target.ByteCount;
        if (srcPtr == IntPtr.Zero || byteCount <= 0)
        {
            return null;
        }

        byte[] pixels = new byte[byteCount];
        unsafe
        {
            fixed (byte* dstPtr = pixels)
            {
                Buffer.MemoryCopy((void*)srcPtr, dstPtr, pixels.Length, byteCount);
            }
        }

        return new BgraVideoFrame(
            Width: target.Width,
            Height: target.Height,
            Stride: target.RowBytes,
            Pixels: pixels,
            SourceTimestampSeconds: timestampSeconds,
            DecoderLabel: decoderLabel,
            IsProxy: isProxy);
    }

    private void ReleaseAllDecodersLocked()
    {
        foreach (DecoderSlot slot in _decoders)
        {
            slot.Decoder.Dispose();
        }

        _decoders.Clear();
        _decoderMap.Clear();
    }

    private void ReleaseAllStillsLocked()
    {
        foreach (StillSlot slot in _stills)
        {
            slot.Bitmap.Dispose();
        }

        _stills.Clear();
        _stillMap.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ClearAll();
    }
}
