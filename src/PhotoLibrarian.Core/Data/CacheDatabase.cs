// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.Data.Sqlite;
using PhotoLibrarian.Core.Services;

namespace PhotoLibrarian.Core.Data;

/// <summary>
/// Manages the SQLite index/cache. Authoritative library information belongs in
/// the media and associated metadata, not here. Unique user decisions must be
/// persisted by their writers before updating this cache.
/// </summary>
public sealed class CacheDatabase : IDisposable
{
    private readonly string _connectionString;
    private SqliteConnection? _initConnection;

    public CacheDatabase(string databasePath)
    {
        // Ensure parent directory exists
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
    }

    public async Task InitializeAsync()
    {
        // Keep one connection open to hold the shared cache alive
        _initConnection = new SqliteConnection(_connectionString);
        await _initConnection.OpenAsync();
        RegisterFunctions(_initConnection);

        // WAL mode for concurrent reads during writes
        await ExecutePragmaAsync(_initConnection, "PRAGMA journal_mode=WAL;");
        // 64KB page size for better BLOB performance
        await ExecutePragmaAsync(_initConnection, "PRAGMA page_size=65536;");
        // Performance tuning
        await ExecutePragmaAsync(_initConnection, "PRAGMA synchronous=NORMAL;");
        await ExecutePragmaAsync(_initConnection, "PRAGMA temp_store=MEMORY;");
        await ExecutePragmaAsync(_initConnection, "PRAGMA mmap_size=268435456;"); // 256MB memory map
        await ExecutePragmaAsync(_initConnection, "PRAGMA foreign_keys=ON;");

        await CreateTablesAsync(_initConnection);
    }

