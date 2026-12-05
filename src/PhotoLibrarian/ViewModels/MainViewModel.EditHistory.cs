// Copyright (c) Duncan Lawler. All Rights Reserved.
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;

namespace PhotoLibrarian.ViewModels;

public partial class MainViewModel
{
    private sealed record CachedEditState(ImageEntry Image, IReadOnlyCollection<ImageTag> Tags);

    private readonly string _editHistoryDirectory = Path.Combine(
        AppDataPaths.EditHistoryDirectory, Guid.NewGuid().ToString("N"));

    public EditHistoryService EditHistory { get; } = new();

    /// <summary>
    /// Prepare all members of a batch on private files before publishing any of them.
    /// The cache is derived state; exact before/after cache snapshots also preserve legacy
    /// tags/flags that have not yet been migrated into portable metadata.
    /// </summary>
    public async Task<bool> RunPhotoEditAsync(string label, IReadOnlyCollection<string> paths,
        Func<IReadOnlyDictionary<string, string>, Task> prepare,
        string? expectedIdentity = null,
        IReadOnlyDictionary<string, string>? expectedIdentities = null)
    {
        if (paths.Count == 0) return false;
        var result = await RunPhotoEditWithResultAsync(label, paths, prepare, expectedIdentity, expectedIdentities);
        if (result.Message is not null) StatusText = result.Message;
        return result.Status is EditHistoryStatus.Applied or EditHistoryStatus.Empty;
    }

    internal Task<EditHistoryResult> RunPhotoEditWithResultAsync(
        string label, IReadOnlyCollection<string> paths,
        Func<IReadOnlyDictionary<string, string>, Task> prepare,
        string? expectedIdentity = null,
        IReadOnlyDictionary<string, string>? expectedIdentities = null,
        CancellationToken cancellationToken = default) =>
        RunPhotoEditWithResultAsync(label, paths, prepare, backupAfterPreparation: false,
            expectedIdentity, expectedIdentities, cancellationToken);

    private async Task<EditHistoryResult> RunPhotoEditWithResultAsync(
        string label, IReadOnlyCollection<string> paths,
        Func<IReadOnlyDictionary<string, string>, Task> prepare, bool backupAfterPreparation,
        string? expectedIdentity = null,
        IReadOnlyDictionary<string, string>? expectedIdentities = null,
        CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0) return new(EditHistoryStatus.Empty);
        var originals = paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        label += originals.Length == 1
            ? $" - {Path.GetFileName(originals[0])}"
            : $" ({originals.Length} photos)";
        FileEditTransaction? transaction = null;
        IReadOnlyList<CachedEditState> before = [];
        IReadOnlyList<CachedEditState> after = [];
        var resume = false;
        try
        {
            return await EditHistory.ExecuteAsync(label, ApplyAsync, MoveAsync, Release);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            transaction?.Dispose();
            throw;
        }
        catch (Exception exception)
        {
            var message = $"{label} failed: {exception.Message}";
            Diagnostics.DebugLog.WriteLine($"[HISTORY] {message}\n{exception}");
            return new(EditHistoryStatus.Failed, message);
        }
        finally
        {
            ResumeFaceDetection(resume);
        }

