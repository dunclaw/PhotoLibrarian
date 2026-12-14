// Copyright (c) Duncan Lawler. All Rights Reserved.

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Windows.ApplicationModel.Resources;
using PhotoLibrarian.Core.Data;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Diagnostics;
using PhotoLibrarian.Services;
using System.Collections.ObjectModel;

namespace PhotoLibrarian.ViewModels;

public partial class FolderNavigationViewModel : ObservableObject
{
    private readonly CacheDatabase _db;
    private readonly FolderScannerService _scanner;
    private readonly LibraryIndexingService _indexingService;
    private readonly MainViewModel _main;
    private CancellationTokenSource? _indexCts;
    private CancellationTokenSource? _addedFolderIndexCts;
    private readonly SemaphoreSlim _removeGate = new(1, 1);
    private static readonly ResourceLoader Resources = new(
        Path.Combine(AppContext.BaseDirectory, "PhotoLibrarian.pri"), "Resources");

    public ObservableCollection<FolderNode> RootFolders { get; } = [];

    internal bool WatchedFoldersLoaded { get; private set; }
    internal bool HasWatchedFolders { get; private set; }
    internal bool IsIndexingAddedFolder => _addedFolderIndexCts is not null;
    internal Task AddedFolderIndexing { get; private set; } = Task.CompletedTask;

    [ObservableProperty]
    public partial FolderNode? SelectedFolder { get; set; }

    public FolderNavigationViewModel(
        CacheDatabase db,
        FolderScannerService scanner,
        LibraryIndexingService indexingService,
        MainViewModel main)
    {
        _db = db;
        _scanner = scanner;
        _indexingService = indexingService;
        _main = main;
    }

    public async Task LoadWatchedFoldersAsync()
    {
        var folders = await new WatchedFolderRepository(_db).GetAllAsync();
        RootFolders.Clear();
        foreach (var folder in folders)
        {
            var path = folder.Path;
            var node = new FolderNode
            {
                Id = folder.Id,
                Path = path,
                Name = path, // Show full path for root folders
                IncludeSubfolders = folder.IncludeSubfolders,
                IsRootFolder = true
            };
            BuildChildNodes(node);
            RootFolders.Add(node);
        }
        _main.SyncWatchedFolders();
        HasWatchedFolders = folders.Count > 0;
        WatchedFoldersLoaded = true;
        OnPropertyChanged(nameof(HasWatchedFolders));
    }

