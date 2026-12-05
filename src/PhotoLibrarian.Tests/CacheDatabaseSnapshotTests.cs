// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.Data.Sqlite;
using PhotoLibrarian.Core.Data;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class CacheDatabaseSnapshotTests
{
    [Fact]
    public async Task CheckAcceptsExportAndLeavesBothDatabasesAndFolderUnchanged()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = CreateDirectory();
        try
        {
            var livePath = Path.Combine(directory, "cache.db");
            using var database = new CacheDatabase(livePath);
            await InitializeCheckFixtureAsync(database);
            var backupPath = Path.Combine(directory, "backup # %20 \u00e9.db");
            Assert.Equal(CacheSnapshotStatus.Success, CacheDatabaseSnapshot.Backup(database, backupPath, cancellationToken).Status);
            var before = ReadFolderState(directory);

            Assert.Equal(CacheSnapshotCheckStatus.Passed, CacheDatabaseSnapshot.Check(backupPath, cancellationToken).Status);
            Assert.Equal(CacheSnapshotCheckStatus.NotStandalone, CacheDatabaseSnapshot.Check(livePath, cancellationToken).Status);
            Assert.Equal(before, ReadFolderState(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("-journal")]
    [InlineData("-wal")]
    [InlineData("-shm")]
    public async Task CheckRejectsEachCompanionWithoutReadingOrChangingIt(string suffix)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = CreateDirectory();
        try
        {
            using var database = new CacheDatabase(Path.Combine(directory, "cache.db"));
            await InitializeCheckFixtureAsync(database);
            var backupPath = Path.Combine(directory, "backup.db");
            Assert.Equal(CacheSnapshotStatus.Success, CacheDatabaseSnapshot.Backup(database, backupPath, cancellationToken).Status);
            var companion = backupPath + suffix;
            File.WriteAllText(companion, "leave this alone");
            var before = ReadFolderState(directory);

            using (new FileStream(companion, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Equal(CacheSnapshotCheckStatus.NotStandalone, CacheDatabaseSnapshot.Check(backupPath, cancellationToken).Status);
            Assert.Equal(before, ReadFolderState(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CheckRejectsAnInUseRollbackDatabaseAndWalMainFileWithoutCompanions()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = CreateDirectory();
        try
        {
            var livePath = Path.Combine(directory, "cache.db");
            using var database = new CacheDatabase(livePath);
            await InitializeCheckFixtureAsync(database);
            var backupPath = Path.Combine(directory, "backup.db");
            Assert.Equal(CacheSnapshotStatus.Success, CacheDatabaseSnapshot.Backup(database, backupPath, cancellationToken).Status);

            var walCopy = Path.Combine(directory, "copied-main.db");
            File.Copy(livePath, walCopy);
            var before = ReadFolderState(directory);
            using var rollbackWriter = new SqliteConnection($"Data Source={backupPath};Pooling=False");
            rollbackWriter.Open();
            Assert.Equal(CacheSnapshotCheckStatus.NotStandalone, CacheDatabaseSnapshot.Check(backupPath, cancellationToken).Status);
            Assert.Equal(CacheSnapshotCheckStatus.NotStandalone, CacheDatabaseSnapshot.Check(walCopy, cancellationToken).Status);
            Assert.Equal(before, ReadFolderState(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CheckRejectsAHardLinkThatCouldHideCompanionsOfTheOriginalName()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = CreateDirectory();
        try
        {
            using var database = new CacheDatabase(Path.Combine(directory, "cache.db"));
            await InitializeCheckFixtureAsync(database);
            var backupPath = Path.Combine(directory, "backup.db");
            Assert.Equal(CacheSnapshotStatus.Success, CacheDatabaseSnapshot.Backup(database, backupPath, cancellationToken).Status);
            var alias = Path.Combine(directory, "alias.db");
            Assert.True(CreateHardLinkW(alias, backupPath, IntPtr.Zero),
                $"Could not create a fixture hard link (Win32 error {Marshal.GetLastWin32Error()}).");
            var before = ReadFolderState(directory);

            Assert.Equal(CacheSnapshotCheckStatus.NotStandalone, CacheDatabaseSnapshot.Check(alias, cancellationToken).Status);
            Assert.Equal(before, ReadFolderState(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CheckRejectsUnrecognizedDamagedAndUnfinishedFilesAndHonorsCancellation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = CreateDirectory();
        try
        {
            using var database = new CacheDatabase(Path.Combine(directory, "cache.db"));
            await InitializeCheckFixtureAsync(database);
            var partial = Path.Combine(directory, "unfinished.PARTIAL");
            Assert.Equal(CacheSnapshotStatus.Success, CacheDatabaseSnapshot.Backup(database, partial, cancellationToken).Status);

            var damaged = Path.Combine(directory, "damaged.db");
            File.Copy(partial, damaged);
            using (var stream = new FileStream(damaged, FileMode.Open, FileAccess.Write))
            {
                stream.Position = 100; // First SQLite B-tree page, after the intact database header.
                stream.WriteByte(0xff);
            }

            var unrelated = Path.Combine(directory, "unrelated.db");
            using (var connection = new SqliteConnection($"Data Source={unrelated};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE images (id INTEGER);
                    CREATE TABLE watched_folders (id INTEGER);
                    CREATE TABLE tags (id INTEGER);
                    CREATE TABLE persons (id INTEGER);
                    CREATE TABLE face_regions (id INTEGER);
                    """;
                command.ExecuteNonQuery();
            }

            var before = ReadFolderState(directory);
            Assert.Equal(CacheSnapshotCheckStatus.UnrecognizedSchema, CacheDatabaseSnapshot.Check(unrelated, cancellationToken).Status);
            Assert.Equal(CacheSnapshotCheckStatus.InvalidDatabase, CacheDatabaseSnapshot.Check(damaged, cancellationToken).Status);
            Assert.Equal(CacheSnapshotCheckStatus.Unfinished, CacheDatabaseSnapshot.Check(partial, cancellationToken).Status);
            Assert.Equal(CacheSnapshotCheckStatus.Failed,
                CacheDatabaseSnapshot.Check(Path.Combine(directory, "missing.db"), cancellationToken).Status);
            Assert.Equal(CacheSnapshotCheckStatus.Cancelled, CacheDatabaseSnapshot.Check(partial, new(true)).Status);
            Assert.Equal(before, ReadFolderState(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task BackupAndRecoveryCopy_PreserveCommittedWalDataWithoutReplacingSource()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = CreateDirectory();
        try
        {
            var databasePath = Path.Combine(directory, "cache.db");
            var backupPath = Path.Combine(directory, "backup.db");
            var recoveryPath = Path.Combine(directory, "recovered.db");
            using var database = new CacheDatabase(databasePath);
            await database.InitializeAsync();
            using var writer = database.CreateConnection();
            using var command = writer.CreateCommand();
            command.CommandText = """
                PRAGMA wal_autocheckpoint=0;
                INSERT INTO watched_folders(path) VALUES ('original');
                INSERT INTO images(file_path, file_name, date_modified, face_metadata_export_required)
                    VALUES ('photo.raw', 'photo.raw', '2020-01-01', 1);
                INSERT INTO tags(image_id, tag) VALUES (last_insert_rowid(), 'cache-only');
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            Assert.True(new FileInfo(databasePath + "-wal").Length > 32);

            using (var pending = writer.BeginTransaction())
            {
                command.Transaction = pending;
                command.CommandText = "UPDATE tags SET tag = 'not-committed';";
                await command.ExecuteNonQueryAsync(cancellationToken);

                var backup = CacheDatabaseSnapshot.Backup(database, backupPath, cancellationToken);
                Assert.Equal(CacheSnapshotStatus.Success, backup.Status);
                Assert.Equal(backupPath, backup.CreatedPath);
                Assert.False(File.Exists(backupPath + "-wal"));
                Assert.False(File.Exists(backupPath + "-shm"));
                Assert.Empty(Directory.GetFiles(directory, "*.partial*"));
                Assert.Equal("delete", ReadScalar(backupPath, "PRAGMA journal_mode"));
                Assert.Equal("cache-only", ReadScalar(backupPath, "SELECT tag FROM tags"));
                pending.Rollback();
                command.Transaction = null;
            }

            command.CommandText = "UPDATE watched_folders SET path = 'changed'; DELETE FROM tags;";
            await command.ExecuteNonQueryAsync(cancellationToken);
            var recovery = CacheDatabaseSnapshot.RecoverToNewFile(backupPath, recoveryPath, cancellationToken);
            Assert.Equal(CacheSnapshotStatus.Success, recovery.Status);
            Assert.Equal(recoveryPath, recovery.CreatedPath);
            Assert.Equal("original", ReadScalar(recoveryPath, "SELECT path FROM watched_folders"));
            Assert.Equal("cache-only", ReadScalar(recoveryPath, "SELECT tag FROM tags"));
            Assert.Equal("1", ReadScalar(recoveryPath, "SELECT face_metadata_export_required FROM images"));
            Assert.Equal("changed", ReadScalar(databasePath, "SELECT path FROM watched_folders"));
            Assert.Equal("cache-only", ReadScalar(backupPath, "SELECT tag FROM tags"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ExistingDestinationAndCancellation_DoNotAlterFiles()
    {
        var directory = CreateDirectory();
        try
        {
            using var database = new CacheDatabase(Path.Combine(directory, "cache.db"));
            await database.InitializeAsync();
            var existingPath = Path.Combine(directory, "existing.db");
            await File.WriteAllTextAsync(existingPath, "keep");
            var cancelledPath = Path.Combine(directory, "cancelled.db");
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            Assert.Equal(CacheSnapshotStatus.DestinationExists,
                CacheDatabaseSnapshot.Backup(database, existingPath).Status);
            Assert.Equal("keep", await File.ReadAllTextAsync(existingPath));
            Assert.Equal(CacheSnapshotStatus.Cancelled,
                CacheDatabaseSnapshot.Backup(database, cancelledPath, cancellation.Token).Status);
            Assert.False(File.Exists(cancelledPath));
            Assert.Empty(Directory.GetFiles(directory, "*.partial*"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RecoveryRejectsAnUnrelatedDatabaseWithoutCreatingOutput()
    {
        var directory = CreateDirectory();
        try
        {
            var unrelatedPath = Path.Combine(directory, "unrelated.db");
            var destinationPath = Path.Combine(directory, "recovered.db");
            using (var unrelated = new SqliteConnection($"Data Source={unrelatedPath};Pooling=False"))
            {
                unrelated.Open();
                using var command = unrelated.CreateCommand();
                command.CommandText = "CREATE TABLE unrelated (id INTEGER);";
                command.ExecuteNonQuery();
            }

            var result = CacheDatabaseSnapshot.RecoverToNewFile(unrelatedPath, destinationPath);
            Assert.Equal(CacheSnapshotStatus.InvalidSnapshot, result.Status);
            Assert.False(File.Exists(destinationPath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task BackupReportsAnUnavailableDestination()
    {
        var directory = CreateDirectory();
        try
        {
            using var database = new CacheDatabase(Path.Combine(directory, "cache.db"));
            await database.InitializeAsync();
            var destinationPath = Path.Combine(directory, "missing", "backup.db");
            var result = CacheDatabaseSnapshot.Backup(database, destinationPath);
            Assert.Equal(CacheSnapshotStatus.Failed, result.Status);
            Assert.NotEmpty(result.Message!);
            Assert.Null(result.CreatedPath);
            Assert.False(File.Exists(destinationPath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task BackupWithInvalidSchema_ReportsUnpublishedCopyWithoutDeletingOtherFiles()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = CreateDirectory();
        try
        {
            var sourcePath = Path.Combine(directory, "unrelated.db");
            using (var connection = new SqliteConnection($"Data Source={sourcePath};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE unrelated (id INTEGER);";
                command.ExecuteNonQuery();
            }

            var foreignPath = Path.Combine(directory, ".PhotoLibrarian-index-foreign.partial");
            await File.WriteAllTextAsync(foreignPath, "keep", cancellationToken);
            using var database = new CacheDatabase(sourcePath);
            var destinationPath = Path.Combine(directory, "backup.db");
            var result = CacheDatabaseSnapshot.Backup(database, destinationPath, cancellationToken);

            Assert.Equal(CacheSnapshotStatus.InvalidSnapshot, result.Status);
            Assert.NotEmpty(result.Message!);
            var stagedPath = Assert.IsType<string>(result.CreatedPath);
            Assert.Equal(directory, Path.GetDirectoryName(stagedPath));
            Assert.EndsWith(".partial", stagedPath);
            Assert.True(File.Exists(stagedPath));
            Assert.False(File.Exists(destinationPath));
            Assert.Equal("keep", await File.ReadAllTextAsync(foreignPath, cancellationToken));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task BackupThatCannotPublish_PreservesDestinationAndReportsStagedPath()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = CreateDirectory();
        try
        {
            using var database = new CacheDatabase(Path.Combine(directory, "cache.db"));
            await database.InitializeAsync();
            var destinationPath = Directory.CreateDirectory(Path.Combine(directory, "backup.db")).FullName;
            var existingPath = Path.Combine(destinationPath, "keep.txt");
            await File.WriteAllTextAsync(existingPath, "keep", cancellationToken);

            var result = CacheDatabaseSnapshot.Backup(database, destinationPath, cancellationToken);

            Assert.Equal(CacheSnapshotStatus.Failed, result.Status);
            Assert.NotEmpty(result.Message!);
            var stagedPath = Assert.IsType<string>(result.CreatedPath);
            Assert.EndsWith(".partial", stagedPath);
            Assert.True(File.Exists(stagedPath));
            Assert.Equal("keep", await File.ReadAllTextAsync(existingPath, cancellationToken));
            Assert.False(File.Exists(destinationPath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void BackupDoesNotRecreateAnUnavailableSource()
    {
        var directory = CreateDirectory();
        try
        {
            var databasePath = Path.Combine(directory, "missing.db");
            using var database = new CacheDatabase(databasePath);
            var result = CacheDatabaseSnapshot.Backup(database, Path.Combine(directory, "backup.db"),
                TestContext.Current.CancellationToken);

            Assert.Equal(CacheSnapshotStatus.Failed, result.Status);
            Assert.NotEmpty(result.Message!);
            Assert.Null(result.CreatedPath);
            Assert.Empty(Directory.GetFileSystemEntries(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"PhotoLibrarian-snapshot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static (string Path, DateTime LastWrite, string Hash)[] ReadFolderState(string directory) =>
        Directory.GetFiles(directory).Order(StringComparer.Ordinal).Select(path =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return (path, File.GetLastWriteTimeUtc(path), Convert.ToHexString(SHA256.HashData(stream)));
        }).ToArray();

    private static async Task InitializeCheckFixtureAsync(CacheDatabase database)
    {
        await database.InitializeAsync();
        SqliteConnection.ClearPool(database.GetConnection());
    }

    private static string? ReadScalar(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar());
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newFileName, string existingFileName, IntPtr securityAttributes);
}
