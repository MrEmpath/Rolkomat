using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Rollkomat.App.Controls;
using Rollkomat.App.ViewModels;

namespace Rollkomat.App.Views;

/// <summary>
/// Code-behind for Module 3: Video Editor. Bridges timeline canvas events, Drag &amp; Drop from Windows Explorer
/// and the Media Bin, live Inspector slider gestures (single coalesced Undo step), and NLE keyboard shortcuts
/// (<c>Space</c>, <c>J/K/L</c>, <c>Home</c>, <c>End</c>, <c>Left/Right</c>, <c>S</c>, <c>Delete</c>, <c>Ctrl+Z/Y</c>)
/// cleanly to <see cref="VideoEditorViewModel"/>.
/// </summary>
public partial class VideoEditorView : UserControl
{
    private Point _mediaBinDragStartPoint;
    private bool _isPreparingMediaBinDrag;

    public VideoEditorView()
    {
        InitializeComponent();
    }

    private VideoEditorViewModel? ViewModel => DataContext as VideoEditorViewModel;

    private void OnTimelinePlayheadScrubbed(object? sender, double seconds) =>
        ViewModel?.HandlePlayheadScrub(seconds);

    private void OnTimelineClipSelected(object? sender, string? clipId) =>
        ViewModel?.HandleClipSelected(clipId);

    private void OnTimelineClipMoved(object? sender, TimelineClipMovedEventArgs e) =>
        ViewModel?.HandleClipMoved(e);

    private void OnTimelineClipTrimmed(object? sender, TimelineClipTrimmedEventArgs e) =>
        ViewModel?.HandleClipTrimmed(e);

    private void OnTimelineClipFadeChanged(object? sender, TimelineClipFadeChangedEventArgs e) =>
        ViewModel?.HandleClipFadeChanged(e);

    private void OnTimelineZoomChanged(object? sender, double nextZoom)
    {
        if (ViewModel is not null)
        {
            ViewModel.ZoomPixelsPerSecond = nextZoom;
        }
    }

    private void OnTimelineHorizontalOffsetChanged(object? sender, double nextOffset)
    {
        if (ViewModel is not null)
        {
            ViewModel.HorizontalOffsetSeconds = nextOffset;
        }
    }

    private void OnTimelineTrackMuteToggled(object? sender, string trackId) =>
        ViewModel?.HandleTrackMuteToggle(trackId);

    private void OnTimelineTrackSoloToggled(object? sender, string trackId) =>
        ViewModel?.HandleTrackSoloToggle(trackId);

    private void OnTimelineTrackLockToggled(object? sender, string trackId) =>
        ViewModel?.HandleTrackLockToggle(trackId);

    private void OnTimelineTrackRemoveRequested(object? sender, string trackId) =>
        ViewModel?.HandleTrackRemove(trackId);

    private void OnInspectorSliderDragStarted(object sender, DragStartedEventArgs e) =>
        ViewModel?.BeginInspectorLiveGesture();

    private void OnInspectorSliderDragCompleted(object sender, DragCompletedEventArgs e) =>
        ViewModel?.CommitInspectorLiveGesture("Applied live Inspector adjustment.");

