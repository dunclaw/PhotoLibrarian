// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using SQLitePCL;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace PhotoLibrarian.Core.Data;

/// <summary>
/// Creates consistent SQLite snapshots without replacing an open database.
/// Run on a worker thread: SQLite's backup operation is synchronous.
/// </summary>
public static class CacheDatabaseSnapshot
{
    /// <summary>Checks a local, standalone backup without publishing or recovering anything.</summary>
    /// <remarks>Run on a worker thread. The Windows file share protects the read view.</remarks>
    public static CacheSnapshotCheckResult Check(string path, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return new(CacheSnapshotCheckStatus.Cancelled);

        try
        {
            if (!IsLocalPath(path))
                return new(CacheSnapshotCheckStatus.LocalFileRequired);

            var selectedPath = Path.GetFullPath(path);
            if (IsPartialPath(selectedPath))
                return new(CacheSnapshotCheckStatus.Unfinished);

            // Deny writers and replacement while SQLite reads the file. ReadOnly alone is not
            // enough: a SQLite reader can use or create WAL/SHM state. Immutable mode neither
            // uses companions nor creates them, so verify stand-alone format before opening it.
            using var guard = new FileStream(selectedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!GetFileInformationByHandleEx(guard.SafeFileHandle, FileStandardInfoClass,
                out var fileInfo, Marshal.SizeOf<FileStandardInfo>()))
                return NativeCheckFailure();

            // A hard link could hide the original name's rollback journal. A junction can
            // be renamed despite the guard, so use the resolved path of the held file.
            if (fileInfo.NumberOfLinks != 1 || fileInfo.DeletePending != 0)
                return new(CacheSnapshotCheckStatus.NotStandalone);
            var fullPath = GetFinalPath(guard.SafeFileHandle);
            if (fullPath is null)
                return NativeCheckFailure();
            if (!IsLocalPath(fullPath))
                return new(CacheSnapshotCheckStatus.LocalFileRequired);
            if (IsPartialPath(fullPath))
                return new(CacheSnapshotCheckStatus.Unfinished);

            var distinctSelectedPath = !selectedPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase);
            if (HasJournalCompanions(fullPath) || (distinctSelectedPath && HasJournalCompanions(selectedPath)))
                return new(CacheSnapshotCheckStatus.NotStandalone);
            if (cancellationToken.IsCancellationRequested)
                return new(CacheSnapshotCheckStatus.Cancelled);

            Span<byte> header = stackalloc byte[100];
            if (guard.Length < header.Length)
                return new(CacheSnapshotCheckStatus.InvalidDatabase);
            guard.ReadExactly(header);
            if (!header[..16].SequenceEqual("SQLite format 3\0"u8))
                return new(CacheSnapshotCheckStatus.InvalidDatabase);
            if (header[18] != 1 || header[19] != 1)
                return new(CacheSnapshotCheckStatus.NotStandalone);

            // Escape literal percent sequences as well as URI separators in Windows filenames.
            var uri = new UriBuilder("file", "", -1, fullPath.Replace("%", "%25"))
            {
                Query = "immutable=1"
            }.Uri.AbsoluteUri;
            using var connection = new SqliteConnection(ConnectionString(uri, SqliteOpenMode.ReadOnly));
            connection.Open();
            raw.sqlite3_progress_handler(connection.Handle!, 1000,
                static state => state is CancellationToken { IsCancellationRequested: true } ? 1 : 0,
                cancellationToken);

            using var setup = connection.CreateCommand();
            setup.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY;";
            setup.ExecuteNonQuery();
            var validation = Validate(connection, fullIntegrityCheck: true);
            if (HasJournalCompanions(fullPath) || (distinctSelectedPath && HasJournalCompanions(selectedPath)))
                return new(CacheSnapshotCheckStatus.NotStandalone);
            return new(cancellationToken.IsCancellationRequested ? CacheSnapshotCheckStatus.Cancelled : validation);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is raw.SQLITE_CORRUPT or raw.SQLITE_NOTADB)
        {
            return new(CacheSnapshotCheckStatus.InvalidDatabase);
        }
        catch (IOException exception) when ((exception.HResult & 0xFFFF) is 32 or 33)
        {
            return new(CacheSnapshotCheckStatus.NotStandalone);
        }
        catch (Exception exception) when (IsStorageFailure(exception) || exception is UriFormatException)
        {
            return cancellationToken.IsCancellationRequested
                ? new(CacheSnapshotCheckStatus.Cancelled)
                : new(CacheSnapshotCheckStatus.Failed, exception.Message);
        }
    }

    private static bool IsLocalPath(string path) =>
        Path.IsPathFullyQualified(path) && Path.GetPathRoot(path) is { Length: 3 } root &&
        path.IndexOf(':', root.Length) < 0 &&
        new DriveInfo(root).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram;

    private static bool IsPartialPath(string path) =>
        Path.GetExtension(path).Equals(".partial", StringComparison.OrdinalIgnoreCase);

    private static CacheSnapshotCheckResult NativeCheckFailure() =>
        new(CacheSnapshotCheckStatus.Failed, new Win32Exception(Marshal.GetLastWin32Error()).Message);

    private static string? GetFinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(512);
        var length = GetFinalPathNameByHandleW(handle, buffer, buffer.Capacity, flags: 0);
        if (length >= buffer.Capacity)
        {
            buffer.EnsureCapacity(length);
            length = GetFinalPathNameByHandleW(handle, buffer, buffer.Capacity, flags: 0);
        }
        return length == 0 ? null : buffer.ToString()[4..]; // Strip the Win32 \\?\ prefix.
    }

    private static bool HasJournalCompanions(string path)
    {
        var folder = Path.GetDirectoryName(path)!;
        var fileName = Path.GetFileName(path);
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            MatchCasing = MatchCasing.CaseInsensitive
        };
        foreach (var companion in Directory.EnumerateFileSystemEntries(folder, fileName + "-*", options))
        {
            if (companion.Equals(path + "-journal", StringComparison.OrdinalIgnoreCase) ||
                companion.Equals(path + "-wal", StringComparison.OrdinalIgnoreCase) ||
                companion.Equals(path + "-shm", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static CacheSnapshotResult Backup(
        CacheDatabase database,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return new(CacheSnapshotStatus.Cancelled);

        string? stagedCopy = null;
        try
        {
            var fullDestinationPath = Path.GetFullPath(destinationPath);
            if (File.Exists(fullDestinationPath))
                return new(CacheSnapshotStatus.DestinationExists);

            var stagingPath = Path.Combine(
                Path.GetDirectoryName(fullDestinationPath)!,
                $".PhotoLibrarian-index-{Guid.NewGuid():N}.partial");
            CacheSnapshotResult result;
            using (var source = database.CreateSnapshotConnection())
            {
                source.Open();
                result = Copy(source, stagingPath, cancellationToken, standalone: true);
                stagedCopy = result.CreatedPath;
            }

            if (result.Status == CacheSnapshotStatus.DestinationExists)
                return new(CacheSnapshotStatus.Failed, Message: "Could not reserve a new staging file.");
            if (result.Status != CacheSnapshotStatus.Success)
                return result;
            if (cancellationToken.IsCancellationRequested)
                return new(CacheSnapshotStatus.Cancelled, stagedCopy);

            try
            {
                File.Move(stagingPath, fullDestinationPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(fullDestinationPath))
            {
                return new(CacheSnapshotStatus.DestinationExists, stagedCopy);
            }
            return new(CacheSnapshotStatus.Success, destinationPath);
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            return new(CacheSnapshotStatus.Failed, stagedCopy, exception.Message);
        }
    }

    /// <summary>
    /// Copies a snapshot to a new file. This never replaces the live database;
    /// a future recovery workflow must coordinate closing all database users.
    /// </summary>
    public static CacheSnapshotResult RecoverToNewFile(
        string snapshotPath,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return new(CacheSnapshotStatus.Cancelled);

        try
        {
            using var source = new SqliteConnection(ConnectionString(snapshotPath, SqliteOpenMode.ReadOnly));
            source.Open();
            var validation = Validate(source);
            if (validation != CacheSnapshotCheckStatus.Passed)
                return new(CacheSnapshotStatus.InvalidSnapshot, Message: ValidationMessage(validation));
            return Copy(source, destinationPath, cancellationToken);
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            return new(CacheSnapshotStatus.Failed, Message: exception.Message);
        }
    }

    private static CacheSnapshotResult Copy(
        SqliteConnection source,
        string destinationPath,
        CancellationToken cancellationToken,
        bool standalone = false)
    {
        if (cancellationToken.IsCancellationRequested)
            return new(CacheSnapshotStatus.Cancelled);

        FileStream reservation;
        try
        {
            reservation = new FileStream(
                destinationPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
        }
        catch (IOException) when (File.Exists(destinationPath))
        {
            return new(CacheSnapshotStatus.DestinationExists);
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            return new(CacheSnapshotStatus.Failed, Message: exception.Message);
        }

        // The reservation prevents replacement while SQLite has the destination open.
        // Leave incomplete files in place rather than deleting a possibly replaced path.
        using (reservation)
        try
        {
            using var destination = new SqliteConnection(ConnectionString(destinationPath, SqliteOpenMode.ReadWrite));
            destination.Open();
            source.BackupDatabase(destination);
            if (cancellationToken.IsCancellationRequested)
                return new(CacheSnapshotStatus.Cancelled, destinationPath);

            if (standalone)
            {
                // Publish a single file, independent of any WAL or shared-memory file.
                using var command = destination.CreateCommand();
                command.CommandText = "PRAGMA journal_mode=DELETE;";
                if (!string.Equals(command.ExecuteScalar() as string, "delete", StringComparison.OrdinalIgnoreCase))
                    return new(CacheSnapshotStatus.Failed, destinationPath, "Could not finalize a standalone SQLite backup.");
            }

            var validation = Validate(destination);
            if (cancellationToken.IsCancellationRequested)
                return new(CacheSnapshotStatus.Cancelled, destinationPath);
            return validation == CacheSnapshotCheckStatus.Passed
                ? new(CacheSnapshotStatus.Success, destinationPath)
                : new(CacheSnapshotStatus.InvalidSnapshot, destinationPath, ValidationMessage(validation));
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            return new(CacheSnapshotStatus.Failed, destinationPath, exception.Message);
        }
    }

    private static CacheSnapshotCheckStatus Validate(SqliteConnection connection, bool fullIntegrityCheck = false)
    {
        using var command = connection.CreateCommand();
        command.CommandText = fullIntegrityCheck ? "PRAGMA integrity_check;" : "PRAGMA quick_check;";
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read() || reader.GetString(0) != "ok" || reader.Read())
                return CacheSnapshotCheckStatus.InvalidDatabase;
        }

        if (!fullIntegrityCheck)
        {
            command.CommandText = """
                SELECT COUNT(*) FROM sqlite_master
                WHERE type = 'table' AND name IN ('images', 'watched_folders', 'tags', 'face_regions', 'persons');
                """;
            return Convert.ToInt64(command.ExecuteScalar()) == 5
                ? CacheSnapshotCheckStatus.Passed
                : CacheSnapshotCheckStatus.UnrecognizedSchema;
        }

        // Recognize the core schema, not every historical migration or optional cache table.
        command.CommandText = """
            WITH required(table_name, column_name) AS (VALUES
                ('images', 'id'), ('images', 'file_path'), ('images', 'file_name'), ('images', 'date_modified'),
                ('watched_folders', 'id'), ('watched_folders', 'path'), ('watched_folders', 'include_sub'),
                ('tags', 'image_id'), ('tags', 'tag'),
                ('face_regions', 'id'), ('face_regions', 'image_id'), ('face_regions', 'person_id'),
                ('persons', 'id'), ('persons', 'name'))
            SELECT NOT EXISTS (
                SELECT 1 FROM required
                WHERE NOT EXISTS (
                    SELECT 1 FROM pragma_table_list(required.table_name) AS t
                    JOIN pragma_table_info(t.name, 'main') AS c
                    WHERE t.schema = 'main' AND t.type = 'table' AND c.name = required.column_name
                )
            );
            """;
        return Convert.ToInt64(command.ExecuteScalar()) == 1
            ? CacheSnapshotCheckStatus.Passed
            : CacheSnapshotCheckStatus.UnrecognizedSchema;
    }

    private static string ValidationMessage(CacheSnapshotCheckStatus status) =>
        status == CacheSnapshotCheckStatus.InvalidDatabase
            ? "SQLite integrity check failed."
            : "The snapshot is not a PhotoLibrarian cache database.";

    private static string ConnectionString(string path, SqliteOpenMode mode) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false
        }.ToString();

    private static bool IsStorageFailure(Exception exception) =>
        exception is SqliteException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private const int FileStandardInfoClass = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileStandardInfo info, int bufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern int GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path,
        int pathCapacity, uint flags);
}

public enum CacheSnapshotCheckStatus
{
    Passed,
    Cancelled,
    LocalFileRequired,
    Unfinished,
    NotStandalone,
    InvalidDatabase,
    UnrecognizedSchema,
    Failed
}

public sealed record CacheSnapshotCheckResult(CacheSnapshotCheckStatus Status, string? Message = null);

public enum CacheSnapshotStatus
{
    Success,
    Cancelled,
    DestinationExists,
    InvalidSnapshot,
    Failed
}

public sealed record CacheSnapshotResult(
    CacheSnapshotStatus Status,
    string? CreatedPath = null,
    string? Message = null);
