using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using Rollkomat.Core.Configuration;

namespace Rollkomat.Core.Editor.Engine;

/// <summary>
/// Read-only native <c>FFmpeg.AutoGen</c> video decoder for a single media file.
/// Supports NVIDIA CUDA/NVDEC -&gt; D3D11VA -&gt; Software CPU cascade (RTX 3060 to GT 540M safe fallback),
/// sequential forward decoding during smooth playback, keyframe-based scrubbing, and smartphone display rotation detection.
/// </summary>
public sealed unsafe class FfmpegNativeVideoDecoder : IDisposable
{
    private const int MaxPacketsPerSeek = 900;
    private const double SequentialForwardThresholdSeconds = 1.25;

    private readonly object _decodeLock = new();
    private readonly string _filePath;
    private readonly bool _isProxy;
    private readonly EditorHardwareDecoderMode _requestedMode;
    private readonly int _decodeThreads;

    private AVFormatContext* _formatCtx;
    private AVCodecContext* _codecCtx;
    private AVBufferRef* _hwDeviceCtx;
    private AVFrame* _frame;
    private AVFrame* _swFrame;
    private AVPacket* _packet;
    private SwsContext* _swsCtx;
    private AVCodecContext_get_format? _getFormatCallback;
    private AVPixelFormat _hwPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;

    private int _videoStreamIndex = -1;
    private double _timeBaseSeconds = 1.0 / 30.0;
    private long _streamStartPts;
    private double _streamFps = 30.0;
    private double _durationSeconds;
    private int _displayRotationDegrees;
    private int _lastSwsSrcW;
    private int _lastSwsSrcH;
    private AVPixelFormat _lastSwsSrcFmt = AVPixelFormat.AV_PIX_FMT_NONE;
    private int _lastSwsDstW;
    private int _lastSwsDstH;
    private double _lastDecodedSeconds = double.NegativeInfinity;
    private BgraVideoFrame? _lastFrame;
    private bool _disposed;

