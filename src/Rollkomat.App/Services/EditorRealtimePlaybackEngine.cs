using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NAudio.Wave;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Editor;
using Rollkomat.Core.Editor;
using Rollkomat.Core.Editor.Engine;
using Rollkomat.Core.Media;

namespace Rollkomat.App.Services;

/// <summary>
/// Live diagnostic snapshot emitted by <see cref="EditorRealtimePlaybackEngine"/> for the Preview Monitor status bar.
/// </summary>
public sealed record EditorPlaybackTelemetry(
    bool IsPlaying,
    double PlaybackRate,
    bool IsNativeEngineReady,
    string ActiveDecoderLabel,
    string ActiveSkiaBackendLabel,
    string ActiveAudioBackendLabel,
    bool IsProxyActive,
    double MeasuredFps,
    string? FallbackNotice);

/// <summary>
/// WPF real-time Option B playback &amp; preview coordinator for Module 3.
/// Pairs <see cref="EditorTimelineAudioMixer"/> (Audio Master Clock via NAudio WASAPI / WaveOut fallback)
/// with <see cref="SkiaTimelineFrameCompositor"/> and <see cref="VideoDecoderPool"/> rendering directly
/// into a reusable WPF <see cref="WriteableBitmap"/> with frame-drop protection and graceful Stage 3A fallback.
/// </summary>
public sealed class EditorRealtimePlaybackEngine : IDisposable
{
    private readonly AppSettings _appSettings;
    private readonly Func<VideoEditorSettings> _getEditorSettings;
    private readonly VideoDecoderPool _decoderPool;
    private readonly SkiaTimelineFrameCompositor _compositor = new();
    private readonly EditorTimelineAudioMixer _audioMixer = new();
    private readonly Dispatcher _uiDispatcher;

    private readonly object _stateLock = new();
    private readonly object _bitmapLock = new();

    private EditorTimelineDocument _currentDocument = EditorTimelineDocument.CreateStarter();
    private WriteableBitmap? _previewBitmap;
    private IWavePlayer? _wavePlayer;
    private CancellationTokenSource? _playbackLoopCts;
    private Task? _playbackLoopTask;
    private CancellationTokenSource? _singleFrameCts;

    private bool _isPlaying;
    private bool _isLooping;
    private double _playbackRate = 1.0;
    private double _playheadSeconds;
    private string _activeAudioBackendLabel = "Idle";
    private string _activeDecoderLabel = "Idle";
    private string _activeSkiaLabel = "Skia CPU Raster";
    private bool _isProxyActive;
    private double _measuredFps;
    private bool _isNativeEngineReady;
    private string? _fallbackNotice;
    private bool _disposed;

    public EditorRealtimePlaybackEngine(
        AppSettings appSettings,
        Func<VideoEditorSettings> getEditorSettings,
        EditorProxyService proxyService,
        IEditorFramePreviewService fallbackFrameService,
        Dispatcher uiDispatcher)
    {
        _appSettings = appSettings ?? throw new ArgumentNullException(nameof(appSettings));
        _getEditorSettings = getEditorSettings ?? throw new ArgumentNullException(nameof(getEditorSettings));
        _uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
        _decoderPool = new VideoDecoderPool(proxyService, fallbackFrameService);

        RefreshNativeRuntimeStatus();
        _decoderPool.ApplySettings(_getEditorSettings());
    }

    /// <summary>
    /// Raised on the UI thread when a newly composited frame is available (passes the reusable WriteableBitmap and overlay status).
    /// </summary>
    public event Action<ImageSource?, string, EditorPlaybackTelemetry>? FramePresented;

    /// <summary>
    /// Raised on the UI thread as the playhead advances during playback.
    /// </summary>
    public event Action<double>? PlayheadTicked;

    /// <summary>
    /// Raised on the UI thread when playback starts, pauses, stops, or reaches the end of the timeline.
    /// </summary>
    public event Action<bool, double>? PlaybackStateChanged;

    public bool IsPlaying
    {
        get
        {
            lock (_stateLock)
            {
                return _isPlaying;
            }
        }
    }

    public double PlaybackRate
    {
        get
        {
            lock (_stateLock)
            {
                return _playbackRate;
            }
        }
    }

    public bool IsLooping
    {
        get
        {
            lock (_stateLock)
            {
                return _isLooping;
            }
        }
        set
        {
            lock (_stateLock)
            {
                _isLooping = value;
            }

            _audioMixer.SetPlaybackParameters(PlaybackRate, value);
        }
    }

