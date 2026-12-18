using FFmpeg.AutoGen;

namespace Rollkomat.Core.Editor.Engine;

/// <summary>
/// Read-only native <c>FFmpeg.AutoGen</c> audio decoder for a single audio or video file.
/// Decodes any supported audio codec (<c>.mp3</c>, <c>.wav</c>, AAC/Opus/PCM inside video containers)
/// into interleaved stereo 32-bit IEEE float PCM at the requested sample rate via <c>libswresample</c>.
/// </summary>
public sealed unsafe class FfmpegNativeAudioTrackReader : IDisposable
{
    private const int OutputChannels = 2;
    private const double SeekSnapToleranceSeconds = 0.08;

    private readonly object _readLock = new();
    private readonly string _filePath;
    private readonly int _outputSampleRate;

    private AVFormatContext* _formatCtx;
    private AVCodecContext* _codecCtx;
    private SwrContext* _swrCtx;
    private AVFrame* _frame;
    private AVPacket* _packet;

    private int _audioStreamIndex = -1;
    private double _timeBaseSeconds = 1.0 / 48000.0;
    private long _streamStartPts;
    private double _cursorSeconds = double.NegativeInfinity;
    private float[] _pendingSamples = Array.Empty<float>();
    private int _pendingOffset;
    private int _pendingCount;
    private bool _eofReached;
    private bool _disposed;

