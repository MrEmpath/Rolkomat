using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Rollkomat.App.Themes;
using Rollkomat.App.ViewModels;

namespace Rollkomat.App.Views;

/// <summary>
/// Main application window for Rollkomat. Bridges WPF PasswordBox, Windows Explorer Drag &amp; Drop,
/// and MediaElement preview playback cleanly to <see cref="MainWindowViewModel"/>.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private readonly DispatcherTimer _previewTimer;
    private readonly DispatcherTimer _musicTimer;
    private readonly MediaPlayer _musicPlayer = new();
    private UserGuideWindow? _userGuideWindow;
    private WorkspaceClipPreviewWindow? _clipPreviewWindow;
    private bool _isSynchronizingPasswordBox;
    private bool _isUpdatingSeekSlider;
    private bool _isUserDraggingSeekSlider;
    private bool _isMusicLoaded;
    private bool _isMusicPlaying;
    private bool _isBorderlessFullscreen;
    private WindowState _preFullscreenWindowState = WindowState.Maximized;
    private WindowStyle _preFullscreenWindowStyle = WindowStyle.SingleBorderWindow;
    private ResizeMode _preFullscreenResizeMode = ResizeMode.CanResize;

    public MainWindow(MainWindowViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        WindowChromeHelper.EnableDarkTitleBar(this);
        DataContext = _viewModel;

        if (_viewModel.ShouldStartMaximizedWidescreen)
        {
            WindowState = WindowState.Maximized;
        }

        // Populate masked dots if a DPAPI-protected Bearer token was already stored locally.
        string initialToken = _viewModel.GetInitialBearerToken();
        if (!string.IsNullOrEmpty(initialToken))
        {
            _isSynchronizingPasswordBox = true;
            try
            {
                BearerTokenBox.Password = initialToken;
            }
            finally
            {
                _isSynchronizingPasswordBox = false;
            }
        }

        _previewTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _previewTimer.Tick += OnPreviewTimerTick;

        _musicTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _musicTimer.Tick += OnMusicTimerTick;
        _musicPlayer.MediaEnded += OnMusicMediaEnded;
        _musicPlayer.MediaFailed += OnMusicMediaFailed;

        _viewModel.BearerTokenCleared += OnBearerTokenCleared;
        _viewModel.ReelBuilder.PreviewMediaCleared += OnPreviewMediaCleared;
        _viewModel.ReelBuilder.PreviewMediaReady += OnPreviewMediaReady;
        _viewModel.ReelBuilder.SeekPreviewRequested += OnSeekPreviewRequested;
        _viewModel.ReelBuilder.AudioTrackMediaCleared += OnAudioTrackMediaCleared;
        _viewModel.ReelBuilder.AudioTrackMediaReady += OnAudioTrackMediaReady;
        _viewModel.ReelBuilder.SeekAudioTrackRequested += OnSeekAudioTrackRequested;
        _viewModel.ReelBuilder.WorkspaceAssetsRemoved += OnWorkspaceAssetsRemoved;
        _viewModel.VideoEditor.PlaybackStarted += OnVideoEditorPlaybackStarted;
        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnWindowLoaded;
        try
        {
            await _viewModel.RefreshAllModelsAtStartupAsync();
        }
        catch (Exception)
        {
            // Startup refresh is best-effort and must never crash window initialization.
        }
    }

    private void OnNetworkTokenPasswordBoxLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not PasswordBox passwordBox || passwordBox.DataContext is not NetworkModelItemViewModel row)
        {
            return;
        }

        if (!string.Equals(passwordBox.Password, row.ApiBearerToken, StringComparison.Ordinal))
        {
            passwordBox.Tag = "sync";
            try
            {
                passwordBox.Password = row.ApiBearerToken;
            }
            finally
            {
                passwordBox.Tag = null;
            }
        }
    }

    private void OnNetworkTokenPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not PasswordBox passwordBox ||
            Equals(passwordBox.Tag, "sync") ||
            passwordBox.DataContext is not NetworkModelItemViewModel row)
        {
            return;
        }

        row.SetApiBearerToken(passwordBox.Password);
    }

    private void OnToggleFullscreenClick(object sender, RoutedEventArgs e)
    {
        ToggleFullscreenMode();
    }

    private void OnMainWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullscreenMode();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _isBorderlessFullscreen)
        {
            ToggleFullscreenMode();
            e.Handled = true;
        }
    }

    private void ToggleFullscreenMode()
    {
        if (!_isBorderlessFullscreen)
        {
            _preFullscreenWindowState = WindowState;
            _preFullscreenWindowStyle = WindowStyle;
            _preFullscreenResizeMode = ResizeMode;

            // Transition via Normal before Maximized so Windows removes the taskbar overlap cleanly on 1920x1080.
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            _isBorderlessFullscreen = true;
            FullscreenToggleButton.Content = "❐ Exit Fullscreen (F11)";
        }
        else
        {
            WindowStyle = _preFullscreenWindowStyle;
            ResizeMode = _preFullscreenResizeMode;
            WindowState = _preFullscreenWindowState;
            _isBorderlessFullscreen = false;
            FullscreenToggleButton.Content = "⛶ Fullscreen (F11)";
        }
    }

    private void OnOpenUserGuideClick(object sender, RoutedEventArgs e)
    {
        if (_userGuideWindow is { IsLoaded: true })
        {
            if (_userGuideWindow.WindowState == WindowState.Minimized)
            {
                _userGuideWindow.WindowState = WindowState.Normal;
            }

            _userGuideWindow.Activate();
            return;
        }

        _userGuideWindow = new UserGuideWindow();
        _userGuideWindow.Closed += OnUserGuideWindowClosed;
        _userGuideWindow.Show();
    }

    private void OnUserGuideWindowClosed(object? sender, EventArgs e)
    {
        if (_userGuideWindow is not null)
        {
            _userGuideWindow.Closed -= OnUserGuideWindowClosed;
            _userGuideWindow = null;
        }
    }

    private void OnBearerTokenPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_isSynchronizingPasswordBox)
        {
            return;
        }

        _viewModel.SetBearerTokenInput(BearerTokenBox.Password);
    }

    private void OnBearerTokenCleared(object? sender, EventArgs e)
    {
        _isSynchronizingPasswordBox = true;
        try
        {
            BearerTokenBox.Clear();
        }
        finally
        {
            _isSynchronizingPasswordBox = false;
        }
    }

    // =========================================================================
    // Module 2 Workspace Multi-Select, Delete Key & Clip Preview Window
    // =========================================================================

    private void OnWorkspaceDataGridSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not DataGrid grid)
        {
            return;
        }

        List<WorkspaceAssetItemViewModel> selected = grid.SelectedItems
            .OfType<WorkspaceAssetItemViewModel>()
            .ToList();

        _viewModel.ReelBuilder.SetSelectedWorkspaceAssets(selected);

        // Auto-sync the open Clip Preview window when the user clicks another row in Workspace.
        if (_clipPreviewWindow is { IsLoaded: true })
        {
            _clipPreviewWindow.LoadAsset(_viewModel.ReelBuilder.SelectedWorkspaceAsset);
        }
    }

    private void OnWorkspaceDataGridPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete)
        {
            return;
        }

        // Do not intercept Delete when the user is editing text inside a cell (for example, still image duration).
        if (IsInsideTextBox(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (_viewModel.ReelBuilder.RemoveSelectedAssetCommand.CanExecute(null))
        {
            _viewModel.ReelBuilder.RemoveSelectedAssetCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnWorkspaceDataGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideInteractiveEditor(e.OriginalSource as DependencyObject))
        {
            return;
        }

        DataGridRow? row = FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row?.Item is WorkspaceAssetItemViewModel asset)
        {
            e.Handled = true;
            OpenOrUpdateClipPreviewWindow(asset);
        }
    }

    private void OnPreviewSelectedClipClick(object sender, RoutedEventArgs e)
    {
        WorkspaceAssetItemViewModel? asset = _viewModel.ReelBuilder.SelectedWorkspaceAsset;
        if (asset is null)
        {
            return;
        }

        OpenOrUpdateClipPreviewWindow(asset);
    }

    private void OpenOrUpdateClipPreviewWindow(WorkspaceAssetItemViewModel asset)
    {
        if (_clipPreviewWindow is { IsLoaded: true })
        {
            if (_clipPreviewWindow.WindowState == WindowState.Minimized)
            {
                _clipPreviewWindow.WindowState = WindowState.Normal;
            }

            _clipPreviewWindow.LoadAsset(asset);
            _clipPreviewWindow.Activate();
            return;
        }

        _clipPreviewWindow = new WorkspaceClipPreviewWindow(_viewModel.ReelBuilder.ClipPreviewTranscodeService)
        {
            Owner = this
        };
        _clipPreviewWindow.PlaybackStarted += OnClipPreviewPlaybackStarted;
        _clipPreviewWindow.Closed += OnClipPreviewWindowClosed;
        _clipPreviewWindow.Show();
        _clipPreviewWindow.LoadAsset(asset);
    }

    private void OnClipPreviewPlaybackStarted(object? sender, EventArgs e)
    {
        PauseMusicTrack();
        PauseVideoPreviewIfActive();
        _viewModel.VideoEditor.PauseFromExternalPlayer();
    }

    private void OnVideoEditorPlaybackStarted(object? sender, EventArgs e)
    {
        PauseMusicTrack();
        PauseVideoPreviewIfActive();
        PauseClipPreviewIfActive();
    }

    private void OnClipPreviewWindowClosed(object? sender, EventArgs e)
    {
        if (_clipPreviewWindow is not null)
        {
            _clipPreviewWindow.PlaybackStarted -= OnClipPreviewPlaybackStarted;
            _clipPreviewWindow.Closed -= OnClipPreviewWindowClosed;
            _clipPreviewWindow = null;
        }
    }

    private void OnWorkspaceAssetsRemoved(object? sender, IReadOnlyList<string> removedPaths)
    {
        _clipPreviewWindow?.ClearAssetIfMatching(removedPaths);
    }

    private void PauseClipPreviewIfActive()
    {
        _clipPreviewWindow?.PausePlayback();
    }

    private static bool IsInsideTextBox(DependencyObject? source) =>
        FindVisualParent<TextBoxBase>(source) is not null;

    private static bool IsInsideInteractiveEditor(DependencyObject? source) =>
        FindVisualParent<TextBoxBase>(source) is not null ||
        FindVisualParent<ComboBox>(source) is not null ||
        FindVisualParent<CheckBox>(source) is not null;

    private static T? FindVisualParent<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = current is Visual
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }

    // =========================================================================
    // Module 2 Workspace Drag & Drop (Windows Explorer -> Workspace)
    // =========================================================================

    private void OnWorkspacePreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && _viewModel.ReelBuilder.IsNotBusy)
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private async void OnWorkspaceDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] droppedPaths && droppedPaths.Length > 0)
        {
            e.Handled = true;
            try
            {
                await _viewModel.ReelBuilder.ImportPathsAsync(droppedPaths);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not import dropped items: {ex.Message}", "Drag & Drop Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    // =========================================================================
    // Module 2 Music Track Drag & Drop, Waveform Scrubbing & Standalone Player
    // =========================================================================

    private void OnAudioDropZonePreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && _viewModel.ReelBuilder.IsNotBusy)
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private async void OnAudioDropZoneDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] droppedPaths && droppedPaths.Length > 0)
        {
            e.Handled = true;
            try
            {
                await _viewModel.ReelBuilder.ImportAudioTrackDropAsync(droppedPaths);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not load dropped audio track: {ex.Message}", "Audio Track Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private async void OnAudioStartTextBoxLostFocus(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.ReelBuilder.CommitAudioStartOffsetEditAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not recalculate beat offset: {ex.Message}", "Audio Analysis Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnAudioStartTextBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        try
        {
            await _viewModel.ReelBuilder.CommitAudioStartOffsetEditAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not recalculate beat offset: {ex.Message}", "Audio Analysis Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnAudioTrackMediaCleared(object? sender, EventArgs e)
    {
        _musicTimer.Stop();
        _musicPlayer.Stop();
        _musicPlayer.Close();
        _isMusicLoaded = false;
        _isMusicPlaying = false;
        _viewModel.ReelBuilder.SetAudioPlayingState(false);
        _viewModel.ReelBuilder.SetAudioPlayheadFromPlayer(0.0);
    }

    private void OnAudioTrackMediaReady(object? sender, string audioFilePath)
    {
        if (string.IsNullOrWhiteSpace(audioFilePath))
        {
            return;
        }

        _musicTimer.Stop();
        _musicPlayer.Stop();
        _musicPlayer.Close();
        _musicPlayer.Open(new Uri(audioFilePath, UriKind.Absolute));
        _musicPlayer.Position = TimeSpan.FromSeconds(_viewModel.ReelBuilder.AudioPlayheadSeconds);
        _isMusicLoaded = true;
        _isMusicPlaying = false;
        _viewModel.ReelBuilder.SetAudioPlayingState(false);
    }

    private void OnSeekAudioTrackRequested(object? sender, double targetSeconds)
    {
        if (!_isMusicLoaded)
        {
            return;
        }

        double clamped = Math.Max(0.0, targetSeconds);
        if (_viewModel.ReelBuilder.AudioDurationSeconds > 0.0)
        {
            clamped = Math.Min(clamped, _viewModel.ReelBuilder.AudioDurationSeconds);
        }

        _musicPlayer.Position = TimeSpan.FromSeconds(clamped);
        _viewModel.ReelBuilder.SetAudioPlayheadFromPlayer(clamped);
    }

    private void OnAudioWaveformScrubRequested(object? sender, double targetSeconds)
    {
        double clamped = Math.Max(0.0, targetSeconds);
        if (_viewModel.ReelBuilder.AudioDurationSeconds > 0.0)
        {
            clamped = Math.Min(clamped, _viewModel.ReelBuilder.AudioDurationSeconds);
        }

        if (_isMusicLoaded)
        {
            _musicPlayer.Position = TimeSpan.FromSeconds(clamped);
        }

        _viewModel.ReelBuilder.SetAudioPlayheadFromPlayer(clamped);
    }

    private void OnAudioTrackPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (!_isMusicLoaded)
        {
            return;
        }

        if (_isMusicPlaying)
        {
            PauseMusicTrack();
            return;
        }

        // Prevent overlapping audio with the rendered reel video preview, clip preview, and Module 3 Video Editor.
        PauseVideoPreviewIfActive();
        PauseClipPreviewIfActive();
        _viewModel.VideoEditor.PauseFromExternalPlayer();

        double duration = _viewModel.ReelBuilder.AudioDurationSeconds;
        if (duration > 0.0 && _musicPlayer.Position.TotalSeconds >= duration - 0.1)
        {
            _musicPlayer.Position = TimeSpan.FromSeconds(_viewModel.ReelBuilder.AudioStartSecondsValue);
            _viewModel.ReelBuilder.SetAudioPlayheadFromPlayer(_viewModel.ReelBuilder.AudioStartSecondsValue);
        }

        _musicPlayer.Play();
        _isMusicPlaying = true;
        _viewModel.ReelBuilder.SetAudioPlayingState(true);
        _musicTimer.Start();
    }

    private void OnAudioTrackStopClick(object sender, RoutedEventArgs e)
    {
        if (!_isMusicLoaded)
        {
            return;
        }

        _musicTimer.Stop();
        _musicPlayer.Stop();
        double resetTarget = _viewModel.ReelBuilder.AudioStartSecondsValue;
        _musicPlayer.Position = TimeSpan.FromSeconds(resetTarget);
        _isMusicPlaying = false;
        _viewModel.ReelBuilder.SetAudioPlayingState(false);
        _viewModel.ReelBuilder.SetAudioPlayheadFromPlayer(resetTarget);
    }

    private void OnMusicTimerTick(object? sender, EventArgs e)
    {
        if (!_isMusicLoaded || !_isMusicPlaying)
        {
            return;
        }

        _viewModel.ReelBuilder.SetAudioPlayheadFromPlayer(_musicPlayer.Position.TotalSeconds);
    }

    private void OnMusicMediaEnded(object? sender, EventArgs e)
    {
        _musicTimer.Stop();
        _musicPlayer.Pause();
        _isMusicPlaying = false;
        _viewModel.ReelBuilder.SetAudioPlayingState(false);
        _viewModel.ReelBuilder.SetAudioPlayheadFromPlayer(_viewModel.ReelBuilder.AudioDurationSeconds);
    }

    private void OnMusicMediaFailed(object? sender, ExceptionEventArgs e)
    {
        _musicTimer.Stop();
        _isMusicLoaded = false;
        _isMusicPlaying = false;
        _viewModel.ReelBuilder.ReportAudioPlaybackError(e.ErrorException?.Message);
    }

    private void PauseMusicTrack()
    {
        if (!_isMusicLoaded && !_isMusicPlaying)
        {
            return;
        }

        _musicTimer.Stop();
        _musicPlayer.Pause();
        _isMusicPlaying = false;
        _viewModel.ReelBuilder.SetAudioPlayingState(false);
    }

    private void PauseVideoPreviewIfActive()
    {
        if (PreviewPlayer.Source is null)
        {
            return;
        }

        PreviewPlayer.Pause();
        _previewTimer.Stop();
        UpdatePreviewTimeDisplay();
    }

    // =========================================================================
    // Module 2 In-App MediaElement Preview Controls
    // =========================================================================

    private void OnPreviewMediaCleared(object? sender, EventArgs e)
    {
        _previewTimer.Stop();
        PreviewPlayer.Stop();
        PreviewPlayer.Close();
        PreviewPlayer.Source = null;

        _isUpdatingSeekSlider = true;
        try
        {
            PreviewSeekSlider.Value = 0;
            PreviewSeekSlider.Maximum = 100;
            PreviewTimeLabel.Text = "00:00.0 / 00:00.0";
        }
        finally
        {
            _isUpdatingSeekSlider = false;
        }
    }

    private void OnPreviewMediaReady(object? sender, string videoFilePath)
    {
        if (string.IsNullOrWhiteSpace(videoFilePath))
        {
            return;
        }

        PauseMusicTrack();
        PauseClipPreviewIfActive();
        _viewModel.VideoEditor.PauseFromExternalPlayer();
        PreviewPlayer.Source = new Uri(videoFilePath, UriKind.Absolute);
        PreviewPlayer.Position = TimeSpan.Zero;
        PreviewPlayer.Play();
        _previewTimer.Start();
    }

    private void OnSeekPreviewRequested(object? sender, double targetSeconds)
    {
        if (PreviewPlayer.Source is null)
        {
            return;
        }

        double clamped = Math.Max(0.0, targetSeconds);
        if (PreviewPlayer.NaturalDuration.HasTimeSpan)
        {
            clamped = Math.Min(clamped, PreviewPlayer.NaturalDuration.TimeSpan.TotalSeconds);
        }

        PreviewPlayer.Position = TimeSpan.FromSeconds(clamped);
        UpdatePreviewTimeDisplay();
    }

    private void OnPreviewMediaOpened(object sender, RoutedEventArgs e)
    {
        if (PreviewPlayer.NaturalDuration.HasTimeSpan)
        {
            _isUpdatingSeekSlider = true;
            try
            {
                PreviewSeekSlider.Maximum = Math.Max(0.1, PreviewPlayer.NaturalDuration.TimeSpan.TotalSeconds);
                PreviewSeekSlider.Value = PreviewPlayer.Position.TotalSeconds;
            }
            finally
            {
                _isUpdatingSeekSlider = false;
            }
        }

        UpdatePreviewTimeDisplay();
    }

    private void OnPreviewMediaEnded(object sender, RoutedEventArgs e)
    {
        _previewTimer.Stop();
        PreviewPlayer.Pause();
        UpdatePreviewTimeDisplay();
    }

    private void OnPreviewPlayClick(object sender, RoutedEventArgs e)
    {
        if (PreviewPlayer.Source is null)
        {
            return;
        }

        PauseMusicTrack();
        PauseClipPreviewIfActive();
        _viewModel.VideoEditor.PauseFromExternalPlayer();
        PreviewPlayer.Play();
        _previewTimer.Start();
    }

    private void OnPreviewPauseClick(object sender, RoutedEventArgs e)
    {
        if (PreviewPlayer.Source is null)
        {
            return;
        }

        PreviewPlayer.Pause();
        _previewTimer.Stop();
        UpdatePreviewTimeDisplay();
    }

    private void OnPreviewStopClick(object sender, RoutedEventArgs e)
    {
        if (PreviewPlayer.Source is null)
        {
            return;
        }

        PreviewPlayer.Stop();
        PreviewPlayer.Position = TimeSpan.Zero;
        _previewTimer.Stop();
        UpdatePreviewTimeDisplay();
    }

    private void OnPreviewSliderDragStarted(object sender, DragStartedEventArgs e) =>
        _isUserDraggingSeekSlider = true;

    private void OnPreviewSliderDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _isUserDraggingSeekSlider = false;
        if (PreviewPlayer.Source is not null)
        {
            PreviewPlayer.Position = TimeSpan.FromSeconds(Math.Max(0.0, PreviewSeekSlider.Value));
            UpdatePreviewTimeDisplay();
        }
    }

    private void OnPreviewSliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingSeekSlider || _isUserDraggingSeekSlider || PreviewPlayer.Source is null)
        {
            return;
        }

        // Allow direct click-to-seek on the slider track without dragging.
        if (Math.Abs(PreviewPlayer.Position.TotalSeconds - e.NewValue) > 0.35)
        {
            PreviewPlayer.Position = TimeSpan.FromSeconds(Math.Max(0.0, e.NewValue));
            UpdatePreviewTimeDisplay();
        }
    }

    private void OnPreviewTimerTick(object? sender, EventArgs e)
    {
        if (_isUserDraggingSeekSlider || PreviewPlayer.Source is null)
        {
            return;
        }

        UpdatePreviewTimeDisplay();
    }

    private void UpdatePreviewTimeDisplay()
    {
        double current = PreviewPlayer.Position.TotalSeconds;
        double total = PreviewPlayer.NaturalDuration.HasTimeSpan
            ? PreviewPlayer.NaturalDuration.TimeSpan.TotalSeconds
            : PreviewSeekSlider.Maximum;

        _isUpdatingSeekSlider = true;
        try
        {
            PreviewSeekSlider.Value = Math.Clamp(current, 0.0, Math.Max(0.1, total));
        }
        finally
        {
            _isUpdatingSeekSlider = false;
        }

        PreviewTimeLabel.Text =
            $"{TimelineSlotItemViewModel.FormatShortTime(current)} / {TimelineSlotItemViewModel.FormatShortTime(total)}";
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _previewTimer.Stop();
        _previewTimer.Tick -= OnPreviewTimerTick;

        _musicTimer.Stop();
        _musicTimer.Tick -= OnMusicTimerTick;
        _musicPlayer.MediaEnded -= OnMusicMediaEnded;
        _musicPlayer.MediaFailed -= OnMusicMediaFailed;
        _musicPlayer.Stop();
        _musicPlayer.Close();

        _viewModel.BearerTokenCleared -= OnBearerTokenCleared;
        _viewModel.ReelBuilder.PreviewMediaCleared -= OnPreviewMediaCleared;
        _viewModel.ReelBuilder.PreviewMediaReady -= OnPreviewMediaReady;
        _viewModel.ReelBuilder.SeekPreviewRequested -= OnSeekPreviewRequested;
        _viewModel.ReelBuilder.AudioTrackMediaCleared -= OnAudioTrackMediaCleared;
        _viewModel.ReelBuilder.AudioTrackMediaReady -= OnAudioTrackMediaReady;
        _viewModel.ReelBuilder.SeekAudioTrackRequested -= OnSeekAudioTrackRequested;
        _viewModel.ReelBuilder.WorkspaceAssetsRemoved -= OnWorkspaceAssetsRemoved;
        _viewModel.VideoEditor.PlaybackStarted -= OnVideoEditorPlaybackStarted;
        _viewModel.VideoEditor.PauseFromExternalPlayer();

        PreviewPlayer.Stop();
        PreviewPlayer.Close();
        PreviewPlayer.Source = null;

        if (_clipPreviewWindow is { IsLoaded: true })
        {
            _clipPreviewWindow.PlaybackStarted -= OnClipPreviewPlaybackStarted;
            _clipPreviewWindow.Closed -= OnClipPreviewWindowClosed;
            _clipPreviewWindow.Close();
            _clipPreviewWindow = null;
        }

        if (_userGuideWindow is { IsLoaded: true })
        {
            _userGuideWindow.Closed -= OnUserGuideWindowClosed;
            _userGuideWindow.Close();
            _userGuideWindow = null;
        }

        _viewModel.Dispose();
    }
}
