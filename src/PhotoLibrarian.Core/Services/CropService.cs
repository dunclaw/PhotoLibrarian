// Copyright (c) Duncan Lawler. All Rights Reserved.
using PhotoLibrarian.Core.Models;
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

public enum CropBlockReason
{
    None, PendingRetouch, PendingSidecarRecipe, SourceReadOnly, PreviewChanged, UnsupportedTransform
}

public enum CropWriteMode { Automatic, ReplaceOriginal, CreateCopy }

public sealed record ViewerCropGrid(uint Width, uint Height, EditParameters Recipe)
{
    public bool SupportsRotation => Recipe.RotationAngle is >= -360 and <= 360 && Recipe.RotationAngle % 90 == 0;
}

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
        var (createCopy, blockReason, _) = InspectSource(filePath, mode);
        return (createCopy, blockReason);
    }

    private static (bool CreateCopy, CropBlockReason BlockReason, EditParameters? Recipe) InspectSource(
        string filePath, CropWriteMode mode)
    {
        if (!IsSupported(filePath))
            throw new NotSupportedException($"Crop not supported for {Path.GetExtension(filePath)}");
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));

        var sidecarPath = FaceMetadataStore.GetSidecarPathForImage(filePath);
        var readOnly = new FileInfo(filePath).IsReadOnly ||
            (File.Exists(sidecarPath) && new FileInfo(sidecarPath).IsReadOnly);
        if (mode == CropWriteMode.ReplaceOriginal && readOnly)
            return (false, CropBlockReason.SourceReadOnly, null);

        var createCopy = mode == CropWriteMode.CreateCopy || readOnly;
        var recipe = ImageEditService.ReadEditParameters(filePath, out var fromSidecar);
        if (recipe.RetouchStrokes.Count > 0)
            return (createCopy, CropBlockReason.PendingRetouch, null);
        if (createCopy && fromSidecar && recipe.HasAdjustments)
            return (true, CropBlockReason.PendingSidecarRecipe, null);

        return (createCopy, CropBlockReason.None, recipe);
    }

    public static Task<CropResult> CropImageAsync(
        string filePath, BitmapBounds bounds, CropWriteMode mode) =>
        CropImageCoreAsync(filePath, bounds, mode, null, null);

    /// <summary>Crops from the rendered viewer grid without baking its pending rotation.</summary>
    public static Task<CropResult> CropViewerImageAsync(
        string filePath, BitmapBounds bounds, CropWriteMode mode, ViewerCropGrid grid, string expectedIdentity) =>
        CropImageCoreAsync(filePath, bounds, mode, grid, expectedIdentity);

    private static async Task<CropResult> CropImageCoreAsync(
        string filePath, BitmapBounds bounds, CropWriteMode mode, ViewerCropGrid? grid, string? expectedIdentity)
    {
        if (bounds.Width == 0 || bounds.Height == 0)
            throw new ArgumentException("Crop bounds must be non-empty", nameof(bounds));

        if (expectedIdentity is not null && await FileEditTransaction.ReadIdentityAsync(filePath) != expectedIdentity)
            return new CropResult { BlockReason = CropBlockReason.PreviewChanged };

        var (createCopy, blockReason, recipe) = InspectSource(filePath, mode);
        if (blockReason != CropBlockReason.None)
            return new CropResult { BlockReason = blockReason };
        if (grid is { } preview)
        {
            if (recipe is null || !EditRecipeComposer.ContentEquals(recipe, preview.Recipe))
                return new CropResult { BlockReason = CropBlockReason.PreviewChanged };
            if (!preview.SupportsRotation)
                return new CropResult { BlockReason = CropBlockReason.UnsupportedTransform };
        }

        var decoded = await WindowsImagingCodec.DecodeAsync(filePath);
        var sourceWidth = decoded.Width;
        var sourceHeight = decoded.Height;
        CropRectangle crop;
        if (grid is { } displayed)
        {
            var rotation = displayed.Recipe.RotationAngle;
            var turn = (int)(((rotation % 360) + 360) % 360 / 90);
            var swapsAxes = turn is 1 or 3;
            var width = swapsAxes ? sourceHeight : sourceWidth;
            var height = swapsAxes ? sourceWidth : sourceHeight;
            if ((displayed.Width, displayed.Height) != (width, height))
                return new CropResult { BlockReason = CropBlockReason.PreviewChanged };
            var selected = ClampBounds(bounds, width, height);
            crop = turn switch
            {
                1 => new(selected.Y, sourceHeight - selected.X - selected.Width, selected.Height, selected.Width),
                2 => new(sourceWidth - selected.X - selected.Width, sourceHeight - selected.Y - selected.Height,
                    selected.Width, selected.Height),
                3 => new(sourceWidth - selected.Y - selected.Height, selected.X, selected.Height, selected.Width),
                _ => selected
            };
        }
        else
            crop = ClampBounds(bounds, sourceWidth, sourceHeight);
        if (crop.Width == 0 || crop.Height == 0)
            throw new ArgumentOutOfRangeException(nameof(bounds), "Crop bounds do not intersect the image.");

        var sidecar = PrepareRemappedSidecar(filePath, sourceWidth, sourceHeight, crop);
        var pixels = WindowsImagingCodec.Crop(decoded.Pixels, sourceWidth, sourceHeight, crop);

        if (createCopy)
        {
            var encoded = await WindowsImagingCodec.EncodeAsync(filePath, pixels, crop.Width, crop.Height,
                preserveMetadata: true);
            if (expectedIdentity is not null && await FileEditTransaction.ReadIdentityAsync(filePath) != expectedIdentity)
                return new CropResult { BlockReason = CropBlockReason.PreviewChanged };
            var copyPath = await WriteCroppedCopyAsync(filePath, encoded, sidecar?.Content);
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
        string filePath, byte[] encoded, string? sidecarContent)
    {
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