    private static async Task CreateTablesAsync(SqliteConnection conn)
    {
        const string schema = """
            CREATE TABLE IF NOT EXISTS watched_folders (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                path        TEXT    NOT NULL UNIQUE,
                include_sub INTEGER NOT NULL DEFAULT 1,
                date_added  TEXT    NOT NULL DEFAULT (datetime('now')),
                last_scanned TEXT
            );

            CREATE TABLE IF NOT EXISTS images (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                file_path       TEXT    NOT NULL UNIQUE,
                file_name       TEXT    NOT NULL,
                file_hash       TEXT,
                file_size       INTEGER NOT NULL DEFAULT 0,
                width           INTEGER NOT NULL DEFAULT 0,
                height          INTEGER NOT NULL DEFAULT 0,
                date_taken      TEXT,
                date_modified   TEXT    NOT NULL,
                date_indexed    TEXT    NOT NULL DEFAULT (datetime('now')),
                camera_make     TEXT,
                camera_model    TEXT,
                lens_model      TEXT,
                focal_length    REAL,
                aperture        REAL,
                exposure_time   TEXT,
                iso             INTEGER,
                gps_latitude    REAL,
                gps_longitude   REAL,
                place_name      TEXT,
                rating          INTEGER,
                color_label     TEXT,
                orientation     INTEGER NOT NULL DEFAULT 1,
                media_type      INTEGER NOT NULL DEFAULT 0,
                video_duration  REAL,
                is_flagged      INTEGER NOT NULL DEFAULT 0,
                face_scan_version TEXT,
                auto_tag_scan_version TEXT,
                face_metadata_imported INTEGER NOT NULL DEFAULT 0,
                face_sidecar_path TEXT,
                face_sidecar_size INTEGER,
                face_sidecar_modified TEXT,
                face_metadata_export_required INTEGER NOT NULL DEFAULT 0
            );

            CREATE VIEW IF NOT EXISTS watched_images AS
                SELECT i.* FROM images i
                WHERE EXISTS (
                    SELECT 1 FROM watched_folders w
                    WHERE is_watched_file(i.file_path, w.path, w.include_sub)
                );

            -- Note: thumbnails table removed - we now use Windows thumbnail cache instead
            -- This eliminates storage duplication and leverages OS-level optimization

            CREATE TABLE IF NOT EXISTS duplicate_hash_cache (
                image_id INTEGER PRIMARY KEY,
                file_size INTEGER NOT NULL,
                modified_ticks INTEGER NOT NULL,
                sha256 TEXT,
                perceptual_hash TEXT,
                hash_version INTEGER NOT NULL,
                FOREIGN KEY (image_id) REFERENCES images(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS photo_version_family_index (
                image_id INTEGER PRIMARY KEY,
                generation TEXT NOT NULL,
                status INTEGER NOT NULL,
                message TEXT,
                source_id TEXT,
                document_revision TEXT,
                input_identity TEXT,
                metadata_hash TEXT,
                FOREIGN KEY (image_id) REFERENCES images(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS photo_version_index (
                image_id INTEGER NOT NULL,
                variant_id TEXT NOT NULL,
                name TEXT NOT NULL,
                is_main INTEGER NOT NULL,
                position INTEGER NOT NULL,
                status INTEGER NOT NULL,
                PRIMARY KEY (image_id, variant_id),
                FOREIGN KEY (image_id) REFERENCES photo_version_family_index(image_id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS tags (
                image_id    INTEGER NOT NULL,
                tag         TEXT    NOT NULL,
                source      INTEGER NOT NULL DEFAULT 0,
                confidence  REAL    NOT NULL DEFAULT 1.0,
                PRIMARY KEY (image_id, tag),
                FOREIGN KEY (image_id) REFERENCES images(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS persons (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                name        TEXT    NOT NULL,
                thumbnail   BLOB,
                face_count  INTEGER NOT NULL DEFAULT 0,
                suggestions_hidden INTEGER NOT NULL DEFAULT 0,
                representative_face_region_id INTEGER
            );

            CREATE TABLE IF NOT EXISTS face_regions (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                image_id    INTEGER NOT NULL,
                x           REAL    NOT NULL,
                y           REAL    NOT NULL,
                width       REAL    NOT NULL,
                height      REAL    NOT NULL,
                person_name TEXT,
                person_id   INTEGER,
                embedding   BLOB,
                confidence  REAL    NOT NULL DEFAULT 0.0,
                metadata_managed INTEGER NOT NULL DEFAULT 0,
                FOREIGN KEY (image_id) REFERENCES images(id) ON DELETE CASCADE,
                FOREIGN KEY (person_id) REFERENCES persons(id) ON DELETE SET NULL
            );

            CREATE TABLE IF NOT EXISTS face_rejections (
                face_region_id INTEGER NOT NULL,
                person_id      INTEGER NOT NULL,
                PRIMARY KEY (face_region_id, person_id),
                FOREIGN KEY (face_region_id) REFERENCES face_regions(id) ON DELETE CASCADE,
                FOREIGN KEY (person_id) REFERENCES persons(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS hidden_face_suggestions (
                face_region_id INTEGER PRIMARY KEY,
                FOREIGN KEY (face_region_id) REFERENCES face_regions(id) ON DELETE CASCADE
            );

            -- Indexes for common queries
            CREATE INDEX IF NOT EXISTS idx_images_file_path ON images(file_path);
            CREATE INDEX IF NOT EXISTS idx_images_date_taken ON images(date_taken);
            CREATE INDEX IF NOT EXISTS idx_images_file_hash ON images(file_hash);
            CREATE INDEX IF NOT EXISTS idx_tags_tag ON tags(tag);
            CREATE INDEX IF NOT EXISTS idx_tags_image_id ON tags(image_id);
            CREATE INDEX IF NOT EXISTS idx_face_regions_image_id ON face_regions(image_id);
            CREATE INDEX IF NOT EXISTS idx_face_regions_person_id ON face_regions(person_id);
            CREATE INDEX IF NOT EXISTS idx_face_rejections_person_id ON face_rejections(person_id);
            """;

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = schema;
            await cmd.ExecuteNonQueryAsync();
        }

