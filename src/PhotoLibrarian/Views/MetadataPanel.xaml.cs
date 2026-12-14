// Copyright (c) Duncan Lawler. All Rights Reserved.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.ViewModels;
using PhotoLibrarian.Services;
using System;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;

namespace PhotoLibrarian.Views;

public sealed partial class MetadataPanel : UserControl
{
    private MetadataPanelViewModel? ViewModel => App.ViewModel?.MetadataPanel;

    // Star glyph codes
    private const string StarFilled = "\uE1CF";  // FavoriteStar filled
    private const string StarEmpty = "\uE1CE";    // FavoriteStar empty

    private bool _suppressCaptionSave;
    private string _lastLoadedCaption = "";
    private bool _suppressDateBoxLostFocus;
    private string _lastLoadedDateText = "";
    private DispatcherQueueTimer? _geotagSaveTimer;
    private string _lastLoadedGeotagCoordinates = "";
    private long _displayedGeotagSelectionRevision = -1;
    private bool _suppressGeotagTextChanged;
    private bool _isSavingGeotag;

    // Accepted date formats (in order). M/d/yyyy h:mm tt is the canonical one shown to user.
    private static readonly string[] AcceptedDateFormats = new[]
    {
        "M/d/yyyy h:mm tt",
        "M/d/yyyy h:mm:ss tt",
        "M/d/yyyy H:mm",
        "M/d/yyyy H:mm:ss",
        "M/d/yyyy",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-dd HH:mm",
        "yyyy-MM-dd",
        "yyyy-MM-ddTHH:mm:ss"
    };

    public MetadataPanel()
    {
        this.InitializeComponent();
        this.Loaded += OnLoaded;
        this.Unloaded += OnUnloaded;
    }

    public bool FocusNewTagInput() => NewTagBox.Focus(FocusState.Programmatic);

    internal bool CommitsOnFocusLoss(DependencyObject? focused) =>
        focused == CaptionBox || focused == DateTakenBox || focused == GeotagCoordinatesBox;

