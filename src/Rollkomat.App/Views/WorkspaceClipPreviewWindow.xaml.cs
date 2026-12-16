using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Rollkomat.App.Themes;
using Rollkomat.App.ViewModels;
using Rollkomat.Core.Media;

namespace Rollkomat.App.Views;

/// <summary>
/// Non-modal, single-instance clip preview window for Workspace assets (video clips and still images).
/// Plays video clips natively via WPF MediaElement (strictly read-only) and automatically falls back
/// to a temporary FFmpeg H.264/AAC preview when native decoding fails for camera codecs or containers.
/// </summary>
public partial class WorkspaceClipPreviewWindow : Window
{
    private readonly IClipPreviewTranscodeService _transcodeService;
    private readonly DispatcherTimer _positionTimer;

    private CancellationTokenSource? _loadCts;
    private string? _currentAssetFilePath;
    private string? _activeTempPreviewDir;
    private bool _isCurrentAssetVideo;
    private bool _isPlaying;
    private bool _isMuted;
    private bool _isUpdatingSeekSlider;
    private bool _isUserDraggingSeekSlider;
    private bool _hasAttemptedFallback;
    private bool _isClosing;

    public WorkspaceClipPreviewWindow(IClipPreviewTranscodeService transcodeService)
    {
        _transcodeService = transcodeService ?? throw new ArgumentNullException(nameof(transcodeService));
        InitializeComponent();
        WindowChromeHelper.EnableDarkTitleBar(this);

        _positionTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _positionTimer.Tick += OnPositionTimerTick;

        ClipMediaElement.Volume = VolumeSlider.Value;
        Closed += OnWindowClosed;
    }

    /// <summary>
    /// Raised immediately before video playback starts so the main window can pause other audio/video players.
    /// </summary>
    public event EventHandler? PlaybackStarted;

