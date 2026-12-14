// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.Data.Sqlite;
using PhotoLibrarian.Core.Models;
using System.Globalization;

namespace PhotoLibrarian.Core.Data;

/// <summary>
/// Repository for image CRUD operations against the SQLite cache.
/// </summary>
public sealed partial class ImageRepository
{
    private readonly CacheDatabase _db;

    public ImageRepository(CacheDatabase db)
    {
        _db = db;
    }

    public async Task<long> UpsertImageAsync(ImageEntry image)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO images (file_path, file_name, file_hash, file_size, width, height,
                                date_taken, date_modified, camera_make, camera_model, lens_model,
                                focal_length, aperture, exposure_time, iso, gps_latitude, gps_longitude,
                                place_name, rating, color_label, orientation, media_type, video_duration, is_flagged, caption, title,
                                search_metadata_indexed, source_identity, metadata_stamp, metadata_hash,
                                has_pending_edit_recipe, recipe_stamp)
            VALUES ($path, $name, $hash, $size, $w, $h, $taken, $modified,
                    $make, $model, $lens, $focal, $aperture, $exposure, $iso,
                    $lat, $lon, $place, $rating, $colorLabel, $orient, $mediatype, $duration, $flagged, $caption, $title,
                    1, $sourceIdentity, $metadataStamp, $metadataHash,
                    $hasPendingEditRecipe, $recipeStamp)
            ON CONFLICT(file_path) DO UPDATE SET
                file_name=excluded.file_name, caption=excluded.caption, title=excluded.title,
                search_metadata_indexed=1,
                file_hash=excluded.file_hash, file_size=excluded.file_size,
                width=excluded.width, height=excluded.height,
                date_taken=excluded.date_taken, date_modified=excluded.date_modified,
                camera_make=excluded.camera_make, camera_model=excluded.camera_model,
                lens_model=excluded.lens_model, focal_length=excluded.focal_length,
                aperture=excluded.aperture, exposure_time=excluded.exposure_time,
                iso=excluded.iso, gps_latitude=excluded.gps_latitude,
                gps_longitude=excluded.gps_longitude, place_name=excluded.place_name, rating=excluded.rating,
                color_label=excluded.color_label,
                orientation=excluded.orientation, media_type=excluded.media_type,
                video_duration=excluded.video_duration,
                source_identity=excluded.source_identity,
                metadata_stamp=excluded.metadata_stamp, metadata_hash=excluded.metadata_hash,
                has_pending_edit_recipe=excluded.has_pending_edit_recipe,
                recipe_stamp=excluded.recipe_stamp,
                face_scan_version=CASE
                    WHEN (excluded.source_identity IS NOT NULL AND
                          images.source_identity IS NOT excluded.source_identity)
                      OR (excluded.source_identity IS NULL AND
                          (images.file_size <> excluded.file_size OR images.date_modified <> excluded.date_modified))
                    THEN NULL
                    ELSE images.face_scan_version
                END,
                auto_tag_scan_version=CASE
                    WHEN (excluded.source_identity IS NOT NULL AND
                          images.source_identity IS NOT excluded.source_identity)
                      OR (excluded.source_identity IS NULL AND
                          (images.file_size <> excluded.file_size OR images.date_modified <> excluded.date_modified))
                    THEN NULL
                    ELSE images.auto_tag_scan_version
                END
            RETURNING id;
            """;
        // Note: is_flagged is deliberately absent from the DO UPDATE SET. Flags can live in an XMP
        // sidecar the indexer doesn't read (RAW), so a re-scan must never clear an existing flag.

        cmd.Parameters.AddWithValue("$path", image.FilePath);
        cmd.Parameters.AddWithValue("$name", image.FileName);
        cmd.Parameters.AddWithValue("$hash", (object?)image.FileHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sourceIdentity", (object?)image.SourceIdentity ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$metadataStamp", (object?)image.MetadataStamp ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$metadataHash", (object?)image.MetadataHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$hasPendingEditRecipe", image.HasPendingEditRecipe.HasValue
            ? (image.HasPendingEditRecipe.Value ? 1 : 0)
            : DBNull.Value);
        cmd.Parameters.AddWithValue("$recipeStamp", (object?)image.RecipeStamp ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$size", image.FileSize);
        cmd.Parameters.AddWithValue("$w", image.Width);
        cmd.Parameters.AddWithValue("$h", image.Height);
        cmd.Parameters.AddWithValue("$taken", (object?)image.DateTaken?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$modified", image.DateModified.ToString("O"));
        cmd.Parameters.AddWithValue("$make", (object?)image.CameraMake ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$model", (object?)image.CameraModel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lens", (object?)image.LensModel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$focal", (object?)image.FocalLength ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$aperture", (object?)image.Aperture ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$exposure", (object?)image.ExposureTime ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$iso", (object?)image.Iso ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lat", (object?)image.GpsLatitude ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lon", (object?)image.GpsLongitude ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$place", (object?)image.PlaceName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rating", (object?)image.Rating ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$colorLabel", (object?)image.ColorLabel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$orient", image.Orientation);
        cmd.Parameters.AddWithValue("$mediatype", (int)image.MediaType);
        cmd.Parameters.AddWithValue("$duration", (object?)image.VideoDuration ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$flagged", image.IsFlagged ? 1 : 0);
        cmd.Parameters.AddWithValue("$caption", (object?)image.Caption ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$title", (object?)image.Title ?? DBNull.Value);

        var result = await cmd.ExecuteScalarAsync();
        return (long)result!;
    }

    public async Task<ImageEntry?> GetByPathAsync(string filePath)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM images WHERE file_path = $path";
        cmd.Parameters.AddWithValue("$path", filePath);

        using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;

        return ReadImageEntry(reader);
    }

    public async Task<List<ImageEntry>> GetAllAsync(
        string? orderBy = "date_taken",
        bool descending = true,
        CancellationToken cancellationToken = default,
        bool watchedOnly = false)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        var dir = descending ? "DESC" : "ASC";
        var validColumns = new HashSet<string> { "date_taken", "file_name", "date_modified", "rating", "file_size" };
        var col = validColumns.Contains(orderBy ?? "") ? orderBy : "date_taken";
        var table = watchedOnly ? "watched_images" : "images";
        cmd.CommandText = $"SELECT * FROM {table} ORDER BY {col} {dir}";

        var results = new List<ImageEntry>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var ordinals = ImageEntryOrdinals.Create(reader);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(ReadImageEntry(reader, ordinals));
        }
        return results;
    }

    public async Task<List<ImageEntry>> GetNearbyBurstAsync(ImageEntry basis,
        TimeSpan timeRadius, CancellationToken token = default)
    {
        if (timeRadius <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeRadius));
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        // No LIMIT: stream all indexed stills in the time window, including filtered-out photos.
        // Without capture time, restrict the fallback to the same folder and file modification time.
        string column = basis.DateTaken.HasValue ? "date_taken" : "date_modified";
        DateTime time = basis.DateTaken ?? basis.DateModified;
        cmd.CommandText = $"SELECT * FROM images WHERE id != $id AND media_type = 0 " +
            $"AND {column} >= $start AND {column} <= $end ORDER BY {column}";
        cmd.Parameters.AddWithValue("$id", basis.Id);
        cmd.Parameters.AddWithValue("$start", time.Subtract(timeRadius).ToString("O"));
        cmd.Parameters.AddWithValue("$end", time.Add(timeRadius).ToString("O"));
        var results = new List<ImageEntry>();
        using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var image = ReadImageEntry(reader);
            if (basis.DateTaken.HasValue || string.Equals(Path.GetDirectoryName(image.FilePath),
                Path.GetDirectoryName(basis.FilePath), StringComparison.OrdinalIgnoreCase))
                results.Add(image);
        }
        return results.OrderBy(image => Math.Abs(((image.DateTaken ?? image.DateModified) - time).Ticks)).ToList();
    }

    public async Task<List<ImageEntry>> GetFilteredAsync(
        bool tagRootSelected,
        List<string>? tagFilters,
        string? orderBy = "date_taken",
        bool descending = true)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        var dir = descending ? "DESC" : "ASC";
        var validColumns = new HashSet<string> { "date_taken", "file_name", "date_modified", "rating", "file_size" };
        var col = validColumns.Contains(orderBy ?? "") ? orderBy : "date_taken";

        // Build WHERE clause for tag filtering
        if (tagRootSelected || (tagFilters is not null && tagFilters.Count > 0))
        {
            if (tagRootSelected)
            {
                // Show all images that have ANY tag
                cmd.CommandText = $@"
                    SELECT DISTINCT i.* FROM images i
                    INNER JOIN tags t ON i.id = t.image_id
                    ORDER BY i.{col} {dir}";
            }
            else
            {
                // Show images that have any of the selected tags (OR logic)
                // Match derived ancestors without treating them as portable keywords.
                var conditions = new List<string>();
                for (int i = 0; i < tagFilters!.Count; i++)
                {
                    conditions.Add($"t.tag = $tag{i}");
                    cmd.Parameters.AddWithValue($"$tag{i}", tagFilters[i]);
                }

                var whereClause = string.Join(" OR ", conditions);
                cmd.CommandText = $@"
                    SELECT DISTINCT i.* FROM images i
                    INNER JOIN tag_hierarchy t ON i.id = t.image_id
                    WHERE {whereClause}
                    ORDER BY i.{col} {dir}";
            }
        }
        else
        {
            // No tag filtering
            cmd.CommandText = $"SELECT * FROM images ORDER BY {col} {dir}";
        }

        var results = new List<ImageEntry>();
        using var reader = await cmd.ExecuteReaderAsync();
        var ordinals = ImageEntryOrdinals.Create(reader);
        while (await reader.ReadAsync())
        {
            results.Add(ReadImageEntry(reader, ordinals));
        }
        return results;
    }

    public async Task<int> GetCountAsync(bool watchedOnly = false)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = watchedOnly
            ? "SELECT COUNT(*) FROM watched_images"
            : "SELECT COUNT(*) FROM images";
        var result = await cmd.ExecuteScalarAsync();
        return Convert.ToInt32(result);
    }

    public async Task DeleteByPathAsync(string filePath)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM images WHERE file_path = $path";
        cmd.Parameters.AddWithValue("$path", filePath);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<int> DeleteByPathIfNoPendingExportAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM images
            WHERE file_path = $path
              AND face_metadata_export_required = 0
            """;
        cmd.Parameters.AddWithValue("$path", filePath);
        return await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> DeleteByDirectoryPrefixIfNoPendingExportAsync(
        string directoryPath,
        CancellationToken cancellationToken = default)
    {
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        if (!Path.EndsInDirectorySeparator(prefix))
            prefix += Path.DirectorySeparatorChar;

        using var conn = _db.CreateConnection();
        using var transaction = conn.BeginTransaction();
        var idsToDelete = new List<long>();
        using (var select = conn.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT id, file_path FROM images WHERE face_metadata_export_required = 0";
            using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var path = reader.GetString(1);
                if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    idsToDelete.Add(reader.GetInt64(0));
            }
        }

