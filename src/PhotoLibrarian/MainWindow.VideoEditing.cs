// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using PhotoLibrarian.Core.Diagnostics;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Services;
using PhotoLibrarian.ViewModels;

namespace PhotoLibrarian;

public sealed partial class MainWindow
{
    private VideoEditSession? VideoEdit => ViewModel.ImageViewer.VideoEdit;
    private VideoEditingService? _videoEditing;
    private CancellationTokenSource? _videoEditCancellation;
    private TimeSpan _videoEditSourcePosition;
    private bool _videoEditSourceWasPlaying;
    private bool _videoEditExitInProgress;
    private string? _videoToolbarSourcePath;
    private CancellationTokenSource? _videoPreviewDelay;
    private Task _videoPreviewUpdateTask = Task.CompletedTask;
    private int _videoToolbarVersion;
    private bool _videoSoundtrackPickerOpen;

    private void BeginVideoEditing()
    {
        if (VideoEdit is not null || !TopRibbon.HasVideoEditChanges ||
            App.ViewModel?.ImageViewer.CurrentEntry is not { MediaType: MediaType.Video } entry)
            return;
        ViewModel.ImageViewer.VideoEdit = new VideoEditSession(entry.FilePath, ConfirmVideoExitAsync,
            () => ExitVideoEditAsync(restoreSource: false), ExportVideoEditAsync);
        _videoEditSourcePosition = ViewerOverlay.VideoPosition;
        _videoEditSourceWasPlaying = ViewerOverlay.IsVideoPlaying;
        ViewerOverlay.SetVideoEditingMode(true);
    }

