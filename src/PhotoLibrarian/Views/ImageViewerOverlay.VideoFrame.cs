// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Diagnostics;
using PhotoLibrarian.Services;
using Windows.Media.Playback;

namespace PhotoLibrarian.Views;

public sealed partial class ImageViewerOverlay
{
    private FrameSave? _frameSave;

    private readonly record struct PausedFrame(PlaybackDiagnostics Playback, TimeSpan Position, long Revision);
    private sealed record FrameSave(PausedFrame Frame, CancellationTokenSource Cancellation);

    private void OnVideoPositionChanged(MediaPlaybackSession sender, object args) =>
        ObserveFramePlayback(sender, VideoFramePlaybackEvent.PositionChanged);

    private void OnVideoSeekCompleted(MediaPlaybackSession sender, object args) =>
        ObserveFramePlayback(sender, VideoFramePlaybackEvent.SeekCompleted);

    private void OnVideoSystemSeek(MediaPlaybackCommandManager sender, MediaPlaybackCommandManagerPositionReceivedEventArgs args) =>
        ObserveFramePlayback(sender.MediaPlayer.PlaybackSession, VideoFramePlaybackEvent.SeekStarted);

    private void OnVideoEnded(MediaPlayer sender, object args) =>
        ObserveFramePlayback(sender.PlaybackSession, VideoFramePlaybackEvent.Ended);

    private void ObserveFramePlayback(MediaPlaybackSession session, VideoFramePlaybackEvent signal)
    {
        if (_playback is not { IsEditPreview: false } playback || _videoSource is not { } source ||
            !ReferenceEquals(session.MediaPlayer.Source, source.Source))
            return;
        var end = signal == VideoFramePlaybackEvent.Ended ? session.NaturalDuration : (TimeSpan?)null;
        if (playback.Frames.Observe(signal, () => (session.PlaybackState, session.Position), end))
            DispatcherQueue.TryEnqueue(UpdateVideoFrameAction);
    }

    private bool IsOrdinaryVideo =>
        !_isVideoEditing && _motionPlayer is null &&
        ViewModel is { IsOpen: true, IsVideo: true, CurrentEntry.MediaType: MediaType.Video } &&
        _playback is not { IsEditPreview: true };

    private void UpdateVideoFrameAction()
    {
        SaveVideoFrameButton.Visibility = IsOrdinaryVideo ? Visibility.Visible : Visibility.Collapsed;
        SaveVideoFrameButton.IsEnabled = _frameSave is null && GetPausedFrame() is not null;
        if (_frameSave is { } save && !IsCurrentFrame(save)) save.Cancellation.Cancel();
    }

    private PausedFrame? GetPausedFrame()
    {
        if (!IsLoaded || !IsOrdinaryVideo || _playback is not { } current ||
            current.Version != _playbackVersion || Volatile.Read(ref current.FailureReported) != 0 ||
            !string.Equals(current.Path, ViewModel?.VideoPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(current.Path, ViewModel?.CurrentEntry?.FilePath, StringComparison.OrdinalIgnoreCase) ||
            VideoPlayer.MediaPlayer is not { } player || _videoSource is null ||
            !ReferenceEquals(player.Source, _videoSource.Source))
            return null;

        try
        {
            var session = player.PlaybackSession;
            var state = session.PlaybackState;
            var position = session.Position;
            if (!current.Frames.TryGetRevision(state, position, out long revision) ||
                !session.CanPause || !session.CanSeek || session.IsProtected ||
                session.NaturalVideoWidth == 0 || session.NaturalVideoHeight == 0 ||
                position < TimeSpan.Zero || position > session.NaturalDuration ||
                session.PlaybackState != state || position != session.Position)
                return null;
            return new PausedFrame(current, position, revision);
        }
        catch (COMException ex)
        {
            DebugLog.WriteLine($"Video: playback session unavailable for frame capture (0x{ex.HResult:X8})");
            return null;
        }
    }

    private bool IsCurrentFrame(FrameSave save) => GetPausedFrame() == save.Frame;

    private async void OnSaveVideoFrame(object sender, RoutedEventArgs e)
    {
        if (_frameSave is not null || App.ViewModel is not { } main) return;
        if (GetPausedFrame() is not { } frame)
        {
            main.StatusText = ResourceStrings.Get("VideoFramePlaybackChanged");
            return;
        }
        using var cancellation = new CancellationTokenSource();
        var save = new FrameSave(frame, cancellation);
        _frameSave = save;
        UpdateVideoFrameAction();
        try
        {
            if (cancellation.IsCancellationRequested)
            {
                main.StatusText = ResourceStrings.Get("VideoFramePlaybackChanged");
                return;
            }
            var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            {
                CommitButtonText = ResourceStrings.Get("VideoFrameSaveLabel")
            };
            var folder = await picker.PickSingleFolderAsync();
            if (cancellation.IsCancellationRequested || !IsCurrentFrame(save))
            {
                main.StatusText = ResourceStrings.Get("VideoFramePlaybackChanged");
                return;
            }
            if (folder is null)
            {
                main.StatusText = ResourceStrings.Get("VideoFrameCancelled");
                return;
            }

            main.StatusText = ResourceStrings.Get("VideoFrameSaving");
            var playback = frame.Playback;
            var result = await VideoFrameExportService.SaveAsync(playback.Path, playback.Length, playback.LastWriteUtc,
                frame.Position, folder.Path, () => IsCurrentFrame(save), cancellation.Token);
            if (result.FilePath is not { } path)
            {
                main.StatusText = ResourceStrings.Get(result.Status switch
                {
                    VideoFrameExportStatus.PlaybackChanged => "VideoFramePlaybackChanged",
                    VideoFrameExportStatus.SourceChanged => "VideoFrameSourceChanged",
                    VideoFrameExportStatus.NoFrame => "VideoFrameNoFrame",
                    VideoFrameExportStatus.UnsupportedVideo => "VideoFrameUnsupportedVideo",
                    VideoFrameExportStatus.UnsupportedColor => "VideoFrameUnsupportedColor",
                    _ => throw new InvalidOperationException("Frame export did not return a saved path.")
                });
                return;
            }

            try
            {
                await main.IndexDerivativeAsync(path);
                main.StatusText = ResourceStrings.Format("VideoFrameSaved", path);
            }
            catch (Exception ex)
            {
                DebugLog.WriteLine($"Video frame saved but library refresh failed: {ex}");
                main.StatusText = ResourceStrings.Format("VideoFrameIndexFailed", path, ex.Message);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            main.StatusText = ResourceStrings.Get("VideoFramePlaybackChanged");
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"Could not save video frame: {ex}");
            main.StatusText = ResourceStrings.Format("VideoFrameFailed", ex.Message);
        }
        finally
        {
            _frameSave = null;
            UpdateVideoFrameAction();
        }
    }
}
