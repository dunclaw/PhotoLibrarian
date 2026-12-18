// Copyright (c) Duncan Lawler. All Rights Reserved.
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Diagnostics;
using PhotoLibrarian.Services;

namespace PhotoLibrarian.ViewModels;

public partial class ImageViewerViewModel : ObservableObject
{
    private List<ImageEntry> _allImages = [];
    private int _currentIndex;
    private int _loadVersion;
    private readonly object _readSync = new();
    private readonly HashSet<TaskCompletionSource> _activeReads = [];
    private readonly SemaphoreSlim _editReadPause = new(1, 1);
    private TaskCompletionSource? _resumeReads;
    private bool _readsStopping;
    private string? _pendingExportPath;
    private ViewerRasterFrame? _loadedRaster;
    private readonly ViewerEffectService _effects = new(new OriginalBackupService());
    public bool IsApplyingEffect { get; private set; }
    public bool IsEffectImageUpdate { get; private set; }
    public bool CanUndoEffect => !IsPhotoFuseActive && !IsApplyingEffect && CurrentEntry is { } entry && _effects.CanUndo(entry.FilePath);
    public bool CanRedoEffect => !IsPhotoFuseActive && !IsApplyingEffect && CurrentEntry is { } entry && _effects.CanRedo(entry.FilePath);
    public event Func<string, Task>? EffectRecipeChanged;
    internal Func<string, string, Func<string, Task>, Task<bool>>? PersistEditAsync { get; set; }

    private void NotifyEffectHistory()
    {
        OnPropertyChanged(nameof(CanUndoEffect));
        OnPropertyChanged(nameof(CanRedoEffect));
    }

    public async Task ApplyEffectAsync(PhotoEffect effect)
    {
        if (PersistEditAsync is null)
        {
            await UpdateEffectAsync(path => _effects.SelectAsync(path, effect));
            return;
        }
        var entry = CurrentEntry;
        if (entry is null || IsVideo || IsApplyingEffect || IsPhotoFuseActive) return;
        IsApplyingEffect = true;
        NotifyEffectHistory();
        try
        {
            await PersistEditAsync($"effect {effect}", entry.FilePath, async copy =>
            {
                var parameters = ImageEditService.ReadEditParameters(copy);
                if (parameters.Effect == effect) return;
                parameters.Effect = effect;
                _ = await ViewerEffectService.RenderAsync(copy, parameters);
                await ImageEditService.WritePendingRecipeAsync(copy, parameters);
            });
        }
        finally
        {
            IsApplyingEffect = false;
            NotifyEffectHistory();
        }
    }

    public Task UndoEffectAsync() => UpdateEffectAsync(path => _effects.MoveHistoryAsync(path, undo: true));
    public Task RedoEffectAsync() => UpdateEffectAsync(path => _effects.MoveHistoryAsync(path, undo: false));

    private async Task UpdateEffectAsync(Func<string, Task<ImageEditRenderer.RenderedPixels>> render)
    {
        var entry = CurrentEntry;
        if (entry is null || IsVideo || IsApplyingEffect || IsPhotoFuseActive) return;
        IsApplyingEffect = true;
        NotifyEffectHistory();
        var version = ++_loadVersion;
        try
        {
            var rendered = await render(entry.FilePath);
            var bitmap = await CreateRecipeBitmapAsync(rendered);
            if (version == _loadVersion && ReferenceEquals(entry, CurrentEntry))
            {
                IsEffectImageUpdate = true;
                try { CurrentImage = bitmap; }
                finally { IsEffectImageUpdate = false; }
            }
            if (EffectRecipeChanged is { } changed) await changed(entry.FilePath);
        }
        finally
        {
            IsApplyingEffect = false;
            NotifyEffectHistory();
        }
    }

    private static Task<BitmapImage> CreateRecipeBitmapAsync(ImageEditRenderer.RenderedPixels rendered) =>
        ViewerImageLoader.CreateBitmapAsync(rendered);

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    /// <summary>Session-only preference; the normal grid always shows its information pane.</summary>
    [ObservableProperty]
    public partial bool IsInformationPaneVisible { get; set; } = true;

    public bool ShouldShowInformationPane => !IsOpen || IsInformationPaneVisible;

    partial void OnIsOpenChanged(bool value) => OnPropertyChanged(nameof(ShouldShowInformationPane));
    partial void OnIsInformationPaneVisibleChanged(bool value) => OnPropertyChanged(nameof(ShouldShowInformationPane));

    [RelayCommand]
    private void ToggleInformationPane() => IsInformationPaneVisible = !IsInformationPaneVisible;

    [ObservableProperty]
    public partial BitmapImage? CurrentImage { get; set; }