    internal HelpTopic GetHelpTopic(DependencyObject? focused)
    {
        if (focused == AddPeopleTagsButton || MainWindow.IsWithin(focused, PeopleTagsList))
            return HelpTopic.People;
        if (focused == SuggestTagsButton || MainWindow.IsWithin(focused, SuggestTagsSetup) ||
            MainWindow.IsWithin(focused, SelectedTagReview))
            return HelpTopic.Tags;
        return HelpTopic.Organize;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        _geotagSaveTimer ??= DispatcherQueue.CreateTimer();
        _geotagSaveTimer.Interval = TimeSpan.FromMilliseconds(800);
        _geotagSaveTimer.IsRepeating = false;
        _geotagSaveTimer.Tick += OnGeotagSaveTimerTick;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        App.ViewModel.AutoTagReview.PropertyChanged += OnAutoTagReviewPropertyChanged;
        App.ViewModel.Settings.PropertyChanged += OnTagSetupPropertyChanged;
        TagsList.ItemsSource = ViewModel.Tags;
        PeopleTagsList.ItemsSource = ViewModel.PeopleTags;
        UpdateDisplay();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        if (_geotagSaveTimer is not null)
            _geotagSaveTimer.Tick -= OnGeotagSaveTimerTick;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        App.ViewModel.AutoTagReview.PropertyChanged -= OnAutoTagReviewPropertyChanged;
        App.ViewModel.Settings.PropertyChanged -= OnTagSetupPropertyChanged;
        CloseTagSetup();
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MetadataPanelViewModel.HasImage):
            case nameof(MetadataPanelViewModel.FileName):
            case nameof(MetadataPanelViewModel.SelectionCount):
            case nameof(MetadataPanelViewModel.IsMultiSelect):
            case nameof(MetadataPanelViewModel.ColorLabelDisplay):
            case nameof(MetadataPanelViewModel.CanEditGeotag):
            case nameof(MetadataPanelViewModel.GeotagSelectionRevision):
            case nameof(MetadataPanelViewModel.FilePath):
            case nameof(MetadataPanelViewModel.FolderPath):
                DispatcherQueue.TryEnqueue(UpdateDisplay);
                break;
            case nameof(MetadataPanelViewModel.VideoTitle):
            case nameof(MetadataPanelViewModel.VideoDuration):
            case nameof(MetadataPanelViewModel.VideoBitrate):
            case nameof(MetadataPanelViewModel.VideoFrameRate):
            case nameof(MetadataPanelViewModel.VideoCodec):
            case nameof(MetadataPanelViewModel.VideoAlbum):
            case nameof(MetadataPanelViewModel.VideoYear):
            case nameof(MetadataPanelViewModel.VideoDateEncoded):
            case nameof(MetadataPanelViewModel.VideoMetadataError):
            case nameof(MetadataPanelViewModel.Dimensions):
            case nameof(MetadataPanelViewModel.Author):
            case nameof(MetadataPanelViewModel.Camera):
            case nameof(MetadataPanelViewModel.GpsLatitude):
            case nameof(MetadataPanelViewModel.GpsLongitude):
            case nameof(MetadataPanelViewModel.PlaceName):
                DispatcherQueue.TryEnqueue(UpdateVideoDetailsDisplay);
                break;
            case nameof(MetadataPanelViewModel.CommonDateTaken):
            case nameof(MetadataPanelViewModel.IsDateMixed):
                DispatcherQueue.TryEnqueue(RefreshDateDisplay);
                break;
            case nameof(MetadataPanelViewModel.Rating):
            case nameof(MetadataPanelViewModel.IsRatingMixed):
                DispatcherQueue.TryEnqueue(UpdateStars);
                break;
            case nameof(MetadataPanelViewModel.IsFlagged):
            case nameof(MetadataPanelViewModel.IsFlagMixed):
                DispatcherQueue.TryEnqueue(UpdateFlag);
                break;
            case nameof(MetadataPanelViewModel.IsManualFaceTaggingActive):
                DispatcherQueue.TryEnqueue(UpdateAddPeopleTagsButtonState);
                break;
        }
    }

    private void OnAutoTagReviewPropertyChanged(
        object? sender,
        System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AutoTagReviewViewModel.IsOpen) or nameof(AutoTagReviewViewModel.IsBusy) or
            nameof(AutoTagReviewViewModel.IsApplying))
        {
            DispatcherQueue.TryEnqueue(UpdateSuggestTagsButtonState);
        }
    }

    private void UpdateAddPeopleTagsButtonState()
    {
        if (ViewModel is null) return;
        if (ViewModel.IsManualFaceTaggingActive)
        {
            AddPeopleTagsButton.Content = "Cancel adding a face tag";
            AddPeopleTagsButton.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        }
        else
        {
            AddPeopleTagsButton.Content = "Add people tags";
            AddPeopleTagsButton.ClearValue(Button.StyleProperty);
        }
    }

    private void UpdateDisplay()
    {
        if (_tagSetupSelection is not null && !TagSetupSelectionIsCurrent())
            CloseTagSetup();

        if (ViewModel is null || !ViewModel.HasImage)
        {
            SuggestTagsButton.IsEnabled = false;
            CopyFileNameButton.IsEnabled = false;
            CopyFolderPathButton.IsEnabled = false;
            CopyFullPathButton.IsEnabled = false;
            EmptyContent.Visibility = Visibility.Visible;
            DetailContent.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyContent.Visibility = Visibility.Collapsed;
        DetailContent.Visibility = Visibility.Visible;
        UpdateSuggestTagsButtonState();

        // Multi-select banner
        bool multi = ViewModel.IsMultiSelect;
        if (multi)
        {
            MultiSelectBanner.Visibility = Visibility.Visible;
            MultiSelectText.Text = $"{ViewModel.SelectionCount} items selected — edits apply to all";
            DateMultiHint.Visibility = ViewModel.IsDateMixed ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            MultiSelectBanner.Visibility = Visibility.Collapsed;
            DateMultiHint.Visibility = Visibility.Collapsed;
            // Always start in absolute mode for single-select
            DateAbsoluteMode.Visibility = Visibility.Visible;
            DateShiftMode.Visibility = Visibility.Collapsed;
        }
        // Shift link is useful both for time-zone fixes (multi) and camera-clock fixes (single)
        SwitchToShiftBtn.Visibility = ViewModel.CommonDateTaken.HasValue || ViewModel.IsDateMixed
            ? Visibility.Visible : Visibility.Collapsed;

        // Caption
        _suppressCaptionSave = true;
        CaptionBox.Text = ViewModel.Caption ?? "";
        _lastLoadedCaption = CaptionBox.Text;
        CaptionBox.PlaceholderText = ViewModel.IsCaptionMixed
            ? "Multiple captions — type to replace all"
            : "Add caption";
        CaptionMixedHint.Visibility = ViewModel.IsCaptionMixed ? Visibility.Visible : Visibility.Collapsed;
        _suppressCaptionSave = false;

        // Date taken — compact text editor
        RefreshDateDisplay();

        if (_displayedGeotagSelectionRevision != ViewModel.GeotagSelectionRevision ||
            (GeotagCoordinatesBox.FocusState == FocusState.Unfocused && !_isSavingGeotag))
        {
            _geotagSaveTimer?.Stop();
            ReloadGeotagCoordinates(ViewModel);
        }
        _displayedGeotagSelectionRevision = ViewModel.GeotagSelectionRevision;
        GeotagCoordinatesBox.IsEnabled = ViewModel.CanEditGeotag;
        GeotagActions.Visibility = ViewModel.CanEditGeotag ? Visibility.Visible : Visibility.Collapsed;

        // Information section
        InfoFileName.Text = ViewModel.FileName;
        InfoFolder.Text = !string.IsNullOrEmpty(ViewModel.FolderPath) ? ViewModel.FolderPath : "—";
        InfoFileSize.Text = ViewModel.FileSize;
        ColorLabelButton.Content = ViewModel.ColorLabelDisplay;
        InfoCamera.Text = !string.IsNullOrEmpty(ViewModel.Camera) ? ViewModel.Camera : "—";
        InfoAuthor.Text = !string.IsNullOrEmpty(ViewModel.Author) ? ViewModel.Author : "Add an author";
        InfoExposure.Text = ViewModel.Exposure;
        InfoAperture.Text = ViewModel.Aperture;
        InfoFocalLength.Text = ViewModel.FocalLength;
        InfoIso.Text = ViewModel.Iso;
        InfoLatitude.Text = ViewModel.GpsLatitude;
        InfoLongitude.Text = ViewModel.GpsLongitude;
        InfoPlaceName.Text = ViewModel.PlaceName;
        InfoFilePath.Text = ViewModel.FilePath;
        CopyFileNameButton.IsEnabled = !multi && !string.IsNullOrWhiteSpace(ViewModel.FileName);
        CopyFolderPathButton.IsEnabled = !multi && !string.IsNullOrWhiteSpace(ViewModel.FolderPath);
        CopyFullPathButton.IsEnabled = !multi && !string.IsNullOrWhiteSpace(ViewModel.FilePath);
        AddPeopleTagsButton.Visibility = ViewModel.IsMultiSelect
            ? Visibility.Collapsed
            : Visibility.Visible;
        UpdateAddPeopleTagsButtonState();

        InfoCameraRow.Visibility = string.IsNullOrEmpty(ViewModel.Camera) ? Visibility.Collapsed : Visibility.Visible;
        InfoExposureRow.Visibility = string.IsNullOrEmpty(ViewModel.Exposure) ? Visibility.Collapsed : Visibility.Visible;
        InfoApertureRow.Visibility = string.IsNullOrEmpty(ViewModel.Aperture) ? Visibility.Collapsed : Visibility.Visible;
        InfoFocalLengthRow.Visibility = string.IsNullOrEmpty(ViewModel.FocalLength) ? Visibility.Collapsed : Visibility.Visible;
        InfoIsoRow.Visibility = string.IsNullOrEmpty(ViewModel.Iso) ? Visibility.Collapsed : Visibility.Visible;
        InfoLatRow.Visibility = string.IsNullOrEmpty(ViewModel.GpsLatitude) ? Visibility.Collapsed : Visibility.Visible;
        InfoLonRow.Visibility = string.IsNullOrEmpty(ViewModel.GpsLongitude) ? Visibility.Collapsed : Visibility.Visible;
        InfoPlaceNameRow.Visibility = string.IsNullOrEmpty(ViewModel.PlaceName)
            ? Visibility.Collapsed
            : Visibility.Visible;
        UpdateVideoDetailsDisplay();

        UpdateStars();
        UpdateFlag();
    }

    private void UpdateVideoDetailsDisplay()
    {
        if (ViewModel is null) return;

        InfoDimensions.Text = !string.IsNullOrEmpty(ViewModel.Dimensions) ? ViewModel.Dimensions : "—";
        InfoDimensionsRow.Visibility = string.IsNullOrEmpty(ViewModel.Dimensions) ? Visibility.Collapsed : Visibility.Visible;
        InfoVideoTitle.Text = ViewModel.VideoTitle;
        InfoVideoTitleRow.Visibility = string.IsNullOrEmpty(ViewModel.VideoTitle) ? Visibility.Collapsed : Visibility.Visible;
        InfoVideoDuration.Text = ViewModel.VideoDuration;
        InfoVideoDurationRow.Visibility = string.IsNullOrEmpty(ViewModel.VideoDuration) ? Visibility.Collapsed : Visibility.Visible;
        InfoVideoBitrate.Text = ViewModel.VideoBitrate;
        InfoVideoBitrateRow.Visibility = string.IsNullOrEmpty(ViewModel.VideoBitrate) ? Visibility.Collapsed : Visibility.Visible;
        InfoVideoFrameRate.Text = ViewModel.VideoFrameRate;
        InfoVideoFrameRateRow.Visibility = string.IsNullOrEmpty(ViewModel.VideoFrameRate) ? Visibility.Collapsed : Visibility.Visible;
        InfoVideoCodec.Text = ViewModel.VideoCodec;
        InfoVideoCodecRow.Visibility = string.IsNullOrEmpty(ViewModel.VideoCodec) ? Visibility.Collapsed : Visibility.Visible;
        InfoVideoAlbum.Text = ViewModel.VideoAlbum;
        InfoVideoAlbumRow.Visibility = string.IsNullOrEmpty(ViewModel.VideoAlbum) ? Visibility.Collapsed : Visibility.Visible;
        InfoVideoYear.Text = ViewModel.VideoYear;
        InfoVideoYearRow.Visibility = string.IsNullOrEmpty(ViewModel.VideoYear) ? Visibility.Collapsed : Visibility.Visible;
        InfoVideoDateEncoded.Text = ViewModel.VideoDateEncoded;
        InfoVideoDateEncodedRow.Visibility = string.IsNullOrEmpty(ViewModel.VideoDateEncoded) ? Visibility.Collapsed : Visibility.Visible;
        InfoAuthor.Text = !string.IsNullOrEmpty(ViewModel.Author) ? ViewModel.Author : "Add an author";
        InfoCamera.Text = !string.IsNullOrEmpty(ViewModel.Camera) ? ViewModel.Camera : "—";
        InfoCameraRow.Visibility = string.IsNullOrEmpty(ViewModel.Camera) ? Visibility.Collapsed : Visibility.Visible;
        InfoLatitude.Text = ViewModel.GpsLatitude;
        InfoLongitude.Text = ViewModel.GpsLongitude;
        UpdateMapLinks();
        InfoPlaceName.Text = ViewModel.PlaceName;
        InfoLatRow.Visibility = string.IsNullOrEmpty(ViewModel.GpsLatitude) ? Visibility.Collapsed : Visibility.Visible;
        InfoLonRow.Visibility = string.IsNullOrEmpty(ViewModel.GpsLongitude) ? Visibility.Collapsed : Visibility.Visible;
        InfoPlaceNameRow.Visibility = string.IsNullOrEmpty(ViewModel.PlaceName)
            ? Visibility.Collapsed
            : Visibility.Visible;
        VideoMetadataErrorBar.Message = ViewModel.VideoMetadataError;
        VideoMetadataErrorBar.IsOpen = !string.IsNullOrEmpty(ViewModel.VideoMetadataError);
    }

    private void UpdateMapLinks()
    {
        var canOpen = ViewModel is not null &&
            ViewModel.TryGetMapCoordinates(out var latitude, out var longitude) &&
            MapLinkService.TryCreateUri(App.ViewModel.Settings.MapProvider, latitude, longitude, out _);
        InfoLatitudeLink.Content = ViewModel?.GpsLatitude;
        InfoLongitudeLink.Content = ViewModel?.GpsLongitude;
        GeotagMapLink.Visibility = canOpen ? Visibility.Visible : Visibility.Collapsed;
        InfoLatitudeLink.Visibility = canOpen ? Visibility.Visible : Visibility.Collapsed;
        InfoLongitudeLink.Visibility = canOpen ? Visibility.Visible : Visibility.Collapsed;
        InfoLatitude.Visibility = canOpen ? Visibility.Collapsed : Visibility.Visible;
        InfoLongitude.Visibility = canOpen ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnMapCoordinatesClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { HasImage: true } viewModel ||
            !viewModel.TryGetMapCoordinates(out var latitude, out var longitude) ||
            !MapLinkService.TryCreateUri(App.ViewModel.Settings.MapProvider, latitude, longitude, out var uri))
            return;

        if (await LaunchMapInBrowserAsync(uri!) is { } error)
            App.ViewModel.StatusText = error;
    }

    private void OnCopyFileNameClick(object sender, RoutedEventArgs e) =>
        CopyDetail(ViewModel?.FileName, "filename");

    private void OnCopyFolderPathClick(object sender, RoutedEventArgs e) =>
        CopyDetail(ViewModel?.FolderPath, "folder path");

    private void OnCopyFullPathClick(object sender, RoutedEventArgs e) =>
        CopyDetail(ViewModel?.FilePath, "full path");

    private void CopyDetail(string? value, string description)
    {
        if (ViewModel is not { HasImage: true, IsMultiSelect: false })
            value = null;

        App.ViewModel.StatusText = PhotoClipboardService.CopyText(value, description);
    }

    private void OnGeotagCoordinatesTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressGeotagTextChanged || ViewModel is not { CanEditGeotag: true })
            return;

        _geotagSaveTimer?.Stop();
        _geotagSaveTimer?.Start();
    }

    private void OnGeotagSaveTimerTick(DispatcherQueueTimer sender, object args) =>
        _ = SaveGeotagCoordinatesAsync(showInvalidInput: false);

    private void OnGeotagCoordinatesLostFocus(object sender, RoutedEventArgs e)
    {
        _geotagSaveTimer?.Stop();
        if (GeotagCoordinatesBox.Text == _lastLoadedGeotagCoordinates &&
            ViewModel is { } viewModel)
        {
            ReloadGeotagCoordinates(viewModel);
        }
        _ = SaveGeotagCoordinatesAsync(showInvalidInput: true);
    }

    private async Task SaveGeotagCoordinatesAsync(bool showInvalidInput)
    {
        if (_isSavingGeotag ||
            ViewModel is not { HasImage: true, CanEditGeotag: true } viewModel ||
            _displayedGeotagSelectionRevision != viewModel.GeotagSelectionRevision ||
            GeotagCoordinatesBox.Text == _lastLoadedGeotagCoordinates)
            return;

        var coordinateParts = GeotagCoordinatesBox.Text.Split(',');
        if (coordinateParts.Length != 2 ||
            !double.TryParse(
                coordinateParts[0].Trim(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var latitude) ||
            !double.TryParse(
                coordinateParts[1].Trim(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var longitude))
        {
            if (showInvalidInput)
                App.ViewModel.StatusText = "Enter coordinates as latitude, longitude.";
            return;
        }

        if (!GeoCoordinate.TryCreate(latitude, longitude, out var coordinate))
        {
            if (showInvalidInput)
            {
                App.ViewModel.StatusText = latitude is >= -90 and <= 90
                    ? ResourceStrings.Get("GeotagLongitudeOutOfRange")
                    : ResourceStrings.Get("GeotagLatitudeOutOfRange");
            }
            return;
        }

        await ApplyGeotagAsync(viewModel, coordinate, _displayedGeotagSelectionRevision, fromPreview: false);
    }

    private void ReloadGeotagCoordinates(MetadataPanelViewModel viewModel)
    {
        _suppressGeotagTextChanged = true;
        GeotagCoordinatesBox.Text = viewModel.GpsCoordinates;
        _lastLoadedGeotagCoordinates = GeotagCoordinatesBox.Text;
        _suppressGeotagTextChanged = false;
    }

    private async Task ApplyGeotagAsync(
        MetadataPanelViewModel viewModel, GeoCoordinate? approvedPoint, long selectionRevision, bool fromPreview)
    {
        var submittedText = GeotagCoordinatesBox.Text;
        var saveSucceeded = false;
        var selectionStillMatches = false;
        _isSavingGeotag = true;
        try
        {
            var result = await viewModel.SetGeotagForSelectionAsync(approvedPoint, selectionRevision);
            if (result is null)
            {
                if (fromPreview && approvedPoint.HasValue)
                    App.ViewModel.StatusText = ResourceStrings.Get("GeotagSelectionChanged");
                return;
            }

            selectionStillMatches = viewModel.GeotagSelectionRevision == selectionRevision;
            saveSucceeded = result.Failures.Count == 0;
            App.ViewModel.StatusText = saveSucceeded
                ? ResourceStrings.Format("GeotagSaved", result.AppliedCount)
                : ResourceStrings.Format("GeotagSavePartial", result.AppliedCount, result.TotalCount, result.Failures.Count);

            if (saveSucceeded && selectionStillMatches)
            {
                _lastLoadedGeotagCoordinates = fromPreview ? viewModel.GpsCoordinates : submittedText;
                if (GeotagCoordinatesBox.Text == submittedText &&
                    (fromPreview || GeotagCoordinatesBox.FocusState == FocusState.Unfocused))
                {
                    ReloadGeotagCoordinates(viewModel);
                }
            }

            if (result.Failures.Count > 0)
            {
                var failures = new ScrollViewer
                {
                    MaxHeight = 320,
                    Content = new TextBlock
                    {
                        Text = string.Join(Environment.NewLine, result.Failures),
                        TextWrapping = TextWrapping.Wrap
                    }
                };
                await DialogService.Instance.ErrorAsync(
                    this, ResourceStrings.Get("GeotagSaveErrorTitle"), failures, ResourceStrings.Get("GeotagDialogClose"));
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException or COMException)
        {
            App.ViewModel.StatusText = ResourceStrings.Format("GeotagSaveError", exception.Message);
        }
        finally
        {
            _isSavingGeotag = false;
            if (saveSucceeded && selectionStillMatches &&
                GeotagCoordinatesBox.Text != _lastLoadedGeotagCoordinates)
            {
                _geotagSaveTimer?.Start();
            }
        }
    }

    private void OnAddPeopleTagsClick(object sender, RoutedEventArgs e) =>
        ViewModel?.StartManualFaceTagging();

    private async void OnRemoveFaceTagClick(object sender, RoutedEventArgs e)
    {
        var item = GetPersonTag(sender);
        if (item is null || ViewModel is null) return;

        try
        {
            ViewModel.SetHoveredFace(null);
            await ViewModel.RemoveFaceTagAsync(item);
        }
        catch (Exception exception)
        {
            App.ViewModel.StatusText = $"Could not remove people tag: {exception.Message}";
        }
    }

    private void OnPersonRowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        ViewModel?.SetHoveredFace(GetPersonTag(sender));
    }

    private void OnPersonRowPointerExited(object sender, PointerRoutedEventArgs e) =>
        ViewModel?.SetHoveredFace(null);

    private PersonTagDisplayItem? GetPersonTag(object sender)
    {
        if (ViewModel is null ||
            sender is not FrameworkElement { Tag: long faceId })
        {
            return null;
        }

        return ViewModel.PeopleTags.FirstOrDefault(item => item.FaceId == faceId);
    }

    // --- Flag ---

    private void UpdateFlag()
    {
        if (ViewModel is null) return;

        bool mixed = ViewModel.IsFlagMixed;
        bool flagged = ViewModel.IsFlagged;

        FlagText.Text = mixed ? "Mixed" : flagged ? "Flagged" : "Not flagged";
        FlagIcon.Foreground = flagged || mixed
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(mixed ? (byte)120 : (byte)255, 232, 17, 35))
            : new SolidColorBrush(Microsoft.UI.Colors.Gray);

        ToolTipService.SetToolTip(FlagButton,
            mixed ? "Mixed flags — click to flag all (F)" : flagged ? "Click to unflag (F)" : "Click to flag (F)");
    }

    private void OnFlagClick(object sender, RoutedEventArgs e)
    {
        ViewModel?.ToggleFlagCommand.Execute(null);
    }

    // --- Star Rating ---

    private void UpdateStars()
    {
        if (ViewModel is null) return;
        int rating = ViewModel.Rating;
        bool mixed = ViewModel.IsRatingMixed;

        Star1Icon.Glyph = rating >= 1 ? StarFilled : StarEmpty;
        Star2Icon.Glyph = rating >= 2 ? StarFilled : StarEmpty;
        Star3Icon.Glyph = rating >= 3 ? StarFilled : StarEmpty;
        Star4Icon.Glyph = rating >= 4 ? StarFilled : StarEmpty;
        Star5Icon.Glyph = rating >= 5 ? StarFilled : StarEmpty;

        var goldBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 185, 0));
        var fadedBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(120, 255, 185, 0));
        var grayBrush = new SolidColorBrush(Microsoft.UI.Colors.Gray);

        Brush emptyBrush = mixed ? fadedBrush : grayBrush;
        Star1Icon.Foreground = rating >= 1 ? goldBrush : emptyBrush;
        Star2Icon.Foreground = rating >= 2 ? goldBrush : emptyBrush;
        Star3Icon.Foreground = rating >= 3 ? goldBrush : emptyBrush;
        Star4Icon.Foreground = rating >= 4 ? goldBrush : emptyBrush;
        Star5Icon.Foreground = rating >= 5 ? goldBrush : emptyBrush;

        ToolTipService.SetToolTip(StarPanel, mixed ? "Mixed ratings — click to set all" : null);
    }

    private void OnStarClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || sender is not Button btn || btn.Tag is not string tagStr) return;
        if (int.TryParse(tagStr, out int star))
            ViewModel.SetRatingCommand.Execute(star);
    }

    private async void OnColorLabelClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || sender is not MenuFlyoutItem { Tag: string label }) return;
        await ViewModel.SetColorLabelAsync(label.Length == 0 ? null : label);
    }

    // --- Caption ---

    private async void OnCaptionLostFocus(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || _suppressCaptionSave) return;
        if (CaptionBox.Text == _lastLoadedCaption) return;
        ViewModel.Caption = CaptionBox.Text;
        var caption = CaptionBox.Text;
        if (await ViewModel.SaveCaptionAsync())
        {
            _lastLoadedCaption = caption;
            CaptionMixedHint.Visibility = Visibility.Collapsed;
        }
    }

    // --- Tags ---

    private void OnAddTagClick(object sender, RoutedEventArgs e) => AddCurrentTag();

    private void OnNewTagKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            AddCurrentTag();
            e.Handled = true;
        }
    }

    private void AddCurrentTag()
    {
        if (ViewModel is null) return;
        var tag = NewTagBox.Text?.Trim();
        if (string.IsNullOrEmpty(tag)) return;
        ViewModel.AddTagCommand.Execute(tag);
        NewTagBox.Text = "";
    }

    private void OnRemoveTagClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || sender is not Button btn) return;
        var tag = btn.Tag as string;
        if (!string.IsNullOrEmpty(tag))
            ViewModel.RemoveTagCommand.Execute(tag);
    }

    private void UpdateSuggestTagsButtonState()
    {
        if (ViewModel is null)
            return;

        var review = App.ViewModel.AutoTagReview;
        SuggestTagsButton.IsEnabled =
            ViewModel.HasImage &&
            ViewModel.MediaType != "Video" &&
            !review.IsOpen &&
            !review.IsBusy &&
            !review.IsApplying;
    }

    // --- Date taken: compact text editor ---

    /// <summary>
    /// Re-renders the date editor from the current ViewModel state. Called whenever
    /// CommonDateTaken / IsDateMixed change (e.g. after Apply or Shift) so the box
    /// reflects the new value without forcing a full UpdateDisplay rebuild.
    /// </summary>
    private void RefreshDateDisplay()
    {
        if (ViewModel is null) return;
        if (DateTakenBox.FocusState != FocusState.Unfocused &&
            !string.Equals(DateTakenBox.Text, _lastLoadedDateText, StringComparison.Ordinal))
            return;

        _suppressDateBoxLostFocus = true;
        if (ViewModel.IsDateMixed)
        {
            DateTakenBox.Text = "";
            DateTakenBox.PlaceholderText = "Multiple dates — type to set all";
            DateMixedHint.Visibility = Visibility.Visible;
            DateMultiHint.Visibility = Visibility.Collapsed;
        }
        else if (ViewModel.CommonDateTaken.HasValue)
        {
            var d = ViewModel.CommonDateTaken.Value;
            DateTakenBox.Text = d.LocalDateTime.ToString("M/d/yyyy h:mm tt", CultureInfo.CurrentCulture);
            DateTakenBox.PlaceholderText = "M/d/yyyy h:mm tt";
            DateMixedHint.Visibility = Visibility.Collapsed;
            if (ViewModel.IsMultiSelect)
                DateMultiHint.Visibility = Visibility.Visible;
        }
        else
        {
            DateTakenBox.Text = "";
            DateTakenBox.PlaceholderText = "M/d/yyyy h:mm tt";
            DateMixedHint.Visibility = Visibility.Collapsed;
        }
        _lastLoadedDateText = DateTakenBox.Text;
        DateParseError.Visibility = Visibility.Collapsed;

        // Pre-fill flyout pickers from current date if any
        var seed = ViewModel.CommonDateTaken ?? DateTimeOffset.Now;
        DatePopupCal.Date = new DateTimeOffset(seed.Year, seed.Month, seed.Day, 0, 0, 0, seed.Offset);
        DatePopupTime.Time = new TimeSpan(seed.Hour, seed.Minute, seed.Second);
        _suppressDateBoxLostFocus = false;

        // If shift mode is currently open, refresh its preview against the new common date
        if (DateShiftMode.Visibility == Visibility.Visible)
            UpdateShiftPreview();
    }

    private async void OnDateTakenBoxLostFocus(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || _suppressDateBoxLostFocus) return;
        if (DateTakenBox.Text == _lastLoadedDateText) return;
        await CommitDateTextAsync();
    }

    private async void OnDateTakenBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            await CommitDateTextAsync();
            e.Handled = true;
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            // Revert
            DateTakenBox.Text = _lastLoadedDateText;
            DateParseError.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }
    }

    private async System.Threading.Tasks.Task CommitDateTextAsync()
    {
        if (ViewModel is null) return;

        var txt = DateTakenBox.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(txt))
        {
            // Empty — silently ignore; user can clear via flyout if desired
            DateParseError.Visibility = Visibility.Collapsed;
            return;
        }

        if (!TryParseDate(txt, out var parsed))
        {
            DateParseError.Visibility = Visibility.Visible;
            return;
        }

        DateParseError.Visibility = Visibility.Collapsed;
        if (!await ViewModel.SetDateTakenAsync(parsed)) return;
        _lastLoadedDateText = parsed.ToString("M/d/yyyy h:mm tt", CultureInfo.CurrentCulture);
        // Re-format the box to canonical form
        _suppressDateBoxLostFocus = true;
        DateTakenBox.Text = _lastLoadedDateText;
        _suppressDateBoxLostFocus = false;
    }

    private static bool TryParseDate(string text, out DateTime result)
    {
        if (DateTime.TryParseExact(text, AcceptedDateFormats, CultureInfo.CurrentCulture,
                DateTimeStyles.AssumeLocal, out result))
            return true;
        // Last-ditch general parse
        return DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out result);
    }

    private async void OnApplyDatePopupClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        if (DatePopupCal.Date is not DateTimeOffset date) return;
        var time = DatePopupTime.Time;
        var combined = new DateTime(date.Year, date.Month, date.Day,
                                    time.Hours, time.Minutes, time.Seconds,
                                    DateTimeKind.Local);
        if (!await ViewModel.SetDateTakenAsync(combined)) return;
        // Close the flyout
        DatePickerBtn.Flyout?.Hide();
    }

    private async void OnApplyShiftClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        if (!TryBuildShiftOffset(out var offset)) return;
        if (offset == TimeSpan.Zero) return;

        ApplyShiftButton.IsEnabled = false;
        try
        {
            if (!await ViewModel.OffsetDateTakenAsync(offset)) return;
        }
        finally
        {
            ApplyShiftButton.IsEnabled = true;
        }

        ResetShiftFields();
        // Switch back to absolute view; RefreshDateDisplay is triggered by VM property change.
        DateShiftMode.Visibility = Visibility.Collapsed;
        DateAbsoluteMode.Visibility = Visibility.Visible;
    }

    private void OnSwitchToShift(object sender, RoutedEventArgs e)
    {
        ResetShiftFields();
        UpdateShiftHeader();
        UpdateShiftPreview();
        DateAbsoluteMode.Visibility = Visibility.Collapsed;
        DateShiftMode.Visibility = Visibility.Visible;
    }

    private void OnSwitchToAbsolute(object sender, RoutedEventArgs e)
    {
        DateShiftMode.Visibility = Visibility.Collapsed;
        DateAbsoluteMode.Visibility = Visibility.Visible;
    }

    private void OnShiftValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        // NumberBox raises ValueChanged during XAML init (Value="0") before all siblings exist.
        if (ShiftDaysBox is null || ShiftHoursBox is null
            || ShiftMinutesBox is null || ShiftSecondsBox is null) return;
        UpdateShiftPreview();
    }

    private bool TryBuildShiftOffset(out TimeSpan offset)
    {
        offset = TimeSpan.Zero;
        if (ShiftDaysBox is null || ShiftHoursBox is null
            || ShiftMinutesBox is null || ShiftSecondsBox is null) return false;
        var values = new[] { ShiftDaysBox.Value, ShiftHoursBox.Value, ShiftMinutesBox.Value, ShiftSecondsBox.Value };
        if (values.Any(value => !double.IsNaN(value) &&
            (!double.IsFinite(value) || value < int.MinValue || value > int.MaxValue)))
            return false;
        var days = double.IsNaN(values[0]) ? 0 : (int)values[0];
        var hours = double.IsNaN(values[1]) ? 0 : (int)values[1];
        var minutes = double.IsNaN(values[2]) ? 0 : (int)values[2];
        var seconds = double.IsNaN(values[3]) ? 0 : (int)values[3];
        var ticks = (decimal)days * TimeSpan.TicksPerDay + (decimal)hours * TimeSpan.TicksPerHour +
            (decimal)minutes * TimeSpan.TicksPerMinute + (decimal)seconds * TimeSpan.TicksPerSecond;
        if (ticks <= long.MinValue || ticks > long.MaxValue) return false;
        offset = TimeSpan.FromTicks((long)ticks);
        return true;
    }

    private void ResetShiftFields()
    {
        ShiftDaysBox.Value = 0;
        ShiftHoursBox.Value = 0;
        ShiftMinutesBox.Value = 0;
        ShiftSecondsBox.Value = 0;
    }

    private void UpdateShiftHeader()
    {
        if (ViewModel is null) return;
        int n = ViewModel.SelectionCount;
        ShiftHeaderText.Text = n > 1
            ? $"Shift the capture date of {n} images by:"
            : "Shift the capture date by:";
    }

    private void UpdateShiftPreview()
    {
        if (ViewModel is null || ShiftPreviewText is null || ApplyShiftButton is null) return;

        if (!TryBuildShiftOffset(out var offset) || !ViewModel.CanOffsetDateTaken(offset))
        {
            ShiftPreviewText.Text = ResourceStrings.Get("MetadataDateShiftOutOfRange");
            ApplyShiftButton.IsEnabled = false;
            return;
        }
        if (offset == TimeSpan.Zero)
        {
            ShiftPreviewText.Text = "Enter a non-zero shift (negative values shift earlier).";
            ApplyShiftButton.IsEnabled = false;
            return;
        }

        ApplyShiftButton.IsEnabled = true;
        string sign = offset < TimeSpan.Zero ? "−" : "+";
        string magnitude = FormatOffset(offset.Duration());

        if (ViewModel.CommonDateTaken.HasValue && !ViewModel.IsDateMixed)
        {
            if (!CaptureDateEditService.TryOffset(ViewModel.CommonDateTaken.Value.LocalDateTime, offset, out var newDate))
            {
                ShiftPreviewText.Text = ResourceStrings.Get("MetadataDateShiftOutOfRange");
                ApplyShiftButton.IsEnabled = false;
                return;
            }
            ShiftPreviewText.Text =
                $"{sign}{magnitude}  →  {newDate:M/d/yyyy h:mm:ss tt}";
        }
        else
        {
            ShiftPreviewText.Text = $"{sign}{magnitude} (each date shifts independently)";
        }
    }

    private static string FormatOffset(TimeSpan d)
    {
        var parts = new List<string>();
        if (d.Days > 0) parts.Add($"{d.Days}d");
        if (d.Hours > 0) parts.Add($"{d.Hours}h");
        if (d.Minutes > 0) parts.Add($"{d.Minutes}m");
        if (d.Seconds > 0) parts.Add($"{d.Seconds}s");
        return parts.Count > 0 ? string.Join(" ", parts) : "0";
    }

    // Keep DetailGrid MinHeight in sync with ScrollViewer viewport
    // so the * spacer row pushes the info block to the bottom.
    private void OnDetailScrollViewerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        DetailGrid.MinHeight = e.NewSize.Height;
    }
}