    private void OnInspectorPanelMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && FindParent<Slider>(dep) is not null)
        {
            ViewModel?.BeginInspectorLiveGesture();
        }
    }

    private void OnInspectorPanelMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && FindParent<Slider>(dep) is not null)
        {
            ViewModel?.CommitInspectorLiveGesture("Applied live Inspector adjustment.");
        }
    }

    private void OnInspectorControlLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        ViewModel?.CommitInspectorLiveGesture("Applied live Inspector change.");
    }

    private void OnNumericInspectorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ViewModel?.ApplyInspectorChangesCommand.CanExecute(null) == true)
        {
            ViewModel.ApplyInspectorChangesCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnNumericInspectorLostFocus(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.ApplyInspectorChangesCommand.CanExecute(null) == true)
        {
            ViewModel.ApplyInspectorChangesCommand.Execute(null);
        }
    }

    private async void OnTimelineExternalFilesDropped(object? sender, TimelineExternalDropEventArgs e)
    {
        if (ViewModel is null || e.FilePaths.Count == 0)
        {
            return;
        }

        try
        {
            await ViewModel.ImportFilesAsync(
                e.FilePaths,
                addToTimeline: true,
                preferredTrackId: e.TargetTrackId,
                preferredStartSeconds: e.TargetStartSeconds);
        }
        catch (Exception)
        {
            // Errors are surfaced through ViewModel.StatusText cleanly.
        }
    }

    private void OnMediaBinDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnMediaBinDrop(object sender, DragEventArgs e)
    {
        if (ViewModel is null ||
            !e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] files ||
            files.Length == 0)
        {
            return;
        }

        e.Handled = true;
        try
        {
            await ViewModel.ImportFilesAsync(files, addToTimeline: false);
        }
        catch (Exception)
        {
            // Errors are surfaced via ViewModel status.
        }
    }

    private void OnMediaBinMouseDown(object sender, MouseButtonEventArgs e)
    {
        _mediaBinDragStartPoint = e.GetPosition(MediaBinListBox);
        _isPreparingMediaBinDrag = true;
    }

    private void OnMediaBinMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPreparingMediaBinDrag || e.LeftButton != MouseButtonState.Pressed)
        {
            _isPreparingMediaBinDrag = false;
            return;
        }

        Point current = e.GetPosition(MediaBinListBox);
        if (Math.Abs(current.X - _mediaBinDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _mediaBinDragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _isPreparingMediaBinDrag = false;
        if (ViewModel?.SelectedMediaBinItem is { IsFileAvailable: true } selected)
        {
            var data = new DataObject();
            data.SetData("RollkomatMediaBinFilePath", selected.FilePath);
            DragDrop.DoDragDrop(MediaBinListBox, data, DragDropEffects.Copy);
        }
    }

    private void OnMediaBinDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel?.AddSelectedBinItemToTimelineCommand.CanExecute(null) == true)
        {
            ViewModel.AddSelectedBinItemToTimelineCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnEditorPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ViewModel is null)
        {
            return;
        }

        // Never hijack typing keys while the user is editing Inspector or Project Name text fields.
        if (Keyboard.FocusedElement is TextBoxBase or PasswordBox)
        {
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            if (e.Key == Key.Z && ViewModel.UndoCommand.CanExecute(null))
            {
                ViewModel.UndoCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Key.Y && ViewModel.RedoCommand.CanExecute(null))
            {
                ViewModel.RedoCommand.Execute(null);
                e.Handled = true;
            }

            return;
        }

        // Prevent Space from accidentally toggling playback while a ComboBox dropdown is open.
        if (e.Key == Key.Space && Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true })
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Space when ViewModel.TogglePlayPauseCommand.CanExecute(null):
                ViewModel.TogglePlayPauseCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.J when ViewModel.ShuttleReverseCommand.CanExecute(null):
                ViewModel.ShuttleReverseCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.K:
                ViewModel.ShuttlePauseCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.L when ViewModel.ShuttleForwardCommand.CanExecute(null):
                ViewModel.ShuttleForwardCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Home:
                ViewModel.JumpToStartCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.End:
                ViewModel.JumpToEndCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.S when ViewModel.SplitAtPlayheadCommand.CanExecute(null):
                ViewModel.SplitAtPlayheadCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Delete when ViewModel.DeleteSelectedClipCommand.CanExecute(null):
                ViewModel.DeleteSelectedClipCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Left:
                ViewModel.StepBackFrameCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Right:
                ViewModel.StepForwardFrameCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private static T? FindParent<T>(DependencyObject? child) where T : DependencyObject
    {
        DependencyObject? current = child;
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }

        return null;
    }
}
