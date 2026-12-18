// Copyright (c) Duncan Lawler. All Rights Reserved.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Diagnostics;
using PhotoLibrarian.Services;
using PhotoLibrarian.ViewModels;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;

namespace PhotoLibrarian.Views;

public sealed partial class ImageGridView : UserControl
{
    private ImageGridViewModel? ViewModel => App.ViewModel?.ImageGrid;
    public event RoutedEventHandler? PeopleReviewRequested;
    public event RoutedEventHandler? DuplicateReviewRequested;
    public event RoutedEventHandler? ImportRequested;
    public event RoutedEventHandler? PrintRequested;
    private bool _isInitialized;
    private bool _isExporting;
    private bool _isSharing;
    private bool _isStitching;
    private readonly PhotoShareService _shareService = new();

    public ImageGridView()
    {
        this.InitializeComponent();
        this.Loaded += OnLoaded;
        this.Unloaded += (_, _) => _shareService.Dispose();
    }

    private void OnPeopleReviewClick(object sender, RoutedEventArgs e) =>
        PeopleReviewRequested?.Invoke(sender, e);

    private void OnDuplicateReviewClick(object sender, RoutedEventArgs e) =>
        DuplicateReviewRequested?.Invoke(sender, e);

    private void OnImportClick(object sender, RoutedEventArgs e) =>
        ImportRequested?.Invoke(sender, e);

    private void OnPrintClick(object sender, RoutedEventArgs e) =>
        PrintRequested?.Invoke(sender, e);

    internal HelpTopic? GetHelpTopic(DependencyObject? focused)
    {
        if (focused == ImportButton || focused == FirstUseImportButton) return HelpTopic.Import;
        if (focused == AddExistingFolderButton) return HelpTopic.AddFolder;
        if (focused == PeopleReviewButton) return HelpTopic.People;
        if (focused == PrintButton) return HelpTopic.Print;
        if (focused == ShareButton) return HelpTopic.Share;
        return null;
    }