    public bool IsNativeEngineReady
    {
        get
        {
            lock (_stateLock)
            {
                return _isNativeEngineReady;
            }
        }
    }

    public string? FallbackNotice
    {
        get
        {
            lock (_stateLock)
            {
                return _fallbackNotice;
            }
        }
    }

    /// <summary>
    /// Re-probes portable/local FFmpeg Shared DLLs (called at startup and after downloading DLLs in Video Editor Settings).
    /// </summary>
    public FfmpegNativeLoadResult RefreshNativeRuntimeStatus()
    {
        PortableToolResolution resolution = PortableToolPathResolver.Resolve(_appSettings, _getEditorSettings());
        FfmpegNativeLoadResult loadResult = FfmpegNativeLibraryLoader.TryEnsureInitialized(resolution);

        lock (_stateLock)
        {
            _isNativeEngineReady = loadResult.IsReady;
            _fallbackNotice = loadResult.IsReady ? null : loadResult.StatusMessage;
        }

        return loadResult;
    }

    /// <summary>
    /// Applies updated <see cref="VideoEditorSettings"/> (cache size, hardware decode mode, preview quality, audio settings).
    /// </summary>
    public void ApplySettings(VideoEditorSettings settings)
    {
        VideoEditorSettings normalized = VideoEditorSettings.NormalizeOrDefault(settings);
        _decoderPool.ApplySettings(normalized);
        RefreshNativeRuntimeStatus();

        bool wasPlaying = IsPlaying;
        if (wasPlaying)
        {
            EditorTimelineDocument docSnapshot;
            double pos;
            double rate;
            lock (_stateLock)
            {
                docSnapshot = _currentDocument;
                pos = _playheadSeconds;
                rate = _playbackRate;
            }

            Pause();
            StartPlaybackInternal(docSnapshot, pos, rate);
        }
    }

    /// <summary>
    /// Updates the live document snapshot (called during edits and live Inspector slider scrubbing).
    /// </summary>
    public void UpdateDocument(EditorTimelineDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        lock (_stateLock)
        {
            _currentDocument = document;
        }

        _audioMixer.UpdateDocument(document);
    }

    /// <summary>
    /// Invalidates cached frames and open decoders for one source file (for example, once a proxy finishes generating).
    /// </summary>
    public void InvalidateSource(string sourceFilePath) => _decoderPool.InvalidateSource(sourceFilePath);

    /// <summary>
    /// Releases all open video/audio file handles when switching projects or clearing caches.
    /// </summary>
    public void ReleaseMediaHandles()
    {
        Stop();
        _decoderPool.ClearAll();
        _audioMixer.ReleaseReaders();
    }

