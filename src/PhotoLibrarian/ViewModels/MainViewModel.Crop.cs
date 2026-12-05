// Copyright (c) Duncan Lawler. All Rights Reserved.
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Services;
using Windows.Graphics.Imaging;

namespace PhotoLibrarian.ViewModels;

public partial class MainViewModel
{
    internal async Task ApplyViewerCropAsync(ViewerCropSource source, BitmapBounds bounds)
    {
        var filePath = source.Path;
        if (await FileEditTransaction.ReadIdentityAsync(filePath) != source.Identity)
        {
            ShowCropBlockReason(CropBlockReason.PreviewChanged);
            return;
        }

        var (createCopy, blockReason) = await Task.Run(() => CropService.CheckSource(filePath));
        if (ShowCropBlockReason(blockReason)) return;
        if (!source.Grid.SupportsRotation)
        {
            ShowCropBlockReason(CropBlockReason.UnsupportedTransform);
            return;
        }

        if (createCopy)
        {
            var result = await CropService.CropViewerImageAsync(
                filePath, bounds, CropWriteMode.CreateCopy, source.Grid, source.Identity);
            if (ShowCropBlockReason(result.BlockReason)) return;
            if (result.CopyPath is not { } copyPath)
                throw new InvalidOperationException("The crop did not produce a copy.");
            await IndexCroppedCopyAsync(copyPath);
            StatusText = "Created a cropped copy. Undo does not delete exported copies.";
            return;
        }

        var history = await RunPhotoEditWithResultAsync("crop", [filePath], async copies =>
        {
            var result = await CropService.CropViewerImageAsync(copies[Path.GetFullPath(filePath)],
                bounds, CropWriteMode.ReplaceOriginal, source.Grid, source.Identity);
            blockReason = result.BlockReason;
        }, backupAfterPreparation: true, expectedIdentity: source.Identity);

        if (history.Status == EditHistoryStatus.Empty && ShowCropBlockReason(blockReason)) return;
        if (history.Status == EditHistoryStatus.Conflict)
        {
            ShowCropBlockReason(CropBlockReason.PreviewChanged);
            return;
        }
        if (history.Message is not null) StatusText = history.Message;
    }

    private bool ShowCropBlockReason(CropBlockReason reason)
    {
        if (reason == CropBlockReason.None) return false;
        StatusText = ResourceStrings.Get($"ViewerCropBlocked{reason}");
        return true;
    }
}