        await MigrateAsync(conn);
        await InitializeTagHierarchyAsync(conn);
        await ImageSearchRepository.InitializeAsync(conn);
    }

    private static async Task InitializeTagHierarchyAsync(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(*) FROM sqlite_master
            WHERE name = 'tag_path_memberships' AND type = 'table'
            """;
        var needsBackfill = Convert.ToInt64(await command.ExecuteScalarAsync()) == 0;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS tag_path_memberships (
                image_id INTEGER NOT NULL,
                explicit_tag TEXT NOT NULL,
                tag TEXT NOT NULL,
                PRIMARY KEY (image_id, explicit_tag, tag),
                FOREIGN KEY (image_id) REFERENCES images(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_tag_paths_tag_image
                ON tag_path_memberships(tag, image_id);
            CREATE VIEW IF NOT EXISTS tag_hierarchy AS
                SELECT DISTINCT image_id, tag FROM tag_path_memberships;
            CREATE TRIGGER IF NOT EXISTS tag_paths_delete AFTER DELETE ON tags BEGIN
                DELETE FROM tag_path_memberships
                WHERE image_id = OLD.image_id AND explicit_tag = OLD.tag;
            END;
            """;
        await command.ExecuteNonQueryAsync();

        foreach (var operation in new[] { "INSERT", "UPDATE" })
        {
            var eventClause = operation == "UPDATE" ? "UPDATE OF image_id, tag" : operation;
            var removeOld = operation == "UPDATE"
                ? "DELETE FROM tag_path_memberships WHERE image_id = OLD.image_id AND explicit_tag = OLD.tag;"
                : "";
            command.CommandText = $"""
                CREATE TRIGGER IF NOT EXISTS tag_paths_{operation}
                AFTER {eventClause} ON tags BEGIN
                    {removeOld}
                    {CreateTagPathInsertSql("WHERE image_id = NEW.image_id AND tag = NEW.tag")}
                END;
                """;
            await command.ExecuteNonQueryAsync();
        }

        // Old explicit rows are ambiguous: index them without deleting any cached or file values.
        if (needsBackfill)
        {
            command.CommandText = CreateTagPathInsertSql("");
            await command.ExecuteNonQueryAsync();
        }
        transaction.Commit();
    }

    private static string CreateTagPathInsertSql(string scope) => $"""
        INSERT OR IGNORE INTO tag_path_memberships(image_id, explicit_tag, tag)
        SELECT image_id, explicit_tag, tag FROM (
            WITH RECURSIVE paths(image_id, explicit_tag, tag, remaining) AS (
                SELECT image_id, tag, '', tag || '/' FROM tags {scope}
                UNION ALL
                SELECT image_id, explicit_tag,
                    CASE
                        WHEN instr(remaining, '/') = 1 THEN tag
                        WHEN tag = '' THEN substr(remaining, 1, instr(remaining, '/') - 1)
                        ELSE tag || '/' || substr(remaining, 1, instr(remaining, '/') - 1)
                    END,
                    substr(remaining, instr(remaining, '/') + 1)
                FROM paths WHERE remaining != ''
            )
            SELECT image_id, explicit_tag, tag FROM paths WHERE tag != ''
            UNION
            SELECT image_id, tag, tag FROM tags {scope}
        );
        """;

    /// <summary>
    /// Applies additive schema changes to databases created by older versions of the app.
    /// SQLite has no "ADD COLUMN IF NOT EXISTS", so existing columns are probed first.
    /// </summary>
    private static async Task MigrateAsync(SqliteConnection conn)
    {
        await AddColumnIfMissingAsync(conn, "photo_version_family_index", "metadata_hash", "TEXT");
        await AddColumnIfMissingAsync(conn, "images", "caption", "TEXT");
        await AddColumnIfMissingAsync(conn, "images", "title", "TEXT");
        await AddColumnIfMissingAsync(conn, "images", "place_name", "TEXT");
        await AddColumnIfMissingAsync(conn, "images", "search_metadata_indexed", "INTEGER NOT NULL DEFAULT 0");
        await AddColumnIfMissingAsync(conn, "images", "is_flagged", "INTEGER NOT NULL DEFAULT 0");
        if (await AddColumnIfMissingAsync(conn, "images", "color_label", "TEXT"))
        {
            using var backfill = conn.CreateCommand();
            backfill.CommandText = "UPDATE images SET search_metadata_indexed = 0";
            await backfill.ExecuteNonQueryAsync();
        }
        await AddColumnIfMissingAsync(conn, "images", "face_scan_version", "TEXT");
        await AddColumnIfMissingAsync(conn, "images", "auto_tag_scan_version", "TEXT");
        await AddColumnIfMissingAsync(conn, "images", "source_identity", "TEXT");
        await AddColumnIfMissingAsync(conn, "images", "metadata_stamp", "TEXT");
        await AddColumnIfMissingAsync(conn, "images", "metadata_hash", "TEXT");
        await AddColumnIfMissingAsync(conn, "images", "has_pending_edit_recipe", "INTEGER");
        await AddColumnIfMissingAsync(conn, "images", "recipe_stamp", "TEXT");
        await AddColumnIfMissingAsync(
            conn,
            "images",
            "face_metadata_imported",
            "INTEGER NOT NULL DEFAULT 0");
        await AddColumnIfMissingAsync(
            conn,
            "images",
            "face_sidecar_path",
            "TEXT");
        await AddColumnIfMissingAsync(
            conn,
            "images",
            "face_sidecar_size",
            "INTEGER");
        await AddColumnIfMissingAsync(
            conn,
            "images",
            "face_sidecar_modified",
            "TEXT");
        var addedFaceMetadataExportRequired = await AddColumnIfMissingAsync(
            conn,
            "images",
            "face_metadata_export_required",
            "INTEGER NOT NULL DEFAULT 0");
        await AddColumnIfMissingAsync(
            conn,
            "face_regions",
            "metadata_managed",
            "INTEGER NOT NULL DEFAULT 0");
        await AddColumnIfMissingAsync(conn, "persons", "suggestions_hidden", "INTEGER NOT NULL DEFAULT 0");
        await AddColumnIfMissingAsync(conn, "persons", "representative_face_region_id", "INTEGER");

        using var indexCmd = conn.CreateCommand();
        indexCmd.CommandText = (addedFaceMetadataExportRequired
            ? """
              UPDATE images
              SET face_metadata_export_required = 1
              WHERE EXISTS (
                  SELECT 1
                  FROM face_regions
                  WHERE face_regions.image_id = images.id
              );
              """
            : "") + """
            UPDATE persons
            SET representative_face_region_id = NULL
            WHERE representative_face_region_id IS NOT NULL
              AND NOT EXISTS (
                  SELECT 1
                  FROM face_regions
                  WHERE id = persons.representative_face_region_id
              );
            CREATE TRIGGER IF NOT EXISTS clear_deleted_face_representative
            BEFORE DELETE ON face_regions
            BEGIN
                UPDATE persons
                SET representative_face_region_id = NULL
                WHERE representative_face_region_id = OLD.id;
            END;
            CREATE INDEX IF NOT EXISTS idx_images_is_flagged ON images(is_flagged);
            CREATE INDEX IF NOT EXISTS idx_images_face_scan_version ON images(face_scan_version);
            CREATE INDEX IF NOT EXISTS idx_images_auto_tag_scan_version ON images(auto_tag_scan_version);
            """;
        await indexCmd.ExecuteNonQueryAsync();
    }

    private static async Task<bool> AddColumnIfMissingAsync(
        SqliteConnection conn, string table, string column, string definition)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var probe = conn.CreateCommand())
        {
            probe.CommandText = $"PRAGMA table_info({table});";
            using var reader = await probe.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                existing.Add(reader.GetString(reader.GetOrdinal("name")));
            }
        }

        if (existing.Count == 0 || existing.Contains(column)) return false;

        using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        await alter.ExecuteNonQueryAsync();
        return true;
    }

    /// <summary>
    /// Creates and returns a new open connection from the pool.
    /// Callers should dispose the connection when done.
    /// </summary>
    public SqliteConnection CreateConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        RegisterFunctions(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys=ON;";
        cmd.ExecuteNonQuery();
        return conn;
    }

    internal SqliteConnection CreateSnapshotConnection() =>
        new(new SqliteConnectionStringBuilder(_connectionString)
        {
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());

    private static void RegisterFunctions(SqliteConnection connection) =>
        connection.CreateFunction<string, string, bool, bool>(
            "is_watched_file", WatchedFolderScope.ContainsFile, isDeterministic: true);

    /// <summary>
    /// Returns the shared connection for backward compatibility.
    /// Prefer CreateConnection() for thread-safe access.
    /// </summary>
    public SqliteConnection GetConnection()
    {
        if (_initConnection is null || _initConnection.State != System.Data.ConnectionState.Open)
            throw new InvalidOperationException("Database not initialized. Call InitializeAsync first.");
        return _initConnection;
    }

    private static async Task ExecutePragmaAsync(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    public void Dispose()
    {
        _initConnection?.Dispose();
    }
}
