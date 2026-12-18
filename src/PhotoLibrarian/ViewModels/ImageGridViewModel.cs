// Copyright (c) Duncan Lawler. All Rights Reserved.

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using PhotoLibrarian.Core.Data;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Diagnostics;
using PhotoLibrarian.Services;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;

namespace PhotoLibrarian.ViewModels;

/// <summary>
/// Represents a group of photos with a header
/// </summary>
public partial class PhotoGroup : ObservableObject
{
    [ObservableProperty]
    private string _header = string.Empty;
    
    [ObservableProperty]
    private ObservableCollection<ImageThumbnailViewModel> _items = [];
    
    public int Count => Items.Count;
}

internal enum LibraryGridState
{
    Hidden,
    FirstUse,
    Indexing,
    EmptyFolder,
    NoMatches,
    SelectFolder
}

public partial class ImageGridViewModel : ObservableObject
{
    private readonly ImageRepository _imageRepo;
    private readonly TagRepository _tagRepo;
    private readonly FaceRepository _faceRepo;
    private readonly ImageSearchRepository _searchRepo;
    private readonly FolderScannerService _scanner;
    private readonly MetadataReaderService _metadataReader;
    private readonly MainViewModel _main;
    private readonly GridLayoutSettingsStore? _layoutSettingsStore;
    private List<string>? _currentFolderFilters; // Changed to support multiple folders
    private bool _currentDateRootSelected; // Root "Dates" node selected (show all dated images)
    private List<int>? _currentYearFilters;
    private List<(int Year, int Month)>? _currentMonthFilters;
    private bool _currentPeopleRootSelected;
    private List<long>? _currentPersonFilters;
    private bool _currentTagRootSelected; // Root "Tags" node selected (show all tagged images)
    private List<string>? _currentTagFilters;
    private bool _currentFlaggedSelected; // "Flagged" node selected (show flagged working set)
    private bool _currentNotTaggedSelected;
    private List<string>? _currentColorLabelFilters;
    private string _searchText = "";
    private IReadOnlyList<ImageEntry> _searchScope = [];
    private int _groupingVersion;
    private int _gridDataUpdateDepth;
    private string? _currentSortBy = "date_taken";
    private CancellationTokenSource? _loadCts;
    private readonly HashSet<string> _selectedPaths = new(StringComparer.OrdinalIgnoreCase);
    private string? _primarySelectedPath;
    private string? _revealedExportPath;
    private int _randomSeed = Random.Shared.Next();
    
    private const int ThumbnailWorkerConcurrency = 6;
    private const int MaxCachedThumbnails = 800;
    private readonly ThumbnailLoadScheduler<ImageThumbnailViewModel> _thumbnailScheduler;
    private readonly ThumbnailLruCache<ImageThumbnailViewModel> _thumbnailLru = new(MaxCachedThumbnails);
    private readonly ConcurrentQueue<(long ImageId, bool HasPendingRecipe, string RecipeStamp)> _pendingRecipeUpdates = new();
    private readonly object _recipeCacheSync = new();
    private Task _recipeCacheFlushTask = Task.CompletedTask;
    private bool _recipeCacheFlushScheduled;
    private bool _recipeCacheStopping;
    private volatile int _targetThumbnailSizeBucket = 180;
    private readonly HashSet<string> _revealedImportedPaths =
        new(StringComparer.OrdinalIgnoreCase);

    internal static int GetThumbnailSizeBucket(double itemSize) => itemSize switch
    {
        <= 200 => 180,
        <= 280 => 256,
        _ => 400
    };

    // Limit concurrent thumbnail loading to prevent memory exhaustion
    internal static readonly SemaphoreSlim s_thumbnailLoadSemaphore = new(8, 8);

    private readonly BatchObservableCollection<ImageThumbnailViewModel> _images = [];
    private readonly BatchObservableCollection<PhotoGroup> _groupedImages = [];
    public ObservableCollection<ImageThumbnailViewModel> Images => _images;
    public ObservableCollection<PhotoGroup> GroupedImages => _groupedImages;
    public ImageRefinementFilter Refinement { get; private set; } = ImageRefinementFilter.Empty;
    public bool RequiresTagData => Refinement.RequiresTags || _currentNotTaggedSelected;
    public bool HasTagDependentFilter =>
        RequiresTagData || _currentTagRootSelected || (_currentTagFilters?.Count > 0);
    public bool IsUpdatingGridData => _gridDataUpdateDepth > 0;

    internal bool HasAppliedSearch => !string.IsNullOrWhiteSpace(_searchText);
    private bool HasFolderScope => _currentFolderFilters?.Count > 0;
    private bool HasDateSelection =>
        _currentDateRootSelected || _currentYearFilters?.Count > 0 || _currentMonthFilters?.Count > 0;
    private bool HasPeopleSelection => _currentPeopleRootSelected || _currentPersonFilters?.Count > 0;
    private bool HasTagSelection => _currentTagRootSelected || _currentTagFilters?.Count > 0;
    private bool HasBrowseFilters =>
        HasDateSelection || HasPeopleSelection || HasTagSelection || _currentFlaggedSelected ||
        _currentNotTaggedSelected || _currentColorLabelFilters?.Count > 0;

    internal LibraryGridState LibraryState
    {
        get
        {
            if (Images.Count != 0 || !_main.FolderNav.WatchedFoldersLoaded)
                return LibraryGridState.Hidden;
            if (_main.FolderNav.HasWatchedFolders && _main.FolderNav.IsIndexingAddedFolder)
                return LibraryGridState.Indexing;
            if (HasAppliedSearch || Refinement.IsActive)
                return LibraryGridState.NoMatches;
            if (!_main.FolderNav.HasWatchedFolders)
                return LibraryGridState.FirstUse;
            if (HasBrowseFilters)
                return LibraryGridState.NoMatches;
            return HasFolderScope || _main.TotalImages == 0
                ? LibraryGridState.EmptyFolder
                : LibraryGridState.SelectFolder;
        }
    }

    public event EventHandler? ResultsChanged;
    public event EventHandler<SelectionRestoreRequestedEventArgs>? SelectionRestoreRequested;

    /// <summary>Keep a newly exported item visible until the user changes the browsing filters.</summary>
    public void RevealExportedImage(string path) => _revealedExportPath = path;

    public void RevealExportedVideo(string path) => RevealExportedImage(path);

    public void RevealImportedPhotos(IEnumerable<string> paths)
    {
        _revealedImportedPaths.Clear();
        foreach (var path in paths)
            _revealedImportedPaths.Add(Path.GetFullPath(path));
    }

    public List<ImageEntry> GetViewerImages() =>
        DisplayedEntries.ToList();

    [ObservableProperty]
    private GroupByOption _groupBy = GroupByOption.None;
    
    [ObservableProperty]
    private SortByOption _sortBy = SortByOption.DateTaken;
    
    [ObservableProperty]
    private bool _sortDescending = true;
    
    partial void OnGroupByChanged(GroupByOption value)
    {
        SaveLayoutSettings();
        _ = ApplyGroupingAsync();
    }
    
    partial void OnSortByChanged(SortByOption value)
    {
        SaveLayoutSettings();
        _ = ApplyGroupingAsync();
    }
    
    partial void OnSortDescendingChanged(bool value)
    {
        SaveLayoutSettings();
        _ = ApplyGroupingAsync();
    }

