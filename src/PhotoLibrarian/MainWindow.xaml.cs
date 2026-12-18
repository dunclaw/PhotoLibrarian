// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Input;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Services;
using PhotoLibrarian.ViewModels;
using PhotoLibrarian.Views;
using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Windows.Graphics.Printing;

namespace PhotoLibrarian;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel => App.ViewModel;

    private CropAspectRatio _pendingAspect = CropAspectRatio.Free;
    private bool _isClosing;
    private Control? _editHistoryFocus;
    private Control? _surfaceReturnFocus;
    private SlideshowWindow? _slideshow;
    private Control? _slideshowReturnFocus;
    private double _slideshowIntervalSeconds = 5;
    private Core.Models.SlideshowTheme _slideshowTheme = Core.Models.SlideshowTheme.Contemporary;
    private PhotoPrintSession? _printSession;
    private bool _photoFuseOpen;
    private bool _photoFuseFinishing;
    private OverlaySurface ActiveSurface { get; set; } = OverlaySurface.Library;

    private async void OnPhotoFuseClick(object? sender, EventArgs args)
    {
        if (_photoFuseFinishing) return;
        if (ViewModel.PhotoFuse.IsActive)
        {
            await FinishPhotoFuseAsync();
            return;
        }
        if (_photoFuseOpen || ViewModel.ImageViewer.IsApplyingEffect || !CanPrintPhotos() ||
            ViewModel.ImageViewer.CurrentEntry is not { MediaType: MediaType.Image } basis) return;
        await StartPhotoFuseAsync(basis);
    }

    private async void OnSelectedPhotoFuseRequested(object? sender, PhotoFuseSelection selection)
    {
        if (_photoFuseFinishing || !CanPrintPhotos() || !CanOpenSelectedPhotoFuse())
        {
            ViewModel.StatusText = PhotoFuseStrings.Get("FuseSelectedStartUnavailable");
            return;
        }
        if (PhotoFuseViewModel.GetSelectedSourceRejection(selection.Basis) is { } rejection)
        {
            ViewModel.StatusText = rejection;
            return;
        }
        await StartPhotoFuseAsync(selection.Basis, selection);
    }

    private bool CanOpenSelectedPhotoFuse() =>
        ActiveSurface == OverlaySurface.Library && !ViewModel.ImageViewer.IsOpen && !ViewModel.EditHistory.IsBusy;

    private async Task StartPhotoFuseAsync(ImageEntry basis, PhotoFuseSelection? selection = null)
    {
        _photoFuseOpen = true;
        TopRibbon.PhotoFuseButtonEnabled(false);
        try
        {
            await ViewModel.PauseRecognitionForPhotoFuseAsync();
            if (_isClosing || !_photoFuseOpen) return;
            if (selection is not null)
            {
                var viewerImages = ViewModel.ImageGrid.GetViewerImages();
                var (liveBasis, rejection) = CanOpenSelectedPhotoFuse()
                    ? selection.ResolveViewerBasis(viewerImages)
                    : (null, PhotoFuseStrings.Get("FuseSelectedStartUnavailable"));
                if (liveBasis is null)
                {
                    _photoFuseOpen = false;
                    ViewModel.ResumeRecognitionAfterPhotoFuse();
                    ViewModel.StatusText = rejection ?? PhotoFuseStrings.Get("FuseSelectedStartUnavailable");
                    return;
                }
                ViewModel.ImageViewer.OpenImage(liveBasis, viewerImages);
            }
            ViewModel.ImageViewer.IsPhotoFuseActive = true;
            ViewModel.ImageViewer.IsInformationPaneVisible = true;
            ViewModel.MetadataPanel.IncludeUnnamedFaces = true;
            ViewerOverlay.SetPhotoFuseWorkspace(ViewModel.PhotoFuse);
            TopRibbon.SetPhotoFuseMode(true);
            var preparing = selection is null ? ViewModel.PhotoFuse.StartAsync(basis) : ViewModel.PhotoFuse.StartAsync(selection);
            TopRibbon.PhotoFuseButtonEnabled(true);
            await preparing;
            if (ViewModel.PhotoFuse.IsActive)
                await ViewModel.MetadataPanel.ReloadPeopleTagsAsync();
        }
        catch (Exception ex)
        {
            await FinishPhotoFuseAsync();
            ViewModel.StatusText = PhotoFuseStrings.Format("FuseStartFailed", ex.Message);
        }
        finally { TopRibbon.PhotoFuseButtonEnabled(true); }
    }

    private async Task FinishPhotoFuseAsync(bool discard = false)
    {
        if (_photoFuseFinishing) return;
        _photoFuseFinishing = true;
        string? saved = null;
        try
        {
            if (discard) await ViewModel.PhotoFuse.DiscardAsync();
            else saved = await ViewModel.PhotoFuse.FinishAsync();
            if (ViewModel.PhotoFuse.IsActive)
            {
                ViewModel.StatusText = ViewModel.PhotoFuse.Status;
                return;
            }
            ViewModel.ImageViewer.IsPhotoFuseActive = false;
            ViewerOverlay.SetPhotoFuseWorkspace(null);
            TopRibbon.SetPhotoFuseMode(false);
            ViewModel.MetadataPanel.IncludeUnnamedFaces = false;
            _photoFuseOpen = false;
            ViewModel.ResumeRecognitionAfterPhotoFuse();
            if (saved is not null)
            {
                await ViewModel.RevealPhotoFuseCopyAsync(saved);
                var copy = ViewModel.ImageGrid.GetViewerImages().FirstOrDefault(image =>
                    string.Equals(image.FilePath, saved, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("The saved Photo Fuse copy could not be opened in the viewer.");
                ViewModel.ImageViewer.OpenImage(copy, ViewModel.ImageGrid.GetViewerImages());
                ViewModel.StatusText = PhotoFuseStrings.Format("FuseSaved", saved);
            }
            else ViewModel.StatusText = PhotoFuseStrings.Get("FuseClosed");
            await ViewModel.MetadataPanel.ReloadPeopleTagsAsync();
        }
        catch (Exception ex)
        {
            // A failed save stays in the workspace with the accepted choices intact.
            ViewModel.PhotoFuse.Status = saved is null
                ? PhotoFuseStrings.Format("FuseSaveFailed", ex.Message)
                : PhotoFuseStrings.Format("FuseIndexFailed", saved, ex.Message);
            ViewModel.StatusText = ViewModel.PhotoFuse.Status;
        }
        finally { _photoFuseFinishing = false; }
    }

    private async void OnAppWindowClosing(Microsoft.UI.Windowing.AppWindow sender,
        Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (ViewModel.Settings.IsIndexBackupActive || ViewModel.Settings.CheckLibraryIndexCommand.IsRunning)
        {
            args.Cancel = true;
            if (!ViewModel.Settings.IsOpen)
                ViewModel.Settings.OpenCommand.Execute(null);
            ViewModel.Settings.CancelIndexMaintenanceCommand.Execute(null);
            return;
        }

        if (VideoEdit is { } edit)
        {
            args.Cancel = true;
            if (_videoEditExitInProgress || _videoSoundtrackPickerOpen) return;
            if (await edit.TryLeaveAsync(closingApp: true) && VideoEdit is null)
                Close();
            return;
        }

        if (!_photoFuseOpen) return;
        args.Cancel = true;
        if (_photoFuseFinishing) return;
        await FinishPhotoFuseAsync();
        if (!_photoFuseOpen) Close();
    }
    private RemovableVolumeMonitor? _removableVolumeMonitor;
    private readonly Queue<string> _detectedDeviceRoots = new();
    private string? _pendingDetectedDeviceRoot;

    private async void OnPrintPhotosClicked(object sender, RoutedEventArgs e)
    {
        if (CanPrintPhotos()) await PrintSelectedPhotosAsync();
    }

    private async void OnPrintPhotosInvoked(
        KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!CanPrintPhotos()) return;
        args.Handled = true;
        await PrintSelectedPhotosAsync();
    }

    private bool CanPrintPhotos() =>
        !(IsComparisonOpen || _isClosing || _photoFuseOpen || ViewModel.Settings.IsOpen || ViewModel.PeopleReview.IsOpen ||
          ViewModel.DuplicateReview.IsOpen || ViewModel.ImageEditor.IsOpen ||
          ViewerOverlay.IsCropping || ViewerOverlay.IsStraightening ||
          ViewerOverlay.IsRedEyeRemoving || ViewerOverlay.IsManualFaceTagging);

    private async Task PrintSelectedPhotosAsync()
    {
        if (_printSession is not null)
        {
            ViewModel.StatusText = PhotoPrintStrings.Get("PrintAlreadyOpen");
            return;
        }

        var photos = GetPhotosForPrinting();
        if (photos.Count == 0)
        {
            await ShowPrintErrorAsync(PhotoPrintStrings.Get("PrintSelectionRequired"));
            return;
        }

        var unsupported = photos
            .Where(photo => photo.MediaType != Core.Models.MediaType.Image ||
                !PhotoPrintImageDecoder.IsSupported(photo.FilePath))
            .ToList();
        if (unsupported.Count > 0)
        {
            var rawSelected = unsupported.Any(photo => RawToneMappingService.IsRaw(photo.FilePath));
            var details = rawSelected
                ? PhotoPrintStrings.Get("PrintRawUnsupported")
                : PhotoPrintStrings.Get("PrintUnsupportedFormats");
            var filenames = string.Join(Environment.NewLine, unsupported.Select(photo => photo.FileName));
            await ShowPrintErrorAsync($"{details}{Environment.NewLine}{filenames}");
            return;
        }

        if (!PrintManager.IsSupported())
        {
            await ShowPrintErrorAsync(PhotoPrintStrings.Get("PrintNotSupported"));
            return;
        }

        try
        {
            var options = await new PhotoPrintOptionsDialog(this, photos).ShowAsync(CancellationToken.None);
            if (options is null) return;

            var session = new PhotoPrintSession(this, photos, options.Value.Layout, options.Value.Placement);
            session.Error += OnPrintError;
            session.Completed += OnPrintCompleted;
            _printSession = session;
            var shown = await session.ShowPrintUiAsync();
            if (!shown)
            {
                session.Dispose();
                _printSession = null;
                await ShowPrintErrorAsync(PhotoPrintStrings.Get("PrintUiUnavailable"));
            }
        }
        catch (Exception exception)
        {
            _printSession?.Dispose();
            _printSession = null;
            await ShowPrintErrorAsync(PhotoPrintStrings.Format("PrintFailed", exception.Message));
        }
    }

    private IReadOnlyList<Core.Models.ImageEntry> GetPhotosForPrinting()
    {
        var grid = ViewModel.ImageGrid;
        IReadOnlyList<Core.Models.ImageEntry> selected;
        if (grid.SelectedImages.Count > 0)
        {
            selected = grid.SelectedImages.Select(image => image.Entry).ToList();
        }
        else if (ViewModel.ImageViewer.IsOpen && ViewModel.ImageViewer.CurrentEntry is { } current)
        {
            selected = [current];
        }
        else if (grid.SelectedImage is { } selectedImage)
        {
            selected = [selectedImage.Entry];
        }
        else
        {
            selected = [];
        }

        return PhotoPrintLayoutService.OrderSelection(
            grid.DisplayedEntries,
            selected,
            photo => photo.FilePath);
    }

    private async Task ShowPrintErrorAsync(string message) =>
        await DialogService.Instance.ErrorAsync(
            AppRoot,
            PhotoPrintStrings.Get("PrintErrorTitle"),
            message,
            PhotoPrintStrings.Get("PrintClose"));

    private void OnPrintError(object? sender, string message)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_isClosing) return;
            await ShowPrintErrorAsync(PhotoPrintStrings.Format("PrintFailed", message));
        });
    }

    private void OnPrintCompleted(object? sender, PrintTaskCompletion completion)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (sender is PhotoPrintSession session)
            {
                session.Error -= OnPrintError;
                session.Completed -= OnPrintCompleted;
                session.Dispose();
                if (ReferenceEquals(_printSession, session))
                    _printSession = null;
            }

            ViewModel.StatusText = completion == PrintTaskCompletion.Submitted
                ? PhotoPrintStrings.Get("PrintSubmitted")
                : PhotoPrintStrings.Get("PrintCanceled");
        });
    }

    private void OnSlideshowInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (CanStartSlideshow())
        {
            args.Handled = true;
            StartSlideshow(null);
        }
    }

    private bool CanStartSlideshow() =>
        !(IsComparisonOpen || _isClosing || _photoFuseOpen || ViewModel.Settings.IsOpen || ViewModel.PeopleReview.IsOpen ||
          ViewModel.DuplicateReview.IsOpen ||
          ViewModel.ImageEditor.IsOpen || ViewerOverlay.IsCropping ||
          ViewerOverlay.IsStraightening || ViewerOverlay.IsRedEyeRemoving ||
          ViewerOverlay.IsManualFaceTagging);

    /// <summary>Opens the slideshow. In the viewer it plays the viewer's photos from the photo on
    /// screen; in the grid it uses <paramref name="gridSelection"/> (or the grid's selection).</summary>
    private void StartSlideshow(IReadOnlyList<Core.Models.ImageEntry>? gridSelection)
    {
        if (!CanStartSlideshow()) return;
        if (_slideshow is not null)
        {
            _slideshow.Activate();
            return;
        }

        Core.Models.SlideshowSequence sequence;
        var viewer = ViewModel.ImageViewer;
        var grid = ViewModel.ImageGrid;
        var displayed = grid.DisplayedEntries;
        if (viewer.IsOpen && viewer.CurrentEntry is { } current)
        {
            var source = displayed.Any(entry =>
                string.Equals(entry.FilePath, current.FilePath, StringComparison.OrdinalIgnoreCase))
                ? displayed
                : viewer.Images;
            sequence = new Core.Models.SlideshowSequence(source, [], current.FilePath);
        }
        else
        {
            IEnumerable<Core.Models.ImageEntry> selection = gridSelection
                ?? (grid.SelectedImages.Count > 0
                    ? grid.SelectedImages.Select(image => image.Entry)
                    : grid.SelectedImage is { } selected ? [selected.Entry] : []);
            sequence = new Core.Models.SlideshowSequence(displayed, selection);
        }
        if (sequence.Count == 0)
        {
            ViewModel.StatusText = "No photos available for a slideshow in the current selection or filtered set.";
            return;
        }

        ViewerOverlay.PauseVideo();
        _slideshowReturnFocus = FocusManager.GetFocusedElement(AppRoot.XamlRoot) as Control;
        _slideshow = new SlideshowWindow(sequence, _slideshowIntervalSeconds, _slideshowTheme);
        _slideshow.Closed += OnSlideshowClosed;
        _slideshow.Activate();
    }

    private void OnSlideshowClosed(object sender, WindowEventArgs args)
    {
        if (_slideshow is null) return;
        _slideshowIntervalSeconds = _slideshow.ViewModel.IntervalSeconds;
        _slideshowTheme = _slideshow.ViewModel.Theme;
        TopRibbon.SetSlideshowTheme(_slideshowTheme);
        _slideshow.Closed -= OnSlideshowClosed;
        _slideshow = null;
        if (!_isClosing)
        {
            Activate();
            _slideshowReturnFocus?.Focus(FocusState.Programmatic);
        }
        _slideshowReturnFocus = null;
    }

    public async Task RefreshMetadataTreesAsync()
    {
        await FolderNavPanel.RefreshMetadataTreesAsync();
        await ImageGridPanel.RefreshPeopleAsync();
    }

    private async void LibrarySearchBox_TextChanged(
        AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            await ViewModel.Search.UpdateSuggestionsAsync(sender.Text);
    }

    private async void LibrarySearchBox_QuerySubmitted(
        AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) =>
        await ViewModel.Search.SubmitAsync(args.QueryText);

    internal void ShowAllPhotos(bool onlyIfNoSelection = false) =>
        FolderNavPanel.ShowAllPhotos(onlyIfNoSelection);

    internal bool FocusLibrarySearch(FocusState focusState) =>
        LibrarySearchBox.Focus(focusState);

    internal async Task ClearGridSearchAndFiltersAsync()
    {
        if (ViewModel.ImageGrid.HasAppliedSearch)
            LibrarySearchBox.Text = "";
        await ViewModel.Search.SubmitAsync("", clearRefinement: true);
        if (ViewModel.ImageGrid.LibraryState == LibraryGridState.SelectFolder)
            ShowAllPhotos();
    }

    public async Task RefreshPeopleFiltersAsync()
    {
        await FolderNavPanel.RefreshPeopleTreeAsync();
        await ImageGridPanel.RefreshPeopleAsync();
    }

    public Task RefreshTagsTreeAsync() =>
        FolderNavPanel.RefreshTagsTreeAsync();

    public void BeginManualFaceTagging()
    {
        ViewerOverlay.EnterManualFaceTagging();
        UpdateHistoryControls();
    }

    public void CancelManualFaceTagging()
    {
        ViewerOverlay.ExitManualFaceTagging();
        UpdateHistoryControls();
    }

    /// <summary>Forwards a hovered people-tag row to whichever surface is showing that image
    /// (the full viewer if it's open on that entry, and/or the grid thumbnail).</summary>
    public void SetHoveredFace(Core.Models.ImageEntry? entry, Core.Models.FaceRegion? region)
    {
        ViewerOverlay.SetFaceHighlight(
            entry != null && ViewModel.ImageViewer.CurrentEntry?.Id == entry.Id ? region : null);

        var thumbnail = entry is null
            ? null
            : ViewModel.ImageGrid.Images.FirstOrDefault(image => image.Entry.Id == entry.Id);
        ImageGridPanel.SetFaceHighlight(thumbnail, thumbnail is null ? null : region);
    }

    /// <summary>Repaints the left-panel "Flagged" node (count changes after flag edits).</summary>
    public void RefreshFlagTree()
    {
        FolderNavPanel.RefreshFlagTree();
    }

    public MainWindow()
    {
        this.InitializeComponent();
        AppRoot.AddHandler(
            UIElement.PointerMovedEvent,
            new PointerEventHandler(OnUserPointerActivity),
            true);
        AppRoot.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnUserPointerActivity),
            true);
        AppRoot.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnUserPointerPressed),
            true);
        AppRoot.AddHandler(
            UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(OnUserPointerActivity),
            true);
        AppRoot.AddHandler(
            UIElement.KeyDownEvent,
            new KeyEventHandler(OnUserKeyActivity),
            true);
        AppRoot.AddHandler(
            UIElement.KeyDownEvent,
            new KeyEventHandler(OnAppRootKeyDown),
            true);

        var appWindow = this.AppWindow;
        appWindow.Closing += OnAppWindowClosing;
        appWindow.Resize(new Windows.Graphics.SizeInt32(1600, 900));
        appWindow.Title = "PhotoLibrarian";

        // Set the window icon (title bar + taskbar)
        try
        {
            var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "PhotoLibrarian.ico");
            if (System.IO.File.Exists(iconPath))
            {
                appWindow.SetIcon(iconPath);
            }
        }
        catch { /* Icon is cosmetic — never block startup */ }

        // Bind status bar to ViewModel
        ViewModel.PropertyChanged += OnMainViewModelPropertyChanged;
        ViewModel.StatusAnnouncementRequested += OnStatusAnnouncementRequested;
        ViewModel.PeopleReview.PropertyChanged += OnPeopleReviewPropertyChanged;
        ViewModel.DuplicateReview.PropertyChanged += OnDuplicateReviewPropertyChanged;
        ViewModel.ImageViewer.PropertyChanged += OnImageViewerPropertyChanged;
        ViewModel.ImageEditor.PropertyChanged += OnImageEditorPropertyChanged;
        ViewModel.Settings.PropertyChanged += OnSettingsPropertyChanged;
        MetadataWriterService.SidecarFallback += OnMetadataSidecarFallback;


        // Top-ribbon events
        TopRibbon.CropClicked += OnRibbonCropClicked;
        TopRibbon.PhotoFuseClicked += OnPhotoFuseClick;
        ViewerOverlay.PhotoFuseExitRequested += OnPhotoFuseClick;
        ViewerOverlay.PhotoFuseDiscardRequested += async (_, _) => await FinishPhotoFuseAsync(discard: true);
        ViewerOverlay.VideoEditCancelRequested += OnVideoEditEscape;
        TopRibbon.VideoEditOptionsChanged += OnVideoEditOptionsChanged;
        TopRibbon.VideoSoundtrackPickerClicked += OnVideoSoundtrackPickerClicked;
        TopRibbon.VideoEditPrepareClicked += OnVideoEditPrepareClicked;
        TopRibbon.VideoEditExportClicked += OnVideoEditExportClicked;
        TopRibbon.VideoEditCancelClicked += OnVideoEditCancelClicked;
        TopRibbon.VideoEditStatusChanged += (_, status) => ViewModel.StatusText = status;
        TopRibbon.MakeCopyClicked += OnRibbonMakeCopyClicked;
        TopRibbon.StraightenClicked += OnRibbonStraightenClicked;
        TopRibbon.SlideshowClicked += (_, _) => StartSlideshow(null);
        TopRibbon.SlideshowThemeChanged += (_, theme) => _slideshowTheme = theme;
        ImageGridPanel.SlideshowRequested += (_, selection) => StartSlideshow(selection);
        ImageGridPanel.SelectedPhotoFuseRequested += OnSelectedPhotoFuseRequested;
        ViewerOverlay.PhotoContextMenuOpening += ImageGridPanel.PopulateViewerContextMenu;
        ImageGridPanel.VideoContextCommands = GetVideoContextCommands;
        ImageGridPanel.InvokeVideoContextCommandAsync = InvokeVideoContextCommandAsync;
        ImageGridPanel.PeopleReviewRequested += OnPeopleReviewClick;
        ImageGridPanel.DuplicateReviewRequested += OnDuplicateReviewClick;
        ImageGridPanel.ImportRequested += OnImportRequested;
        ImageGridPanel.ComparisonRequested += OnComparisonRequested;
        TopRibbon.AdjustClicked += OnRibbonAdjustClicked;
        TopRibbon.EffectsClicked += OnRibbonEffectsClicked;
        TopRibbon.QuickEditClicked += OnRibbonQuickEditClicked;
        TopRibbon.UndoClicked += OnRibbonUndoClicked;
        TopRibbon.RedoClicked += OnRibbonRedoClicked;
        EditorOverlay.UndoClicked += OnRibbonUndoClicked;
        EditorOverlay.RedoClicked += OnRibbonRedoClicked;
        ViewModel.EditHistory.Changed += OnEditHistoryChanged;
        UpdateHistoryControls();
        TopRibbon.RetouchClicked += OnRibbonRetouchClicked;
        TopRibbon.RedEyeClicked += OnRibbonRedEyeClicked;
        TopRibbon.ApplyCropClicked += OnRibbonApplyCropClicked;
        TopRibbon.CancelCropClicked += OnRibbonCancelCropClicked;
        TopRibbon.CropAspectChanged += OnRibbonCropAspectChanged;
        TopRibbon.ApplyStraightenClicked += OnRibbonApplyStraightenClicked;
        TopRibbon.CancelStraightenClicked += OnRibbonCancelStraightenClicked;
        ViewerOverlay.CropApplyRequested += OnRibbonApplyCropClicked;
        ViewerOverlay.CropCancelRequested += OnRibbonCancelCropClicked;
        ViewerOverlay.StraightenApplyRequested += OnRibbonApplyStraightenClicked;
        ViewerOverlay.StraightenCancelRequested += OnRibbonCancelStraightenClicked;
        ViewerOverlay.RedEyeSelectionCompleted += OnRedEyeSelectionCompleted;
        ViewerOverlay.ManualFaceTaggingExited += (_, _) =>
        {
            ViewModel.OnManualFaceTaggingExited();
            UpdateHistoryControls();
        };

        // The grid sits underneath the full viewer; if it takes focus (double-click or a
        // selection sync), hand focus back so arrow keys navigate photos.
        ImageGridPanel.GotFocus += (_, _) =>
        {
            if (ViewModel.ImageViewer.IsOpen)
                DispatcherQueue.TryEnqueue(() => ViewerOverlay.FocusViewer());
        };
        AppRoot.PreviewKeyDown += OnAppRootPreviewKeyDown;
        UpdateSurfaceNavigation();

        // Cleanup on window close
        this.Closed += OnWindowClosed;
        _removableVolumeMonitor = new RemovableVolumeMonitor();
        _removableVolumeMonitor.DeviceInserted += OnRemovableDeviceInserted;
        _removableVolumeMonitor.ScanFailed += OnRemovableDeviceScanFailed;
        _removableVolumeMonitor.Start();
    }

    private void OnRemovableDeviceInserted(object? sender, string sourceRoot)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosing) return;
            _detectedDeviceRoots.Enqueue(sourceRoot);
            ShowNextDetectedDevice();
        });
    }

    private void OnRemovableDeviceScanFailed(object? sender, Exception exception)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isClosing)
                FeedbackService.Instance.Show(
                    ImportScanErrorInfoBar,
                    FeedbackSeverity.Error,
                    PhotoImportStrings.Format("PhotoImportDeviceScanFailed", exception.Message));
        });
    }

    private void ShowNextDetectedDevice()
    {
        if (_isClosing || _pendingDetectedDeviceRoot is not null ||
            _detectedDeviceRoots.Count == 0)
            return;

        _pendingDetectedDeviceRoot = _detectedDeviceRoots.Dequeue();
        FeedbackService.Instance.Show(
            ImportDeviceInfoBar,
            FeedbackSeverity.Informational,
            PhotoImportStrings.Format("PhotoImportDeviceInfoMessage", _pendingDetectedDeviceRoot));
    }

    private async void OnImportDetectedDeviceClick(object sender, RoutedEventArgs e)
    {
        var sourceRoot = _pendingDetectedDeviceRoot;
        _pendingDetectedDeviceRoot = null;
        FeedbackService.Instance.Dismiss(ImportDeviceInfoBar);
        try
        {
            if (sourceRoot is not null)
                await ShowPhotoImportDialogAsync(sourceRoot);
        }
        finally
        {
            ShowNextDetectedDevice();
        }
    }

    private async void OnImportRequested(object sender, RoutedEventArgs e) =>
        await ShowPhotoImportDialogAsync();

    private async Task ShowPhotoImportDialogAsync(string? sourceRoot = null)
    {
        try
        {
            await RunPhotoImportDialogAsync(sourceRoot);
        }
        catch (Exception exception)
        {
            if (!_isClosing)
                FeedbackService.Instance.Show(
                    ImportErrorInfoBar,
                    FeedbackSeverity.Error,
                    PhotoImportStrings.Format("PhotoImportWorkflowFailed", exception.Message));
        }
    }

    private async Task RunPhotoImportDialogAsync(string? sourceRoot)
    {
        var destinationRoot = ViewModel.FolderNav.RootFolders.FirstOrDefault()?.Path;
        var dialog = new PhotoImportDialog(ViewModel, sourceRoot, destinationRoot)
        {
            XamlRoot = AppRoot.XamlRoot
        };
        await dialog.ShowAsync();

        if (dialog.Outcome is not { } result ||
            !dialog.DeleteSourceRequested ||
            result.SuccessfulItems.Count == 0)
            return;

        var confirmation = await DialogService.Instance.ConfirmDestructiveAsync(
            AppRoot,
            PhotoImportStrings.Get("PhotoImportDeleteConfirmTitle"),
            PhotoImportStrings.Format(
                "PhotoImportDeleteConfirmContent",
                result.SuccessfulItems.Count),
            PhotoImportStrings.Get("PhotoImportDeleteConfirmButton"),
            PhotoImportStrings.Get("PhotoImportCancel"));
        if (confirmation != ContentDialogResult.Primary)
        {
            FeedbackService.Instance.Show(
                ImportStatusInfoBar,
                FeedbackSeverity.Informational,
                PhotoImportStrings.Get("PhotoImportDeleteCanceled"));
            return;
        }

        var progress = new Progress<PhotoImportProgress>(update =>
        {
            ViewModel.StatusText = PhotoImportStrings.Format(
                "PhotoImportDeleteProgress",
                update.CurrentFileName,
                update.FilesCompleted + 1,
                update.FilesTotal);
        });
        var deletionResults = await Task.Run(
            () => ViewModel.PhotoImport.DeleteVerifiedSourcesAsync(
                result.SuccessfulItems,
                progress));
        var deletedCount = deletionResults.Count(item => item.Deleted);
        var summary = PhotoImportStrings.Format(
            "PhotoImportDeleteSummary",
            deletedCount,
            deletionResults.Count);
        var errors = deletionResults
            .Where(item => !item.Deleted || item.Error is not null)
            .Select(item => PhotoImportStrings.Format(
                "PhotoImportDeleteResult",
                Path.GetFileName(item.SourcePath),
                item.Error ?? PhotoImportStrings.Get("PhotoImportUnverifiedSource")))
            .ToList();
        ViewModel.StatusText = summary;

        await DialogService.Instance.ErrorAsync(
            AppRoot,
            PhotoImportStrings.Get("PhotoImportDeleteResultTitle"),
            errors.Count == 0
                ? summary
                : $"{summary}{Environment.NewLine}{Environment.NewLine}{string.Join(Environment.NewLine, errors)}",
            PhotoImportStrings.Get("PhotoImportClose"));
    }

    private void OnMetadataSidecarFallback(object? sender, MetadataWriteFallbackEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosing) return;
            MetadataFallbackInfoBar.Message =
                $"The latest {e.PropertyName} edit could not be written into \"{e.ImagePath}\". " +
                $"It was saved to \"{e.SidecarPath}\" instead. Keep this sidecar with the image. " +
                $"Reason: {e.Reason}";
            MetadataFallbackInfoBar.IsOpen = true;
        });
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isClosing) return;

        if (e.PropertyName == nameof(ViewModel.StatusText))
            StatusBarText.Text = ViewModel.StatusText;
        if (e.PropertyName == nameof(ViewModel.IsIndexing))
            UpdateBackgroundProgress();
        if (e.PropertyName == nameof(ViewModel.IsFaceDetectionRunning))
            UpdateBackgroundProgress();
        if (e.PropertyName == nameof(ViewModel.IsAutoTaggingRunning))
            UpdateBackgroundProgress();
        if (e.PropertyName is nameof(ViewModel.ImageViewer))
            UpdateViewerVisibility();
        if (e.PropertyName is nameof(ViewModel.Settings))
            RefreshSettingsSurface();
    }

    private void OnStatusAnnouncementRequested(object? sender, EventArgs e)
    {
        if (!_isClosing && StatusBar.Visibility == Visibility.Visible)
            FeedbackService.Instance.AnnounceLiveRegion(StatusBarText);
    }

    private void OnPeopleReviewPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isClosing && e.PropertyName == nameof(ViewModel.PeopleReview.IsOpen))
        {
            UpdateSurfaceNavigation();
            if (!ViewModel.PeopleReview.IsOpen)
                _ = RefreshPeopleFiltersAsync();
        }
    }

    private void OnDuplicateReviewPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isClosing && e.PropertyName == nameof(ViewModel.DuplicateReview.IsOpen))
            UpdateSurfaceNavigation();
    }

    private void OnImageEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isClosing) return;
        UpdateHistoryControls();
        if (e.PropertyName == nameof(ImageEditorViewModel.Title))
            TopRibbon.SetContextLabel(ViewModel.ImageEditor.Title);
        if (e.PropertyName != nameof(ImageEditorViewModel.IsOpen)) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosing) return;
            UpdateSurfaceNavigation();
            UpdateRibbonVisibility();
        });
    }

    private void OnImageViewerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isClosing) return;
        if (e.PropertyName is nameof(ImageViewerViewModel.CurrentEntry) or nameof(ImageViewerViewModel.IsOpen))
            DispatcherQueue.TryEnqueue(async () =>
            {
                if (!_isClosing)
                    await UpdateVideoToolbarAsync();
            });

        if (e.PropertyName is nameof(ImageViewerViewModel.IsApplyingEffect) or nameof(ImageViewerViewModel.CurrentEntry))
            UpdateHistoryControls();

        if (e.PropertyName == nameof(ImageViewerViewModel.ShouldShowInformationPane))
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isClosing) UpdateInformationPaneVisibility();
            });

        if (e.PropertyName == nameof(ImageViewerViewModel.IsOpen))
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isClosing)
                {
                    UpdateSurfaceNavigation();
                    UpdateRibbonVisibility();
                }
            });
        if (e.PropertyName == nameof(ImageViewerViewModel.Title))
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isClosing)
                {
                    TopRibbon.SetContextLabel(ViewModel.ImageViewer.Title ?? "");
                    TopRibbon.SetVideoMode(ViewModel.ImageViewer.IsVideo);
                }
            });
        if (e.PropertyName == nameof(ImageViewerViewModel.IsVideo))
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isClosing)
                    TopRibbon.SetVideoMode(ViewModel.ImageViewer.IsVideo);
            });
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isClosing && e.PropertyName == nameof(ViewModel.Settings.IsOpen))
            RefreshSettingsSurface();
    }

    private void RefreshSettingsSurface()
    {
        UpdateSurfaceNavigation();
        if (ViewModel.Settings.IsOpen)
            SettingsPanel.Loaded += (s, args) => ViewModel.Settings.OpenCommand.Execute(null);
    }

    private void UpdateBackgroundProgress()
    {
        IndexingProgress.IsActive =
            ViewModel.IsIndexing ||
            ViewModel.IsFaceDetectionRunning ||
            ViewModel.IsAutoTaggingRunning;
    }

    private void OnUserPointerActivity(
        object sender,
        PointerRoutedEventArgs e) =>
        ViewModel.NotifyUserActivity();

    private void OnUserPointerPressed(
        object sender,
        PointerRoutedEventArgs e) =>
        ViewerOverlay.StopFocusGuard();

    /// <summary>
    /// While the full viewer is open, route its shortcuts to it even if keyboard focus is
    /// still on the (hidden) grid, so navigation works immediately after opening.
    /// </summary>
    private async void OnAppRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (ActiveSurface == OverlaySurface.Settings) return;

        // Let the slider handle its keys and Escape dismiss the flyout, not the edits.
        if (TopRibbon.IsVideoOptionsFlyoutOpen) return;
        if (ViewerOverlay.IsPhotoContextMenuOpen) return;
        if (VideoEdit is { IsResolving: true, IsExporting: false }) return;
        if (ActiveSurface == OverlaySurface.Viewer && VideoEdit is not null &&
            e.Key == Windows.System.VirtualKey.Escape)
        {
            if (e.Handled || HasNativeHistoryOrDialog(GetFocusedElement()) ||
                VisualTreeHelper.GetOpenPopupsForXamlRoot(AppRoot.XamlRoot).Any(popup => popup.Child is not ToolTip))
                return;
            e.Handled = true;
            OnVideoEditEscape(null, EventArgs.Empty);
            return;
        }
        if (IsComparisonOpen)
        {
            if (e.Key == Windows.System.VirtualKey.Escape)
            {
                e.Handled = true;
                _comparison?.Close();
            }
            return;
        }
        if (ViewModel.EditHistory.IsBusy)
        {
            e.Handled = true;
            return;
        }
        // Deliberate keyboard navigation must end the short opening-time focus recovery.
        if (e.Key == Windows.System.VirtualKey.Tab)
            ViewerOverlay.StopFocusGuard();
        var focus = Content?.XamlRoot is { } historyRoot
            ? FocusManager.GetFocusedElement(historyRoot) as DependencyObject : null;
        if (!e.Handled && TryGetEditorHistoryShortcut(e.Key, GetCurrentModifiers(),
                HasNativeHistoryOrDialog(focus), out var undo) && CanUseEditHistory())
        {
            e.Handled = true;
            await MoveEditHistoryAsync(undo);
            return;
        }
        if (ViewModel.ImageEditor.IsOpen && !ViewModel.Settings.IsOpen && !ViewModel.PeopleReview.IsOpen)
        {
            var editorFocus = GetFocusedElement();
            await EditorOverlay.HandleEditorKeyAsync(e, editorFocus);
            return;
        }

        var focused = GetFocusedElement();
        if (await HandlePhotoLibraryShortcutAsync(e, focused)) return;

        if (!ViewModel.ImageViewer.IsOpen
            || ViewModel.Settings.IsOpen
            || ViewModel.PeopleReview.IsOpen
            || EditorOverlay.Visibility == Visibility.Visible
            || ViewerOverlay.HasFocusWithin())
            return;

        if (IsInputOrDialogFocused(focused)
            || IsWithin(focused, FolderNavPanel)
            || IsWithin(focused, MetadataDetailPanel)
            || IsWithin(focused, TopRibbon))
            return;

        if (ViewerOverlay.HandleViewerKey(e.Key))
        {
            e.Handled = true;
            ViewerOverlay.FocusViewer();
        }
    }

    private void OnAppRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || e.Key != Windows.System.VirtualKey.Escape) return;

        switch (ActiveSurface)
        {
            case OverlaySurface.Settings when IsWithin(GetFocusedElement(), SettingsPanel):
                ViewModel.Settings.CloseCommand.Execute(null);
                e.Handled = true;
                break;
            case OverlaySurface.DuplicateReview:
                ViewModel.DuplicateReview.Close();
                e.Handled = true;
                break;
        }
    }

    internal static bool TryGetEditorHistoryShortcut(
        Windows.System.VirtualKey key,
        Windows.System.VirtualKeyModifiers modifiers,
        bool isInputFocused,
        out bool isUndo)
    {
        isUndo = false;
        if (isInputFocused)
            return false;
        if (key == Windows.System.VirtualKey.Z &&
            modifiers == (Windows.System.VirtualKeyModifiers.Control | Windows.System.VirtualKeyModifiers.Shift))
            return true;
        if (modifiers != Windows.System.VirtualKeyModifiers.Control) return false;

        if (key == Windows.System.VirtualKey.Z)
        {
            isUndo = true;
            return true;
        }

        return key == Windows.System.VirtualKey.Y;
    }

    private async Task<bool> HandlePhotoLibraryShortcutAsync(
        KeyRoutedEventArgs e,
        DependencyObject? focused)
    {
        if (e.Handled || !CanRunPhotoLibraryShortcut() || IsInputOrDialogFocused(focused))
            return false;

        var modifiers = GetCurrentModifiers();
        if (ViewModel.ImageViewer.IsOpen &&
            e.Key is Windows.System.VirtualKey.Number0 or Windows.System.VirtualKey.NumberPad0 &&
            modifiers == Windows.System.VirtualKeyModifiers.Control &&
            ViewerOverlay.HandleViewerKey(e.Key))
        {
            e.Handled = true;
            return true;
        }

        var grid = ViewModel.ImageGrid;
        bool hasSelection = grid.SelectedImages.Count > 0 || grid.SelectedImage is not null;
        if (TryGetRatingShortcut(e.Key, modifiers, out var rating))
        {
            if (!hasSelection) return false;
            e.Handled = true;
            await ViewModel.MetadataPanel.SetRatingFromShortcutAsync(rating);
            return true;
        }

        if (TryGetColorLabelShortcut(e.Key, modifiers, out var label))
        {
            if (!hasSelection) return false;
            e.Handled = true;
            await ViewModel.MetadataPanel.SetColorLabelFromShortcutAsync(label);
            return true;
        }

        if (modifiers == Windows.System.VirtualKeyModifiers.Control)
        {
            switch (e.Key)
            {
                case Windows.System.VirtualKey.R when hasSelection:
                    e.Handled = true;
                    await ImageGridPanel.RotateSelectedAsync(clockwise: true);
                    return true;
                case Windows.System.VirtualKey.L when hasSelection:
                    e.Handled = true;
                    await ImageGridPanel.RotateSelectedAsync(clockwise: false);
                    return true;
                case Windows.System.VirtualKey.T when hasSelection:
                    e.Handled = true;
                    if (ViewModel.ImageViewer.IsOpen &&
                        !ViewModel.ImageViewer.IsInformationPaneVisible)
                    {
                        ViewModel.ImageViewer.IsInformationPaneVisible = true;
                        DispatcherQueue.TryEnqueue(() => MetadataDetailPanel.FocusNewTagInput());
                    }
                    else
                    {
                        MetadataDetailPanel.FocusNewTagInput();
                    }
                    return true;
            }
        }
        else if (modifiers == Windows.System.VirtualKeyModifiers.None && hasSelection &&
            e.Key is Windows.System.VirtualKey.F2 or Windows.System.VirtualKey.Delete)
        {
            e.Handled = true;
            if (VideoEdit is { } edit)
            {
                ViewModel.ReportStatusOutcome(VideoEditStrings.Get(edit.IsExporting
                    ? "VideoEditWaitBeforeFileAction" : "VideoEditFinishBeforeFileAction"));
                return true;
            }

            if (e.Key == Windows.System.VirtualKey.F2)
                await ImageGridPanel.RenameSelectedAsync();
            else
                await ImageGridPanel.DeleteSelectedAsync();
            return true;
        }

        return false;
    }

    private bool CanRunPhotoLibraryShortcut() =>
        !_isClosing && !_photoFuseOpen && _slideshow is null &&
        !ViewModel.Settings.IsOpen && !ViewModel.PeopleReview.IsOpen &&
        !ViewModel.DuplicateReview.IsOpen && !ViewModel.ImageEditor.IsOpen &&
        !ViewerOverlay.IsCropping && !ViewerOverlay.IsStraightening &&
        !ViewerOverlay.IsRedEyeRemoving && !ViewerOverlay.IsManualFaceTagging;

    internal static bool TryGetRatingShortcut(
        Windows.System.VirtualKey key,
        Windows.System.VirtualKeyModifiers modifiers,
        out int rating)
    {
        rating = key switch
        {
            Windows.System.VirtualKey.Number0 or Windows.System.VirtualKey.NumberPad0 => 0,
            Windows.System.VirtualKey.Number1 or Windows.System.VirtualKey.NumberPad1 => 1,
            Windows.System.VirtualKey.Number2 or Windows.System.VirtualKey.NumberPad2 => 2,
            Windows.System.VirtualKey.Number3 or Windows.System.VirtualKey.NumberPad3 => 3,
            Windows.System.VirtualKey.Number4 or Windows.System.VirtualKey.NumberPad4 => 4,
            Windows.System.VirtualKey.Number5 or Windows.System.VirtualKey.NumberPad5 => 5,
            _ => -1
        };

        return rating >= 0 &&
            (modifiers == Windows.System.VirtualKeyModifiers.None ||
             (modifiers == Windows.System.VirtualKeyModifiers.Control && rating > 0));
    }

    internal static bool TryGetColorLabelShortcut(
        Windows.System.VirtualKey key,
        Windows.System.VirtualKeyModifiers modifiers,
        out string label)
    {
        label = key switch
        {
            Windows.System.VirtualKey.Number6 or Windows.System.VirtualKey.NumberPad6 => "Red",
            Windows.System.VirtualKey.Number7 or Windows.System.VirtualKey.NumberPad7 => "Yellow",
            Windows.System.VirtualKey.Number8 or Windows.System.VirtualKey.NumberPad8 => "Green",
            Windows.System.VirtualKey.Number9 or Windows.System.VirtualKey.NumberPad9 => "Blue",
            _ => ""
        };
        return modifiers == Windows.System.VirtualKeyModifiers.None && label.Length > 0;
    }

    private DependencyObject? GetFocusedElement() =>
        Content?.XamlRoot is { } root
            ? FocusManager.GetFocusedElement(root) as DependencyObject
            : null;

    private static bool IsInputOrDialogFocused(DependencyObject? focused)
    {
        for (var current = focused; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is TextBox or PasswordBox or AutoSuggestBox or ComboBox or
                NumberBox or RichEditBox or ContentDialog)
                return true;
        }
        return false;
    }

    private static Windows.System.VirtualKeyModifiers GetCurrentModifiers()
    {
        var modifiers = Windows.System.VirtualKeyModifiers.None;
        if (IsKeyDown(Windows.System.VirtualKey.Control))
            modifiers |= Windows.System.VirtualKeyModifiers.Control;
        if (IsKeyDown(Windows.System.VirtualKey.Shift))
            modifiers |= Windows.System.VirtualKeyModifiers.Shift;
        if (IsKeyDown(Windows.System.VirtualKey.Menu))
            modifiers |= Windows.System.VirtualKeyModifiers.Menu;
        if (IsKeyDown(Windows.System.VirtualKey.LeftWindows) ||
            IsKeyDown(Windows.System.VirtualKey.RightWindows))
            modifiers |= Windows.System.VirtualKeyModifiers.Windows;
        return modifiers;
    }

    private static bool IsKeyDown(Windows.System.VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) &
         Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

    internal static bool IsWithin(DependencyObject? element, DependencyObject ancestor)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor)) return true;
        }
        return false;
    }

    internal static bool HasNativeHistoryOrDialog(DependencyObject? element)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is TextBox or PasswordBox or AutoSuggestBox or RichEditBox or ContentDialog)
                return true;
        }
        return false;
    }

    private void OnUserKeyActivity(
        object sender,
        KeyRoutedEventArgs e) =>
        ViewModel.NotifyUserActivity();

    private async void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _isClosing = true;
        await ExitVideoEditAsync(restoreSource: false);
        _removableVolumeMonitor?.Dispose();
        _removableVolumeMonitor = null;
        FolderNavPanel.SaveState();
        _slideshow?.Close();
        _comparison?.Close();
        _printSession?.Dispose();
        _printSession = null;
        ViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
        ViewModel.StatusAnnouncementRequested -= OnStatusAnnouncementRequested;
        ViewModel.PeopleReview.PropertyChanged -= OnPeopleReviewPropertyChanged;
        ViewModel.DuplicateReview.PropertyChanged -= OnDuplicateReviewPropertyChanged;
        ViewModel.DuplicateReview.Close();
        ViewModel.ImageViewer.PropertyChanged -= OnImageViewerPropertyChanged;
        ViewModel.ImageEditor.PropertyChanged -= OnImageEditorPropertyChanged;
        ViewModel.EditHistory.Changed -= OnEditHistoryChanged;
        ViewModel.Settings.PropertyChanged -= OnSettingsPropertyChanged;
        MetadataWriterService.SidecarFallback -= OnMetadataSidecarFallback;
        ViewModel.ImageGrid.Cleanup();
        await ViewModel.CleanupAsync();
    }

    private GridLength _informationPaneWidth = new(300);
    private double _informationPaneMinWidth = 200;

    private void UpdateInformationPaneVisibility()
    {
        bool visible = ViewModel.ImageViewer.ShouldShowInformationPane;
        if (visible == (InformationPane.Visibility == Visibility.Visible)) return;

        if (!visible)
        {
            var focused = Content?.XamlRoot is { } root
                ? FocusManager.GetFocusedElement(root) as DependencyObject : null;
            if (IsWithin(focused, InformationPane) || IsWithin(focused, InformationPaneSplitter))
                ViewerOverlay.FocusViewer();
            _informationPaneWidth = InformationPaneColumn.Width;
            _informationPaneMinWidth = InformationPaneColumn.MinWidth;
            InformationPaneColumn.MinWidth = 0;
            InformationPaneColumn.Width = new GridLength(0);
        }
        else
        {
            InformationPaneColumn.Width = _informationPaneWidth;
            InformationPaneColumn.MinWidth = _informationPaneMinWidth;
        }
        InformationPane.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        InformationPaneSplitter.Visibility = InformationPane.Visibility;
    }

    private void UpdateViewerVisibility()
    {
        UpdateSurfaceNavigation();
        UpdateInformationPaneVisibility();
        UpdateRibbonVisibility();
    }

    private void UpdateSurfaceNavigation()
    {
        var previousSurface = ActiveSurface;
        var nextSurface = OverlayNavigationState.Resolve(
            IsComparisonOpen,
            ViewModel.DuplicateReview.IsOpen,
            ViewModel.PeopleReview.IsOpen,
            ViewModel.Settings.IsOpen,
            ViewModel.ImageEditor.IsOpen,
            ViewModel.ImageViewer.IsOpen);

        if (previousSurface == OverlaySurface.Library && nextSurface != OverlaySurface.Library)
            _surfaceReturnFocus = GetFocusedElement() as Control;

        ActiveSurface = nextSurface;
        var settingsActive = ActiveSurface == OverlaySurface.Settings;

        ViewerOverlay.Visibility = ViewModel.ImageViewer.IsOpen
            ? Visibility.Visible : Visibility.Collapsed;
        EditorOverlay.Visibility = ViewModel.ImageEditor.IsOpen && !settingsActive
            ? Visibility.Visible : Visibility.Collapsed;
        SettingsOverlay.Visibility = settingsActive
            ? Visibility.Visible : Visibility.Collapsed;
        PeopleReviewOverlay.Visibility = ViewModel.PeopleReview.IsOpen
            ? Visibility.Visible : Visibility.Collapsed;
        DuplicateReviewOverlay.Visibility = ViewModel.DuplicateReview.IsOpen
            ? Visibility.Visible : Visibility.Collapsed;
        ComparisonOverlay.Visibility = IsComparisonOpen
            ? Visibility.Visible : Visibility.Collapsed;

        var comparisonActive = ActiveSurface == OverlaySurface.Comparison;
        MainLayout.Visibility = comparisonActive || settingsActive ? Visibility.Collapsed : Visibility.Visible;
        FooterNotifications.Visibility = MainLayout.Visibility;
        StatusBar.Visibility = comparisonActive ? Visibility.Collapsed : Visibility.Visible;
        SettingsButton.Visibility = settingsActive ? Visibility.Collapsed : Visibility.Visible;
        FaceDetectionButton.Visibility = SettingsButton.Visibility;
        StatusBarText.TextWrapping = settingsActive ? TextWrapping.Wrap : TextWrapping.NoWrap;
        StatusBarText.MaxLines = settingsActive ? 2 : 0;
        if (comparisonActive || settingsActive)
            TopRibbon.Visibility = Visibility.Collapsed;
        else if (previousSurface is OverlaySurface.Comparison or OverlaySurface.Settings)
            UpdateRibbonVisibility();

        if (previousSurface != ActiveSurface)
            FocusSurface(ActiveSurface);
    }

    private void FocusSurface(OverlaySurface surface)
    {
        switch (surface)
        {
            case OverlaySurface.Library:
                var returnFocus = _surfaceReturnFocus;
                _surfaceReturnFocus = null;
                if (returnFocus?.Focus(FocusState.Programmatic) != true)
                    ImageGridPanel.FocusGrid();
                break;
            case OverlaySurface.Viewer:
                ViewerOverlay.FocusViewer();
                break;
            case OverlaySurface.Editor:
                ViewerOverlay.StopFocusGuard();
                EditorOverlay.FocusEditor();
                break;
            case OverlaySurface.Settings:
                ViewerOverlay.StopFocusGuard();
                SettingsPanel.FocusInitialControl();
                break;
            case OverlaySurface.PeopleReview:
                PeopleReviewPanel.FocusInitialControl();
                break;
            case OverlaySurface.DuplicateReview:
                DuplicateReviewPanel.FocusInitialControl();
                break;
            case OverlaySurface.Comparison:
                _comparison?.FocusWorkspace();
                break;
        }
    }

    private void UpdateRibbonVisibility()
    {
        TopRibbon.SetPhotoContext(ViewModel.ImageViewer.IsOpen, ViewModel.ImageEditor.IsOpen);
        if (IsComparisonOpen || ActiveSurface == OverlaySurface.Settings)
            TopRibbon.Visibility = Visibility.Collapsed;
        TopRibbon.SetContextLabel(ViewModel.ImageEditor.IsOpen ? ViewModel.ImageEditor.Title
            : ViewModel.ImageViewer.IsOpen ? ViewModel.ImageViewer.Title : "");
        if (!ViewModel.ImageViewer.IsOpen && ViewerOverlay.IsCropping)
        {
            ViewerOverlay.ExitCropMode();
            TopRibbon.ExitCropMode();
        }
        if (!ViewModel.ImageViewer.IsOpen && ViewerOverlay.IsStraightening)
        {
            ViewerOverlay.ExitStraightenMode();
            TopRibbon.ExitStraightenMode();
        }
        if (!ViewModel.ImageViewer.IsOpen && ViewerOverlay.IsRedEyeRemoving)
        {
            ViewerOverlay.ExitRedEyeMode();
            TopRibbon.ExitRedEyeMode();
        }
        UpdateHistoryControls();
    }

    private void OnRibbonCropClicked(object? sender, EventArgs e)
    {
        if (ViewModel.ImageViewer.IsVideo || ViewModel.ImageViewer.CurrentEntry is not { } entry) return;
        if (!CropService.IsSupported(entry.FilePath))
        {
            ViewModel.StatusText = ResourceStrings.Get("ViewerCropUnsupportedFormat");
            return;
        }
        if (ViewerOverlay.IsStraightening)
        {
            ViewerOverlay.ExitStraightenMode();
            TopRibbon.ExitStraightenMode();
        }
        ViewerOverlay.EnterCropMode();
        if (!ViewerOverlay.IsCropping) return;
        ViewerOverlay.CropOverlay.AspectRatio = _pendingAspect;
        TopRibbon.EnterCropMode();
        UpdateHistoryControls();
    }

    private async void OnRibbonMakeCopyClicked(object? sender, EventArgs e)
    {
        var entry = ViewModel.ImageViewer.CurrentEntry;
        if (entry is null || entry.MediaType != Core.Models.MediaType.Image) return;

        TopRibbon.IsEnabled = false;
        ViewModel.StatusText = ResourceStrings.Get("ViewerCopyCreating");
        try
        {
            await ViewModel.MakeCopyForEditingAsync(entry);
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = ResourceStrings.Format("ViewerCopyFailed", ex.Message);
        }
        finally
        {
            TopRibbon.IsEnabled = true;
        }
    }

    private void OnRibbonStraightenClicked(object? sender, EventArgs e)
    {
        var entry = ViewModel.ImageViewer.CurrentEntry;
        if (entry is null || ViewModel.ImageViewer.IsVideo) return;
        if (ViewerOverlay.CurrentImagePixelWidth == 0 || ViewerOverlay.CurrentImagePixelHeight == 0)
            return;
        if (!ImageEditRenderer.IsSupported(entry.FilePath))
        {
            ViewModel.StatusText =
                $"Editing not supported for {System.IO.Path.GetExtension(entry.FilePath)}";
            return;
        }

        if (ViewerOverlay.IsCropping)
        {
            ViewerOverlay.ExitCropMode();
            TopRibbon.ExitCropMode();
        }

        ViewerOverlay.EnterStraightenMode();
        TopRibbon.EnterStraightenMode();
        UpdateHistoryControls();
    }

    private async void OnRibbonAdjustClicked(object? sender, EventArgs e)
        => await OpenRasterEditorAsync(retouch: false);

    private async void OnRibbonRetouchClicked(object? sender, EventArgs e)
        => await OpenRasterEditorAsync(retouch: true);

    private async Task OpenRasterEditorAsync(bool retouch)
    {
        await OpenRibbonEditorAsync(retouch);
    }

    private async void OnRibbonEffectsClicked(object? sender, EventArgs e)
    {
        await ViewerOverlay.ShowEffectsAsync(TopRibbon.EffectsAnchor);
    }

    private async void OnRibbonQuickEditClicked(object? sender, ViewerQuickEdit action)
    {
        var entry = ViewModel.ImageViewer.CurrentEntry;
        if (!CanUseEditHistory() || ViewModel.ImageEditor.IsOpen ||
            entry?.MediaType != Core.Models.MediaType.Image ||
            !ImageEditRenderer.IsSupported(entry.FilePath)) return;
        var label = EditorEffectStrings.Get($"ViewerQuick{action}Label");
        ViewModel.StatusText = $"{label}...";
        var applied = await ViewModel.RunPhotoEditAsync(label, [entry.FilePath],
            copies => ViewerQuickEditService.PrepareAsync(copies[System.IO.Path.GetFullPath(entry.FilePath)], action));
        if (applied) ViewModel.StatusText = ResourceStrings.Format("ViewerQuickRecipeSaved", label, entry.FileName);
    }

    private async void OnRibbonUndoClicked(object? sender, EventArgs e) =>
        await MoveEditHistoryAsync(undo: true);

    private async void OnRibbonRedoClicked(object? sender, EventArgs e) =>
        await MoveEditHistoryAsync(undo: false);

    private bool CanUseEditHistory() =>
        !IsComparisonOpen && !_isClosing && !_photoFuseOpen && !ViewModel.Settings.IsOpen &&
        !ViewModel.PeopleReview.IsOpen && !ViewModel.DuplicateReview.IsOpen &&
        !ViewerOverlay.IsCropping && !ViewerOverlay.IsStraightening &&
        !ViewerOverlay.IsRedEyeRemoving && !ViewerOverlay.IsManualFaceTagging &&
        !ViewModel.ImageEditor.IsBusy && !ViewModel.EditHistory.IsBusy;

    private void OnEditHistoryChanged(object? sender, EventArgs e)
    {
        var enabled = !ViewModel.EditHistory.IsBusy;
        if (!enabled && Content?.XamlRoot is { } root)
        {
            var focused = FocusManager.GetFocusedElement(root) as Control;
            _editHistoryFocus = !HasNativeHistoryOrDialog(focused) && !IsWithin(focused, TopRibbon)
                ? focused : null;
        }
        ImageGridPanel.IsEnabled = enabled;
        MetadataDetailPanel.IsEnabled = enabled;
        FolderNavPanel.IsEnabled = enabled;
        ViewerOverlay.IsEnabled = enabled;
        LibrarySearchBox.IsEnabled = enabled;
        EditorOverlay.IsEnabled = enabled;
        UpdateHistoryControls();
        if (enabled && _editHistoryFocus is { } previous)
        {
            _editHistoryFocus = null;
            if (previous.IsEnabled && previous.Visibility == Visibility.Visible)
                previous.Focus(FocusState.Keyboard);
        }
    }

    private void UpdateHistoryControls()
    {
        var editor = ViewModel.ImageEditor;
        var preview = editor.HasPreviewHistory;
        var available = CanUseEditHistory();
        TopRibbon.SetQuickEditAvailability(available && !editor.IsOpen &&
            ViewModel.ImageViewer.CurrentEntry is { MediaType: Core.Models.MediaType.Image } entry &&
            ImageEditRenderer.IsSupported(entry.FilePath));
        var canUndo = available && (preview ? editor.CanUndo : ViewModel.EditHistory.CanUndo);
        var canRedo = available && (preview ? editor.CanRedo : ViewModel.EditHistory.CanRedo);
        TopRibbon.SetHistoryAvailability(canUndo, canRedo, ViewModel.EditHistory.IsBusy);
        var undoLabel = ViewModel.EditHistory.UndoLabel;
        var redoLabel = ViewModel.EditHistory.RedoLabel;
        if (preview)
        {
            undoLabel = editor.UndoHistory.Count > 0 ? $"Undo {editor.UndoHistory[0]}" : "Undo";
            redoLabel = editor.RedoHistory.Count > 0 ? $"Redo {editor.RedoHistory[0]}" : "Redo";
        }
        TopRibbon.SetHistoryLabels(undoLabel, redoLabel);
        EditorOverlay.SetHistoryAvailability(canUndo, canRedo, undoLabel, redoLabel);
    }

    private async Task MoveEditHistoryAsync(bool undo)
    {
        if (!CanUseEditHistory()) return;
        try
        {
            var editor = ViewModel.ImageEditor;
            if (editor.IsOpen)
            {
                editor.EndEdit();
                if (editor.HasPreviewHistory)
                {
                    if (undo && editor.CanUndo) editor.UndoSteps(1);
                    else if (!undo && editor.CanRedo) editor.RedoSteps(1);
                    return;
                }
            }
            var result = undo ? await ViewModel.EditHistory.UndoAsync() : await ViewModel.EditHistory.RedoAsync();
            if (result.Message is not null) ViewModel.StatusText = result.Message;
            if (result.Status == EditHistoryStatus.Applied && editor.IsOpen && editor.CurrentEntry is { } entry)
                await editor.OpenForEditAsync(entry);
        }
        catch (Exception exception)
        {
            ViewModel.StatusText = $"History action failed: {exception.Message}";
        }
        finally { UpdateHistoryControls(); }
    }

    private async Task<bool> OpenRibbonEditorAsync(bool retouch)
    {
        if (_photoFuseOpen) return false;
        if (ViewModel.ImageEditor.IsOpen) return !ViewModel.ImageEditor.IsBusy;
        var entry = ViewModel.ImageViewer.CurrentEntry;
        if (entry is null || ViewModel.ImageViewer.IsVideo) return false;
        if (retouch && !ImageEditRenderer.IsSupported(entry.FilePath))
        {
            ViewModel.StatusText = RawToneMappingService.IsRaw(entry.FilePath)
                ? "Export a JPEG or PNG derivative before retouching a RAW photo."
                : $"Retouch not supported for {System.IO.Path.GetExtension(entry.FilePath)}";
            return false;
        }
        if (!ImageEditRenderer.IsSupported(entry.FilePath) && !RawToneMappingService.IsRaw(entry.FilePath))
        {
            ViewModel.StatusText = $"Editing not supported for {System.IO.Path.GetExtension(entry.FilePath)}";
            return false;
        }

        if (ViewerOverlay.IsCropping)
        {
            ViewerOverlay.ExitCropMode();
            TopRibbon.ExitCropMode();
        }
        if (ViewerOverlay.IsStraightening)
        {
            ViewerOverlay.ExitStraightenMode();
            TopRibbon.ExitStraightenMode();
        }
        if (ViewerOverlay.IsRedEyeRemoving)
        {
            ViewerOverlay.ExitRedEyeMode();
            TopRibbon.ExitRedEyeMode();
        }

        try
        {
            ViewModel.ImageEditor.UpdateLibraryImages(ViewModel.ImageGrid.GetViewerImages());
            await ViewModel.ImageEditor.OpenForEditAsync(entry);
            EditorOverlay.SetRetouchWorkspace(retouch);
            return true;
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = $"Unable to open editor: {ex.Message}";
            return false;
        }
    }

    private void OnRibbonRedEyeClicked(object? sender, EventArgs e)
    {
        var entry = ViewModel.ImageViewer.CurrentEntry;
        if (entry is null || ViewModel.ImageViewer.IsVideo) return;
        if (!ImageEditRenderer.IsSupported(entry.FilePath))
        {
            ViewModel.StatusText =
                $"Editing not supported for {System.IO.Path.GetExtension(entry.FilePath)}";
            return;
        }

        if (ViewerOverlay.IsCropping) OnRibbonCancelCropClicked(sender, e);
        if (ViewerOverlay.IsStraightening) OnRibbonCancelStraightenClicked(sender, e);
        ViewerOverlay.EnterRedEyeMode();
        TopRibbon.EnterRedEyeMode();
        UpdateHistoryControls();
    }

    private async void OnRedEyeSelectionCompleted(object? sender, RedEyeBounds bounds)
    {
        var entry = ViewModel.ImageViewer.CurrentEntry;
        if (entry is null) return;

        TopRibbon.IsEnabled = false;
        try
        {
            ViewModel.StatusText = "Removing red eye…";
            var changed = 0;
            var applied = await ViewModel.RunPhotoEditAsync("red-eye removal", [entry.FilePath], async copies =>
                changed = await ImageEditRenderer.RemoveRedEyeAsync(copies[Path.GetFullPath(entry.FilePath)], bounds));
            if (applied && changed == 0) ViewModel.StatusText = "No red eye found in selection";
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = $"Red-eye removal failed: {ex.Message}";
        }
        finally
        {
            ViewerOverlay.ExitRedEyeMode();
            TopRibbon.ExitRedEyeMode();
            TopRibbon.IsEnabled = true;
            UpdateHistoryControls();
        }
    }

    private void OnRibbonCancelCropClicked(object? sender, EventArgs e)
    {
        ViewerOverlay.ExitCropMode();
        TopRibbon.ExitCropMode();
        UpdateHistoryControls();
    }

    private void OnRibbonCancelStraightenClicked(object? sender, EventArgs e)
    {
        ViewerOverlay.ExitStraightenMode();
        TopRibbon.ExitStraightenMode();
        UpdateHistoryControls();
    }

    private void OnRibbonCropAspectChanged(object? sender, CropAspectRatio ratio)
    {
        _pendingAspect = ratio;
        if (ViewerOverlay.IsCropping)
            ViewerOverlay.CropOverlay.AspectRatio = ratio;
    }

    private async void OnRibbonApplyCropClicked(object? sender, EventArgs e)
    {
        if (!ViewerOverlay.IsCropping) return;
        var bounds = ViewerOverlay.CropOverlay.GetCropBoundsInImagePixels();
        var entry = ViewModel.ImageViewer.CurrentEntry;
        if (bounds is null || entry is null) return;
        var cropSource = ViewerOverlay.GetCropSource();

        TopRibbon.IsEnabled = false;
        var resumeFaceDetection = false;
        try
        {
            resumeFaceDetection = await ViewModel.PauseFaceDetectionAsync();
            ViewModel.StatusText = "Applying crop…";

            if (cropSource is null)
                ViewModel.StatusText = ResourceStrings.Get("ViewerCropBlockedPreviewChanged");
            else
                await ViewModel.ApplyViewerCropAsync(cropSource, bounds.Value);
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = $"Crop failed: {ex.Message}";
        }
        finally
        {
            ViewModel.ResumeFaceDetection(resumeFaceDetection);
            ViewerOverlay.ExitCropMode();
            TopRibbon.ExitCropMode();
            TopRibbon.IsEnabled = true;
            UpdateHistoryControls();
        }
    }

    private async void OnRibbonApplyStraightenClicked(object? sender, EventArgs e)
    {
        if (!ViewerOverlay.IsStraightening) return;

        var entry = ViewModel.ImageViewer.CurrentEntry;
        if (entry is null)
        {
            OnRibbonCancelStraightenClicked(sender, e);
            return;
        }

        var angle = ViewerOverlay.StraightenAngle;
        if (Math.Abs(angle) < 0.05)
        {
            ViewModel.StatusText = "No straighten adjustment to apply";
            OnRibbonCancelStraightenClicked(sender, e);
            return;
        }

        TopRibbon.IsEnabled = false;
        ViewModel.StatusText = "Applying straighten…";
        try
        {
            await ViewModel.RunPhotoEditAsync("straighten", [entry.FilePath], async copies =>
                _ = await ImageEditRenderer.RenderStraightenedAsync(copies[Path.GetFullPath(entry.FilePath)], angle));
        }
        catch (Exception ex)
        {
            ViewModel.StatusText = $"Straighten failed: {ex.Message}";
        }
        finally
        {
            ViewerOverlay.ExitStraightenMode();
            TopRibbon.ExitStraightenMode();
            TopRibbon.IsEnabled = true;
            UpdateHistoryControls();
        }
    }

    private void OnHelpClick(object sender, RoutedEventArgs e)
    {
        ViewerOverlay.StopFocusGuard();
        HelpView.ShowAt(HelpButton, HelpTopic.Home);
    }

    private void OnHelpInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_isClosing || _slideshow is not null || AppRoot.XamlRoot is not { } root) return;

        // Don't steal focus from a popup or commit a pending metadata edit on focus loss.
        var focused = GetFocusedElement();
        if ((focused is not null && !IsWithin(focused, AppRoot)) ||
            MetadataDetailPanel.CommitsOnFocusLoss(focused) ||
            VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.Child is not ToolTip))
            return;

        args.Handled = true;
        ViewerOverlay.StopFocusGuard();
        var topic = HelpService.Resolve(ActiveSurface, GetFocusedHelpTopic(focused),
            ActiveSurface == OverlaySurface.Library && ViewModel.ImageGrid.LibraryState == LibraryGridState.FirstUse);
        HelpView.ShowAt(IsComparisonOpen ? ComparisonOverlay : HelpButton, topic);
    }

    private HelpTopic? GetFocusedHelpTopic(DependencyObject? focused)
    {
        if (focused == HelpButton) return HelpTopic.Home;
        if (ActiveSurface == OverlaySurface.Settings) return SettingsPanel.GetHelpTopic(focused);
        if (ActiveSurface is not (OverlaySurface.Library or OverlaySurface.Viewer)) return null;

        if (ViewerOverlay.IsManualFaceTagging || focused == FaceDetectionButton) return HelpTopic.People;
        if (ViewerOverlay.IsCropping || ViewerOverlay.IsStraightening || ViewerOverlay.IsRedEyeRemoving)
            return HelpTopic.Edit;
        if (IsWithin(focused, MetadataDetailPanel)) return MetadataDetailPanel.GetHelpTopic(focused);
        if (IsWithin(focused, LibrarySearchBox) || IsWithin(focused, FolderNavPanel)) return HelpTopic.Find;
        if (IsWithin(focused, ImageGridPanel)) return ImageGridPanel.GetHelpTopic(focused);
        return null;
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        ViewModel.Settings.OpenCommand.Execute(null);
    }

    private async void OnSettingsManageFoldersRequested(object? sender, EventArgs e) =>
        await FolderNavPanel.ShowManageFoldersAsync(SettingsPanel.XamlRoot);

    private void OnIndexMaintenanceRequested(object? sender, EventArgs e)
    {
        ViewModel.Settings.OpenCommand.Execute(null);
        SettingsPanel.FocusIndexMaintenance();
    }

    private void OnPeopleSuggestionsClick(object sender, RoutedEventArgs e)
    {
        PeopleReviewPanel.ShowReviewMode();
        OnPeopleReviewClick(sender, e);
    }

    private async void OnPeopleReviewClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await Task.WhenAll(
                ViewModel.PeopleReview.OpenForImagesAsync(ViewModel.ImageGrid.DisplayedEntries),
                ViewModel.PeopleSuggestions?.CheckModelsAsync() ?? Task.CompletedTask);
        }
        catch (Exception ex)
        {
            ViewModel.PeopleReview.Close();
            await DialogService.Instance.ErrorAsync(
                MainLayout, "People review couldn't be opened", ex, "Close");
        }
    }

    private async void OnDuplicateReviewClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.DuplicateReview.OpenForImagesAsync(ViewModel.ImageGrid.DisplayedEntries);
    }
}
