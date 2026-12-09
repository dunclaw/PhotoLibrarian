// Copyright (c) Duncan Lawler. All Rights Reserved.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.ViewModels;
using PhotoLibrarian.Diagnostics;
using PhotoLibrarian.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;

namespace PhotoLibrarian.Views;

public sealed partial class ImageViewerOverlay : UserControl
{
    internal const int DefaultVideoPlaybackRateIndex = 2;
    private static readonly double[] VideoPlaybackRates = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0];

    private readonly ImageViewerViewModel? _providedViewModel;
    private ImageViewerViewModel? ViewModel => _providedViewModel ?? App.ViewModel?.ImageViewer;
    private ImageZoomPanController? _zoomPan;
    private uint _currentImagePixelWidth;
    private uint _currentImagePixelHeight;
    private bool _isStraightenGuideDragging;
    private Point _straightenGuideStart;
    private double _straightenAngleAtGuideStart;
    private bool _isManualFaceTagging;
    private bool _pendingManualFaceTagging;
    private bool _isDrawingManualFace;
    private Point _manualFaceStart;
    private bool _isRedEyeRemoving;
    private bool _isDrawingRedEye;
    private Point _redEyeStart;
    private VideoPlaybackSource? _videoSource;
    private int _playbackVersion;
    private bool _isVideoEditing;
    private CancellationTokenSource? _gifCancellation;
    private WriteableBitmap? _gifBitmap;
    public bool IsCropping { get; private set; }
    public bool IsStraightening { get; private set; }
    public bool IsRedEyeRemoving => _isRedEyeRemoving;
    public bool IsManualFaceTagging => _isManualFaceTagging || _pendingManualFaceTagging;
    public event EventHandler? CropExited;
    public event EventHandler? CropApplyRequested;
    public event EventHandler? CropCancelRequested;
    public event EventHandler? StraightenApplyRequested;
    public event EventHandler? StraightenCancelRequested;
    public event EventHandler? VideoEditCancelRequested;
    public event EventHandler<RedEyeBounds>? RedEyeSelectionCompleted;

    public CropOverlay CropOverlay => CropOverlayView;
    public uint CurrentImagePixelWidth => _currentImagePixelWidth;
    public uint CurrentImagePixelHeight => _currentImagePixelHeight;
    public double StraightenAngle => StraightenAngleSlider.Value;

    public void EnterRedEyeMode()
    {
        StopMotionPlayback();
        if (_currentImagePixelWidth == 0 || _currentImagePixelHeight == 0) return;
        if (IsCropping) ExitCropMode();
        if (IsStraightening) ExitStraightenMode();
        _isRedEyeRemoving = true;
        ZoomActualSizeButton.IsEnabled = false;
        PreviousButton.Visibility = Visibility.Collapsed;
        NextButton.Visibility = Visibility.Collapsed;
        RedEyeRectangle.Visibility = Visibility.Collapsed;
        RedEyeOverlay.Visibility = Visibility.Visible;
    }

    public void ExitRedEyeMode()
    {
        _isRedEyeRemoving = false;
        SetZoomControlsEnabled(true);
        _isDrawingRedEye = false;
        RedEyeRectangle.Visibility = Visibility.Collapsed;
        RedEyeOverlay.Visibility = Visibility.Collapsed;
        PreviousButton.Visibility = Visibility.Visible;
        NextButton.Visibility = Visibility.Visible;
    }

    // Gap left around the image while cropping so the handles — which overhang the crop rect
    // by half their hit size — are never clipped by the viewport edge.
    private const double CropInset = 20;
    private BitmapImage? _cropBitmap;

    internal ViewerCropSource? GetCropSource() =>
        _cropBitmap is { } bitmap && ReferenceEquals(FullImage.Source, bitmap) &&
        bitmap.PixelWidth == _currentImagePixelWidth && bitmap.PixelHeight == _currentImagePixelHeight
            ? ViewModel?.GetCropSource(bitmap) : null;

    public void EnterCropMode()
    {
        StopMotionPlayback();
        if (_currentImagePixelWidth == 0 || _currentImagePixelHeight == 0) return;
        if (IsStraightening) ExitStraightenMode();
        if (IsRedEyeRemoving) ExitRedEyeMode();

        _cropBitmap = FullImage.Source as BitmapImage;
        IsCropping = true;
        ZoomActualSizeButton.IsEnabled = false;

        // The prev/next buttons sit exactly where the E/W handles land and would swallow
        // the pointer presses meant for them, so they go away for the duration of the crop.
        PreviousButton.Visibility = Visibility.Collapsed;
        NextButton.Visibility = Visibility.Collapsed;

        // Re-fit with an inset: a zoomed-in image would push the crop rect's edges — and the
        // handles that straddle them — outside the viewport.
        _zoomPan?.ApplyBestFit(CropInset);

        CropOverlayView.Visibility = Visibility.Visible;

        // The overlay has no layout size until it has been measured, so initialise after the
        // pending layout pass; CropOverlay also defers its own reset until it has a real size.
        CropOverlayView.InitializeForImage(_currentImagePixelWidth, _currentImagePixelHeight);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (IsCropping && !CropOverlayView.IsCropEstablished)
                CropOverlayView.InitializeForImage(_currentImagePixelWidth, _currentImagePixelHeight);
        });
    }

    public void ExitCropMode()
    {
        var wasCropping = IsCropping;

        CropOverlayView.Visibility = Visibility.Collapsed;
        IsCropping = false;
        _cropBitmap = null;
        SetZoomControlsEnabled(true);

        PreviousButton.Visibility = Visibility.Visible;
        NextButton.Visibility = Visibility.Visible;

        // Drop the crop inset so the image goes back to filling the viewport.
        if (wasCropping) _zoomPan?.ApplyBestFit();

        CropExited?.Invoke(this, EventArgs.Empty);
    }

    public void EnterStraightenMode()
    {
        StopMotionPlayback();
        if (_currentImagePixelWidth == 0 || _currentImagePixelHeight == 0) return;
        if (IsCropping) ExitCropMode();
        if (IsRedEyeRemoving) ExitRedEyeMode();

        IsStraightening = true;
        StraightenAngleSlider.Value = 0;
        AutoStraightenStatus.Text = "Auto detects a dominant horizon or vertical line.";
        StraightenGrid.Visibility = Visibility.Visible;
        StraightenGuideOverlay.Visibility = Visibility.Visible;
        StraightenPanel.Visibility = Visibility.Visible;
        PreviousButton.Visibility = Visibility.Collapsed;
        NextButton.Visibility = Visibility.Collapsed;
        SetZoomControlsEnabled(false);

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!IsStraightening) return;
            _zoomPan?.ApplyBestFit();
            UpdateStraightenClip();
            UpdateStraightenPreview(StraightenAngleSlider.Value);
            _ = RunAutoStraightenAsync();
        });
    }

    public void EnterManualFaceTagging()
    {
        if (IsPhotoFusing)
        {
            if (_fuse!.IsBusy)
            {
                _fuse.Status = PhotoFuseStrings.Get("FuseWaitForSearch");
                return;
            }
            EndFuseRegionDrawing();
            _fuse.ReleaseForManualFace();
            FuseFaceOverlay.Visibility = Visibility.Collapsed;
        }
        StopMotionPlayback();
        if (ViewModel?.CurrentEntry?.MediaType != MediaType.Image) return;
        if (ViewModel.CurrentImage is null ||
            _currentImagePixelWidth == 0 ||
            _currentImagePixelHeight == 0)
        {
            _pendingManualFaceTagging = true;
            return;
        }

        if (IsCropping) ExitCropMode();
        if (IsStraightening) ExitStraightenMode();

        _pendingManualFaceTagging = false;
        _isManualFaceTagging = true;
        UpdateFuseRegionButton();
        ManualFaceOverlay.Visibility = Visibility.Visible;
        ManualFaceTagHelpText.Visibility = Visibility.Visible;
        CancelManualFaceTaggingButton.Visibility = Visibility.Visible;
        PreviousButton.Visibility = Visibility.Collapsed;
        NextButton.Visibility = Visibility.Collapsed;
        SetZoomControlsEnabled(false);
        ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Cross);
        _zoomPan?.ApplyBestFit();
    }

    /// <summary>Raised whenever manual face-tagging mode ends, however it was triggered
    /// (Save, Cancel, Escape) so other UI (the panel's toggle button) can stay in sync.</summary>
    public event EventHandler? ManualFaceTaggingExited;

    public void ExitManualFaceTagging()
    {
        var wasActive = _isManualFaceTagging || _pendingManualFaceTagging;
        _pendingManualFaceTagging = false;
        _isManualFaceTagging = false;
        _isDrawingManualFace = false;
        ManualFaceOverlay.Visibility = Visibility.Collapsed;
        ManualFaceRectangle.Visibility = Visibility.Collapsed;
        ManualFaceTagHelpText.Visibility = Visibility.Collapsed;
        CancelManualFaceTaggingButton.Visibility = Visibility.Collapsed;
        PreviousButton.Visibility = Visibility.Visible;
        NextButton.Visibility = Visibility.Visible;
        SetZoomControlsEnabled(true);
        ProtectedCursor = null;
        ManualFaceTagFlyout.Hide();
        UpdateFuseRegionButton();
        if (IsPhotoFusing)
        {
            PreviousButton.Visibility = Visibility.Collapsed;
            NextButton.Visibility = Visibility.Collapsed;
            DrawFuseFaces();
        }
        if (wasActive) ManualFaceTaggingExited?.Invoke(this, EventArgs.Empty);
    }

    public void ExitStraightenMode()
    {
        var wasStraightening = IsStraightening;
        IsStraightening = false;
        StraightenGrid.Visibility = Visibility.Collapsed;
        StraightenGuideOverlay.Visibility = Visibility.Collapsed;
        StraightenGuideLine.Visibility = Visibility.Collapsed;
        _isStraightenGuideDragging = false;
        StraightenPanel.Visibility = Visibility.Collapsed;
        StraightenTransform.Rotation = 0;
        StraightenTransform.ScaleX = 1;
        StraightenTransform.ScaleY = 1;
        ImageHost.Clip = null;
        PreviousButton.Visibility = Visibility.Visible;
        NextButton.Visibility = Visibility.Visible;
        SetZoomControlsEnabled(true);
        AutoStraightenButton.IsEnabled = true;

        if (wasStraightening)
            _zoomPan?.ApplyBestFit();
    }

    public ImageViewerOverlay()
    {
        this.InitializeComponent();
        InitializeMotionPhotos();
        this.Loaded += OnLoaded;
        this.Unloaded += OnUnloaded;
        ImageHost.SizeChanged += (_, _) =>
        {
            if (IsStraightening)
                UpdateStraightenClip();
        };
    }

    internal ImageViewerOverlay(ImageViewerViewModel viewModel) : this()
    {
        _providedViewModel = viewModel;
    }

    internal ImageViewerOverlay(ImageViewerViewModel viewModel, PhotoPresetStore presetStore)
        : this(viewModel)
    {
        _presetStoreOverride = presetStore ?? throw new ArgumentNullException(nameof(presetStore));
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        DebugLog.WriteLine("ImageViewerOverlay: OnLoaded called");
        
        if (ViewModel is null)
        {
            DebugLog.WriteLine("ImageViewerOverlay: ViewModel is null");
            return;
        }

        if (_zoomPan is null)
        {
            _zoomPan = new ImageZoomPanController(ImageScrollViewer, ScrollContent, ImageHost, FullImage);
            if (XamlRoot is { } root) root.Changed += OnXamlRootChanged;
            DebugLog.WriteLine("ImageViewerOverlay: ZoomPanController created");

            ViewModel.PropertyChanged += OnViewModelPropertyChanged;

            // Wire up mouse wheel to root grid for capture (handles all wheel events including over ScrollViewer)
            RootGrid.AddHandler(UIElement.PointerWheelChangedEvent,
                new PointerEventHandler(OnPointerWheelChanged), true);
            DebugLog.WriteLine("ImageViewerOverlay: Wheel handler attached to RootGrid");

            // handledEventsToo: the zoom/pan controller marks image presses as handled.
            RootGrid.AddHandler(UIElement.PointerPressedEvent,
                new PointerEventHandler(OnRootPointerPressed), true);
        }

        if (ViewModel.IsOpen && ViewModel.IsAnimatedGif && ViewModel.CurrentEntry is { } current)
            StartAnimatedGif(current.FilePath);
        UpdateVideoFrameAction();
    }

    private static readonly TimeSpan FocusGuardInterval = TimeSpan.FromMilliseconds(50);
    private const int FocusGuardTicks = 20;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _focusGuardTimer;
    private int _focusGuardTicksRemaining;

    /// <summary>
    /// Moves keyboard focus into the viewer. Focus requested in the tick the overlay becomes
    /// visible can fail before layout, and the grid underneath can take focus back while it
    /// syncs its selection, so keep reclaiming focus for a short period after opening.
    /// </summary>
    public void FocusViewer()
    {
        TryFocusViewer();
        _focusGuardTicksRemaining = FocusGuardTicks;
        if (_focusGuardTimer is null)
        {
            _focusGuardTimer = DispatcherQueue.CreateTimer();
            _focusGuardTimer.Interval = FocusGuardInterval;
            _focusGuardTimer.IsRepeating = true;
            _focusGuardTimer.Tick += OnFocusGuardTick;
        }
        _focusGuardTimer.Start();
    }

    /// <summary>Stops reclaiming focus, e.g. once the user deliberately clicks elsewhere.</summary>
    public void StopFocusGuard() => _focusGuardTimer?.Stop();

    private void OnFocusGuardTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (--_focusGuardTicksRemaining <= 0 || ViewModel?.IsOpen != true)
        {
            sender.Stop();
            return;
        }
        TryFocusViewer();
    }

    private void TryFocusViewer()
    {
        if (App.ViewModel?.ImageEditor.IsOpen == true) return;
        if (ViewModel?.IsOpen != true || Visibility != Visibility.Visible) return;
        if (HasFocusWithin()) return;
        Focus(FocusState.Programmatic);
    }

    /// <summary>True when focus is inside the viewer itself (including its controls).</summary>
    public bool HasFocusWithin()
    {
        if (XamlRoot is null) return false;
        return FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused
            && IsWithinViewer(focused);
    }

    private bool IsWithinViewer(DependencyObject element)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, this)) return true;
        }
        return false;
    }

    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (IsInteractiveControl(e.OriginalSource as DependencyObject)) return;
        Focus(FocusState.Pointer);
    }

    private bool IsInteractiveControl(DependencyObject? element)
    {
        for (var current = element;
             current is not null && !ReferenceEquals(current, this);
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is Control { IsTabStop: true, IsEnabled: true })
                return true;
        }
        return false;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ImageViewerViewModel.IsOpen) or nameof(ImageViewerViewModel.VideoPath))
            _playback?.Frames.Invalidate();
        var preserveViewer = e.PropertyName == nameof(ImageViewerViewModel.CurrentImage) &&
            ViewModel?.IsEffectImageUpdate == true;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ViewModel is null) return;

            switch (e.PropertyName)
            {
                case nameof(ImageViewerViewModel.IsOpen):
                    if (!ViewModel.IsOpen) EffectsFlyout.Hide();
                    Visibility = ViewModel.IsOpen ? Visibility.Visible : Visibility.Collapsed;
                    if (ViewModel.IsOpen) FocusViewer();
                    if (!ViewModel.IsOpen)
                    {
                        StopVideo();
                        StopAnimatedGif();
                    }
                    break;
                case nameof(ImageViewerViewModel.CurrentImage):
                    if (_fuse is { IsActive: true, DisplayPixels: not null }) break;
                    if (preserveViewer && ViewModel.CurrentImage is not null && _currentImagePixelWidth > 0)
                    {
                        FullImage.Source = ViewModel.CurrentImage;
                        break;
                    }
                    EffectsFlyout.Hide();
                    // Cancel any in-progress edit mode when navigating to a different image.
                    if (IsCropping) ExitCropMode();
                    if (IsStraightening) ExitStraightenMode();
                    if (_isManualFaceTagging) ExitManualFaceTagging();
                    _currentImagePixelWidth = 0;
                    _currentImagePixelHeight = 0;
                    _zoomPan?.SetImageSize(0, 0);
                    SetZoomControlsEnabled(false);
                    // Attach handler BEFORE setting source (in case image is cached and fires immediately)
                    FullImage.ImageOpened -= OnImageOpened;
                    FullImage.ImageOpened += OnImageOpened;
                    FullImage.Source = ViewModel.IsAnimatedGif ? null : ViewModel.CurrentImage;
                    
                    // If image is already loaded (cached), manually trigger setup
                    if (ViewModel.CurrentImage is BitmapImage bmp && bmp.PixelWidth > 0)
                    {
                        FullImage.ImageOpened -= OnImageOpened;
                        DebugLog.WriteLine($"ImageViewerOverlay: Image already loaded, setting up manually");
                        _currentImagePixelWidth = (uint)bmp.PixelWidth;
                        _currentImagePixelHeight = (uint)bmp.PixelHeight;
                        _zoomPan?.SetImageSize(bmp.PixelWidth, bmp.PixelHeight);
                        _zoomPan?.ApplyBestFit();
                        SetZoomControlsEnabled(true);
                        if (_pendingManualFaceTagging) EnterManualFaceTagging();
                    }
                    break;
                case nameof(ImageViewerViewModel.IsAnimatedGif):
                    if (ViewModel.IsAnimatedGif && ViewModel.CurrentEntry is { } gifEntry)
                        StartAnimatedGif(gifEntry.FilePath);
                    else
                        StopAnimatedGif();
                    break;
                case nameof(ImageViewerViewModel.IsVideo):
                    ZoomOutButton.Visibility = ViewModel.IsVideo ? Visibility.Collapsed : Visibility.Visible;
                    ZoomFitButton.Visibility = ViewModel.IsVideo ? Visibility.Collapsed : Visibility.Visible;
                    ZoomInButton.Visibility = ViewModel.IsVideo ? Visibility.Collapsed : Visibility.Visible;
                    ZoomActualSizeButton.Visibility = ViewModel.IsVideo ? Visibility.Collapsed : Visibility.Visible;
                    ImageScrollViewer.Visibility = ViewModel.IsVideo ? Visibility.Collapsed : Visibility.Visible;
                    VideoPlayer.Visibility = ViewModel.IsVideo ? Visibility.Visible : Visibility.Collapsed;
                    VideoPlaybackSpeed.Visibility = ViewModel.IsVideo ? Visibility.Visible : Visibility.Collapsed;
                    if (ViewModel.IsVideo)
                    {
                        StopAnimatedGif();
                        UpdateVideoFrameAction();
                    }
                    else
                        StopVideo();
                    break;
                case nameof(ImageViewerViewModel.VideoPath):
                    if (ViewModel.VideoPath is not null)
                        _ = PlayVideoAsync(ViewModel.VideoPath);
                    break;
                case nameof(ImageViewerViewModel.Title):
                    TitleText.Text = ViewModel.Title;
                    break;
                case nameof(ImageViewerViewModel.ImageInfo):
                    IndexText.Text = ViewModel.ImageInfo;
                    break;
            }
        });
    }

    private async Task PlayVideoAsync(
        string path, TimeSpan resumePosition = default, bool isRetry = false,
        bool isEditPreview = false, bool shouldPlay = true, string? expectedSourcePath = null)
    {
        if (expectedSourcePath is not null &&
            (ViewModel?.IsOpen != true ||
             !string.Equals(ViewModel.VideoPath, expectedSourcePath, StringComparison.OrdinalIgnoreCase)))
            return;
        StopVideo();
        int version = _playbackVersion;
        try
        {
            if (version != _playbackVersion || ViewModel?.IsOpen != true ||
                (!isEditPreview && !string.Equals(ViewModel.VideoPath, path, StringComparison.OrdinalIgnoreCase)) ||
                (expectedSourcePath is not null &&
                 !string.Equals(ViewModel.VideoPath, expectedSourcePath, StringComparison.OrdinalIgnoreCase)))
                return;

            var info = new System.IO.FileInfo(path);
            _playback = new PlaybackDiagnostics(path, version, info.Length, info.LastWriteTimeUtc,
                DateTime.UtcNow, resumePosition, isRetry, isEditPreview, shouldPlay, expectedSourcePath);
            UpdateVideoFrameAction();
            DebugLog.WriteLine($"Video: opening {path} ({info.Length:N0} bytes, last written " +
                $"{info.LastWriteTime:HH:mm:ss.fff}){(isRetry ? $", retry resuming at {resumePosition}" : "")}");

            var playbackSource = await Task.Run(() => VideoPlaybackSource.Open(path));
            if (version != _playbackVersion ||
                (expectedSourcePath is not null &&
                 !string.Equals(ViewModel?.VideoPath, expectedSourcePath, StringComparison.OrdinalIgnoreCase)))
            {
                playbackSource.Dispose();
                return;
            }
            playbackSource.Source.OpenOperationCompleted += OnVideoSourceOpenCompleted;
            _videoSource = playbackSource;
            ObserveMediaPlayer(VideoPlayer.MediaPlayer);
            VideoPlayer.Source = playbackSource.Source;
            ObserveMediaPlayer(VideoPlayer.MediaPlayer);
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"Could not open video {path}: {ex}");
            if (App.ViewModel is { } main) main.StatusText = $"Could not open video: {ex.Message}";
        }
    }

    /// <summary>What was opened, so a later failure can be logged against the file's state at open time.</summary>
    private sealed record PlaybackDiagnostics(
        string Path, int Version, long Length, DateTime LastWriteUtc, DateTime OpenedUtc,
        TimeSpan ResumePosition, bool IsRetry, bool IsEditPreview, bool ShouldPlay,
        string? ExpectedSourcePath = null)
    {
        public int FailureReported;
        public VideoFramePlaybackState Frames { get; } = new();
    }

    private PlaybackDiagnostics? _playback;
    private Windows.Media.Playback.MediaPlayer? _observedPlayer;

    private void ObserveMediaPlayer(Windows.Media.Playback.MediaPlayer? player)
    {
        if (player is null || ReferenceEquals(player, _observedPlayer)) return;
        if (_observedPlayer is { } previous)
        {
            previous.MediaOpened -= OnMediaOpened;
            previous.MediaFailed -= OnMediaFailed;
            previous.MediaEnded -= OnVideoEnded;
            previous.CommandManager.PositionReceived -= OnVideoSystemSeek;
            previous.PlaybackSession.PlaybackStateChanged -= OnPlaybackStateChanged;
            previous.PlaybackSession.PositionChanged -= OnVideoPositionChanged;
            previous.PlaybackSession.SeekCompleted -= OnVideoSeekCompleted;
        }
        _observedPlayer = player;
        player.MediaOpened += OnMediaOpened;
        player.MediaFailed += OnMediaFailed;
        player.MediaEnded += OnVideoEnded;
        player.CommandManager.PositionReceived += OnVideoSystemSeek;
        player.PlaybackSession.PlaybackStateChanged += OnPlaybackStateChanged;
        player.PlaybackSession.PositionChanged += OnVideoPositionChanged;
        player.PlaybackSession.SeekCompleted += OnVideoSeekCompleted;
    }

    private void OnVideoSourceOpenCompleted(Windows.Media.Core.MediaSource sender,
        Windows.Media.Core.MediaSourceOpenOperationCompletedEventArgs args)
    {
        if (args.Error is { } error)
            DebugLog.WriteLine($"Video: source open failed 0x{error.ExtendedError?.HResult:X8} {error.ExtendedError?.Message}");
    }

    private void OnMediaOpened(Windows.Media.Playback.MediaPlayer sender, object args)
    {
        var playback = _playback;
        if (playback is null || playback.Version != _playbackVersion || _videoSource is not { } source ||
            !ReferenceEquals(sender.Source, source.Source))
            return;
        var session = sender.PlaybackSession;
        DebugLog.WriteLine($"Video: opened {System.IO.Path.GetFileName(playback.Path)} " +
            $"{session.NaturalVideoWidth}x{session.NaturalVideoHeight}, duration {session.NaturalDuration}");
        DispatcherQueue.TryEnqueue(() =>
        {
            if (playback.Version == _playbackVersion &&
                ReferenceEquals(sender.Source, source.Source))
                ApplyVideoPlaybackRate(sender);
        });
        var resume = playback.ResumePosition;
        if (resume > TimeSpan.Zero && resume < session.NaturalDuration)
        {
            ObserveFramePlayback(session, VideoFramePlaybackEvent.SeekStarted);
            session.Position = resume;
        }
        ObserveFramePlayback(session, VideoFramePlaybackEvent.Opened);
        if (playback is { ShouldPlay: false })
            sender.Pause();
    }

    private void OnVideoPlaybackSpeedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VideoPlayer?.MediaPlayer is { } player)
            ApplyVideoPlaybackRate(player);
    }

    private void ApplyVideoPlaybackRate(Windows.Media.Playback.MediaPlayer player)
    {
        if (TryGetVideoPlaybackRate(VideoPlaybackSpeed.SelectedIndex, out var playbackRate))
            player.PlaybackSession.PlaybackRate = playbackRate;
    }

    internal static bool TryGetVideoPlaybackRate(int selectedIndex, out double playbackRate)
    {
        if ((uint)selectedIndex < (uint)VideoPlaybackRates.Length)
        {
            playbackRate = VideoPlaybackRates[selectedIndex];
            return true;
        }

        playbackRate = VideoPlaybackRates[DefaultVideoPlaybackRateIndex];
        return false;
    }

    private void OnPlaybackStateChanged(Windows.Media.Playback.MediaPlaybackSession sender, object args)
    {
        DebugLog.WriteLine($"Video: {sender.PlaybackState} at {sender.Position}");
        ObserveFramePlayback(sender, VideoFramePlaybackEvent.StateChanged);
    }

    private void OnMediaFailed(Windows.Media.Playback.MediaPlayer sender,
        Windows.Media.Playback.MediaPlayerFailedEventArgs args)
    {
        var playback = _playback;
        // Detaching the old source while reopening can raise a failure for it; ignore that, and
        // report each playback attempt's failure only once.
        if (playback is null || !ReferenceEquals(sender.Source, _videoSource?.Source) ||
            Interlocked.Exchange(ref playback.FailureReported, 1) != 0) return;
        var position = sender.PlaybackSession.Position;
        var details = new System.Text.StringBuilder();
        details.Append($"Video: playback FAILED {args.Error} 0x{args.ExtendedErrorCode?.HResult:X8} ");
        details.Append($"\"{args.ErrorMessage}\" {args.ExtendedErrorCode?.Message} at {position}");
        if (playback is not null)
        {
            var info = new System.IO.FileInfo(playback.Path);
            details.Append($"; {(DateTime.UtcNow - playback.OpenedUtc).TotalSeconds:F1}s after open");
            details.Append(info.Exists
                ? $"; file now {info.Length:N0} bytes (was {playback.Length:N0}), last written " +
                  $"{info.LastWriteTime:HH:mm:ss.fff} (changed: {info.LastWriteTimeUtc != playback.LastWriteUtc})"
                : "; file no longer exists");
        }
        DebugLog.WriteLine(details.ToString());

        DispatcherQueue.TryEnqueue(async () =>
        {
            UpdateVideoFrameAction();
            if (playback is null || playback.Version != _playbackVersion) return;
            if (playback.IsRetry || !System.IO.File.Exists(playback.Path))
            {
                if (App.ViewModel is { } main)
                    main.StatusText = $"Could not play video: {args.ErrorMessage} (0x{args.ExtendedErrorCode?.HResult:X8})";
                return;
            }
            // A reopen has always succeeded when this happens, so retry once from where it stopped.
            await Task.Delay(500);
            if (playback.Version != _playbackVersion) return;
            DebugLog.WriteLine($"Video: reopening {playback.Path} after playback failure");
            await PlayVideoAsync(playback.Path, position, isRetry: true,
                isEditPreview: playback.IsEditPreview, shouldPlay: playback.ShouldPlay,
                expectedSourcePath: playback.ExpectedSourcePath);
        });
    }

    public void PauseVideo() => VideoPlayer.MediaPlayer?.Pause();

    public TimeSpan VideoPosition => VideoPlayer.MediaPlayer?.PlaybackSession.Position ?? TimeSpan.Zero;
    public bool IsVideoPlaying =>
        VideoPlayer.MediaPlayer?.PlaybackSession.PlaybackState == Windows.Media.Playback.MediaPlaybackState.Playing;

    public void SetVideoEditingMode(bool editing)
    {
        _playback?.Frames.Invalidate();
        _isVideoEditing = editing;
        UpdateVideoFrameAction();
        var navigationVisibility = editing || IsCropping || IsStraightening ||
            IsRedEyeRemoving || IsManualFaceTagging ? Visibility.Collapsed : Visibility.Visible;
        PreviousButton.Visibility = navigationVisibility;
        NextButton.Visibility = navigationVisibility;
    }

    public async Task<bool> ShowVideoEditPreviewAsync(string sourcePath, string path)
    {
        if (ViewModel is not { IsOpen: true } viewModel ||
            !string.Equals(viewModel.VideoPath, sourcePath, StringComparison.OrdinalIgnoreCase))
            return false;
        await PlayVideoAsync(path, isEditPreview: true, expectedSourcePath: sourcePath);
        return _playback is { IsEditPreview: true } playback &&
            string.Equals(playback.Path, path, StringComparison.OrdinalIgnoreCase) &&
            ReferenceEquals(VideoPlayer.Source, _videoSource?.Source);
    }

    public void StopVideoEditPreview(string path)
    {
        if (_playback is { IsEditPreview: true } playback &&
            string.Equals(playback.Path, path, StringComparison.OrdinalIgnoreCase))
            StopVideo();
    }

    public Task RestoreVideoPlaybackAsync(string path, TimeSpan position, bool shouldPlay)
    {
        if (ViewModel is not { IsOpen: true } viewModel ||
            !string.Equals(viewModel.VideoPath, path, StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;
        return PlayVideoAsync(path, position, shouldPlay: shouldPlay);
    }

    private void StopVideo()
    {
        _playbackVersion++;
        _playback = null;
        VideoPlaybackSpeed.SelectedIndex = DefaultVideoPlaybackRateIndex;
        if (VideoPlayer.MediaPlayer is { } player &&
            TryGetVideoPlaybackRate(DefaultVideoPlaybackRateIndex, out var defaultRate))
            player.PlaybackSession.PlaybackRate = defaultRate;
        VideoPlayer.MediaPlayer?.Pause();
        VideoPlayer.Source = null;
        if (_videoSource is { } source) source.Source.OpenOperationCompleted -= OnVideoSourceOpenCompleted;
        _videoSource?.Dispose();
        _videoSource = null;
        UpdateVideoFrameAction();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopAnimatedGif();
        _playback?.Frames.Invalidate();
        _frameSave?.Cancellation.Cancel();
    }

    private void StartAnimatedGif(string path)
    {
        StopAnimatedGif();
        FullImage.Source = null;
        var cancellation = new CancellationTokenSource();
        _gifCancellation = cancellation;
        _ = PlayAnimatedGifAsync(path, cancellation);
    }

    private void StopAnimatedGif()
    {
        _gifBitmap = null;
        _gifCancellation?.Cancel();
        FullImage.Source = null;
    }

    private async Task PlayAnimatedGifAsync(string path, CancellationTokenSource lifetime)
    {
        var token = lifetime.Token;
        try
        {
            var decoder = await Task.Run(
                async () => await GifAnimationDecoder.OpenAsync(path, token), token);
            token.ThrowIfCancellationRequested();
            if (!IsCurrentAnimatedGif(path, lifetime))
                return;

            var bitmap = new WriteableBitmap(decoder.Width, decoder.Height);
            _gifBitmap = bitmap;
            FullImage.Source = bitmap;
            _currentImagePixelWidth = (uint)decoder.Width;
            _currentImagePixelHeight = (uint)decoder.Height;
            _zoomPan?.SetImageSize(decoder.Width, decoder.Height);
            _zoomPan?.ApplyBestFit();
            SetZoomControlsEnabled(true);

            int completedRepeats = 0;
            while (true)
            {
                var frame = await Task.Run(() => decoder.ReadNextFrame(token), token);
                token.ThrowIfCancellationRequested();
                if (frame is null)
                {
                    if (!decoder.ShouldRepeat(completedRepeats))
                        break;
                    completedRepeats++;
                    decoder.Reset();
                    continue;
                }

                if (!IsCurrentAnimatedGif(path, lifetime))
                    return;
                using (var pixels = bitmap.PixelBuffer.AsStream())
                {
                    pixels.Position = 0;
                    pixels.Write(frame.Value.Pixels.Span);
                }
                bitmap.Invalidate();
                await Task.Delay(frame.Value.Delay, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"Could not play animated GIF '{path}': {ex}");
            if (IsCurrentAnimatedGif(path, lifetime) && App.ViewModel is { } main)
                main.StatusText = $"Could not play animated GIF: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_gifCancellation, lifetime))
            {
                _gifCancellation = null;
                _gifBitmap = null;
            }
            lifetime.Dispose();
        }
    }

    private bool IsCurrentAnimatedGif(string path, CancellationTokenSource lifetime) =>
        ReferenceEquals(_gifCancellation, lifetime) && !lifetime.IsCancellationRequested &&
        ViewModel is { IsOpen: true, IsAnimatedGif: true, CurrentEntry: { } entry } &&
        string.Equals(entry.FilePath, path, StringComparison.OrdinalIgnoreCase);

    private void OnClose(object sender, RoutedEventArgs e)
    {
        if (IsPhotoFusing) PhotoFuseExitRequested?.Invoke(this, EventArgs.Empty);
        else ViewModel?.CloseCommand.Execute(null);
    }
    private async void OnNext(object sender, RoutedEventArgs e) =>
        await (ViewModel?.NextImageCommand.ExecuteAsync(null) ?? Task.CompletedTask);
    private async void OnPrevious(object sender, RoutedEventArgs e) =>
        await (ViewModel?.PreviousImageCommand.ExecuteAsync(null) ?? Task.CompletedTask);
    private void OnZoomIn(object sender, RoutedEventArgs e)
    {
        if (IsStraightening) return;
        _zoomPan?.ZoomIn();
    }
    
    private void OnZoomOut(object sender, RoutedEventArgs e)
    {
        if (IsStraightening) return;
        _zoomPan?.ZoomOut();
    }
    
    private void OnZoomFit(object sender, RoutedEventArgs e)
    {
        if (IsStraightening) return;
        _zoomPan?.ApplyBestFit();
    }

    private void OnZoomActualSize(object sender, RoutedEventArgs e)
    {
        if (ZoomActualSizeButton.IsEnabled && ViewModel?.IsVideo == false)
            _zoomPan?.ApplyActualSize();
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) =>
        _zoomPan?.HandleRasterizationScaleChanged();

    private void OnImageOpened(object sender, RoutedEventArgs e)
    {
        // Unhook to avoid multiple firings
        FullImage.ImageOpened -= OnImageOpened;

        DebugLog.WriteLine("ImageViewerOverlay: OnImageOpened called");

        if (FullImage.Source is not BitmapImage bitmap)
        {
            DebugLog.WriteLine("ImageViewerOverlay: Source is not BitmapImage");
            return;
        }

        var width = bitmap.PixelWidth;
        var height = bitmap.PixelHeight;

        if (width == 0 || height == 0)
        {
            DebugLog.WriteLine($"ImageViewer: Invalid image dimensions: {width}x{height}");
            return;
        }

        DebugLog.WriteLine($"ImageViewer: Image opened: {width}x{height}, ScrollViewer size: {ImageScrollViewer.ActualWidth}x{ImageScrollViewer.ActualHeight}");
        
        if (_zoomPan is null)
        {
            DebugLog.WriteLine("ImageViewerOverlay: _zoomPan is null!");
            return;
        }
        
        _zoomPan.SetImageSize(width, height);
        _zoomPan.ApplyBestFit();
        _currentImagePixelWidth = (uint)width;
        _currentImagePixelHeight = (uint)height;
        SetZoomControlsEnabled(true);
        DebugLog.WriteLine("ImageViewerOverlay: Applied best fit");
        if (_pendingManualFaceTagging) EnterManualFaceTagging();
    }

    private void ImageScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsCropping)
        {
            // Keep the inset fit so the crop handles stay inside the viewport after a resize.
            _zoomPan?.ApplyBestFit(CropInset);
            return;
        }
        if (IsStraightening)
        {
            _zoomPan?.ApplyBestFit();
            UpdateStraightenClip();
            return;
        }

        _zoomPan?.HandleSizeChanged(e.PreviousSize);
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (IsCropping || IsStraightening || _motionPlayer is not null) return;
        DebugLog.WriteLine($"ImageViewerOverlay: Wheel changed, delta={e.GetCurrentPoint(RootGrid).Properties.MouseWheelDelta}");
        _zoomPan?.HandlePointerWheelChanged(e);
    }

    private void ImageScrollViewer_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (IsCropping || IsStraightening || _isManualFaceTagging) return;
        _zoomPan?.HandlePointerPressed(ImageScrollViewer, e);
    }

    private void ImageScrollViewer_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (IsCropping || IsStraightening || _isManualFaceTagging) return;
        _zoomPan?.HandlePointerMoved(ImageScrollViewer, e);
    }

    private void ImageScrollViewer_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (IsCropping || IsStraightening || _isManualFaceTagging) return;
        _zoomPan?.HandlePointerReleased(ImageScrollViewer, e);
    }

    private void ImageScrollViewer_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _zoomPan?.HandlePointerCanceled(ImageScrollViewer, e);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // Kept for backwards compatibility, but not used with new zoom controller
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        // Kept for backwards compatibility, but not used with new zoom controller
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        // Kept for backwards compatibility, but not used with new zoom controller
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!ShouldHandleShortcut(e.Key, IsInteractiveControl(e.OriginalSource as DependencyObject),
            IsCropping || IsStraightening || IsRedEyeRemoving || _isManualFaceTagging || _isVideoEditing))
            return;
        if (HandleViewerKey(e.Key)) e.Handled = true;
    }

    internal static bool ShouldHandleShortcut(
        Windows.System.VirtualKey key, bool isInteractiveControl, bool isEditingMode)
    {
        // Child controls own their input; the viewer only keeps Escape as a way out.
        if (isInteractiveControl) return key == Windows.System.VirtualKey.Escape;
        if (isEditingMode)
            return key is Windows.System.VirtualKey.Escape or Windows.System.VirtualKey.Enter
                or Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right;
        return key is Windows.System.VirtualKey.Escape
            or Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right
            or Windows.System.VirtualKey.Add or Windows.System.VirtualKey.Subtract
            or Windows.System.VirtualKey.A or Windows.System.VirtualKey.I or Windows.System.VirtualKey.F;
    }

    /// <summary>
    /// Handles a viewer keyboard shortcut. Returns true when the key was consumed. Exposed so the
    /// window can route keys here when focus is not (yet) inside the viewer.
    /// </summary>
    public bool HandleViewerKey(Windows.System.VirtualKey key)
    {
        if (IsPhotoFusing && key is Windows.System.VirtualKey.Escape or
            Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right)
        {
            if (key == Windows.System.VirtualKey.Escape)
            {
                if (_isDrawingFuseRegion) EndFuseRegionDrawing(restoreFocus: true);
                else if (!_fuse!.CancelAreaSearch())
                {
                    if (IsManualFaceTagging) ExitManualFaceTagging();
                    else PhotoFuseExitRequested?.Invoke(this, EventArgs.Empty);
                }
            }
            return true;
        }
        if (!ShouldHandleShortcut(key, false,
            IsCropping || IsStraightening || IsRedEyeRemoving || _isManualFaceTagging || _isVideoEditing))
            return false;
        if (ViewModel is null) return false;
        if (_isPhotoContextMenuOpen) return false;

        if (key is Windows.System.VirtualKey.A or Windows.System.VirtualKey.I &&
            (IsKeyDown(Windows.System.VirtualKey.Control) || IsKeyDown(Windows.System.VirtualKey.Menu)))
            return false;

        if (IsCropping)
        {
            // Swallow viewer navigation while cropping so arrow keys don't silently
            // discard the in-progress crop by moving to another photo.
            if (key == Windows.System.VirtualKey.Escape)
                CropCancelRequested?.Invoke(this, EventArgs.Empty);
            else if (key == Windows.System.VirtualKey.Enter)
                CropApplyRequested?.Invoke(this, EventArgs.Empty);
            return true;
        }

        if (IsStraightening)
        {
            if (key == Windows.System.VirtualKey.Escape)
                StraightenCancelRequested?.Invoke(this, EventArgs.Empty);
            else if (key == Windows.System.VirtualKey.Enter)
                StraightenApplyRequested?.Invoke(this, EventArgs.Empty);
            return true;
        }

        if (IsRedEyeRemoving)
        {
            if (key == Windows.System.VirtualKey.Escape)
                ExitRedEyeMode();
            return true;
        }

        if (_isManualFaceTagging)
        {
            if (key == Windows.System.VirtualKey.Escape)
                ExitManualFaceTagging();
            return true;
        }

        if (_isVideoEditing)
        {
            if (key == Windows.System.VirtualKey.Escape)
                VideoEditCancelRequested?.Invoke(this, EventArgs.Empty);
            return true;
        }

        switch (key)
        {
            case Windows.System.VirtualKey.Escape:
                ViewModel.CloseCommand.Execute(null);
                return true;
            case Windows.System.VirtualKey.Right:
                RunKeyCommand(() => ViewModel.NextImageCommand.ExecuteAsync(null));
                return true;
            case Windows.System.VirtualKey.Left:
                RunKeyCommand(() => ViewModel.PreviousImageCommand.ExecuteAsync(null));
                return true;
            case Windows.System.VirtualKey.Add:
                if (ZoomInButton.IsEnabled && !ViewModel.IsVideo) _zoomPan?.ZoomIn();
                return true;
            case Windows.System.VirtualKey.Subtract:
                if (ZoomOutButton.IsEnabled && !ViewModel.IsVideo) _zoomPan?.ZoomOut();
                return true;
            case Windows.System.VirtualKey.Number0 or Windows.System.VirtualKey.NumberPad0
                when IsKeyDown(Windows.System.VirtualKey.Control):
                if (ZoomFitButton.IsEnabled) OnZoomFit(this, new RoutedEventArgs());
                return true;
            case Windows.System.VirtualKey.A:
                OnZoomActualSize(this, new RoutedEventArgs());
                return true;
            case Windows.System.VirtualKey.I:
                ViewModel.ToggleInformationPaneCommand.Execute(null);
                return true;
            case Windows.System.VirtualKey.F:
                RunKeyCommand(ToggleFlagAsync);
                return true;
            default:
                return false;
        }
    }

    private static async void RunKeyCommand(Func<Task> command)
    {
        try
        {
            await command();
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"ImageViewerOverlay: keyboard command failed: {ex}");
        }
    }

    private static bool IsKeyDown(Windows.System.VirtualKey key) =>
        (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
            & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

    /// <summary>Toggles the flag on the image currently shown in the viewer (F shortcut).</summary>
    private async Task ToggleFlagAsync()
    {
        var entry = ViewModel?.CurrentEntry;
        if (entry is null || App.ViewModel is null) return;

        await App.ViewModel.SetFlagAsync(new[] { entry }, !entry.IsFlagged);
    }

    private void OnStraightenAngleChanged(
        object sender,
        Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!IsStraightening) return;
        var angle = Math.Round(e.NewValue, 1, MidpointRounding.AwayFromZero);
        StraightenAngleText.Text = $"{angle:+0.0;-0.0;0.0}°";
        UpdateStraightenPreview(angle);
    }

    private async void OnAutoStraightenClick(object sender, RoutedEventArgs e) =>
        await RunAutoStraightenAsync();

    private async Task RunAutoStraightenAsync()
    {
        var entry = ViewModel?.CurrentEntry;
        if (!IsStraightening || entry is null || !AutoStraightenButton.IsEnabled)
            return;

        var analyzedPath = entry.FilePath;
        AutoStraightenButton.IsEnabled = false;
        AutoStraightenStatus.Text = "Detecting edges and lines…";
        try
        {
            var result = await AutoStraightenService.AnalyzeAsync(analyzedPath);
            if (!IsStraightening || ViewModel?.CurrentEntry?.FilePath != analyzedPath)
                return;

            if (!result.HasResult)
            {
                AutoStraightenStatus.Text = "No reliable horizon or vertical line was found.";
                return;
            }

            var correction = Math.Clamp(result.CorrectionDegrees, -45, 45);
            StraightenAngleSlider.Value = Math.Round(correction, 1);
            AutoStraightenStatus.Text =
                $"Proposed {correction:+0.0;-0.0;0.0}° correction ({result.Confidence:P0} confidence).";
        }
        catch (Exception ex)
        {
            if (IsStraightening)
                AutoStraightenStatus.Text = $"Auto detection failed: {ex.Message}";
        }
        finally
        {
            if (IsStraightening)
                AutoStraightenButton.IsEnabled = true;
        }
    }

    private void OnStraightenGuidePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsStraightening)
            return;

        var point = e.GetCurrentPoint(StraightenGuideOverlay);
        if (!point.Properties.IsLeftButtonPressed && !point.IsInContact)
            return;

        _isStraightenGuideDragging = true;
        _straightenGuideStart = point.Position;
        _straightenAngleAtGuideStart = StraightenAngleSlider.Value;
        SetStraightenGuideLine(_straightenGuideStart, _straightenGuideStart);
        StraightenGuideLine.Visibility = Visibility.Visible;
        StraightenGuideOverlay.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnStraightenGuidePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isStraightenGuideDragging)
            return;

        SetStraightenGuideLine(
            _straightenGuideStart,
            e.GetCurrentPoint(StraightenGuideOverlay).Position);
        e.Handled = true;
    }

    private void OnStraightenGuidePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isStraightenGuideDragging)
            return;

        var end = e.GetCurrentPoint(StraightenGuideOverlay).Position;
        StraightenGuideOverlay.ReleasePointerCapture(e.Pointer);
        _isStraightenGuideDragging = false;
        StraightenGuideLine.Visibility = Visibility.Collapsed;

        var deltaX = end.X - _straightenGuideStart.X;
        var deltaY = end.Y - _straightenGuideStart.Y;
        if (Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY)) < 24)
        {
            AutoStraightenStatus.Text = "Drag a longer guide along the horizon.";
            e.Handled = true;
            return;
        }

        var adjustment = StraightenGeometry.GetGuideCorrection(deltaX, deltaY);
        var correction = Math.Clamp(_straightenAngleAtGuideStart + adjustment, -45, 45);
        StraightenAngleSlider.Value = Math.Round(correction, 1, MidpointRounding.AwayFromZero);
        AutoStraightenStatus.Text =
            $"Guide set a {correction:+0.0;-0.0;0.0}° correction.";
        e.Handled = true;
    }

    private void OnStraightenGuidePointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_isStraightenGuideDragging)
            return;

        StraightenGuideOverlay.ReleasePointerCapture(e.Pointer);
        _isStraightenGuideDragging = false;
        StraightenGuideLine.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    private void SetStraightenGuideLine(Point start, Point end)
    {
        StraightenGuideLine.X1 = start.X;
        StraightenGuideLine.Y1 = start.Y;
        StraightenGuideLine.X2 = end.X;
        StraightenGuideLine.Y2 = end.Y;
    }

    private void UpdateStraightenPreview(double angle)
    {
        if (_currentImagePixelWidth == 0 || _currentImagePixelHeight == 0)
            return;

        var scale = AutoCropGeometry.GetCoverScale(
            _currentImagePixelWidth,
            _currentImagePixelHeight,
            angle);
        StraightenTransform.Rotation = angle;
        StraightenTransform.ScaleX = scale;
        StraightenTransform.ScaleY = scale;
    }

    private void UpdateStraightenClip()
    {
        ImageHost.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, ImageHost.ActualWidth, ImageHost.ActualHeight)
        };
    }

    private void SetZoomControlsEnabled(bool isEnabled)
    {
        isEnabled = isEnabled && _motionPlayer is null && _currentImagePixelWidth > 0 && _currentImagePixelHeight > 0;
        ZoomOutButton.IsEnabled = isEnabled;
        ZoomFitButton.IsEnabled = isEnabled;
        ZoomInButton.IsEnabled = isEnabled;
        ZoomActualSizeButton.IsEnabled = isEnabled && !IsCropping && !IsRedEyeRemoving;
    }

    private void OnCancelManualFaceTagging(object sender, RoutedEventArgs e) =>
        ExitManualFaceTagging();

    private void OnManualFacePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if ((!_isManualFaceTagging && !_isDrawingFuseRegion) ||
            !e.GetCurrentPoint(ManualFaceOverlay).Properties.IsLeftButtonPressed)
            return;

        _isDrawingManualFace = true;
        _manualFaceStart = e.GetCurrentPoint(ManualFaceOverlay).Position;
        SetManualFaceRectangle(_manualFaceStart, _manualFaceStart);
        ManualFaceRectangle.Visibility = Visibility.Visible;
        ManualFaceOverlay.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnManualFacePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDrawingManualFace) return;
        SetManualFaceRectangle(
            _manualFaceStart,
            e.GetCurrentPoint(ManualFaceOverlay).Position);
        e.Handled = true;
    }

    private async void OnManualFacePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDrawingManualFace) return;

        _isDrawingManualFace = false;
        ManualFaceOverlay.ReleasePointerCapture(e.Pointer);
        SetManualFaceRectangle(
            _manualFaceStart,
            e.GetCurrentPoint(ManualFaceOverlay).Position);
        if (_isDrawingFuseRegion)
        {
            e.Handled = true;
            var area = ReadSelectionArea();
            if (area.Width > 0 && area.Height > 0)
                await CompleteFuseRegionDrawingAsync(area);
            else
                DrawFuseRegionDraft();
            return;
        }
        if (ManualFaceRectangle.Width < 8 || ManualFaceRectangle.Height < 8)
        {
            ManualFaceRectangle.Visibility = Visibility.Collapsed;
            e.Handled = true;
            return;
        }

        var people = await App.ViewModel.PeopleReview.GetPeopleAsync();
        ManualFacePersonCombo.ItemsSource = people;
        ManualFacePersonCombo.SelectedItem = null;
        ManualFaceNewPersonBox.Text = "";
        PopulateManualFaceRecentPeople(people);
        ManualFaceTagFlyout.ShowAt(ManualFaceRectangle);
        e.Handled = true;
    }

    private void PopulateManualFaceRecentPeople(IReadOnlyList<Person> people)
    {
        ManualFaceRecentPeoplePanel.Children.Clear();
        var recentPeople = App.ViewModel.PeopleReview.RecentPeople
            .Select(recent => people.FirstOrDefault(person => person.Id == recent.Id))
            .OfType<Person>()
            .ToList();
        var hasRecent = recentPeople.Count > 0;
        ManualFaceRecentPeopleLabel.Visibility = hasRecent ? Visibility.Visible : Visibility.Collapsed;
        ManualFaceRecentPeoplePanel.Visibility = hasRecent ? Visibility.Visible : Visibility.Collapsed;
        foreach (var person in recentPeople)
        {
            var button = new Button { Content = person.Name, Tag = person };
            AutomationProperties.SetAutomationId(button, $"RecentPerson{person.Id}");
            AutomationProperties.SetName(button, $"Select recent person {person.Name}");
            button.Click += (_, _) =>
            {
                ManualFacePersonCombo.SelectedItem = person;
                ManualFaceNewPersonBox.Text = "";
            };
            ManualFaceRecentPeoplePanel.Children.Add(button);
        }
    }

    private void OnManualFacePointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDrawingManualFace) return;
        _isDrawingManualFace = false;
        ManualFaceOverlay.ReleasePointerCapture(e.Pointer);
        if (_isDrawingFuseRegion) DrawFuseRegionDraft();
        else ManualFaceRectangle.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    /// <summary>Highlights <paramref name="region"/> over the currently displayed image
    /// (only if this viewer is the surface currently on screen for that image — the caller
    /// is responsible for that check). Pass null to clear.</summary>
    public void SetFaceHighlight(FaceRegion? region)
    {
        if (region is null ||
            FaceHighlightOverlay.ActualWidth <= 0 ||
            FaceHighlightOverlay.ActualHeight <= 0)
        {
            FaceHighlightRectangle.Visibility = Visibility.Collapsed;
            return;
        }

        var width = FaceHighlightOverlay.ActualWidth;
        var height = FaceHighlightOverlay.ActualHeight;
        Canvas.SetLeft(FaceHighlightRectangle, region.X * width);
        Canvas.SetTop(FaceHighlightRectangle, region.Y * height);
        FaceHighlightRectangle.Width = region.Width * width;
        FaceHighlightRectangle.Height = region.Height * height;
        FaceHighlightRectangle.Visibility = Visibility.Visible;
    }

    private void SetManualFaceRectangle(Point first, Point second)
    {
        var left = Math.Clamp(Math.Min(first.X, second.X), 0, ManualFaceOverlay.ActualWidth);
        var top = Math.Clamp(Math.Min(first.Y, second.Y), 0, ManualFaceOverlay.ActualHeight);
        var right = Math.Clamp(Math.Max(first.X, second.X), 0, ManualFaceOverlay.ActualWidth);
        var bottom = Math.Clamp(Math.Max(first.Y, second.Y), 0, ManualFaceOverlay.ActualHeight);
        Canvas.SetLeft(ManualFaceRectangle, left);
        Canvas.SetTop(ManualFaceRectangle, top);
        ManualFaceRectangle.Width = right - left;
        ManualFaceRectangle.Height = bottom - top;
    }

    private PhotoFuseArea ReadSelectionArea() =>
        ManualFaceOverlay.ActualWidth > 0 && ManualFaceOverlay.ActualHeight > 0
            ? new(Canvas.GetLeft(ManualFaceRectangle) / ManualFaceOverlay.ActualWidth,
                Canvas.GetTop(ManualFaceRectangle) / ManualFaceOverlay.ActualHeight,
                ManualFaceRectangle.Width / ManualFaceOverlay.ActualWidth,
                ManualFaceRectangle.Height / ManualFaceOverlay.ActualHeight)
            : default;

    private async void OnSaveManualFaceTagClick(object sender, RoutedEventArgs e)
    {
        var entry = ViewModel?.CurrentEntry;
        if (entry is null || ManualFaceOverlay.ActualWidth <= 0 || ManualFaceOverlay.ActualHeight <= 0)
            return;

        var existingPerson = ManualFacePersonCombo.SelectedItem as Person;
        var name = ManualFaceNewPersonBox.Text.Trim();
        if (existingPerson is null && name.Length == 0)
        {
            ManualFaceNewPersonBox.Focus(FocusState.Programmatic);
            return;
        }

        SaveManualFaceTagButton.IsEnabled = false;
        try
        {
            var area = ReadSelectionArea();
            var region = new FaceRegion { X = area.X, Y = area.Y, Width = area.Width, Height = area.Height };
            var personName = existingPerson?.Name ?? name;
            await App.ViewModel.AddManualFaceAsync(
                entry,
                region,
                existingPerson?.Id,
                personName);
            ExitManualFaceTagging();
        }
        catch (Exception exception)
        {
            App.ViewModel.StatusText = $"Could not add people tag: {exception.Message}";
        }
        finally
        {
            SaveManualFaceTagButton.IsEnabled = true;
        }
    }

    private void OnCancelManualFaceTagClick(object sender, RoutedEventArgs e) =>
        ExitManualFaceTagging();

    private void OnManualFaceTagFlyoutClosed(object sender, object e)
    {
        if (_isManualFaceTagging && !_isDrawingManualFace)
            ManualFaceRectangle.Visibility = Visibility.Collapsed;
    }

    private void OnRedEyePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isRedEyeRemoving || !e.GetCurrentPoint(RedEyeOverlay).Properties.IsLeftButtonPressed)
            return;
        _isDrawingRedEye = true;
        _redEyeStart = e.GetCurrentPoint(RedEyeOverlay).Position;
        SetRedEyeRectangle(_redEyeStart, _redEyeStart);
        RedEyeRectangle.Visibility = Visibility.Visible;
        RedEyeOverlay.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnRedEyePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDrawingRedEye) return;
        SetRedEyeRectangle(_redEyeStart, e.GetCurrentPoint(RedEyeOverlay).Position);
        e.Handled = true;
    }

    private void OnRedEyePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDrawingRedEye) return;
        _isDrawingRedEye = false;
        RedEyeOverlay.ReleasePointerCapture(e.Pointer);
        var end = e.GetCurrentPoint(RedEyeOverlay).Position;
        SetRedEyeRectangle(_redEyeStart, end);

        var zoom = _zoomPan?.ZoomFactor ?? 1f;
        var left = (int)Math.Floor(Math.Min(_redEyeStart.X, end.X) / zoom);
        var top = (int)Math.Floor(Math.Min(_redEyeStart.Y, end.Y) / zoom);
        var right = (int)Math.Ceiling(Math.Max(_redEyeStart.X, end.X) / zoom);
        var bottom = (int)Math.Ceiling(Math.Max(_redEyeStart.Y, end.Y) / zoom);
        if (right - left >= 4 && bottom - top >= 4)
            RedEyeSelectionCompleted?.Invoke(this,
                new RedEyeBounds(left, top, right - left, bottom - top));
        else
            RedEyeRectangle.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    private void OnRedEyePointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDrawingRedEye) return;
        RedEyeOverlay.ReleasePointerCapture(e.Pointer);
        _isDrawingRedEye = false;
        RedEyeRectangle.Visibility = Visibility.Collapsed;
    }

    private void SetRedEyeRectangle(Point start, Point end)
    {
        var left = Math.Min(start.X, end.X);
        var top = Math.Min(start.Y, end.Y);
        RedEyeRectangle.Width = Math.Abs(end.X - start.X);
        RedEyeRectangle.Height = Math.Abs(end.Y - start.Y);
        Canvas.SetLeft(RedEyeRectangle, left);
        Canvas.SetTop(RedEyeRectangle, top);
    }
}