    private void SaveLayoutSettings()
    {
        if (_layoutSettingsStore is null)
            return;

        try
        {
            _layoutSettingsStore.Save(new GridLayoutSettings
            {
                GroupBy = GroupBy,
                SortBy = SortBy,
                SortDescending = SortDescending
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.WriteLine($"[GRID LAYOUT] Could not save preferences: {ex.Message}");
            _main.StatusText = $"Could not save grid layout: {ex.Message}";
        }
    }

    [ObservableProperty]
    public partial ImageThumbnailViewModel? SelectedImage { get; set; }

    /// <summary>
    /// All currently-selected items in the grid (multi-select aware).
    /// Updated by ImageGridView when the grid raises SelectionChanged.
    /// </summary>
    public List<ImageThumbnailViewModel> SelectedImages { get; } = new();

    [ObservableProperty]
    public partial double ThumbnailSize { get; set; }

    partial void OnThumbnailSizeChanged(double value)
    {
        _targetThumbnailSizeBucket = GetThumbnailSizeBucket(value);
    }

    [ObservableProperty]
    public partial string SortField { get; set; }

    public ImageGridViewModel(
        ImageRepository imageRepo,
        TagRepository tagRepo,
        FaceRepository faceRepo,
        ImageSearchRepository searchRepo,
        FolderScannerService scanner,
        MetadataReaderService metadataReader,
        MainViewModel main,
        GridLayoutSettingsStore? layoutSettingsStore = null)
    {
        _imageRepo = imageRepo;
        _tagRepo = tagRepo;
        _faceRepo = faceRepo;
        _searchRepo = searchRepo;
        _scanner = scanner;
        _metadataReader = metadataReader;
        _main = main;
        _layoutSettingsStore = layoutSettingsStore;
        _thumbnailScheduler = new ThumbnailLoadScheduler<ImageThumbnailViewModel>(
            LoadSingleThumbnailAsync,
            vm => vm.NeedsThumbnailLoad(_targetThumbnailSizeBucket),
            maxConcurrency: ThumbnailWorkerConcurrency);

        // Restore before the view is created, without saving or regrouping partial state.
        var layout = layoutSettingsStore?.Load() ?? new GridLayoutSettings();
        _groupBy = layout.GroupBy;
        _sortBy = layout.SortBy;
        _sortDescending = layout.SortDescending;

        ThumbnailSize = 180;
        SortField = "Date Taken";
    }
    
    /// <summary>
    /// Cleanup method to cancel background loading on app shutdown.
    /// </summary>
    public void Cleanup()
    {
        _loadCts?.Cancel();
        _thumbnailScheduler.CancelAll();
        _thumbnailLru.Clear();
    }

    internal async Task ShutdownAsync()
    {
        Task flush;
        lock (_recipeCacheSync)
        {
            _recipeCacheStopping = true;
            flush = _recipeCacheFlushTask;
        }
        Cleanup();
        await _thumbnailScheduler.ResetAsync();
        await flush;
    }

    public void InvalidateWatchedFolders()
    {
        Cleanup();
        RecipeThumbnailService.ClearCache();
        _revealedExportPath = null;
        _revealedImportedPaths.Clear();
        _searchScope = [];
    }
    
    public async Task LoadImagesAsync()
    {
        _gridDataUpdateDepth++;
        try
        {
            await LoadImagesCoreAsync();
        }
        finally
        {
            _gridDataUpdateDepth--;
        }
    }

    private async Task LoadImagesCoreAsync()
    {
        ++_groupingVersion;
        // Cancel any pending thumbnail loads from previous folder
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        // Wait for previous background thumbnail workers to stop
        await _thumbnailScheduler.ResetAsync();
        if (ct.IsCancellationRequested) return;
        _thumbnailLru.Clear();

        // Get all images from DB (we'll filter to union of all criteria)
        var allImages = await _imageRepo.GetAllAsync(_currentSortBy, SortDescending, watchedOnly: true);
        if (_revealedExportPath is { } exportPath &&
            !allImages.Any(image => string.Equals(image.FilePath, exportPath, StringComparison.OrdinalIgnoreCase)))
        {
            var exported = await _imageRepo.GetByPathAsync(exportPath);
            if (exported is not null)
                allImages.Add(exported);
        }
        foreach (var importedPath in _revealedImportedPaths)
        {
            if (allImages.Any(image =>
                    string.Equals(image.FilePath, importedPath, StringComparison.OrdinalIgnoreCase)))
                continue;
            var imported = await _imageRepo.GetByPathAsync(importedPath);
            if (imported is not null)
                allImages.Add(imported);
        }
        if (ct.IsCancellationRequested) return;
        var searchText = _searchText;
        var tagsByImageId = RequiresTagData
            ? await _tagRepo.GetTagsByImageIdAsync()
            : null;
        bool hasPeopleFilter = HasPeopleSelection;
        var personIdsByImageId = Refinement.RequiresPeople || hasPeopleFilter
            ? await _faceRepo.GetPersonIdsByImageIdAsync()
            : null;
        if (ct.IsCancellationRequested) return;
        
        // Watcher refreshes after exports must not discard already-decoded, unchanged previews.
        var previousImages = Images.GroupBy(image => image.Entry.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        Images.Clear();
        
        // Hint to GC to collect disposed bitmaps
        if (allImages.Count == 0) // Only if we'll be loading new ones
        {
            GC.Collect(0, GCCollectionMode.Optimized);
        }

        // Check if any filters are active
        bool hasFolderFilter = HasFolderScope;
        bool hasDateFilter = HasDateSelection;
        bool hasTagFilter = HasTagSelection;
        bool hasFlagFilter = _currentFlaggedSelected;
        bool hasSearch = !string.IsNullOrWhiteSpace(searchText);

        if (!hasFolderFilter && !HasBrowseFilters &&
            _revealedExportPath is null && _revealedImportedPaths.Count == 0)
        {
            _searchScope = [];
            DebugLog.WriteLine($"LoadImagesAsync: No filters active, showing empty grid");
            _main.StatusText = "";
            await ApplyGroupingAsync();
            RestoreSelectionAfterLoad();
            ResultsChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        // Pre-load tag data if tag filtering active
        HashSet<long>? taggedImageIds = null;
        if (hasTagFilter)
        {
            var taggedImages = await _imageRepo.GetFilteredAsync(_currentTagRootSelected, _currentTagFilters, _currentSortBy, SortDescending);
            taggedImageIds = new HashSet<long>(taggedImages.Select(i => i.Id));
            DebugLog.WriteLine($"LoadImagesAsync: Loaded {taggedImageIds.Count} images matching tag filters");
        }
        if (ct.IsCancellationRequested) return;

        // Prepare folder filters with separators for correct prefix matching
        var folderFilters = _currentFolderFilters?.Select(f => 
            f.EndsWith(Path.DirectorySeparatorChar) ? f : f + Path.DirectorySeparatorChar
        ).ToList();

        DebugLog.WriteLine($"LoadImagesAsync: Total images from DB: {allImages.Count}, FolderFilters: {folderFilters?.Count ?? 0}, DateFilters: {hasDateFilter}, TagFilters: {hasTagFilter}");
        DebugLog.WriteLine(
            "  UNION logic: Show images matching ANY filter " +
            "(folder OR date OR people OR tag OR flag OR not tagged OR color label)");

        int matchCount = 0;
        int skipCount = 0;
        var searchScope = new List<ImageEntry>();
        foreach (var img in allImages)
        {
            bool matchesAnyFilter = false;

            // Check folder filter
            if (hasFolderFilter && folderFilters is not null)
            {
                bool matchesFolder = folderFilters.Any(f => 
                    img.FilePath.StartsWith(f, StringComparison.OrdinalIgnoreCase));
                
                if (matchesFolder)
                {
                    matchesAnyFilter = true;
                }
            }

            // Check date filter
            if (!matchesAnyFilter && hasDateFilter && img.DateTaken.HasValue)
            {
                if (_currentDateRootSelected)
                {
                    // Date root selected - matches all dated images
                    matchesAnyFilter = true;
                }
                else
                {
                    // Check year/month filters
                    int year = img.DateTaken.Value.Year;
                    var yearMonth = (year, img.DateTaken.Value.Month);

                    bool matchesYear = _currentYearFilters?.Contains(year) ?? false;
                    bool matchesMonth = _currentMonthFilters?.Contains(yearMonth) ?? false;

                    if (matchesYear || matchesMonth)
                    {
                        matchesAnyFilter = true;
                    }
                }
            }

            // Check people filter
            if (!matchesAnyFilter && hasPeopleFilter &&
                personIdsByImageId is not null &&
                personIdsByImageId.TryGetValue(img.Id, out var navigationPersonIds))
            {
                matchesAnyFilter = _currentPeopleRootSelected ||
                    (_currentPersonFilters?.Any(navigationPersonIds.Contains) ?? false);
            }

            // Check tag filter
            if (!matchesAnyFilter && hasTagFilter && taggedImageIds is not null)
            {
                if (taggedImageIds.Contains(img.Id))
                {
                    matchesAnyFilter = true;
                }
            }

            // Check flag filter
            if (!matchesAnyFilter && hasFlagFilter && img.IsFlagged)
            {
                matchesAnyFilter = true;
            }

            HashSet<string>? imageTags = null;
            HashSet<long>? imagePersonIds = null;
            tagsByImageId?.TryGetValue(img.Id, out imageTags);
            personIdsByImageId?.TryGetValue(img.Id, out imagePersonIds);

            if (MatchesNavigationAndRefinement(img, matchesAnyFilter,
                _currentNotTaggedSelected, Refinement, imageTags, imagePersonIds, _currentColorLabelFilters))
            {
                searchScope.Add(img);
                matchCount++;
                if (matchCount <= 3)
                    DebugLog.WriteLine($"  Including '{img.FilePath}'");
            }
            else
            {
                skipCount++;
            }
        }
        _searchScope = searchScope;
        IReadOnlyList<ImageEntry> displayedImages = searchScope;
        if (hasSearch)
        {
            try
            {
                displayedImages = await Task.Run(() => _searchRepo.FilterAsync(searchText, searchScope,
                    cancellationToken: ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            if (ct.IsCancellationRequested) return;
        }
        var revealed = allImages.FirstOrDefault(image =>
            string.Equals(image.FilePath, _revealedExportPath, StringComparison.OrdinalIgnoreCase));
        if (revealed is not null && !displayedImages.Any(image =>
                string.Equals(image.FilePath, revealed.FilePath, StringComparison.OrdinalIgnoreCase)))
            displayedImages = displayedImages.Append(revealed).ToList();
        foreach (var importedPath in _revealedImportedPaths)
        {
            var imported = allImages.FirstOrDefault(image =>
                string.Equals(image.FilePath, importedPath, StringComparison.OrdinalIgnoreCase));
            if (imported is not null &&
                !displayedImages.Any(image => string.Equals(
                    image.FilePath, imported.FilePath, StringComparison.OrdinalIgnoreCase)))
                displayedImages = displayedImages.Append(imported).ToList();
        }
        var watchedFoldersSnapshot = _main.FolderNav.RootFolders
            .Select(root => (root.Path, root.IncludeSubfolders))
            .ToList();

        // Filter out confirmed-missing files under online watched roots so deleted files never
        // display as empty thumbnails. Offline/disconnected watched roots remain untouched.
        var (createdThumbnails, spottedMissingFiles) = await Task.Run(() =>
        {
            var onlineRoots = watchedFoldersSnapshot
                .Where(root => Directory.Exists(root.Path))
                .ToList();
            HashSet<string>? existingOnDisk = null;
            List<string>? scannedRootPrefixes = null;

            // For large grids (>200 items), enumerating online watched roots once is much faster
            // than calling File.Exists thousands of times (~19 ms for 17k files vs ~400 ms).
            if (displayedImages.Count > 200 && onlineRoots.Count > 0)
            {
                existingOnDisk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                scannedRootPrefixes = new List<string>(onlineRoots.Count);
                foreach (var root in DeduplicateScanRoots(onlineRoots))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        foreach (var filePath in Directory.EnumerateFiles(
                            root.Path,
                            "*.*",
                            new EnumerationOptions
                            {
                                RecurseSubdirectories = root.IncludeSubfolders,
                                IgnoreInaccessible = true
                            }))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (FolderScannerService.IsSupportedFile(filePath))
                                existingOnDisk.Add(filePath);
                        }
                        scannedRootPrefixes.Add(EnsureTrailingSeparator(root.Path));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Inaccessible root: treat as unverified and do not hide its items.
                    }
                }
            }

            var list = new List<ImageThumbnailViewModel>(displayedImages.Count);
            var anyMissing = false;
            foreach (var image in displayedImages)
            {
                ct.ThrowIfCancellationRequested();
                bool belongsToOnlineRoot = onlineRoots.Any(root =>
                    WatchedFolderScope.ContainsFile(image.FilePath, root.Path, root.IncludeSubfolders));
                if (belongsToOnlineRoot)
                {
                    bool exists;
                    if (existingOnDisk is not null &&
                        scannedRootPrefixes is not null &&
                        scannedRootPrefixes.Any(prefix =>
                            image.FilePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                    {
                        exists = existingOnDisk.Contains(image.FilePath) || File.Exists(image.FilePath);
                    }
                    else
                    {
                        exists = File.Exists(image.FilePath);
                    }

                    if (!exists)
                    {
                        anyMissing = true;
                        continue;
                    }
                }

                previousImages.TryGetValue(image.FilePath, out var previous);
                var thumbnail = ImageThumbnailViewModel.CreateForRefresh(image, previous, ct);
                thumbnail.Index = list.Count;
                list.Add(thumbnail);
            }
            return (list, anyMissing);
        }, ct);
        if (ct.IsCancellationRequested) return;

        if (spottedMissingFiles)
            _main.TriggerMissingCleanupInBackground();

        _images.AddRange(createdThumbnails);
        foreach (var vm in createdThumbnails)
        {
            if (vm.Thumbnail is not null)
                _thumbnailLru.Touch(vm);
        }
        
        if (skipCount > 2)
            DebugLog.WriteLine($"  ... and {skipCount - 2} more skipped");
        
        DebugLog.WriteLine($"LoadImagesAsync: Added {Images.Count} images to collection (matched {matchCount}, skipped {skipCount})");

        // Update status bar with actual grid count
        _main.StatusText = Images.Count > 0 ? $"{Images.Count:N0} items" : "";

        // HYBRID APPROACH: Scan folders to find any missing/new files not in database
        // This ensures we show all images even if database is stale/incomplete
        if (!hasSearch && hasFolderFilter && folderFilters is not null)
        {
            var watchedFolders = _main.FolderNav.RootFolders.ToList();
            // Get indexed file paths for quick lookup
            var indexedPaths = new HashSet<string>(allImages.Select(i => i.FilePath), StringComparer.OrdinalIgnoreCase);
            var initialCount = Images.Count;
            var distinctScanFolders = DeduplicateFolderPaths(folderFilters);

            foreach (var folderPath in distinctScanFolders)
            {
                if (!Directory.Exists(folderPath)) continue;

                DebugLog.WriteLine($"LoadImagesAsync: Scanning folder '{folderPath}' for any new/missing files...");
                
                // Scan for files not in database
                var missingFiles = await Task.Run(() =>
                {
                    var result = new List<string>();
                    foreach (var filePath in Directory.EnumerateFiles(folderPath, "*.*",
                        new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                    {
                        if (ct.IsCancellationRequested) break;
                        
                        if (FolderScannerService.IsSupportedFile(filePath) &&
                            !indexedPaths.Contains(filePath) &&
                            watchedFolders.Any(root => WatchedFolderScope.ContainsFile(
                                filePath, root.Path, root.IncludeSubfolders)))
                        {
                            result.Add(filePath);
                        }
                    }
                    return result;
                }, ct);
                if (ct.IsCancellationRequested) return;
                
                if (missingFiles.Count > 0)
                {
                    DebugLog.WriteLine($"LoadImagesAsync: Found {missingFiles.Count} files not in database for '{folderPath}', adding them...");
                    
                    // Create view models for missing files without UI-thread stat calls
                    int currentIndex = Images.Count;
                    var addedMissing = new List<ImageThumbnailViewModel>(missingFiles.Count);
                    foreach (var filePath in missingFiles)
                    {
                        if (ct.IsCancellationRequested) break;
                        
                        var entry = new ImageEntry
                        {
                            Id = 0, // Not indexed
                            FilePath = filePath,
                            FileName = Path.GetFileName(filePath),
                            FileSize = 0,
                            DateModified = DateTime.UtcNow,
                            DateIndexed = DateTime.UtcNow,
                            MediaType = FolderScannerService.IsVideoFile(filePath) ? MediaType.Video : MediaType.Image
                        };

                        if (!Refinement.Matches(entry))
                            continue;
                        
                        var vm = new ImageThumbnailViewModel(entry, captureRecipeStamp: false, ct) { Index = currentIndex };
                        addedMissing.Add(vm);
                        indexedPaths.Add(filePath); // Prevent duplicates across multiple filters
                        currentIndex++;
                    }
                    if (addedMissing.Count > 0)
                        _images.AddRange(addedMissing);
                }
            }

            if (Images.Count > initialCount)
            {
                DebugLog.WriteLine($"LoadImagesAsync: Added {Images.Count - initialCount} previously unindexed files from disk scan");
                _main.StatusText = $"{Images.Count:N0} items";
            }
            else
            {
                DebugLog.WriteLine($"LoadImagesAsync: All files are indexed, showing {Images.Count} items");
            }
        }
        
        if (ct.IsCancellationRequested) return;

        // Apply grouping atomically; VirtualizingPhotoGrid raises VisibleItemsChanged once for the
        // initial viewport so only visible + buffer thumbnails are decoded.
        await ApplyGroupingAsync();
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static List<string> DeduplicateFolderPaths(IEnumerable<string> folderFilters)
    {
        var normalized = folderFilters
            .Select(f => f.TrimEnd(Path.DirectorySeparatorChar))
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f.Length)
            .ToList();

        var distinct = new List<string>(normalized.Count);
        foreach (var candidate in normalized)
        {
            if (distinct.Any(parent =>
                    candidate.StartsWith(EnsureTrailingSeparator(parent), StringComparison.OrdinalIgnoreCase)))
                continue;
            distinct.Add(candidate);
        }
        return distinct;
    }

    private static List<(string Path, bool IncludeSubfolders)> DeduplicateScanRoots(
        List<(string Path, bool IncludeSubfolders)> roots)
    {
        var ordered = roots
            .OrderByDescending(r => r.IncludeSubfolders)
            .ThenBy(r => r.Path.Length)
            .ToList();
        var distinct = new List<(string Path, bool IncludeSubfolders)>(ordered.Count);
        foreach (var candidate in ordered)
        {
            if (distinct.Any(parent =>
                    parent.IncludeSubfolders &&
                    EnsureTrailingSeparator(candidate.Path)
                        .StartsWith(EnsureTrailingSeparator(parent.Path), StringComparison.OrdinalIgnoreCase)))
                continue;
            distinct.Add(candidate);
        }
        return distinct;
    }
    
    
    /// <summary>
    /// Called when viewport changes in grouped layout.
    /// Schedules visible + buffer thumbnails in priority order with trailing-edge coalescing
    /// and immediate cancellation of out-of-viewport loads.
    /// </summary>
    public void OnViewportChangedGrouped(List<ImageThumbnailViewModel> visibleItems)
    {
        if (visibleItems is null) return;

        // Touch already-loaded items in LRU on the UI thread so visible tiles are never evicted.
        foreach (var item in visibleItems)
        {
            if (item.Thumbnail is not null)
                _thumbnailLru.Touch(item);
        }

        DebugLog.WriteDebugLine($"[VIEWPORT] Scheduling {visibleItems.Count} prioritized viewport items");
        var ct = _loadCts?.Token ?? CancellationToken.None;
        _thumbnailScheduler.UpdateViewport(visibleItems, ct);
    }

    private async Task LoadSingleThumbnailAsync(ImageThumbnailViewModel vm, CancellationToken ct)
    {
        var version = vm.ThumbnailVersion;
        var targetBucket = _targetThumbnailSizeBucket;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var loadToken = timeout.Token;
        var markFailed = false;
        var loadedSuccessfully = false;
        try
        {
            DebugLog.WriteDebugLine($"[LOAD] Loading thumbnail for {vm.Entry.FileName} ({targetBucket}px)");
            await s_thumbnailLoadSemaphore.WaitAsync(loadToken);
            try
            {
                if (loadToken.IsCancellationRequested || version != vm.ThumbnailVersion)
                {
                    DebugLog.WriteDebugLine($"[LOAD] Cancelled for {vm.Entry.FileName}");
                    return;
                }

                vm.CaptureFastRecipeStamp();

                var result = await RecipeThumbnailService.GetThumbnailForEntryAsync(
                    vm.Entry, targetBucket, allowRecipeCache: true, loadToken).WaitAsync(loadToken);

                if (result.VerifiedHasRecipe.HasValue && result.VerifiedStamp is not null && vm.Entry.Id > 0)
                {
                    QueueRecipeCacheUpdate(vm.Entry.Id, result.VerifiedHasRecipe.Value, result.VerifiedStamp);
                }

                var pixelData = result.PixelData;
                var streamBytes = result.EncodedBytes;
                DebugLog.WriteDebugLine(
                    pixelData is { } pxLog
                        ? $"[LOAD] Got {pxLog.Width}x{pxLog.Height} pixels for {vm.Entry.FileName}"
                        : $"[LOAD] Got {streamBytes?.Length ?? 0} bytes for {vm.Entry.FileName}");

                if (!pixelData.HasValue && (streamBytes is null || streamBytes.Length == 0))
                {
                    if (!ct.IsCancellationRequested)
                        markFailed = true;
                    return;
                }

                if (loadToken.IsCancellationRequested || version != vm.ThumbnailVersion)
                    return;

                var dispatcher = App.MainWindow?.DispatcherQueue;
                if (dispatcher is null)
                {
                    DebugLog.WriteDebugLine($"[LOAD] No dispatcher queue for {vm.Entry.FileName}");
                    return;
                }

                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                bool queued = dispatcher.TryEnqueue(async () =>
                {
                    try
                    {
                        if (!loadToken.IsCancellationRequested && version == vm.ThumbnailVersion)
                        {
                            Microsoft.UI.Xaml.Media.ImageSource imageSource;
                            if (pixelData is { } px)
                            {
                                var wb = new WriteableBitmap(px.Width, px.Height);
                                using (var pixelStream = wb.PixelBuffer.AsStream())
                                {
                                    pixelStream.Write(px.Pixels, 0, px.Pixels.Length);
                                }
                                wb.Invalidate();
                                imageSource = wb;
                            }
                            else
                            {
                                var bitmapImage = new BitmapImage();
                                using (var stream = new MemoryStream(streamBytes!))
                                {
                                    await bitmapImage.SetSourceAsync(stream.AsRandomAccessStream());
                                }
                                imageSource = bitmapImage;
                            }

                            if (!loadToken.IsCancellationRequested && version == vm.ThumbnailVersion)
                            {
                                vm.HasThumbnailLoadFailed = false;
                                vm.LoadedThumbnailSizeBucket = targetBucket;
                                vm.Thumbnail = imageSource;
                                vm.IsLoading = false;
                                TrackLoadedThumbnailOnUiThread(vm);
                                loadedSuccessfully = true;
                            }
                        }
                        tcs.TrySetResult(true);
                    }
                    catch (Exception ex)
                    {
                        DebugLog.WriteLine($"[ERROR] Failed to commit thumbnail for {vm.FileName}: {ex.Message}");
                        markFailed = true;
                        tcs.TrySetResult(false);
                    }
                });
                if (!queued)
                    throw new InvalidOperationException("The UI dispatcher could not queue a thumbnail update.");
                await tcs.Task.WaitAsync(loadToken);
            }
            finally
            {
                s_thumbnailLoadSemaphore.Release();
            }
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested)
            {
                markFailed = true;
                DebugLog.WriteLine($"[ERROR] Thumbnail loading timed out for {vm.FileName}");
            }
        }
        catch (Exception ex)
        {
            markFailed = true;
            DebugLog.WriteLine($"[ERROR] Failed to load thumbnail for {vm.FileName}: {ex.Message}");
        }
        finally
        {
            if (!loadedSuccessfully)
            {
                if (markFailed && version == vm.ThumbnailVersion)
                    vm.HasThumbnailLoadFailed = true;

                if (markFailed)
                {
                    var dispatcher = App.MainWindow?.DispatcherQueue;
                    if (dispatcher?.HasThreadAccess == true)
                        FinishLoading();
                    else if (dispatcher?.TryEnqueue(FinishLoading) != true)
                        DebugLog.WriteDebugLine($"[LOAD] Could not finish thumbnail state for {vm.FileName}: UI dispatcher unavailable.");
                }
            }
        }

        void FinishLoading()
        {
            if (version == vm.ThumbnailVersion) vm.IsLoading = false;
        }
    }

    private void TrackLoadedThumbnailOnUiThread(ImageThumbnailViewModel vm)
    {
        _thumbnailLru.Touch(vm);
        if (_thumbnailLru.Count > MaxCachedThumbnails)
        {
            var protectedItems = _thumbnailScheduler.GetActiveViewportSnapshot();
            _thumbnailLru.EvictExcess(protectedItems, static evicted => evicted.ResetEvictedThumbnail());
        }
    }

    internal void QueueRecipeCacheUpdate(long imageId, bool hasPendingRecipe, string recipeStamp)
    {
        lock (_recipeCacheSync)
        {
            if (_recipeCacheStopping) return;
            _pendingRecipeUpdates.Enqueue((imageId, hasPendingRecipe, recipeStamp));
            if (!_recipeCacheFlushScheduled)
            {
                _recipeCacheFlushScheduled = true;
                _recipeCacheFlushTask = FlushRecipeCacheUpdatesAsync();
            }
        }
    }

    private async Task FlushRecipeCacheUpdatesAsync()
    {
        while (true)
        {
            await Task.Delay(500);
            var batch = new List<(long ImageId, bool HasPendingRecipe, string RecipeStamp)>();
            while (batch.Count < 250 && _pendingRecipeUpdates.TryDequeue(out var item))
                batch.Add(item);

            try
            {
                if (batch.Count > 0)
                    await _imageRepo.UpdateRecipeCacheBatchAsync(batch);
            }
            catch (Exception ex)
            {
                DebugLog.WriteDebugLine($"[RECIPE CACHE] Batch update skipped: {ex.Message}");
            }

            lock (_recipeCacheSync)
            {
                if (_pendingRecipeUpdates.IsEmpty)
                {
                    _recipeCacheFlushScheduled = false;
                    return;
                }
            }
        }
    }

    private async Task ScanFolderDirectlyAsync(string folderPath, CancellationToken ct)
    {
        var overallSw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            DebugLog.WriteLine($"[PERF] Starting file enumeration");
            
            // Scan files on background thread
            var enumSw = System.Diagnostics.Stopwatch.StartNew();
            var files = await Task.Run(() =>
            {
                var result = new List<string>();
                foreach (var filePath in Directory.EnumerateFiles(folderPath, "*.*", 
                    new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                {
                    if (ct.IsCancellationRequested) break;
                    
                    if (FolderScannerService.IsSupportedFile(filePath))
                    {
                        result.Add(filePath);
                        // No limit - ItemsRepeater virtualizes UI, thumbnails load in batches
                    }
                }
                return result;
            }, ct);
            
            DebugLog.WriteLine($"[PERF] File enumeration complete: {enumSw.ElapsedMilliseconds}ms, found {files.Count} files");

            if (files.Count == 0)
            {
                DebugLog.WriteLine($"ScanFolderDirectlyAsync: No supported files found in '{folderPath}'");
                _main.StatusText = "No photos or videos in this folder";
                return;
            }
            
            // Update status bar with grid count
            _main.StatusText = $"{files.Count:N0} items";
            
            // Step 1: Create placeholder view models immediately and add to UI
            var placeholderSw = System.Diagnostics.Stopwatch.StartNew();
            var viewModels = new List<ImageThumbnailViewModel>();
            int index = 0;
            foreach (var filePath in files)
            {
                if (ct.IsCancellationRequested) break;
                
                var entry = new ImageEntry
                {
                    Id = 0,
                    FilePath = filePath,
                    FileName = Path.GetFileName(filePath),
                    FileSize = 0,
                    DateModified = DateTime.UtcNow,
                    DateIndexed = DateTime.UtcNow,
                    MediaType = FolderScannerService.IsVideoFile(filePath) ? MediaType.Video : MediaType.Image
                };
                
                var vm = new ImageThumbnailViewModel(entry, ct) { Index = index };
                viewModels.Add(vm);
                Images.Add(vm); // Add immediately to show spinner
                index++;
            }
            DebugLog.WriteLine($"[PERF] Added {viewModels.Count} placeholders to UI: {placeholderSw.ElapsedMilliseconds}ms");
            
            // Update status bar
            _main.StatusText = $"{viewModels.Count:N0} items";
            
            // NOTE: Thumbnails load on-demand via viewport-aware loading (OnItemBecameVisible)
            
            DebugLog.WriteLine($"[PERF] TOTAL TIME: {overallSw.ElapsedMilliseconds}ms for {files.Count} images");
        }
        catch (OperationCanceledException)
        {
            DebugLog.WriteLine($"[PERF] Scan cancelled after {overallSw.ElapsedMilliseconds}ms");
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"[PERF] Error scanning folder: {ex.Message}");
        }
    }
    
    /// <summary>
    /// Loads thumbnails for a list of view models in batches of 20.
    /// Used for both indexed images (from database) and unindexed images (scanned directly).
    /// </summary>
    private async Task LoadThumbnailsInBatchesAsync(List<ImageThumbnailViewModel> viewModels, CancellationToken ct)
    {
        const int batchSize = 20;
        int batchNumber = 0;
        
        for (int i = 0; i < viewModels.Count; i += batchSize)
        {
            if (ct.IsCancellationRequested) break;
            
            batchNumber++;
            var batchVMs = viewModels.Skip(i).Take(batchSize).ToList();
            await LoadBatchAsync(batchVMs, batchNumber, ct);
        }
    }
    
    private async Task LoadBatchAsync(List<ImageThumbnailViewModel> viewModels, int batchNumber, CancellationToken ct)
    {
        using var profiler = new Diagnostics.PerformanceProfiler($"Batch{batchNumber}");
        profiler.Log("BATCH_START", $"Count={viewModels.Count}");
        
        var batchSw = System.Diagnostics.Stopwatch.StartNew();
        DebugLog.WriteLine($"[PERF] Batch {batchNumber}: Starting thumbnail generation for {viewModels.Count} images");
        
        // Step 1: Get thumbnail streams (encoded PNG/BMP from cache) on background threads
        profiler.Log("STEP1_START", "Getting thumbnail streams from cache");
        var thumbGenSw = System.Diagnostics.Stopwatch.StartNew();
        var thumbnailData = await Task.Run(async () =>
        {
            // Use semaphore to limit concurrent operations (8 is optimal)
            var semaphore = new SemaphoreSlim(8, 8);
            var tasks = new List<Task<(ImageThumbnailViewModel vm, byte[]? streamBytes, int version)>>();
            
            foreach (var vm in viewModels)
            {
                var version = vm.ThumbnailVersion;
                tasks.Add(Task.Run(async () =>
                {
                    using (profiler.StartTimer("CACHE_WAIT", vm.FileName))
                    {
                        await semaphore.WaitAsync(ct);
                    }
                    
                    try
                    {
                        using (profiler.StartTimer("CACHE_READ", vm.FileName))
                        {
                            // Get encoded thumbnail from Windows cache (instant if cached)
                            var streamBytes = await RecipeThumbnailService.GetThumbnailStreamAsync(vm.Entry.FilePath, 180, ct);
                            if (streamBytes == null)
                            {
                                DebugLog.WriteLine($"[WARN] Failed to get thumbnail for: {vm.FileName} at {vm.Entry.FilePath}");
                            }
                            return (vm, streamBytes, version);
                        }
                    }
                    catch (Exception ex)
                    {
                        DebugLog.WriteLine($"[ERROR] Exception loading thumbnail for {vm.FileName}: {ex.Message}");
                        return (vm, (byte[]?)null, version);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }));
            }
            
            return await Task.WhenAll(tasks);
        }, ct);
        
        thumbGenSw.Stop();
        var successCount = thumbnailData.Count(t => t.streamBytes != null);
        profiler.Log("STEP1_COMPLETE", $"Success={successCount}/{viewModels.Count}", thumbGenSw.ElapsedMilliseconds);
        DebugLog.WriteLine($"[PERF] Batch {batchNumber}: Cache read: {thumbGenSw.ElapsedMilliseconds}ms ({successCount}/{viewModels.Count} succeeded)");
        
        // Step 2: Create BitmapImages on UI thread from encoded streams (fast - no decode)
        profiler.Log("STEP2_START", "Creating BitmapImages on UI thread");
        var bitmapSw = System.Diagnostics.Stopwatch.StartNew();
        
        foreach (var (vm, streamBytes, version) in thumbnailData)
        {
            if (ct.IsCancellationRequested) break;
            if (version != vm.ThumbnailVersion) continue;
            
            if (streamBytes != null && streamBytes.Length > 0)
            {
                using (profiler.StartTimer("UI_CREATE_BITMAP", vm.FileName))
                {
                    await vm.LoadThumbnailFromStreamAsync(streamBytes, version);
                }
            }
            else
            {
                vm.IsLoading = false;
            }
        }
        
        bitmapSw.Stop();
        profiler.Log("STEP2_COMPLETE", $"Created {successCount} bitmaps", bitmapSw.ElapsedMilliseconds);
        DebugLog.WriteLine($"[PERF] Batch {batchNumber}: BitmapImage creation: {bitmapSw.ElapsedMilliseconds}ms");
        
        profiler.Log("BATCH_COMPLETE", $"Total time", batchSw.ElapsedMilliseconds);
        DebugLog.WriteLine($"[PERF] Batch {batchNumber}: TOTAL: {batchSw.ElapsedMilliseconds}ms");
    }

    public async Task FilterByFolderAsync(string? folderPath)
    {
        await FilterByFoldersAsync(folderPath != null ? new List<string> { folderPath } : null);
    }

    public async Task FilterByFoldersAsync(List<string>? folderPaths)
    {
        _revealedExportPath = null;
        _revealedImportedPaths.Clear();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        DebugLog.WriteLine($"FilterByFoldersAsync: folderPaths={{{(folderPaths != null ? string.Join(", ", folderPaths.Select(p => $"'{p}'")) : "null")}}}");
        
        // Defer background indexing briefly while switching folders so browsing stays responsive.
        _main.DeferBackgroundIndexing();
        
        _currentFolderFilters = folderPaths;
        DebugLog.WriteLine($"  T+{sw.ElapsedMilliseconds}ms: Starting LoadImagesAsync");
        await LoadImagesAsync();
        DebugLog.WriteLine($"  T+{sw.ElapsedMilliseconds}ms: LoadImagesAsync complete, Images.Count={Images.Count}");
    }

    internal static bool MatchesNavigationAndRefinement(
        ImageEntry image,
        bool matchesOtherNavigation,
        bool notTaggedSelected,
        ImageRefinementFilter refinement,
        IReadOnlyCollection<string>? tags,
        IReadOnlyCollection<long>? personIds = null,
        IReadOnlyCollection<string>? colorLabels = null)
    {
        bool matchesNavigation = matchesOtherNavigation ||
            (notTaggedSelected && ImageRefinementFilter.IsUntagged(tags)) ||
            (image.ColorLabel is not null &&
             colorLabels?.Contains(image.ColorLabel, StringComparer.OrdinalIgnoreCase) == true);
        return matchesNavigation && refinement.Matches(image, tags, personIds);
    }

    public async Task FilterByMultipleCriteriaAsync(
        List<string>? folderPaths,
        bool dateRootSelected,
        List<int>? years,
        List<(int Year, int Month)>? months,
        bool peopleRootSelected,
        List<long>? personIds,
        bool tagRootSelected,
        List<string>? tags,
        bool flaggedSelected = false,
        bool notTaggedSelected = false,
        List<string>? colorLabels = null)
    {
        _revealedExportPath = null;
        _revealedImportedPaths.Clear();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        DebugLog.WriteLine($"FilterByMultipleCriteriaAsync: folders={folderPaths?.Count ?? 0}, years={years?.Count ?? 0}, months={months?.Count ?? 0}, people={personIds?.Count ?? 0}, tags={tags?.Count ?? 0}, flagged={flaggedSelected}, notTagged={notTaggedSelected}");
        
        // Defer background indexing briefly while switching folders so browsing stays responsive.
        _main.DeferBackgroundIndexing();
        
        _currentFolderFilters = folderPaths;
        _currentDateRootSelected = dateRootSelected;
        _currentYearFilters = years;
        _currentMonthFilters = months;
        _currentPeopleRootSelected = peopleRootSelected;
        _currentPersonFilters = personIds;
        _currentTagRootSelected = tagRootSelected;
        _currentTagFilters = tags;
        _currentFlaggedSelected = flaggedSelected;
        _currentNotTaggedSelected = notTaggedSelected;
        _currentColorLabelFilters = colorLabels;
        
        DebugLog.WriteLine($"  T+{sw.ElapsedMilliseconds}ms: Starting LoadImagesAsync");
        await LoadImagesAsync();
        DebugLog.WriteLine($"  T+{sw.ElapsedMilliseconds}ms: LoadImagesAsync complete, Images.Count={Images.Count}");
    }

    public async Task ApplyRefinementAsync(ImageRefinementFilter refinement)
    {
        _revealedExportPath = null;
        _revealedImportedPaths.Clear();
        Refinement = refinement ?? ImageRefinementFilter.Empty;
        OnPropertyChanged(nameof(Refinement));
        await LoadImagesAsync();
    }

    public async Task<IReadOnlyList<Person>> GetAvailablePeopleAsync() =>
        await _faceRepo.GetAllPersonsAsync();
    
    /// <summary>
    /// Re-runs grouping/sorting on the current in-memory <see cref="Images"/> collection.
    /// Call after metadata edits that affect sort/group order (e.g. date taken, rating).
    /// Does NOT re-fetch from DB or reload thumbnails — it just re-arranges existing items.
    /// </summary>
    public Task RefreshGroupingAsync()
    {
        bool refinementDependsOnChangedMetadata =
            Refinement.Rating.HasValue ||
            Refinement.ColorLabel is not null ||
            Refinement.DateFrom.HasValue ||
            Refinement.DateTo.HasValue ||
            Refinement.MissingMetadata != MissingMetadataFilter.None;

        return refinementDependsOnChangedMetadata
            ? LoadImagesAsync()
            : ApplyGroupingAsync();
    }

    /// <summary>
    /// Forces a single image's thumbnail and metadata to be re-fetched from disk. Call after
    /// in-place edits to a file (e.g. crop, rotate) so the grid shows the new content.
    /// </summary>
    public async Task RefreshSingleImageAsync(string filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return;
        RecipeThumbnailService.InvalidateCache(filePath);
        var vm = Images.FirstOrDefault(v => string.Equals(v.Entry.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        if (vm == null) return;
        vm.InvalidateThumbnail();
        var version = vm.ThumbnailVersion;
        var targetBucket = _targetThumbnailSizeBucket;
        var result = await RecipeThumbnailService.GetThumbnailForEntryAsync(
            vm.Entry, targetBucket, allowRecipeCache: false);
        if (result.VerifiedHasRecipe.HasValue && result.VerifiedStamp is not null && vm.Entry.Id > 0)
            QueueRecipeCacheUpdate(vm.Entry.Id, result.VerifiedHasRecipe.Value, result.VerifiedStamp);

        if (result.PixelData is { } px)
        {
            vm.LoadThumbnailFromPixelData(px, targetBucket, version);
            if (vm.Thumbnail is not null)
                TrackLoadedThumbnailOnUiThread(vm);
        }
        else if (result.EncodedBytes is { Length: > 0 } streamBytes)
        {
            await vm.LoadThumbnailFromStreamAsync(streamBytes, version);
            if (vm.Thumbnail is not null)
            {
                vm.LoadedThumbnailSizeBucket = targetBucket;
                TrackLoadedThumbnailOnUiThread(vm);
            }
        }
        else if (version == vm.ThumbnailVersion)
        {
            vm.HasThumbnailLoadFailed = true;
            vm.IsLoading = false;
            DebugLog.WriteLine($"[ERROR] Could not refresh thumbnail for {filePath}");
            throw new IOException($"Could not refresh thumbnail for {vm.FileName}.");
        }
    }

    public async Task RefreshWatchedItemsAsync(IReadOnlyCollection<string> filePaths)
    {
        var requiresReload = RequiresTagData ||
            _currentTagRootSelected ||
            (_currentTagFilters is not null && _currentTagFilters.Count > 0) ||
            Refinement.PersonId.HasValue ||
            _currentPeopleRootSelected ||
            (_currentPersonFilters is not null && _currentPersonFilters.Count > 0);
        var requiresRegroup = false;

        foreach (var filePath in filePaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var updatedEntry = await _imageRepo.GetByPathAsync(filePath);
            if (updatedEntry is null)
                continue;

            var item = Images.FirstOrDefault(image =>
                string.Equals(image.Entry.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                requiresReload |= Refinement.ColorLabel is not null ||
                    (_currentColorLabelFilters is not null && _currentColorLabelFilters.Count > 0);
                continue;
            }

            var previousEntry = item.Entry;
            requiresReload |= DoesActiveFilterDependOnChangedMetadata(previousEntry, updatedEntry);
            requiresRegroup |= DoesCurrentOrderingDependOnChangedMetadata(previousEntry, updatedEntry);
            item.UpdateEntry(updatedEntry);
            await RefreshSingleImageAsync(filePath);
        }

        if (requiresReload)
        {
            await LoadImagesAsync();
        }
        else if (requiresRegroup)
        {
            await ApplyGroupingAsync();
        }
        else
        {
            RefreshMetadataFromSelection();
        }
    }

    private bool DoesActiveFilterDependOnChangedMetadata(ImageEntry previous, ImageEntry current)
    {
        var missing = Refinement.MissingMetadata;
        var dateChanged = previous.DateTaken != current.DateTaken;
        var ratingChanged = previous.Rating != current.Rating;
        var geotagChanged = previous.GpsLatitude != current.GpsLatitude ||
                            previous.GpsLongitude != current.GpsLongitude;
        var faceDataChanged = previous.FaceSidecarPath != current.FaceSidecarPath ||
                              previous.FaceSidecarSize != current.FaceSidecarSize ||
                              previous.FaceSidecarModified != current.FaceSidecarModified ||
                              previous.FaceScanVersion != current.FaceScanVersion;

        return (Refinement.Rating.HasValue || missing.HasFlag(MissingMetadataFilter.Rating)) &&
                   ratingChanged ||
               (Refinement.ColorLabel is not null ||
                (_currentColorLabelFilters is not null && _currentColorLabelFilters.Count > 0)) &&
                   !string.Equals(previous.ColorLabel, current.ColorLabel, StringComparison.OrdinalIgnoreCase) ||
               (_currentFlaggedSelected || Refinement.Flag != FlagFilterMode.Any) &&
                   previous.IsFlagged != current.IsFlagged ||
               (Refinement.DateFrom.HasValue || Refinement.DateTo.HasValue ||
                missing.HasFlag(MissingMetadataFilter.CaptureDate) ||
                _currentDateRootSelected ||
                (_currentYearFilters is not null && _currentYearFilters.Count > 0) ||
                (_currentMonthFilters is not null && _currentMonthFilters.Count > 0)) &&
                   dateChanged ||
               missing.HasFlag(MissingMetadataFilter.Geotag) && geotagChanged ||
               (Refinement.RequiresPeople || _currentPeopleRootSelected ||
                (_currentPersonFilters is not null && _currentPersonFilters.Count > 0)) &&
                   faceDataChanged;
    }

    private bool DoesCurrentOrderingDependOnChangedMetadata(ImageEntry previous, ImageEntry current)
    {
        var groupKeyChanged = GroupBy switch
        {
            GroupByOption.YearTaken or GroupByOption.MonthTaken =>
                previous.DateTaken != current.DateTaken,
            GroupByOption.FileSize => previous.FileSize != current.FileSize,
            GroupByOption.ImageSize =>
                previous.Width != current.Width || previous.Height != current.Height,
            GroupByOption.Rating => previous.Rating != current.Rating,
            GroupByOption.Camera =>
                previous.CameraMake != current.CameraMake || previous.CameraModel != current.CameraModel,
            _ => false
        };
        var sortKeyChanged = SortBy switch
        {
            SortByOption.DateTaken => previous.DateTaken != current.DateTaken,
            SortByOption.DateModified => previous.DateModified != current.DateModified,
            SortByOption.FileSize => previous.FileSize != current.FileSize,
            SortByOption.Rating => previous.Rating != current.Rating,
            _ => false
        };

        return groupKeyChanged || sortKeyChanged;
    }

    /// <summary>
    /// Groups the Images collection into GroupedImages based on the current GroupBy setting.
    /// Sorts items within each group based on SortBy setting.
    /// Runs on background thread to avoid UI blocking with large collections.
    /// </summary>
    private async Task ApplyGroupingAsync()
    {
        _gridDataUpdateDepth++;
        try
        {
            await ApplyGroupingCoreAsync();
        }
        finally
        {
            _gridDataUpdateDepth--;
        }
    }

    private async Task ApplyGroupingCoreAsync()
    {
        var version = ++_groupingVersion;
        var currentGroupBy = GroupBy;
        var currentSortBy = SortBy;
        var currentSortDesc = SortDescending;
        var randomSeed = _randomSeed;
        var imageCount = Images.Count;
        var imageSnapshot = Images.ToList();
        
        DebugLog.WriteLine($"[GROUPING] ApplyGroupingAsync called, GroupBy={currentGroupBy}, Images.Count={imageCount}");
        
        if (imageCount == 0)
        {
            if (App.MainWindow?.DispatcherQueue != null)
            {
                var tcs = new TaskCompletionSource<bool>();
                App.MainWindow.DispatcherQueue.TryEnqueue(() =>
                {
                    if (version == _groupingVersion) GroupedImages.Clear();
                    tcs.SetResult(true);
                });
                await tcs.Task;
            }
            if (version != _groupingVersion) return;
            DebugLog.WriteLine($"[GROUPING] No images to group");
            RestoreSelectionAfterLoad();
            ResultsChanged?.Invoke(this, EventArgs.Empty);
            return;
        }
        
        // Do expensive grouping/sorting on background thread
        var groups = await Task.Run(() =>
        {
            try
            {
                return ImageGridGroupingService.CreateGroups(
                        imageSnapshot,
                        item => item.Entry,
                        currentGroupBy,
                        currentSortBy,
                        currentSortDesc,
                        randomSeed)
                    .Select(group => new PhotoGroup
                    {
                        Header = group.Header,
                        Items = new ObservableCollection<ImageThumbnailViewModel>(group.Items)
                    })
                    .ToList();
            }
            catch (Exception ex)
            {
                DebugLog.WriteLine($"[GROUPING] Error: {ex.Message}");
                return new List<PhotoGroup>();
            }
        });
        if (version != _groupingVersion) return;
        
        // Update UI on main thread
        if (App.MainWindow?.DispatcherQueue != null)
        {
            var tcs = new TaskCompletionSource<bool>();
            App.MainWindow.DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    if (version != _groupingVersion)
                    {
                        tcs.SetResult(true);
                        return;
                    }
                    _groupedImages.ReplaceAll(groups);
                    DebugLog.WriteLine($"[GROUPING] Added {GroupedImages.Count} groups to UI");
                    tcs.SetResult(true);
                }
                catch (Exception ex)
                {
                    DebugLog.WriteLine($"[GROUPING] Error updating UI: {ex.Message}");
                    tcs.SetException(ex);
                }
            });
            await tcs.Task;
        }
        // A superseded grouping must not publish the temporary empty grid of a newer load.
        if (version != _groupingVersion) return;
        RestoreSelectionAfterLoad();
        ResultsChanged?.Invoke(this, EventArgs.Empty);
    }
    
    public async Task ReshuffleAsync()
    {
        int nextSeed;
        do { nextSeed = Random.Shared.Next(); } while (nextSeed == _randomSeed);
        _randomSeed = nextSeed;
        await ApplyGroupingAsync();
    }

    [RelayCommand]
    private async Task SortByDateAsync()
    {
        _currentSortBy = "date_taken";
        SortDescending = true;
        SortField = "Date Taken";
        await LoadImagesAsync();
    }

    [RelayCommand]
    private async Task SortByNameAsync()
    {
        _currentSortBy = "file_name";
        SortDescending = false;
        SortField = "Name";
        await LoadImagesAsync();
    }

    [RelayCommand]
    private async Task SortByRatingAsync()
    {
        _currentSortBy = "rating";
        SortDescending = true;
        SortField = "Rating";
        await LoadImagesAsync();
    }

    public Task ApplySearchAsync(string text) => ApplySearchAsync(text, clearRefinement: false);

    internal async Task ApplySearchAsync(string text, bool clearRefinement)
    {
        _revealedExportPath = null;
        _revealedImportedPaths.Clear();
        _searchText = text;
        if (clearRefinement && Refinement.IsActive)
        {
            Refinement = ImageRefinementFilter.Empty;
            OnPropertyChanged(nameof(Refinement));
        }
        await LoadImagesAsync();
    }

    public Task<List<ImageEntry>> GetSearchSuggestionsAsync(string text, CancellationToken cancellationToken)
    {
        var scope = _searchScope;
        var sortBy = SortBy;
        var descending = SortDescending;
        var randomSeed = _randomSeed;
        return Task.Run(() => _searchRepo.FilterAsync(text,
            ImageGridGroupingService.SortItems(scope, image => image, sortBy, descending, randomSeed).ToList(),
            8, cancellationToken), cancellationToken);
    }

    [RelayCommand]
    private async Task ClearFilter()
    {
        _revealedExportPath = null;
        _revealedImportedPaths.Clear();
        _currentFolderFilters = null;
        _currentDateRootSelected = false;
        _currentYearFilters = null;
        _currentMonthFilters = null;
        _currentPeopleRootSelected = false;
        _currentPersonFilters = null;
        _currentTagRootSelected = false;
        _currentTagFilters = null;
        _currentFlaggedSelected = false;
        _currentNotTaggedSelected = false;
        _currentColorLabelFilters = null;
        _searchScope = [];
        Refinement = ImageRefinementFilter.Empty;
        OnPropertyChanged(nameof(Refinement));
        _thumbnailScheduler.CancelAll();
        _thumbnailLru.Clear();
        Images.Clear();
        SelectedImages.Clear();
        SelectedImage = null;
        _selectedPaths.Clear();
        _primarySelectedPath = null;
        if (!string.IsNullOrWhiteSpace(_searchText))
            await LoadImagesAsync();
        else
        {
            await ApplyGroupingAsync();
            ResultsChanged?.Invoke(this, EventArgs.Empty);
        }
        // Don't set status text here - let MainViewModel handle it
    }

    [RelayCommand]
    private void IncreaseThumbnailSize()
    {
        ThumbnailSize = Math.Min(ThumbnailSize + 40, 400);
    }

    [RelayCommand]
    private void DecreaseThumbnailSize()
    {
        ThumbnailSize = Math.Max(ThumbnailSize - 40, 100);
    }

    partial void OnSelectedImageChanged(ImageThumbnailViewModel? value)
    {
        if (_main.ImageViewer.IsOpen) return;
        // Push selection (single or multi) to the metadata panel.
        if (SelectedImages.Count > 0)
        {
            _main.MetadataPanel.ShowMetadata(SelectedImages.Select(vm => vm.Entry).ToList());
        }
        else if (value is not null)
        {
            _main.MetadataPanel.ShowMetadata(new[] { value.Entry });
        }
        else
        {
            _main.MetadataPanel.Clear();
        }
    }

    /// <summary>
    /// Re-pushes the current grid selection to the metadata panel. Used when the image viewer
    /// closes and the panel should go back to describing the selection.
    /// </summary>
    public void RefreshMetadataFromSelection() => OnSelectedImageChanged(SelectedImage);

    public void SelectViewerEntry(ImageEntry entry)
    {
        var item = Images.FirstOrDefault(image =>
            string.Equals(image.Entry.FilePath, entry.FilePath, StringComparison.OrdinalIgnoreCase));
        UpdateSelection(item is null ? [] : [item], item);
        SelectionRestoreRequested?.Invoke(this, new SelectionRestoreRequestedEventArgs(scrollIntoView: true));
    }

    /// <summary>
    /// Called by ImageGridView when the grid's SelectionChanged event fires.
    /// Updates the multi-select list and routes the primary item through OnSelectedImageChanged.
    /// </summary>
    public void UpdateSelection(IReadOnlyList<ImageThumbnailViewModel> selected, ImageThumbnailViewModel? primary)
    {
        _selectedPaths.Clear();
        foreach (var item in selected)
            _selectedPaths.Add(item.Entry.FilePath);
        _primarySelectedPath = primary?.Entry.FilePath;

        SelectedImages.Clear();
        SelectedImages.AddRange(selected);
        // Setting SelectedImage drives the metadata panel via OnSelectedImageChanged
        SelectedImage = primary;
    }

    private void RestoreSelectionAfterLoad()
    {
        var visibleSelection = Images
            .Where(item => _selectedPaths.Contains(item.Entry.FilePath))
            .ToList();
        var primary = visibleSelection.FirstOrDefault(item =>
            string.Equals(
                item.Entry.FilePath,
                _primarySelectedPath,
                StringComparison.OrdinalIgnoreCase))
            ?? visibleSelection.FirstOrDefault();

        SelectedImages.Clear();
        SelectedImages.AddRange(visibleSelection);
        SelectedImage = primary;
        _selectedPaths.Clear();
        foreach (var item in visibleSelection)
            _selectedPaths.Add(item.Entry.FilePath);
        _primarySelectedPath = primary?.Entry.FilePath;
        RefreshMetadataFromSelection();
        SelectionRestoreRequested?.Invoke(this, new SelectionRestoreRequestedEventArgs(scrollIntoView: false));
    }

    /// <summary>The filtered photos in the order the grid shows them (group order, then sort).</summary>
    public IReadOnlyList<ImageEntry> DisplayedEntries =>
        GroupedImages.Count > 0
            ? GroupedImages.SelectMany(group => group.Items).Select(vm => vm.Entry).ToList()
            : Images.Select(vm => vm.Entry).ToList();

    [RelayCommand]
    private void OpenViewer()
    {
        if (SelectedImage is not null)
        {
            _main.ImageViewer.OpenImage(SelectedImage.Entry, GetViewerImages());
        }
    }

    /// <summary>
    /// Returns the items a flag action applies to: the multi-selection when there is one,
    /// otherwise the single selected item.
    /// </summary>
    private List<ImageThumbnailViewModel> GetFlagTargets()
    {
        if (SelectedImages.Count > 0) return SelectedImages.ToList();
        return SelectedImage is null ? new List<ImageThumbnailViewModel>() : new() { SelectedImage };
    }

    /// <summary>
    /// Toggles the flag on the current selection (keyboard shortcut: F). Mixed selections are
    /// flagged first — a second press clears them, matching Photo Gallery's toggle behaviour.
    /// </summary>
    [RelayCommand]
    private async Task ToggleFlagAsync()
    {
        var targets = GetFlagTargets();
        if (targets.Count == 0) return;

        bool newValue = !targets.All(t => t.Entry.IsFlagged);
        await SetFlagAsync(targets, newValue);
    }

    /// <summary>
    /// Explicitly sets the flag on the given grid items (used by the context menu and the F key).
    /// </summary>
    public async Task SetFlagAsync(IReadOnlyList<ImageThumbnailViewModel> targets, bool flagged)
    {
        if (targets.Count == 0) return;

        await _main.SetFlagAsync(targets.Select(t => t.Entry).ToList(), flagged);
    }

    /// <summary>
    /// Applies the UI consequences of a flag change, wherever it was made: repaint the thumbnail
    /// badges, and drop items that no longer qualify when the flagged working set is the active
    /// filter. Called by <see cref="MainViewModel.SetFlagAsync"/> for every flag edit.
    /// </summary>
    public async Task OnFlagsChangedAsync(IReadOnlyList<ImageEntry> entries, bool flagged)
    {
        foreach (var entry in entries)
            NotifyFlagChanged(entry.FilePath);

        // The flagged working set is a live filter — drop items that no longer qualify.
        if (_currentFlaggedSelected ||
            Refinement.Flag != FlagFilterMode.Any)
            await LoadImagesAsync();
    }

    /// <summary>
    /// Re-reads the flag state of the grid item for the given path so the thumbnail badge stays
    /// in sync.
    /// </summary>
    public void NotifyFlagChanged(string filePath)
    {
        var vm = Images.FirstOrDefault(v => string.Equals(v.Entry.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        vm?.NotifyFlagChanged();
    }
}

public sealed class SelectionRestoreRequestedEventArgs(bool scrollIntoView) : EventArgs
{
    public bool ScrollIntoView { get; } = scrollIntoView;
}

public partial class ImageThumbnailViewModel : ObservableObject
{
    private readonly CancellationToken _cancellationToken;
    private bool _thumbnailLoaded;
    private string? _fastRecipeStamp;
    private int _thumbnailVersion;
    private volatile bool _hasThumbnailLoadFailed;
    private volatile int _loadedThumbnailSizeBucket;
    internal int ThumbnailVersion => _thumbnailVersion;
    internal bool HasThumbnailLoadFailed
    {
        get => _hasThumbnailLoadFailed;
        set => _hasThumbnailLoadFailed = value;
    }
    internal int LoadedThumbnailSizeBucket
    {
        get => _loadedThumbnailSizeBucket;
        set => _loadedThumbnailSizeBucket = value;
    }
    internal bool NeedsThumbnailLoad(int requiredSizeBucket) =>
        !_hasThumbnailLoadFailed &&
        (Thumbnail is null || (_loadedThumbnailSizeBucket > 0 && _loadedThumbnailSizeBucket < requiredSizeBucket));

    public ImageEntry Entry { get; private set; }
    
    /// <summary>
    /// Current index in the Images collection. Updated when items are added/removed.
    /// Used for viewport-aware loading without touching ObservableCollection during scroll.
    /// </summary>
    public int Index { get; set; }

    [ObservableProperty]
    public partial Microsoft.UI.Xaml.Media.ImageSource? Thumbnail { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    public string FileName => Entry.FileName;
    public string DateDisplay => Entry.DateTaken?.ToString("MMM d, yyyy") ?? "";
    public int? Rating => Entry.Rating;
    public bool IsFlagged => Entry.IsFlagged;
    public Microsoft.UI.Xaml.Visibility FlagVisibility => IsFlagged ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public bool IsVideo => Entry.MediaType == MediaType.Video;
    public Microsoft.UI.Xaml.Visibility VideoIconVisibility => IsVideo ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public ImageThumbnailViewModel(ImageEntry entry, CancellationToken cancellationToken = default)
        : this(entry, captureRecipeStamp: true, cancellationToken)
    {
    }

    internal ImageThumbnailViewModel(
        ImageEntry entry,
        bool captureRecipeStamp,
        CancellationToken cancellationToken = default)
    {
        Entry = entry;
        _fastRecipeStamp = captureRecipeStamp
            ? ImageEditService.CaptureFastRecipeStamp(entry.FilePath)
            : null;
        _cancellationToken = cancellationToken;

        IsLoading = true; // This initial set is OK (happens before binding)
    }

    internal void CaptureFastRecipeStamp()
    {
        _fastRecipeStamp = ImageEditService.CaptureFastRecipeStamp(Entry.FilePath);
    }

    public void UpdateEntry(ImageEntry entry)
    {
        Entry = entry;
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(DateDisplay));
        OnPropertyChanged(nameof(Rating));
        OnPropertyChanged(nameof(IsFlagged));
        OnPropertyChanged(nameof(FlagVisibility));
        OnPropertyChanged(nameof(IsVideo));
        OnPropertyChanged(nameof(VideoIconVisibility));
    }

    internal static ImageThumbnailViewModel CreateForRefresh(
        ImageEntry entry, ImageThumbnailViewModel? previous, CancellationToken cancellationToken = default)
    {
        if (previous?.Thumbnail is null)
            return new ImageThumbnailViewModel(entry, captureRecipeStamp: false, cancellationToken);

        var result = new ImageThumbnailViewModel(entry, captureRecipeStamp: true, cancellationToken);
        if (result.CanReuseThumbnail(previous))
        {
            result.Thumbnail = previous.Thumbnail;
            result._loadedThumbnailSizeBucket = previous._loadedThumbnailSizeBucket;
            result.IsLoading = false;
        }
        return result;
    }

    internal static bool CanReuseThumbnail(ImageEntry previous, ImageEntry current) =>
        string.Equals(previous.FilePath, current.FilePath, StringComparison.OrdinalIgnoreCase) &&
        previous.DateModified == current.DateModified && previous.FileSize == current.FileSize &&
        previous.MediaType == current.MediaType;

    internal bool CanReuseThumbnail(ImageThumbnailViewModel previous) =>
        CanReuseThumbnail(previous.Entry, Entry) &&
        previous._fastRecipeStamp is not null &&
        _fastRecipeStamp is not null &&
        string.Equals(previous._fastRecipeStamp, _fastRecipeStamp, StringComparison.Ordinal);

    /// <summary>
    /// Raises change notifications for the flag-derived properties after <see cref="Entry"/>'s
    /// flag has been updated, so the thumbnail badge repaints.
    /// </summary>
    public void NotifyFlagChanged()
    {
        OnPropertyChanged(nameof(IsFlagged));
        OnPropertyChanged(nameof(FlagVisibility));
    }

    /// <summary>
    /// Resets the thumbnail-loaded flag so the next call to <see cref="LoadThumbnailAsync"/>
    /// or <see cref="LoadThumbnailFromStreamAsync"/> re-fetches the bitmap from disk. Used
    /// after in-place edits (crop, rotate) so the grid reflects the new image content.
    /// </summary>
    public void InvalidateThumbnail()
    {
        _thumbnailLoaded = false;
        _thumbnailVersion++;
        _hasThumbnailLoadFailed = false;
        _loadedThumbnailSizeBucket = 0;
        _fastRecipeStamp = ImageEditService.CaptureFastRecipeStamp(Entry.FilePath);
        Thumbnail = null;
        IsLoading = true;
    }

    /// <summary>
    /// Releases an offscreen thumbnail bitmap during LRU eviction so memory stays bounded.
    /// Must be called on the UI thread.
    /// </summary>
    internal void ResetEvictedThumbnail()
    {
        _thumbnailLoaded = false;
        _thumbnailVersion++;
        _hasThumbnailLoadFailed = false;
        _loadedThumbnailSizeBucket = 0;
        Thumbnail = null;
        IsLoading = true;
    }

    internal void LoadThumbnailFromPixelData(ThumbnailPixelData data, int sizeBucket, int expectedVersion)
    {
        if (expectedVersion != _thumbnailVersion) return;
        try
        {
            var wb = new WriteableBitmap(data.Width, data.Height);
            using (var pixelStream = wb.PixelBuffer.AsStream())
            {
                pixelStream.Write(data.Pixels, 0, data.Pixels.Length);
            }
            wb.Invalidate();
            if (expectedVersion != _thumbnailVersion) return;
            _thumbnailLoaded = true;
            _hasThumbnailLoadFailed = false;
            _loadedThumbnailSizeBucket = sizeBucket;
            Thumbnail = wb;
            IsLoading = false;
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"LoadThumbnailFromPixelData failed for {FileName}: {ex.Message}");
            if (expectedVersion != _thumbnailVersion) return;
            _thumbnailLoaded = false;
            IsLoading = false;
        }
    }

    /// <summary>
    /// OBSOLETE: Lazy-loading replaced by batch loading with Windows thumbnail cache.
    /// This method is kept for backward compatibility but should not be called.
    /// </summary>
    [Obsolete("Use LoadThumbnailFromStreamAsync instead - called from LoadBatchAsync")]
    public async Task LoadThumbnailAsync()
    {
        if (_thumbnailLoaded)
            return;
        
        var version = _thumbnailVersion;
        try
        {
            if (_cancellationToken.IsCancellationRequested)
            {
                IsLoading = false;
                return;
            }

            // Fallback: use Windows thumbnail cache
            var streamBytes = await RecipeThumbnailService.GetThumbnailStreamAsync(Entry.FilePath, 180, _cancellationToken);
            if (streamBytes != null)
            {
                await LoadThumbnailFromStreamAsync(streamBytes, version);
            }
            else
            {
                if (version != _thumbnailVersion) return;
                IsLoading = false;
            }
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"LoadThumbnailAsync failed for {FileName}: {ex.Message}");
            if (version != _thumbnailVersion) return;
            IsLoading = false;
        }
    }
    
    /// <summary>
    /// Loads a thumbnail from encoded stream bytes (PNG/BMP from Windows cache).
    /// Much faster than pixel decode - just uses BitmapImage.SetSourceAsync on pre-encoded data.
    /// </summary>
    public async Task LoadThumbnailFromStreamAsync(byte[] streamBytes, int? expectedVersion = null)
    {
        if (expectedVersion.HasValue && expectedVersion.Value != _thumbnailVersion) return;
        if (_thumbnailLoaded) return;
        _thumbnailLoaded = true;
        var version = _thumbnailVersion;
        
        try
        {
            var bitmapImage = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            using (var stream = new MemoryStream(streamBytes))
            {
                await bitmapImage.SetSourceAsync(stream.AsRandomAccessStream());
            }
            if (version != _thumbnailVersion) return;
            Thumbnail = bitmapImage;
            IsLoading = false;
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"LoadThumbnailFromStreamAsync failed for {FileName}: {ex.Message}");
            if (version != _thumbnailVersion) return;
            _thumbnailLoaded = false;
            IsLoading = false;
        }
    }
    
    /// <summary>
    /// Loads a thumbnail from raw BGRA8 pixel data. Uses WriteableBitmap for fast rendering.
    /// Pixels are already decoded on background thread, UI thread only does memory copy.
    /// </summary>
    public void LoadThumbnailFromPixels(byte[] pixels, int width, int height, Diagnostics.PerformanceProfiler profiler)
    {
        if (_thumbnailLoaded) return;
        _thumbnailLoaded = true;
        
        try
        {
            App.MainWindow.DispatcherQueue.TryEnqueue(() =>
            {
                using (profiler.StartTimer("UI_CREATE_WRITEABLEBITMAP", FileName))
                {
                    try
                    {
                        // Create WriteableBitmap and write pixels directly - should be <5ms
                        var wb = new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(width, height);
                        
                        using (profiler.StartTimer("UI_PIXEL_COPY", FileName))
                        {
                            using (var pixelStream = wb.PixelBuffer.AsStream())
                            {
                                pixelStream.Write(pixels, 0, pixels.Length);
                            }
                        }
                        
                        using (profiler.StartTimer("UI_SET_THUMBNAIL", FileName))
                        {
                            Thumbnail = wb;
                        }
                    }
                    catch (Exception ex)
                    {
                        DebugLog.WriteLine($"LoadThumbnailFromPixels FAILED: {FileName} - {ex.Message}");
                    }
                    finally
                    {
                        IsLoading = false;
                    }
                }
            });
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"LoadThumbnailFromPixels dispatch FAILED: {FileName} - {ex.Message}");
            IsLoading = false;
        }
    }
}
