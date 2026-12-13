// Copyright (c) Duncan Lawler. All Rights Reserved.
namespace PhotoLibrarian.Core.Models;

/// <summary>
/// Represents a cached image in the library.
/// </summary>
public sealed class ImageEntry
{
    public long Id { get; set; }
    public required string FilePath { get; set; }
    public required string FileName { get; set; }
    public string? FileHash { get; set; }
    public string? SourceIdentity { get; set; }
    public string? MetadataStamp { get; set; }
    public string? MetadataHash { get; set; }
    public bool? HasPendingEditRecipe { get; set; }
    public string? RecipeStamp { get; set; }
    public string? Caption { get; set; }
    public string? Title { get; set; }
    public bool SearchMetadataIndexed { get; set; }
    public long FileSize { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public DateTime? DateTaken { get; set; }
    public DateTime DateModified { get; set; }
    public DateTime DateIndexed { get; set; }
    public string? FaceScanVersion { get; set; }
    public string? AutoTagScanVersion { get; set; }
    public bool FaceMetadataImported { get; set; }
    public string? FaceSidecarPath { get; set; }
    public long? FaceSidecarSize { get; set; }
    public DateTime? FaceSidecarModified { get; set; }
    public bool FaceMetadataExportRequired { get; set; }

    // EXIF metadata
    public string? CameraMake { get; set; }
    public string? CameraModel { get; set; }
    public string? LensModel { get; set; }
    public double? FocalLength { get; set; }
    public double? Aperture { get; set; }
    public string? ExposureTime { get; set; }
    public int? Iso { get; set; }
    public double? GpsLatitude { get; set; }
    public double? GpsLongitude { get; set; }
    // IPTC/XMP label only; this is not reverse-geocoded.
    public string? PlaceName { get; set; }
    public int? Rating { get; set; }
    public string? ColorLabel { get; set; }
    public int Orientation { get; set; } = 1;

    /// <summary>
    /// User "flag" marker for building a quick working set (mirrors Photo Gallery's Flag toggle).
    /// Persisted in the cache DB and, where the format allows, in the file's XMP.
    /// </summary>
    public bool IsFlagged { get; set; }

    // Media type
    public MediaType MediaType { get; set; } = MediaType.Image;
    public double? VideoDuration { get; set; }
}

public enum MediaType
{
    Image,
    Video
}