    public FfmpegNativeAudioTrackReader(string filePath, int outputSampleRate)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Audio source path is required.", nameof(filePath));
        }

        _filePath = Path.GetFullPath(filePath.Trim());
        _outputSampleRate = outputSampleRate is 44100 or 48000 ? outputSampleRate : 48000;
        OpenInternal();
    }

    public string FilePath => _filePath;
    public int OutputSampleRate => _outputSampleRate;

    /// <summary>
    /// Reads <paramref name="requestedFrames"/> stereo float frames starting at <paramref name="sourceTimestampSeconds"/>
    /// into <paramref name="destination"/> (length must be at least <c>requestedFrames * 2</c>).
    /// Returns the number of stereo frames populated.
    /// </summary>
    public int ReadStereoFramesAt(double sourceTimestampSeconds, float[] destination, int requestedFrames)
    {
        if (requestedFrames <= 0 || destination.Length < requestedFrames * OutputChannels)
        {
            return 0;
        }

        lock (_readLock)
        {
            if (_disposed || _formatCtx == null || _codecCtx == null || _swrCtx == null)
            {
                return 0;
            }

            double targetSec = double.IsFinite(sourceTimestampSeconds) ? Math.Max(0.0, sourceTimestampSeconds) : 0.0;
            if (!double.IsFinite(_cursorSeconds) || Math.Abs(targetSec - _cursorSeconds) > SeekSnapToleranceSeconds)
            {
                SeekLocked(targetSec);
            }

            int framesFilled = 0;
            int guardIterations = 0;
            while (framesFilled < requestedFrames && guardIterations++ < 256)
            {
                int availFrames = (_pendingCount - _pendingOffset) / OutputChannels;
                if (availFrames > 0)
                {
                    int toCopy = Math.Min(availFrames, requestedFrames - framesFilled);
                    Array.Copy(
                        _pendingSamples,
                        _pendingOffset,
                        destination,
                        framesFilled * OutputChannels,
                        toCopy * OutputChannels);

                    _pendingOffset += toCopy * OutputChannels;
                    framesFilled += toCopy;
                    _cursorSeconds += toCopy / (double)_outputSampleRate;

                    if (_pendingOffset >= _pendingCount)
                    {
                        _pendingOffset = 0;
                        _pendingCount = 0;
                    }

                    continue;
                }

                if (_eofReached || !DecodeNextAudioChunkLocked())
                {
                    break;
                }
            }

            return framesFilled;
        }
    }

    private void OpenInternal()
    {
        AVFormatContext* fmtCtx = null;
        if (ffmpeg.avformat_open_input(&fmtCtx, _filePath, null, null) < 0 || fmtCtx == null)
        {
            throw new InvalidOperationException($"FFmpeg could not open audio source '{Path.GetFileName(_filePath)}'.");
        }

        _formatCtx = fmtCtx;

        try
        {
            if (ffmpeg.avformat_find_stream_info(_formatCtx, null) < 0)
            {
                throw new InvalidOperationException($"Could not read audio stream info for '{Path.GetFileName(_filePath)}'.");
            }

            AVCodec* codec = null;
            int streamIndex = ffmpeg.av_find_best_stream(_formatCtx, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, &codec, 0);
            if (streamIndex < 0 || codec == null)
            {
                throw new InvalidOperationException($"No decodable audio stream found in '{Path.GetFileName(_filePath)}'.");
            }

            _audioStreamIndex = streamIndex;
            AVStream* stream = _formatCtx->streams[streamIndex];
            _timeBaseSeconds = ffmpeg.av_q2d(stream->time_base);
            if (!double.IsFinite(_timeBaseSeconds) || _timeBaseSeconds <= 0.0)
            {
                _timeBaseSeconds = 1.0 / _outputSampleRate;
            }

            _streamStartPts = stream->start_time != ffmpeg.AV_NOPTS_VALUE ? stream->start_time : 0;

            AVCodecContext* ctx = ffmpeg.avcodec_alloc_context3(codec);
            if (ctx == null)
            {
                throw new OutOfMemoryException("Failed to allocate FFmpeg audio codec context.");
            }

            _codecCtx = ctx;
            if (ffmpeg.avcodec_parameters_to_context(_codecCtx, stream->codecpar) < 0 ||
                ffmpeg.avcodec_open2(_codecCtx, codec, null) < 0)
            {
                throw new InvalidOperationException($"Could not open audio codec for '{Path.GetFileName(_filePath)}'.");
            }

            AVChannelLayout outLayout;
            ffmpeg.av_channel_layout_default(&outLayout, OutputChannels);

            AVChannelLayout inLayout = _codecCtx->ch_layout;
            bool allocatedFallbackInLayout = false;
            if (inLayout.nb_channels <= 0)
            {
                ffmpeg.av_channel_layout_default(&inLayout, Math.Max(1, stream->codecpar->ch_layout.nb_channels));
                allocatedFallbackInLayout = true;
            }

            SwrContext* swr = null;
            int swrErr = ffmpeg.swr_alloc_set_opts2(
                &swr,
                &outLayout,
                AVSampleFormat.AV_SAMPLE_FMT_FLT,
                _outputSampleRate,
                &inLayout,
                _codecCtx->sample_fmt,
                _codecCtx->sample_rate > 0 ? _codecCtx->sample_rate : _outputSampleRate,
                0,
                null);

            ffmpeg.av_channel_layout_uninit(&outLayout);
            if (allocatedFallbackInLayout)
            {
                ffmpeg.av_channel_layout_uninit(&inLayout);
            }

            if (swrErr < 0 || swr == null || ffmpeg.swr_init(swr) < 0)
            {
                if (swr != null)
                {
                    ffmpeg.swr_free(&swr);
                }

                throw new InvalidOperationException($"Could not initialize FFmpeg audio resampler for '{Path.GetFileName(_filePath)}'.");
            }

            _swrCtx = swr;
            _frame = ffmpeg.av_frame_alloc();
            _packet = ffmpeg.av_packet_alloc();
            if (_frame == null || _packet == null)
            {
                throw new OutOfMemoryException("Failed to allocate FFmpeg audio frame/packet buffers.");
            }
        }
        catch
        {
            FreeNativeResourcesLocked();
            throw;
        }
    }

    private void SeekLocked(double targetSeconds)
    {
        long seekPts = _streamStartPts + (long)Math.Floor(Math.Max(0.0, targetSeconds) / _timeBaseSeconds);
        ffmpeg.av_seek_frame(_formatCtx, _audioStreamIndex, seekPts, ffmpeg.AVSEEK_FLAG_BACKWARD);
        ffmpeg.avcodec_flush_buffers(_codecCtx);
        _pendingOffset = 0;
        _pendingCount = 0;
        _eofReached = false;
        _cursorSeconds = targetSeconds;

        // Decode and discard any pre-roll samples before targetSeconds so timeline alignment stays sample-accurate.
        int guard = 0;
        while (guard++ < 128 && DecodeNextAudioChunkLocked())
        {
            double chunkDuration = (_pendingCount / (double)OutputChannels) / _outputSampleRate;
            if (_cursorSeconds + chunkDuration <= targetSeconds - 0.005)
            {
                _pendingOffset = 0;
                _pendingCount = 0;
                continue;
            }

            if (targetSeconds > _cursorSeconds)
            {
                int skipFrames = (int)Math.Floor((targetSeconds - _cursorSeconds) * _outputSampleRate);
                int availFrames = _pendingCount / OutputChannels;
                int clampedSkip = Math.Clamp(skipFrames, 0, availFrames);
                _pendingOffset = clampedSkip * OutputChannels;
                _cursorSeconds += clampedSkip / (double)_outputSampleRate;
            }

            break;
        }
    }

    private bool DecodeNextAudioChunkLocked()
    {
        int guard = 0;
        while (guard++ < 256)
        {
            int recv = ffmpeg.avcodec_receive_frame(_codecCtx, _frame);
            if (recv == 0)
            {
                if (_frame->nb_samples <= 0 || _frame->extended_data == null)
                {
                    ffmpeg.av_frame_unref(_frame);
                    continue;
                }

                long rawPts = _frame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE
                    ? _frame->best_effort_timestamp
                    : _frame->pts;
                if (rawPts != ffmpeg.AV_NOPTS_VALUE)
                {
                    _cursorSeconds = Math.Max(0.0, (rawPts - _streamStartPts) * _timeBaseSeconds);
                }

                int maxOutSamples = ffmpeg.swr_get_out_samples(_swrCtx, _frame->nb_samples);
                if (maxOutSamples <= 0)
                {
                    maxOutSamples = Math.Max(_frame->nb_samples * 2, 1024);
                }

                int neededFloats = maxOutSamples * OutputChannels;
                if (_pendingSamples.Length < neededFloats)
                {
                    _pendingSamples = new float[neededFloats];
                }

                int convertedFrames;
                fixed (float* outPtr = _pendingSamples)
                {
                    byte* outBytePtr = (byte*)outPtr;
                    convertedFrames = ffmpeg.swr_convert(
                        _swrCtx,
                        &outBytePtr,
                        maxOutSamples,
                        _frame->extended_data,
                        _frame->nb_samples);
                }

                ffmpeg.av_frame_unref(_frame);
                if (convertedFrames > 0)
                {
                    _pendingOffset = 0;
                    _pendingCount = convertedFrames * OutputChannels;
                    return true;
                }

                continue;
            }

            if (recv == ffmpeg.AVERROR_EOF)
            {
                _eofReached = true;
                return false;
            }

            if (recv != ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                _eofReached = true;
                return false;
            }

            int readRes = ffmpeg.av_read_frame(_formatCtx, _packet);
            if (readRes < 0)
            {
                ffmpeg.avcodec_send_packet(_codecCtx, null);
                continue;
            }

            if (_packet->stream_index == _audioStreamIndex)
            {
                ffmpeg.avcodec_send_packet(_codecCtx, _packet);
            }

            ffmpeg.av_packet_unref(_packet);
        }

        return false;
    }

    private void FreeNativeResourcesLocked()
    {
        if (_swrCtx != null)
        {
            SwrContext* s = _swrCtx;
            ffmpeg.swr_free(&s);
            _swrCtx = null;
        }

        if (_frame != null)
        {
            AVFrame* f = _frame;
            ffmpeg.av_frame_free(&f);
            _frame = null;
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

        if (_formatCtx != null)
        {
            AVFormatContext* fmt = _formatCtx;
            ffmpeg.avformat_close_input(&fmt);
            _formatCtx = null;
        }
    }

    public void Dispose()
    {
        lock (_readLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            FreeNativeResourcesLocked();
        }

        GC.SuppressFinalize(this);
    }

    ~FfmpegNativeAudioTrackReader()
    {
        if (!_disposed)
        {
            _disposed = true;
            FreeNativeResourcesLocked();
        }
    }
}
