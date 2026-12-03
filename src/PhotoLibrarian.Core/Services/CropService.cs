// Copyright (c) Duncan Lawler. All Rights Reserved.
using Windows.Graphics.Imaging;
using XmpCore;
using XmpCore.Options;

namespace PhotoLibrarian.Core.Services;

public readonly record struct CropResult(
    uint Width,
    uint Height,
    uint SourceWidth,
    uint SourceHeight,
    CropRectangle Bounds,
    string? CopyPath = null)
{
    public CropBlockReason BlockReason { get; init; }
}

public enum CropBlockReason { None, PendingRetouch, PendingSidecarRecipe, SourceReadOnly }

public enum CropWriteMode { Automatic, ReplaceOriginal, CreateCopy }

/// <summary>Crops images in oriented display coordinates and remaps sidecar face metadata.</summary>
public static class CropService
{
    private static readonly HashSet<string> SupportedExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".bmp" };

    public static bool IsSupported(string filePath) =>
        SupportedExtensions.Contains(Path.GetExtension(filePath));

    public static Task<CropResult> CropImageAsync(string filePath, BitmapBounds bounds) =>
        CropImageAsync(filePath, bounds, CropWriteMode.Automatic);

    public static (bool CreateCopy, CropBlockReason BlockReason) CheckSource(
        string filePath, CropWriteMode mode = CropWriteMode.Automatic)
    {
        if (!IsSupported(filePath))
            throw new NotSupportedException($"Crop not supported for {Path.GetExtension(filePath)}");
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));

        var sidecarPath = FaceMetadataStore.GetSidecarPathForImage(filePath);
        var readOnly = new FileInfo(filePath).IsReadOnly ||
            (File.Exists(sidecarPath) && new FileInfo(sidecarPath).IsReadOnly);
        if (mode == CropWriteMode.ReplaceOriginal && readOnly)
            return (false, CropBlockReason.SourceReadOnly);

        var createCopy = mode == CropWriteMode.CreateCopy || readOnly;
        var recipe = ImageEditService.ReadEditParameters(filePath, out var fromSidecar);
        if (recipe.RetouchStrokes.Count > 0)
            return (createCopy, CropBlockReason.PendingRetouch);
        if (createCopy && fromSidecar && recipe.HasAdjustments)
            return (true, CropBlockReason.PendingSidecarRecipe);

        return (createCopy, CropBlockReason.None);
    }

    public static async Task<CropResult> CropImageAsync(
        string filePath, BitmapBounds bounds, CropWriteMode mode)
    {
        if (bounds.Width == 0 || bounds.Height == 0)
            throw new ArgumentException("Crop bounds must be non-empty", nameof(bounds));

        var (createCopy, blockReason) = CheckSource(filePath, mode);
        if (blockReason != CropBlockReason.None)
            return new CropResult { BlockReason = blockReason };

        var decoded = await WindowsImagingCodec.DecodeAsync(filePath);
        var sourceWidth = decoded.Width;
        var sourceHeight = decoded.Height;
        var crop = ClampBounds(bounds, sourceWidth, sourceHeight);
        if (crop.Width == 0 || crop.Height == 0)
            throw new ArgumentOutOfRangeException(nameof(bounds), "Crop bounds do not intersect the image.");

        var sidecar = PrepareRemappedSidecar(filePath, sourceWidth, sourceHeight, crop);
        var pixels = WindowsImagingCodec.Crop(decoded.Pixels, sourceWidth, sourceHeight, crop);

        if (createCopy)
        {
            var copyPath = await WriteCroppedCopyAsync(filePath, pixels, crop, sidecar?.Content);
            return new CropResult(crop.Width, crop.Height, sourceWidth, sourceHeight, crop, copyPath);
        }

        var temporaryImagePath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        string? temporarySidecarPath = null;
        try
        {
            var encoded = await WindowsImagingCodec.EncodeAsync(
                filePath, pixels, crop.Width, crop.Height, preserveMetadata: true);
            await File.WriteAllBytesAsync(temporaryImagePath, encoded);

            if (sidecar is not null)
            {
                temporarySidecarPath = $"{sidecar.Value.Path}.{Guid.NewGuid():N}.tmp";
                await File.WriteAllTextAsync(temporarySidecarPath, sidecar.Value.Content);
            }

            ReplaceOutputs(filePath, temporaryImagePath, sidecar?.Path, temporarySidecarPath);
        }
        finally
        {
            DeleteIfPresent(temporaryImagePath);
            if (temporarySidecarPath is not null)
                DeleteIfPresent(temporarySidecarPath);
        }

        return new CropResult(crop.Width, crop.Height, sourceWidth, sourceHeight, crop);
    }

    private static RemappedSidecar? PrepareRemappedSidecar(
        string imagePath, uint sourceWidth, uint sourceHeight, CropRectangle crop)
    {
        var sidecarPath = FaceMetadataStore.GetSidecarPathForImage(imagePath);
        if (!File.Exists(sidecarPath))
            return null;

        var xmp = XmpMetaFactory.ParseFromString(File.ReadAllText(sidecarPath));
        if (!CropMetadataRemapper.RemapMwgRegions(xmp, sourceWidth, sourceHeight, crop))
            return null;
        return new RemappedSidecar(
            sidecarPath,
            XmpMetaFactory.SerializeToString(xmp, new SerializeOptions()));
    }

    private static void ReplaceOutputs(
        string imagePath, string temporaryImagePath, string? sidecarPath, string? temporarySidecarPath)
    {
        var imageBackupPath = $"{imagePath}.{Guid.NewGuid():N}.rollback";
        var sidecarBackupPath = sidecarPath is null ? null : $"{sidecarPath}.{Guid.NewGuid():N}.rollback";
        try
        {
            File.Copy(imagePath, imageBackupPath);
            if (sidecarPath is not null && sidecarBackupPath is not null)
                File.Copy(sidecarPath, sidecarBackupPath);
            File.Move(temporaryImagePath, imagePath, true);
            if (sidecarPath is not null && temporarySidecarPath is not null)
                File.Move(temporarySidecarPath, sidecarPath, true);
        }
        catch
        {
            if (File.Exists(imageBackupPath))
                File.Copy(imageBackupPath, imagePath, true);
            if (sidecarPath is not null && sidecarBackupPath is not null && File.Exists(sidecarBackupPath))
                File.Copy(sidecarBackupPath, sidecarPath, true);
            throw;
        }
        finally
        {
            DeleteIfPresent(imageBackupPath);
            if (sidecarBackupPath is not null)
                DeleteIfPresent(sidecarBackupPath);
        }
    }

    private static async Task<string> WriteCroppedCopyAsync(
        string filePath, byte[] pixels, CropRectangle crop, string? sidecarContent)
    {
        var encoded = await WindowsImagingCodec.EncodeAsync(filePath, pixels, crop.Width, crop.Height,
            preserveMetadata: true);
        var directory = Path.GetDirectoryName(filePath)!;
        var name = Path.GetFileNameWithoutExtension(filePath);
        var extension = Path.GetExtension(filePath);

        // CreateNew guarantees we never overwrite an existing file.
        for (var attempt = 1; ; attempt++)
        {
            var suffix = attempt == 1 ? "-cropped" : $"-cropped-{attempt}";
            var copyPath = Path.Combine(directory, name + suffix + extension);
            try
            {
                await using var stream = new FileStream(copyPath, FileMode.CreateNew, FileAccess.Write);
                await stream.WriteAsync(encoded);
            }
            catch (IOException) when (File.Exists(copyPath))
            {
                continue;
            }

            if (sidecarContent is not null)
            {
                var sidecarPath = FaceMetadataStore.GetSidecarPathForImage(copyPath);
                if (!File.Exists(sidecarPath))
                    await File.WriteAllTextAsync(sidecarPath, sidecarContent);
            }
            return copyPath;
        }
    }

    private static CropRectangle ClampBounds(BitmapBounds bounds, uint maxWidth, uint maxHeight)
    {
        var x = Math.Min(bounds.X, maxWidth);
        var y = Math.Min(bounds.Y, maxHeight);
        return new CropRectangle(x, y, Math.Min(bounds.Width, maxWidth - x), Math.Min(bounds.Height, maxHeight - y));
    }

    private static void DeleteIfPresent(string path)
    {
        if (File.Exists(path))
            File.Delete(path);
    }

    private readonly record struct RemappedSidecar(string Path, string Content);
}
