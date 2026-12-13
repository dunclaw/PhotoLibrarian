// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.Data.Sqlite;
using PhotoLibrarian.Core.Data;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.ML.Services;
using PhotoLibrarian.Services;
using PhotoLibrarian.ViewModels;
using System.Security.Cryptography;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class LibraryIndexMaintenanceServiceTests
{
    [Fact]
    public async Task Check_DistinguishesDriftFromUnverifiedLocationsWithoutWriting()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var token = TestContext.Current.CancellationToken;
            var online = Directory.CreateDirectory(Path.Combine(root, "online")).FullName;
            var overlap = Directory.CreateDirectory(Path.Combine(online, "overlap")).FullName;
            var denied = Directory.CreateDirectory(Path.Combine(online, "denied")).FullName;
            var skipped = Directory.CreateDirectory(Path.Combine(online, "skipped")).FullName;
            var offline = Directory.CreateDirectory(Path.Combine(root, "offline")).FullName;
            var fileSystem = new CallbackFileSystem((path, _) =>
            {
                if (path == denied)
                    throw new UnauthorizedAccessException("Synthetic access denial.");
            }, path => File.GetAttributes(path) |
                (path == skipped ? FileAttributes.ReparsePoint : 0));
            using var library = await TestLibrary.CreateAsync(root, fileSystem);
            foreach (var folder in new[] { online, overlap, offline })
                await library.AddWatchedFolderAsync(folder);

            var plain = Path.Combine(online, "plain.png");
            var protectedPath = Path.Combine(online, "protected.png");
            var pending = Path.Combine(online, "pending.png");
            var newPath = Path.Combine(overlap, "new.png");
            var offlinePath = Path.Combine(offline, "offline.png");
            var deniedPath = Path.Combine(denied, "denied.png");
            var skippedPath = Path.Combine(skipped, "skipped.png");
            foreach (var path in new[] { plain, protectedPath, pending, offlinePath, deniedPath, skippedPath })
            {
                await WicTestImage.CreateAsync(path, 16, 12);
                await library.IndexAsync(path);
            }

            var protectedImage = (await library.Images.GetByPathAsync(protectedPath))!;
            var pendingImage = (await library.Images.GetByPathAsync(pending))!;
            await SeedDatabaseOnlyStateAsync(library, protectedImage.Id);
            await SeedExactHashAsync(library, protectedImage, protectedPath);
            using var connection = library.Database.CreateConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE images SET face_metadata_export_required = 1 WHERE id = $id";
            command.Parameters.AddWithValue("$id", pendingImage.Id);
            await command.ExecuteNonQueryAsync(token);
            var sidecar = Path.ChangeExtension(pending, ".xmp");
            await File.WriteAllTextAsync(sidecar, "<synthetic-sidecar/>", token);
            File.Move(protectedPath, newPath);
            File.Delete(plain);
            File.Delete(deniedPath);
            File.Delete(skippedPath);
            Directory.Move(offline, Path.Combine(root, "disconnected"));

            command.CommandText = "PRAGMA data_version";
            var databaseVersion = await command.ExecuteScalarAsync(token);
            var photoBytes = await File.ReadAllBytesAsync(pending, token);
            var sidecarBytes = await File.ReadAllBytesAsync(sidecar, token);
            var sidecarModified = File.GetLastWriteTimeUtc(sidecar);
            var watchedFiles = Directory.GetFiles(online, "*", SearchOption.AllDirectories).Order().ToArray();

            for (var retry = 0; retry < 2; retry++)
            {
                var result = await library.Maintenance.CheckAsync(cancellationToken: token);

                Assert.Equal(LibraryIndexCheckStatus.Incomplete, result.Status);
                Assert.Equal(2, result.ConfirmedMissingFiles);
                Assert.Equal(1, result.UnindexedFiles);
                Assert.Equal(3, result.Issues.Count);
                Assert.Contains(result.Issues, issue =>
                    issue.Kind == LibraryIndexMaintenanceIssueKind.FolderUnavailable && issue.Path == offline);
                Assert.Contains(result.Issues, issue =>
                    issue.Kind == LibraryIndexMaintenanceIssueKind.AccessDenied && issue.Path == denied);
                Assert.Contains(result.Issues, issue =>
                    issue.Kind == LibraryIndexMaintenanceIssueKind.ReparsePointSkipped && issue.Path == skipped);

                Assert.Equal(databaseVersion, await command.ExecuteScalarAsync(token));
                Assert.Equal(6, await library.Images.GetCountAsync());
                Assert.Null(await library.Images.GetByPathAsync(newPath));
                Assert.Equal(protectedImage.Id, (await library.Images.GetByPathAsync(protectedPath))!.Id);
                Assert.Equal(3, await CountDatabaseOnlyStateAsync(library.Database, protectedImage.Id));
                Assert.True((await library.Images.GetByPathAsync(pending))!.FaceMetadataExportRequired);
                Assert.Equal(photoBytes, await File.ReadAllBytesAsync(pending, token));
                Assert.Equal(sidecarBytes, await File.ReadAllBytesAsync(sidecar, token));
                Assert.Equal(sidecarModified, File.GetLastWriteTimeUtc(sidecar));
                Assert.Equal(watchedFiles, Directory.GetFiles(online, "*", SearchOption.AllDirectories).Order());
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_InterruptedEnumerationDoesNotReportUnverifiedCounts(bool cancel)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var token = TestContext.Current.CancellationToken;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var watched = Directory.CreateDirectory(Path.Combine(root, "watched")).FullName;
            var fileSystem = new InterruptedFileSystem(watched, cancel ? cancellation : null);
            using var library = await TestLibrary.CreateAsync(root, fileSystem);
            await library.AddWatchedFolderAsync(watched);
            var missing = Path.Combine(watched, "missing.png");
            var discovered = Path.Combine(watched, "discovered.png");
            await WicTestImage.CreateAsync(missing, 16, 12);
            await library.IndexAsync(missing);
            File.Move(missing, discovered);

            var result = await library.Maintenance.CheckAsync(cancellationToken: cancellation.Token);

            if (cancel)
            {
                Assert.Equal(LibraryIndexCheckStatus.Cancelled, result.Status);
                Assert.Null(result.ConfirmedMissingFiles);
                Assert.Null(result.UnindexedFiles);
            }
            else
            {
                Assert.Equal(LibraryIndexCheckStatus.Incomplete, result.Status);
                Assert.Equal(0, result.ConfirmedMissingFiles);
                Assert.Equal(0, result.UnindexedFiles);
                var issue = Assert.Single(result.Issues);
                Assert.Equal(LibraryIndexMaintenanceIssueKind.FolderUnavailable, issue.Kind);
                Assert.Equal(watched, issue.Path);
            }

            fileSystem.Interrupt = false;
            var retried = await library.Maintenance.CheckAsync(cancellationToken: token);
            Assert.Equal(LibraryIndexCheckStatus.Completed, retried.Status);
            Assert.Equal(1, retried.ConfirmedMissingFiles);
            Assert.Equal(1, retried.UnindexedFiles);
            Assert.NotNull(await library.Images.GetByPathAsync(missing));
            Assert.Null(await library.Images.GetByPathAsync(discovered));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Check_AndRepairShareTheMaintenanceGate()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var token = TestContext.Current.CancellationToken;
            using var library = await TestLibrary.CreateAsync(root);
            var noFolders = await library.Maintenance.CheckAsync(cancellationToken: token);
            Assert.Equal(LibraryIndexCheckStatus.NoWatchedFolders, noFolders.Status);
            Assert.Null(noFolders.ConfirmedMissingFiles);
            Assert.Null(noFolders.UnindexedFiles);
            await library.AddWatchedFolderAsync(root);

            Task<LibraryIndexMaintenanceResult>? repairDuringCheck = null;
            var check = await library.Maintenance.CheckAsync(
                new InlineProgress<LibraryIndexMaintenanceProgress>(_ =>
                {
                    repairDuringCheck ??= library.Maintenance.ReconcileAsync(cancellationToken: token);
                }), token);
            Assert.Equal(LibraryIndexCheckStatus.Completed, check.Status);
            Assert.NotNull(repairDuringCheck);
            await Assert.ThrowsAsync<InvalidOperationException>(() => repairDuringCheck);

            Task<LibraryIndexCheckResult>? checkDuringRepair = null;
            var repair = await library.Maintenance.ReconcileAsync(
                new InlineProgress<LibraryIndexMaintenanceProgress>(_ =>
                {
                    checkDuringRepair ??= library.Maintenance.CheckAsync(cancellationToken: token);
                }), token);
            Assert.True(repair.Succeeded);
            Assert.NotNull(checkDuringRepair);
            Assert.Equal(LibraryIndexCheckStatus.Busy, (await checkDuringRepair).Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Check_SettingsShutdownCancelsAndWaitsForTheActiveScan()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            using var release = new ManualResetEventSlim();
            var scanning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var token = TestContext.Current.CancellationToken;
            var watched = Directory.CreateDirectory(Path.Combine(root, "watched")).FullName;
            var fileSystem = new CallbackFileSystem((_, _) =>
            {
                scanning.TrySetResult();
                release.Wait(token);
            });
            using var library = await TestLibrary.CreateAsync(root, fileSystem);
            await library.AddWatchedFolderAsync(watched);
            using var sessions = new OnnxSessionManager(Path.Combine(root, "models"));
            var models = new AutoTagModelManager(sessions);
            var settings = new SettingsViewModel(
                library.Database, new AutoTaggingSettingsStore(Path.Combine(root, "settings.json")),
                models, new AutoTagBenchmarkProcessor(models, new AutoTaggingService(sessions, models)),
                library.Maintenance);
            var check = settings.CheckLibraryIndexCommand.ExecuteAsync(null);
            Task? stopping = null;
            try
            {
                await scanning.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
                Assert.True(settings.IsIndexMaintenanceRunning);
                Assert.True(settings.IsIndexMaintenanceProgressIndeterminate);
                Assert.False(settings.CanStartIndexMaintenance);
                var pickerOpened = false;
                Func<Task<string?>> pickPath = () =>
                {
                    pickerOpened = true;
                    return Task.FromResult<string?>(null);
                };
                await settings.SaveIndexBackupCommand.ExecuteAsync(pickPath);
                await settings.CheckIndexBackupCommand.ExecuteAsync(pickPath);
                Assert.False(pickerOpened);
                await settings.RepairLibraryIndexCommand.ExecuteAsync(null);
                Assert.True(settings.IsIndexMaintenanceRunning);

                stopping = settings.StopIndexMaintenanceAsync();
                Assert.True(settings.CheckLibraryIndexCommand.IsCancellationRequested);
                Assert.False(stopping.IsCompleted);
            }
            finally
            {
                release.Set();
                await (stopping ?? check).WaitAsync(token);
            }

            Assert.False(settings.IsIndexMaintenanceRunning);
            Assert.False(settings.CanStartIndexMaintenance);
            Assert.Equal(LibraryIndexMaintenanceStrings.Get("IndexCheckCancelled"), settings.IndexMaintenanceStatus);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_ConfirmedMissingRetainsDatabaseOnlyStateAndReportsPath()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            using var library = await TestLibrary.CreateAsync(root);
            await library.AddWatchedFolderAsync(root);
            var path = Path.Combine(root, "missing.png");
            await WicTestImage.CreateAsync(path, 16, 12);
            await library.IndexAsync(path);
            var image = (await library.Images.GetByPathAsync(path))!;
            await SeedDatabaseOnlyStateAsync(library, image.Id);
            await MarkPendingMetadataExportAsync(library, image.Id);
            await SeedExactHashAsync(library, image, path);
            using (var connection = library.Database.CreateConnection())
            {
                using var command = connection.CreateCommand();
                command.CommandText = """
                    UPDATE persons SET representative_face_region_id =
                        (SELECT id FROM face_regions WHERE image_id = $id);
                    INSERT INTO face_rejections (face_region_id, person_id)
                        SELECT id, person_id FROM face_regions WHERE image_id = $id;
                    INSERT INTO hidden_face_suggestions (face_region_id)
                        SELECT id FROM face_regions WHERE image_id = $id;
                    """;
                command.Parameters.AddWithValue("$id", image.Id);
                await command.ExecuteNonQueryAsync();
            }
            File.Delete(path);

            for (var retry = 0; retry < 2; retry++)
            {
                var result = await library.Maintenance.ReconcileAsync();

                Assert.False(result.Succeeded);
                Assert.Equal(1, result.ConfirmedMissingFiles);
                Assert.Equal(0, result.RemovedFiles);
                Assert.Contains(result.Issues, issue =>
                    issue.Kind == LibraryIndexMaintenanceIssueKind.MissingMetadataRetained &&
                    issue.Path == path);
                Assert.Equal(image.Id, (await library.Images.GetByPathAsync(path))!.Id);
                Assert.True((await library.Images.GetByPathAsync(path))!.IsFlagged);
                Assert.Equal(3, await CountDatabaseOnlyStateAsync(library.Database, image.Id));
                Assert.Contains(path, (await library.Images.GetDuplicateHashesAsync(
                    TestContext.Current.CancellationToken)).Keys);
                using var connection = library.Database.CreateConnection();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT
                        (SELECT COUNT(*) FROM face_rejections) +
                        (SELECT COUNT(*) FROM hidden_face_suggestions) +
                        (SELECT COUNT(*) FROM persons
                            WHERE face_count = 1 AND representative_face_region_id IS NOT NULL)
                    """;
                Assert.Equal(3L, await command.ExecuteScalarAsync());
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_ProtectsPendingMetadataExportAddedAfterScan()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            using var library = await TestLibrary.CreateAsync(root);
            await library.AddWatchedFolderAsync(root);
            var path = Path.Combine(root, "missing.png");
            await WicTestImage.CreateAsync(path, 16, 12);
            await library.IndexAsync(path);
            var image = (await library.Images.GetByPathAsync(path))!;
            File.Delete(path);
            var progress = new InlineProgress<LibraryIndexMaintenanceProgress>(update =>
            {
                if (update.Stage != LibraryIndexMaintenanceStage.RemovingMissingFiles ||
                    update.Current != 0)
                    return;
                using var connection = library.Database.CreateConnection();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE images SET face_metadata_export_required = 1 WHERE id = $id";
                command.Parameters.AddWithValue("$id", image.Id);
                command.ExecuteNonQuery();
            });

            var result = await library.Maintenance.ReconcileAsync(progress);

            Assert.False(result.Succeeded);
            Assert.Equal(0, result.RemovedFiles);
            Assert.Equal(image.Id, (await library.Images.GetByPathAsync(path))!.Id);
            Assert.Contains(result.Issues, issue =>
                issue.Kind == LibraryIndexMaintenanceIssueKind.MissingMetadataRetained &&
                issue.Path == path);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("UPDATE images SET rating = 0 WHERE id = $id")]
    [InlineData("UPDATE images SET rating = 4, is_flagged = 1, color_label = 'red', caption = 'Local caption' WHERE id = $id")]
    [InlineData("UPDATE images SET face_sidecar_path = 'missing.xmp' WHERE id = $id")]
    [InlineData("INSERT INTO tags (image_id, tag, source) VALUES ($id, 'Auto/nature', 1)")]
    [InlineData("INSERT INTO face_regions (image_id, x, y, width, height) VALUES ($id, 0.1, 0.1, 0.2, 0.2)")]
    public async Task Reconcile_AndPruneRemoveConfirmedDeletedFilesWithoutPendingExport(string seedSql)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            using var library = await TestLibrary.CreateAsync(root);
            await library.AddWatchedFolderAsync(root);
            var first = Path.Combine(root, "deleted-reconcile.png");
            var second = Path.Combine(root, "deleted-prune.png");
            await WicTestImage.CreateAsync(first, 16, 12);
            await WicTestImage.CreateAsync(second, 16, 12);
            await library.IndexAsync(first);
            await library.IndexAsync(second);
            var firstEntry = (await library.Images.GetByPathAsync(first))!;
            var secondEntry = (await library.Images.GetByPathAsync(second))!;
            using (var connection = library.Database.CreateConnection())
            {
                using var command = connection.CreateCommand();
                command.CommandText = seedSql;
                command.Parameters.AddWithValue("$id", firstEntry.Id);
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
                command.Parameters["$id"].Value = secondEntry.Id;
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            File.Delete(second);
            var pruned = await library.Maintenance.PruneConfirmedMissingAsync(TestContext.Current.CancellationToken);
            Assert.Equal(1, pruned);
            Assert.Null(await library.Images.GetByPathAsync(second));
            Assert.NotNull(await library.Images.GetByPathAsync(first));

            File.Delete(first);
            var result = await library.Maintenance.ReconcileAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Succeeded);
            Assert.Equal(1, result.RemovedFiles);
            Assert.Null(await library.Images.GetByPathAsync(first));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconcile_InterruptedEnumerationRetainsEntireLocationAndCanRetry(bool cancel)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            using var cancellation = new CancellationTokenSource();
            var fileSystem = new InterruptedFileSystem(root, cancel ? cancellation : null);
            using var library = await TestLibrary.CreateAsync(root, fileSystem);
            await library.AddWatchedFolderAsync(root);
            var plainPath = Path.Combine(root, "plain.png");
            var protectedPath = Path.Combine(root, "protected.png");
            await WicTestImage.CreateAsync(plainPath, 16, 12);
            await WicTestImage.CreateAsync(protectedPath, 18, 12);
            await library.IndexAsync(plainPath);
            await library.IndexAsync(protectedPath);
            var protectedImage = (await library.Images.GetByPathAsync(protectedPath))!;
            await SeedDatabaseOnlyStateAsync(library, protectedImage.Id);
            await MarkPendingMetadataExportAsync(library, protectedImage.Id);
            File.Delete(plainPath);
            File.Delete(protectedPath);

            var interrupted = await library.Maintenance.ReconcileAsync(
                cancellationToken: cancellation.Token);

            Assert.False(interrupted.Succeeded);
            Assert.Equal(cancel, interrupted.Cancelled);
            Assert.Equal(0, interrupted.ConfirmedMissingFiles);
            Assert.Equal(0, interrupted.RemovedFiles);
            Assert.Equal(2, await library.Images.GetCountAsync());
            Assert.Equal(3, await CountDatabaseOnlyStateAsync(library.Database, protectedImage.Id));
            if (!cancel)
                Assert.Contains(interrupted.Issues, issue =>
                    issue.Kind == LibraryIndexMaintenanceIssueKind.FolderUnavailable);

            fileSystem.Interrupt = false;
            var retried = await library.Maintenance.ReconcileAsync();

            Assert.False(retried.Succeeded);
            Assert.Equal(1, retried.RemovedFiles);
            Assert.Null(await library.Images.GetByPathAsync(plainPath));
            Assert.Equal(protectedImage.Id, (await library.Images.GetByPathAsync(protectedPath))!.Id);
            Assert.Equal(3, await CountDatabaseOnlyStateAsync(library.Database, protectedImage.Id));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_RootRemovedBeforeCleanupRetainsMissingCachedRecords()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            using var library = await TestLibrary.CreateAsync(root);
            await library.AddWatchedFolderAsync(root);
            var path = Path.Combine(root, "photo.png");
            await WicTestImage.CreateAsync(path, 16, 12);
            await library.IndexAsync(path);
            var image = (await library.Images.GetByPathAsync(path))!;
            await SeedDatabaseOnlyStateAsync(library, image.Id);
            File.Delete(path);
            var progress = new InlineProgress<LibraryIndexMaintenanceProgress>(update =>
            {
                if (update.Stage != LibraryIndexMaintenanceStage.RemovingMissingFiles ||
                    update.Current != 0)
                    return;
                var folders = new WatchedFolderRepository(library.Database);
                var watched = folders.GetAllAsync().GetAwaiter().GetResult();
                folders.RemoveAsync(Assert.Single(watched).Id).GetAwaiter().GetResult();
            });

            var result = await library.Maintenance.ReconcileAsync(progress);

            Assert.True(result.Succeeded);
            Assert.Equal(0, result.RemovedFiles);
            Assert.Equal(image.Id, (await library.Images.GetByPathAsync(path))!.Id);
            Assert.Single(await new TagRepository(library.Database).GetTagsAsync(image.Id));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("renamed.png")]
    [InlineData("moved\\photo.png")]
    public async Task Reconcile_RepairsUniqueHashMatchedMoveAndPreservesDatabaseState(
        string destinationRelativePath)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            using var library = await TestLibrary.CreateAsync(root);
            await library.AddWatchedFolderAsync(root);
            var oldPath = Path.Combine(root, "photo.png");
            await WicTestImage.CreateAsync(oldPath, 16, 12);
            await library.IndexAsync(oldPath);
            var original = Assert.IsType<ImageEntry>(
                await library.Images.GetByPathAsync(oldPath));
            await SeedDatabaseOnlyStateAsync(library, original.Id);
            await SeedExactHashAsync(library, original, oldPath);

            var destinationPath = Path.Combine(
                root,
                destinationRelativePath.Replace(
                    '\\',
                    Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.Move(oldPath, destinationPath);

            var progress = new List<LibraryIndexMaintenanceProgress>();
            var result = await library.Maintenance.ReconcileAsync(
                new InlineProgress<LibraryIndexMaintenanceProgress>(progress.Add));

            Assert.True(result.Succeeded);
            Assert.Equal(1, result.RepairedMoves);
            Assert.Equal(0, result.RemovedFiles);
            Assert.Contains(progress, update =>
                update.Stage == LibraryIndexMaintenanceStage.IndexingFiles &&
                update.Path == destinationPath);
            Assert.Equal(1, result.ConfirmedMissingFiles);
            Assert.Null(await library.Images.GetByPathAsync(oldPath));
            var relocated = Assert.IsType<ImageEntry>(
                await library.Images.GetByPathAsync(destinationPath));
            Assert.Equal(original.Id, relocated.Id);
            Assert.True(relocated.IsFlagged);
            Assert.Equal(3, await CountDatabaseOnlyStateAsync(
                library.Database,
                original.Id));

            var hashes = await library.Images.GetDuplicateHashesAsync(
                TestContext.Current.CancellationToken);
            Assert.Contains(destinationPath, hashes.Keys);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_InaccessibleLocationDoesNotGuessUniqueMoveOrRemoveMissingEntries()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var inaccessible = Path.Combine(root, "inaccessible");
            Directory.CreateDirectory(inaccessible);
            using var library = await TestLibrary.CreateAsync(root, new DenyingFileSystem(inaccessible));
            await library.AddWatchedFolderAsync(root);
            var oldPath = Path.Combine(root, "old.png");
            var plainPath = Path.Combine(root, "plain.png");
            var visiblePath = Path.Combine(root, "visible.png");
            var hiddenPath = Path.Combine(inaccessible, "hidden.png");
            await WicTestImage.CreateAsync(oldPath, 16, 12);
            await WicTestImage.CreateAsync(plainPath, 18, 12);
            await library.IndexAsync(oldPath);
            await library.IndexAsync(plainPath);
            var original = (await library.Images.GetByPathAsync(oldPath))!;
            var plain = (await library.Images.GetByPathAsync(plainPath))!;
            await SeedDatabaseOnlyStateAsync(library, original.Id);
            await SeedExactHashAsync(library, original, oldPath);
            File.Copy(oldPath, visiblePath);
            File.Move(oldPath, hiddenPath);
            File.Delete(plainPath);
            var bytes = await File.ReadAllBytesAsync(visiblePath);

            var result = await library.Maintenance.ReconcileAsync();

            Assert.False(result.Succeeded);
            Assert.Equal(0, result.RepairedMoves);
            Assert.Equal(0, result.RemovedFiles);
            Assert.Contains(result.Issues, issue =>
                issue.Kind == LibraryIndexMaintenanceIssueKind.AccessDenied &&
                issue.Path == inaccessible);
            Assert.Contains(result.Issues, issue =>
                issue.Kind == LibraryIndexMaintenanceIssueKind.IncompleteMoveVerification);
            Assert.Equal(original.Id, (await library.Images.GetByPathAsync(oldPath))!.Id);
            Assert.Equal(plain.Id, (await library.Images.GetByPathAsync(plainPath))!.Id);
            Assert.NotEqual(original.Id, (await library.Images.GetByPathAsync(visiblePath))!.Id);
            Assert.Equal(3, await CountDatabaseOnlyStateAsync(library.Database, original.Id));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(visiblePath));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(hiddenPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_UnreadableHashCandidateDoesNotGuessUniqueMove()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            using var library = await TestLibrary.CreateAsync(root);
            await library.AddWatchedFolderAsync(root);
            var oldPath = Path.Combine(root, "old.png");
            var visiblePath = Path.Combine(root, "visible.png");
            var lockedPath = Path.Combine(root, "locked.png");
            await WicTestImage.CreateAsync(oldPath, 16, 12);
            await library.IndexAsync(oldPath);
            var original = (await library.Images.GetByPathAsync(oldPath))!;
            await SeedDatabaseOnlyStateAsync(library, original.Id);
            await SeedExactHashAsync(library, original, oldPath);
            File.Copy(oldPath, visiblePath);
            File.Move(oldPath, lockedPath);
            var bytes = await File.ReadAllBytesAsync(visiblePath);

            LibraryIndexMaintenanceResult result;
            using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                result = await library.Maintenance.ReconcileAsync();
            }

            Assert.False(result.Succeeded);
            Assert.Equal(0, result.RepairedMoves);
            Assert.Equal(0, result.RemovedFiles);
            Assert.Contains(result.Issues, issue =>
                issue.Kind == LibraryIndexMaintenanceIssueKind.FileReadFailed &&
                issue.Path == lockedPath);
            Assert.Contains(result.Issues, issue =>
                issue.Kind == LibraryIndexMaintenanceIssueKind.IncompleteMoveVerification);
            Assert.Equal(original.Id, (await library.Images.GetByPathAsync(oldPath))!.Id);
            Assert.NotEqual(original.Id, (await library.Images.GetByPathAsync(visiblePath))!.Id);
            Assert.Equal(3, await CountDatabaseOnlyStateAsync(library.Database, original.Id));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(visiblePath));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(lockedPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_RemovesConfirmedDeletionWithoutProtectedMetadata()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            using var library = await TestLibrary.CreateAsync(root);
            await library.AddWatchedFolderAsync(root);
            var path = Path.Combine(root, "deleted.png");
            await WicTestImage.CreateAsync(path, 16, 12);
            await library.IndexAsync(path);
            var indexed = Assert.IsType<ImageEntry>(
                await library.Images.GetByPathAsync(path));
            await SeedExactHashAsync(library, indexed, path);
            using (var connection = library.Database.CreateConnection())
            {
                using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO persons (name, face_count) VALUES ('Unrelated person', 9)";
                await command.ExecuteNonQueryAsync();
            }
            File.Delete(path);

            var result = await library.Maintenance.ReconcileAsync();

            Assert.True(result.Succeeded);
            Assert.Equal(1, result.ConfirmedMissingFiles);
            Assert.Equal(1, result.RemovedFiles);
            Assert.Null(await library.Images.GetByPathAsync(path));
            Assert.Empty(await library.Images.GetDuplicateHashesAsync(
                TestContext.Current.CancellationToken));
            using (var connection = library.Database.CreateConnection())
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT face_count FROM persons WHERE name = 'Unrelated person'";
                Assert.Equal(9L, await command.ExecuteScalarAsync());
            }
            var repeated = await library.Maintenance.ReconcileAsync();
            Assert.True(repeated.Succeeded);
            Assert.Equal(0, repeated.RemovedFiles);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_RemovesEntriesInDeletedSubdirectoryButNotUnavailableRoot()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            using var library = await TestLibrary.CreateAsync(root);
            await library.AddWatchedFolderAsync(root);
            var deletedFolder = Path.Combine(root, "deleted");
            Directory.CreateDirectory(deletedFolder);
            var path = Path.Combine(deletedFolder, "photo.png");
            await WicTestImage.CreateAsync(path, 16, 12);
            await library.IndexAsync(path);
            Directory.Delete(deletedFolder, recursive: true);

            var result = await library.Maintenance.ReconcileAsync();

            Assert.True(result.Succeeded);
            Assert.Equal(1, result.RemovedFiles);
            Assert.Null(await library.Images.GetByPathAsync(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconcile_RechecksStorageAndRetainsEntriesWhenSecondScanFails(bool accessDenied)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var fileSystem = new CallbackFileSystem((directory, scan) =>
            {
                if (directory != root || scan != 2) return;
                if (accessDenied) throw new UnauthorizedAccessException("Access lost during repair.");
                throw new DirectoryNotFoundException("Storage disconnected during repair.");
            });
            using var library = await TestLibrary.CreateAsync(root, fileSystem);
            await library.AddWatchedFolderAsync(root);
            var path = Path.Combine(root, "deleted.png");
            await WicTestImage.CreateAsync(path, 16, 12);
            await library.IndexAsync(path);
            File.Delete(path);

            var result = await library.Maintenance.ReconcileAsync();

            Assert.False(result.Succeeded);
            Assert.Equal(0, result.RemovedFiles);
            Assert.NotNull(await library.Images.GetByPathAsync(path));
            Assert.Contains(result.Issues, issue => issue.Kind == (accessDenied
                ? LibraryIndexMaintenanceIssueKind.AccessDenied
                : LibraryIndexMaintenanceIssueKind.FolderUnavailable));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_RetainsFileThatReturnsBeforeCleanup()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var path = Path.Combine(root, "returned.png");
            byte[] originalBytes = [];
            var fileSystem = new CallbackFileSystem((directory, scan) =>
            {
                if (directory == root && scan == 2) File.WriteAllBytes(path, originalBytes);
            });
            using var library = await TestLibrary.CreateAsync(root, fileSystem);
            await library.AddWatchedFolderAsync(root);
            await WicTestImage.CreateAsync(path, 16, 12);
            await library.IndexAsync(path);
            originalBytes = await File.ReadAllBytesAsync(path);
            var original = await library.Images.GetByPathAsync(path);
            File.Delete(path);

            var result = await library.Maintenance.ReconcileAsync();

            Assert.True(result.Succeeded);
            Assert.Equal(0, result.RemovedFiles);
            Assert.Equal(original!.Id, (await library.Images.GetByPathAsync(path))!.Id);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconcile_CleanupCancellationOrFailureRollsBackEntireBatchAndRetries(bool cancel)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            using var library = await TestLibrary.CreateAsync(root);
            await library.AddWatchedFolderAsync(root);
            foreach (var name in new[] { "one.png", "two.png" })
            {
                var path = Path.Combine(root, name);
                await WicTestImage.CreateAsync(path, 16, 12);
                await library.IndexAsync(path);
                File.Delete(path);
            }
            if (!cancel)
            {
                using var connection = library.Database.CreateConnection();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TRIGGER fail_cleanup BEFORE DELETE ON images
                    WHEN (SELECT COUNT(*) FROM images) = 1
                    BEGIN SELECT RAISE(ABORT, 'Synthetic cleanup failure'); END;
                    """;
                await command.ExecuteNonQueryAsync();
            }
            using var cancellation = new CancellationTokenSource();
            var progress = new InlineProgress<LibraryIndexMaintenanceProgress>(update =>
            {
                if (cancel && update.Stage == LibraryIndexMaintenanceStage.RemovingMissingFiles &&
                    update.Current == 1) cancellation.Cancel();
            });

            var interrupted = await library.Maintenance.ReconcileAsync(progress, cancellation.Token);

            Assert.False(interrupted.Succeeded);
            Assert.Equal(cancel, interrupted.Cancelled);
            Assert.Equal(0, interrupted.RemovedFiles);
            Assert.Equal(2, await library.Images.GetCountAsync());
            using (var connection = library.Database.CreateConnection())
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM tags";
                Assert.Equal(0L, await command.ExecuteScalarAsync());
                command.CommandText = "DROP TRIGGER IF EXISTS fail_cleanup";
                await command.ExecuteNonQueryAsync();
            }
            if (!cancel)
                Assert.Contains(interrupted.Issues, issue =>
                    issue.Kind == LibraryIndexMaintenanceIssueKind.CleanupFailed);

            var retried = await library.Maintenance.ReconcileAsync();
            Assert.True(retried.Succeeded);
            Assert.Equal(2, retried.RemovedFiles);
            Assert.Equal(0, await library.Images.GetCountAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_DoesNotRepairAmbiguousExactCopies()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            using var library = await TestLibrary.CreateAsync(root);
            await library.AddWatchedFolderAsync(root);
            var oldPath = Path.Combine(root, "photo.png");
            await WicTestImage.CreateAsync(oldPath, 16, 12);
            await library.IndexAsync(oldPath);
            var original = Assert.IsType<ImageEntry>(
                await library.Images.GetByPathAsync(oldPath));
            await SeedExactHashAsync(library, original, oldPath);
            var firstCopy = Path.Combine(root, "first.png");
            var secondCopy = Path.Combine(root, "second.png");
            File.Move(oldPath, firstCopy);
            File.Copy(firstCopy, secondCopy);

            var result = await library.Maintenance.ReconcileAsync();

            Assert.True(result.Succeeded);
            Assert.Equal(0, result.RepairedMoves);
            Assert.Null(await library.Images.GetByPathAsync(oldPath));
            Assert.Equal(1, result.RemovedFiles);
            Assert.NotNull(await library.Images.GetByPathAsync(firstCopy));
            Assert.NotNull(await library.Images.GetByPathAsync(secondCopy));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_PreservesEntriesWhenWatchedLocationIsUnavailable()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            using var library = await TestLibrary.CreateAsync(root);
            var watchedFolder = Path.Combine(root, "removable-drive");
            Directory.CreateDirectory(watchedFolder);
            await library.AddWatchedFolderAsync(watchedFolder);
            var path = Path.Combine(watchedFolder, "photo.png");
            await WicTestImage.CreateAsync(path, 16, 12);
            await library.IndexAsync(path);
            var indexed = Assert.IsType<ImageEntry>(
                await library.Images.GetByPathAsync(path));
            await SeedDatabaseOnlyStateAsync(library, indexed.Id);
            Directory.Delete(watchedFolder, recursive: true);

            var result = await library.Maintenance.ReconcileAsync();

            Assert.False(result.Succeeded);
            Assert.Equal(0, result.ConfirmedMissingFiles);
            Assert.Contains(
                result.Issues,
                issue => issue.Kind ==
                    LibraryIndexMaintenanceIssueKind.FolderUnavailable);
            Assert.Equal(indexed.Id, (await library.Images.GetByPathAsync(path))!.Id);
            Assert.Equal(3, await CountDatabaseOnlyStateAsync(library.Database, indexed.Id));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_ReportsAccessDeniedAndPreservesEntries()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var watchedFolder = Path.Combine(root, "watched");
            Directory.CreateDirectory(watchedFolder);
            using var library = await TestLibrary.CreateAsync(
                root,
                new DenyingFileSystem(watchedFolder));
            await library.AddWatchedFolderAsync(watchedFolder);
            var path = Path.Combine(watchedFolder, "photo.png");
            await WicTestImage.CreateAsync(path, 16, 12);
            await library.IndexAsync(path);
            var indexed = Assert.IsType<ImageEntry>(
                await library.Images.GetByPathAsync(path));
            await SeedDatabaseOnlyStateAsync(library, indexed.Id);

            var result = await library.Maintenance.ReconcileAsync();

            Assert.False(result.Succeeded);
            Assert.Equal(0, result.ConfirmedMissingFiles);
            Assert.Contains(
                result.Issues,
                issue => issue.Kind ==
                    LibraryIndexMaintenanceIssueKind.AccessDenied);
            Assert.Equal(indexed.Id, (await library.Images.GetByPathAsync(path))!.Id);
            Assert.Equal(3, await CountDatabaseOnlyStateAsync(library.Database, indexed.Id));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_RetainsMissingFileUnderUnreadableSubdirectory()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var unreadable = Path.Combine(root, "unreadable");
            Directory.CreateDirectory(unreadable);
            using var library = await TestLibrary.CreateAsync(root, new DenyingFileSystem(unreadable));
            await library.AddWatchedFolderAsync(root);
            var path = Path.Combine(unreadable, "deleted.png");
            await WicTestImage.CreateAsync(path, 16, 12);
            await library.IndexAsync(path);
            File.Delete(path);

            var result = await library.Maintenance.ReconcileAsync();

            Assert.False(result.Succeeded);
            Assert.Equal(0, result.RemovedFiles);
            Assert.NotNull(await library.Images.GetByPathAsync(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_RetainsEntriesOutsideNonRecursiveWatchedScope()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            using var library = await TestLibrary.CreateAsync(root);
            await library.AddWatchedFolderAsync(root);
            using (var connection = library.Database.CreateConnection())
            {
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE watched_folders SET include_sub = 0";
                await command.ExecuteNonQueryAsync();
            }
            var child = Path.Combine(root, "child");
            Directory.CreateDirectory(child);
            var path = Path.Combine(child, "deleted.png");
            await WicTestImage.CreateAsync(path, 16, 12);
            await library.IndexAsync(path);
            File.Delete(path);

            var result = await library.Maintenance.ReconcileAsync();

            Assert.True(result.Succeeded);
            Assert.Equal(0, result.RemovedFiles);
            Assert.NotNull(await library.Images.GetByPathAsync(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_ReportsAndPreservesReparsePointFiles()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var watchedFolder = Path.Combine(root, "watched");
            Directory.CreateDirectory(watchedFolder);
            var path = Path.Combine(watchedFolder, "photo.png");
            using var library = await TestLibrary.CreateAsync(
                root,
                new ReparsePointFileSystem(path));
            await library.AddWatchedFolderAsync(watchedFolder);
            await WicTestImage.CreateAsync(path, 16, 12);
            await library.IndexAsync(path);
            var indexed = Assert.IsType<ImageEntry>(
                await library.Images.GetByPathAsync(path));

            var result = await library.Maintenance.ReconcileAsync();

            Assert.False(result.Succeeded);
            Assert.Contains(
                result.Issues,
                issue => issue.Kind ==
                    LibraryIndexMaintenanceIssueKind.ReparsePointSkipped);
            Assert.Equal(indexed.Id, (await library.Images.GetByPathAsync(path))!.Id);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_CancellationRetainsCompletedWorkAndCanBeRetried()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            using var library = await TestLibrary.CreateAsync(root);
            await library.AddWatchedFolderAsync(root);
            var firstPath = Path.Combine(root, "one.png");
            var secondPath = Path.Combine(root, "two.png");
            await WicTestImage.CreateAsync(firstPath, 16, 12);
            await WicTestImage.CreateAsync(secondPath, 18, 12);
            using var cancellation = new CancellationTokenSource();
            var cancelAfterFirstIndex = new InlineProgress<LibraryIndexMaintenanceProgress>(
                update =>
                {
                    if (update.Stage ==
                            LibraryIndexMaintenanceStage.IndexingFiles &&
                        update.Current == 1)
                    {
                        cancellation.Cancel();
                    }
                });

            var interrupted = await library.Maintenance.ReconcileAsync(
                cancelAfterFirstIndex,
                cancellation.Token);

            Assert.True(interrupted.Cancelled);
            Assert.Equal(1, interrupted.UpdatedFiles);
            Assert.Equal(1, await library.Images.GetCountAsync());

            var resumed = await library.Maintenance.ReconcileAsync();

            Assert.True(resumed.Succeeded);
            Assert.Equal(1, resumed.UpdatedFiles);
            Assert.Equal(2, await library.Images.GetCountAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Reconcile_ReparseDirectoryRetainsMissingRecordsAndCanRetry(
        bool nested,
        bool changesBeforeCleanup)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var watched = Path.Combine(root, "watched");
            var location = nested ? Path.Combine(watched, "child") : watched;
            Directory.CreateDirectory(location);
            var fileSystem = new ReparsePointFileSystem(location)
            {
                Enabled = !changesBeforeCleanup
            };
            using var library = await TestLibrary.CreateAsync(root, fileSystem);
            await library.AddWatchedFolderAsync(watched);
            var missingPath = Path.Combine(location, "missing.png");
            var retainedPath = Path.Combine(location, "metadata.png");
            var availablePath = Path.Combine(watched, "available.png");
            await WicTestImage.CreateAsync(missingPath, 16, 12);
            await WicTestImage.CreateAsync(retainedPath, 18, 12);
            await WicTestImage.CreateAsync(availablePath, 20, 12);
            await library.IndexAsync(missingPath);
            await library.IndexAsync(retainedPath);
            var retained = (await library.Images.GetByPathAsync(retainedPath))!;
            await SeedDatabaseOnlyStateAsync(library, retained.Id);
            await MarkPendingMetadataExportAsync(library, retained.Id);
            File.Delete(missingPath);
            File.Delete(retainedPath);
            var originalBytes = await File.ReadAllBytesAsync(availablePath);
            var progress = new InlineProgress<LibraryIndexMaintenanceProgress>(update =>
            {
                if (changesBeforeCleanup &&
                    update.Stage == LibraryIndexMaintenanceStage.IndexingFiles &&
                    update.Current == 1)
                    fileSystem.Enabled = true;
            });

            var blocked = await library.Maintenance.ReconcileAsync(progress);

            Assert.False(blocked.Succeeded);
            Assert.Equal(0, blocked.RemovedFiles);
            Assert.Contains(blocked.Issues, issue =>
                issue.Kind == LibraryIndexMaintenanceIssueKind.ReparsePointSkipped &&
                issue.Path == location);
            Assert.NotNull(await library.Images.GetByPathAsync(missingPath));
            Assert.Equal(retained.Id, (await library.Images.GetByPathAsync(retainedPath))!.Id);
            Assert.Equal(3, await CountDatabaseOnlyStateAsync(library.Database, retained.Id));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(availablePath));
            if (!nested && !changesBeforeCleanup)
                Assert.Null(await library.Images.GetByPathAsync(availablePath));

            fileSystem.Enabled = false;
            var retried = await library.Maintenance.ReconcileAsync();

            Assert.False(retried.Succeeded);
            Assert.Equal(1, retried.RemovedFiles);
            Assert.Null(await library.Images.GetByPathAsync(missingPath));
            Assert.Equal(retained.Id, (await library.Images.GetByPathAsync(retainedPath))!.Id);
            Assert.Equal(3, await CountDatabaseOnlyStateAsync(library.Database, retained.Id));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(availablePath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(LibraryIndexMaintenanceIssueKind.ReparsePointSkipped, false)]
    [InlineData(LibraryIndexMaintenanceIssueKind.ReparsePointSkipped, true)]
    [InlineData(LibraryIndexMaintenanceIssueKind.AccessDenied, false)]
    [InlineData(LibraryIndexMaintenanceIssueKind.FolderUnavailable, true)]
    public async Task Reconcile_UnverifiedWatchedAncestorRetainsEntriesAndCanRetry(
        LibraryIndexMaintenanceIssueKind expectedIssue,
        bool changesBeforeCleanup)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var ancestor = Path.Combine(root, "ancestor");
            var intermediate = Path.Combine(ancestor, "intermediate");
            var watched = Path.Combine(intermediate, "watched");
            Directory.CreateDirectory(watched);
            var blockAncestor = !changesBeforeCleanup;
            var inspectedBelowBlockedAncestor = false;
            var scans = 0;
            var fileSystem = new CallbackFileSystem(
                (path, _) =>
                {
                    if (path == watched)
                        scans++;
                },
                path =>
                {
                    if (blockAncestor && (path == intermediate || path == watched))
                        inspectedBelowBlockedAncestor = true;
                    if (blockAncestor && path == ancestor)
                    {
                        return expectedIssue switch
                        {
                            LibraryIndexMaintenanceIssueKind.ReparsePointSkipped =>
                                FileAttributes.Directory | FileAttributes.ReparsePoint,
                            LibraryIndexMaintenanceIssueKind.AccessDenied =>
                                throw new UnauthorizedAccessException("Synthetic ancestor access denial."),
                            _ => throw new DirectoryNotFoundException("Synthetic unavailable ancestor.")
                        };
                    }
                    return File.GetAttributes(path);
                });
            using var library = await TestLibrary.CreateAsync(root, fileSystem);
            await library.AddWatchedFolderAsync(watched);
            var missingPath = Path.Combine(watched, "missing.png");
            var retainedPath = Path.Combine(watched, "metadata.png");
            var availablePath = Path.Combine(watched, "available.png");
            await WicTestImage.CreateAsync(missingPath, 16, 12);
            await WicTestImage.CreateAsync(retainedPath, 18, 12);
            await WicTestImage.CreateAsync(availablePath, 20, 12);
            await library.IndexAsync(missingPath);
            await library.IndexAsync(retainedPath);
            var retained = (await library.Images.GetByPathAsync(retainedPath))!;
            await SeedDatabaseOnlyStateAsync(library, retained.Id);
            await MarkPendingMetadataExportAsync(library, retained.Id);
            File.Delete(missingPath);
            File.Delete(retainedPath);
            var originalBytes = await File.ReadAllBytesAsync(availablePath);
            var retainedSidecar = FaceMetadataStore.GetSidecarPathForImage(retainedPath);
            const string sidecarContents = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\" />";
            await File.WriteAllTextAsync(retainedSidecar, sidecarContents);
            var progress = new InlineProgress<LibraryIndexMaintenanceProgress>(update =>
            {
                if (changesBeforeCleanup &&
                    update.Stage == LibraryIndexMaintenanceStage.IndexingFiles &&
                    update.Current == 1)
                    blockAncestor = true;
            });

            var blocked = await library.Maintenance.ReconcileAsync(progress);

            Assert.False(blocked.Succeeded);
            Assert.Contains(blocked.Issues, issue =>
                issue.Kind == expectedIssue && issue.Path == ancestor);
            Assert.False(inspectedBelowBlockedAncestor);
            Assert.Equal(changesBeforeCleanup ? 1 : 0, scans);
            Assert.Equal(changesBeforeCleanup ? 2 : 0, blocked.ConfirmedMissingFiles);
            Assert.Equal(0, blocked.RemovedFiles);
            Assert.NotNull(await library.Images.GetByPathAsync(missingPath));
            Assert.Equal(retained.Id, (await library.Images.GetByPathAsync(retainedPath))!.Id);
            Assert.Equal(3, await CountDatabaseOnlyStateAsync(library.Database, retained.Id));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(availablePath));
            Assert.Equal(sidecarContents, await File.ReadAllTextAsync(retainedSidecar));

            blockAncestor = false;
            var retried = await library.Maintenance.ReconcileAsync();

            Assert.Equal(1, retried.RemovedFiles);
            Assert.Null(await library.Images.GetByPathAsync(missingPath));
            Assert.Equal(retained.Id, (await library.Images.GetByPathAsync(retainedPath))!.Id);
            Assert.Equal(3, await CountDatabaseOnlyStateAsync(library.Database, retained.Id));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(availablePath));
            Assert.Equal(sidecarContents, await File.ReadAllTextAsync(retainedSidecar));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_DirectoryBecomingReparsePointAfterDiscoveryIsNotTraversed()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var child = Path.Combine(root, "child");
            Directory.CreateDirectory(child);
            var childAttributeReads = 0;
            var traversedChild = false;
            var fileSystem = new CallbackFileSystem(
                (path, _) => traversedChild |= path == child,
                path =>
                {
                    var attributes = File.GetAttributes(path);
                    if (path == child && ++childAttributeReads > 1)
                        attributes |= FileAttributes.ReparsePoint;
                    return attributes;
                });
            using var library = await TestLibrary.CreateAsync(root, fileSystem);
            await library.AddWatchedFolderAsync(root);
            var path = Path.Combine(child, "photo.png");
            await WicTestImage.CreateAsync(path, 16, 12);
            await library.IndexAsync(path);
            File.Delete(path);

            var result = await library.Maintenance.ReconcileAsync();

            Assert.False(result.Succeeded);
            Assert.False(traversedChild);
            Assert.Equal(0, result.RemovedFiles);
            Assert.NotNull(await library.Images.GetByPathAsync(path));
            Assert.Contains(result.Issues, issue =>
                issue.Kind == LibraryIndexMaintenanceIssueKind.ReparsePointSkipped &&
                issue.Path == child);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reconcile_ReportsFailedFileAndRetryCompletesWithoutLosingExistingEntries()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var fakePath = Path.Combine(root, "not-yet-readable.png");
            using var library = await TestLibrary.CreateAsync(
                root,
                new PhantomFileSystem(root, fakePath));
            await library.AddWatchedFolderAsync(root);

            var failed = await library.Maintenance.ReconcileAsync();

            Assert.False(failed.Succeeded);
            Assert.Contains(
                failed.Issues,
                issue => issue.Kind ==
                    LibraryIndexMaintenanceIssueKind.FileIndexFailed &&
                    issue.Path == fakePath);
            Assert.Equal(0, await library.Images.GetCountAsync());

            await WicTestImage.CreateAsync(fakePath, 16, 12);
            var recovered = await library.Maintenance.ReconcileAsync();

            Assert.True(recovered.Succeeded);
            Assert.Equal(1, recovered.UpdatedFiles);
            Assert.NotNull(await library.Images.GetByPathAsync(fakePath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task MarkPendingMetadataExportAsync(
        TestLibrary library,
        long imageId)
    {
        using var connection = library.Database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE images SET face_metadata_export_required = 1 WHERE id = $imageId";
        command.Parameters.AddWithValue("$imageId", imageId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SeedDatabaseOnlyStateAsync(
        TestLibrary library,
        long imageId)
    {
        using var connection = library.Database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE images SET is_flagged = 1 WHERE id = $imageId;
            INSERT INTO tags (image_id, tag, source, confidence)
            VALUES ($imageId, 'manual-only', 1, 1.0);
            INSERT INTO persons (name, face_count) VALUES ('Local person', 1);
            INSERT INTO face_regions
                (image_id, x, y, width, height, person_id, confidence)
            VALUES (
                $imageId,
                0.1,
                0.2,
                0.3,
                0.4,
                last_insert_rowid(),
                1.0);
            """;
        command.Parameters.AddWithValue("$imageId", imageId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> CountDatabaseOnlyStateAsync(
        CacheDatabase database,
        long imageId)
    {
        using var connection = database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM tags WHERE image_id = $imageId) +
                (SELECT COUNT(*) FROM face_regions WHERE image_id = $imageId) +
                (SELECT COUNT(*) FROM persons WHERE name = 'Local person')
            """;
        command.Parameters.AddWithValue("$imageId", imageId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task SeedExactHashAsync(
        TestLibrary library,
        ImageEntry entry,
        string path)
    {
        await using var stream = File.OpenRead(path);
        var sha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream));
        var info = new FileInfo(path);
        await library.Images.SaveDuplicateHashesAsync(
            [
                new DuplicateFileSnapshot(
                    entry,
                    info.Length,
                    info.LastWriteTimeUtc,
                    sha256,
                    null)
            ],
            TestContext.Current.CancellationToken);
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"PhotoLibrarian-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class TestLibrary : IDisposable
    {
        private TestLibrary(
            CacheDatabase database,
            ImageRepository images,
            FolderScannerService scanner,
            LibraryIndexingService indexer,
            LibraryIndexMaintenanceService maintenance)
        {
            Database = database;
            Images = images;
            Scanner = scanner;
            Indexer = indexer;
            Maintenance = maintenance;
        }

        public CacheDatabase Database { get; }
        public ImageRepository Images { get; }
        public FolderScannerService Scanner { get; }
        public LibraryIndexingService Indexer { get; }
        public LibraryIndexMaintenanceService Maintenance { get; }

        public static async Task<TestLibrary> CreateAsync(
            string root,
            ILibraryMaintenanceFileSystem? fileSystem = null)
        {
            var database = new CacheDatabase(Path.Combine(root, "cache.db"));
            await database.InitializeAsync();
            var images = new ImageRepository(database);
            var tags = new TagRepository(database);
            var faces = new FaceRepository(database);
            var scanner = new FolderScannerService();
            var indexer = new LibraryIndexingService(
                database,
                images,
                tags,
                faces,
                scanner,
                new MetadataReaderService(),
                new FaceMetadataStore());
            return new TestLibrary(
                database,
                images,
                scanner,
                indexer,
                new LibraryIndexMaintenanceService(
                    database,
                    images,
                    indexer,
                    fileSystem));
        }

        public async Task AddWatchedFolderAsync(string path)
        {
            using var connection = Database.CreateConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO watched_folders (path, include_sub) VALUES ($path, 1)";
            command.Parameters.AddWithValue("$path", path);
            await command.ExecuteNonQueryAsync();
        }

        public async Task IndexAsync(string path)
        {
            await Indexer.IndexFileAsync(path);
        }

        public void Dispose()
        {
            Scanner.Dispose();
            Database.Dispose();
            SqliteConnection.ClearAllPools();
        }
    }

    private sealed class DenyingFileSystem(string deniedDirectory)
        : ILibraryMaintenanceFileSystem
    {
        public IEnumerable<string> EnumerateFileSystemEntries(
            string directoryPath)
        {
            if (string.Equals(
                    directoryPath,
                    deniedDirectory,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("Synthetic access denial.");
            }
            return Directory.EnumerateFileSystemEntries(directoryPath);
        }

        public FileAttributes GetAttributes(string path) =>
            File.GetAttributes(path);
    }

    private sealed class CallbackFileSystem(
        Action<string, int> beforeEnumeration,
        Func<string, FileAttributes>? getAttributes = null)
        : ILibraryMaintenanceFileSystem
    {
        private readonly Dictionary<string, int> _scanCounts = new(StringComparer.OrdinalIgnoreCase);

        public IEnumerable<string> EnumerateFileSystemEntries(string directoryPath)
        {
            _scanCounts.TryGetValue(directoryPath, out var count);
            _scanCounts[directoryPath] = ++count;
            beforeEnumeration(directoryPath, count);
            return Directory.EnumerateFileSystemEntries(directoryPath);
        }

        public FileAttributes GetAttributes(string path) =>
            getAttributes is null ? File.GetAttributes(path) : getAttributes(path);
    }

    private sealed class InterruptedFileSystem(string root, CancellationTokenSource? cancellation)
        : ILibraryMaintenanceFileSystem
    {
        public bool Interrupt { get; set; } = true;

        public IEnumerable<string> EnumerateFileSystemEntries(string directoryPath)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directoryPath))
            {
                yield return entry;
                if (!Interrupt || directoryPath != root)
                    continue;
                if (cancellation is null)
                    throw new IOException("Synthetic interrupted enumeration.");
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }
        }

        public FileAttributes GetAttributes(string path) => File.GetAttributes(path);
    }

    private sealed class ReparsePointFileSystem(string reparsePath)
        : ILibraryMaintenanceFileSystem
    {
        public bool Enabled { get; set; } = true;

        public IEnumerable<string> EnumerateFileSystemEntries(
            string directoryPath) =>
            Directory.EnumerateFileSystemEntries(directoryPath);

        public FileAttributes GetAttributes(string path)
        {
            var attributes = File.GetAttributes(path);
            return Enabled && string.Equals(
                    path,
                    reparsePath,
                    StringComparison.OrdinalIgnoreCase)
                ? attributes | FileAttributes.ReparsePoint
                : attributes;
        }
    }

    private sealed class PhantomFileSystem(
        string root,
        string phantomPath) : ILibraryMaintenanceFileSystem
    {
        public IEnumerable<string> EnumerateFileSystemEntries(
            string directoryPath) =>
            string.Equals(directoryPath, root, StringComparison.OrdinalIgnoreCase)
                ? [phantomPath]
                : [];

        public FileAttributes GetAttributes(string path) =>
            FileAttributes.Normal;
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
