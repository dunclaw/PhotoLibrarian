// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.Graphics.Canvas;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Services;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class ImageRenderParityTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), $"PhotoLibrarian-RenderParity-{Guid.NewGuid():N}");

    public ImageRenderParityTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(6, true)]
    [InlineData(7, true)]
    [InlineData(8, true)]
    public async Task RasterEditorAndRecipeThumbnailHonorEveryExifOrientation(
        ushort orientation, bool swapsAxes)
    {
        var path = Path.Combine(_directory, $"orientation-{orientation}.jpg");
        await RenderQualityFixtures.WriteImageAsync(path, 61, 37,
            RenderQualityFixtures.CreatePixels(RenderQualityFixtureKind.Gradient, 61, 37),
            dpi: 300, orientation: orientation, jpeg: true);
        var original = await File.ReadAllBytesAsync(path);

        using var device = new CanvasDevice();
        using var editor = await ImageEditRenderer.LoadOrientedAsync(device, path);
        Assert.Equal(swapsAxes ? 37u : 61u, editor.SizeInPixels.Width);
        Assert.Equal(swapsAxes ? 61u : 37u, editor.SizeInPixels.Height);

        using var file = File.OpenRead(path);
        var decoder = await BitmapDecoder.CreateAsync(file.AsRandomAccessStream());
        var expected = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform(),
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage);
        Assert.Equal(expected.DetachPixelData(), editor.GetPixelBytes());

        var thumbnail = await EffectThumbnailSession.RenderRecipeThumbnailAsync(
            path, new(), 31, CancellationToken.None);
        Assert.Equal(swapsAxes ? 19 : 31, thumbnail.Width);
        Assert.Equal(swapsAxes ? 31 : 19, thumbnail.Height);
        var expectedThumbnail = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform { ScaledWidth = 31, ScaledHeight = 19 },
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage);
        Assert.Equal(expectedThumbnail.DetachPixelData(), thumbnail.Pixels);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task EveryPhotoEffectMatchesSourceResolutionPreviewSaveAndPngReopen()
    {
        foreach (var effect in Enum.GetValues<PhotoEffect>())
        {
            foreach (var alpha in new[] { false, true })
            {
                var name = $"effect-{effect}-{alpha}.png";
                var parameters = new EditParameters
                {
                    Effect = effect, Exposure = alpha ? 0 : .2,
                    Temperature = alpha ? 0 : -.1, RotationAngle = 13
                };
                await AssertPreviewSaveParityAsync(name, 37, 23,
                    RenderQualityFixtures.CreatePixels(RenderQualityFixtureKind.Gradient, 37, 23, alpha: alpha),
                    parameters);
                var path = Path.Combine(_directory, name);
                using var device = new CanvasDevice();
                var beforeEncoding = await ImageEditRenderer.RenderToPixelsAsync(device, path, parameters);
                await ImageEditRenderer.RenderToFileAsync(path, parameters, device);
                var reopened = await RenderQualityFixtures.ReadPngPixelsAsync(path);
                Assert.Equal(beforeEncoding.Pixels.Length, reopened.Length);
                for (var i = 0; i < reopened.Length; i++)
                    Assert.True(Math.Abs(beforeEncoding.Pixels[i] - reopened[i]) <= (i % 4 == 3 ? 0 : 1),
                        $"{effect}, byte {i}, alpha {reopened[i / 4 * 4 + 3]}: expected {beforeEncoding.Pixels[i]}, reopened {reopened[i]}");
            }
        }
    }

    [Fact]
    public async Task SourceDetailThumbnailUsesTheSameSourceScaleAsAFittedPreview()
    {
        const int width = 128, height = 80, size = 32;
        var path = Path.Combine(_directory, "source-detail-thumbnail.png");
        await RenderQualityFixtures.WriteImageAsync(path, width, height,
            RenderQualityFixtures.CreatePixels(RenderQualityFixtureKind.FineTexture, width, height, alpha: true));
        var recipe = new EditParameters { Dehaze = -0.65, Texture = 0.8 };
        var token = TestContext.Current.CancellationToken;
        using var device = new CanvasDevice();
        using var source = await ImageEditRenderer.LoadOrientedAsync(device, path);
        using var preview = new CanvasRenderTarget(device, size, size * height / width, 96);
        using (var draw = preview.CreateDrawingSession())
        {
            draw.Clear(ImageEditRenderer.GetBackgroundColor(path));
            ImageEditRenderPass.Draw(draw, source, recipe, new(width, height), Matrix3x2.CreateScale((float)size / width));
        }

        var thumbnail = await EffectThumbnailSession.RenderRecipeThumbnailAsync(path, recipe, size, token);
        Assert.Equal((size, size * height / width), (thumbnail.Width, thumbnail.Height));
        Assert.Equal(preview.GetPixelBytes(), thumbnail.Pixels);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EffectThumbnailSession.RenderRecipeThumbnailAsync(path, recipe, size, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ViewerEffectService.RenderAsync(path, recipe, cancelled.Token));
    }

    [Theory]
    [InlineData(true, 0, 88, 88, 60)]
    [InlineData(true, 0, 44, 44, 30)]
    [InlineData(false, 90, 128, 80, 128)]
    [InlineData(false, 90, 64, 40, 64)]
    public async Task LegacyCropFieldsDoNotReframeRasterThumbnails(
        bool bakeCrop, double angle, int maximumDimension, int expectedWidth, int expectedHeight)
    {
        var path = Path.Combine(_directory, "legacy-crop.png");
        var token = TestContext.Current.CancellationToken;
        await RenderQualityFixtures.WriteImageAsync(path, 128, 80,
            RenderQualityFixtures.CreatePixels(RenderQualityFixtureKind.Gradient, 128, 80));
        if (bakeCrop)
        {
            var baked = await CropService.CropImageAsync(path,
                new BitmapBounds { X = 21, Y = 7, Width = 88, Height = 60 });
            Assert.Equal((88u, 60u), (baked.Width, baked.Height));
        }
        var baseline = new EditParameters { Effect = PhotoEffect.BlackAndWhite, RotationAngle = angle };
        var legacy = baseline.Clone();
        legacy.Crop = new CropRect { Left = .25, Top = .125, Width = .5, Height = .5 };
        await ImageEditService.WritePendingRecipeAsync(path, legacy, token);
        var original = await File.ReadAllBytesAsync(path, token);
        var stored = ImageEditService.ReadEditParameters(path);

        var viewer = await ViewerEffectService.RenderAsync(path, stored, token);
        var expectedViewer = await ViewerEffectService.RenderAsync(path, baseline, token);
        Assert.Equal(bakeCrop ? (88u, 60u) : (80u, 128u), (viewer.Width, viewer.Height));
        Assert.Equal(expectedViewer.Pixels, viewer.Pixels);

        using var device = CreateGraphicsDevice();
        using var source = await ImageEditRenderer.LoadOrientedAsync(device, path);
        var sourceSize = new Vector2(source.SizeInPixels.Width, source.SizeInPixels.Height);
        var extent = EditEffectGraph.ComputeOutputExtent(sourceSize.X, sourceSize.Y, angle);
        var scale = (float)expectedWidth / viewer.Width;
        var transform = Matrix3x2.CreateTranslation(extent.Offset) * Matrix3x2.CreateScale(scale);
        using var editor = new CanvasRenderTarget(device, expectedWidth, expectedHeight, 96);
        using (var session = editor.CreateDrawingSession())
        {
            session.Clear(Microsoft.UI.Colors.Transparent);
            ImageEditRenderPass.Draw(session, source, stored, sourceSize, transform);
        }
        using var comparison = new CanvasRenderTarget(device, expectedWidth, expectedHeight, 96);
        using (var session = comparison.CreateDrawingSession())
        {
            session.Clear(Microsoft.UI.Colors.Transparent);
            EditorComparisonRenderer.Draw(session, source, source, stored, EditorComparisonMode.After,
                new EditorViewport(), new Vector2(expectedWidth, expectedHeight), .5f);
        }
        Assert.Equal(editor.GetPixelBytes(), comparison.GetPixelBytes());
        if (scale == 1)
            Assert.Equal(viewer.Pixels, editor.GetPixelBytes());

        var thumbnail = await EffectThumbnailSession.RenderRecipeThumbnailAsync(path, stored, maximumDimension, token);
        var expected = await EffectThumbnailSession.RenderRecipeThumbnailAsync(path, baseline, maximumDimension, token);
        Assert.Equal((expectedWidth, expectedHeight), (thumbnail.Width, thumbnail.Height));
        Assert.Equal(expected.Pixels, thumbnail.Pixels);
        if (scale == 1)
            Assert.Equal(viewer.Pixels, thumbnail.Pixels);

        var gallery = Assert.IsAssignableFrom<IReadOnlyList<EffectThumbnail>>(
            await new EffectThumbnailSession().RequestAsync(path, stored));
        var selected = Assert.Single(gallery, item => item.Effect == stored.Effect);
        Assert.Equal(((int)viewer.Width, (int)viewer.Height), (selected.Width, selected.Height));
        Assert.Equal(viewer.Pixels, selected.Pixels);

        var thumbnailPng = await RecipeThumbnailService.GetThumbnailStreamAsync(path, maximumDimension, token);
        Assert.NotNull(thumbnailPng);
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(thumbnailPng.AsBuffer()).AsTask(token);
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token);
        Assert.Equal(((uint)expectedWidth, (uint)expectedHeight), (decoder.PixelWidth, decoder.PixelHeight));
        var pixels = await decoder.GetPixelDataAsync().AsTask(token);
        Assert.Equal(thumbnail.Pixels, pixels.DetachPixelData());

        var export = await ImageExportService.ExportAsync([path], _directory,
            new ImageExportOptions { Size = maximumDimension, Quality = 100 }, cancellationToken: token,
            renderRecipe: async (file, recipe, ct) =>
            {
                var rendered = await ViewerEffectService.RenderAsync(file, recipe, ct);
                Assert.Equal((viewer.Width, viewer.Height), (rendered.Width, rendered.Height));
                Assert.Equal(viewer.Pixels, rendered.Pixels);
                return new(rendered.Width, rendered.Height, rendered.Pixels);
            });
        Assert.Empty(export.Failures);
        Assert.Equal(((uint)expectedWidth, (uint)expectedHeight),
            await WicTestImage.ReadSizeAsync(Assert.Single(export.ExportedPaths)));
        Assert.Equal(original, await File.ReadAllBytesAsync(path, token));
        Assert.True(EditRecipeComposer.ContentEquals(legacy, ImageEditService.ReadEditParameters(path)));
    }

    [Fact]
    public async Task RawOnlyRecipeFieldsLeaveLegacyRasterPixelsUnchanged()
    {
        var path = Path.Combine(_directory, "legacy.png");
        await RenderQualityFixtures.WriteImageAsync(path, 47, 31,
            RenderQualityFixtures.CreatePixels(RenderQualityFixtureKind.Gradient, 47, 31));
        using var device = new CanvasDevice();
        var parameters = new EditParameters { Exposure = 0.35, Sharpness = 0.4, RotationAngle = 7 };
        var baseline = await ImageEditRenderer.RenderToPixelsAsync(device, path, parameters);
        parameters.RawExposureEv = 8;
        parameters.RawWhitePoint = 16;
        var dormant = await ImageEditRenderer.RenderToPixelsAsync(device, path, parameters);
        Assert.Equal(baseline.Pixels, dormant.Pixels);
        Assert.Equal(baseline.Width, dormant.Width);
        Assert.Equal(baseline.Height, dormant.Height);
    }

    [Fact]
    public async Task RawReferenceUploadAndDrawPreserveSourcePixelsBeforeViewportScaling()
    {
        float[] input = [0, 0, 0, 0.18f, 0.18f, 0.18f, 1, 1, 1, 2, 2, 2, 3, 3, 3, 4, 4, 4];
        var result = await RawToneMappingService.RenderAsync(input, 3, 2, new EditParameters());
        var bytes = result.ToPreviewBgra8();
        using var device = new CanvasDevice();
        using var bitmap = CanvasBitmap.CreateFromBytes(device, bytes, result.Width, result.Height,
            Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Premultiplied);
        using var target = new CanvasRenderTarget(device, result.Width, result.Height, 96);
        using (var session = target.CreateDrawingSession())
            ImageEditRenderPass.DrawRawPreview(session, bitmap, Matrix3x2.Identity);
        Assert.Equal(bytes, target.GetPixelBytes());
        using var scaled = new CanvasRenderTarget(device, result.Width * 2, result.Height * 2, 96);
        using (var session = scaled.CreateDrawingSession())
            ImageEditRenderPass.DrawRawPreview(session, bitmap, Matrix3x2.CreateScale(2));
        Assert.Equal(3u, bitmap.SizeInPixels.Width);
        Assert.Equal(2u, bitmap.SizeInPixels.Height);
        Assert.Equal(6u, scaled.SizeInPixels.Width);
        Assert.Equal(4u, scaled.SizeInPixels.Height);
        Assert.Equal(bytes, bitmap.GetPixelBytes());
    }

    [Fact]
    public async Task OffscreenPreviewAndSaveMatchBeforeEncodingAcrossRecipesAndFixtures()
    {
        var recipes = new (string Name, EditParameters Parameters)[]
        {
            ("neutral", new()),
            ("tone", new()
            {
                Exposure = 0.35, Brightness = 0.08, Contrast = 0.22, Saturation = -0.15,
                Temperature = 0.12, Tint = -0.08, Highlights = -0.2, Shadows = 0.25,
                BlackPoint = 0.03, WhitePoint = 0.96, Midtones = 0.54
            }),
            ("detail", new() { Clarity = 0.25 }),
            ("source-detail", new() { Dehaze = 0.6, Texture = -0.75, RotationAngle = 13 }),
            ("legacy-sharpen", new() { Sharpness = 0.35 }),
            ("unsharp-mask", new()
            {
                SharpeningMode = SharpeningMode.UnsharpMask,
                UnsharpMaskAmount = 0.8,
                UnsharpMaskRadius = 1.4,
                UnsharpMaskThreshold = 0.02
            }),
            ("denoise-unsharp", new()
            {
                NoiseReduction = 0.4,
                SharpeningMode = SharpeningMode.UnsharpMask,
                UnsharpMaskAmount = 0.8,
                UnsharpMaskRadius = 1.4,
                UnsharpMaskThreshold = 0.02
            }),
            ("rotation", new() { RotationAngle = 23 })
        };

        foreach (var fixture in RenderQualityFixtures.Kinds)
        {
            var pixels = RenderQualityFixtures.CreatePixels(fixture, 47, 31);
            foreach (var recipe in recipes)
            {
                await AssertPreviewSaveParityAsync(
                    $"{fixture}-{recipe.Name}.png",
                    47,
                    31,
                    pixels,
                    recipe.Parameters);
            }
        }

        await AssertPreviewSaveParityAsync(
            "portrait-high-dpi-oriented.jpg",
            31,
            47,
            RenderQualityFixtures.CreatePixels(RenderQualityFixtureKind.Gradient, 31, 47),
            new EditParameters { Exposure = 0.2, RotationAngle = 7 },
            dpi: 300,
            orientation: 6);
        await AssertPreviewSaveParityAsync(
            "small-odd-alpha.png",
            7,
            5,
            RenderQualityFixtures.CreatePixels(
                RenderQualityFixtureKind.Edge, 7, 5, alpha: true),
            new EditParameters { RotationAngle = -90 });
    }

    [Fact]
    public async Task NeutralRenderPreservesSourcePixelsExactly()
    {
        const uint width = 19;
        const uint height = 13;
        var sourcePixels = RenderQualityFixtures.CreatePixels(
            RenderQualityFixtureKind.Gradient, width, height);
        var path = Path.Combine(_directory, "neutral.png");
        await RenderQualityFixtures.WriteImageAsync(path, width, height, sourcePixels);

        using var device = CreateGraphicsDevice();
        using var source = await ImageEditRenderer.LoadOrientedAsync(device, path);
        var rendered = await ImageEditRenderer.RenderToPixelsAsync(
            device, path, new EditParameters());

        Assert.Equal(width, rendered.Width);
        Assert.Equal(height, rendered.Height);
        byte[] originalPass;
        using (var target = new CanvasRenderTarget(device, width, height, 96f))
        {
            using (var session = target.CreateDrawingSession())
            {
                session.Clear(Microsoft.UI.Colors.Transparent);
                ImageEditRenderPass.Draw(
                    session,
                    source,
                    new EditParameters(),
                    new Vector2((float)source.Size.Width, (float)source.Size.Height),
                    Matrix3x2.Identity);
            }
            originalPass = target.GetPixelBytes();
        }
        Assert.Equal(originalPass, rendered.Pixels);
        Assert.Same(
            source,
            EditEffectGraph.Build(
                source,
                new Vector2((float)source.Size.Width, (float)source.Size.Height),
                new EditParameters()));
    }

    [Theory]
    [InlineData("png", (byte)0, (byte)0, (byte)0, (byte)0)]
    [InlineData("jpg", (byte)255, (byte)255, (byte)255, (byte)255)]
    public async Task RotatedCanvasCornersFollowFormatAlphaPolicy(
        string extension,
        byte blue,
        byte green,
        byte red,
        byte alpha)
    {
        const uint width = 41;
        const uint height = 29;
        var path = Path.Combine(_directory, $"corners.{extension}");
        await RenderQualityFixtures.WriteImageAsync(
            path,
            width,
            height,
            RenderQualityFixtures.CreatePixels(RenderQualityFixtureKind.Edge, width, height),
            jpeg: extension == "jpg");
        var rendered = await ImageEditRenderer.RenderToPixelsAsync(
            path, new EditParameters { RotationAngle = 23 });

        Assert.Equal((byte)blue, rendered.Pixels[0]);
        Assert.Equal((byte)green, rendered.Pixels[1]);
        Assert.Equal((byte)red, rendered.Pixels[2]);
        Assert.Equal((byte)alpha, rendered.Pixels[3]);
    }

    [Fact]
    public async Task PngSaveCanBeReopenedAndMatchesItsPreEncodingPixels()
    {
        const uint width = 33;
        const uint height = 21;
        var path = Path.Combine(_directory, "reopen.png");
        await RenderQualityFixtures.WriteImageAsync(
            path,
            width,
            height,
            RenderQualityFixtures.CreatePixels(
                RenderQualityFixtureKind.Gradient, width, height, alpha: true));
        var parameters = new EditParameters { Contrast = 0.2, RotationAngle = 19 };
        var beforeEncoding = await ImageEditRenderer.RenderToPixelsAsync(path, parameters);

        var saved = await ImageEditRenderer.RenderToFileAsync(path, parameters);
        var reopened = await RenderQualityFixtures.ReadPngPixelsAsync(path);
        await using var stream = File.OpenRead(path);
        var decoder = await BitmapDecoder.CreateAsync(stream.AsRandomAccessStream());

        Assert.Equal((beforeEncoding.Width, beforeEncoding.Height), saved);
        Assert.Equal(beforeEncoding.Width, decoder.PixelWidth);
        Assert.Equal(beforeEncoding.Height, decoder.PixelHeight);
        Assert.Equal(beforeEncoding.Pixels.Length, reopened.Length);
        for (var index = 0; index < reopened.Length; index++)
        {
            if (index % 4 == 3)
                Assert.Equal(beforeEncoding.Pixels[index], reopened[index]);
            else
                Assert.InRange(Math.Abs(beforeEncoding.Pixels[index] - reopened[index]), 0, 1);
        }
        var orientation = await decoder.BitmapProperties.GetPropertiesAsync(["System.Photo.Orientation"]);
        Assert.Equal((ushort)1, orientation["System.Photo.Orientation"].Value);
    }

    private async Task AssertPreviewSaveParityAsync(
        string fileName,
        uint width,
        uint height,
        byte[] pixels,
        EditParameters parameters,
        double dpi = 96,
        ushort orientation = 1)
    {
        var path = Path.Combine(_directory, fileName);
        await RenderQualityFixtures.WriteImageAsync(path, width, height, pixels, dpi, orientation);
        if (dpi != 96)
        {
            using var stream = File.OpenRead(path);
            var decoder = await BitmapDecoder.CreateAsync(stream.AsRandomAccessStream());
            Assert.InRange(decoder.DpiX, dpi - 1, dpi + 1);
        }

        using var device = CreateGraphicsDevice();
        using var source = await ImageEditRenderer.LoadOrientedAsync(device, path);
        using var duplicateSource = await ImageEditRenderer.LoadOrientedAsync(device, path);
        Assert.Equal(source.GetPixelBytes(), duplicateSource.GetPixelBytes());
        Assert.Equal(
            new Vector2((float)source.Size.Width, (float)source.Size.Height),
            new Vector2(
                (float)source.SizeInPixels.Width,
                (float)source.SizeInPixels.Height));
        if (orientation == 6)
        {
            Assert.Equal((double)height, source.SizeInPixels.Width);
            Assert.Equal((double)width, source.SizeInPixels.Height);
        }
        var sourceWidth = source.SizeInPixels.Width;
        var sourceHeight = source.SizeInPixels.Height;
        var extent = EditEffectGraph.ComputeOutputExtent(
            sourceWidth,
            sourceHeight,
            parameters.RotationAngle);
        using var previewTarget = new CanvasRenderTarget(
            device, extent.Width, extent.Height, 96f);
        using (var session = previewTarget.CreateDrawingSession())
        {
            session.Clear(Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase)
                ? Microsoft.UI.Colors.Transparent
                : Microsoft.UI.Colors.White);
            ImageEditRenderPass.Draw(
                session,
                source,
                parameters,
                new Vector2((float)source.Size.Width, (float)source.Size.Height),
                Matrix3x2.CreateTranslation(extent.Offset));
        }

        var previewPixels = previewTarget.GetPixelBytes();
        using var repeatedTarget = new CanvasRenderTarget(device, extent.Width, extent.Height, 96f);
        using (var session = repeatedTarget.CreateDrawingSession())
        {
            session.Clear(Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase)
                ? Microsoft.UI.Colors.Transparent
                : Microsoft.UI.Colors.White);
            ImageEditRenderPass.Draw(
                session,
                source,
                parameters,
                new Vector2((float)source.Size.Width, (float)source.Size.Height),
                Matrix3x2.CreateTranslation(extent.Offset));
        }

        Assert.Equal(previewPixels, repeatedTarget.GetPixelBytes());
        var savedPixels = await ImageEditRenderer.RenderToPixelsAsync(device, path, parameters);

        Assert.Equal((extent.Width, extent.Height), (savedPixels.Width, savedPixels.Height));
        var firstDifference = Enumerable.Range(0, previewPixels.Length)
            .FirstOrDefault(index => previewPixels[index] != savedPixels.Pixels[index], -1);
        Assert.True(firstDifference < 0, firstDifference < 0
            ? string.Empty
            : $"Pixel mismatch for {fileName} with recipe {parameters}; first difference at byte " +
              $"{firstDifference}: preview={previewPixels[firstDifference]}, save={savedPixels.Pixels[firstDifference]}.");
    }

    private static CanvasDevice CreateGraphicsDevice()
    {
        try
        {
            return new CanvasDevice();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "The source-resolution render parity suite requires a working Win2D graphics device; " +
                "device initialization failures are test failures, not skipped parity results.",
                exception);
        }
    }
}
