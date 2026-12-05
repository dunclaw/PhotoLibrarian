using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using Windows.Graphics.Imaging;
using XmpCore;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class CropMetadataRemapperTests
{
    [Theory]
    [InlineData(".jpg", true)]
    [InlineData(".png", false)]
    [InlineData(".tiff", false)]
    [InlineData(".bmp", false)]
    public async Task CropImage_SupportsAllEditableFormats(string extension, bool jpeg)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"PhotoLibrarian-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var imagePath = Path.Combine(directory, $"image{extension}");
        try
        {
            await WicTestImage.CreateAsync(imagePath, 100, 80, jpeg);

            var result = await CropService.CropImageAsync(
                imagePath,
                new BitmapBounds { X = 25, Y = 20, Width = 50, Height = 40 });

            Assert.Equal((50u, 40u), (result.Width, result.Height));
            Assert.Equal((50u, 40u), await WicTestImage.ReadSizeAsync(imagePath));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task CropImage_ReadOnlyOriginal_LeavesOriginalAndWritesCopy()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"PhotoLibrarian-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var imagePath = Path.Combine(directory, "image.jpg");
        try
        {
            await WicTestImage.CreateAsync(imagePath, 100, 80, true);
            File.SetAttributes(imagePath, FileAttributes.ReadOnly);

            var result = await CropService.CropImageAsync(
                imagePath,
                new BitmapBounds { X = 25, Y = 20, Width = 50, Height = 40 });

            Assert.Equal((100u, 80u), await WicTestImage.ReadSizeAsync(imagePath));
            Assert.True(new FileInfo(imagePath).IsReadOnly);
            Assert.Equal(Path.Combine(directory, "image-cropped.jpg"), result.CopyPath);
            Assert.Equal((50u, 40u), await WicTestImage.ReadSizeAsync(result.CopyPath!));
        }
        finally
        {
            File.SetAttributes(imagePath, FileAttributes.Normal);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void RemapFaceRegion_ClipsPartialRegionAndDropsOutsideRegion()
    {
        var crop = new CropRectangle(25, 20, 50, 40);
        var partial = CropMetadataRemapper.RemapFaceRegion(
            new FaceRegion { X = 0.1, Y = 0.25, Width = 0.4, Height = 0.5 },
            100,
            80,
            crop);

        Assert.NotNull(partial);
        Assert.Equal(0, partial.X, 6);
        Assert.Equal(0, partial.Y, 6);
        Assert.Equal(0.5, partial.Width, 6);
        Assert.Equal(1, partial.Height, 6);

        Assert.Null(CropMetadataRemapper.RemapFaceRegion(
            new FaceRegion { X = 0, Y = 0, Width = 0.1, Height = 0.1 },
            100,
            80,
            crop));
    }

    [Fact]
    public void OrientExifLocations_RotatesCentersAndDimensionsIntoDisplayCoordinates()
    {
        Assert.Equal(
            [49, 20],
            CropMetadataRemapper.OrientSubjectLocation([20, 30], 100, 80, orientation: 6));
        Assert.Equal(
            [49, 20, 20, 10],
            CropMetadataRemapper.OrientSubjectArea([20, 30, 10, 20], 100, 80, orientation: 6));
    }

    [Fact]
    public async Task CropImage_RemapEmbeddedAndSidecarMwgRegionsAndExifLocations()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"PhotoLibrarian-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var imagePath = Path.Combine(directory, "portrait.jpg");
        var sidecarPath = Path.ChangeExtension(imagePath, ".xmp");

        try
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            await WicTestImage.CreateAsync(imagePath, 100, 80, jpeg: true);
            var metadata = new PhotoFaceMetadata(
                100,
                80,
                [
                    new PortableFaceMetadata(
                        1,
                        0.3,
                        0.25,
                        0.4,
                        0.5,
                        "Alex",
                        true,
                        false,
                        ["Sam"]),
                    new PortableFaceMetadata(
                        2,
                        0,
                        0,
                        0.1,
                        0.1,
                        "Outside",
                        true,
                        false,
                        [])
                ]);
            await new FaceMetadataStore().WriteAsync(
                imagePath,
                metadata,
                cancellationToken);

            var rawPath = Path.Combine(directory, "portrait.cr3");
            await File.WriteAllBytesAsync(rawPath, [1, 2, 3], cancellationToken);
            await new FaceMetadataStore().WriteAsync(rawPath, metadata, cancellationToken);
            var ownedSidecar =
                FaceMetadataStore.GetSidecarPathForImage(imagePath);
            File.Move(Path.ChangeExtension(rawPath, ".xmp"), ownedSidecar);
            sidecarPath = ownedSidecar;

            var result = await CropService.CropImageAsync(
                imagePath,
                new BitmapBounds { X = 25, Y = 20, Width = 50, Height = 40 });

            Assert.Equal((uint)50, result.Width);
            Assert.Equal((uint)40, result.Height);
            Assert.Equal((50u, 40u), await WicTestImage.ReadSizeAsync(imagePath));
            AssertRemappedXmp(XmpMetaFactory.ParseFromString(
                await File.ReadAllTextAsync(sidecarPath, cancellationToken)));
            var restoredReview = Assert.Single(
                new FaceMetadataStore().Read(imagePath).Faces);
            Assert.True(restoredReview.SuggestionsHidden);
            Assert.Equal(["Sam"], restoredReview.RejectedPersonNames);
            Assert.Equal(0.1, restoredReview.X, 6);
            Assert.Equal(0, restoredReview.Y, 6);
            Assert.Equal(0.8, restoredReview.Width, 6);
            Assert.Equal(1, restoredReview.Height, 6);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task CropImage_UsesDisplayCoordinatesForOrientedTiff()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"PhotoLibrarian-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var imagePath = Path.Combine(directory, "oriented.tiff");
        var cancellationToken = TestContext.Current.CancellationToken;

        try
        {
            await WicTestImage.CreateAsync(imagePath, 100, 80, jpeg: false,
                (x, y) => ((byte)(x + y), (byte)y, (byte)x));
            await EmbeddedMetadataWriter.WriteAsync(imagePath, orientation: 6);
            var before = await WindowsImagingCodec.DecodeAsync(imagePath, cancellationToken: cancellationToken);
            Assert.Equal((80u, 100u), (before.Width, before.Height));

            var result = await CropService.CropImageAsync(
                imagePath,
                new BitmapBounds { X = 5, Y = 20, Width = 70, Height = 75 });

            Assert.Equal((70u, 75u), (result.Width, result.Height));
            Assert.Equal((70u, 75u), await WicTestImage.ReadSizeAsync(imagePath));
            var cropped = await WindowsImagingCodec.DecodeAsync(imagePath, cancellationToken: cancellationToken);
            Assert.Equal((70u, 75u), (cropped.Width, cropped.Height));
            for (var y = 0; y < 75; y++)
                Assert.True(before.Pixels.AsSpan(((20 + y) * 80 + 5) * 4, 70 * 4)
                    .SequenceEqual(cropped.Pixels.AsSpan(y * 70 * 4, 70 * 4)));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static void AssertRemappedXmp(IXmpMeta xmp)
    {
        Assert.Equal(1, xmp.CountArrayItems(MicrosoftPeopleTags.Namespace, MicrosoftPeopleTags.RegionsPath));
        Assert.Equal(
            "0.100000, 0.000000, 0.800000, 1.000000",
            xmp.GetStructField(
                MicrosoftPeopleTags.Namespace,
                $"{MicrosoftPeopleTags.RegionsPath}[1]",
                MicrosoftPeopleTags.RegionNamespace,
                "Rectangle")?.Value);
        const string listPath = "Regions/mwg-rs:RegionList";
        Assert.Equal(1, xmp.CountArrayItems(CropMetadataRemapper.MwgRs, listPath));

        var areaPath = $"{listPath}[1]/mwg-rs:Area";
        Assert.Equal(
            "0.5",
            xmp.GetStructField(CropMetadataRemapper.MwgRs, areaPath, CropMetadataRemapper.StArea, "x")?.Value);
        Assert.Equal(
            "1",
            xmp.GetStructField(CropMetadataRemapper.MwgRs, areaPath, CropMetadataRemapper.StArea, "h")?.Value);

        var dimensionsPath = "Regions/mwg-rs:AppliedToDimensions";
        Assert.Equal(
            "50",
            xmp.GetStructField(CropMetadataRemapper.MwgRs, dimensionsPath, CropMetadataRemapper.StDim, "w")?.Value);
        Assert.Equal(
            "40",
            xmp.GetStructField(CropMetadataRemapper.MwgRs, dimensionsPath, CropMetadataRemapper.StDim, "h")?.Value);
    }
}
