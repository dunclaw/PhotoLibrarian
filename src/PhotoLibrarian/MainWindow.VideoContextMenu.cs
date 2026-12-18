// Copyright (c) Duncan Lawler. All Rights Reserved.

using PhotoLibrarian.Services;

namespace PhotoLibrarian;

public sealed partial class MainWindow
{
    private bool IsVideoMenuTargetCurrent(PhotoContextMenuTarget target, bool isViewer)
    {
        if (_isClosing || _videoEditExitInProgress || _videoSoundtrackPickerOpen || !TopRibbon.IsEnabled)
            return false;
        if (isViewer)
            return ActiveSurface == OverlaySurface.Viewer && target.IsCurrent(ViewModel.ImageViewer.CurrentEntry) &&
                string.Equals(_videoToolbarSourcePath, target.Entry.FilePath, StringComparison.OrdinalIgnoreCase);

        return ActiveSurface == OverlaySurface.Library && !ViewModel.ImageViewer.IsOpen &&
            target.IsCurrent(ViewModel.ImageGrid.SelectedImage?.Entry);
    }

    private IEnumerable<VideoContextCommand> GetVideoContextCommands(PhotoContextMenuTarget target, bool isViewer) =>
        IsVideoMenuTargetCurrent(target, isViewer) ? TopRibbon.GetVideoContextCommands(isViewer) : [];

    private async Task InvokeVideoContextCommandAsync(
        PhotoContextMenuTarget target, bool isViewer, VideoContextCommand command)
    {
        int version = _videoOptionsVersion;
        if (!isViewer)
        {
            if (!IsVideoMenuTargetCurrent(target, false))
            {
                ViewModel.StatusText = PhotoContextMenuStrings.Get("PhotoContextStale");
                return;
            }
            ViewModel.ImageGrid.OpenViewerCommand.Execute(null);
            if (!target.IsCurrent(ViewModel.ImageViewer.CurrentEntry))
            {
                ViewModel.StatusText = PhotoContextMenuStrings.Get("PhotoContextStale");
                return;
            }

            // Initialize the same toolbar before the queued viewer notifications.
            // Its source-path guard coalesces those notifications with this load.
            UpdateViewerVisibility();
            TopRibbon.SetVideoMode(ViewModel.ImageViewer.IsVideo);
            var loading = UpdateVideoToolbarAsync();
            version = _videoOptionsVersion;
            await loading;
        }

        // Let the context flyout release keyboard focus before opening a toolbar flyout.
        await Task.Yield();
        if (version != _videoOptionsVersion || !IsVideoMenuTargetCurrent(target, true)) return;
        ViewerOverlay.StopFocusGuard();
        bool applied = command.TryExecute(target, ViewModel.ImageViewer.CurrentEntry, TopRibbon.GetVideoContextCommands(true));
        // A failed grid trim already has the toolbar's specific track-read error.
        if (!applied && (isViewer || command.Id != "VideoTrim"))
            ViewModel.StatusText = PhotoContextMenuStrings.Get("VideoContextUnavailable");
    }
}