    /// <summary>Highlights the given face's rectangle over its image's grid thumbnail, if
    /// currently rendered. Pass null to clear. Forwarded from the Browse panel on hover.</summary>
    public void SetFaceHighlight(ImageThumbnailViewModel? item, Core.Models.FaceRegion? region) =>
        PhotoGrid.SetFaceHighlight(item, region);

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || _isInitialized) return;
        _isInitialized = true;

        DebugLog.WriteDebugLine($"[GRIDVIEW] OnLoaded - Images.Count={ViewModel.Images.Count}, GroupedImages.Count={ViewModel.GroupedImages.Count}");

        // Listen for viewport changes to request thumbnail loading
        PhotoGrid.VisibleItemsChanged += OnVisibleItemsChanged;
        
        // Single click → select item and show metadata
        PhotoGrid.ItemClicked += OnItemClicked;
        
        // Double click → open image viewer
        PhotoGrid.ItemDoubleClicked += OnItemDoubleClicked;

        // Selection changed (multi-select aware)
        PhotoGrid.SelectionChanged += OnGridSelectionChanged;

        // Right-click context menu
        PhotoGrid.ContextMenuRequested += OnContextMenuRequested;

        // F key → toggle flag on the current selection
        PhotoGrid.FlagToggleRequested += OnFlagToggleRequested;
        
        // Listen for GroupedImages changes — the inner grid already self-subscribes to the same
        // ObservableCollection for layout, so we do NOT re-call PhotoGrid.SetGroups here.
        // (SetGroups clears _selectedItems, which would wipe the user's selection on every
        //  in-place re-sort/re-group after a metadata edit.)
        
        // Wire up custom virtualization control with initial (possibly empty) collection
        PhotoGrid.SetGroups(ViewModel.GroupedImages);
        
        var main = App.ViewModel!;
        main.FolderNav.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(FolderNavigationViewModel.HasWatchedFolders) or
                nameof(FolderNavigationViewModel.IsIndexingAddedFolder))
                UpdateEmptyState();
        };
        main.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.TotalImages))
                UpdateEmptyState();
        };

        // Initialize UI controls to match the restored layout.
        UpdateGroupByCombo();
        UpdateSortByCombo();
        UpdateSortOrderIcon();
        ViewModel.ResultsChanged += OnResultsChanged;
        ViewModel.SelectionRestoreRequested += OnSelectionRestoreRequested;
        InitializeRefinementControls(ViewModel.Refinement);
        UpdateEmptyState();
        await RefreshPeopleAsync();
        UpdateActiveFilterChips();
    }

    public async System.Threading.Tasks.Task RefreshPeopleAsync()
    {
        if (ViewModel is null) return;

        try
        {
            var selectedPersonId = ViewModel.Refinement.PersonId;
            var people = await ViewModel.GetAvailablePeopleAsync();
            while (PersonCombo.Items.Count > 1)
                PersonCombo.Items.RemoveAt(PersonCombo.Items.Count - 1);

            ComboBoxItem? selectedItem = null;
            foreach (var person in people)
            {
                var item = new ComboBoxItem
                {
                    Content = $"{person.Name} ({person.FaceCount:N0})",
                    Tag = person.Id
                };
                PersonCombo.Items.Add(item);
                if (person.Id == selectedPersonId)
                    selectedItem = item;
            }

            if (selectedItem is not null)
            {
                PersonCombo.SelectedItem = selectedItem;
            }
            else if (selectedPersonId.HasValue)
            {
                PersonCombo.SelectedIndex = 0;
                await ViewModel.ApplyRefinementAsync(
                    ViewModel.Refinement with { PersonId = null });
            }

            if (PersonCombo.SelectedIndex < 0)
                PersonCombo.SelectedIndex = 0;

            if (_isInitialized)
                UpdateActiveFilterChips();
        }
        catch (Exception ex)
        {
            App.ViewModel.StatusText = $"Could not load people filters: {ex.Message}";
        }
    }

    private void OnResultsChanged(object? sender, EventArgs e)
    {
        UpdateEmptyState();
        RestoreGridSelection(scrollIntoView: false);
    }

    private void UpdateEmptyState()
    {
        if (ViewModel is not { } grid || XamlRoot is not { } root) return;
        var state = grid.LibraryState;
        var statusKey = state switch
        {
            LibraryGridState.FirstUse => "LibraryGridFirstUse",
            LibraryGridState.Indexing => "LibraryGridIndexing",
            LibraryGridState.EmptyFolder => "LibraryGridEmpty",
            LibraryGridState.NoMatches => "LibraryGridNoMatches",
            LibraryGridState.SelectFolder => "LibraryGridSelectFolder",
            _ => null
        };
        var actionKey = state switch
        {
            LibraryGridState.NoMatches when grid.HasAppliedSearch && grid.Refinement.IsActive =>
                "LibraryGridClearSearchAndFilters",
            LibraryGridState.NoMatches when grid.HasAppliedSearch => "LibraryGridClearSearch",
            LibraryGridState.NoMatches when grid.Refinement.IsActive => "LibraryGridClearFilters",
            LibraryGridState.NoMatches or LibraryGridState.SelectFolder => "LibraryGridShowAll",
            _ => null
        };
        var showFirstUse = state == LibraryGridState.FirstUse;
        var focus = FocusManager.GetFocusedElement(root) as Control;
        if (focus is { FocusState: not FocusState.Unfocused } &&
            ((!showFirstUse && (focus == AddExistingFolderButton || focus == FirstUseImportButton)) ||
             (actionKey is null && focus == EmptyStateActionButton)))
        {
            if (App.MainWindow is not MainWindow window || !window.FocusLibrarySearch(focus.FocusState))
                FilterButton.Focus(focus.FocusState);
        }

        FirstUseActions.Visibility = showFirstUse ? Visibility.Visible : Visibility.Collapsed;
        PhotoGrid.IsTabStop = grid.Images.Count > 0;
        EmptyStateActionButton.Visibility = actionKey is null ? Visibility.Collapsed : Visibility.Visible;
        if (actionKey is not null)
            EmptyStateActionLabel.Text = ResourceStrings.Get(actionKey);
        EmptyState.Visibility = statusKey is null ? Visibility.Collapsed : Visibility.Visible;
        var status = statusKey is null ? "" : ResourceStrings.Get(statusKey);
        if (EmptyStateStatus.Text == status) return;

        EmptyStateStatus.Text = status;
        if (statusKey is not null && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            FrameworkElementAutomationPeer.CreatePeerForElement(EmptyStateStatus)?
                .RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private async void OnAddExistingFolderClick(object sender, RoutedEventArgs e)
    {
        if (App.ViewModel?.FolderNav is not { } folders || !folders.AddFolderCommand.CanExecute(null))
            return;

        await folders.AddFolderCommand.ExecuteAsync(null);
        if (!folders.HasWatchedFolders)
            return;
        await folders.AddedFolderIndexing;
        if (folders.HasWatchedFolders && App.MainWindow is MainWindow window)
            window.ShowAllPhotos(onlyIfNoSelection: true);
    }

    private async void OnEmptyStateActionClick(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is not MainWindow window || ViewModel is not { } grid)
            return;

        if (grid.HasAppliedSearch || grid.Refinement.IsActive)
        {
            if (grid.Refinement.IsActive)
                ResetRefinementControls();
            await window.ClearGridSearchAndFiltersAsync();
            UpdateActiveFilterChips();
        }
        else
        {
            window.ShowAllPhotos();
        }
    }

    private void OnSelectionRestoreRequested(
        object? sender,
        SelectionRestoreRequestedEventArgs e)
    {
        RestoreGridSelection(e.ScrollIntoView);
    }

    private void RestoreGridSelection(bool scrollIntoView)
    {
        if (ViewModel is null) return;

        DispatcherQueue.TryEnqueue(() =>
        {
            PhotoGrid.RestoreSelection(
                ViewModel.SelectedImages,
                ViewModel.SelectedImage,
                scrollIntoView);
        });
    }

    private void OnDatePresetChanged(object sender, SelectionChangedEventArgs e)
    {
        // SelectedIndex is applied while InitializeComponent is still creating later elements.
        if (CustomDatePanel is null || sender is not ComboBox datePresetCombo)
            return;

        CustomDatePanel.Visibility =
            GetSelectedTag(datePresetCombo) == "Custom"
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    private async void OnApplyFilters(object sender, RoutedEventArgs e)
    {
        await ApplyRefinementFromControlsAsync(hideFlyout: true);
    }

    private async void OnClearAllFilters(object sender, RoutedEventArgs e)
    {
        ResetRefinementControls();
        await ApplyRefinementFromControlsAsync(hideFlyout: false);
    }

    private async System.Threading.Tasks.Task ApplyRefinementFromControlsAsync(bool hideFlyout)
    {
        if (ViewModel is null) return;

        try
        {
            var refinement = BuildRefinementFromControls();
            await ViewModel.ApplyRefinementAsync(refinement);
            UpdateActiveFilterChips();
            if (hideFlyout)
                FilterFlyout.Hide();
        }
        catch (Exception ex)
        {
            App.ViewModel.StatusText = $"Could not apply filters: {ex.Message}";
        }
    }

    private ImageRefinementFilter BuildRefinementFromControls()
    {
        int? rating = int.TryParse(GetSelectedTag(RatingCombo), out var parsedRating)
            ? parsedRating
            : null;
        _ = Enum.TryParse<RatingFilterMode>(
            GetSelectedTag(RatingModeCombo),
            out var ratingMode);

        var (dateFrom, dateTo) = GetDateRange();
        _ = Enum.TryParse<FlagFilterMode>(
            GetSelectedTag(FlagCombo),
            out var flag);
        _ = Enum.TryParse<MediaKindFilter>(
            GetSelectedTag(MediaKindCombo),
            out var mediaKind);
        _ = Enum.TryParse<MissingMetadataFilter>(
            GetSelectedTag(MissingMetadataCombo),
            out var missingMetadata);

        return new ImageRefinementFilter
        {
            Rating = rating,
            ColorLabel = GetSelectedTag(ColorLabelCombo) is { Length: > 0 } colorLabel ? colorLabel : null,
            RatingMode = ratingMode,
            DateFrom = dateFrom,
            DateTo = dateTo,
            IncludedTags = ParseTokens(IncludeTagsBox.Text),
            ExcludedTags = ParseTokens(ExcludeTagsBox.Text),
            PersonId = (PersonCombo.SelectedItem as ComboBoxItem)?.Tag as long?,
            Flag = flag,
            MediaKind = mediaKind,
            Extensions = ParseTokens(ExtensionsBox.Text)
                .Select(ImageRefinementFilter.NormalizeExtension)
                .Where(extension => extension.Length > 1)
                .ToList(),
            MissingMetadata = missingMetadata
        };
    }

    private (DateTime? From, DateTime? To) GetDateRange()
    {
        var today = DateTime.Today;
        return GetSelectedTag(DatePresetCombo) switch
        {
            "ThisYear" => (new DateTime(today.Year, 1, 1), today),
            "Last12Months" => (today.AddMonths(-12), today),
            "Custom" => (
                DateFromPicker.Date?.DateTime.Date,
                DateToPicker.Date?.DateTime.Date),
            _ => (null, null)
        };
    }

    private void InitializeRefinementControls(ImageRefinementFilter refinement)
    {
        SelectByTag(
            RatingCombo,
            refinement.Rating?.ToString() ?? string.Empty);
        SelectByTag(RatingModeCombo, refinement.RatingMode.ToString());
        SelectByTag(ColorLabelCombo, refinement.ColorLabel ?? string.Empty);

        if (refinement.DateFrom.HasValue || refinement.DateTo.HasValue)
        {
            SelectByTag(DatePresetCombo, "Custom");
            DateFromPicker.Date = refinement.DateFrom.HasValue
                ? new DateTimeOffset(refinement.DateFrom.Value)
                : null;
            DateToPicker.Date = refinement.DateTo.HasValue
                ? new DateTimeOffset(refinement.DateTo.Value)
                : null;
        }

        IncludeTagsBox.Text = string.Join(", ", refinement.IncludedTags);
        ExcludeTagsBox.Text = string.Join(", ", refinement.ExcludedTags);
        SelectByTag(FlagCombo, refinement.Flag.ToString());
        SelectByTag(MediaKindCombo, refinement.MediaKind.ToString());
        ExtensionsBox.Text = string.Join(
            ", ",
            refinement.Extensions.Select(extension => extension.TrimStart('.')));
        SelectByTag(
            MissingMetadataCombo,
            refinement.MissingMetadata.ToString());
    }

    private void ResetRefinementControls()
    {
        RatingCombo.SelectedIndex = 0;
        ColorLabelCombo.SelectedIndex = 0;
        RatingModeCombo.SelectedIndex = 0;
        DatePresetCombo.SelectedIndex = 0;
        DateFromPicker.Date = null;
        DateToPicker.Date = null;
        IncludeTagsBox.Text = string.Empty;
        ExcludeTagsBox.Text = string.Empty;
        PersonCombo.SelectedIndex = 0;
        FlagCombo.SelectedIndex = 0;
        MediaKindCombo.SelectedIndex = 0;
        ExtensionsBox.Text = string.Empty;
        MissingMetadataCombo.SelectedIndex = 0;
    }

    private void UpdateActiveFilterChips()
    {
        if (ViewModel is null) return;

        var refinement = ViewModel.Refinement;
        ActiveFiltersPanel.Children.Clear();

        if (refinement.ColorLabel is { } colorLabel)
            AddFilterChip("color", $"Color: {colorLabel}");

        if (refinement.Rating is int rating)
        {
            var qualifier = refinement.RatingMode switch
            {
                RatingFilterMode.Exact => "exactly",
                RatingFilterMode.AndLower => "and lower",
                _ => "and higher"
            };
            AddFilterChip("rating", $"{rating} star {qualifier}");
        }

        if (refinement.DateFrom.HasValue || refinement.DateTo.HasValue)
        {
            AddFilterChip(
                "date",
                $"Date: {refinement.DateFrom?.ToString("d") ?? "any"} - " +
                $"{refinement.DateTo?.ToString("d") ?? "any"}");
        }

        foreach (var tag in refinement.IncludedTags)
            AddFilterChip($"include:{tag}", $"Tag: {tag}");
        foreach (var tag in refinement.ExcludedTags)
            AddFilterChip($"exclude:{tag}", $"Not tag: {tag}");

        if (refinement.PersonId.HasValue)
        {
            var personName = (PersonCombo.SelectedItem as ComboBoxItem)?.Content?.ToString()
                ?? "Selected person";
            AddFilterChip("person", $"Person: {personName}");
        }

        if (refinement.Flag != FlagFilterMode.Any)
            AddFilterChip("flag", refinement.Flag.ToString());

        if (refinement.MediaKind != MediaKindFilter.Any)
            AddFilterChip("media", refinement.MediaKind.ToString());

        foreach (var extension in refinement.Extensions)
            AddFilterChip($"extension:{extension}", extension.ToUpperInvariant());

        if (refinement.MissingMetadata != MissingMetadataFilter.None)
            AddFilterChip("missing", $"Missing {refinement.MissingMetadata}");

        if (ActiveFiltersPanel.Children.Count > 0)
        {
            var clearAll = new Button
            {
                Content = "Clear all",
                Padding = new Thickness(8, 4, 8, 4)
            };
            AutomationProperties.SetAutomationId(clearAll, "ActiveFiltersClearAll");
            clearAll.Click += OnClearAllFilters;
            ActiveFiltersPanel.Children.Add(clearAll);
        }

        ActiveFiltersScroller.Visibility =
            ActiveFiltersPanel.Children.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    private void AddFilterChip(string key, string label)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4
        };
        content.Children.Add(new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center
        });
        content.Children.Add(new FontIcon
        {
            Glyph = "\uE711",
            FontSize = 12
        });

        var button = new Button
        {
            Content = content,
            Tag = key,
            Padding = new Thickness(8, 4, 8, 4)
        };
        AutomationProperties.SetAutomationId(button, $"ActiveFilter_{key}");
        AutomationProperties.SetName(button, $"Remove filter: {label}");
        button.Click += OnRemoveFilterChip;
        ActiveFiltersPanel.Children.Add(button);
    }

    private async void OnRemoveFilterChip(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key }) return;

        if (key == "rating")
            RatingCombo.SelectedIndex = 0;
        else if (key == "color")
            ColorLabelCombo.SelectedIndex = 0;
        else if (key == "date")
            DatePresetCombo.SelectedIndex = 0;
        else if (key == "person")
            PersonCombo.SelectedIndex = 0;
        else if (key == "flag")
            FlagCombo.SelectedIndex = 0;
        else if (key == "media")
            MediaKindCombo.SelectedIndex = 0;
        else if (key == "missing")
            MissingMetadataCombo.SelectedIndex = 0;
        else if (key.StartsWith("include:", StringComparison.Ordinal))
            IncludeTagsBox.Text = RemoveToken(IncludeTagsBox.Text, key["include:".Length..]);
        else if (key.StartsWith("exclude:", StringComparison.Ordinal))
            ExcludeTagsBox.Text = RemoveToken(ExcludeTagsBox.Text, key["exclude:".Length..]);
        else if (key.StartsWith("extension:", StringComparison.Ordinal))
            ExtensionsBox.Text = RemoveToken(
                ExtensionsBox.Text,
                key["extension:".Length..].TrimStart('.'));

        await ApplyRefinementFromControlsAsync(hideFlyout: false);
    }

    private static List<string> ParseTokens(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string RemoveToken(string text, string token) =>
        string.Join(
            ", ",
            ParseTokens(text).Where(value =>
                !string.Equals(value, token, StringComparison.OrdinalIgnoreCase)));

    private static string GetSelectedTag(ComboBox comboBox) =>
        (comboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;

    private static void SelectByTag(ComboBox comboBox, string tag)
    {
        comboBox.SelectedItem = comboBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item =>
                string.Equals(
                    item.Tag?.ToString(),
                    tag,
                    StringComparison.OrdinalIgnoreCase));
        comboBox.SelectedIndex = Math.Max(comboBox.SelectedIndex, 0);
    }
    
    private void OnVisibleItemsChanged(object? sender, List<ImageThumbnailViewModel> visibleItems)
    {
        // Request thumbnails for visible items
        DebugLog.WriteDebugLine($"[GRIDVIEW] OnVisibleItemsChanged: {visibleItems.Count} items");
        ViewModel?.OnViewportChangedGrouped(visibleItems);
    }
    
    private void OnItemClicked(object? sender, ImageThumbnailViewModel vm)
    {
        // SelectionChanged handler does the heavy lifting; nothing else to do for plain click.
    }
    
    private void OnItemDoubleClicked(object? sender, ImageThumbnailViewModel vm)
    {
        if (ViewModel is null) return;
        // Ensure selection state reflects the double-click target before opening the viewer
        ViewModel.UpdateSelection(new[] { vm }, vm);
        ViewModel.OpenViewerCommand.Execute(null);
    }

    private void OnGridSelectionChanged(object? sender, IReadOnlyList<ImageThumbnailViewModel> selected)
    {
        if (ViewModel is null) return;
        if (PhotoGrid.IsPhotoDataChangeNotification && ViewModel.IsUpdatingGridData) return;
        ViewModel.UpdateSelection(selected, PhotoGrid.PrimaryItem);
    }

    private void OnFlagToggleRequested(object? sender, EventArgs e)
    {
        ViewModel?.ToggleFlagCommand.Execute(null);
    }
    
    // Group By / Sort handlers
    private void OnGroupByChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || ViewModel is null || GroupByCombo.SelectedItem is not ComboBoxItem item) return;
        
        if (Enum.TryParse<GroupByOption>(item.Tag?.ToString(), out var groupBy))
        {
            ViewModel.GroupBy = groupBy;
        }
    }
    
    private void OnSortByChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || ViewModel is null || SortByCombo.SelectedItem is not ComboBoxItem item) return;
        
        if (Enum.TryParse<SortByOption>(item.Tag?.ToString(), out var sortBy))
        {
            ViewModel.SortBy = sortBy;
            UpdateRandomSortControls();
        }
    }

    private async void OnReshuffle(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
            await ViewModel.ReshuffleAsync();
    }

    private void UpdateRandomSortControls()
    {
        var random = ViewModel?.SortBy == SortByOption.Random;
        ReshuffleButton.Visibility = random ? Visibility.Visible : Visibility.Collapsed;
        SortOrderBtn.IsEnabled = !random;
    }
    
    private void OnToggleSortOrder(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        
        ViewModel.SortDescending = !ViewModel.SortDescending;
        UpdateSortOrderIcon();
    }
    
    private void UpdateGroupByCombo()
    {
        if (ViewModel is null) return;
        
        var index = ViewModel.GroupBy switch
        {
            GroupByOption.None => 0,
            GroupByOption.FileType => 1,
            GroupByOption.MediaType => 2,
            GroupByOption.YearTaken => 3,
            GroupByOption.MonthTaken => 4,
            GroupByOption.FileSize => 5,
            GroupByOption.ImageSize => 6,
            GroupByOption.Rating => 7,
            GroupByOption.Camera => 8,
            _ => 0
        };
        
        GroupByCombo.SelectedIndex = index;
    }
    
    private void UpdateSortByCombo()
    {
        if (ViewModel is null) return;
        
        var index = ViewModel.SortBy switch
        {
            SortByOption.FileName => 0,
            SortByOption.DateTaken => 1,
            SortByOption.DateModified => 2,
            SortByOption.FileSize => 3,
            SortByOption.Rating => 4,
            SortByOption.Random => 5,
            _ => 1
        };
        
        SortByCombo.SelectedIndex = index;
        UpdateRandomSortControls();
    }
    
    private void UpdateSortOrderIcon()
    {
        if (ViewModel is null) return;
        
        // &#xE014; = SortDown (descending), &#xE015; = SortUp (ascending)
        SortOrderIcon.Glyph = ViewModel.SortDescending ? "\uE014" : "\uE015";
        ToolTipService.SetToolTip(SortOrderBtn, 
            ViewModel.SortDescending ? "Descending" : "Ascending");
    }

    // Thumbnail size controls
    private void OnSizeSliderChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (PhotoGrid is null) return;
        if (ViewModel is not null)
            ViewModel.ThumbnailSize = e.NewValue;
        PhotoGrid.ItemSize = e.NewValue;
    }

    private void OnDecreaseSize(object sender, RoutedEventArgs e)
    {
        SizeSlider.Value = Math.Max(SizeSlider.Value - 40, 100);
    }

    private void OnIncreaseSize(object sender, RoutedEventArgs e)
    {
        SizeSlider.Value = Math.Min(SizeSlider.Value + 40, 400);
    }

    /// <summary>Raised when the user asks for a slideshow. The argument is the photo selection to
    /// use, or null to use the grid's current selection.</summary>
    public event EventHandler<IReadOnlyList<Core.Models.ImageEntry>?>? SlideshowRequested;

    internal event EventHandler<PhotoFuseSelection>? SelectedPhotoFuseRequested;
    internal Func<PhotoContextMenuTarget, bool, IEnumerable<VideoContextCommand>>? VideoContextCommands { get; set; }
    internal Func<PhotoContextMenuTarget, bool, VideoContextCommand, Task>? InvokeVideoContextCommandAsync { get; set; }

    private void OnSlideshowClick(object sender, RoutedEventArgs e) =>
        SlideshowRequested?.Invoke(this, null);

    public Task DeleteSelectedAsync() => DeleteItemsAsync(GetSelectedItems());

    public Task RotateSelectedAsync(bool clockwise) =>
        RotateItemsAsync(GetSelectedItems(), clockwise);

    private IReadOnlyList<ImageThumbnailViewModel> GetSelectedItems()
    {
        if (ViewModel is null) return Array.Empty<ImageThumbnailViewModel>();
        if (ViewModel.SelectedImages.Count > 0) return ViewModel.SelectedImages.ToArray();
        return ViewModel.SelectedImage is { } selected
            ? [selected]
            : Array.Empty<ImageThumbnailViewModel>();
    }

    private async Task DeleteItemsAsync(IReadOnlyList<ImageThumbnailViewModel> selected)
    {
        if (ViewModel is null || selected.Count == 0) return;
        var deleted = await App.ViewModel!.PhotoOps.DeleteToRecycleBinAsync(
            selected.Select(vm => vm.Entry));
        if (deleted.Count > 0)
            await ViewModel.LoadImagesAsync();
    }

    private async Task RotateItemsAsync(
        IReadOnlyList<ImageThumbnailViewModel> selected,
        bool clockwise)
    {
        if (selected.Count == 0) return;
        var paths = selected.Select(item => item.Entry.FilePath).ToArray();
        await App.ViewModel!.RunPhotoEditAsync(clockwise ? "rotate right" : "rotate left", paths, async copies =>
        {
            foreach (var copy in copies.Values)
                await Services.ImageEditRenderer.RenderRotatedAsync(copy, clockwise);
        });
    }

    // =================================================================
    //  Right-click context menu
    // =================================================================

    private void OnContextMenuRequested(object? sender, Controls.ContextMenuRequestedEventArgs e)
    {
        if (ViewModel is null || _isContextOperationRunning) return;

        var primary = e.PrimaryItem;
        var selected = ViewModel.SelectedImages.Count > 0
            ? ViewModel.SelectedImages.ToList()
            : new List<ImageThumbnailViewModel> { primary };
        var menu = new MenuFlyout();
        PopulatePhotoContextMenu(menu, primary, selected);
        if (menu.Items.Count > 0)
            menu.ShowAt(e.Source, e.Position);
        else
            App.ViewModel.StatusText = PhotoContextMenuStrings.Get("PhotoContextStale");
    }

    public void PopulateViewerContextMenu(MenuFlyout menu, PhotoContextMenuTarget target)
    {
        if (ViewModel is null || _isContextOperationRunning) return;
        var primary = new ImageThumbnailViewModel(target.Entry);
        PopulatePhotoContextMenu(menu, primary, [primary], target);
    }

    private bool _isContextOperationRunning;

    internal void PopulatePhotoContextMenu(
        MenuFlyout menu,
        ImageThumbnailViewModel primary,
        List<ImageThumbnailViewModel> selected,
        PhotoContextMenuTarget? viewerTarget = null)
    {
        menu.Items.Clear();
        if (!selected.Contains(primary)) return;
        bool isMulti = selected.Count > 1;
        bool isViewer = viewerTarget is not null;
        var selectedEntries = selected.Select(vm => vm.Entry).ToArray();
        var selection = new MediaMenuSelection(selectedEntries);
        string prefix = isViewer ? "Viewer" : "Grid";
        if (!selection.IsCurrent(selected)) return;

        bool CanExecute()
        {
            if (_isContextOperationRunning || ViewModel is null) return false;
            bool current = viewerTarget is not null
                ? viewerTarget.IsCurrent(App.ViewModel.ImageViewer.CurrentEntry)
                : !App.ViewModel.ImageViewer.IsOpen && selection.IsCurrent(selected) &&
                    selection.IsCurrent(GetSelectedItems());
            if (current) return true;
            App.ViewModel.StatusText = PhotoContextMenuStrings.Get("PhotoContextStale");
            return false;
        }

        void AddAction(MenuFlyoutItem item, Func<Task> action, string id, MenuFlyoutSubItem? parent = null)
        {
            AutomationProperties.SetAutomationId(item, prefix + id);
            item.Click += async (_, _) =>
            {
                if (!CanExecute()) return;
                _isContextOperationRunning = true;
                try
                {
                    await action();
                }
                catch (Exception ex)
                {
                    DebugLog.WriteLine($"[CONTEXT] {item.Text}: {ex}");
                    App.ViewModel.StatusText = PhotoContextMenuStrings.Format("PhotoContextFailed", item.Text, ex.Message);
                }
                finally
                {
                    _isContextOperationRunning = false;
                }
            };
            (parent?.Items ?? menu.Items).Add(item);
        }

        void AddSyncAction(MenuFlyoutItem item, Action action, string id)
        {
            AddAction(item, () =>
            {
                action();
                return Task.CompletedTask;
            }, id);
        }

        if (!isViewer && !isMulti)
        {
            AddSyncAction(new MenuFlyoutItem { Text = PhotoContextMenuStrings.Get("PhotoContextViewFile") }, () =>
            {
                App.ViewModel.ImageGrid.SelectedImage = primary;
                App.ViewModel.ImageGrid.OpenViewerCommand.Execute(null);
            }, "ViewFile");
        }
        if (selection.SingleVideo is { } video && VideoContextCommands is { } commands &&
            InvokeVideoContextCommandAsync is { } invoke)
        {
            var edit = new MenuFlyoutSubItem
            {
                Text = PhotoContextMenuStrings.Get("VideoContextEdit"),
                Icon = new SymbolIcon(Symbol.Edit)
            };
            AutomationProperties.SetAutomationId(edit, prefix + "EditVideo");
            foreach (var command in commands(video, isViewer))
            {
                MenuFlyoutItem item = command.IsChecked is bool value
                    ? new ToggleMenuFlyoutItem { IsChecked = value }
                    : new MenuFlyoutItem();
                item.Text = command.Text;
                AutomationProperties.SetName(item, command.Text);
                AddAction(item, () => invoke(video, isViewer, command), command.Id, edit);
            }
            if (edit.Items.Count > 0) menu.Items.Add(edit);
        }

        if (selection.PhotosOnly)
        {
            if (!isViewer)
            {
                AddSyncAction(new MenuFlyoutItem
                {
                    Text = ComparisonStrings.Get("ComparisonCompareMenu/Text"),
                    IsEnabled = PhotoComparisonSession.CanOpen(selectedEntries)
                }, OpenComparison, "Compare");
            }
            var slideshowItem = new MenuFlyoutItem
            {
                Text = isMulti ? $"Slideshow ({selected.Count})" : "Slideshow from here",
                Icon = new FontIcon { Glyph = "\uE786" },
                KeyboardAcceleratorTextOverride = "F11"
            };
            AddSyncAction(slideshowItem, () => SlideshowRequested?.Invoke(this, selectedEntries), "ContextSlideshow");
        }

        // Open with default
        var openWith = new MenuFlyoutItem { Text = PhotoContextMenuStrings.Get("PhotoContextOpenDefault") };
        AddAction(openWith, async () =>
        {
            foreach (var vm in selected) await Services.PhotoOperationsService.OpenWithDefaultAsync(vm.Entry.FilePath);
        }, "OpenDefault");

        // Open with → submenu of registered handlers for this extension
        if (selection.PhotosOnly || selection.HasCommonExtension)
            BuildOpenWithSubMenu(menu, primary, selected, CanExecute, prefix);

        // Open file location
        var reveal = new MenuFlyoutItem { Text = PhotoContextMenuStrings.Get("PhotoContextOpenLocation") };
        AddSyncAction(reveal, () => Services.PhotoOperationsService.RevealInExplorer(primary.Entry.FilePath), "OpenLocation");

        menu.Items.Add(new MenuFlyoutSeparator());

        if (selection.PhotosOnly)
        {
            // Set as desktop background — single only
            var wallpaper = new MenuFlyoutItem { Text = "Set as desktop background" };
            wallpaper.IsEnabled = !isMulti && PhotoContextMenuTarget.SupportsWallpaper(primary.Entry);
            AddSyncAction(wallpaper, () =>
            {
                if (!Services.PhotoOperationsService.SetAsDesktopBackground(primary.Entry.FilePath))
                    App.ViewModel.StatusText = PhotoContextMenuStrings.Get("PhotoContextWallpaperFailed");
            }, "Wallpaper");

            bool canRotate = viewerTarget?.CanRotate ??
                selected.All(vm => PhotoContextMenuTarget.SupportsRotation(vm.Entry));
            var rotateRight = new MenuFlyoutItem { Text = "Rotate right", IsEnabled = canRotate };
            AddAction(rotateRight, () => RotateItemsAsync(selected, clockwise: true), "RotateRight");

            var rotateLeft = new MenuFlyoutItem { Text = "Rotate left", IsEnabled = canRotate };
            AddAction(rotateLeft, () => RotateItemsAsync(selected, clockwise: false), "RotateLeft");

            var resize = new MenuFlyoutItem
            {
                Text = isMulti ? ResourceStrings.Format("ResizeExportCopiesMenuCount", selected.Count)
                    : ResourceStrings.Get("ResizeExportCopiesMenu"),
                IsEnabled = !_isExporting
            };
            AddAction(resize, () => ShowResizeExportAsync(selected), "ResizeExportSelection");
            if (!isViewer) AutomationProperties.SetAutomationId(resize, "ResizeExportSelection");

            var stitch = new MenuFlyoutItem
            {
                Text = PanoramaStrings.Get("PanoramaMenuAction"),
                Icon = new FontIcon { Glyph = "\uE91B" },
                IsEnabled = selected.Count >= 2 &&
                    selected.Count <= Core.Services.PanoramaStitchingService.MaximumSourceCount &&
                    !_isStitching
            };
            AddAction(stitch, () => ShowPanoramaPreviewAsync(selected), "StitchPanoramaSelection");
            AutomationProperties.SetAutomationId(stitch, "StitchPanoramaSelection");

            if (!isViewer && isMulti)
            {
                AddAction(new MenuFlyoutItem { Text = PhotoFuseStrings.Get("FuseSelectedMenu") }, async () =>
                {
                    var fuse = new PhotoFuseSelection(primary.Entry, selectedEntries);
                    var prompt = new TextBlock
                    {
                        Text = PhotoFuseStrings.Format("FuseSelectedConfirm", fuse.Basis.FileName, fuse.Donors.Count),
                        TextWrapping = TextWrapping.Wrap
                    };
                    var result = await DialogService.Instance.ConfirmAsync(this, PhotoFuseStrings.Get("FuseSelectedTitle"),
                        prompt, PhotoFuseStrings.Get("FuseSelectedStart"), PhotoFuseStrings.Get("FuseSelectedCancel"));
                    if (result == ContentDialogResult.Primary)
                        SelectedPhotoFuseRequested?.Invoke(this, fuse);
                }, "SelectedPhotoFuse");
            }

            var share = new MenuFlyoutItem
            {
                Text = ShareStrings.Get("ShareAction"),
                Icon = new FontIcon { Glyph = "\uE72D" },
                IsEnabled = !_isSharing
            };
            AutomationProperties.SetName(share, ShareStrings.Get("ShareAction"));
            AddAction(share, () => ShowPhotoShareAsync(selected), "ShareSelection");
            if (!isViewer) AutomationProperties.SetAutomationId(share, "ShareSelection");

            menu.Items.Add(new MenuFlyoutSeparator());

            var editViewModel = App.ViewModel;
            if (!isViewer && isMulti)
            {
                AddAction(new MenuFlyoutItem
                {
                    Text = PhotoContextMenuStrings.Get("BatchAutoAdjustAction"),
                    IsEnabled = editViewModel?.EditHistory.IsBusy == false
                }, () => ShowAutoAdjustAsync(App.ViewModel, selectedEntries), "AutoAdjust");
            }
            var copyEdits = new MenuFlyoutItem
            {
                Text = PhotoContextMenuStrings.Get("EditCopySettings")
            };
            AddAction(copyEdits, async () =>
            {
                if (editViewModel is null) return;
                var groups = await EditSettingGroupDialog.ShowAsync(
                    XamlRoot, ActualTheme,
                    PhotoContextMenuStrings.Get("EditChooseGroupsTitle"),
                    EditSettingGroupDialog.AvailableForPhoto(primary.Entry.FilePath),
                    includeName: false);
                if (groups is not null)
                    await editViewModel.CopyEditGroupsAsync(primary.Entry, groups.Groups);
            }, "CopyEditSettings");

            var pasteEdits = new MenuFlyoutItem
            {
                Text = PhotoContextMenuStrings.Get("EditPasteSettings"),
                IsEnabled = editViewModel?.EditClipboard is not null
            };
            AddAction(pasteEdits, async () =>
            {
                if (editViewModel?.EditClipboard is not { } clipboard) return;
                var groups = await EditSettingGroupDialog.ShowAsync(
                    XamlRoot, ActualTheme,
                    PhotoContextMenuStrings.Get("EditChooseGroupsTitle"),
                    clipboard.Groups,
                    includeName: false);
                if (groups is not null)
                    await editViewModel.PasteEditGroupsAsync(selectedEntries, groups.Groups);
            }, "PasteEditSettings");

            var syncEdits = new MenuFlyoutItem
            {
                Text = PhotoContextMenuStrings.Get("EditSyncSettings"),
                IsEnabled = isMulti
            };
            AddAction(syncEdits, async () =>
            {
                if (editViewModel is null) return;
                var groups = await EditSettingGroupDialog.ShowAsync(
                    XamlRoot, ActualTheme,
                    PhotoContextMenuStrings.Get("EditChooseGroupsTitle"),
                    EditSettingGroupDialog.AvailableForPhoto(primary.Entry.FilePath),
                    includeName: false);
                if (groups is not null)
                    await editViewModel.SyncEditGroupsAsync(primary.Entry, selectedEntries, groups.Groups);
            }, "SyncEditSettings");

            menu.Items.Add(new MenuFlyoutSeparator());
        }

        // Flag / Unflag — mirrors the F shortcut. A mixed selection is flagged first.
        bool allFlagged = selected.All(vm => vm.Entry.IsFlagged);
        string flagKey = allFlagged ? "PhotoContextUnflag" : "PhotoContextFlag";
        var flagItem = new MenuFlyoutItem
        {
            Text = isMulti ? PhotoContextMenuStrings.Format(flagKey + "Count", selected.Count)
                : PhotoContextMenuStrings.Get(flagKey),
            Icon = new FontIcon { Glyph = "\uE129" },
            KeyboardAcceleratorTextOverride = "F"
        };
        AddAction(flagItem, () => App.ViewModel.ImageGrid.SetFlagAsync(selected, !allFlagged), "Flag");

        menu.Items.Add(new MenuFlyoutSeparator());

        // Copy
        var copy = new MenuFlyoutItem
        {
            Text = isMulti ? PhotoContextMenuStrings.Format("PhotoContextCopyCount", selected.Count)
                : PhotoContextMenuStrings.Get("PhotoContextCopy")
        };
        AddAction(copy, async () =>
        {
            await Services.PhotoOperationsService.CopyFilesToClipboardAsync(selected.Select(vm => vm.Entry.FilePath));
        }, "Copy");

        if (!isMulti && !string.IsNullOrWhiteSpace(primary.Entry.FilePath))
        {
            var copyFullPath = new MenuFlyoutItem
            {
                Text = PhotoContextMenuStrings.Get("PhotoContextCopyFullPath"),
                Icon = new FontIcon { Glyph = "\uE8C8" }
            };
            AddSyncAction(copyFullPath, () =>
                App.ViewModel.StatusText = Services.PhotoClipboardService.CopyText(
                    primary.Entry.FilePath, "full path"), "CopyFullPath");
        }

        if (viewerTarget?.CanRenameOrDelete != false)
        {
            var delete = new MenuFlyoutItem
            {
                Text = isMulti ? PhotoContextMenuStrings.Format("PhotoContextDeleteCount", selected.Count)
                    : PhotoContextMenuStrings.Get("PhotoContextDelete")
            };
            AddAction(delete, DeleteAsync, "Delete");

            var rename = new MenuFlyoutItem
            {
                Text = isMulti ? PhotoContextMenuStrings.Format("PhotoContextRenameCount", selected.Count)
                    : PhotoContextMenuStrings.Get("PhotoContextRename")
            };
            AddAction(rename, () => viewerTarget is null
                ? RenameEntriesAsync(selectedEntries)
                : ShowRenameDialogAsync(primary.Entry, viewerTarget), "Rename");
        }

        // Properties — single only (shell dialog is one-file-at-a-time)
        if (!isMulti)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var props = new MenuFlyoutItem { Text = PhotoContextMenuStrings.Get("PhotoContextProperties") };
            AddSyncAction(props, () => Services.PhotoOperationsService.ShowPropertiesDialog(primary.Entry.FilePath), "Properties");
        }

        async Task DeleteAsync()
        {
            async Task RecycleAsync()
            {
                var ops = App.ViewModel.PhotoOps;
                var deleted = await ops.DeleteToRecycleBinAsync(selected.Select(vm => vm.Entry));
                if (deleted.Count > 0)
                {
                    await App.ViewModel.ImageGrid.LoadImagesAsync();
                    if (isViewer)
                        App.ViewModel.StatusText = PhotoContextMenuStrings.Get("PhotoContextRecycled");
                }
                else if (isViewer)
                {
                    App.ViewModel.StatusText = PhotoContextMenuStrings.Get("PhotoContextNotRecycled");
                }
            }

            if (viewerTarget is not null)
            {
                async Task<bool> ConfirmAsync()
                {
                    var result = await DialogService.Instance.ConfirmDestructiveAsync(
                        this,
                        PhotoContextMenuStrings.Get("PhotoContextRecycleTitle"),
                        primary.Entry.FilePath,
                        PhotoContextMenuStrings.Get("PhotoContextRecycle"),
                        PhotoContextMenuStrings.Get("PhotoContextCancel"));
                    return result == ContentDialogResult.Primary;
                }

                var result = await viewerTarget.ExecuteConfirmedAsync(
                    () => App.ViewModel.ImageViewer.CurrentEntry, ConfirmAsync, RecycleAsync);
                if (result != ConfirmedPhotoActionResult.Completed)
                {
                    App.ViewModel.StatusText = result == ConfirmedPhotoActionResult.Stale
                        ? FileChangeUnavailableMessage(viewerTarget)
                        : PhotoContextMenuStrings.Get("PhotoContextCancelled");
                }
                return;
            }
            await RecycleAsync();
        }
    }

    private static string FileChangeUnavailableMessage(PhotoContextMenuTarget target) =>
        PhotoContextMenuStrings.Get(target.CanRenameOrDelete ? "PhotoContextStale" : "VideoContextFileBusy");

    private async Task ShowPanoramaPreviewAsync(
        IReadOnlyList<ImageThumbnailViewModel> selected)
    {
        if (_isStitching || selected.Count < 2 ||
            selected.Count > Core.Services.PanoramaStitchingService.MaximumSourceCount)
            return;

        _isStitching = true;
        using var cancellation = new System.Threading.CancellationTokenSource();
        var progressLabel = new TextBlock
        {
            Text = PanoramaStrings.Get("PanoramaProgressStarting"),
            TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetAutomationId(progressLabel, "PanoramaProgress");
        AutomationProperties.SetName(
            progressLabel,
            PanoramaStrings.Get("PanoramaProgressAutomationName"));
        AutomationProperties.SetLiveSetting(
            progressLabel,
            Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0
        };
        var previewImage = new Image
        {
            Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform
        };
        AutomationProperties.SetName(
            previewImage,
            PanoramaStrings.Get("PanoramaPreviewAutomationName"));
        var previewWidth = Math.Min(1000, Math.Max(240, XamlRoot.Size.Width - 120));
        var previewHeight = Math.Min(400, Math.Max(160, XamlRoot.Size.Height * 0.4));
        var previewScroll = new ScrollViewer
        {
            Content = previewImage,
            Width = previewWidth,
            Height = previewHeight,
            ZoomMode = ZoomMode.Enabled,
            MinZoomFactor = 1,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(previewScroll, "PanoramaPreviewScroll");
        AutomationProperties.SetName(
            previewScroll, PanoramaStrings.Get("PanoramaPreviewAutomationName"));
        var zoom = new Slider
        {
            Header = PanoramaStrings.Get("PanoramaZoom"),
            Minimum = 1,
            Maximum = 16,
            Value = 1,
            StepFrequency = 0.25,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(zoom, "PanoramaZoom");
        AutomationProperties.SetName(zoom, PanoramaStrings.Get("PanoramaZoom"));
        zoom.ValueChanged += (_, args) =>
            previewScroll.ChangeView(null, null, (float)args.NewValue);
        previewScroll.ViewChanged += (_, args) =>
        {
            if (!args.IsIntermediate && Math.Abs(zoom.Value - previewScroll.ZoomFactor) > 0.01)
                zoom.Value = previewScroll.ZoomFactor;
        };
        var dialog = new ContentDialog
        {
            Title = PanoramaStrings.Get("PanoramaStitchTitle"),
            Content = new StackPanel
            {
                Spacing = 12,
                Children = { progressLabel, progressBar, previewScroll, zoom }
            },
            PrimaryButtonText = PanoramaStrings.Get("PanoramaSaveButton"),
            CloseButtonText = PanoramaStrings.Get("PanoramaCancelButton"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme
        };
        dialog.Resources["ContentDialogMaxWidth"] = previewWidth + 48;
        var panoramaReady = false;
        dialog.Closing += (_, _) =>
        {
            if (!panoramaReady)
                cancellation.Cancel();
        };

        var paths = selected.Select(vm => vm.Entry.FilePath).ToArray();
        var progress = new Progress<Core.Services.PanoramaStitchProgress>(update =>
        {
            if (cancellation.IsCancellationRequested)
                return;
            progressLabel.Text = PanoramaStrings.Format(
                "PanoramaProgress", update.Stage, update.Percent);
            progressBar.Value = update.Percent;
        });

        Windows.Foundation.IAsyncOperation<ContentDialogResult>? showing = null;
        try
        {
            showing = dialog.ShowAsync();
            Core.Services.PanoramaStitchResult panorama;
            try
            {
                panorama = await Core.Services.PanoramaStitchingService.CreatePreviewAsync(
                    paths, progress, cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                await showing;
                App.ViewModel.StatusText = PanoramaStrings.Get("PanoramaCancelled");
                return;
            }
            catch (Exception ex)
            {
                DebugLog.WriteLine($"[PANORAMA] Preview failed: {ex}");
                progressLabel.Text = PanoramaStrings.Format("PanoramaPreviewFailed", ex.Message);
                progressBar.Visibility = Visibility.Collapsed;
                dialog.PrimaryButtonText = "";
                dialog.IsPrimaryButtonEnabled = false;
                dialog.CloseButtonText = PanoramaStrings.Get("PanoramaCloseButton");
                await showing;
                App.ViewModel.StatusText = PanoramaStrings.Format("PanoramaFailed", ex.Message);
                return;
            }

            cancellation.Token.ThrowIfCancellationRequested();
            using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                panorama.Pixels.AsBuffer(),
                BitmapPixelFormat.Bgra8,
                panorama.Width,
                panorama.Height,
                BitmapAlphaMode.Ignore);
            var bitmapSource = new SoftwareBitmapSource();
            await bitmapSource.SetBitmapAsync(bitmap);
            previewImage.Source = bitmapSource;
            var previewScale = Math.Min(1, Math.Min(
                previewWidth / panorama.Width, previewHeight / panorama.Height));
            previewImage.Width = panorama.Width * previewScale;
            previewImage.Height = panorama.Height * previewScale;
            previewScroll.MaxZoomFactor = (float)Math.Max(16, 1 / previewScale);
            zoom.Maximum = previewScroll.MaxZoomFactor;
            previewScroll.Visibility = Visibility.Visible;
            zoom.Visibility = Visibility.Visible;
            progressBar.Visibility = Visibility.Collapsed;
            progressLabel.Text = PanoramaStrings.Format(
                "PanoramaPreviewDetails",
                panorama.Width,
                panorama.Height,
                panorama.InlierCount,
                panorama.MatchCount,
                panorama.InlierRatio,
                panorama.SourcePaths.Count,
                panorama.OutputScale,
                panorama.RetainedArea);
            dialog.Title = PanoramaStrings.Get("PanoramaReviewTitle");
            dialog.IsPrimaryButtonEnabled = true;
            panoramaReady = true;
            var decision = await showing;
            if (decision != ContentDialogResult.Primary)
            {
                App.ViewModel.StatusText = PanoramaStrings.Get("PanoramaSaveNotStarted");
                return;
            }

            using var saveCancellation = new System.Threading.CancellationTokenSource();
            var saveLabel = new TextBlock
            {
                Text = PanoramaStrings.Get("PanoramaEncodingProgress"),
                TextWrapping = TextWrapping.Wrap
            };
            AutomationProperties.SetAutomationId(saveLabel, "PanoramaSaveProgress");
            AutomationProperties.SetName(
                saveLabel,
                PanoramaStrings.Get("PanoramaSaveProgressAutomationName"));
            var saveDialog = new ContentDialog
            {
                Title = PanoramaStrings.Get("PanoramaSavingTitle"),
                Content = new StackPanel
                {
                    Spacing = 12,
                    Children =
                    {
                        saveLabel,
                        new ProgressBar { IsIndeterminate = true }
                    }
                },
                CloseButtonText = PanoramaStrings.Get("PanoramaCancelButton"),
                XamlRoot = XamlRoot,
                RequestedTheme = ActualTheme
            };
            var saveFinished = false;
            saveDialog.Closing += (_, args) =>
            {
                if (saveFinished)
                    return;
                args.Cancel = true;
                saveCancellation.Cancel();
                saveLabel.Text = PanoramaStrings.Get("PanoramaSaveCancelling");
            };
            var showingSave = saveDialog.ShowAsync();
            string outputPath;
            try
            {
                outputPath = await Core.Services.PanoramaStitchingService.SaveAsync(
                    panorama, saveCancellation.Token);
            }
            catch (OperationCanceledException) when (saveCancellation.IsCancellationRequested)
            {
                App.ViewModel.StatusText = PanoramaStrings.Get("PanoramaSaveCancelled");
                return;
            }
            finally
            {
                saveFinished = true;
                saveDialog.Hide();
                await showingSave;
            }

            try
            {
                await App.ViewModel.IndexPanoramaAsync(outputPath);
            }
            catch (Exception ex)
            {
                DebugLog.WriteLine($"[PANORAMA] Indexing saved output failed: {ex}");
                App.ViewModel.StatusText =
                    PanoramaStrings.Format(
                        "PanoramaSavedButNotIndexed", outputPath, ex.Message);
                await DialogService.Instance.ErrorAsync(
                    this,
                    PanoramaStrings.Get("PanoramaSavedButNotIndexedTitle"),
                    new TextBlock
                    {
                        Text = App.ViewModel.StatusText,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    },
                    PanoramaStrings.Get("PanoramaCloseButton"));
                return;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            dialog.Hide();
            if (showing is not null)
                await showing;
            App.ViewModel.StatusText = PanoramaStrings.Get("PanoramaCancelled");
        }
        catch (Exception ex)
        {
            dialog.Hide();
            if (showing is not null)
                await showing;
            DebugLog.WriteLine($"[PANORAMA] Save failed: {ex}");
            App.ViewModel.StatusText = PanoramaStrings.Format("PanoramaSaveFailed", ex.Message);
            await DialogService.Instance.ErrorAsync(
                this,
                PanoramaStrings.Get("PanoramaSaveFailedTitle"),
                new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap },
                PanoramaStrings.Get("PanoramaCloseButton"));
        }
        finally
        {
            dialog.Hide();
            _isStitching = false;
        }
    }

    private async void OnShareClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
            await ShowPhotoShareAsync(ViewModel.SelectedImages.ToArray());
    }

    private async Task ShowPhotoShareAsync(IReadOnlyList<ImageThumbnailViewModel> selected)
    {
        if (_isSharing) return;
        _isSharing = true;
        try
        {
            var snapshot = selected.ToArray();
            if (snapshot.Length is < 1 or > Core.Services.PhotoSharePreparationService.MaximumPhotos ||
                snapshot.Any(vm => vm.Entry.MediaType != MediaType.Image))
            {
                await ShareDialog(ShareStrings.Get("ShareSelectionLimit")).ShowAsync();
                return;
            }

            var paths = snapshot.Select(vm => vm.Entry.FilePath).ToArray();

            var confirmation = ShareDialog(ShareStrings.Format("SharePolicy", snapshot.Length));
            confirmation.PrimaryButtonText = ShareStrings.Get("ShareWindowsButton");
            confirmation.SecondaryButtonText = ShareStrings.Get("ShareEmailButton");
            confirmation.CloseButtonText = ShareStrings.Get("ShareCancel");
            confirmation.DefaultButton = ContentDialogButton.Primary;
            var choice = await confirmation.ShowAsync();
            if (choice == ContentDialogResult.None) return;

            using var cancellation = new System.Threading.CancellationTokenSource();
            var label = new TextBlock { Text = ShareStrings.Get("SharePreparing"), TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetAutomationId(label, "ShareProgress");
            AutomationProperties.SetLiveSetting(label, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            var progressDialog = ShareDialog("");
            progressDialog.Content = label;
            progressDialog.CloseButtonText = ShareStrings.Get("ShareCancel");
            var finished = false;
            progressDialog.Closing += (_, args) =>
            {
                if (finished) return;
                args.Cancel = true;
                cancellation.Cancel();
                label.Text = ShareStrings.Get("ShareCancelling");
            };
            var progress = new Progress<Core.Services.ImageExportProgress>(update =>
            {
                if (!cancellation.IsCancellationRequested)
                    label.Text = ShareStrings.Format("ShareProgress", update.Completed, update.Total, update.FileName);
            });
            var showing = progressDialog.ShowAsync();
            Core.Services.PreparedPhotoShare prepared;
            try
            {
                prepared = await Task.Run(() => new Core.Services.PhotoSharePreparationService()
                    .PrepareAsync(paths, progress, cancellation.Token, RenderExportRecipeAsync));
            }
            finally
            {
                finished = true;
                progressDialog.Hide();
                await showing;
            }

            using (prepared)
            {
                var result = prepared.Result;
                if (result.IsCancelled || cancellation.IsCancellationRequested)
                {
                    App.ViewModel.StatusText = ShareStrings.Get("ShareCancelled");
                    return;
                }
                if (result.Failures.Count > 0)
                {
                    var details = ShareStrings.Format("SharePartial", result.ExportedPaths.Count, result.Failures.Count) +
                        "\n\n" + string.Join("\n", result.Failures.Select(f => $"{f.SourcePath}: {f.Message}"));
                    var partial = ShareDialog(details);
                    partial.CloseButtonText = ShareStrings.Get("ShareCancel");
                    if (result.ExportedPaths.Count > 0)
                        partial.PrimaryButtonText = ShareStrings.Get("ShareContinue");
                    if (await partial.ShowAsync() != ContentDialogResult.Primary) return;
                }
                if (choice == ContentDialogResult.Primary)
                {
                    try
                    {
                        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow!);
                        await _shareService.ShowAsync(hwnd, result.ExportedPaths, ShareStrings.Get("ShareTitle"));
                        prepared.RetainForHandoff();
                        App.ViewModel.StatusText = ShareStrings.Get("ShareSheetOpened");
                        return;
                    }
                    catch (Exception ex)
                    {
                        DebugLog.WriteLine($"[SHARE] Windows share UI unavailable: {ex}");
                        var fallback = ShareDialog(ShareStrings.Format("ShareUnavailable", ex.Message));
                        fallback.PrimaryButtonText = ShareStrings.Get("ShareEmailButton");
                        if (await fallback.ShowAsync() != ContentDialogResult.Primary) return;
                    }
                }

                // Retain before launching either external app: even a partially successful
                // launch can leave a draft that needs the copies later.
                prepared.RetainForHandoff();
                var email = await PhotoShareService.OpenEmailAsync(prepared.Folder);
                var message = ShareStrings.Get("ShareManualAttachment") + "\n\n" + prepared.Folder;
                if (!email.FolderOpened) message += "\n\n" + ShareStrings.Get("ShareFolderFailed");
                if (!email.DraftOpened) message += "\n\n" + ShareStrings.Get("ShareMailFailed");
                App.ViewModel.StatusText = ShareStrings.Get("ShareManualAttachment");
                await ShareDialog(message).ShowAsync();
            }
        }
        catch (OperationCanceledException)
        {
            App.ViewModel.StatusText = ShareStrings.Get("ShareCancelled");
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"[SHARE] {ex}");
            App.ViewModel.StatusText = ShareStrings.Format("ShareFailed", ex.Message);
            await ShareDialog(App.ViewModel.StatusText).ShowAsync();
        }
        finally
        {
            _isSharing = false;
        }
    }

    private static async Task<Core.Services.ImageExportPixels> RenderExportRecipeAsync(
        string path, Core.Models.EditParameters parameters, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pixels = await Services.ViewerEffectService.RenderAsync(path, parameters, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new(pixels.Width, pixels.Height, pixels.Pixels);
    }

    private ContentDialog ShareDialog(string message) => new()
    {
        Title = ShareStrings.Get("ShareTitle"),
        Content = new ScrollViewer
        {
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            MaxHeight = 400
        },
        CloseButtonText = ShareStrings.Get("ShareClose"),
        XamlRoot = XamlRoot,
        RequestedTheme = ActualTheme
    };

    private async Task ShowResizeExportAsync(IReadOnlyList<ImageThumbnailViewModel> selected)
    {
        if (_isExporting) return;
        _isExporting = true;
        try
        {
            // Snapshot paths before opening a dialog; navigation or selection changes must not
            // change which photos belong to this batch.
            var paths = selected.Select(vm => vm.Entry.FilePath).ToArray();
            var optionsDialog = new ResizeExportDialog(paths.Length)
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ActualTheme
            };
            if (await optionsDialog.ShowAsync() != ContentDialogResult.Primary)
                return;

            var outputFolder = optionsDialog.OutputFolder;
            var options = optionsDialog.Options;
            using var cancellation = new System.Threading.CancellationTokenSource();
            var bar = new ProgressBar { Minimum = 0, Maximum = paths.Length, Value = 0 };
            AutomationProperties.SetAutomationId(bar, "ExportProgress");
            var label = new TextBlock { Text = $"Exporting 0 of {paths.Length:N0}", TextWrapping = TextWrapping.Wrap };
            var progressDialog = new ContentDialog
            {
                Title = "Exporting resized copies",
                CloseButtonText = "Cancel",
                XamlRoot = XamlRoot,
                RequestedTheme = ActualTheme,
                Content = new StackPanel { Spacing = 16, Children = { label, bar } }
            };
            var exportFinished = false;
            progressDialog.Closing += (_, args) =>
            {
                if (exportFinished) return;
                args.Cancel = true;
                cancellation.Cancel();
                label.Text = "Cancelling after the current operation...";
            };
            var progress = new Progress<Core.Services.ImageExportProgress>(update =>
            {
                bar.Value = update.Completed;
                if (!cancellation.IsCancellationRequested)
                    label.Text = $"Exporting {update.Completed:N0} of {update.Total:N0}: {update.FileName}";
            });
            var showingProgress = progressDialog.ShowAsync();
            Core.Services.ImageExportResult result;
            try
            {
                result = await Task.Run(() => Core.Services.ImageExportService.ExportAsync(
                    paths, outputFolder, options, progress, cancellation.Token, RenderExportRecipeAsync));
            }
            finally
            {
                exportFinished = true;
                progressDialog.Hide();
                await showingProgress;
            }

            var summary = $"{(result.IsCancelled ? "Export cancelled." : "Export complete.")} " +
                $"{result.ExportedPaths.Count:N0} exported, {result.Failures.Count:N0} failed.";
            App.ViewModel.StatusText = summary;
            var details = summary;
            if (result.Failures.Count > 0)
                details += "\n\n" + string.Join("\n", result.Failures.Select(failure =>
                    $"{failure.SourcePath}: {failure.Message}"));
            await DialogService.Instance.ErrorAsync(
                this,
                result.Failures.Count > 0 ? "Export finished with errors" : "Resize and export",
                new ScrollViewer
                {
                    Content = new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap },
                    MaxHeight = 400
                },
                "OK");
        }
        catch (Exception ex)
        {
            DebugLog.WriteDebugLine($"[EXPORT] {ex}");
            App.ViewModel.StatusText = $"Resize and export failed: {ex.Message}";
        }
        finally
        {
            _isExporting = false;
        }
    }

    private static void BuildOpenWithSubMenu(
        MenuFlyout menu,
        ViewModels.ImageThumbnailViewModel primary,
        List<ViewModels.ImageThumbnailViewModel> selected,
        Func<bool> canExecute,
        string automationPrefix)
    {
        var ext = System.IO.Path.GetExtension(primary.Entry.FilePath);
        var subFlyout = new MenuFlyoutSubItem { Text = PhotoContextMenuStrings.Get("PhotoContextOpenWith") };
        AutomationProperties.SetAutomationId(subFlyout, automationPrefix + "OpenWith");

        try
        {
            var handlers = Services.OpenWithHelper.EnumerateHandlers(ext);
            // Deduplicate by UI name to avoid showing the same app multiple times
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in handlers)
            {
                if (!seen.Add(h.UIName)) continue;
                var item = new MenuFlyoutItem { Text = h.UIName };
                AutomationProperties.SetAutomationId(item, automationPrefix + "OpenWithApp" + seen.Count);
                item.Click += (_, _) =>
                {
                    if (!canExecute()) return;
                    var paths = selected.Select(vm => vm.Entry.FilePath).ToList();
                    Services.OpenWithHelper.Invoke(h, paths);
                };
                subFlyout.Items.Add(item);
            }
        }
        catch (Exception ex)
        {
            DebugLog.WriteDebugLine($"[OPS] OpenWith enumeration failed: {ex.Message}");
        }

        if (subFlyout.Items.Count > 0)
            subFlyout.Items.Add(new MenuFlyoutSeparator());

        var chooseAnother = new MenuFlyoutItem { Text = PhotoContextMenuStrings.Get("PhotoContextChooseApp") };
        AutomationProperties.SetAutomationId(chooseAnother, automationPrefix + "ChooseAnotherApp");
        chooseAnother.Click += (_, _) =>
        {
            if (!canExecute()) return;
            // Multi-file → the dialog only takes one file, use the primary
            Services.OpenWithHelper.ShowOpenWithDialog(primary.Entry.FilePath);
        };
        subFlyout.Items.Add(chooseAnother);

        menu.Items.Add(subFlyout);
    }

    public async Task RenameSelectedAsync()
    {
        if (ViewModel is null) return;
        var entries = ViewModel.SelectedImages.Select(vm => vm.Entry).ToArray();
        if (entries.Length == 0 && ViewModel.SelectedImage is { } primary)
            entries = [primary.Entry];
        await RenameEntriesAsync(entries);
    }

    private async Task RenameEntriesAsync(IReadOnlyList<Core.Models.ImageEntry> entries)
    {
        if (ViewModel is null || entries.Count == 0) return;
        if (entries.Count == 1)
        {
            await ShowRenameDialogAsync(entries[0]);
            return;
        }

        var dialog = new BatchRenameDialog(entries) { XamlRoot = XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await App.ViewModel!.PhotoOps.RenameBatchAsync(dialog.Preview);
        }
        catch (Exception ex)
        {
            DebugLog.WriteDebugLine($"[OPS] Batch rename failed: {ex}");
            await DialogService.Instance.ErrorAsync(this, "Rename failed", ex, "OK");
        }
        finally
        {
            ViewModel.UpdateSelection(ViewModel.SelectedImages.ToArray(), ViewModel.SelectedImage);
            await ViewModel.LoadImagesAsync();
        }
    }

    private async Task ShowRenameDialogAsync(Core.Models.ImageEntry entry, PhotoContextMenuTarget? viewerTarget = null)
    {
        if (ViewModel is null) return;

        var box = new TextBox
        {
            Text = System.IO.Path.GetFileNameWithoutExtension(entry.FileName),
            SelectionStart = 0,
            SelectionLength = System.IO.Path.GetFileNameWithoutExtension(entry.FileName).Length
        };

        var dialog = new ContentDialog
        {
            Title = "Rename file",
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = $"Current: {entry.FileName}", Opacity = 0.7 },
                    box
                }
            },
            PrimaryButtonText = "Rename",
            SecondaryButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot
        };

        async Task<bool> ConfirmAsync() => await dialog.ShowAsync() == ContentDialogResult.Primary;
        if (viewerTarget is not null)
        {
            var result = await viewerTarget.ExecuteConfirmedAsync(
                () => App.ViewModel.ImageViewer.CurrentEntry, ConfirmAsync,
                () => RenameFileAsync(entry, box.Text, isViewer: true));
            if (result == ConfirmedPhotoActionResult.Stale)
                App.ViewModel.StatusText = FileChangeUnavailableMessage(viewerTarget);
        }
        else if (await ConfirmAsync())
        {
            await RenameFileAsync(entry, box.Text, isViewer: false);
        }
    }

    private async Task RenameFileAsync(ImageEntry entry, string name, bool isViewer)
    {
        if (ViewModel is null) return;
        var newName = name.Trim();
        if (string.IsNullOrWhiteSpace(newName)) return;

        var ops = App.ViewModel.PhotoOps;
        var newPath = await ops.RenameAsync(entry, newName);
        if (newPath == null)
        {
            await DialogService.Instance.ErrorAsync(
                this,
                "Rename failed",
                "Couldn't rename file. The name may be invalid or a file with that name already exists.",
                "OK");
            return;
        }

        // Refresh the metadata panel for the renamed entry
        if (ViewModel.SelectedImage?.Entry == entry)
        {
            App.ViewModel.MetadataPanel.ShowMetadata(entry);
        }
        ViewModel.UpdateSelection(ViewModel.SelectedImages.ToArray(), ViewModel.SelectedImage);
        await ViewModel.LoadImagesAsync();
        if (isViewer && App.ViewModel.ImageViewer.CurrentEntry is { } current &&
            string.Equals(current.FilePath, entry.FilePath, StringComparison.OrdinalIgnoreCase))
            await App.ViewModel.ImageViewer.ReloadCurrentImageAsync();
    }
}