    /// <summary>
    /// Loads a Workspace video clip or still image into the preview window.
    /// Avoids restarting playback when the same asset is already loaded (for example, during multi-select in Workspace).
    /// </summary>
    public void LoadAsset(WorkspaceAssetItemViewModel? asset, bool forceReload = false)
    {
        if (_isClosing)
        {
            return;
        }

        if (!forceReload &&
            asset is not null &&
            string.Equals(_currentAssetFilePath, asset.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            ClipSubtitleText.Text = asset.SummaryPreview;
            return;
        }

        CancelAndResetCurrentMedia();

        if (asset is null)
        {
            ShowEmptyState("Select a clip or image in Workspace to preview.");
            return;
        }

        _currentAssetFilePath = asset.FilePath;
        _isCurrentAssetVideo = asset.IsVideo;
        _hasAttemptedFallback = false;

        Title = $"Clip Preview — {asset.FileName}";
        ClipTitleText.Text = asset.FileName;
        ClipSubtitleText.Text = asset.SummaryPreview;

        if (!File.Exists(asset.FilePath))
        {
            ShowOverlay("Source file was not found on disk.", showProgress: false);
            TransportBar.Visibility = Visibility.Collapsed;
            TransportBar.IsEnabled = false;
            return;
        }

        if (asset.IsStillImage)
        {
            LoadStillImage(asset.FilePath);
            return;
        }

        LoadVideoNative(asset.FilePath);
    }

    /// <summary>
    /// Releases the currently loaded media if its file path matches any removed Workspace asset.
    /// </summary>
    public void ClearAssetIfMatching(IReadOnlyCollection<string> removedPaths)
    {
        if (string.IsNullOrWhiteSpace(_currentAssetFilePath) || removedPaths is null || removedPaths.Count == 0)
        {
            return;
        }

        if (removedPaths.Contains(_currentAssetFilePath, StringComparer.OrdinalIgnoreCase))
        {
            CancelAndResetCurrentMedia();
            ShowEmptyState("The previewed clip was removed from Workspace.");
        }
    }

    /// <summary>
    /// Pauses active video playback (called when the main window starts Music Track or Reel Preview playback).
    /// </summary>
    public void PausePlayback()
    {
        if (!_isCurrentAssetVideo || !_isPlaying || ClipMediaElement.Source is null)
        {
            return;
        }

        ClipMediaElement.Pause();
        _positionTimer.Stop();
        _isPlaying = false;
        PlayPauseButton.Content = "Play";
        UpdateTimeDisplay();
    }

    private void LoadStillImage(string imageFilePath)
    {
        TransportBar.Visibility = Visibility.Collapsed;
        TransportBar.IsEnabled = false;
        ClipMediaElement.Visibility = Visibility.Collapsed;
        SetPlaybackBadge("Still Image");

        BitmapImage? image = WorkspaceAssetItemViewModel.LoadFrozenStillImage(imageFilePath, decodePixelWidth: null);
        if (image is null)
        {
            StillImagePreview.Source = null;
            StillImagePreview.Visibility = Visibility.Collapsed;
            ShowOverlay("Could not decode still image.", showProgress: false);
            return;
        }

        StillImagePreview.Source = image;
        StillImagePreview.Visibility = Visibility.Visible;
        HideOverlay();
    }

    private void LoadVideoNative(string videoFilePath)
    {
        StillImagePreview.Source = null;
        StillImagePreview.Visibility = Visibility.Collapsed;

        TransportBar.Visibility = Visibility.Visible;
        TransportBar.IsEnabled = true;
        ClipMediaElement.Visibility = Visibility.Visible;
        SetPlaybackBadge("Native");
        HideOverlay();

        ResetSeekUi();
        ClipMediaElement.IsMuted = _isMuted;
        ClipMediaElement.Volume = VolumeSlider.Value;
        ClipMediaElement.Source = new Uri(videoFilePath, UriKind.Absolute);
        ClipMediaElement.Position = TimeSpan.Zero;

        PlaybackStarted?.Invoke(this, EventArgs.Empty);
        ClipMediaElement.Play();
        _isPlaying = true;
        PlayPauseButton.Content = "Pause";
        _positionTimer.Start();
    }

    private async void OnClipMediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        if (_isClosing || !_isCurrentAssetVideo || string.IsNullOrWhiteSpace(_currentAssetFilePath))
        {
            return;
        }

        _positionTimer.Stop();
        _isPlaying = false;
        PlayPauseButton.Content = "Play";

        // Automatically fall back once to a fast read-only FFmpeg H.264/AAC temporary preview
        // when native Windows Media Foundation cannot decode the source codec/container.
        if (!_hasAttemptedFallback)
        {
            _hasAttemptedFallback = true;
            await StartFfmpegFallbackTranscodeAsync(_currentAssetFilePath);
            return;
        }

        string detail = e.ErrorException?.Message ?? "Unsupported codec or unreadable video stream.";
        ShowOverlay($"Could not play video clip: {detail}", showProgress: false);
        TransportBar.IsEnabled = false;
    }

    private async Task StartFfmpegFallbackTranscodeAsync(string sourceVideoPath)
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        CancellationToken cancellationToken = _loadCts.Token;

        ReleaseMediaElement();
        TransportBar.IsEnabled = false;
        SetPlaybackBadge("FFmpeg Fallback");
        ShowOverlay(
            "Native Windows player cannot decode this codec/container.\nPreparing a compatible temporary preview via FFmpeg (read-only)...",
            showProgress: true);

