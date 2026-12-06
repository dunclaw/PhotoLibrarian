// Copyright (c) Duncan Lawler. All Rights Reserved.
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Services;
using Windows.Graphics.Imaging;
using XmpCore;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class ViewerCropSafetyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingRetouchBlocksViewerCropBeforeBackupEvenWhenItArrivesAfterPreflight(bool arrivingDuringApply)
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var photo = await library.AddPhotoAsync("retouch.png");
        var path = photo.FilePath;
        var token = TestContext.Current.CancellationToken;
        var fixture = Path.Combine(library.Root, "with-retouch.png");
        File.Copy(path, fixture);
        await ImageEditService.WritePendingRecipeAsync(fixture, new EditParameters
        {
            RetouchStrokes = [new(32, 24, 2, [new(12, 12)])]
        }, token);
        var expected = await File.ReadAllBytesAsync(fixture, token);

        var main = library.Main;
        var changed = false;
        ViewerCropSource source;
        if (arrivingDuringApply)
        {
            source = await CaptureAsync(path);
            main.EditHistory.Changed += (_, _) =>
            {
                if (!main.EditHistory.IsBusy || changed) return;
                File.Copy(fixture, path, overwrite: true);
                changed = true;
            };
        }
        else
        {
            File.Copy(fixture, path, overwrite: true);
            source = await CaptureAsync(path);
        }

        await main.ApplyViewerCropAsync(source, new BitmapBounds { X = 6, Y = 5, Width = 20, Height = 14 });

        Assert.Equal(arrivingDuringApply, changed);
        Assert.Equal(ResourceStrings.Get(arrivingDuringApply
            ? "ViewerCropBlockedPreviewChanged" : "ViewerCropBlockedPendingRetouch"), main.StatusText);
        await AssertNoCropAsync(library, path, expected, token);
        var recipe = ImageEditService.ReadEditParameters(path);
        Assert.Single(recipe.RetouchStrokes);
        var rendered = await ViewerEffectService.RenderAsync(path, recipe, token);
        Assert.Equal((32u, 24u), (rendered.Width, rendered.Height));
    }

    [Theory]
    [InlineData(".tiff", false)]
    [InlineData(".bmp", false)]
    [InlineData(".tiff", true)]
    public async Task ReadOnlyCropDoesNotProduceADerivativeThatWouldDropAnOwnedRecipe(
        string extension, bool sidecarReadOnly)
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var path = Path.Combine(library.Photos, "source" + extension);
        var token = TestContext.Current.CancellationToken;
        await WicTestImage.CreateAsync(path, 32, 24);
        await ImageEditService.WritePendingRecipeAsync(path,
            new EditParameters { RotationAngle = 90, Brightness = .1, Effect = PhotoEffect.Sepia }, token);
        var sidecar = Path.ChangeExtension(path, ".xmp");
        var originalSidecar = await File.ReadAllBytesAsync(sidecar, token);
        var original = await File.ReadAllBytesAsync(path, token);
        var protectedPath = sidecarReadOnly ? sidecar : path;
        var attributes = File.GetAttributes(protectedPath);
        File.SetAttributes(protectedPath, attributes | FileAttributes.ReadOnly);
        try
        {
            var bounds = new BitmapBounds { X = 5, Y = 18, Width = 13, Height = 10 };
            await library.Main.ApplyViewerCropAsync(await CaptureAsync(path), bounds);

            Assert.Equal(ResourceStrings.Get("ViewerCropBlockedPendingSidecarRecipe"), library.Main.StatusText);
            await AssertNoCropAsync(library, path, original, token);
            Assert.Equal(originalSidecar, await File.ReadAllBytesAsync(sidecar, token));
            var result = await CropService.CropImageAsync(path, bounds);
            Assert.Equal(CropBlockReason.PendingSidecarRecipe, result.BlockReason);
            Assert.Null(result.CopyPath);
        }
        finally
        {
            File.SetAttributes(protectedPath, attributes);
        }
    }

    [Fact]
    public async Task ReadOnlyPngCropStillCreatesASeparateCopyWithItsEmbeddedRecipe()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var path = (await library.AddPhotoAsync("original.png")).FilePath;
        var token = TestContext.Current.CancellationToken;
        var recipe = new EditParameters { Brightness = .1, Effect = PhotoEffect.Sepia };
        await ImageEditService.WritePendingRecipeAsync(path, recipe, token);
        await MetadataWriterService.WriteCaptionAsync(path, "Fixture caption");
        var original = await File.ReadAllBytesAsync(path, token);
        var displayed = await ViewerEffectService.RenderAsync(path, recipe, token);
        var bounds = new BitmapBounds { X = 4, Y = 7, Width = 19, Height = 11 };

        var attributes = File.GetAttributes(path);
        File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
        try
        {
            await library.Main.ApplyViewerCropAsync(await CaptureAsync(path), bounds);

            var copy = Path.Combine(library.Photos, "original-cropped.png");
            Assert.NotNull(await library.Images.GetByPathAsync(copy));
            Assert.Equal("Fixture caption", new MetadataReaderService().ReadMetadata(copy).Caption);
            var saved = ImageEditService.ReadEditParameters(copy);
            Assert.Equal(recipe.Brightness, saved.Brightness);
            Assert.Equal(recipe.Effect, saved.Effect);
            var cropped = await ViewerEffectService.RenderAsync(copy, saved, token);
            Assert.Equal((bounds.Width, bounds.Height), (cropped.Width, cropped.Height));
            var expected = new byte[bounds.Width * bounds.Height * 4];
            for (var y = 0; y < bounds.Height; y++)
            {
                var row = (int)bounds.Width * 4;
                Array.Copy(displayed.Pixels, (int)((bounds.Y + y) * displayed.Width + bounds.X) * 4,
                    expected, y * row, row);
            }
            Assert.Equal(expected, cropped.Pixels);
            Assert.Equal(original, await File.ReadAllBytesAsync(path, token));
            Assert.False(library.Main.EditHistory.CanUndo);
        }
        finally
        {
            File.SetAttributes(path, attributes);
        }
    }

    [Theory]
    [InlineData(".tiff", false)]
    [InlineData(".bmp", true)]
    public async Task ReadOnlyCropStillCreatesACopyWithoutActiveSidecarEdits(string extension, bool neutralRecipe)
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var path = Path.Combine(library.Photos, "source" + extension);
        var token = TestContext.Current.CancellationToken;
        await WicTestImage.CreateAsync(path, 32, 24);
        if (neutralRecipe)
            await ImageEditService.WritePendingRecipeAsync(path, new EditParameters(), token);

        var original = await File.ReadAllBytesAsync(path, token);
        var attributes = File.GetAttributes(path);
        File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
        try
        {
            await library.Main.ApplyViewerCropAsync(await CaptureAsync(path),
                new BitmapBounds { X = 4, Y = 7, Width = 19, Height = 11 });

            var copy = Path.Combine(library.Photos, "source-cropped" + extension);
            Assert.NotNull(await library.Images.GetByPathAsync(copy));
            Assert.Equal((19u, 11u), await WicTestImage.ReadSizeAsync(copy));
            Assert.Equal(original, await File.ReadAllBytesAsync(path, token));
            Assert.False(library.Main.EditHistory.CanUndo);
        }
        finally
        {
            File.SetAttributes(path, attributes);
        }
    }

    [Theory]
    [InlineData(90, false)]
    [InlineData(180, false)]
    [InlineData(270, false)]
    [InlineData(-90, true)]
    public async Task QuarterTurnCropReopensAsTheSelectedRenderedPixels(double angle, bool readOnly)
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var path = (await library.AddPhotoAsync("rotated.png")).FilePath;
        var token = TestContext.Current.CancellationToken;
        var recipe = new EditParameters { RotationAngle = angle, Effect = PhotoEffect.Sepia, Brightness = .1 };
        await ImageEditService.WritePendingRecipeAsync(path, recipe, token);
        await MetadataWriterService.WriteCaptionAsync(path, "Rotated crop");
        var original = await File.ReadAllBytesAsync(path, token);
        var displayed = await ViewerEffectService.RenderAsync(path, recipe, token);
        var bounds = new BitmapBounds { X = 5, Y = 9, Width = 17, Height = 11 };
        var attributes = File.GetAttributes(path);
        if (readOnly) File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
        try
        {
            await library.Main.ApplyViewerCropAsync(await CaptureAsync(path), bounds);

            var destination = readOnly ? Path.Combine(library.Photos, "rotated-cropped.png") : path;
            var saved = ImageEditService.ReadEditParameters(destination);
            Assert.Equal(angle, saved.RotationAngle);
            Assert.Equal(recipe.Brightness, saved.Brightness);
            Assert.Equal(recipe.Effect, saved.Effect);
            Assert.Equal("Rotated crop", new MetadataReaderService().ReadMetadata(destination).Caption);
            var cropped = await ViewerEffectService.RenderAsync(destination, saved, token);
            Assert.Equal((bounds.Width, bounds.Height), (cropped.Width, cropped.Height));
            for (var y = 0; y < bounds.Height; y++)
            {
                var row = (int)bounds.Width * 4;
                Assert.True(displayed.Pixels.AsSpan((int)((bounds.Y + y) * displayed.Width + bounds.X) * 4, row)
                    .SequenceEqual(cropped.Pixels.AsSpan(y * row, row)), $"Crop row {y} mismatched.");
            }
            if (readOnly)
            {
                Assert.False(library.Main.EditHistory.CanUndo);
                Assert.Equal(original, await File.ReadAllBytesAsync(path, token));
            }
            else
            {
                var baked = await File.ReadAllBytesAsync(path, token);
                Assert.Equal(EditHistoryStatus.Applied, (await library.Main.EditHistory.UndoAsync()).Status);
                Assert.Equal(original, await File.ReadAllBytesAsync(path, token));
                Assert.True(await library.Main.BackupService.HasBackupAsync(path));
                Assert.Equal(EditHistoryStatus.Applied, (await library.Main.EditHistory.RedoAsync()).Status);
                Assert.Equal(baked, await File.ReadAllBytesAsync(path, token));
            }
        }
        finally
        {
            if (readOnly) File.SetAttributes(path, attributes);
        }
    }

    [Fact]
    public async Task VignetteRemainsPendingAndCentersOnTheActualQuarterTurnCrop()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var path = (await library.AddPhotoAsync("vignette-crop.png")).FilePath;
        var token = TestContext.Current.CancellationToken;
        var baseline = new EditParameters { RotationAngle = 90 };
        var recipe = baseline.Clone();
        recipe.Vignette = new() { Amount = -1, Feather = 1, Roundness = 0.2, HighlightPriority = 0 };
        await ImageEditService.WritePendingRecipeAsync(path, recipe, token);
        var original = await File.ReadAllBytesAsync(path, token);
        var beforeCrop = await ViewerEffectService.RenderAsync(path, baseline, token);
        var oldFrame = await ViewerEffectService.RenderAsync(path, recipe, token);
        var bounds = new BitmapBounds { X = 3, Y = 5, Width = 13, Height = 9 };
        await library.Main.ApplyViewerCropAsync(await CaptureAsync(path), bounds);

        var retained = ImageEditService.ReadEditParameters(path);
        Assert.True(EditRecipeComposer.ContentEquals(recipe, retained));
        var newFrame = await ViewerEffectService.RenderAsync(path, retained, token);
        var cropped = await ViewerEffectService.RenderAsync(path, baseline, token);
        Assert.Equal((13u, 9u), (newFrame.Width, newFrame.Height));
        for (var y = 0; y < bounds.Height; y++)
        {
            var start = (int)((bounds.Y + y) * beforeCrop.Width + bounds.X) * 4;
            var rowSize = (int)bounds.Width * 4;
            Assert.True(beforeCrop.Pixels.AsSpan(start, rowSize).SequenceEqual(cropped.Pixels.AsSpan(y * rowSize, rowSize)));
        }
        var center = (4 * 13 + 6) * 4;
        var previousCenter = ((5 + 4) * (int)oldFrame.Width + 3 + 6) * 4;
        Assert.Equal(cropped.Pixels[center..(center + 4)], newFrame.Pixels[center..(center + 4)]);
        Assert.NotEqual(oldFrame.Pixels[previousCenter], newFrame.Pixels[center]);
        Assert.True(newFrame.Pixels[0] < cropped.Pixels[0]);
        Assert.Equal(EditHistoryStatus.Applied, (await library.Main.EditHistory.UndoAsync()).Status);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, token));
    }

    [Fact]
    public async Task QuarterTurnCropMapsThroughExifOrientationBeforeRecipeRotation()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var path = Path.Combine(library.Photos, "oriented.tiff");
        await WicTestImage.CreateAsync(path, 46, 30, jpeg: false,
            (x, y) => ((byte)(x * 5), (byte)(y * 7), (byte)(x + y)));
        await EmbeddedMetadataWriter.WriteAsync(path, orientation: 6);
        var token = TestContext.Current.CancellationToken;
        var recipe = new EditParameters { RotationAngle = 90 };
        await ImageEditService.WritePendingRecipeAsync(path, recipe, token);
        var displayed = await ViewerEffectService.RenderAsync(path, recipe, token);
        Assert.Equal((46u, 30u), (displayed.Width, displayed.Height));
        var bounds = new BitmapBounds { X = 28, Y = 11, Width = 13, Height = 9 };

        await library.Main.ApplyViewerCropAsync(await CaptureAsync(path), bounds);

        Assert.Equal((9u, 13u), await WicTestImage.ReadSizeAsync(path));
        var retained = ImageEditService.ReadEditParameters(path);
        var cropped = await ViewerEffectService.RenderAsync(path, retained, token);
        Assert.Equal((13u, 9u), (cropped.Width, cropped.Height));
        for (var y = 0; y < 9; y++)
            Assert.True(displayed.Pixels.AsSpan(((11 + y) * 46 + 28) * 4, 13 * 4)
                .SequenceEqual(cropped.Pixels.AsSpan(y * 13 * 4, 13 * 4)));
    }

    [Theory]
    [InlineData(12)]
    [InlineData(89.999)]
    public async Task UnsupportedPendingRotationDoesNotWriteOrBackUp(double angle)
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var path = (await library.AddPhotoAsync("angled.png")).FilePath;
        var token = TestContext.Current.CancellationToken;
        await ImageEditService.WritePendingRecipeAsync(path, new EditParameters { RotationAngle = angle }, token);
        var original = await File.ReadAllBytesAsync(path, token);

        await library.Main.ApplyViewerCropAsync(await CaptureAsync(path),
            new BitmapBounds { X = 4, Y = 7, Width = 19, Height = 11 });

        Assert.Equal(ResourceStrings.Get("ViewerCropBlockedUnsupportedTransform"), library.Main.StatusText);
        await AssertNoCropAsync(library, path, original, token);
    }

    [Fact]
    public async Task StaleSidecarAfterReadOnlyPreviewDoesNotCreateACopy()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var path = Path.Combine(library.Photos, "stale.tiff");
        var token = TestContext.Current.CancellationToken;
        await WicTestImage.CreateAsync(path, 32, 24);
        var source = await CaptureAsync(path);
        await ImageEditService.WritePendingRecipeAsync(path, new EditParameters { RotationAngle = 180 }, token);
        var original = await File.ReadAllBytesAsync(path, token);
        var attributes = File.GetAttributes(path);
        File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
        try
        {
            await library.Main.ApplyViewerCropAsync(source, new BitmapBounds { Width = 19, Height = 11 });

            Assert.Equal(ResourceStrings.Get("ViewerCropBlockedPreviewChanged"), library.Main.StatusText);
            await AssertNoCropAsync(library, path, original, token);
        }
        finally { File.SetAttributes(path, attributes); }
    }

    [Fact]
    public async Task StagedCropRejectsAChangedEffectiveRecipeEvenWhenThePhotoAndSidecarBytesMatch()
    {
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var path = (await library.AddPhotoAsync("companion.png")).FilePath;
        var token = TestContext.Current.CancellationToken;
        await ImageEditService.WritePendingRecipeAsync(path,
            new EditParameters { RotationAngle = 90, Effect = PhotoEffect.Sepia }, token);
        var packet = XmpMetaFactory.Create();
        EditParametersSerializer.WriteToXmp(packet,
            new EditParameters { RotationAngle = 90, Effect = PhotoEffect.Cyanotype });
        await File.WriteAllTextAsync(Path.ChangeExtension(path, ".xmp"),
            XmpMetaFactory.SerializeToString(packet, new XmpCore.Options.SerializeOptions()), token);
        var source = await CaptureAsync(path);
        Assert.Equal(PhotoEffect.Cyanotype, source.Grid.Recipe.Effect);
        var original = await File.ReadAllBytesAsync(path, token);
        var companion = Path.ChangeExtension(path, ".cr3");
        await File.WriteAllBytesAsync(companion, [1, 2, 3], token);
        Assert.Equal(source.Identity, await FileEditTransaction.ReadIdentityAsync(path, token));
        Assert.Equal(PhotoEffect.Sepia, ImageEditService.ReadEditParameters(path).Effect);

        await library.Main.ApplyViewerCropAsync(source, new BitmapBounds { Width = 19, Height = 11 });

        Assert.Equal(ResourceStrings.Get("ViewerCropBlockedPreviewChanged"), library.Main.StatusText);
        await AssertNoCropAsync(library, path, original, token);
    }

    internal static async Task<ViewerCropSource> CaptureAsync(string path)
    {
        var token = TestContext.Current.CancellationToken;
        var (grid, identity) = await FileEditTransaction.ReadWithIdentityAsync(path, async () =>
        {
            var recipe = ImageEditService.ReadEditParameters(path);
            var displayed = await ViewerEffectService.RenderAsync(path, recipe, token);
            return new ViewerCropGrid(displayed.Width, displayed.Height, recipe);
        }, token);
        return new(path, Assert.IsType<string>(identity), grid);
    }

    private static async Task AssertNoCropAsync(StabilizedVideoLibraryTests.LibraryFixture library,
        string path, byte[] original, CancellationToken token)
    {
        Assert.Equal(original, await File.ReadAllBytesAsync(path, token));
        Assert.Empty(Directory.EnumerateFiles(library.Photos, "*-cropped*"));
        Assert.Equal(0, library.Main.BackupService.GetTotalBackupSize());
        Assert.False(library.Main.EditHistory.CanUndo);
    }
}