    private async Task<PendingEditDecision> ConfirmVideoExitAsync(bool canExport)
    {
        if (_isClosing || _videoEditExitInProgress || _videoSoundtrackPickerOpen)
            return PendingEditDecision.Cancel;

        try
        {
            if (VisualTreeHelper.GetOpenPopupsForXamlRoot(AppRoot.XamlRoot).Any(popup => popup.Child is ContentDialog))
                return PendingEditDecision.Cancel;
            ViewerOverlay.StopFocusGuard();
            var dialog = new ContentDialog
            {
                XamlRoot = AppRoot.XamlRoot,
                RequestedTheme = AppRoot.ActualTheme,
                Title = VideoEditStrings.Get("VideoEditPendingTitle"),
                Content = VideoEditStrings.Get(canExport ? "VideoEditPendingReady" : "VideoEditPendingNotReady"),
                PrimaryButtonText = VideoEditStrings.Get("VideoEditExport/Label"),
                IsPrimaryButtonEnabled = canExport,
                SecondaryButtonText = ResourceStrings.Get("EditorDiscardChanges"),
                CloseButtonText = VideoEditStrings.Get("VideoEditKeepEditing"),
                DefaultButton = ContentDialogButton.Close
            };
            AutomationProperties.SetAutomationId(dialog, "VideoEditPendingChanges");
            return (await dialog.ShowAsync()) switch
            {
                ContentDialogResult.Primary => PendingEditDecision.Save,
                ContentDialogResult.Secondary => PendingEditDecision.Discard,
                _ => PendingEditDecision.Cancel
            };
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"Could not confirm pending video edits: {ex}");
            ViewModel.ReportStatusOutcome(VideoEditStrings.Format("VideoEditConfirmFailed", ex.Message));
            return PendingEditDecision.Cancel;
        }
    }

    private async void OnVideoEditOptionsChanged(object? sender, EventArgs args)
    {
        if (VideoEdit?.IsExporting == true || _videoEditExitInProgress) return;
        BeginVideoEditing();
        if (VideoEdit is not { } edit)
        {
            TopRibbon.SetVideoEditState(false, false, false, 0, VideoEditStrings.Get("VideoEditPreparePrompt"));
            return;
        }
        int version = edit.ChangeOptions(TopRibbon.HasVideoEditChanges);
        _videoPreviewDelay?.Cancel();
        if (_videoEditCancellation is not null || TopRibbon.HasVideoEditPreview)
        {
            _videoEditCancellation?.Cancel();
            _videoEditCancellation = null;
            TopRibbon.SetVideoEditState(false, false, false, 0, VideoEditStrings.Get("VideoEditUpdating"));
        }
        var delay = new CancellationTokenSource();
        _videoPreviewDelay = delay;
        Task previous = _videoPreviewUpdateTask;
        var update = UpdateVideoPreviewAsync(previous, edit, version, delay.Token);
        _videoPreviewUpdateTask = update;
        try { await update; }
        finally
        {
            if (ReferenceEquals(_videoPreviewDelay, delay)) _videoPreviewDelay = null;
            if (ReferenceEquals(_videoPreviewUpdateTask, update)) _videoPreviewUpdateTask = Task.CompletedTask;
            delay.Dispose();
        }
    }

    private async Task UpdateVideoPreviewAsync(
        Task previous, VideoEditSession edit, int version, CancellationToken token)
    {
        try
        {
            // A canceled debounce must still drain the older encoder before the next update starts.
            await previous;
            await Task.Delay(350, token);
            token.ThrowIfCancellationRequested();
            if (version != edit.Revision || _videoEditExitInProgress || VideoEdit != edit)
                return;
            if (!edit.HasChanges)
            {
                string? error = await ReleaseVideoEditPreviewAsync(restoreSource: true);
                if (token.IsCancellationRequested) return;
                ExitVideoEditMode();
                if (error is not null) ViewModel.ReportStatusOutcome(error);
                return;
            }
            if (!TopRibbon.TryGetVideoEditOptions(out var options))
            {
                string? error = await ReleaseVideoEditPreviewAsync(restoreSource: true);
                if (token.IsCancellationRequested) return;
                TopRibbon.SetVideoEditState(false, false, false, 0,
                    VideoEditStrings.Get("VideoEditInvalidTrim"), error);
                return;
            }
            using var cancellation = new CancellationTokenSource();
            _videoEditCancellation = cancellation;
            try { await PrepareVideoEditPreviewAsync(edit, version, options, cancellation.Token); }
            finally { _videoEditCancellation = null; }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Superseded gestures never publish an obsolete preview.
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"Could not update video preview: {ex}");
            if (VideoEdit == edit && version == edit.Revision)
                TopRibbon.SetVideoEditState(false, false, false, 0,
                    VideoEditStrings.Get("VideoEditPreparePrompt"), ex.Message);
        }
    }

    private void OnVideoEditPrepareClicked(object? sender, EventArgs args) =>
        OnVideoEditOptionsChanged(sender, args);

    private async void OnVideoSoundtrackPickerClicked(object? sender, EventArgs args)
    {
        if (_videoSoundtrackPickerOpen || VideoEdit is { IsExporting: true } or { IsResolving: true } ||
            _videoEditExitInProgress ||
            _videoToolbarSourcePath is not { } sourcePath || !IsCurrentVideoEditSource(sourcePath))
            return;

        int version = _videoToolbarVersion;
        var edit = VideoEdit;
        int? revision = edit?.Revision;
        bool IsCurrent() => version == _videoToolbarVersion && VideoEdit == edit &&
            revision == edit?.Revision && IsCurrentVideoEditSource(sourcePath);
        _videoSoundtrackPickerOpen = true;
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.MusicLibrary
            };
            foreach (string extension in VideoEditingService.SoundtrackExtensions)
                picker.FileTypeFilter.Add(extension);
            var selected = await picker.PickSingleFileAsync();
            if (selected is not null && IsCurrent())
                TopRibbon.SetVideoSoundtrackPath(selected.Path);
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"Could not pick a video soundtrack: {ex}");
            if (IsCurrent())
                ViewModel.StatusText = VideoEditStrings.Format("VideoEditSoundtrackPickerFailed", ex.Message);
        }
        finally
        {
            _videoSoundtrackPickerOpen = false;
        }
    }

    private async void OnVideoEditExportClicked(object? sender, EventArgs args)
    {
        if (!_videoEditExitInProgress && VideoEdit is { } edit)
            await edit.TryExportAsync();
    }

    private void OnVideoEditEscape(object? sender, EventArgs args)
    {
        if (VideoEdit?.IsExporting == true)
            OnVideoEditCancelClicked(sender, args);
        else
            ViewModel.ImageViewer.CloseCommand.Execute(null);
    }

    private async void OnVideoEditCancelClicked(object? sender, EventArgs args)
    {
        if (_videoEditExitInProgress) return;
        if (_videoEditCancellation is { } cancellation)
        {
            TopRibbon.SetVideoEditState(true, preparing: false, hasPreview: TopRibbon.HasVideoEditPreview,
                progress: 0, VideoEditStrings.Get("VideoEditCanceling"));
            cancellation.Cancel();
            return;
        }

        if (VideoEdit is { IsResolving: true } or { IsExporting: true }) return;
        if (VideoEdit is not null)
            await ExitVideoEditAsync(restoreSource: true);
        else if (ViewModel.ImageViewer.IsVideo)
            TopRibbon.EnterVideoEditMode();
    }

    private async Task PrepareVideoEditPreviewAsync(
        VideoEditSession edit, int version, VideoEditOptions options, CancellationToken token)
    {
        string sourcePath = edit.SourcePath;
        TopRibbon.SetVideoEditState(true, preparing: true, hasPreview: false, progress: 0,
            VideoEditStrings.Get("VideoEditPreparing"));

        try
        {
            bool hadPreview = _videoEditing?.PreviewPath is not null;
            string? cleanupError = await ReleaseVideoEditPreviewAsync(hadPreview);
            if (cleanupError is not null)
                throw new InvalidOperationException(cleanupError);

            var editing = await VideoEditingService.CreateAsync(
                sourcePath, options, token);
            _videoEditing = editing;
            EnsureVideoEditSourceIsCurrent(sourcePath, token);

            var progress = new Progress<double>(value =>
            {
                if (!token.IsCancellationRequested && _videoEditing == editing && !edit.HasPreview &&
                    version == edit.Revision && IsCurrentVideoEditSource(sourcePath))
                    TopRibbon.SetVideoEditProgress(value);
            });
            var result = await editing.PreparePreviewAsync(progress, token);
            EnsureVideoEditSourceIsCurrent(sourcePath, token);
            string? failureMessageKey = result switch
            {
                VideoPreviewPreparationResult.SoundtrackUnavailable => "VideoEditSoundtrackUnavailable",
                VideoPreviewPreparationResult.UnsupportedSoundtrack => "VideoEditUnsupportedSoundtrack",
                VideoPreviewPreparationResult.UnsupportedSaturationColor => "VideoEditUnsupportedSaturationColor",
                VideoPreviewPreparationResult.SaturationColorNotPreserved => "VideoEditSaturationColorNotPreserved",
                VideoPreviewPreparationResult.UnsupportedSepiaColor => "VideoEditUnsupportedSepiaColor",
                VideoPreviewPreparationResult.SepiaColorNotPreserved => "VideoEditSepiaColorNotPreserved",
                VideoPreviewPreparationResult.UnsupportedFastPlayback => "VideoEditUnsupportedFastPlayback",
                _ => null
            };
            if (failureMessageKey is not null)
            {
                string? error = await ReleaseVideoEditPreviewAsync(restoreSource: false);
                TopRibbon.SetVideoEditState(false, preparing: false, hasPreview: false, progress: 0,
                    VideoEditStrings.Get(failureMessageKey), error);
                return;
            }

            if (editing.PreviewPath is not { } previewPath ||
                !await ViewerOverlay.ShowVideoEditPreviewAsync(sourcePath, previewPath))
                throw new InvalidOperationException(VideoEditStrings.Get("VideoEditPreviewOpenFailed"));
            EnsureVideoEditSourceIsCurrent(sourcePath, token);
            if (!edit.AcceptPreview(version)) return;

            TopRibbon.SetVideoEditState(false, preparing: false, hasPreview: true, progress: 100,
                VideoEditStrings.Get("VideoEditPreviewReady"));
        }
        catch (OperationCanceledException)
        {
            string? cleanupError = await ReleaseVideoEditPreviewAsync(
                restoreSource: !_videoEditExitInProgress && IsCurrentVideoEditSource(sourcePath));
            if (_videoEditExitInProgress || version != edit.Revision) return;
            TopRibbon.SetVideoEditState(false, preparing: false, hasPreview: false, progress: 0,
                VideoEditStrings.Get("VideoEditPreparationCanceled"), cleanupError);
        }
        catch (Exception ex)
        {
            string? cleanupError = await ReleaseVideoEditPreviewAsync(
                restoreSource: !_videoEditExitInProgress && IsCurrentVideoEditSource(sourcePath));
            if (_videoEditExitInProgress || version != edit.Revision) return;
            string error = VideoEditStrings.Format("VideoEditPreviewFailed", ex.Message);
            if (cleanupError is not null) error += Environment.NewLine + cleanupError;
            TopRibbon.SetVideoEditState(false, preparing: false, hasPreview: false, progress: 0,
                VideoEditStrings.Get("VideoEditPreparePrompt"), error);
        }
    }

    private async Task<bool> ExportVideoEditAsync()
    {
        var editing = _videoEditing;
        if (VideoEdit is not { HasPreview: true } edit || !IsCurrentVideoEditSource(edit.SourcePath) ||
            !TopRibbon.HasVideoEditPreview || editing?.PreviewPath is not { } previewPath ||
            _videoEditCancellation is not null || _videoEditExitInProgress)
        {
            ViewModel.ReportStatusOutcome(VideoEditStrings.Get("VideoEditPreviewRequired"));
            return false;
        }

        string sourcePath = edit.SourcePath;
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        _videoEditCancellation = cancellation;
        string destinationPath;
        try
        {
            destinationPath = VideoEditingService.GetAvailableOutputPath(sourcePath);
            TopRibbon.SetVideoEditState(true, preparing: false, hasPreview: true, progress: 0,
                VideoEditStrings.Get("VideoEditExporting"));
            ViewerOverlay.StopVideoEditPreview(previewPath);
            await editing.ExportAsync(destinationPath, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await RestoreAfterExportAsync(VideoEditStrings.Get("VideoEditCanceled"));
            return false;
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"Could not export edited video: {ex}");
            await RestoreAfterExportAsync(VideoEditStrings.Format("VideoEditExportFailed", ex.Message));
            return false;
        }
        finally { _videoEditCancellation = null; }

        // Publication succeeded. A library error must not invite a second export of the same edits.
        edit.MarkPublished(destinationPath);
        string? cleanupError = await ReleaseVideoEditPreviewAsync(restoreSource: false);
        try
        {
            await ViewModel.OpenEditedVideoAsync(destinationPath);
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"Could not reveal edited video: {ex}");
            await ViewerOverlay.RestoreVideoPlaybackAsync(
                sourcePath, _videoEditSourcePosition, _videoEditSourceWasPlaying);
            ExitVideoEditMode();
            ViewModel.ReportStatusOutcome(VideoEditStrings.Format("VideoEditRevealFailed", destinationPath, ex.Message));
            return false;
        }
        ExitVideoEditMode();
        ViewModel.ReportStatusOutcome(cleanupError ?? VideoEditStrings.Format("VideoEditOpened", destinationPath));
        return true;

        async Task RestoreAfterExportAsync(string message)
        {
            bool restored = await ViewerOverlay.ShowVideoEditPreviewAsync(sourcePath, previewPath);
            if (!restored) edit.ChangeOptions(hasChanges: true);
            TopRibbon.SetVideoEditState(false, preparing: false, hasPreview: restored, progress: 100,
                VideoEditStrings.Get(restored ? "VideoEditRetryExport" : "VideoEditRetryPreview"), message);
        }
    }

    private async Task<string?> ReleaseVideoEditPreviewAsync(bool restoreSource)
    {
        string? cleanupError = null;
        if (_videoEditing is { } editing)
        {
            if (editing.PreviewPath is { } previewPath)
                ViewerOverlay.StopVideoEditPreview(previewPath);
            try
            {
                editing.Dispose();
                _videoEditing = null;
            }
            catch (Exception ex)
            {
                DebugLog.WriteLine($"Could not remove video edit preview: {ex}");
                cleanupError = VideoEditStrings.Format(
                    "VideoEditCleanupFailed", editing.PreviewPath ?? "", ex.Message);
            }
        }

        if (restoreSource && VideoEdit?.SourcePath is { } sourcePath &&
            IsCurrentVideoEditSource(sourcePath))
        {
            await ViewerOverlay.RestoreVideoPlaybackAsync(
                sourcePath, _videoEditSourcePosition, _videoEditSourceWasPlaying);
        }
        return cleanupError;
    }

    private bool IsCurrentVideoEditSource(string sourcePath) =>
        !_isClosing && App.ViewModel?.ImageViewer is { IsOpen: true } viewer &&
        viewer.CurrentEntry is { MediaType: MediaType.Video } entry &&
        string.Equals(entry.FilePath, sourcePath, StringComparison.OrdinalIgnoreCase);

    private void EnsureVideoEditSourceIsCurrent(string sourcePath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsCurrentVideoEditSource(sourcePath))
            throw new OperationCanceledException(token);
    }

    private async Task ExitVideoEditAsync(bool restoreSource)
    {
        if (_videoEditExitInProgress || (VideoEdit is null && _videoEditing is null)) return;
        _videoEditExitInProgress = true;
        try
        {
            if (!_isClosing)
                TopRibbon.SetVideoEditState(true, false, false, 0, VideoEditStrings.Get("VideoEditCanceling"));
            _videoPreviewDelay?.Cancel();
            _videoEditCancellation?.Cancel();
            await _videoPreviewUpdateTask;
            string? cleanupError = await ReleaseVideoEditPreviewAsync(restoreSource);
            ExitVideoEditMode();
            if (cleanupError is not null && App.ViewModel is { } viewModel)
                viewModel.StatusText = cleanupError;
        }
        finally
        {
            _videoEditExitInProgress = false;
        }
    }

    private void ExitVideoEditMode()
    {
        ViewModel.ImageViewer.VideoEdit = null;
        ViewerOverlay.SetVideoEditingMode(false);
        TopRibbon.ExitVideoEditMode();
    }

    private async Task UpdateVideoToolbarAsync()
    {
        string? sourcePath = !_isClosing && ViewModel.ImageViewer.IsOpen &&
            ViewModel.ImageViewer.CurrentEntry is { MediaType: MediaType.Video } entry
            ? entry.FilePath : null;
        if (VideoEdit is not null ||
            string.Equals(_videoToolbarSourcePath, sourcePath, StringComparison.OrdinalIgnoreCase))
            return;

        int version = ++_videoToolbarVersion;
        _videoToolbarSourcePath = sourcePath;
        TopRibbon.SetVideoTrimInfo(null);
        await ExitVideoEditAsync(restoreSource: false);
        if (sourcePath is not null && IsCurrentVideoEditSource(sourcePath))
        {
            TopRibbon.EnterVideoEditMode();
            try
            {
                var info = await new VideoTrimmingService().GetVideoInfoAsync(sourcePath);
                if (version == _videoToolbarVersion && IsCurrentVideoEditSource(sourcePath))
                    TopRibbon.SetVideoTrimInfo(info);
            }
            catch (Exception ex)
            {
                DebugLog.WriteLine($"Could not read video trim range: {ex}");
                if (version == _videoToolbarVersion && IsCurrentVideoEditSource(sourcePath))
                    ViewModel.StatusText = VideoEditStrings.Format("VideoEditInfoFailed", ex.Message);
            }
        }
    }
}