        if (idsToDelete.Count == 0)
            return 0;

        var removed = 0;
        using (var delete = conn.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM images WHERE id = $id AND face_metadata_export_required = 0";
            var idParam = delete.CreateParameter();
            idParam.ParameterName = "$id";
            delete.Parameters.Add(idParam);
            foreach (var id in idsToDelete)
            {
                cancellationToken.ThrowIfCancellationRequested();
                idParam.Value = id;
                removed += await delete.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return removed;
    }

    public async Task<bool> TryRelocateAsync(
        long imageId,
        string newFilePath,
        long fileSize,
        DateTime lastWriteTimeUtc,
        string? sidecarPath,
        long? sidecarSize,
        DateTime? sidecarModifiedUtc,
        CancellationToken cancellationToken = default)
    {
        using var conn = _db.CreateConnection();
        using var transaction = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            UPDATE images
            SET file_path = $path,
                file_name = $name,
                file_size = $size,
                date_modified = $modified,
                face_sidecar_path = $sidecar_path,
                face_sidecar_size = $sidecar_size,
                face_sidecar_modified = $sidecar_modified
            WHERE id = $id
              AND NOT EXISTS (
                  SELECT 1 FROM images WHERE file_path = $path
              )
            RETURNING id
            """;
        cmd.Parameters.AddWithValue("$id", imageId);
        cmd.Parameters.AddWithValue("$path", newFilePath);
        cmd.Parameters.AddWithValue("$name", Path.GetFileName(newFilePath));
        cmd.Parameters.AddWithValue("$size", fileSize);
        cmd.Parameters.AddWithValue("$modified", lastWriteTimeUtc.ToString("O"));
        cmd.Parameters.AddWithValue(
            "$sidecar_path",
            (object?)sidecarPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue(
            "$sidecar_size",
            (object?)sidecarSize ?? DBNull.Value);
        cmd.Parameters.AddWithValue(
            "$sidecar_modified",
            (object?)sidecarModifiedUtc?.ToString("O") ?? DBNull.Value);

        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        if (result is null)
        {
            transaction.Rollback();
            return false;
        }

        using var hashCommand = conn.CreateCommand();
        hashCommand.Transaction = transaction;
        hashCommand.CommandText = """
            UPDATE duplicate_hash_cache
            SET file_size = $size, modified_ticks = $ticks
            WHERE image_id = $id
            """;
        hashCommand.Parameters.AddWithValue("$id", imageId);
        hashCommand.Parameters.AddWithValue("$size", fileSize);
        hashCommand.Parameters.AddWithValue("$ticks", lastWriteTimeUtc.Ticks);
        await hashCommand.ExecuteNonQueryAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task UpdateRatingAsync(long imageId, int? rating)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE images SET rating = $rating WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", imageId);
        cmd.Parameters.AddWithValue("$rating", (object?)rating ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Sets or clears the user flag on a single image.</summary>
    public async Task UpdateFlagAsync(long imageId, bool isFlagged)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE images SET is_flagged = $flagged WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", imageId);
        cmd.Parameters.AddWithValue("$flagged", isFlagged ? 1 : 0);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Number of images currently flagged — drives the "Flagged" node's count.</summary>
    public async Task<int> GetFlaggedCountAsync(bool watchedOnly = false)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = watchedOnly
            ? "SELECT COUNT(*) FROM watched_images WHERE is_flagged = 1"
            : "SELECT COUNT(*) FROM images WHERE is_flagged = 1";
        var result = await cmd.ExecuteScalarAsync();
        return Convert.ToInt32(result);
    }

    public async Task<Dictionary<string, int>> GetColorLabelCountsAsync(bool watchedOnly = false)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = watchedOnly
            ? "SELECT color_label, COUNT(*) FROM watched_images WHERE color_label IS NOT NULL GROUP BY color_label COLLATE NOCASE"
            : "SELECT color_label, COUNT(*) FROM images WHERE color_label IS NOT NULL GROUP BY color_label COLLATE NOCASE";
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            counts[reader.GetString(0)] = reader.GetInt32(1);
        return counts;
    }

    public async Task UpdateDateTakenAsync(long imageId, DateTime? dateTaken)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE images SET date_taken = $taken WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", imageId);
        cmd.Parameters.AddWithValue("$taken", (object?)dateTaken?.ToString("O") ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpdateGpsCoordinatesAsync(
        long imageId,
        double latitude,
        double longitude,
        long fileSize,
        DateTime dateModified)
    {
        using var conn = _db.CreateConnection();
        using var transaction = conn.BeginTransaction();

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = """
                UPDATE images
                SET gps_latitude = $latitude,
                    gps_longitude = $longitude,
                    file_size = $size,
                    date_modified = $modified
                WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$id", imageId);
            cmd.Parameters.AddWithValue("$latitude", latitude);
            cmd.Parameters.AddWithValue("$longitude", longitude);
            cmd.Parameters.AddWithValue("$size", fileSize);
            cmd.Parameters.AddWithValue("$modified", dateModified.ToString("O"));
            await cmd.ExecuteNonQueryAsync();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = """
                UPDATE duplicate_hash_cache
                SET file_size = $size, modified_ticks = $ticks
                WHERE image_id = $id
                """;
            cmd.Parameters.AddWithValue("$id", imageId);
            cmd.Parameters.AddWithValue("$size", fileSize);
            cmd.Parameters.AddWithValue("$ticks", dateModified.ToUniversalTime().Ticks);
            await cmd.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    public async Task UpdateOrientationAsync(long imageId, int orientation)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE images SET orientation = $orient WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", imageId);
        cmd.Parameters.AddWithValue("$orient", orientation);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpdateDimensionsAsync(
        long imageId,
        int width,
        int height,
        long fileSize,
        DateTime dateModified,
        bool invalidateFaceScan = true)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE images
            SET width = $w,
                height = $h,
                file_size = $size,
                date_modified = $dateModified,
                orientation = 1,
                has_pending_edit_recipe = NULL,
                recipe_stamp = NULL,
                face_scan_version = CASE WHEN $invalidateFaceScan THEN NULL ELSE face_scan_version END,
                auto_tag_scan_version = NULL
            WHERE id = $id
            """;
        cmd.Parameters.AddWithValue("$id", imageId);
        cmd.Parameters.AddWithValue("$w", width);
        cmd.Parameters.AddWithValue("$h", height);
        cmd.Parameters.AddWithValue("$size", fileSize);
        cmd.Parameters.AddWithValue("$dateModified", dateModified.ToString("O"));
        cmd.Parameters.AddWithValue("$invalidateFaceScan", invalidateFaceScan);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpdatePathAsync(long imageId, string newPath, string? sidecarPath)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE images SET file_path = $path, file_name = $name, face_sidecar_path = $sidecar, has_pending_edit_recipe = NULL, recipe_stamp = NULL WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", imageId);
        cmd.Parameters.AddWithValue("$path", newPath);
        cmd.Parameters.AddWithValue("$name", System.IO.Path.GetFileName(newPath));
        cmd.Parameters.AddWithValue("$sidecar", (object?)sidecarPath ?? DBNull.Value);
        if (await cmd.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException("The photo is no longer in the library.");
    }

    public async Task UpdateRecipeCacheBatchAsync(
        IReadOnlyList<(long ImageId, bool HasPendingRecipe, string RecipeStamp)> updates,
        CancellationToken cancellationToken = default)
    {
        if (updates.Count == 0) return;
        using var conn = _db.CreateConnection();
        using var transaction = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            UPDATE images
            SET has_pending_edit_recipe = $hasRecipe,
                recipe_stamp = $stamp
            WHERE id = $id
            """;
        var idParam = cmd.CreateParameter();
        idParam.ParameterName = "$id";
        var hasRecipeParam = cmd.CreateParameter();
        hasRecipeParam.ParameterName = "$hasRecipe";
        var stampParam = cmd.CreateParameter();
        stampParam.ParameterName = "$stamp";
        cmd.Parameters.Add(idParam);
        cmd.Parameters.Add(hasRecipeParam);
        cmd.Parameters.Add(stampParam);

        foreach (var (imageId, hasPendingRecipe, recipeStamp) in updates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            idParam.Value = imageId;
            hasRecipeParam.Value = hasPendingRecipe ? 1 : 0;
            stampParam.Value = recipeStamp;
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task UpdateCaptionAsync(long imageId, string? caption)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE images SET caption = $caption WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", imageId);
        cmd.Parameters.AddWithValue("$caption", (object?)caption ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task UpdatePlaceNameAsync(long imageId, string placeName)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE images SET place_name = $place WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", imageId);
        cmd.Parameters.AddWithValue("$place", placeName);
        await cmd.ExecuteNonQueryAsync();
    }

    internal readonly struct ImageEntryOrdinals
    {
        public readonly int Id, FilePath, FileName, Caption, Title, SearchMetadataIndexed,
            FileHash, FileSize, SourceIdentity, MetadataStamp, MetadataHash,
            HasPendingEditRecipe, RecipeStamp, Width, Height, DateTaken, DateModified, DateIndexed,
            FaceScanVersion, AutoTagScanVersion, FaceMetadataImported,
            FaceSidecarPath, FaceSidecarSize, FaceSidecarModified, FaceMetadataExportRequired,
            CameraMake, CameraModel, LensModel, FocalLength, Aperture, ExposureTime, Iso,
            GpsLatitude, GpsLongitude, PlaceName, Rating, ColorLabel, Orientation,
            MediaType, VideoDuration, IsFlagged;

        private ImageEntryOrdinals(Dictionary<string, int> map)
        {
            int Get(string name) => map.TryGetValue(name, out var ordinal) ? ordinal : -1;
            Id = Get("id");
            FilePath = Get("file_path");
            FileName = Get("file_name");
            Caption = Get("caption");
            Title = Get("title");
            SearchMetadataIndexed = Get("search_metadata_indexed");
            FileHash = Get("file_hash");
            FileSize = Get("file_size");
            SourceIdentity = Get("source_identity");
            MetadataStamp = Get("metadata_stamp");
            MetadataHash = Get("metadata_hash");
            HasPendingEditRecipe = Get("has_pending_edit_recipe");
            RecipeStamp = Get("recipe_stamp");
            Width = Get("width");
            Height = Get("height");
            DateTaken = Get("date_taken");
            DateModified = Get("date_modified");
            DateIndexed = Get("date_indexed");
            FaceScanVersion = Get("face_scan_version");
            AutoTagScanVersion = Get("auto_tag_scan_version");
            FaceMetadataImported = Get("face_metadata_imported");
            FaceSidecarPath = Get("face_sidecar_path");
            FaceSidecarSize = Get("face_sidecar_size");
            FaceSidecarModified = Get("face_sidecar_modified");
            FaceMetadataExportRequired = Get("face_metadata_export_required");
            CameraMake = Get("camera_make");
            CameraModel = Get("camera_model");
            LensModel = Get("lens_model");
            FocalLength = Get("focal_length");
            Aperture = Get("aperture");
            ExposureTime = Get("exposure_time");
            Iso = Get("iso");
            GpsLatitude = Get("gps_latitude");
            GpsLongitude = Get("gps_longitude");
            PlaceName = Get("place_name");
            Rating = Get("rating");
            ColorLabel = Get("color_label");
            Orientation = Get("orientation");
            MediaType = Get("media_type");
            VideoDuration = Get("video_duration");
            IsFlagged = Get("is_flagged");
        }

        public static ImageEntryOrdinals Create(SqliteDataReader reader)
        {
            var map = new Dictionary<string, int>(reader.FieldCount, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
                map[reader.GetName(i)] = i;
            return new ImageEntryOrdinals(map);
        }
    }

    internal static ImageEntry ReadImageEntry(SqliteDataReader reader) =>
        ReadImageEntry(reader, ImageEntryOrdinals.Create(reader));

    internal static ImageEntry ReadImageEntry(SqliteDataReader reader, in ImageEntryOrdinals o)
    {
        return new ImageEntry
        {
            Id = reader.GetInt64(o.Id),
            FilePath = reader.GetString(o.FilePath),
            FileName = reader.GetString(o.FileName),
            Caption = ReadNullableString(reader, o.Caption),
            Title = ReadNullableString(reader, o.Title),
            SearchMetadataIndexed = ReadBoolean(reader, o.SearchMetadataIndexed),
            FileHash = ReadNullableString(reader, o.FileHash),
            FileSize = reader.GetInt64(o.FileSize),
            SourceIdentity = ReadNullableString(reader, o.SourceIdentity),
            MetadataStamp = ReadNullableString(reader, o.MetadataStamp),
            MetadataHash = ReadNullableString(reader, o.MetadataHash),
            HasPendingEditRecipe = ReadNullableBoolean(reader, o.HasPendingEditRecipe),
            RecipeStamp = ReadNullableString(reader, o.RecipeStamp),
            Width = reader.GetInt32(o.Width),
            Height = reader.GetInt32(o.Height),
            DateTaken = ReadNullableDateTime(reader, o.DateTaken),
            DateModified = ParseStoredDateTime(reader.GetString(o.DateModified)),
            DateIndexed = ParseStoredDateTime(reader.GetString(o.DateIndexed)),
            FaceScanVersion = ReadNullableString(reader, o.FaceScanVersion),
            AutoTagScanVersion = ReadNullableString(reader, o.AutoTagScanVersion),
            FaceMetadataImported = ReadBoolean(reader, o.FaceMetadataImported),
            FaceSidecarPath = ReadNullableString(reader, o.FaceSidecarPath),
            FaceSidecarSize = ReadNullableInt64(reader, o.FaceSidecarSize),
            FaceSidecarModified = ReadNullableDateTime(reader, o.FaceSidecarModified),
            FaceMetadataExportRequired = ReadBoolean(reader, o.FaceMetadataExportRequired),
            CameraMake = ReadNullableString(reader, o.CameraMake),
            CameraModel = ReadNullableString(reader, o.CameraModel),
            LensModel = ReadNullableString(reader, o.LensModel),
            FocalLength = ReadNullableDouble(reader, o.FocalLength),
            Aperture = ReadNullableDouble(reader, o.Aperture),
            ExposureTime = ReadNullableString(reader, o.ExposureTime),
            Iso = ReadNullableInt32(reader, o.Iso),
            GpsLatitude = ReadNullableDouble(reader, o.GpsLatitude),
            GpsLongitude = ReadNullableDouble(reader, o.GpsLongitude),
            PlaceName = ReadNullableString(reader, o.PlaceName),
            Rating = ReadNullableInt32(reader, o.Rating),
            ColorLabel = ReadNullableString(reader, o.ColorLabel),
            Orientation = reader.GetInt32(o.Orientation),
            MediaType = (MediaType)reader.GetInt32(o.MediaType),
            VideoDuration = ReadNullableDouble(reader, o.VideoDuration),
            IsFlagged = ReadBoolean(reader, o.IsFlagged)
        };
    }

    private static bool ReadBoolean(SqliteDataReader reader, int ordinal) =>
        ordinal >= 0 && !reader.IsDBNull(ordinal) && reader.GetInt32(ordinal) != 0;

    private static bool? ReadNullableBoolean(SqliteDataReader reader, int ordinal) =>
        ordinal < 0 || reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal) != 0;

    private static int? ReadNullableInt32(SqliteDataReader reader, int ordinal) =>
        ordinal < 0 || reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

    private static long? ReadNullableInt64(SqliteDataReader reader, int ordinal) =>
        ordinal < 0 || reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);

    private static double? ReadNullableDouble(SqliteDataReader reader, int ordinal) =>
        ordinal < 0 || reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);

    private static DateTime? ReadNullableDateTime(SqliteDataReader reader, int ordinal)
    {
        var value = ReadNullableString(reader, ordinal);
        return value is null ? null : ParseStoredDateTime(value);
    }

    private static string? ReadNullableString(SqliteDataReader reader, int ordinal) =>
        ordinal < 0 || reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTime ParseStoredDateTime(string value) =>
        DateTime.Parse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);

    public async Task<List<string>> GetImageTagsAsync(long imageId)
    {
        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT tag FROM tags WHERE image_id = $id";
        cmd.Parameters.AddWithValue("$id", imageId);

        var tags = new List<string>();
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            tags.Add(reader.GetString(0));
        }
        return tags;
    }

    public async Task<Dictionary<long, List<string>>> GetImageTagsForMultipleAsync(List<long> imageIds)
    {
        var result = new Dictionary<long, List<string>>();
        
        if (imageIds.Count == 0)
            return result;

        using var conn = _db.CreateConnection();
        using var cmd = conn.CreateCommand();
        
        // Build query with IN clause
        var placeholders = string.Join(",", imageIds.Select((_, i) => $"$id{i}"));
        cmd.CommandText = $"SELECT image_id, tag FROM tags WHERE image_id IN ({placeholders})";
        
        for (int i = 0; i < imageIds.Count; i++)
        {
            cmd.Parameters.AddWithValue($"$id{i}", imageIds[i]);
        }

        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var imageId = reader.GetInt64(0);
            var tag = reader.GetString(1);
            
            if (!result.ContainsKey(imageId))
                result[imageId] = new List<string>();
            
            result[imageId].Add(tag);
        }
        
        return result;
    }
}
