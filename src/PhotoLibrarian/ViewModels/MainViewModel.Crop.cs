// Copyright (c) Duncan Lawler. All Rights Reserved.
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Services;
using Windows.Graphics.Imaging;

namespace PhotoLibrarian.ViewModels;

public partial class MainViewModel
{
    internal async Task ApplyViewerCropAsync(string filePath, BitmapBounds bounds)
    {
        var (createCopy, blockReason) = await Task.Run(() => CropService.CheckSource(filePath));
        if (ShowCropBlockReason(blockReason)) return;

        if (createCopy)
        {
            var result = await CropService.CropImageAsync(filePath, bounds, CropWriteMode.CreateCopy);
            if (ShowCropBlockReason(result.BlockReason)) return;
            if (result.CopyPath is not { } copyPath)
                throw new InvalidOperationException("The crop did not produce a copy.");
            await IndexCroppedCopyAsync(copyPath);
            StatusText = "Created a cropped copy. Undo does not delete exported copies.";
            return;
        }

        var history = await RunPhotoEditWithResultAsync("crop", [filePath], async copies =>
        {
            var result = await CropService.CropImageAsync(
                copies[Path.GetFullPath(filePath)], bounds, CropWriteMode.ReplaceOriginal);
            blockReason = result.BlockReason;
        }, backupAfterPreparation: true);

        if (history.Status == EditHistoryStatus.Empty && ShowCropBlockReason(blockReason)) return;
        if (history.Message is not null) StatusText = history.Message;
    }

    private bool ShowCropBlockReason(CropBlockReason reason)
    {
        if (reason == CropBlockReason.None) return false;
        StatusText = ResourceStrings.Get($"ViewerCropBlocked{reason}");
        return true;
    }
}