    /// <summary>
    /// Starts real-time playback at <paramref name="startSeconds"/> with optional shuttle <paramref name="rate"/> (e.g. 1.0, 2.0, -1.0).
    /// Returns false with an explanatory notice if native FFmpeg Shared DLLs are not staged yet.
    /// </summary>
    public bool StartPlayback(EditorTimelineDocument document, double startSeconds, double rate = 1.0)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_disposed)
        {
            return false;
        }

        RefreshNativeRuntimeStatus();
        if (!IsNativeEngineReady)
        {
            // Still allow playback if timeline contains only stills/text (no native video/audio needed!),
            // otherwise inform caller gracefully so Stage 3A frame preview stays active.
            bool hasVideoOrAudio = document.Clips.Any(c => c.Kind is EditorClipKind.Video or EditorClipKind.Audio);
            if (hasVideoOrAudio)
            {
                return false;
            }
        }

        if (document.TotalDurationSeconds <= 0.001)
        {
            return false;
        }

        double clampedStart = Math.Clamp(startSeconds, 0.0, document.TotalDurationSeconds);
        if (rate > 0.0 && clampedStart >= document.TotalDurationSeconds - 0.02)
        {
            clampedStart = 0.0;
        }

        StartPlaybackInternal(document, clampedStart, rate);
        return true;
    }

    /// <summary>
    /// Pauses playback cleanly at the current playhead and releases the audio output device.
    /// </summary>
    public void Pause()
    {
        StopPlaybackLoopAndAudio(resetPlayheadToZero: false);
    }

    /// <summary>
    /// Stops playback, releases native audio/video handles, and returns the playhead to 0.0s.
    /// </summary>
    public void Stop()
    {
        StopPlaybackLoopAndAudio(resetPlayheadToZero: true);
        _decoderPool.ReleaseOpenDecoders();
        _audioMixer.ReleaseReaders();
    }

    /// <summary>
    /// Updates playback shuttle rate while already playing (for J/K/L NLE controls).
    /// </summary>
    public void SetShuttleRate(EditorTimelineDocument document, double currentPlayheadSeconds, double rate)
    {
        if (Math.Abs(rate) < 0.001)
        {
            Pause();
            return;
        }

        double clampedRate = Math.Clamp(rate, -4.0, 4.0);
        if (!IsPlaying)
        {
            StartPlayback(document, currentPlayheadSeconds, clampedRate);
            return;
        }

        lock (_stateLock)
        {
            _playbackRate = clampedRate;
        }

        _audioMixer.SetPlaybackParameters(clampedRate, IsLooping);
        PublishTelemetrySnapshotOnly();
    }

    /// <summary>
    /// Seeks cleanly while playing or paused without leaking frames.
    /// </summary>
    public void SeekTo(EditorTimelineDocument document, double seconds)
    {
        ArgumentNullException.ThrowIfNull(document);
        double clamped = double.IsFinite(seconds) ? Math.Max(0.0, seconds) : 0.0;
        lock (_stateLock)
        {
            _currentDocument = document;
            _playheadSeconds = clamped;
        }

        _audioMixer.Seek(clamped);
        if (!IsPlaying)
        {
            RequestSingleFrameRender(document, clamped, highQuality: true, debounceMs: 0);
        }
    }

    /// <summary>
    /// Renders a single high-quality composited frame asynchronously (used when paused, scrubbing, or adjusting Inspector sliders live).
    /// </summary>
    public void RequestSingleFrameRender(
        EditorTimelineDocument document,
        double timelineSeconds,
        bool highQuality = true,
        int debounceMs = 0)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_disposed)
        {
            return;
        }

        CancelPendingSingleFrame();
        var cts = new CancellationTokenSource();
        _singleFrameCts = cts;
        CancellationToken token = cts.Token;

        lock (_stateLock)
        {
            _currentDocument = document;
            _playheadSeconds = Math.Max(0.0, timelineSeconds);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (debounceMs > 0)
                {
                    await Task.Delay(debounceMs, token).ConfigureAwait(false);
                }

                VideoEditorSettings settings = _getEditorSettings();
                ComposedPreviewFrame frame = _compositor.CompositeFrame(
                    document,
                    settings,
                    _decoderPool,
                    timelineSeconds,
                    highQualityScale: highQuality,
                    cancellationToken: token);

                if (token.IsCancellationRequested || _disposed)
                {
                    return;
                }

                lock (_stateLock)
                {
                    _activeDecoderLabel = frame.ActiveDecoderLabel;
                    _activeSkiaLabel = frame.ActiveSkiaBackendLabel;
                    _isProxyActive = frame.IsProxyUsed;
                }

                PresentComposedFrameOnUi(document, frame, timelineSeconds);
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer scrub or slider frame request.
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && !_disposed)
                {
                    EditorPlaybackTelemetry telemetry = BuildTelemetry();
                    _ = _uiDispatcher.BeginInvoke(
                        () => FramePresented?.Invoke(null, $"Preview error: {ex.Message}", telemetry),
                        DispatcherPriority.Render);
                }
            }
        }, CancellationToken.None);
    }

    public EditorPlaybackTelemetry BuildTelemetry()
    {
        lock (_stateLock)
        {
            return new EditorPlaybackTelemetry(
                IsPlaying: _isPlaying,
                PlaybackRate: _playbackRate,
                IsNativeEngineReady: _isNativeEngineReady,
                ActiveDecoderLabel: _activeDecoderLabel,
                ActiveSkiaBackendLabel: _activeSkiaLabel,
                ActiveAudioBackendLabel: _activeAudioBackendLabel,
                IsProxyActive: _isProxyActive,
                MeasuredFps: _measuredFps,
                FallbackNotice: _fallbackNotice);
        }
    }

    private void StartPlaybackInternal(EditorTimelineDocument document, double startSeconds, double rate)
    {
        StopPlaybackLoopAndAudio(resetPlayheadToZero: false);
        CancelPendingSingleFrame();

        VideoEditorSettings settings = _getEditorSettings();
        _decoderPool.ApplySettings(settings);
        _audioMixer.Configure(document, settings, rate, IsLooping);
        _audioMixer.Seek(startSeconds);

        bool audioStarted = TryStartAudioOutput(settings);

        var loopCts = new CancellationTokenSource();
        lock (_stateLock)
        {
            _currentDocument = document;
            _playheadSeconds = startSeconds;
            _playbackRate = rate;
            _isPlaying = true;
            _measuredFps = 0.0;
            _playbackLoopCts = loopCts;
        }

        _uiDispatcher.BeginInvoke(() => PlaybackStateChanged?.Invoke(true, rate));

        _playbackLoopTask = Task.Run(() => RunPlaybackRenderLoop(audioStarted, loopCts.Token));
    }

    private bool TryStartAudioOutput(VideoEditorSettings settings)
    {
        var provider = new MixerSampleProvider(_audioMixer);
        int latencyMs = Math.Clamp(settings.AudioLatencyMs, VideoEditorSettings.MinAudioLatencyMs, VideoEditorSettings.MaxAudioLatencyMs);

        // Try preferred backend first (NAudio 3 WasapiPlayer -> automatic fallback to WaveOut for legacy devices/GT 540M).
        if (settings.AudioBackend == EditorAudioBackend.WasapiShared)
        {
            try
            {
                IWavePlayer wasapi = new WasapiPlayerBuilder()
                    .WithSharedMode()
                    .WithEventSync()
                    .WithLatency(latencyMs)
                    .Build();
                wasapi.Init(provider);
                wasapi.Play();
                _wavePlayer = wasapi;
                lock (_stateLock)
                {
                    _activeAudioBackendLabel = $"WASAPI {latencyMs}ms";
                }

                return true;
            }
            catch (Exception)
            {
                // Fall back transparently to WaveOut below.
            }
        }

        try
        {
            var waveOut = new WaveOut
            {
                NumberOfBuffers = 3
            };
            waveOut.Init(provider);
            waveOut.Play();
            _wavePlayer = waveOut;
            lock (_stateLock)
            {
                _activeAudioBackendLabel = $"WaveOut {latencyMs}ms";
            }

            return true;
        }
        catch (Exception)
        {
            lock (_stateLock)
            {
                _activeAudioBackendLabel = "Stopwatch (No Audio Device)";
            }

            return false;
        }
    }

    private void RunPlaybackRenderLoop(bool useAudioMasterClock, CancellationToken token)
    {
        var wallClock = Stopwatch.StartNew();
        double lastWallSec = wallClock.Elapsed.TotalSeconds;
        int framesThisWindow = 0;
        double fpsWindowStart = lastWallSec;
        int uiFramePending = 0;

        while (!token.IsCancellationRequested && !_disposed)
        {
            EditorTimelineDocument doc;
            double rate;
            bool loop;
            lock (_stateLock)
            {
                doc = _currentDocument;
                rate = _playbackRate;
                loop = _isLooping;
            }

            VideoEditorSettings settings = _getEditorSettings();
            double targetFps = ResolveTargetPreviewFps(doc, settings);
            double frameBudgetSec = 1.0 / Math.Clamp(targetFps, 10.0, 60.0);

            double nowWall = wallClock.Elapsed.TotalSeconds;
            double dtWall = nowWall - lastWallSec;
            lastWallSec = nowWall;

            double currentTimelineSec;
            bool reachedEnd = false;

            if (useAudioMasterClock)
            {
                currentTimelineSec = _audioMixer.CurrentTimelineSeconds;
                reachedEnd = _audioMixer.HasReachedEnd;
            }
            else
            {
                double total = doc.TotalDurationSeconds;
                lock (_stateLock)
                {
                    double next = _playheadSeconds + (dtWall * rate);
                    if (rate < 0.0 && next <= 0.0)
                    {
                        next = 0.0;
                        reachedEnd = true;
                    }
                    else if (rate > 0.0 && total > 0.001 && next >= total)
                    {
                        if (loop)
                        {
                            next %= total;
                        }
                        else
                        {
                            next = total;
                            reachedEnd = true;
                        }
                    }

                    _playheadSeconds = Math.Max(0.0, next);
                    currentTimelineSec = _playheadSeconds;
                }
            }

            lock (_stateLock)
            {
                _playheadSeconds = currentTimelineSec;
            }

            // Skip presenting if UI thread is still copying the previous bitmap (frame-drop protection keeps audio smooth).
            if (Interlocked.CompareExchange(ref uiFramePending, 1, 0) == 0)
            {
                double renderStart = wallClock.Elapsed.TotalSeconds;
                try
                {
                    ComposedPreviewFrame frame = _compositor.CompositeFrame(
                        doc,
                        settings,
                        _decoderPool,
                        currentTimelineSec,
                        highQualityScale: false,
                        cancellationToken: token);

                    framesThisWindow++;
                    double elapsedWindow = wallClock.Elapsed.TotalSeconds - fpsWindowStart;
                    if (elapsedWindow >= 0.65)
                    {
                        double measured = framesThisWindow / elapsedWindow;
                        lock (_stateLock)
                        {
                            _measuredFps = Math.Round(measured, 1);
                        }

                        framesThisWindow = 0;
                        fpsWindowStart = wallClock.Elapsed.TotalSeconds;
                    }

                    lock (_stateLock)
                    {
                        _activeDecoderLabel = frame.ActiveDecoderLabel;
                        _activeSkiaLabel = frame.ActiveSkiaBackendLabel;
                        _isProxyActive = frame.IsProxyUsed;
                    }

                    if (!token.IsCancellationRequested && !_disposed)
                    {
                        _uiDispatcher.BeginInvoke(
                            () =>
                            {
                                try
                                {
                                    PresentComposedFrameDirectOnUi(doc, frame, currentTimelineSec);
                                    PlayheadTicked?.Invoke(currentTimelineSec);
                                }
                                finally
                                {
                                    Interlocked.Exchange(ref uiFramePending, 0);
                                }
                            },
                            DispatcherPriority.Render);
                    }
                    else
                    {
                        Interlocked.Exchange(ref uiFramePending, 0);
                    }
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Exchange(ref uiFramePending, 0);
                    break;
                }
                catch (Exception)
                {
                    Interlocked.Exchange(ref uiFramePending, 0);
                }

                double renderElapsed = wallClock.Elapsed.TotalSeconds - renderStart;
                double remainingMs = (frameBudgetSec - renderElapsed) * 1000.0;
                if (remainingMs > 2.0 && !token.IsCancellationRequested)
                {
                    Thread.Sleep((int)Math.Min(remainingMs, 60.0));
                }
            }
            else
            {
                Thread.Sleep(5);
            }

            if (reachedEnd)
            {
                _uiDispatcher.BeginInvoke(() =>
                {
                    Pause();
                    PlayheadTicked?.Invoke(currentTimelineSec);
                });
                break;
            }
        }
    }

    private void PresentComposedFrameOnUi(EditorTimelineDocument doc, ComposedPreviewFrame frame, double timelineSeconds)
    {
        if (_disposed)
        {
            return;
        }

        _uiDispatcher.BeginInvoke(
            () => PresentComposedFrameDirectOnUi(doc, frame, timelineSeconds),
            DispatcherPriority.Render);
    }

    private void PresentComposedFrameDirectOnUi(EditorTimelineDocument doc, ComposedPreviewFrame frame, double timelineSeconds)
    {
        if (_disposed)
        {
            return;
        }

        WriteableBitmap bitmap;
        lock (_bitmapLock)
        {
            if (_previewBitmap is null ||
                _previewBitmap.PixelWidth != frame.Width ||
                _previewBitmap.PixelHeight != frame.Height)
            {
                _previewBitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Pbgra32, null);
            }

            _previewBitmap.WritePixels(
                new Int32Rect(0, 0, frame.Width, frame.Height),
                frame.Pixels,
                frame.Stride,
                0);
            bitmap = _previewBitmap;
        }

        string overlayMessage = BuildOverlayMessage(doc, frame, timelineSeconds);
        EditorPlaybackTelemetry telemetry = BuildTelemetry();
        FramePresented?.Invoke(bitmap, overlayMessage, telemetry);
    }

    private string BuildOverlayMessage(EditorTimelineDocument doc, ComposedPreviewFrame frame, double timelineSeconds)
    {
        if (!string.IsNullOrWhiteSpace(frame.OfflineClipName))
        {
            return $"[OFFLINE] Source file missing: '{frame.OfflineClipName}'.";
        }

        if (doc.Clips.Count == 0)
        {
            return "Timeline empty — drag media here, click '+ Text', or use 'Send to Video Editor' from Module 2.";
        }

        if (!frame.HasVisibleContent)
        {
            return $"No active visual/text clip at {timelineSeconds:0.##}s.";
        }

        return string.Empty;
    }

    private void StopPlaybackLoopAndAudio(bool resetPlayheadToZero)
    {
        CancellationTokenSource? ctsToCancel;
        Task? loopTask;

        lock (_stateLock)
        {
            ctsToCancel = _playbackLoopCts;
            _playbackLoopCts = null;
            loopTask = _playbackLoopTask;
            _playbackLoopTask = null;
            _isPlaying = false;
            _playbackRate = 1.0;
            _measuredFps = 0.0;
            if (resetPlayheadToZero)
            {
                _playheadSeconds = 0.0;
            }
        }

        if (ctsToCancel is not null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }

        DisposeWavePlayerSafe();

        if (loopTask is not null && !loopTask.IsCompleted)
        {
            try
            {
                loopTask.Wait(TimeSpan.FromMilliseconds(400));
            }
            catch (Exception)
            {
                // Ignore task cancellation wait errors.
            }
        }

        ctsToCancel?.Dispose();

        lock (_stateLock)
        {
            _activeAudioBackendLabel = "Idle";
        }

        if (resetPlayheadToZero)
        {
            _audioMixer.Seek(0.0);
        }

        if (!_disposed)
        {
            _uiDispatcher.BeginInvoke(() => PlaybackStateChanged?.Invoke(false, 1.0));
        }
    }

    private void DisposeWavePlayerSafe()
    {
        IWavePlayer? player = Interlocked.Exchange(ref _wavePlayer, null);
        if (player is null)
        {
            return;
        }

        try
        {
            player.Stop();
        }
        catch (Exception)
        {
            // Ignore device disconnect errors on stop.
        }

        try
        {
            player.Dispose();
        }
        catch (Exception)
        {
            // Ignore device disposal errors.
        }
    }

    private void CancelPendingSingleFrame()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _singleFrameCts, null);
        if (prev is null)
        {
            return;
        }

        try
        {
            prev.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        prev.Dispose();
    }

    private void PublishTelemetrySnapshotOnly()
    {
        if (_disposed)
        {
            return;
        }

        EditorPlaybackTelemetry telemetry = BuildTelemetry();
        _uiDispatcher.BeginInvoke(() => FramePresented?.Invoke(_previewBitmap, string.Empty, telemetry));
    }

    private double GetCurrentPlayhead()
    {
        lock (_stateLock)
        {
            return _playheadSeconds;
        }
    }

    private static double ResolveTargetPreviewFps(EditorTimelineDocument doc, VideoEditorSettings settings)
    {
        double projectFps = ReelFormatCatalog.ToFramesPerSecond(doc.FrameRate);
        return settings.PreviewFpsMode switch
        {
            EditorPreviewFpsMode.Fps15LowEnd => 15.0,
            EditorPreviewFpsMode.Fps24 => Math.Min(24.0, projectFps),
            EditorPreviewFpsMode.Fps30 => Math.Min(30.0, projectFps),
            EditorPreviewFpsMode.MatchProjectFps => Math.Clamp(projectFps, 15.0, 60.0),
            _ => 30.0
        };
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPendingSingleFrame();
        StopPlaybackLoopAndAudio(resetPlayheadToZero: false);
        _decoderPool.Dispose();
        _audioMixer.Dispose();
    }

    /// <summary>
    /// Thin NAudio <see cref="ISampleProvider"/> adapter feeding stereo IEEE float32 samples
    /// directly from <see cref="EditorTimelineAudioMixer"/> into WASAPI or WaveOut.
    /// </summary>
    private sealed class MixerSampleProvider : ISampleProvider
    {
        private readonly EditorTimelineAudioMixer _mixer;
        private float[] _spanBridgeBuffer = new float[8192];

        public MixerSampleProvider(EditorTimelineAudioMixer mixer)
        {
            _mixer = mixer;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(mixer.SampleRate, EditorTimelineAudioMixer.Channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count) => _mixer.ReadSamples(buffer, offset, count);

        public int Read(Span<float> buffer)
        {
            if (buffer.IsEmpty)
            {
                return 0;
            }

            if (_spanBridgeBuffer.Length < buffer.Length)
            {
                _spanBridgeBuffer = new float[buffer.Length];
            }

            int read = _mixer.ReadSamples(_spanBridgeBuffer, 0, buffer.Length);
            _spanBridgeBuffer.AsSpan(0, read).CopyTo(buffer);
            return read;
        }
    }
}
