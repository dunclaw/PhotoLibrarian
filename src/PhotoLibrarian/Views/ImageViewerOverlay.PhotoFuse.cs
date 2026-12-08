// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.ViewModels;
using PhotoLibrarian.Services;
using Windows.Foundation;
using Windows.System;

namespace PhotoLibrarian.Views;

public sealed partial class ImageViewerOverlay
{
    private PhotoFuseViewModel? _fuse;
    private Flyout? _replacementFlyout;
    private WriteableBitmap? _fuseBitmap;
    public bool IsPhotoFusing => _fuse is { IsActive: true };
    public event EventHandler? PhotoFuseExitRequested;
    public event EventHandler? PhotoFuseDiscardRequested;
    private object? _fuseDiscardCaption;
    private bool _isDrawingFuseRegion;
    private PhotoFuseArea _fuseRegionDraft;
    private string? _fuseBeforeDrawingStatus;

    private void OnFuseDiscardClick(object sender, RoutedEventArgs args)
    {
        if (_fuse is { IsSaving: true })
            _fuse.CancelSave();
        else
            PhotoFuseDiscardRequested?.Invoke(this, EventArgs.Empty);
    }

    public void SetPhotoFuseWorkspace(PhotoFuseViewModel? workspace)
    {
        EndFuseRegionDrawing();
        if (_fuse is not null)
        {
            _fuse.PropertyChanged -= OnFusePropertyChanged;
            _fuse.DisplayChanged -= OnFuseDisplayChanged;
            _fuse.Faces.CollectionChanged -= OnFuseFacesChanged;
        }
        _replacementFlyout?.Hide();
        _fuse = workspace;
        if (workspace is not null)
        {
            _fuseDiscardCaption ??= FuseDiscardButton.Content;
            EffectsFlyout.Hide();
            StopMotionPlayback();
            MotionPhotoButton.IsEnabled = false;
            _zoomPan ??= new ImageZoomPanController(ImageScrollViewer, ScrollContent, ImageHost, FullImage);
            workspace.PropertyChanged += OnFusePropertyChanged;
            workspace.DisplayChanged += OnFuseDisplayChanged;
            workspace.Faces.CollectionChanged += OnFuseFacesChanged;
            PreviousButton.Visibility = Visibility.Collapsed;
            NextButton.Visibility = Visibility.Collapsed;
            UpdateFuseTitle();
            FuseStatusBar.Visibility = Visibility.Visible;
            FuseStatusBar.IsOpen = true;
            UpdateFuseRegionButton();
            OnFuseDisplayChanged(this, EventArgs.Empty);
        }
        else
        {
            MotionPhotoButton.IsEnabled = true;
            _fuseBitmap = null;
            FuseFaceOverlay.Children.Clear();
            FuseFaceOverlay.Visibility = Visibility.Collapsed;
            FuseStatusBar.Visibility = Visibility.Collapsed;
            PreviousButton.Visibility = Visibility.Visible;
            NextButton.Visibility = Visibility.Visible;
            FullImage.Source = ViewModel?.CurrentImage;
            if (ViewModel?.CurrentImage is BitmapImage bitmap)
            {
                _currentImagePixelWidth = (uint)bitmap.PixelWidth;
                _currentImagePixelHeight = (uint)bitmap.PixelHeight;
                _zoomPan?.SetImageSize(bitmap.PixelWidth, bitmap.PixelHeight);
                _zoomPan?.ApplyBestFit();
            }
        }
    }

