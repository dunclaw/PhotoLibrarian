// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.Data.Sqlite;
using PhotoLibrarian.Core.Data;
using PhotoLibrarian.Core.Models;
using System.Security.Cryptography;

namespace PhotoLibrarian.Core.Services;

public sealed class LibraryIndexMaintenanceService
{
    private readonly CacheDatabase _database;
    private readonly ImageRepository _images;
    private readonly LibraryIndexingService _indexer;
    private readonly ILibraryMaintenanceFileSystem _fileSystem;
    private int _isRunning;

    public LibraryIndexMaintenanceService(
        CacheDatabase database,
        ImageRepository images,
        LibraryIndexingService indexer,
        ILibraryMaintenanceFileSystem? fileSystem = null)
    {
        _database = database;
        _images = images;
        _indexer = indexer;
        _fileSystem = fileSystem ?? new PhysicalLibraryMaintenanceFileSystem();
    }

    public async Task<LibraryIndexCheckResult> CheckAsync(
        IProgress<LibraryIndexMaintenanceProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _isRunning, 1) != 0)
        {
            return new(LibraryIndexCheckStatus.Busy, []);
        }

        var issues = new List<LibraryIndexMaintenanceIssue>();
        try
        {
            var (watchedFolders, indexedPaths) = await ReadIndexPathsAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (watchedFolders.Count == 0)
            {
                return new(LibraryIndexCheckStatus.NoWatchedFolders, []);
            }

            var scan = ScanWatchedFolders(watchedFolders, issues, progress, cancellationToken);
            var missing = 0;
            foreach (var path in indexedPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsConfirmedMissing(path, watchedFolders, scan))
                {
                    missing++;
                }
            }

            var unindexed = 0;
            foreach (var path in scan.FilesFound)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!indexedPaths.Contains(path))
                {
                    unindexed++;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new(
                issues.Count == 0 ? LibraryIndexCheckStatus.Completed : LibraryIndexCheckStatus.Incomplete,
                issues,
                missing,
                unindexed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(LibraryIndexCheckStatus.Cancelled, issues);
        }
        finally
        {
            Volatile.Write(ref _isRunning, 0);
        }
    }

    /// <summary>
    /// Fast background reconciliation that removes index rows confirmed deleted from online,
    /// accessible watched folders while leaving offline/unreadable roots, reparse points, and
    /// photos with pending unexported writes (<c>face_metadata_export_required</c>) untouched.
    /// Returns 0 immediately if another maintenance check or repair is currently running.
    /// </summary>
    public async Task<int> PruneConfirmedMissingAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _isRunning, 1) != 0)
            return 0;

        try
        {
            var watchedFolders = await GetWatchedFoldersAsync(cancellationToken);
            if (watchedFolders.Count == 0)
                return 0;

            var indexedRows = new List<(long Id, string FilePath)>();
            using (var connection = _database.CreateSnapshotConnection())
            {
                await connection.OpenAsync(cancellationToken);
                using var select = connection.CreateCommand();
                select.CommandText = "SELECT id, file_path FROM images WHERE face_metadata_export_required = 0";
                using var reader = await select.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var filePath = reader.GetString(1);
                    if (IsInWatchedFolders(filePath, watchedFolders))
                        indexedRows.Add((reader.GetInt64(0), filePath));
                }
            }

            if (indexedRows.Count == 0)
                return 0;

            var issues = new List<LibraryIndexMaintenanceIssue>();
            var scan = ScanWatchedFolders(watchedFolders, issues, progress: null, cancellationToken);

            var candidates = new List<(long Id, string FilePath)>();
            foreach (var row in indexedRows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsConfirmedMissing(row.FilePath, watchedFolders, scan))
                    candidates.Add(row);
            }

            if (candidates.Count == 0)
                return 0;

            // Second scan confirms candidates did not return and storage stayed accessible.
            var rescanIssues = new List<LibraryIndexMaintenanceIssue>();
            var rescan = ScanWatchedFolders(watchedFolders, rescanIssues, progress: null, cancellationToken);
            var removable = candidates
                .Where(row => IsConfirmedMissing(row.FilePath, watchedFolders, rescan))
                .ToList();
            if (removable.Count == 0)
                return 0;

            using var writeConnection = _database.CreateConnection();
            using var transaction = writeConnection.BeginTransaction();
            using var delete = writeConnection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = """
                DELETE FROM images
                WHERE id = $id
                  AND file_path = $path
                  AND face_metadata_export_required = 0
                  AND EXISTS (
                      SELECT 1 FROM watched_folders w
                      WHERE is_watched_file(images.file_path, w.path, w.include_sub)
                  )
                """;
            var idParam = delete.CreateParameter();
            idParam.ParameterName = "$id";
            var pathParam = delete.CreateParameter();
            pathParam.ParameterName = "$path";
            delete.Parameters.Add(idParam);
            delete.Parameters.Add(pathParam);

            var removed = 0;
            foreach (var (id, filePath) in removable)
            {
                cancellationToken.ThrowIfCancellationRequested();
                idParam.Value = id;
                pathParam.Value = filePath;
                removed += await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(cancellationToken);
            return removed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        finally
        {
            Volatile.Write(ref _isRunning, 0);
        }
    }

    /// <summary>
    /// Verifies that <paramref name="targetPath"/> lies inside an online, accessible watched root
    /// whose path components contain no reparse points. When <paramref name="isDirectory"/> is true,
    /// the watched root itself is never treated as a removable subdirectory.
    /// </summary>
    internal static bool IsWatchedRootAccessibleForPath(
        string targetPath,
        IReadOnlyList<(string Path, bool IncludeSubfolders)> watchedFolders,
        bool isDirectory = false)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || watchedFolders.Count == 0)
            return false;

        var normalizedTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
        foreach (var (rootPath, includeSubfolders) in watchedFolders)
        {
            var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
            if (isDirectory)
            {
                if (string.Equals(normalizedTarget, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!includeSubfolders || !IsDirectoryWithin(normalizedTarget, normalizedRoot))
                    continue;
            }
            else
            {
                if (!WatchedFolderScope.ContainsFile(normalizedTarget, normalizedRoot, includeSubfolders))
                    continue;
            }

            if (IsRootDirectoryAccessible(normalizedRoot))
                return true;
        }

        return false;
    }

    private static bool IsRootDirectoryAccessible(string watchedRoot)
    {
        try
        {
            if (!Directory.Exists(watchedRoot))
                return false;
            foreach (var component in GetWatchedRootComponents(watchedRoot))
            {
                var attrs = File.GetAttributes(component);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public async Task<LibraryIndexMaintenanceResult> ReconcileAsync(
        IProgress<LibraryIndexMaintenanceProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _isRunning, 1) != 0)
        {
            throw new InvalidOperationException(
                "Library index maintenance is already running.");
        }

        var issues = new List<LibraryIndexMaintenanceIssue>();
        var repairedMoves = 0;
        var updatedFiles = 0;
        var confirmedMissing = 0;
        var removedFiles = 0;
        var totalFiles = 0;

        try
        {
            var watchedFolders = await GetWatchedFoldersAsync(cancellationToken);
            if (watchedFolders.Count == 0)
            {
                issues.Add(new LibraryIndexMaintenanceIssue(
                    LibraryIndexMaintenanceIssueKind.NoWatchedFolders,
                    "",
                    "Add a watched folder before repairing the library index."));
                return CreateResult();
            }

            var imageEntries = await _images.GetAllAsync(
                cancellationToken: cancellationToken);
            var entriesByPath = imageEntries
                .GroupBy(entry => entry.FilePath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.First(),
                    StringComparer.OrdinalIgnoreCase);

            var scan = ScanWatchedFolders(watchedFolders, issues, progress, cancellationToken);

            var missingEntries = imageEntries
                .Where(entry => IsInWatchedFolders(entry.FilePath, watchedFolders) &&
                    IsConfirmedMissing(entry.FilePath, watchedFolders, scan))
                .ToList();
            confirmedMissing = missingEntries.Count;

            var repairCandidates = missingEntries
                .Where(entry => entry.SearchMetadataIndexed &&
                    !entry.FaceMetadataExportRequired &&
                    entry.FaceMetadataImported)
                .ToList();
            var moveEvidenceComplete = issues.Count == 0;
            if (repairCandidates.Count > 0 && moveEvidenceComplete)
            {
                var (repairedPaths, verificationComplete) = await RepairUniqueMovesAsync(
                    repairCandidates,
                    scan.FilesFound,
                    entriesByPath,
                    issues,
                    progress,
                    cancellationToken);
                repairedMoves = repairedPaths.Count;
                moveEvidenceComplete = verificationComplete;
            }
            if (!moveEvidenceComplete && missingEntries.Count > 0)
            {
                issues.Add(new LibraryIndexMaintenanceIssue(
                    LibraryIndexMaintenanceIssueKind.IncompleteMoveVerification,
                    "",
                    "Move matching and missing-entry cleanup were skipped because some locations or files could not be verified. Resolve the reported issues and retry."));
            }

            var candidateFiles = scan.FilesFound
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            totalFiles = candidateFiles.Length;
            for (var index = 0; index < candidateFiles.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = candidateFiles[index];
                progress?.Report(new LibraryIndexMaintenanceProgress(
                    LibraryIndexMaintenanceStage.IndexingFiles,
                    index,
                    totalFiles,
                    path));
                try
                {
                    if (await _images.GetByPathAsync(path) is
                        { FaceMetadataExportRequired: true })
                    {
                        issues.Add(new LibraryIndexMaintenanceIssue(
                            LibraryIndexMaintenanceIssueKind.PendingMetadataExport,
                            path,
                            "People metadata export is pending. Repair skipped this file to avoid writing photo-side metadata."));
                        continue;
                    }

                    if (await _indexer.IndexFileAsync(path, cancellationToken))
                    {
                        updatedFiles++;
                    }
                }
                catch (OperationCanceledException) when (
                    cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    issues.Add(new LibraryIndexMaintenanceIssue(
                        exception is UnauthorizedAccessException
                            ? LibraryIndexMaintenanceIssueKind.AccessDenied
                            : LibraryIndexMaintenanceIssueKind.FileIndexFailed,
                        path,
                        exception.Message));
                }
                progress?.Report(new LibraryIndexMaintenanceProgress(
                    LibraryIndexMaintenanceStage.IndexingFiles,
                    index + 1,
                    totalFiles,
                    path));
            }

            if (moveEvidenceComplete && missingEntries.Count > repairedMoves)
            {
                await RemoveConfirmedMissingAsync(missingEntries, watchedFolders);
            }

            progress?.Report(new LibraryIndexMaintenanceProgress(
                LibraryIndexMaintenanceStage.Complete,
                totalFiles,
                totalFiles,
                ""));
            return CreateResult();
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested)
        {
            return CreateResult(cancelled: true);
        }
        finally
        {
            Volatile.Write(ref _isRunning, 0);
        }

        LibraryIndexMaintenanceResult CreateResult(bool cancelled = false) =>
            new(
                updatedFiles,
                repairedMoves,
                confirmedMissing,
                issues,
                cancelled,
                totalFiles,
                removedFiles);

        async Task RemoveConfirmedMissingAsync(
            IReadOnlyList<ImageEntry> missing,
            IReadOnlyList<WatchedFolder> folders)
        {
            // Repeat enumeration after indexing: storage may have disappeared or files returned.
            var rescan = new FolderScan();
            foreach (var folder in folders)
            {
                ScanFolder(folder, rescan, issues, progress, cancellationToken);
            }
            var removable = missing.Where(entry => IsConfirmedMissing(
                entry.FilePath, folders, rescan)).ToList();
            if (removable.Count == 0) return;

            progress?.Report(new LibraryIndexMaintenanceProgress(
                LibraryIndexMaintenanceStage.RemovingMissingFiles, 0, removable.Count, ""));
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var connection = _database.CreateConnection();
                using var transaction = connection.BeginTransaction();
                using var command = connection.CreateCommand();
                command.Transaction = transaction;

                var removed = 0;
                for (var index = 0; index < removable.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = removable[index];
                    // Portable metadata lives in the photo/sidecar; only retain missing rows that
                    // still have a pending unexported write. Check current state under the cleanup
                    // transaction rather than the scan snapshot.
                    command.CommandText = """
                        SELECT face_metadata_export_required != 0
                        FROM images WHERE id = $id AND file_path = $path
                        AND EXISTS (
                            SELECT 1 FROM watched_folders w
                            WHERE is_watched_file(images.file_path, w.path, w.include_sub)
                        )
                        """;
                    command.Parameters.Clear();
                    command.Parameters.AddWithValue("$id", entry.Id);
                    command.Parameters.AddWithValue("$path", entry.FilePath);
                    var hasPendingExport = await command.ExecuteScalarAsync(cancellationToken);
                    if (hasPendingExport is long and not 0)
                    {
                        issues.Add(new LibraryIndexMaintenanceIssue(
                            LibraryIndexMaintenanceIssueKind.MissingMetadataRetained,
                            entry.FilePath,
                            "The photo is confirmed missing, but its cached metadata was retained because a pending people-metadata export has not been written yet. Restore the photo and associated sidecars, then retry repair."));
                    }
                    else if (hasPendingExport is long)
                    {
                        // ID and path must still identify the scanned row, not a repaired move.
                        command.CommandText = """
                            DELETE FROM images WHERE id = $id AND file_path = $path
                            AND face_metadata_export_required = 0
                            AND EXISTS (
                                SELECT 1 FROM watched_folders w
                                WHERE is_watched_file(images.file_path, w.path, w.include_sub)
                            )
                            """;
                        command.Parameters.Clear();
                        command.Parameters.AddWithValue("$id", entry.Id);
                        command.Parameters.AddWithValue("$path", entry.FilePath);
                        removed += await command.ExecuteNonQueryAsync(cancellationToken);
                    }
                    progress?.Report(new LibraryIndexMaintenanceProgress(
                        LibraryIndexMaintenanceStage.RemovingMissingFiles,
                        index + 1, removable.Count, entry.FilePath));
                }
                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
                removedFiles = removed;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                issues.Add(new LibraryIndexMaintenanceIssue(
                    LibraryIndexMaintenanceIssueKind.CleanupFailed,
                    "",
                    $"Missing-entry cleanup was rolled back or not started: {exception.Message}"));
            }
        }
    }

    private async Task<List<WatchedFolder>> GetWatchedFoldersAsync(
        CancellationToken cancellationToken)
    {
        using var connection = _database.CreateConnection();
        return await ReadWatchedFoldersAsync(connection, cancellationToken);
    }

    private async Task<(List<WatchedFolder> Folders, HashSet<string> Paths)> ReadIndexPathsAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var connection = _database.CreateSnapshotConnection();
        await connection.OpenAsync(cancellationToken);
        // Read one index snapshot, but release it before touching watched storage.
        using var transaction = connection.BeginTransaction(deferred: true);
        var folders = await ReadWatchedFoldersAsync(connection, cancellationToken, transaction);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (folders.Count != 0)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT file_path FROM images";
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                paths.Add(reader.GetString(0));
            }
        }
        return (folders, paths);
    }

    private static async Task<List<WatchedFolder>> ReadWatchedFoldersAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT path, include_sub FROM watched_folders ORDER BY path";
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var folders = new List<WatchedFolder>();
        while (await reader.ReadAsync(cancellationToken))
        {
            folders.Add(new WatchedFolder(
                reader.GetString(0),
                reader.GetInt64(1) == 1));
        }
        return folders;
    }

    private FolderScan ScanWatchedFolders(
        IReadOnlyList<WatchedFolder> folders,
        List<LibraryIndexMaintenanceIssue> issues,
        IProgress<LibraryIndexMaintenanceProgress>? progress,
        CancellationToken cancellationToken)
    {
        var scan = new FolderScan();
        for (var index = 0; index < folders.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = folders[index];
            progress?.Report(new LibraryIndexMaintenanceProgress(
                LibraryIndexMaintenanceStage.ScanningFolders, index, folders.Count, folder.Path));
            ScanFolder(folder, scan, issues, progress, cancellationToken);
        }
        return scan;
    }

    private void ScanFolder(
        WatchedFolder folder,
        FolderScan scan,
        List<LibraryIndexMaintenanceIssue> issues,
        IProgress<LibraryIndexMaintenanceProgress>? progress,
        CancellationToken cancellationToken)
    {
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(folder.Path);

        while (pendingDirectories.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entries = new List<string>();
            var isWatchedRoot = IsRootFolder(directory, folder.Path);
            var pathBeingRead = directory;
            try
            {
                // Check ancestors from the outside in before probing the watched
                // root itself. Queued directories still need their own recheck.
                IEnumerable<string> pathsToCheck = isWatchedRoot
                    ? GetWatchedRootComponents(directory)
                    : [directory];
                var blocked = false;
                foreach (var path in pathsToCheck)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pathBeingRead = path;
                    if ((_fileSystem.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                        continue;

                    scan.PathsWithErrors.Add(directory);
                    scan.PathsWithErrors.Add(path);
                    issues.Add(new LibraryIndexMaintenanceIssue(
                        LibraryIndexMaintenanceIssueKind.ReparsePointSkipped,
                        path,
                        "Skipped a symbolic link or reparse point to avoid following an unverified location."));
                    blocked = true;
                    break;
                }
                if (blocked)
                    continue;

                foreach (var entry in _fileSystem
                             .EnumerateFileSystemEntries(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    entries.Add(entry);
                }
                scan.DirectoriesScanned.Add(directory);
                progress?.Report(new LibraryIndexMaintenanceProgress(
                    LibraryIndexMaintenanceStage.ScanningFolders,
                    scan.DirectoriesScanned.Count,
                    0,
                    directory));
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is UnauthorizedAccessException or IOException)
            {
                scan.PathsWithErrors.Add(directory);
                scan.PathsWithErrors.Add(pathBeingRead);
                issues.Add(new LibraryIndexMaintenanceIssue(
                    exception is UnauthorizedAccessException
                        ? LibraryIndexMaintenanceIssueKind.AccessDenied
                        : isWatchedRoot
                            ? LibraryIndexMaintenanceIssueKind.FolderUnavailable
                            : LibraryIndexMaintenanceIssueKind.FolderScanFailed,
                    pathBeingRead,
                    exception.Message));
                continue;
            }

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var attributes = _fileSystem.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            scan.PathsWithErrors.Add(entry);
                        }
                        else
                        {
                            scan.FilesSeen.Add(entry);
                        }
                        issues.Add(new LibraryIndexMaintenanceIssue(
                            LibraryIndexMaintenanceIssueKind.ReparsePointSkipped,
                            entry,
                            "Skipped a symbolic link or reparse point to avoid following an unverified location."));
                        continue;
                    }
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (folder.IncludeSubfolders)
                        {
                            pendingDirectories.Push(entry);
                        }
                    }
                    else if (FolderScannerService.IsSupportedFile(entry))
                    {
                        scan.FilesSeen.Add(entry);
                        scan.FilesFound.Add(entry);
                    }
                    else if ((attributes & FileAttributes.Directory) == 0)
                    {
                        scan.FilesSeen.Add(entry);
                    }
                }
                catch (Exception exception) when (
                    exception is UnauthorizedAccessException or IOException)
                {
                    scan.PathsWithErrors.Add(entry);
                    issues.Add(new LibraryIndexMaintenanceIssue(
                        exception is UnauthorizedAccessException
                            ? LibraryIndexMaintenanceIssueKind.AccessDenied
                            : LibraryIndexMaintenanceIssueKind.FileReadFailed,
                        entry,
                        exception.Message));
                }
            }
        }
    }

    private static Stack<string> GetWatchedRootComponents(string watchedRoot)
    {
        var components = new Stack<string>();
        components.Push(watchedRoot);
        // A volume or UNC share root is the path anchor, not an ancestor
        // directory entry. Still check it if it is itself the watched root.
        var path = Path.GetFullPath(watchedRoot);
        var anchorLength = Path.GetPathRoot(path)!.Length;
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));
        while (parent is not null && parent.Length > anchorLength)
        {
            components.Push(parent);
            parent = Path.GetDirectoryName(parent);
        }
        return components;
    }

    private async Task<(HashSet<string> Repaired, bool Complete)> RepairUniqueMovesAsync(
        IReadOnlyList<ImageEntry> missingEntries,
        IReadOnlySet<string> filesFound,
        IReadOnlyDictionary<string, ImageEntry> entriesByPath,
        List<LibraryIndexMaintenanceIssue> issues,
        IProgress<LibraryIndexMaintenanceProgress>? progress,
        CancellationToken cancellationToken)
    {
        var cachedHashes = await _images.GetDuplicateHashesAsync(
            cancellationToken);
        var cachedHashCounts = new Dictionary<string, int>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var cached in cachedHashes.Values)
        {
            if (cached.Sha256 is not { } sha256)
            {
                continue;
            }

            cachedHashCounts.TryGetValue(sha256, out var count);
            cachedHashCounts[sha256] = count + 1;
        }
        var candidatesByHash = new Dictionary<string, List<string>>(
            StringComparer.OrdinalIgnoreCase);
        var expectedHashes = new Dictionary<string, List<ImageEntry>>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var image in missingEntries)
        {
            if (!cachedHashes.TryGetValue(image.FilePath, out var cached) ||
                cached.Sha256 is null ||
                cached.FileSize != image.FileSize ||
                cached.ModifiedTicks != image.DateModified.Ticks)
            {
                continue;
            }

            if (!expectedHashes.TryGetValue(cached.Sha256, out var images))
            {
                images = [];
                expectedHashes.Add(cached.Sha256, images);
            }
            images.Add(image);
        }

        if (expectedHashes.Count == 0)
        {
            return (new HashSet<string>(StringComparer.OrdinalIgnoreCase), true);
        }

        var targetSizes = expectedHashes.Values
            .SelectMany(images => images)
            .Select(image => image.FileSize)
            .ToHashSet();
        var candidatePaths = new List<string>();
        var verificationComplete = true;
        foreach (var path in filesFound)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var fileInfo = new FileInfo(path);
                fileInfo.Refresh();
                if (targetSizes.Contains(fileInfo.Length))
                {
                    candidatePaths.Add(path);
                }
            }
            catch (Exception exception) when (
                exception is UnauthorizedAccessException or IOException)
            {
                verificationComplete = false;
                issues.Add(new LibraryIndexMaintenanceIssue(
                    exception is UnauthorizedAccessException
                        ? LibraryIndexMaintenanceIssueKind.AccessDenied
                        : LibraryIndexMaintenanceIssueKind.FileReadFailed,
                    path,
                    exception.Message));
            }
        }

        for (var index = 0; index < candidatePaths.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = candidatePaths[index];
            progress?.Report(new LibraryIndexMaintenanceProgress(
                LibraryIndexMaintenanceStage.VerifyingMoves,
                index,
                candidatePaths.Count,
                path));
            try
            {
                await using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    128 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var hash = Convert.ToHexString(
                    await SHA256.HashDataAsync(stream, cancellationToken));
                if (expectedHashes.ContainsKey(hash))
                {
                    if (!candidatesByHash.TryGetValue(hash, out var paths))
                    {
                        paths = [];
                        candidatesByHash.Add(hash, paths);
                    }
                    paths.Add(path);
                }
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                verificationComplete = false;
                issues.Add(new LibraryIndexMaintenanceIssue(
                    exception is UnauthorizedAccessException
                        ? LibraryIndexMaintenanceIssueKind.AccessDenied
                        : LibraryIndexMaintenanceIssueKind.FileReadFailed,
                    path,
                    exception.Message));
            }
        }

        var repaired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!verificationComplete)
        {
            return (repaired, false);
        }

        foreach (var match in expectedHashes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (match.Value.Count != 1 ||
                !cachedHashCounts.TryGetValue(match.Key, out var cachedCount) ||
                cachedCount != 1 ||
                !candidatesByHash.TryGetValue(match.Key, out var paths) ||
                paths.Count != 1 ||
                entriesByPath.ContainsKey(paths[0]))
            {
                continue;
            }

            var oldEntry = match.Value[0];
            var newPath = paths[0];
            var fileInfo = new FileInfo(newPath);
            try
            {
                fileInfo.Refresh();
                if (!fileInfo.Exists)
                {
                    continue;
                }

                var sidecarPath = FaceMetadataStore.GetSidecarPathForImage(newPath);
                FileInfo? sidecar;
                try
                {
                    _fileSystem.GetAttributes(sidecarPath);
                    sidecar = new FileInfo(sidecarPath);
                    sidecar.Refresh();
                }
                catch (FileNotFoundException)
                {
                    sidecar = null;
                }
                catch (DirectoryNotFoundException)
                {
                    sidecar = null;
                }

                if (!HasSameSidecarState(oldEntry, sidecar))
                {
                    continue;
                }

                if (await _images.TryRelocateAsync(
                        oldEntry.Id,
                        newPath,
                        fileInfo.Length,
                        fileInfo.LastWriteTimeUtc,
                        sidecar?.FullName,
                        sidecar?.Length,
                        sidecar?.LastWriteTimeUtc,
                        cancellationToken))
                {
                    repaired.Add(newPath);
                }
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                issues.Add(new LibraryIndexMaintenanceIssue(
                    exception is UnauthorizedAccessException
                        ? LibraryIndexMaintenanceIssueKind.AccessDenied
                        : LibraryIndexMaintenanceIssueKind.FileReadFailed,
                    newPath,
                    exception.Message));
            }
        }

        return (repaired, true);
    }

    private static bool HasSameSidecarState(
        ImageEntry oldEntry,
        FileInfo? newSidecar)
    {
        if (oldEntry.FaceSidecarPath is null)
        {
            return newSidecar is null;
        }

        return newSidecar is not null &&
            oldEntry.FaceSidecarSize == newSidecar.Length &&
            oldEntry.FaceSidecarModified == newSidecar.LastWriteTimeUtc;
    }

    private static bool IsInWatchedFolders(
        string filePath,
        IReadOnlyList<WatchedFolder> watchedFolders) =>
        watchedFolders.Any(folder =>
            IsWithinFolder(filePath, folder.Path, folder.IncludeSubfolders));

    private static bool IsConfirmedMissing(
        string filePath,
        IReadOnlyList<WatchedFolder> watchedFolders,
        FolderScan scan)
    {
        if (scan.FilesFound.Contains(filePath) ||
            scan.FilesSeen.Contains(filePath) ||
            scan.PathsWithErrors.Contains(filePath))
        {
            return false;
        }

        var parentDirectory = Path.GetDirectoryName(filePath);
        if (parentDirectory is null)
        {
            return false;
        }

        foreach (var folder in watchedFolders)
        {
            if (!IsWithinFolder(filePath, folder.Path, folder.IncludeSubfolders))
            {
                continue;
            }

            var directory = parentDirectory;
            while (directory is not null &&
                IsDirectoryWithin(directory, folder.Path))
            {
                if (scan.PathsWithErrors.Any(errorPath =>
                    IsDirectoryWithin(directory, errorPath)))
                {
                    return false;
                }

                if (scan.DirectoriesScanned.Contains(directory))
                {
                    return true;
                }

                var next = Path.GetDirectoryName(directory);
                if (string.Equals(
                        next,
                        directory,
                        StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                directory = next;
            }
        }

        return false;
    }

    private static bool IsDirectoryWithin(string directory, string parent)
    {
        var root = Path.TrimEndingDirectorySeparator(parent);
        var relativePath = Path.GetRelativePath(root, directory);
        return relativePath == "." ||
            !Path.IsPathRooted(relativePath) &&
            relativePath != ".." &&
            !relativePath.StartsWith(
                $"..{Path.DirectorySeparatorChar}",
                StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWithinFolder(
        string filePath,
        string folderPath,
        bool includeSubfolders)
        => WatchedFolderScope.ContainsFile(filePath, folderPath, includeSubfolders);

    private static bool IsRootFolder(string directory, string root) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(directory),
            Path.TrimEndingDirectorySeparator(root),
            StringComparison.OrdinalIgnoreCase);

    private sealed record WatchedFolder(string Path, bool IncludeSubfolders);

    private sealed class FolderScan
    {
        public HashSet<string> DirectoriesScanned { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> FilesFound { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> FilesSeen { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> PathsWithErrors { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}

public interface ILibraryMaintenanceFileSystem
{
    IEnumerable<string> EnumerateFileSystemEntries(string directoryPath);
    FileAttributes GetAttributes(string path);
}

public sealed class PhysicalLibraryMaintenanceFileSystem
    : ILibraryMaintenanceFileSystem
{
    public IEnumerable<string> EnumerateFileSystemEntries(
        string directoryPath) =>
        Directory.EnumerateFileSystemEntries(directoryPath);

    public FileAttributes GetAttributes(string path) =>
        File.GetAttributes(path);
}

public sealed record LibraryIndexMaintenanceProgress(
    LibraryIndexMaintenanceStage Stage,
    int Current,
    int Total,
    string Path);

public sealed record LibraryIndexCheckResult(
    LibraryIndexCheckStatus Status,
    IReadOnlyList<LibraryIndexMaintenanceIssue> Issues,
    int? ConfirmedMissingFiles = null,
    int? UnindexedFiles = null);

public enum LibraryIndexCheckStatus
{
    Completed,
    Incomplete,
    NoWatchedFolders,
    Cancelled,
    Busy
}

public sealed record LibraryIndexMaintenanceResult(
    int UpdatedFiles,
    int RepairedMoves,
    int ConfirmedMissingFiles,
    IReadOnlyList<LibraryIndexMaintenanceIssue> Issues,
    bool Cancelled,
    int TotalFiles,
    int RemovedFiles)
{
    public bool Succeeded => !Cancelled && Issues.Count == 0;
}

public sealed record LibraryIndexMaintenanceIssue(
    LibraryIndexMaintenanceIssueKind Kind,
    string Path,
    string Message);

public enum LibraryIndexMaintenanceStage
{
    ScanningFolders,
    VerifyingMoves,
    IndexingFiles,
    RemovingMissingFiles,
    Complete
}

public enum LibraryIndexMaintenanceIssueKind
{
    NoWatchedFolders,
    FolderUnavailable,
    AccessDenied,
    FolderScanFailed,
    FileReadFailed,
    FileIndexFailed,
    PendingMetadataExport,
    ReparsePointSkipped,
    CleanupFailed,
    MissingMetadataRetained,
    IncompleteMoveVerification
}