        try
        {
            ClipPreviewTranscodeResult result = await Task.Run(
                () => _transcodeService.TranscodeCompatiblePreviewAsync(sourceVideoPath, cancellationToken),
                CancellationToken.None);

            if (cancellationToken.IsCancellationRequested ||
                _isClosing ||
                !string.Equals(_currentAssetFilePath, sourceVideoPath, StringComparison.OrdinalIgnoreCase))
            {
                _transcodeService.SafeDeleteTempDirectory(result.TempDirectory);
                return;
            }

            _activeTempPreviewDir = result.TempDirectory;
            HideOverlay();
            TransportBar.IsEnabled = true;
            ClipMediaElement.Visibility = Visibility.Visible;
            ResetSeekUi();

            ClipMediaElement.IsMuted = _isMuted;
            ClipMediaElement.Volume = VolumeSlider.Value;
            ClipMediaElement.Source = new Uri(result.PreviewFilePath, UriKind.Absolute);
            ClipMediaElement.Position = TimeSpan.Zero;

            PlaybackStarted?.Invoke(this, EventArgs.Empty);
            ClipMediaElement.Play();
            _isPlaying = true;
            PlayPauseButton.Content = "Pause";
            _positionTimer.Start();
        }
        catch (OperationCanceledException)
        {
            // Superseded by clip switch or window close.
        }
        catch (Exception ex)
        {
            if (!_isClosing && string.Equals(_currentAssetFilePath, sourceVideoPath, StringComparison.OrdinalIgnoreCase))
            {
                ShowOverlay($"Could not prepare temporary clip preview: {ex.Message}", showProgress: false);
                TransportBar.IsEnabled = false;
            }
        }
    }

    private void OnClipMediaOpened(object sender, RoutedEventArgs e)
    {
        if (ClipMediaElement.NaturalDuration.HasTimeSpan)
        {
            _isUpdatingSeekSlider = true;
            try
            {
                SeekSlider.Maximum = Math.Max(0.1, ClipMediaElement.NaturalDuration.TimeSpan.TotalSeconds);
                SeekSlider.Value = ClipMediaElement.Position.TotalSeconds;
            }
            finally
            {
                _isUpdatingSeekSlider = false;
            }
        }

        UpdateTimeDisplay();
    }

    private void OnClipMediaEnded(object sender, RoutedEventArgs e)
    {
        _positionTimer.Stop();
        ClipMediaElement.Pause();
        _isPlaying = false;
        PlayPauseButton.Content = "Play";
        UpdateTimeDisplay();
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        TogglePlayPause();
    }

    private void TogglePlayPause()
    {
        if (!_isCurrentAssetVideo || ClipMediaElement.Source is null)
        {
            return;
        }

        if (_isPlaying)
        {
            PausePlayback();
            return;
        }

        // If playback already reached the end, restart from 0s smoothly.
        if (ClipMediaElement.NaturalDuration.HasTimeSpan)
        {
            double total = ClipMediaElement.NaturalDuration.TimeSpan.TotalSeconds;
            if (total > 0.1 && ClipMediaElement.Position.TotalSeconds >= total - 0.15)
            {
                ClipMediaElement.Position = TimeSpan.Zero;
            }
        }

        PlaybackStarted?.Invoke(this, EventArgs.Empty);
        ClipMediaElement.Play();
        _isPlaying = true;
        PlayPauseButton.Content = "Pause";
        _positionTimer.Start();
    }

    private void OnStopClick(object sender, RoutedEventArgs e)
    {
        if (!_isCurrentAssetVideo || ClipMediaElement.Source is null)
        {
            return;
        }

        _positionTimer.Stop();
        ClipMediaElement.Stop();
        ClipMediaElement.Position = TimeSpan.Zero;
        _isPlaying = false;
        PlayPauseButton.Content = "Play";
        UpdateTimeDisplay();
    }

    private void OnMuteToggleClick(object sender, RoutedEventArgs e)
    {
        _isMuted = !_isMuted;
        ClipMediaElement.IsMuted = _isMuted;
        MuteButton.Content = _isMuted ? "Unmute" : "Mute";
    }

    private void OnVolumeSliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ClipMediaElement is null)
        {
            return;
        }

        ClipMediaElement.Volume = Math.Clamp(e.NewValue, 0.0, 1.0);
        if (_isMuted && e.NewValue > 0.0)
        {
            _isMuted = false;
            ClipMediaElement.IsMuted = false;
            MuteButton.Content = "Mute";
        }
    }

    private void OnSeekSliderDragStarted(object sender, DragStartedEventArgs e) =>
        _isUserDraggingSeekSlider = true;

    private void OnSeekSliderDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _isUserDraggingSeekSlider = false;
        if (ClipMediaElement.Source is not null)
        {
            ClipMediaElement.Position = TimeSpan.FromSeconds(Math.Max(0.0, SeekSlider.Value));
            UpdateTimeDisplay();
        }
    }

    private void OnSeekSliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingSeekSlider || _isUserDraggingSeekSlider || ClipMediaElement.Source is null)
        {
            return;
        }

        if (Math.Abs(ClipMediaElement.Position.TotalSeconds - e.NewValue) > 0.25)
        {
            ClipMediaElement.Position = TimeSpan.FromSeconds(Math.Max(0.0, e.NewValue));
            UpdateTimeDisplay();
        }
    }

    private void OnPositionTimerTick(object? sender, EventArgs e)
    {
        if (_isUserDraggingSeekSlider || ClipMediaElement.Source is null)
        {
            return;
        }

        UpdateTimeDisplay();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }

        if (e.Key == Key.Space && _isCurrentAssetVideo && TransportBar.IsEnabled)
        {
            e.Handled = true;
            TogglePlayPause();
        }
    }

    private void UpdateTimeDisplay()
    {
        double current = ClipMediaElement.Position.TotalSeconds;
        double total = ClipMediaElement.NaturalDuration.HasTimeSpan
            ? ClipMediaElement.NaturalDuration.TimeSpan.TotalSeconds
            : SeekSlider.Maximum;

        _isUpdatingSeekSlider = true;
        try
        {
            SeekSlider.Value = Math.Clamp(current, 0.0, Math.Max(0.1, total));
        }
        finally
        {
            _isUpdatingSeekSlider = false;
        }

        TimecodeLabel.Text =
            $"{TimelineSlotItemViewModel.FormatShortTime(current)} / {TimelineSlotItemViewModel.FormatShortTime(total)}";
    }

    private void ResetSeekUi()
    {
        _isUpdatingSeekSlider = true;
        try
        {
            SeekSlider.Value = 0;
            SeekSlider.Maximum = 100;
            TimecodeLabel.Text = "00:00.0 / 00:00.0";
        }
        finally
        {
            _isUpdatingSeekSlider = false;
        }
    }

    private void ShowEmptyState(string message)
    {
        Title = "Clip Preview — Rollkomat";
        ClipTitleText.Text = "No clip selected";
        ClipSubtitleText.Text = message;
        PlaybackModeBadge.Visibility = Visibility.Collapsed;
        TransportBar.Visibility = Visibility.Collapsed;
        TransportBar.IsEnabled = false;
        StillImagePreview.Source = null;
        StillImagePreview.Visibility = Visibility.Collapsed;
        ClipMediaElement.Visibility = Visibility.Collapsed;
        ShowOverlay(message, showProgress: false);
    }

    private void ShowOverlay(string message, bool showProgress)
    {
        StatusOverlayText.Text = message;
        TranscodeProgressBar.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
        StatusOverlay.Visibility = Visibility.Visible;
    }

    private void HideOverlay()
    {
        TranscodeProgressBar.Visibility = Visibility.Collapsed;
        StatusOverlay.Visibility = Visibility.Collapsed;
    }

    private void SetPlaybackBadge(string text)
    {
        PlaybackModeBadgeText.Text = text;
        PlaybackModeBadge.Visibility = Visibility.Visible;
    }

    private void ReleaseMediaElement()
    {
        _positionTimer.Stop();
        _isPlaying = false;
        PlayPauseButton.Content = "Play";
        ClipMediaElement.Stop();
        ClipMediaElement.Close();
        ClipMediaElement.Source = null;
    }

    private void CancelAndResetCurrentMedia()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        ReleaseMediaElement();
        StillImagePreview.Source = null;
        _currentAssetFilePath = null;
        _isCurrentAssetVideo = false;
        _hasAttemptedFallback = false;

        if (!string.IsNullOrWhiteSpace(_activeTempPreviewDir))
        {
            string dirToDelete = _activeTempPreviewDir;
            _activeTempPreviewDir = null;
            _transcodeService.SafeDeleteTempDirectory(dirToDelete);
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosing = true;
        _positionTimer.Tick -= OnPositionTimerTick;
        CancelAndResetCurrentMedia();
    }
}