    public static void BuildChildNodes(FolderNode parent)
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(parent.Path))
            {
                var child = new FolderNode
                {
                    Path = dir,
                    Name = System.IO.Path.GetFileName(dir)
                };
                // Only one level deep initially; expand on demand
                if (Directory.GetDirectories(dir).Length > 0)
                    child.Children.Add(new FolderNode { Name = "Loading…", Path = "" }); // placeholder
                parent.Children.Add(child);
            }
        }
        catch { /* Access denied, etc. */ }
    }

    [RelayCommand]
    private Task AddFolderAsync() => AddFolderAsync(
        async () => (await App.FolderPickerService.PickFolderAsync())?.Path);

    internal async Task AddFolderAsync(Func<Task<string?>> pickFolderPathAsync)
    {
        try
        {
            var path = await pickFolderPathAsync();
            if (path is null)
                return;

            await new WatchedFolderRepository(_db).AddAsync(path);
            _indexCts?.Cancel();
            var indexing = _indexCts = _addedFolderIndexCts = new CancellationTokenSource();
            OnPropertyChanged(nameof(IsIndexingAddedFolder));
            try
            {
                await LoadWatchedFoldersAsync();
            }
            catch
            {
                FinishAddedFolderIndexing(indexing);
                throw;
            }

            AddedFolderIndexing = IndexAddedFolderAsync(path, indexing);
        }
        catch (Exception exception)
        {
            ReportAddFolderFailure("WatchedFolderUpdateFailed", exception);
        }
    }

    private async Task IndexAddedFolderAsync(string path, CancellationTokenSource indexing)
    {
        var token = indexing.Token;
        try
        {
            await Task.Run(() => _indexingService.IndexFolderAsync(path, true, token), token);
            if (!token.IsCancellationRequested)
                await _main.RefreshAfterIndexAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A subsequent folder change or refresh superseded this scan.
        }
        catch (Exception exception)
        {
            ReportAddFolderFailure("WatchedFolderIndexFailed", exception);
        }
        finally
        {
            FinishAddedFolderIndexing(indexing);
        }
    }

    private void FinishAddedFolderIndexing(CancellationTokenSource indexing)
    {
        if (_indexCts == indexing)
            _indexCts = null;
        indexing.Dispose();
        if (_addedFolderIndexCts != indexing)
            return;
        _addedFolderIndexCts = null;
        OnPropertyChanged(nameof(IsIndexingAddedFolder));
    }

    private void ReportAddFolderFailure(string resourceKey, Exception exception)
    {
        DebugLog.WriteLine($"AddFolderAsync failed: {exception}");
        _main.ReportStatusOutcome(ResourceStrings.Format(resourceKey, exception.Message));
    }

    [RelayCommand]
    private async Task RemoveFolderAsync()
    {
        if (SelectedFolder is null) return;

        // Find the root folder for the selected folder
        FolderNode? rootToRemove = null;
        if (SelectedFolder.Id > 0)
        {
            // This is a root folder
            rootToRemove = SelectedFolder;
        }
        else
        {
            // This is a subfolder - find its root
            foreach (var root in RootFolders)
            {
                if (WatchedFolderScope.ContainsFile(
                    Path.Combine(SelectedFolder.Path, "_"), root.Path, root.IncludeSubfolders))
                {
                    rootToRemove = root;
                    break;
                }
            }
        }

        if (rootToRemove is null || rootToRemove.Id <= 0) return;

        await RemoveWatchedFolderAsync(rootToRemove);
    }

    public async Task RemoveWatchedFolderAsync(FolderNode folder)
    {
        await _removeGate.WaitAsync();
        try
        {
            _main.PauseBackgroundIndexing();
            await _main.PauseRecognitionForFolderChangeAsync();
            _indexCts?.Cancel();
            _main.ImageGrid.InvalidateWatchedFolders();
            await new WatchedFolderRepository(_db).RemoveAsync(folder.Id);
            _scanner.StopWatching(folder.Path);
            if (SelectedFolder is not null &&
                WatchedFolderScope.ContainsFile(
                    Path.Combine(SelectedFolder.Path, "_"), folder.Path, true))
                SelectedFolder = null;
            await LoadWatchedFoldersAsync();
            if (_main.ImageViewer.CurrentEntry is { } current &&
                !RootFolders.Any(root => WatchedFolderScope.ContainsFile(
                    current.FilePath, root.Path, root.IncludeSubfolders)))
                _main.ImageViewer.CloseCommand.Execute(null);
            await _main.RefreshAfterIndexAsync();
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"RemoveWatchedFolderAsync failed: {ex}");
            _main.ReportStatusOutcome(string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                Resources.GetString("WatchedFolderUpdateFailed"), ex.Message));
        }
        finally
        {
            _main.ResumeRecognitionAfterFolderChange();
            _removeGate.Release();
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        DebugLog.WriteLine("RefreshAsync: Starting refresh");
        _indexCts?.Cancel();
        _indexCts = new CancellationTokenSource();
        var ct = _indexCts.Token;
        var folders = RootFolders.ToList();

        _ = Task.Run(async () =>
        {
            try
            {
                var pruned = await _main.PruneConfirmedMissingAsync(ct);
                if (pruned > 0)
                    DebugLog.WriteLine($"RefreshAsync [Background]: Pruned {pruned} deleted file(s)");

                foreach (var folder in folders)
                {
                    ct.ThrowIfCancellationRequested();
                    DebugLog.WriteLine($"RefreshAsync [Background]: Calling IndexFolderAsync for '{folder.Path}'");
                    await _indexingService.IndexFolderAsync(folder.Path, folder.IncludeSubfolders, ct, verifyContent: true);
                    DebugLog.WriteLine($"RefreshAsync [Background]: IndexFolderAsync completed for '{folder.Path}'");
                }

                App.MainWindow?.DispatcherQueue.TryEnqueue(async () =>
                {
                    await _main.RefreshAfterIndexAsync();
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                DebugLog.WriteLine("RefreshAsync [Background]: Cancelled");
            }
            catch (Exception ex)
            {
                DebugLog.WriteLine($"RefreshAsync [Background]: ERROR - {ex.Message}");
            }
        }, ct);

        DebugLog.WriteLine("RefreshAsync: Background refresh started");
    }

    partial void OnSelectedFolderChanged(FolderNode? value)
    {
        DebugLog.WriteLine($"OnSelectedFolderChanged: value={value?.Path ?? "null"}");
        if (value is not null && value.Path.Length > 0)
        {
            // Expand lazy children
            if (value.Children.Count == 1 && value.Children[0].Path == "")
            {
                value.Children.Clear();
                BuildChildNodes(value);
            }

            // Filter image grid to this folder
            DebugLog.WriteLine($"OnSelectedFolderChanged: Calling FilterByFolderAsync with path='{value.Path}'");
            _ = _main.ImageGrid.FilterByFolderAsync(value.Path);
        }
    }
}

public partial class FolderNode : ObservableObject
{
    public long Id { get; set; }
    public required string Name { get; set; }
    public required string Path { get; set; }
    public bool IncludeSubfolders { get; set; }
    public bool IsRootFolder { get; set; }
    public ObservableCollection<FolderNode> Children { get; } = [];

    public string DisplayName => IsRootFolder ? Name : System.IO.Path.GetFileName(Path);
    
    // Use Windows Explorer folder icon
    public string IconGlyph => IsRootFolder ? "\uE8B7" : "\uE8D5"; // Library for root, folder for children
    
    public Windows.UI.Text.FontWeight FontWeight => IsRootFolder 
        ? new Windows.UI.Text.FontWeight { Weight = 600 } // SemiBold
        : new Windows.UI.Text.FontWeight { Weight = 400 }; // Normal
    
    public Microsoft.UI.Xaml.Visibility ShowPathVisibility => IsRootFolder 
        ? Microsoft.UI.Xaml.Visibility.Visible 
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public override string ToString() => DisplayName;
}