        async Task<EditHistoryResult> ApplyAsync()
        {
            cancellationToken.ThrowIfCancellationRequested();
            resume = await PauseFaceDetectionAsync();
            if (backupAfterPreparation && expectedIdentity is not null &&
                await FileEditTransaction.ReadIdentityAsync(originals.Single(), cancellationToken) != expectedIdentity)
                return new(EditHistoryStatus.Conflict);
            await EnsureFaceMetadataPersistedAsync();
            if (expectedIdentity is not null &&
                await FileEditTransaction.ReadIdentityAsync(originals.Single()) != expectedIdentity)
            {
                return new(EditHistoryStatus.Conflict,
                    "The photo or its metadata changed since the editor opened. Close and reopen it before saving.");
            }
            if (expectedIdentities is not null)
            {
                foreach (var path in originals)
                {
                    if (expectedIdentities.TryGetValue(path, out var identity) &&
                        await FileEditTransaction.ReadIdentityAsync(path, cancellationToken) != identity)
                    {
                        return new(EditHistoryStatus.Conflict,
                            $"The photo or its metadata changed before the batch edit: {Path.GetFileName(path)}.");
                    }
                }
            }
            before = await CaptureCacheAsync(originals, cancellationToken);
            if (!backupAfterPreparation)
                await BackUpOriginalsAsync();
            transaction = await FileEditTransaction.PrepareAsync(
                _editHistoryDirectory, originals, prepare, cancellationToken);
            if (expectedIdentity is not null && transaction.InputIdentity(originals.Single()) != expectedIdentity)
            {
                transaction.Dispose();
                return new(EditHistoryStatus.Conflict,
                    "The photo or its metadata changed since the editor opened. Close and reopen it before saving.");
            }
            if (expectedIdentities is not null)
            {
                foreach (var path in originals)
                {
                    if (expectedIdentities.TryGetValue(path, out var identity) &&
                        transaction.InputIdentity(path) != identity)
                    {
                        transaction.Dispose();
                        return new(EditHistoryStatus.Conflict,
                            $"The photo or its metadata changed before the batch edit: {Path.GetFileName(path)}.");
                    }
                }
            }
            if (!transaction.HasChanges)
            {
                transaction.Dispose();
                return new(EditHistoryStatus.Empty);
            }
            // A crop rejected on the staged source must not leave a backup behind.
            if (backupAfterPreparation)
            {
                try
                {
                    if (expectedIdentity is not null &&
                        await FileEditTransaction.ReadIdentityAsync(originals.Single(), cancellationToken) != expectedIdentity)
                    {
                        transaction.Dispose();
                        return new(EditHistoryStatus.Conflict);
                    }
                    await BackUpOriginalsAsync();
                }
                catch
                {
                    transaction.Dispose();
                    throw;
                }
            }
            using var viewerPause = await ImageViewer.PauseFileReadsAsync();
            EditHistoryResult result;
            try
            {
                result = await transaction.MoveAsync(undo: false, async () =>
                {
                    foreach (var path in originals)
                    {
                        await _indexingService.IndexFileAsync(path);
                        var image = await _imageRepo.GetByPathAsync(path);
                        if (image is not null)
                            await _imageRepo.UpdateFlagAsync(image.Id, _metadataReader.ReadMetadata(path).IsFlagged);
                    }
                    after = await CaptureCacheAsync(originals);
                    // Refresh reloads the viewer, so resume reads after publication.
                    viewerPause.Dispose();
                    await RefreshHistorySurfacesAsync(originals);
                }, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Cancellation is only observed before publication; there is no cache edit to roll back.
                throw;
            }
            catch
            {
                await RestoreCacheAsync(before);
                throw;
            }
            if (result.Status != EditHistoryStatus.Applied)
                transaction.Dispose();
            return result;
        }

        async Task BackUpOriginalsAsync()
        {
            foreach (var path in originals)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!RawToneMappingService.IsRaw(path))
                    await _backupService.BackupOriginalAsync(path);
            }
        }

        async Task<EditHistoryResult> MoveAsync(bool undo)
        {
            var wasRunning = await PauseFaceDetectionAsync();
            try
            {
                await EnsureFaceMetadataPersistedAsync();
                using var viewerPause = await ImageViewer.PauseFileReadsAsync();
                return await transaction!.MoveAsync(undo, async () =>
                {
                    await RestoreCacheAsync(undo ? before : after);
                    viewerPause.Dispose();
                    await RefreshHistorySurfacesAsync(originals);
                });
            }
            catch
            {
                await RestoreCacheAsync(undo ? after : before);
                throw;
            }
            finally { ResumeFaceDetection(wasRunning); }
        }

        void Release() => transaction?.Dispose();
    }

    private async Task<IReadOnlyList<CachedEditState>> CaptureCacheAsync(
        IEnumerable<string> paths, CancellationToken cancellationToken = default)
    {
        var states = new List<CachedEditState>();
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var image = await _imageRepo.GetByPathAsync(path);
            if (image is not null)
                states.Add(new(image, await _tagRepo.GetTagsAsync(image.Id)));
        }
        return states;
    }

    private async Task RestoreCacheAsync(IReadOnlyList<CachedEditState> states)
    {
        foreach (var state in states)
        {
            var file = new FileInfo(state.Image.FilePath);
            state.Image.DateModified = file.LastWriteTimeUtc;
            state.Image.FileSize = file.Length;
            await _imageRepo.UpsertImageAsync(state.Image);
            await _imageRepo.UpdateFlagAsync(state.Image.Id, state.Image.IsFlagged);
            await _tagRepo.ReplaceTagsFromPortableMetadataAsync(state.Image.Id, state.Tags);
            await _faceRepo.ImportFaceMetadataAsync(state.Image.Id, new FaceMetadataStore().Read(state.Image.FilePath));
        }
    }

    private async Task RefreshHistorySurfacesAsync(IReadOnlyCollection<string> paths)
    {
        await ImageGrid.RefreshWatchedItemsAsync(paths);
        ImageViewer.UpdateLibraryImages(ImageGrid.GetViewerImages());
        ImageEditor.UpdateLibraryImages(ImageGrid.GetViewerImages());
        await ImageViewer.ReloadCurrentImageAsync();
        await RefreshTagsTreeAsync();
        await RefreshFlagNavAsync();
        await RefreshAfterDateChangeAsync();
        if (ImageViewer.CurrentEntry is { } current)
        {
            var fresh = await _imageRepo.GetByPathAsync(current.FilePath);
            if (fresh is not null) MetadataPanel.ShowMetadata(fresh);
        }
        else ImageGrid.RefreshMetadataFromSelection();
    }
}