    public FfmpegNativeVideoDecoder(
        string filePath,
        EditorHardwareDecoderMode hardwareDecoderMode,
        int decodeThreads,
        bool isProxy = false)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path is required.", nameof(filePath));
        }

        _filePath = Path.GetFullPath(filePath.Trim());
        _requestedMode = hardwareDecoderMode;
        _decodeThreads = Math.Clamp(decodeThreads, 0, 32);
        _isProxy = isProxy;

        OpenInternal(allowHardware: hardwareDecoderMode != EditorHardwareDecoderMode.SoftwareCpuOnly);
    }

    public string FilePath => _filePath;
    public bool IsProxy => _isProxy;
    public string ActiveDecoderLabel { get; private set; } = "CPU";
    public int DisplayRotationDegrees => _displayRotationDegrees;
    public double DurationSeconds => _durationSeconds;

    /// <summary>
    /// Decodes a BGRA8888 frame closest to <paramref name="sourceTimestampSeconds"/> scaled to at most
    /// <paramref name="maxWidthPixels"/>. Strictly read-only on the source file.
    /// </summary>
    public BgraVideoFrame? DecodeFrameAt(double sourceTimestampSeconds, int maxWidthPixels, bool highQualityScale)
    {
        lock (_decodeLock)
        {
            if (_disposed || _formatCtx == null || _codecCtx == null)
            {
                return null;
            }

            double clampedTarget = double.IsFinite(sourceTimestampSeconds)
                ? Math.Max(0.0, sourceTimestampSeconds)
                : 0.0;
            if (_durationSeconds > 0.05)
            {
                clampedTarget = Math.Min(clampedTarget, Math.Max(0.0, _durationSeconds - 0.01));
            }

            int clampedMaxWidth = Math.Clamp(maxWidthPixels, 240, 1920);
            double frameDuration = 1.0 / Math.Clamp(_streamFps, 10.0, 120.0);

            // Fast reuse when requesting essentially the same frame we already hold.
            if (_lastFrame is not null &&
                Math.Abs(clampedTarget - _lastDecodedSeconds) <= frameDuration * 0.45 &&
                _lastFrame.Width <= clampedMaxWidth &&
                _lastSwsDstW == _lastFrame.Width)
            {
                return _lastFrame;
            }

            bool canStepForward =
                double.IsFinite(_lastDecodedSeconds) &&
                clampedTarget >= _lastDecodedSeconds - (frameDuration * 0.25) &&
                (clampedTarget - _lastDecodedSeconds) <= SequentialForwardThresholdSeconds;

            if (!canStepForward)
            {
                SeekToKeyframeBeforeLocked(clampedTarget);
            }

            BgraVideoFrame? decoded = DecodeUntilTargetLocked(clampedTarget, clampedMaxWidth, highQualityScale, frameDuration);
            if (decoded is null && _hwDeviceCtx != null)
            {
                // Hardware decoder failed mid-stream (common on older drivers / unsupported pixel profiles):
                // transparently reopen in Software CPU mode and retry once.
                ReopenInSoftwareModeLocked();
                SeekToKeyframeBeforeLocked(clampedTarget);
                decoded = DecodeUntilTargetLocked(clampedTarget, clampedMaxWidth, highQualityScale, frameDuration);
            }

            if (decoded is not null)
            {
                _lastFrame = decoded;
                return decoded;
            }

            return _lastFrame;
        }
    }

    private void OpenInternal(bool allowHardware)
    {
        AVFormatContext* fmtCtx = null;
        int openErr = ffmpeg.avformat_open_input(&fmtCtx, _filePath, null, null);
        if (openErr < 0 || fmtCtx == null)
        {
            throw new InvalidOperationException($"FFmpeg could not open '{Path.GetFileName(_filePath)}' (code {openErr}).");
        }

        _formatCtx = fmtCtx;

        try
        {
            int infoErr = ffmpeg.avformat_find_stream_info(_formatCtx, null);
            if (infoErr < 0)
            {
                throw new InvalidOperationException($"FFmpeg could not read stream info for '{Path.GetFileName(_filePath)}'.");
            }

            AVCodec* codec = null;
            int streamIndex = ffmpeg.av_find_best_stream(_formatCtx, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &codec, 0);
            if (streamIndex < 0 || codec == null)
            {
                throw new InvalidOperationException($"No decodable video stream found in '{Path.GetFileName(_filePath)}'.");
            }

            _videoStreamIndex = streamIndex;
            AVStream* stream = _formatCtx->streams[streamIndex];
            _timeBaseSeconds = ffmpeg.av_q2d(stream->time_base);
            if (!double.IsFinite(_timeBaseSeconds) || _timeBaseSeconds <= 0.0)
            {
                _timeBaseSeconds = 1.0 / 30.0;
            }

            _streamStartPts = stream->start_time != ffmpeg.AV_NOPTS_VALUE ? stream->start_time : 0;

            double avgFps = ffmpeg.av_q2d(stream->avg_frame_rate);
            double rFps = ffmpeg.av_q2d(stream->r_frame_rate);
            _streamFps = avgFps is > 1.0 and <= 240.0
                ? avgFps
                : (rFps is > 1.0 and <= 240.0 ? rFps : 30.0);

            if (_formatCtx->duration != ffmpeg.AV_NOPTS_VALUE && _formatCtx->duration > 0)
            {
                _durationSeconds = _formatCtx->duration / (double)ffmpeg.AV_TIME_BASE;
            }
            else if (stream->duration != ffmpeg.AV_NOPTS_VALUE && stream->duration > 0)
            {
                _durationSeconds = stream->duration * _timeBaseSeconds;
            }

            _displayRotationDegrees = ExtractDisplayRotationDegrees(stream);

            OpenCodecWithCascade(stream, codec, allowHardware);

            _frame = ffmpeg.av_frame_alloc();
            _swFrame = ffmpeg.av_frame_alloc();
            _packet = ffmpeg.av_packet_alloc();
            if (_frame == null || _swFrame == null || _packet == null)
            {
                throw new OutOfMemoryException("Failed to allocate native FFmpeg frame/packet buffers.");
            }
        }
        catch
        {
            FreeNativeResourcesLocked();
            throw;
        }
    }

    private void OpenCodecWithCascade(AVStream* stream, AVCodec* codec, bool allowHardware)
    {
        if (allowHardware)
        {
            AVHWDeviceType[] cascade = _requestedMode switch
            {
                EditorHardwareDecoderMode.CudaNvdec => [AVHWDeviceType.AV_HWDEVICE_TYPE_CUDA, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA],
                EditorHardwareDecoderMode.D3D11Va => [AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA],
                EditorHardwareDecoderMode.AutoD3D11ThenCpu => [AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA],
                _ => Array.Empty<AVHWDeviceType>()
            };

            foreach (AVHWDeviceType hwType in cascade)
            {
                if (TryOpenHardwareCodec(stream, codec, hwType))
                {
                    ActiveDecoderLabel = hwType == AVHWDeviceType.AV_HWDEVICE_TYPE_CUDA ? "NVDEC" : "D3D11VA";
                    return;
                }
            }
        }

        // Software CPU fallback (always safe for legacy GPUs such as GeForce GT 540M).
        AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(codec);
        if (ctx == null)
        {
            throw new OutOfMemoryException("Failed to allocate FFmpeg software codec context.");
        }

        try
        {
            int copyErr = ffmpeg.avcodec_parameters_to_context(ctx, stream->codecpar);
            if (copyErr < 0)
            {
                throw new InvalidOperationException($"Failed to copy video codec parameters (code {copyErr}).");
            }

            ctx->thread_count = _decodeThreads;
            ctx->thread_type = ffmpeg.FF_THREAD_FRAME | ffmpeg.FF_THREAD_SLICE;

            int openErr = ffmpeg.avcodec_open2(ctx, codec, null);
            if (openErr < 0)
            {
                throw new InvalidOperationException($"Failed to open video codec (code {openErr}).");
            }

            _codecCtx = ctx;
            _hwPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;
            ActiveDecoderLabel = "CPU";
        }
        catch
        {
            ffmpeg.avcodec_free_context(&ctx);
            throw;
        }
    }

    private bool TryOpenHardwareCodec(AVStream* stream, AVCodec* codec, AVHWDeviceType hwType)
    {
        AVPixelFormat matchedPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;
        for (int i = 0; ; i++)
        {
            AVCodecHWConfig* config = ffmpeg.avcodec_get_hw_config(codec, i);
            if (config == null)
            {
                break;
            }

            if ((config->methods & 1 /* AV_CODEC_HW_CONFIG_METHOD_HW_DEVICE_CTX */) != 0 &&
                config->device_type == hwType)
            {
                matchedPixFmt = config->pix_fmt;
                break;
            }
        }

        if (matchedPixFmt == AVPixelFormat.AV_PIX_FMT_NONE)
        {
            return false;
        }

        AVBufferRef* hwDev = null;
        if (ffmpeg.av_hwdevice_ctx_create(&hwDev, hwType, null, null, 0) < 0 || hwDev == null)
        {
            return false;
        }

        AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(codec);
        if (ctx == null)
        {
            ffmpeg.av_buffer_unref(&hwDev);
            return false;
        }

        try
        {
            if (ffmpeg.avcodec_parameters_to_context(ctx, stream->codecpar) < 0)
            {
                ffmpeg.avcodec_free_context(&ctx);
                ffmpeg.av_buffer_unref(&hwDev);
                return false;
            }

            _hwPixFmt = matchedPixFmt;
            _getFormatCallback = SelectHardwarePixelFormat;
            ctx->get_format = _getFormatCallback;
            ctx->hw_device_ctx = ffmpeg.av_buffer_ref(hwDev);

            if (ffmpeg.avcodec_open2(ctx, codec, null) < 0)
            {
                ffmpeg.avcodec_free_context(&ctx);
                ffmpeg.av_buffer_unref(&hwDev);
                _getFormatCallback = null;
                _hwPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;
                return false;
            }

            _hwDeviceCtx = hwDev;
            _codecCtx = ctx;
            return true;
        }
        catch
        {
            ffmpeg.avcodec_free_context(&ctx);
            ffmpeg.av_buffer_unref(&hwDev);
            _getFormatCallback = null;
            _hwPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;
            return false;
        }
    }

    private AVPixelFormat SelectHardwarePixelFormat(AVCodecContext* ctx, AVPixelFormat* pixFmts)
    {
        for (AVPixelFormat* p = pixFmts; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
        {
            if (*p == _hwPixFmt)
            {
                return *p;
            }
        }

        return pixFmts[0];
    }

    private void ReopenInSoftwareModeLocked()
    {
        FreeNativeResourcesLocked();
        _lastDecodedSeconds = double.NegativeInfinity;
        _lastFrame = null;
        OpenInternal(allowHardware: false);
    }

    private void SeekToKeyframeBeforeLocked(double targetSeconds)
    {
        long seekPts = _streamStartPts + (long)Math.Floor(Math.Max(0.0, targetSeconds) / _timeBaseSeconds);
        ffmpeg.av_seek_frame(_formatCtx, _videoStreamIndex, seekPts, ffmpeg.AVSEEK_FLAG_BACKWARD);
        ffmpeg.avcodec_flush_buffers(_codecCtx);
        _lastDecodedSeconds = double.NegativeInfinity;
    }

    private BgraVideoFrame? DecodeUntilTargetLocked(
        double targetSeconds,
        int maxWidthPixels,
        bool highQualityScale,
        double frameDuration)
    {
        int packetsRead = 0;
        bool reachedEof = false;
        BgraVideoFrame? bestFrame = null;

        while (packetsRead < MaxPacketsPerSeek)
        {
            int recv = ffmpeg.avcodec_receive_frame(_codecCtx, _frame);
            if (recv == 0)
            {
                long rawPts = _frame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE
                    ? _frame->best_effort_timestamp
                    : (_frame->pts != ffmpeg.AV_NOPTS_VALUE ? _frame->pts : _frame->pkt_dts);
                double ptsSec = rawPts != ffmpeg.AV_NOPTS_VALUE
                    ? Math.Max(0.0, (rawPts - _streamStartPts) * _timeBaseSeconds)
                    : Math.Max(0.0, _lastDecodedSeconds + frameDuration);

                _lastDecodedSeconds = ptsSec;

                bool isAtOrPastTarget = ptsSec >= targetSeconds - (frameDuration * 0.55);
                if (isAtOrPastTarget || reachedEof)
                {
                    BgraVideoFrame? converted = ConvertFrameToBgraLocked(_frame, ptsSec, maxWidthPixels, highQualityScale);
                    ffmpeg.av_frame_unref(_frame);
                    if (converted is not null)
                    {
                        return converted;
                    }

                    // Hardware transfer failed; signal caller to retry on CPU.
                    return null;
                }

                // Keep tracking last decoded frame in case target sits right at EOF.
                if (targetSeconds - ptsSec <= frameDuration * 2.5)
                {
                    bestFrame = ConvertFrameToBgraLocked(_frame, ptsSec, maxWidthPixels, highQualityScale);
                }

                ffmpeg.av_frame_unref(_frame);
                continue;
            }

            if (recv == ffmpeg.AVERROR_EOF)
            {
                break;
            }

            if (recv != ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                return null;
            }

            if (reachedEof)
            {
                break;
            }

            int readRes = ffmpeg.av_read_frame(_formatCtx, _packet);
            if (readRes < 0)
            {
                reachedEof = true;
                ffmpeg.avcodec_send_packet(_codecCtx, null);
                continue;
            }

            packetsRead++;
            if (_packet->stream_index == _videoStreamIndex)
            {
                int sendRes = ffmpeg.avcodec_send_packet(_codecCtx, _packet);
                ffmpeg.av_packet_unref(_packet);
                if (sendRes < 0 && sendRes != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    return null;
                }
            }
            else
            {
                ffmpeg.av_packet_unref(_packet);
            }
        }

        return bestFrame;
    }

    private BgraVideoFrame? ConvertFrameToBgraLocked(
        AVFrame* decodedFrame,
        double ptsSeconds,
        int maxWidthPixels,
        bool highQualityScale)
    {
        AVFrame* sourceFrame = decodedFrame;
        if (decodedFrame->hw_frames_ctx != null)
        {
            ffmpeg.av_frame_unref(_swFrame);
            if (ffmpeg.av_hwframe_transfer_data(_swFrame, decodedFrame, 0) < 0)
            {
                return null;
            }

            sourceFrame = _swFrame;
        }

        int srcW = sourceFrame->width;
        int srcH = sourceFrame->height;
        AVPixelFormat srcFmt = (AVPixelFormat)sourceFrame->format;
        if (srcW <= 0 || srcH <= 0 || srcFmt == AVPixelFormat.AV_PIX_FMT_NONE)
        {
            return null;
        }

        int dstW = Math.Min(srcW, maxWidthPixels);
        int dstH = Math.Max(2, (int)Math.Round(srcH * ((double)dstW / srcW)));
        // Keep even dimensions for clean SIMD swscale conversion.
        dstW = Math.Max(2, dstW & ~1);
        dstH = Math.Max(2, dstH & ~1);

        int swsFlags = highQualityScale ? (int)SwsFlags.SWS_BILINEAR : (int)SwsFlags.SWS_FAST_BILINEAR;

        if (_swsCtx == null ||
            _lastSwsSrcW != srcW ||
            _lastSwsSrcH != srcH ||
            _lastSwsSrcFmt != srcFmt ||
            _lastSwsDstW != dstW ||
            _lastSwsDstH != dstH)
        {
            _swsCtx = ffmpeg.sws_getCachedContext(
                _swsCtx,
                srcW,
                srcH,
                srcFmt,
                dstW,
                dstH,
                AVPixelFormat.AV_PIX_FMT_BGRA,
                swsFlags,
                null,
                null,
                null);

            if (_swsCtx == null)
            {
                return null;
            }

            _lastSwsSrcW = srcW;
            _lastSwsSrcH = srcH;
            _lastSwsSrcFmt = srcFmt;
            _lastSwsDstW = dstW;
            _lastSwsDstH = dstH;
        }

        int stride = dstW * 4;
        byte[] bgraPixels = new byte[stride * dstH];

        fixed (byte* dstPtr = bgraPixels)
        {
            byte*[] dstData = [dstPtr, null, null, null];
            int[] dstLineSize = [stride, 0, 0, 0];

            int scaledHeight = ffmpeg.sws_scale(
                _swsCtx,
                sourceFrame->data,
                sourceFrame->linesize,
                0,
                srcH,
                dstData,
                dstLineSize);

            if (scaledHeight <= 0)
            {
                return null;
            }
        }

        if (sourceFrame == _swFrame)
        {
            ffmpeg.av_frame_unref(_swFrame);
        }

        return new BgraVideoFrame(
            Width: dstW,
            Height: dstH,
            Stride: stride,
            Pixels: bgraPixels,
            SourceTimestampSeconds: ptsSeconds,
            DecoderLabel: ActiveDecoderLabel,
            IsProxy: _isProxy);
    }

    private static int ExtractDisplayRotationDegrees(AVStream* stream)
    {
        if (stream == null || stream->codecpar == null || stream->codecpar->coded_side_data == null)
        {
            return 0;
        }

        AVPacketSideData* sd = ffmpeg.av_packet_side_data_get(
            stream->codecpar->coded_side_data,
            stream->codecpar->nb_coded_side_data,
            AVPacketSideDataType.AV_PKT_DATA_DISPLAYMATRIX);

        if (sd == null || sd->data == null || sd->size < 36)
        {
            return 0;
        }

        int_array9 matrix = *(int_array9*)sd->data;
        double theta = ffmpeg.av_display_rotation_get(in matrix);
        if (!double.IsFinite(theta))
        {
            return 0;
        }

        // FFmpeg reports counterclockwise rotation; negate for clockwise Skia canvas rotation.
        int snapped = ((int)Math.Round(-theta / 90.0) * 90) % 360;
        return snapped < 0 ? snapped + 360 : snapped;
    }

    private void FreeNativeResourcesLocked()
    {
        if (_swsCtx != null)
        {
            ffmpeg.sws_freeContext(_swsCtx);
            _swsCtx = null;
        }

        if (_frame != null)
        {
            AVFrame* f = _frame;
            ffmpeg.av_frame_free(&f);
            _frame = null;
        }

        if (_swFrame != null)
        {
            AVFrame* sf = _swFrame;
            ffmpeg.av_frame_free(&sf);
            _swFrame = null;
        }

        if (_packet != null)
        {
            AVPacket* p = _packet;
            ffmpeg.av_packet_free(&p);
            _packet = null;
        }

        if (_codecCtx != null)
        {
            AVCodecContext* c = _codecCtx;
            ffmpeg.avcodec_free_context(&c);
            _codecCtx = null;
        }

        if (_hwDeviceCtx != null)
        {
            AVBufferRef* hw = _hwDeviceCtx;
            ffmpeg.av_buffer_unref(&hw);
            _hwDeviceCtx = null;
        }

        if (_formatCtx != null)
        {
            AVFormatContext* fmt = _formatCtx;
            ffmpeg.avformat_close_input(&fmt);
            _formatCtx = null;
        }

        _getFormatCallback = null;
        _hwPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;
    }

    public void Dispose()
    {
        lock (_decodeLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _lastFrame = null;
            FreeNativeResourcesLocked();
        }

        GC.SuppressFinalize(this);
    }

    ~FfmpegNativeVideoDecoder()
    {
        if (!_disposed)
        {
            _disposed = true;
            FreeNativeResourcesLocked();
        }
    }
}
