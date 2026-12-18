// Copyright (c) Duncan Lawler. All Rights Reserved.
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Services;
using PhotoLibrarian.ViewModels;
using PhotoLibrarian.Views;
using Windows.Graphics.Imaging;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class UnifiedEditPersistenceTests
{
    [Fact]
    public async Task ShutdownDrainsQueuedThumbnailRecipeCacheUpdates()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var photo = await library.AddPhotoAsync("recipe-cache.png");
        for (var index = 0; index <= 250; index++)
            library.Main.ImageGrid.QueueRecipeCacheUpdate(photo.Id, true, $"stamp-{index}");

        await library.Main.CleanupAsync();

        var cached = await library.Images.GetByPathAsync(photo.FilePath);
        Assert.NotNull(cached);
        Assert.True(cached.HasPendingEditRecipe);
        Assert.Equal("stamp-250", cached.RecipeStamp);
    }

    [Fact]
    public async Task ShutdownDrainsViewerDecoderLease()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var photo = await library.AddPhotoAsync("viewer-lease.png");
        var second = await library.AddPhotoAsync("viewer-lease-second.png");
        await ImageEditService.WritePendingRecipeAsync(photo.FilePath, new EditParameters { Effect = PhotoEffect.Sepia });
        await ImageEditService.WritePendingRecipeAsync(second.FilePath, new EditParameters { Effect = PhotoEffect.Sepia });
        var original = await File.ReadAllBytesAsync(photo.FilePath);
        var enteredFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RasterImageDecoder.SourceLeaseAcquiredObserver.Value = async path =>
        {
            if (string.Equals(path, photo.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                enteredFirst.TrySetResult();
                await releaseFirst.Task;
            }
            else if (string.Equals(path, second.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                enteredSecond.TrySetResult();
                await releaseSecond.Task;
            }
        };
        try
        {
            library.Main.ImageViewer.OpenImage(photo, [photo, second]);
            await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            library.Main.ImageViewer.OpenImage(second, [photo, second]);
            await enteredSecond.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            library.Main.ImageViewer.CloseCommand.Execute(null);
            var shutdown = library.Main.CleanupAsync();
            await Task.WhenAny(shutdown, Task.Delay(1000, TestContext.Current.CancellationToken));
            Assert.False(shutdown.IsCompleted);
            releaseFirst.TrySetResult();
            await Task.WhenAny(shutdown, Task.Delay(500, TestContext.Current.CancellationToken));
            Assert.False(shutdown.IsCompleted);
            releaseSecond.TrySetResult();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(original, await File.ReadAllBytesAsync(photo.FilePath));
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            await library.Main.ImageViewer.StopFileReadsAsync().WaitAsync(
                TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            RasterImageDecoder.SourceLeaseAcquiredObserver.Value = null;
        }
    }

    [Fact]
    public async Task EditWaitsForViewerDecoderLease()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var photo = await library.AddPhotoAsync("viewer-edit.png");
        await ImageEditService.WritePendingRecipeAsync(photo.FilePath, new EditParameters { Effect = PhotoEffect.Sepia });
        var original = await File.ReadAllBytesAsync(photo.FilePath);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RasterImageDecoder.SourceLeaseAcquiredObserver.Value = async path =>
        {
            if (!string.Equals(path, photo.FilePath, StringComparison.OrdinalIgnoreCase)) return;
            entered.TrySetResult();
            await release.Task;
        };
        try
        {
            library.Main.ImageViewer.OpenImage(photo, [photo]);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            var edit = library.Main.RunPhotoEditAsync("caption", [photo.FilePath],
                async copies =>
                {
                    await MetadataWriterService.WriteCaptionAsync(copies[photo.FilePath], "test");
                    prepared.TrySetResult();
                });
            await prepared.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            await Task.WhenAny(edit, Task.Delay(1000, TestContext.Current.CancellationToken));
            Assert.False(edit.IsCompleted, library.Main.StatusText);
            Assert.Equal(original, await File.ReadAllBytesAsync(photo.FilePath));
            release.TrySetResult();
            Assert.True(await edit.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken),
                library.Main.StatusText);
            Assert.Equal("test", new MetadataReaderService().ReadMetadata(photo.FilePath).Caption);
            Assert.Equal(EditHistoryStatus.Applied, (await library.Main.EditHistory.UndoAsync()).Status);
            Assert.Equal(original, await File.ReadAllBytesAsync(photo.FilePath));
        }
        finally
        {
            release.TrySetResult();
            await library.Main.ImageViewer.StopFileReadsAsync().WaitAsync(
                TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            RasterImageDecoder.SourceLeaseAcquiredObserver.Value = null;
        }
    }

    [Fact]
    public async Task ViewerReadsWaitForPublicationAndDoNotStartAfterShutdown()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var photo = await library.AddPhotoAsync("viewer-pending.png");
        await ImageEditService.WritePendingRecipeAsync(photo.FilePath, new EditParameters { Effect = PhotoEffect.Sepia });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RasterImageDecoder.SourceLeaseAcquiredObserver.Value = path =>
        {
            if (string.Equals(path, photo.FilePath, StringComparison.OrdinalIgnoreCase))
                entered.TrySetResult();
            return Task.CompletedTask;
        };
        try
        {
            using (var pause = await library.Main.ImageViewer.PauseFileReadsAsync())
            {
                library.Main.ImageViewer.OpenImage(photo, [photo]);
                await Task.WhenAny(entered.Task, Task.Delay(500, TestContext.Current.CancellationToken));
                Assert.False(entered.Task.IsCompleted);
            }
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            var later = await library.AddPhotoAsync("viewer-after-stop.png");
            await ImageEditService.WritePendingRecipeAsync(later.FilePath, new EditParameters { Effect = PhotoEffect.Sepia });
            var laterEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RasterImageDecoder.SourceLeaseAcquiredObserver.Value = path =>
            {
                if (string.Equals(path, later.FilePath, StringComparison.OrdinalIgnoreCase))
                    laterEntered.TrySetResult();
                return Task.CompletedTask;
            };
            using (var pause = await library.Main.ImageViewer.PauseFileReadsAsync())
            {
                library.Main.ImageViewer.OpenImage(later, [later]);
                await library.Main.ImageViewer.StopFileReadsAsync();
            }
            await Task.WhenAny(laterEntered.Task, Task.Delay(500, TestContext.Current.CancellationToken));
            Assert.False(laterEntered.Task.IsCompleted);
        }
        finally
        {
            await library.Main.ImageViewer.StopFileReadsAsync().WaitAsync(
                TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            RasterImageDecoder.SourceLeaseAcquiredObserver.Value = null;
        }
    }

    [Fact]
    public async Task CurveSaveAndResetUseSharedHistoryWithoutChangingPixels()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var photo = await library.AddPhotoAsync("curve.png");
        var originalPixels = await RenderQualityFixtures.ReadPngPixelsAsync(photo.FilePath);
        var main = library.Main;
        await main.ImageEditor.OpenForEditAsync(photo);
        var curves = new ToneCurves { Blue = [new(0, 0), new(.5, .25), new(1, 1)] };
        static Task<(uint, uint)> NoBake(string _, EditParameters __) =>
            throw new InvalidOperationException("Curve save must not bake pixels.");
        main.ImageEditor.SetToneCurves(curves);
        Assert.Equal(EditorSaveOutcome.KeepRecipe, main.ImageEditor.SaveOutcome);
        Assert.Contains("photo's metadata", ImageEditorView.GetSaveText(main.ImageEditor).Description);
        Assert.True(await main.ImageEditor.SaveAsync(NoBake), main.StatusText);
        Assert.Equal(originalPixels, await RenderQualityFixtures.ReadPngPixelsAsync(photo.FilePath));
        Assert.True(curves.ContentEquals(ImageEditService.ReadEditParameters(photo.FilePath).ToneCurves));
        Assert.Equal(EditHistoryStatus.Applied, (await main.EditHistory.UndoAsync()).Status);
        Assert.True(ImageEditService.ReadEditParameters(photo.FilePath).ToneCurves.IsIdentity);
        Assert.Equal(EditHistoryStatus.Applied, (await main.EditHistory.RedoAsync()).Status);
        Assert.True(curves.ContentEquals(ImageEditService.ReadEditParameters(photo.FilePath).ToneCurves));
        main.ImageEditor.ResetAllCommand.Execute(null);
        Assert.Equal(EditorSaveOutcome.ClearRecipe, main.ImageEditor.SaveOutcome);
        Assert.Equal("Clear recipe", ImageEditorView.GetSaveText(main.ImageEditor).Action);
        Assert.True(curves.ContentEquals(ImageEditService.ReadEditParameters(photo.FilePath).ToneCurves));
        Assert.True(await main.ImageEditor.SaveAsync(NoBake), main.StatusText);
        Assert.False(ImageEditService.ReadEditParameters(photo.FilePath).HasAdjustments);
        Assert.Equal(originalPixels, await RenderQualityFixtures.ReadPngPixelsAsync(photo.FilePath));
    }

    [Fact]
    public async Task ViewerEffectsAndEditorSaveShareOnePersistedHistoryWithoutDuplicateSelections()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var photo = await library.AddPhotoAsync("effects.png");
        var main = library.Main;
        await main.ImageGrid.FilterByFolderAsync(library.Photos);
        main.ImageViewer.OpenImage(photo, main.ImageGrid.GetViewerImages());
        await main.ImageViewer.ApplyEffectAsync(PhotoEffect.Sepia);
        Assert.True(main.EditHistory.CanUndo, main.StatusText);
        await main.ImageViewer.ApplyEffectAsync(PhotoEffect.Sepia);
        Assert.Equal(EditHistoryStatus.Applied, (await main.EditHistory.UndoAsync()).Status);
        Assert.False(main.EditHistory.CanUndo);
        Assert.Equal(PhotoEffect.None, ImageEditService.ReadEditParameters(photo.FilePath).Effect);
        await main.EditHistory.RedoAsync();

        await main.ImageEditor.OpenForEditAsync(photo);
        main.ImageEditor.BeginEdit("Exposure drag");
        main.ImageEditor.Exposure = 0.1;
        main.ImageEditor.Exposure = 0.3;
        main.ImageEditor.EndEdit();
        Assert.Single(main.ImageEditor.UndoHistory);
        Assert.True(await main.ImageEditor.SaveAsync(async (copy, _) =>
        {
            var crop = await CropService.CropImageAsync(copy,
                new BitmapBounds { Width = 16, Height = 12 });
            return (crop.Width, crop.Height);
        }), main.StatusText);
        Assert.Empty(main.ImageEditor.UndoHistory);
        Assert.Contains("adjustments", main.EditHistory.UndoLabel);
        Assert.Equal(16, new MetadataReaderService().ReadMetadata(photo.FilePath).Width);
        await main.EditHistory.UndoAsync();
        Assert.Equal(32, new MetadataReaderService().ReadMetadata(photo.FilePath).Width);
        Assert.Equal(PhotoEffect.Sepia, ImageEditService.ReadEditParameters(photo.FilePath).Effect);
        await main.EditHistory.UndoAsync();
        Assert.False(main.EditHistory.CanUndo);
        Assert.Equal(PhotoEffect.None, ImageEditService.ReadEditParameters(photo.FilePath).Effect);
    }

    [Fact]
    public async Task GpsBatchAndDateShiftReplayPortableMetadataAndCache()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var photo = await library.AddPhotoAsync("location.png");
        var main = library.Main;
        main.MetadataPanel.ShowMetadata(photo);
        var coordinate = new GeoCoordinate(47.6, -122.3);
        var result = await main.MetadataPanel.SetGeotagAsync(coordinate);
        Assert.Equal(1, result.AppliedCount);
        Assert.Equal(coordinate.Latitude, (await library.Images.GetByPathAsync(photo.FilePath))!.GpsLatitude);
        Assert.Equal(EditHistoryStatus.Applied, (await main.EditHistory.UndoAsync()).Status);
        Assert.Null(new MetadataReaderService().ReadMetadata(photo.FilePath).GpsLatitude);
        await main.EditHistory.RedoAsync();
        Assert.Equal(coordinate.Longitude, new MetadataReaderService().ReadMetadata(photo.FilePath).GpsLongitude);

        main.MetadataPanel.ShowMetadata((await library.Images.GetByPathAsync(photo.FilePath))!);
        var date = new DateTime(2021, 5, 6, 9, 0, 0);
        Assert.True(await main.MetadataPanel.SetDateTakenAsync(date));
        main.MetadataPanel.ShowMetadata((await library.Images.GetByPathAsync(photo.FilePath))!);
        Assert.True(await main.MetadataPanel.OffsetDateTakenAsync(TimeSpan.FromHours(2)));
        Assert.Equal(date.AddHours(2), new MetadataReaderService().ReadMetadata(photo.FilePath).DateTaken);
        await main.EditHistory.UndoAsync();
        Assert.Equal(date, (await library.Images.GetByPathAsync(photo.FilePath))!.DateTaken);
    }

    [Fact]
    public async Task MapPinIsReadOnlyUntilAppliedAndReplaysAsOnePortableBatch()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var jpeg = await library.AddPhotoAsync("map-embedded.jpg", jpeg: true);
        var png = await library.AddPhotoAsync("map-sidecar.png");
        var other = await library.AddPhotoAsync("unselected.png");
        var panel = library.Main.MetadataPanel;
        var history = library.Main.EditHistory;
        var reader = new MetadataReaderService();
        panel.ShowMetadata([jpeg, png]);
        var selection = panel.GeotagSelectionRevision;

        Assert.True(MapLinkService.TryParsePoint(
            "https://www.openstreetmap.org/?mlat=-33.875&mlon=151.25#map=9/-34/152", out var point));
        Assert.Null(reader.ReadMetadata(jpeg.FilePath).GpsLatitude);
        Assert.Null(reader.ReadMetadata(png.FilePath).GpsLatitude);
        Assert.False(history.CanUndo);

        // A metadata refresh of the same photos must not invalidate the confirmation.
        panel.ShowMetadata([(await library.Images.GetByPathAsync(jpeg.FilePath))!, png]);
        var result = await panel.SetGeotagForSelectionAsync(point, selection);
        Assert.NotNull(result);
        Assert.Empty(result.Failures);
        Assert.Equal(2, result.AppliedCount);
        Assert.Equal(1, result.SidecarCount);
        Assert.Empty(MetadataSidecarLocator.GetOwnedSidecarPaths(jpeg.FilePath));
        Assert.Single(MetadataSidecarLocator.GetOwnedSidecarPaths(png.FilePath));
        foreach (var photo in new[] { jpeg, png })
        {
            var metadata = reader.ReadMetadata(photo.FilePath);
            Assert.Equal(point.Latitude, metadata.GpsLatitude);
            Assert.Equal(point.Longitude, metadata.GpsLongitude);
            Assert.Equal(point.Latitude, (await library.Images.GetByPathAsync(photo.FilePath))!.GpsLatitude);
        }
        Assert.Null(reader.ReadMetadata(other.FilePath).GpsLatitude);

        Assert.Equal(EditHistoryStatus.Applied, (await history.UndoAsync()).Status);
        Assert.False(history.CanUndo);
        Assert.Null(reader.ReadMetadata(jpeg.FilePath).GpsLatitude);
        Assert.Null(reader.ReadMetadata(png.FilePath).GpsLatitude);
        Assert.Equal(EditHistoryStatus.Applied, (await history.RedoAsync()).Status);
        Assert.Equal(point.Longitude, reader.ReadMetadata(jpeg.FilePath).GpsLongitude);
        Assert.Equal(point.Longitude, reader.ReadMetadata(png.FilePath).GpsLongitude);
    }

    [Fact]
    public async Task MapPinCannotApplyAfterSameCountSelectionChangesOrReturns()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var first = await library.AddPhotoAsync("map-first.png");
        var second = await library.AddPhotoAsync("map-second.png");
        var panel = library.Main.MetadataPanel;
        panel.ShowMetadata(first);
        var selection = panel.GeotagSelectionRevision;
        var point = new GeoCoordinate(10, -20);

        panel.ShowMetadata(second);
        Assert.Null(await panel.SetGeotagForSelectionAsync(point, selection));
        panel.ShowMetadata(first);
        Assert.Null(await panel.SetGeotagForSelectionAsync(point, selection));

        var reader = new MetadataReaderService();
        Assert.Null(reader.ReadMetadata(first.FilePath).GpsLatitude);
        Assert.Null(reader.ReadMetadata(second.FilePath).GpsLatitude);
        Assert.False(library.Main.EditHistory.CanUndo);
    }

    [Fact]
    public async Task CopiedLocationDoesNotWriteOnCancelOrAfterThePreviewSelectionChanges()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var source = await AddGeotaggedSourceAsync(library, new GeoCoordinate(10, -20));
        var first = await library.AddPhotoAsync("copy-first.jpg", jpeg: true);
        var second = await library.AddPhotoAsync("copy-second.jpg", jpeg: true);
        var panel = library.Main.MetadataPanel;
        panel.ShowMetadata(source);
        Assert.True(panel.TryCopyGeotag(panel.GeotagSelectionRevision));
        panel.ShowMetadata(first);
        var previewPoint = Assert.IsType<GeoCoordinate>(panel.CopiedGeotag);
        var revision = panel.GeotagSelectionRevision;

        Assert.Null(await panel.SetGeotagForSelectionAsync(null, revision));
        panel.ShowMetadata(second);
        Assert.Null(await panel.SetGeotagForSelectionAsync(previewPoint, revision));
        panel.ShowMetadata(first);
        Assert.Null(await panel.SetGeotagForSelectionAsync(previewPoint, revision));

        var reader = new MetadataReaderService();
        Assert.Null(reader.ReadMetadata(first.FilePath).GpsLatitude);
        Assert.Null(reader.ReadMetadata(second.FilePath).GpsLatitude);
        Assert.False(library.Main.EditHistory.CanUndo);
        Assert.Equal(previewPoint, panel.CopiedGeotag);

        var result = await panel.SetGeotagForSelectionAsync(previewPoint, panel.GeotagSelectionRevision);
        Assert.NotNull(result);
        Assert.Empty(result.Failures);
        Assert.Equal(1, result.AppliedCount);
        AssertPersistedPoint(first.FilePath, previewPoint);
        Assert.Null(reader.ReadMetadata(second.FilePath).GpsLatitude);
    }

    [Fact]
    public async Task CopiedLocationReplaysOneBatchWithoutChangingTheSourceOrRawCompanion()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var point = new GeoCoordinate(-33.875, 151.25);
        var source = await AddGeotaggedSourceAsync(library, point);
        var jpeg = await library.AddPhotoAsync("copy-pair.jpg", jpeg: true);
        var png = await library.AddPhotoAsync("copy-target.png");
        var rawPath = Path.ChangeExtension(jpeg.FilePath, ".cr3");
        await File.WriteAllBytesAsync(rawPath, [1, 2, 3], TestContext.Current.CancellationToken);
        var rawPoint = new GeoCoordinate(3, 4);
        var writer = new GeotagMetadataWriterService(new OriginalBackupService(Path.Combine(library.Root, "backups")));
        Assert.Equal(GeotagWriteLocation.XmpSidecar, await writer.WriteAsync(rawPath, rawPoint));
        await MetadataWriterService.WriteCaptionAsync(jpeg.FilePath, "Keep this caption");
        var oldPoint = new GeoCoordinate(1, 2);
        Assert.Equal(GeotagWriteLocation.EmbeddedExif, await writer.WriteAsync(jpeg.FilePath, oldPoint));
        var sourceBytes = File.ReadAllBytes(source.FilePath);
        var rawSidecar = Assert.Single(MetadataSidecarLocator.GetOwnedSidecarPaths(rawPath));
        var rawSidecarBytes = File.ReadAllBytes(rawSidecar);

        var panel = library.Main.MetadataPanel;
        panel.ShowMetadata(source);
        Assert.True(panel.TryCopyGeotag(panel.GeotagSelectionRevision));
        panel.ShowMetadata([jpeg, png]);
        var revision = panel.GeotagSelectionRevision;
        var previewPoint = Assert.IsType<GeoCoordinate>(panel.CopiedGeotag);
        panel.ShowMetadata([(await library.Images.GetByPathAsync(jpeg.FilePath))!, png]);
        var result = await panel.SetGeotagForSelectionAsync(previewPoint, revision);

        Assert.NotNull(result);
        Assert.Empty(result.Failures);
        Assert.Equal(2, result.AppliedCount);
        Assert.Equal(1, result.SidecarCount);
        Assert.Empty(MetadataSidecarLocator.GetOwnedSidecarPaths(jpeg.FilePath));
        Assert.Single(MetadataSidecarLocator.GetOwnedSidecarPaths(png.FilePath));
        Assert.Equal("Keep this caption", MetadataWriterService.ReadCaptionFromSidecar(jpeg.FilePath));
        AssertPersistedPoint(jpeg.FilePath, point);
        AssertPersistedPoint(png.FilePath, point);

        var history = library.Main.EditHistory;
        var reader = new MetadataReaderService();
        Assert.Equal(EditHistoryStatus.Applied, (await history.UndoAsync()).Status);
        Assert.False(history.CanUndo);
        AssertPersistedPoint(jpeg.FilePath, oldPoint);
        Assert.Null(reader.ReadMetadata(png.FilePath).GpsLatitude);
        Assert.Equal(EditHistoryStatus.Applied, (await history.RedoAsync()).Status);
        AssertPersistedPoint(jpeg.FilePath, point);
        AssertPersistedPoint(png.FilePath, point);
        AssertPersistedPoint(source.FilePath, point);
        AssertPersistedPoint(rawPath, rawPoint);
        Assert.Equal(sourceBytes, File.ReadAllBytes(source.FilePath));
        Assert.Equal(rawSidecarBytes, File.ReadAllBytes(rawSidecar));
        Assert.Equal(point.Latitude, (await library.Images.GetByPathAsync(png.FilePath))!.GpsLatitude);
    }

    private static async Task<ImageEntry> AddGeotaggedSourceAsync(
        StabilizedVideoLibraryTests.LibraryFixture library, GeoCoordinate point)
    {
        var photo = await library.AddPhotoAsync("copy-source.jpg", jpeg: true);
        var writer = new GeotagMetadataWriterService(new OriginalBackupService(Path.Combine(library.Root, "backups")));
        await writer.WriteAsync(photo.FilePath, point);
        return new MetadataReaderService().ReadMetadata(photo.FilePath);
    }

    private static void AssertPersistedPoint(string path, GeoCoordinate point)
    {
        var metadata = new MetadataReaderService().ReadMetadata(path);
        Assert.Equal(point.Latitude, metadata.GpsLatitude);
        Assert.Equal(point.Longitude, metadata.GpsLongitude);
    }

    [Fact]
    public async Task CaptureDateBatchSetAndOffset_SkipUndatedAndReplayHistory()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var first = await library.AddPhotoAsync("date-first.png");
        var second = await library.AddPhotoAsync("date-second.png");
        var undated = await library.AddPhotoAsync("date-undated.png");
        var main = library.Main;
        var date = new DateTime(2020, 3, 5, 10, 0, 0);
        main.MetadataPanel.ShowMetadata([first, second]);
        Assert.True(await main.MetadataPanel.SetDateTakenAsync(date), main.StatusText);

        first = (await library.Images.GetByPathAsync(first.FilePath))!;
        second = (await library.Images.GetByPathAsync(second.FilePath))!;
        main.MetadataPanel.ShowMetadata([first, second, undated]);
        Assert.True(await main.MetadataPanel.OffsetDateTakenAsync(TimeSpan.FromHours(-3)), main.StatusText);
        foreach (var entry in new[] { first, second })
        {
            Assert.Equal(date.AddHours(-3), new MetadataReaderService().ReadMetadata(entry.FilePath).DateTaken);
            Assert.Equal(date.AddHours(-3), (await library.Images.GetByPathAsync(entry.FilePath))!.DateTaken);
        }
        Assert.Null(new MetadataReaderService().ReadMetadata(undated.FilePath).DateTaken);
        Assert.Equal(EditHistoryStatus.Applied, (await main.EditHistory.UndoAsync()).Status);
        Assert.Equal(date, (await library.Images.GetByPathAsync(first.FilePath))!.DateTaken);
        Assert.Equal(EditHistoryStatus.Applied, (await main.EditHistory.UndoAsync()).Status);
        Assert.Null(new MetadataReaderService().ReadMetadata(second.FilePath).DateTaken);
        Assert.Equal(EditHistoryStatus.Applied, (await main.EditHistory.RedoAsync()).Status);
        Assert.Equal(EditHistoryStatus.Applied, (await main.EditHistory.RedoAsync()).Status);
        Assert.Equal(date.AddHours(-3), (await library.Images.GetByPathAsync(second.FilePath))!.DateTaken);
        Assert.Null((await library.Images.GetByPathAsync(undated.FilePath))!.DateTaken);
    }

    [Fact]
    public async Task CaptureDateOffset_OutOfRangeReportsFailureWithoutPublishing()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var first = await library.AddPhotoAsync("date-valid.png");
        var extreme = await library.AddPhotoAsync("date-extreme.png");
        first.DateTaken = new DateTime(2020, 1, 2);
        extreme.DateTaken = DateTime.MaxValue;
        var main = library.Main;
        main.MetadataPanel.ShowMetadata([first, extreme]);

        Assert.False(await main.MetadataPanel.OffsetDateTakenAsync(TimeSpan.FromSeconds(1)));
        Assert.Contains("outside the supported range", main.StatusText);
        Assert.False(main.EditHistory.CanUndo);
        Assert.Null(new MetadataReaderService().ReadMetadata(first.FilePath).DateTaken);
        Assert.Null((await library.Images.GetByPathAsync(first.FilePath))!.DateTaken);
    }

    [Fact]
    public async Task MetadataBatchesAndCropShareHistoryAndRestorePortableFilesAndCache()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var first = await library.AddPhotoAsync("first.png");
        var second = await library.AddPhotoAsync("second.png");
        var paths = new[] { first.FilePath, second.FilePath };
        var original = File.ReadAllBytes(first.FilePath);
        var main = library.Main;
        await main.ImageGrid.FilterByFolderAsync(library.Photos);
        main.MetadataPanel.ShowMetadata([first, second]);
        await main.MetadataPanel.SetRatingAsync(4);
        Assert.True(main.EditHistory.CanUndo, main.StatusText);
        await main.ApplyTagToImagePathsAsync("Trips/Spring", paths);
        Assert.Contains("add tag", main.EditHistory.UndoLabel);
        await main.ApplyViewerCropAsync(await ViewerCropSafetyTests.CaptureAsync(first.FilePath),
            new BitmapBounds { Width = 16, Height = 12 });
        Assert.Contains("crop", main.EditHistory.UndoLabel);
        main.MetadataPanel.ShowMetadata((await library.Images.GetByPathAsync(second.FilePath))!);
        Assert.True(await main.MetadataPanel.SetDateTakenAsync(new DateTime(2020, 3, 5, 10, 0, 0)), main.StatusText);
        Assert.Contains("capture date", main.EditHistory.UndoLabel);

        await main.EditHistory.UndoAsync();
        Assert.Null((await library.Images.GetByPathAsync(second.FilePath))!.DateTaken);
        await main.EditHistory.UndoAsync();
        Assert.Equal(32, (await library.Images.GetByPathAsync(first.FilePath))!.Width);
        Assert.Contains("Trips/Spring", new MetadataReaderService().ReadTags(first.FilePath));
        await main.EditHistory.UndoAsync();
        Assert.Empty(new MetadataReaderService().ReadTags(first.FilePath));
        Assert.Equal(4, (await library.Images.GetByPathAsync(first.FilePath))!.Rating);
        await main.EditHistory.UndoAsync();
        Assert.Null((await library.Images.GetByPathAsync(first.FilePath))!.Rating);
        Assert.Null((await library.Images.GetByPathAsync(second.FilePath))!.Rating);
        Assert.Equal(original, File.ReadAllBytes(first.FilePath));
        Assert.True(await main.BackupService.HasBackupAsync(first.FilePath));
        Assert.False(main.EditHistory.CanUndo);

        for (var index = 0; index < 4; index++)
            Assert.Equal(EditHistoryStatus.Applied, (await main.EditHistory.RedoAsync()).Status);
        Assert.Equal(16, (await library.Images.GetByPathAsync(first.FilePath))!.Width);
        Assert.Equal(4, new MetadataReaderService().ReadMetadata(first.FilePath).Rating);
        Assert.Contains("Trips/Spring", new MetadataReaderService().ReadTags(second.FilePath));
        Assert.Equal(new DateTime(2020, 3, 5, 10, 0, 0),
            new MetadataReaderService().ReadMetadata(second.FilePath).DateTaken);
    }

    [Fact]
    public async Task ExternalChangesBlockUndoAfterNavigationWithoutConsumingIt()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var first = await library.AddPhotoAsync("first.png");
        var second = await library.AddPhotoAsync("second.png");
        var main = library.Main;
        await main.ImageGrid.FilterByFolderAsync(library.Photos);
        await main.SetFlagAsync([first], true);
        Assert.True(main.EditHistory.CanUndo, main.StatusText);
        main.ImageViewer.OpenImage(second, main.ImageGrid.GetViewerImages());
        var expected = File.ReadAllBytes(first.FilePath);
        var external = expected.Concat(new byte[] { 9 }).ToArray();
        File.WriteAllBytes(first.FilePath, external);
        var label = main.EditHistory.UndoLabel;

        Assert.Equal(EditHistoryStatus.Conflict, (await main.EditHistory.UndoAsync()).Status);
        Assert.Equal(label, main.EditHistory.UndoLabel);
        Assert.Equal(external, File.ReadAllBytes(first.FilePath));
        Assert.True((await library.Images.GetByPathAsync(first.FilePath))!.IsFlagged);
        Assert.Equal(second.FilePath, main.ImageViewer.CurrentEntry!.FilePath);

        File.WriteAllBytes(first.FilePath, expected);
        Assert.Equal(EditHistoryStatus.Applied, (await main.EditHistory.UndoAsync()).Status);
        Assert.False((await library.Images.GetByPathAsync(first.FilePath))!.IsFlagged);
        main.MetadataPanel.ShowMetadata((await library.Images.GetByPathAsync(second.FilePath))!);
        main.MetadataPanel.Caption = "Portable caption";
        Assert.True(await main.MetadataPanel.SaveCaptionAsync(), main.StatusText);
        Assert.False(main.EditHistory.CanRedo);
        Assert.Equal("Portable caption", new MetadataReaderService().ReadMetadata(second.FilePath).Caption);
    }

    [Fact]
    public async Task FailedBatchAndStaleEditorSaveKeepFilesAndHistoryIntact()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var first = await library.AddPhotoAsync("first.png");
        var second = await library.AddPhotoAsync("second.png");
        var main = library.Main;
        await main.ImageGrid.FilterByFolderAsync(library.Photos);
        await main.SetFlagAsync([first], true);
        var label = main.EditHistory.UndoLabel;
        var expected = File.ReadAllBytes(first.FilePath);
        Assert.False(await main.RunPhotoEditAsync("batch", [first.FilePath, second.FilePath], async copies =>
        {
            await MetadataWriterService.WriteRatingAsync(copies[first.FilePath], 5);
            throw new IOException("Second file failed");
        }));
        Assert.Contains("Second file failed", main.StatusText);
        Assert.Equal(expected, File.ReadAllBytes(first.FilePath));
        Assert.Equal(label, main.EditHistory.UndoLabel);

        await main.ImageEditor.OpenForEditAsync(first);
        main.ImageEditor.Exposure = 0.3;
        await MetadataWriterService.WriteCaptionAsync(first.FilePath, "External caption");
        var external = File.ReadAllBytes(first.FilePath);
        Assert.False(await main.ImageEditor.SaveAsync(async (copy, _) =>
        {
            await File.WriteAllBytesAsync(copy, [7, 8, 9]);
            return (32, 24);
        }));
        Assert.Contains("changed since the editor opened", main.StatusText);
        Assert.True(main.ImageEditor.HasChanges);
        Assert.Single(main.ImageEditor.UndoHistory);
        Assert.Equal(external, File.ReadAllBytes(first.FilePath));
        Assert.Equal(label, main.EditHistory.UndoLabel);
    }

    [Fact]
    public async Task ComposedPresetUsesOneUndoableWriteAndRejectsNoOpsAndStaleTargets()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var photo = await library.AddPhotoAsync("preset.png");
        var main = library.Main;
        var baseline = ImageEditService.ReadEditParameters(photo.FilePath);
        var expectedIdentity = await FileEditTransaction.ReadIdentityAsync(photo.FilePath);
        var preset = new EditParameters { Exposure = 0.4 };
        var composition = EditRecipeComposer.Compose(
            baseline, preset, EditSettingGroup.Tone, 100, isRawTarget: false, sameSource: false);

        Assert.True(await main.ApplyComposedRecipeAsync(
            photo, composition.Parameters, expectedIdentity, "apply preset"), main.StatusText);
        Assert.Equal(0.4, ImageEditService.ReadEditParameters(photo.FilePath).Exposure);
        var undoLabel = main.EditHistory.UndoLabel;
        var current = ImageEditService.ReadEditParameters(photo.FilePath);
        var noOpIdentity = await FileEditTransaction.ReadIdentityAsync(photo.FilePath);
        Assert.False(await main.ApplyComposedRecipeAsync(photo, current, noOpIdentity, "apply preset"));
        Assert.Equal(undoLabel, main.EditHistory.UndoLabel);
        Assert.Equal(noOpIdentity, await FileEditTransaction.ReadIdentityAsync(photo.FilePath));

        Assert.Equal(EditHistoryStatus.Applied, (await main.EditHistory.UndoAsync()).Status);
        Assert.True(EditRecipeComposer.ContentEquals(
            baseline, ImageEditService.ReadEditParameters(photo.FilePath)));
        Assert.Equal(EditHistoryStatus.Applied, (await main.EditHistory.RedoAsync()).Status);
        Assert.Equal(0.4, ImageEditService.ReadEditParameters(photo.FilePath).Exposure);

        var staleIdentity = await FileEditTransaction.ReadIdentityAsync(photo.FilePath);
        await MetadataWriterService.WriteCaptionAsync(photo.FilePath, "External caption");
        var externalBytes = await File.ReadAllBytesAsync(photo.FilePath);
        var changedRecipe = ImageEditService.ReadEditParameters(photo.FilePath);
        changedRecipe.Exposure = 0.8;
        Assert.False(await main.ApplyComposedRecipeAsync(
            photo, changedRecipe, staleIdentity, "apply preset"));
        Assert.Contains("changed before the batch edit", main.StatusText);
        Assert.Equal(externalBytes, await File.ReadAllBytesAsync(photo.FilePath));
        Assert.Equal(0.4, ImageEditService.ReadEditParameters(photo.FilePath).Exposure);
    }

    [Fact]
    public async Task VignetteEditorSaveUndoRedoAndResetPreserveMetadataAndSourcePixels()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var photo = await library.AddPhotoAsync("vignette-history.png");
        var main = library.Main;
        var path = photo.FilePath;
        var token = TestContext.Current.CancellationToken;
        await MetadataWriterService.WriteCaptionAsync(path, "Keep this caption");
        await ImageEditService.WritePendingRecipeAsync(
            path, new EditParameters { Exposure = 0.4, RotationAngle = 90 }, token);
        var source = await RenderQualityFixtures.ReadPngPixelsAsync(path);
        var original = await File.ReadAllBytesAsync(path, token);
        var vm = main.ImageEditor;
        await vm.OpenForEditAsync(photo);
        var settings = new VignetteSettings { Amount = -0.6, Feather = 0.8, Roundness = 0.3, HighlightPriority = 0.25 };

        Assert.True(vm.CanEditVignette);
        vm.BeginEdit("Vignette");
        vm.SetVignette(settings with { Amount = -0.1 });
        vm.SetVignette(settings);
        vm.EndEdit();
        Assert.Single(vm.UndoHistory);
        vm.UndoCommand.Execute(null);
        Assert.True(vm.Vignette.IsDefault);
        Assert.False(vm.HasChanges);
        vm.RedoCommand.Execute(null);
        Assert.Equal(settings, vm.Vignette);

        static Task<(uint, uint)> NoBake(string _, EditParameters __) =>
            throw new InvalidOperationException("Saving a vignette must not bake pixels.");
        Assert.True(await vm.SaveAsync(NoBake), main.StatusText);
        var saved = await File.ReadAllBytesAsync(path, token);
        Assert.Equal(EditHistoryStatus.Applied, (await main.EditHistory.UndoAsync()).Status);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, token));
        Assert.Equal(EditHistoryStatus.Applied, (await main.EditHistory.RedoAsync()).Status);
        Assert.Equal(saved, await File.ReadAllBytesAsync(path, token));
        await vm.OpenForEditAsync(photo);
        Assert.Equal(settings, vm.Vignette);
        Assert.Equal(0.4, vm.Exposure);
        Assert.Equal(90, vm.RotationAngle);
        Assert.Equal(source, await RenderQualityFixtures.ReadPngPixelsAsync(path));

        vm.SetVignette(new());
        Assert.True(await vm.SaveAsync(NoBake), main.StatusText);
        var reset = ImageEditService.ReadEditParameters(path);
        Assert.True(reset.Vignette.IsDefault);
        Assert.Equal(0.4, reset.Exposure);
        Assert.Equal(90, reset.RotationAngle);
        Assert.Equal("Keep this caption", new MetadataReaderService().ReadMetadata(path).Caption);
        Assert.Equal(source, await RenderQualityFixtures.ReadPngPixelsAsync(path));
        Assert.False(File.Exists(Path.ChangeExtension(path, ".xmp")));
    }

    [Fact]
    public async Task SyncCopiesOnlySelectedGroupsAcrossTheSelectionAsOneUndoableEdit()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var source = await library.AddPhotoAsync("sync-source.png");
        var destination = await library.AddPhotoAsync("sync-destination.png");
        var main = library.Main;

        var sourceRecipe = ImageEditService.ReadEditParameters(source.FilePath);
        sourceRecipe.Exposure = 0.6;
        var sourceIdentity = await FileEditTransaction.ReadIdentityAsync(source.FilePath);
        Assert.True(await main.ApplyComposedRecipeAsync(
            source, sourceRecipe, sourceIdentity, "source edit"), main.StatusText);

        var destinationRecipe = ImageEditService.ReadEditParameters(destination.FilePath);
        destinationRecipe.Effect = PhotoEffect.Sepia;
        var destinationIdentity = await FileEditTransaction.ReadIdentityAsync(destination.FilePath);
        Assert.True(await main.ApplyComposedRecipeAsync(
            destination, destinationRecipe, destinationIdentity, "destination effect"), main.StatusText);
        var destinationBeforeSync = ImageEditService.ReadEditParameters(destination.FilePath);

        Assert.True(await main.SyncEditGroupsAsync(
            source, [source, destination], EditSettingGroup.Tone), main.StatusText);
        var synchronized = ImageEditService.ReadEditParameters(destination.FilePath);
        Assert.Equal(0.6, synchronized.Exposure);
        Assert.Equal(PhotoEffect.Sepia, synchronized.Effect);

        Assert.Equal(EditHistoryStatus.Applied, (await main.EditHistory.UndoAsync()).Status);
        var undone = ImageEditService.ReadEditParameters(destination.FilePath);
        Assert.Equal(destinationBeforeSync.Exposure, undone.Exposure);
        Assert.Equal(PhotoEffect.Sepia, undone.Effect);
    }
}