    internal ViewerCropSource? GetCropSource(BitmapImage bitmap)
    {
        if (_loadedRaster is not { Identity: { } identity, Recipe: { } recipe } frame ||
            !ReferenceEquals(CurrentImage, bitmap) || !ReferenceEquals(frame.Bitmap, bitmap) ||
            !string.Equals(CurrentEntry?.FilePath, frame.Path, StringComparison.OrdinalIgnoreCase))
            return null;

        // A BitmapImage can finish opening after the loader returns.
        return new(frame.Path, identity, new((uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, recipe));
    }

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial string ImageInfo { get; set; }

    [ObservableProperty]
    public partial double ZoomFactor { get; set; }

    [ObservableProperty]
    public partial bool IsVideo { get; set; }

    [ObservableProperty]
    public partial bool IsAnimatedGif { get; set; }

    [ObservableProperty]
    public partial string? VideoPath { get; set; }

    /// <summary>
    /// The currently-viewed photo or video entry, or null if the viewer is closed.
    /// Used by the ribbon/crop overlay to know which file to act on.
    /// </summary>
    public ImageEntry? CurrentEntry =>
        IsOpen && _currentIndex >= 0 && _currentIndex < _allImages.Count
            ? _allImages[_currentIndex]
            : null;

    /// <summary>The photos the viewer is stepping through (the grid's filtered set when opened).</summary>
    public IReadOnlyList<ImageEntry> Images => _allImages;

    /// <summary>
    /// Raised whenever the viewer moves to a different image (or closes, with null). Lets the
    /// metadata panel follow the image on screen instead of staying on the grid selection.
    /// </summary>
    public event Action<ImageEntry?>? CurrentEntryChanged;
    public bool IsPhotoFuseActive { get; set; }
    internal VideoEditSession? VideoEdit { get; set; }

    private void RaiseCurrentEntryChanged()
    {
        NotifyEffectHistory();
        OnPropertyChanged(nameof(CurrentEntry));
        CurrentEntryChanged?.Invoke(CurrentEntry);
    }

    public ImageViewerViewModel()
    {
        Title = "";
        ImageInfo = "";
        ZoomFactor = 1.0;
    }

    public void OpenImage(ImageEntry entry, List<ImageEntry> allImages) =>
        OpenImage(entry, allImages, exported: false);

    private void OpenImage(ImageEntry entry, List<ImageEntry> allImages, bool exported)
    {
        if (IsPhotoFuseActive)
        {
            App.ViewModel.StatusText = PhotoFuseStrings.Get("FuseExitBeforeNavigate");
            return;
        }
        if (VideoEdit is { } edit &&
            !(exported && string.Equals(edit.PublishedPath, entry.FilePath, StringComparison.OrdinalIgnoreCase)))
        {
            if (string.Equals(entry.FilePath, edit.SourcePath, StringComparison.OrdinalIgnoreCase)) return;
            _ = OpenAfterVideoEditAsync(edit, entry, allImages.ToList(), exported);
            return;
        }

        OpenImageCore(entry, allImages.ToList(), exported);
    }

    private async Task OpenAfterVideoEditAsync(
        VideoEditSession edit, ImageEntry entry, List<ImageEntry> images, bool exported)
    {
        if (await edit.TryLeaveAsync())
            OpenImageCore(entry, images, exported);
    }

    private void OpenImageCore(ImageEntry entry, List<ImageEntry> images, bool exported)
    {
        if (exported) _pendingExportPath = entry.FilePath;
        _allImages = images;
        _currentIndex = _allImages.FindIndex(image =>
            string.Equals(image.FilePath, entry.FilePath, StringComparison.OrdinalIgnoreCase));
        if (_currentIndex < 0)
        {
            _currentIndex = _allImages.Count;
            _allImages.Add(entry);
        }
        IsOpen = true;
        CurrentImage = null;
        _ = LoadCurrentImageAsync();
    }

    public void OpenExportedVideo(ImageEntry exportedEntry)
    {
        ArgumentNullException.ThrowIfNull(exportedEntry);
        if (exportedEntry.MediaType != MediaType.Video)
            throw new ArgumentException("The exported copy must be a video.", nameof(exportedEntry));
        var path = exportedEntry.FilePath;
        var entries = _allImages.ToList();
        var index = entries.FindIndex(image =>
            string.Equals(image.FilePath, path, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
            entries[index] = exportedEntry;
        else
            entries.Insert(Math.Min(_currentIndex + 1, entries.Count), exportedEntry);
        OpenImage(exportedEntry, entries, exported: true);
    }

    public void UpdateLibraryImages(List<ImageEntry> images)
    {
        if (IsPhotoFuseActive) return; // Keep the base stable during indexing/filter refreshes.
        var current = CurrentEntry;
        if (current is null) return;

        _allImages = images.ToList();
        _currentIndex = images.FindIndex(image =>
            string.Equals(image.FilePath, current.FilePath, StringComparison.OrdinalIgnoreCase));
        bool isPendingExport = string.Equals(current.FilePath, _pendingExportPath, StringComparison.OrdinalIgnoreCase);
        if (_currentIndex >= 0 && isPendingExport)
            _pendingExportPath = null;

        if (_currentIndex < 0 && (isPendingExport || VideoEdit is not null))
        {
            // Filters and background indexing must not replace pending work or a just-exported copy.
            _currentIndex = _allImages.Count;
            _allImages.Add(current);
        }
        else if (_allImages.Count == 0)
        {
            Close();
            return;
        }
        else if (_currentIndex < 0)
        {
            _currentIndex = 0;
            CurrentImage = null;
            _ = LoadCurrentImageAsync();
            return;
        }
        ImageInfo = $"{_currentIndex + 1} / {_allImages.Count}";
        RaiseCurrentEntryChanged();
    }

    [RelayCommand]
    private void Close() => _ = TryCloseAsync();

    internal async Task<bool> TryCloseAsync()
    {
        if (IsPhotoFuseActive)
        {
            App.ViewModel.StatusText = PhotoFuseStrings.Get("FuseExitBeforeNavigate");
            return false;
        }
        if (VideoEdit is { } edit && !await edit.TryLeaveAsync()) return false;
        _loadVersion++;
        _pendingExportPath = null;
        IsOpen = false;
        CurrentImage = null;
        IsAnimatedGif = false;
        _loadedRaster = default;
        VideoPath = null;
        IsVideo = false;
        RaiseCurrentEntryChanged();
        return true;
    }

    /// <summary>
    /// Reload the current image from disk (used after edits like crop that change the file content).
    /// </summary>
    public async Task ReloadCurrentImageAsync()
    {
        await LoadCurrentImageAsync();
    }

    private sealed class ReadLease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    private async Task<IDisposable?> BeginFileReadAsync()
    {
        while (true)
        {
            Task resume;
            lock (_readSync)
            {
                if (_readsStopping) return null;
                if (_resumeReads is null)
                {
                    var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _activeReads.Add(completed);
                    return new ReadLease(() =>
                    {
                        lock (_readSync) _activeReads.Remove(completed);
                        completed.TrySetResult();
                    });
                }
                resume = _resumeReads.Task;
            }
            await resume;
        }
    }

    internal async Task<IDisposable> PauseFileReadsAsync()
    {
        await _editReadPause.WaitAsync();
        Task[] reads;
        TaskCompletionSource resume;
        lock (_readSync)
        {
            resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _resumeReads = resume;
            reads = _activeReads.Select(read => read.Task).ToArray();
        }
        await Task.WhenAll(reads);
        return new ReadLease(() =>
        {
            lock (_readSync) _resumeReads = null;
            resume.TrySetResult();
            _editReadPause.Release();
        });
    }

    internal async Task StopFileReadsAsync()
    {
        Task[] reads;
        lock (_readSync)
        {
            if (!_readsStopping) _loadVersion++;
            _readsStopping = true;
            _resumeReads?.TrySetResult();
            reads = _activeReads.Select(read => read.Task).ToArray();
        }
        await Task.WhenAll(reads);
    }

    [RelayCommand]
    private Task NextImageAsync() => NavigateAsync(1);

    [RelayCommand]
    private Task PreviousImageAsync() => NavigateAsync(-1);

    private async Task NavigateAsync(int direction)
    {
        if (IsPhotoFuseActive || _allImages.Count == 0) return;
        if (VideoEdit is { } edit && (_allImages.Count == 1 || !await edit.TryLeaveAsync())) return;
        if (!IsOpen || _allImages.Count == 0) return;
        _currentIndex = (_currentIndex + direction + _allImages.Count) % _allImages.Count;
        await LoadCurrentImageAsync();
    }

    [RelayCommand]
    private void ZoomIn()
    {
        ZoomFactor = Math.Min(ZoomFactor * 1.25, 10.0);
    }

    [RelayCommand]
    private void ZoomOut()
    {
        ZoomFactor = Math.Max(ZoomFactor / 1.25, 0.1);
    }

    [RelayCommand]
    private void ZoomFit()
    {
        ZoomFactor = 1.0;
    }

    private async Task LoadCurrentImageAsync()
    {
        if (!IsOpen || _currentIndex < 0 || _currentIndex >= _allImages.Count) return;

        var loadVersion = ++_loadVersion;
        var entry = _allImages[_currentIndex];
        Title = entry.FileName;
        ImageInfo = $"{_currentIndex + 1} / {_allImages.Count}";
        IsAnimatedGif = false;
        _loadedRaster = default;
        CurrentImage = null;
        RaiseCurrentEntryChanged();

        if (entry.MediaType == MediaType.Video)
        {
            IsVideo = true;
            VideoPath = entry.FilePath;
            CurrentImage = null;
            return;
        }

        IsVideo = false;
        VideoPath = null;
        if (string.Equals(Path.GetExtension(entry.FilePath), ".gif", StringComparison.OrdinalIgnoreCase))
        {
            IsAnimatedGif = true;
            ZoomFactor = 1.0;
            return;
        }

        try
        {
            using var read = await BeginFileReadAsync();
            if (read is null || loadVersion != _loadVersion) return;
            var loaded = await ViewerImageLoader.LoadViewerRasterAsync(entry.FilePath);
            if (loadVersion != _loadVersion) return;
            _loadedRaster = loaded;
            CurrentImage = loaded.Bitmap;
            ZoomFactor = 1.0;
        }
        catch (Exception ex)
        {
            DebugLog.WriteLine($"Failed to load viewer image '{entry.FilePath}': {ex}");
            if (loadVersion == _loadVersion)
                CurrentImage = null;
        }
    }
}