    private void OnFusePropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_fuse is null) return;
        if (args.PropertyName == nameof(PhotoFuseViewModel.IsActive)) UpdateFuseTitle();
        FuseStatusBar.Message = _fuse.Status;
        if (args.PropertyName == nameof(PhotoFuseViewModel.IsSaving))
            FuseDiscardButton.Content = _fuse.IsSaving ? PhotoFuseStrings.Get("FuseCancelSave") : _fuseDiscardCaption;
        FuseFaceOverlay.IsHitTestVisible = !_fuse.IsBusy;
        if (_fuse.IsBusy)
        {
            EndFuseRegionDrawing(restoreStatus: false);
            _replacementFlyout?.Hide();
        }
        UpdateFuseRegionButton();
    }

    private void UpdateFuseTitle() =>
        FuseStatusBar.Title = PhotoFuseStrings.Get(_fuse?.UsesSelectedShots == true ? "FuseSelectedTitle" : "FuseTitle");

    private void OnFuseDisplayChanged(object? sender, EventArgs args)
    {
        if (_fuse?.DisplayPixels is not { } pixels) return;
        bool first = _fuseBitmap is null;
        _fuseBitmap ??= new WriteableBitmap(_fuse.Width, _fuse.Height);
        using (var stream = _fuseBitmap.PixelBuffer.AsStream()) stream.Write(pixels);
        _fuseBitmap.Invalidate();
        FullImage.Source = _fuseBitmap;
        if (first)
        {
            _currentImagePixelWidth = (uint)_fuse.Width;
            _currentImagePixelHeight = (uint)_fuse.Height;
            _zoomPan?.SetImageSize(_fuse.Width, _fuse.Height);
            _zoomPan?.ApplyBestFit();
            SetZoomControlsEnabled(true);
        }
        DrawFuseFaces();
        UpdateFuseRegionButton();
    }

    private void OnFuseFacesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args) =>
        DrawFuseFaces();

    private void OnFuseOverlaySizeChanged(object sender, SizeChangedEventArgs args) => DrawFuseFaces();

    private void DrawFuseFaces()
    {
        FuseFaceOverlay.Children.Clear();
        if (_fuse is null) return;
        FuseFaceOverlay.Visibility = IsManualFaceTagging || _isDrawingFuseRegion ? Visibility.Collapsed : Visibility.Visible;
        foreach (var face in _fuse.Faces)
        {
            var button = new Button
            {
                Tag = face,
                Style = (Style)RootGrid.Resources["FuseFaceButtonStyle"],
                Width = face.Width * FuseFaceOverlay.ActualWidth,
                Height = face.Height * FuseFaceOverlay.ActualHeight
            };
            AutomationProperties.SetAutomationId(button, $"FuseFace_{face.Id}");
            AutomationProperties.SetName(button, PhotoFuseStrings.Format("FuseFaceAccessible",
                face.PersonName ?? PhotoFuseStrings.Get("FuseUnnamedFace")));
            ToolTipService.SetToolTip(button, PhotoFuseStrings.Get("FuseChooseFace"));
            Canvas.SetLeft(button, face.X * FuseFaceOverlay.ActualWidth);
            Canvas.SetTop(button, face.Y * FuseFaceOverlay.ActualHeight);
            button.Click += OnFuseFaceClick;
            FuseFaceOverlay.Children.Add(button);
        }
        int index = 0;
        foreach (var area in _fuse.SelectedAreas)
        {
            var regionButton = new Button
            {
                Tag = area,
                Style = (Style)RootGrid.Resources["FuseRegionOutlineStyle"],
                Width = area.Width * FuseFaceOverlay.ActualWidth,
                Height = area.Height * FuseFaceOverlay.ActualHeight
            };
            AutomationProperties.SetAutomationId(regionButton, $"FuseRegion_{++index}");
            AutomationProperties.SetName(regionButton, PhotoFuseStrings.Format("FuseRegionAccessible", index));
            ToolTipService.SetToolTip(regionButton, PhotoFuseStrings.Get("FuseRegionOptions"));
            Canvas.SetLeft(regionButton, area.X * FuseFaceOverlay.ActualWidth);
            Canvas.SetTop(regionButton, area.Y * FuseFaceOverlay.ActualHeight);
            regionButton.Click += OnFuseAcceptedRegionClick;
            FuseFaceOverlay.Children.Add(regionButton);
        }
    }

    private void UpdateFuseRegionButton()
    {
        FuseRegionButton.IsEnabled = _fuse is { IsActive: true, IsBusy: false, DisplayPixels: not null } &&
            !IsManualFaceTagging;
        FuseRegionButton.Content = PhotoFuseStrings.Get(_isDrawingFuseRegion ? "FuseRegionFind" : "FuseRegionSelect");
    }

    private async void OnFuseRegionClick(object sender, RoutedEventArgs args)
    {
        if (_fuse is not { IsActive: true, IsBusy: false } workspace || IsManualFaceTagging) return;
        if (_isDrawingFuseRegion)
        {
            await CompleteFuseRegionDrawingAsync(_fuseRegionDraft);
            return;
        }
        StopFocusGuard();
        _replacementFlyout?.Hide();
        _isDrawingFuseRegion = true;
        _fuseRegionDraft = new(0.40, 0.40, 0.20, 0.20);
        _fuseBeforeDrawingStatus = workspace.Status;
        workspace.Status = PhotoFuseStrings.Get("FuseRegionDrawing");
        AutomationProperties.SetName(ManualFaceOverlay, PhotoFuseStrings.Get("FuseRegionDrawing"));
        ManualFaceOverlay.Visibility = Visibility.Visible;
        ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Cross);
        DrawFuseFaces();
        DrawFuseRegionDraft();
        FuseRegionButton.Focus(FocusState.Programmatic);
    }

    private void OnFuseRegionCanvasSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_isDrawingFuseRegion && !_isDrawingManualFace) DrawFuseRegionDraft();
    }

    private void DrawFuseRegionDraft()
    {
        double width = ManualFaceOverlay.ActualWidth, height = ManualFaceOverlay.ActualHeight;
        var area = _fuseRegionDraft;
        SetManualFaceRectangle(new Point(area.X * width, area.Y * height),
            new Point((area.X + area.Width) * width, (area.Y + area.Height) * height));
        ManualFaceRectangle.Visibility = Visibility.Visible;
    }

    private void OnFuseRegionPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_isDrawingFuseRegion && (ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), FuseRegionButton) ||
            !IsInteractiveControl(args.OriginalSource as DependencyObject)) && HandleFuseRegionKey(args.Key))
            args.Handled = true;
    }

    private bool HandleFuseRegionKey(VirtualKey key)
    {
        const double step = 0.01;
        var area = _fuseRegionDraft;
        double dx = key == VirtualKey.Left ? -step : key == VirtualKey.Right ? step : 0;
        double dy = key == VirtualKey.Up ? -step : key == VirtualKey.Down ? step : 0;
        if (dx == 0 && dy == 0) return false;
        _fuseRegionDraft = IsKeyDown(VirtualKey.Shift)
            ? area with { Width = Math.Clamp(area.Width + dx, step, 1 - area.X),
                Height = Math.Clamp(area.Height + dy, step, 1 - area.Y) }
            : area with { X = Math.Clamp(area.X + dx, 0, 1 - area.Width),
                Y = Math.Clamp(area.Y + dy, 0, 1 - area.Height) };
        DrawFuseRegionDraft();
        return true;
    }

    private void EndFuseRegionDrawing(bool restoreFocus = false, bool restoreStatus = true)
    {
        if (!_isDrawingFuseRegion) return;
        _isDrawingFuseRegion = false;
        _isDrawingManualFace = false;
        ManualFaceOverlay.ReleasePointerCaptures();
        ManualFaceOverlay.Visibility = Visibility.Collapsed;
        ManualFaceRectangle.Visibility = Visibility.Collapsed;
        ProtectedCursor = null;
        AutomationProperties.SetName(ManualFaceOverlay, PhotoFuseStrings.Get("FuseManualFaceCanvasName"));
        if (restoreStatus && _fuse is not null && _fuseBeforeDrawingStatus is { } status)
            _fuse.Status = status;
        _fuseBeforeDrawingStatus = null;
        DrawFuseFaces();
        UpdateFuseRegionButton();
        if (restoreFocus) FuseRegionButton.Focus(FocusState.Programmatic);
    }

    private async Task CompleteFuseRegionDrawingAsync(PhotoFuseArea area)
    {
        EndFuseRegionDrawing();
        await ShowFuseAreaDonorsAsync(area);
    }

    private async Task ShowFuseAreaDonorsAsync(PhotoFuseArea area)
    {
        if (_fuse is not { } workspace) return;
        var donors = await workspace.FindAreaDonorsAsync(area);
        if (_fuse != workspace || !workspace.IsActive || workspace.IsBusy) return;
        FuseRegionButton.Focus(FocusState.Programmatic);
        if (donors.Count != 0) ShowFuseAreaOptions(FuseRegionButton, workspace, area, donors);
    }

    private void OnFuseAcceptedRegionClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: PhotoFuseArea area } anchor && _fuse is { IsBusy: false } workspace)
            ShowFuseAreaOptions(anchor, workspace, area, null);
    }

    private void ShowFuseAreaOptions(Button anchor, PhotoFuseViewModel workspace,
        PhotoFuseArea area, IReadOnlyList<PhotoFuseAreaDonor>? donors)
    {
        StopFocusGuard();
        _replacementFlyout?.Hide();
        var panel = new StackPanel { Width = 320, Spacing = 8 };
        if (workspace.SelectedAreas.Contains(area))
        {
            var original = new Button { Content = PhotoFuseStrings.Get("FuseOriginalButton") };
            AutomationProperties.SetAutomationId(original, "FuseRegionOriginal");
            original.Click += async (_, _) =>
            {
                _replacementFlyout?.Hide();
                await workspace.SelectAreaAsync(area, null);
                if (_fuse == workspace) FuseRegionButton.Focus(FocusState.Programmatic);
            };
            panel.Children.Add(original);
        }
        if (donors is null)
        {
            var search = new Button { Content = PhotoFuseStrings.Get("FuseRegionFind") };
            AutomationProperties.SetAutomationId(search, "FuseRegionFind");
            search.Click += async (_, _) => { _replacementFlyout?.Hide(); await ShowFuseAreaDonorsAsync(area); };
            panel.Children.Add(search);
        }
        else
        {
            var list = new ListView
            {
                ItemsSource = donors.Select(donor => new FuseAreaDonorItem(donor)).ToArray(),
                ItemTemplate = (DataTemplate)RootGrid.Resources["FuseAreaDonorTemplate"],
                MaxHeight = 320,
                SelectionMode = ListViewSelectionMode.Single
            };
            AutomationProperties.SetAutomationId(list, "FuseRegionDonors");
            AutomationProperties.SetName(list, PhotoFuseStrings.Get("FuseRegionDonorsName"));
            list.ContainerContentChanging += OnFuseAreaDonorRealized;
            list.SelectionChanged += async (_, _) =>
            {
                if (list.SelectedItem is not FuseAreaDonorItem item || workspace.IsBusy || !workspace.IsActive) return;
                _replacementFlyout?.Hide();
                await workspace.SelectAreaAsync(area, item.Donor);
                if (_fuse == workspace) FuseRegionButton.Focus(FocusState.Programmatic);
            };
            panel.Children.Add(list);
        }
        _replacementFlyout = new Flyout { Content = panel };
        _replacementFlyout.ShowAt(anchor);
    }

    private static void OnFuseAreaDonorRealized(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not FuseAreaDonorItem item) return;
        AutomationProperties.SetAutomationId(args.ItemContainer, $"FuseRegionDonor_{item.Donor.Image.Id}");
        AutomationProperties.SetName(args.ItemContainer, item.FileName);
    }

    private void OnFuseFaceClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: FaceRegion face } anchor || _fuse is null || _fuse.IsBusy) return;
        StopFocusGuard();
        var workspace = _fuse;
        var candidates = workspace.GetReplacements(face);
        var items = candidates.Select(candidate => new PersonTagDisplayItem(candidate.Image, candidate.Face)).ToList();
        var panel = new StackPanel { Width = 320, Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = PhotoFuseStrings.Get(workspace.UsesSelectedShots
                ? (candidates.Count == 0 ? "FuseSelectedNoOptions" : "FuseSelectedOptionsGuidance")
                : (candidates.Count == 0 ? "FuseNoOptions" : "FuseOptionsGuidance")),
            TextWrapping = TextWrapping.Wrap
        });
        var original = new Button { Content = PhotoFuseStrings.Get("FuseOriginalButton"),
            HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(original, "FuseOriginal");
        original.Click += async (_, _) =>
        {
            _replacementFlyout?.Hide();
            await workspace.SelectAsync(face, null);
        };
        panel.Children.Add(original);
        var list = new ListView
        {
            ItemsSource = items,
            ItemTemplate = (DataTemplate)RootGrid.Resources["FuseReplacementTemplate"],
            MaxHeight = 360,
            SelectionMode = ListViewSelectionMode.Single
        };
        AutomationProperties.SetAutomationId(list, "FuseReplacements");
        AutomationProperties.SetName(list, PhotoFuseStrings.Get(
            workspace.UsesSelectedShots ? "FuseSelectedReplacementList" : "FuseReplacementList"));
        list.ContainerContentChanging += OnFuseReplacementRealized;
        list.SelectionChanged += async (_, _) =>
        {
            if (list.SelectedItem is not PersonTagDisplayItem item || workspace.IsBusy || !workspace.IsActive) return;
            int index = items.IndexOf(item);
            _replacementFlyout?.Hide();
            await workspace.SelectAsync(face, candidates[index]);
        };
        panel.Children.Add(list);
        _replacementFlyout = new Flyout { Content = panel };
        _replacementFlyout.ShowAt(anchor);
    }

    private async void OnFuseReplacementRealized(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not PersonTagDisplayItem item) return;
        AutomationProperties.SetAutomationId(args.ItemContainer, $"FuseReplacement_{item.Image.Id}_{item.FaceId}");
        AutomationProperties.SetName(args.ItemContainer, item.Image.FileName);
        try { await item.LoadThumbnailAsync(); }
        catch (Exception ex)
        {
            if (_fuse is not null) _fuse.Status = PhotoFuseStrings.Format("FuseThumbnailFailed", ex.Message);
            Core.Diagnostics.DebugLog.WriteLine($"Photo Fuse thumbnail: {ex}");
        }
    }
}
