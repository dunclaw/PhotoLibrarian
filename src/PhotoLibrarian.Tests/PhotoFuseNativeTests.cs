// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using MetadataExtractor;
using MetadataExtractor.Formats.Jpeg;
using MetadataExtractor.Formats.Xmp;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.ViewModels;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class PhotoFuseNativeTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _folder = System.IO.Directory.CreateTempSubdirectory("PhotoLibrarian-Fuse-").FullName;
    private static readonly PhotoFuseFaceBounds Face = new(280 / 1600.0, 250 / 1200.0, 144 / 1600.0, 144 / 1200.0);
    private static readonly PhotoFuseFaceBounds Neighbor = new(462 / 1600.0, 250 / 1200.0, 144 / 1600.0, 144 / 1200.0);
    private CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RegionSearchChecksTenCameraSizeJpegs()
    {
        string basePath = Path.Combine(_folder, "base.jpg");
        string cleanPath = Path.Combine(_folder, "clean.jpg");
        const int width = 6000, height = 4000;
        await WriteJpegAsync(basePath, new Pattern(width, height, replace: true));
        await WriteJpegAsync(cleanPath, new Pattern(width, height));
        var candidates = new List<ImageEntry>();
        for (int i = 1; i <= 10; i++)
        {
            string path = Path.Combine(_folder, $"donor-{i}.jpg");
            File.Copy(cleanPath, path);
            candidates.Add(new ImageEntry { Id = i, FilePath = path, FileName = Path.GetFileName(path) });
        }
        using var workspace = new PhotoFuseViewModel((_, _) => Task.FromResult(candidates),
            (_, _) => Task.FromResult<IReadOnlyList<FaceRegion>>([]), _ => Task.FromResult(new List<FaceRegion>()));
        await workspace.StartAsync(new ImageEntry { FilePath = basePath, FileName = "base.jpg" });
        var region = new PhotoFuseArea(Face.X, Face.Y, Face.Width, Face.Height);
        foreach (var target in new[] { region, region with { X = region.X + 0.01 } })
        {
            var watch = Stopwatch.StartNew();
            var donors = await workspace.FindAreaDonorsAsync(target);
            watch.Stop();
            output.WriteLine($"Ten 24MP JPEG candidates, {donors.Count} compatible: {watch.Elapsed.TotalMilliseconds:F0} ms");
            Assert.True(donors.Count == 10, workspace.Status);
        }
    }

    [Fact]
    public async Task SelectedRegionPublishesANativeCopyWithOnlyTheChosenSources()
    {
        const int width = 3201, height = 2401;
        var basePath = Path.Combine(_folder, "base.png");
        var donorPath = Path.Combine(_folder, "selected.png");
        var excludedPath = Path.Combine(_folder, "nearby.png");
        var collision = Path.Combine(_folder, "base - Fused.png");
        TileCodecFeasibility.Encode(new Pattern(width, height, replace: true), basePath, ProbeImageFormat.Png, Token);
        TileCodecFeasibility.Encode(new Pattern(width, height), donorPath, ProbeImageFormat.Png, Token);
        File.Copy(donorPath, excludedPath);
        File.Copy(basePath, collision);
        string baseHash = await HashAsync(basePath), donorHash = await HashAsync(donorPath);
        var basis = IndexedShot(1, basePath);
        var selected = IndexedShot(2, donorPath);
        var excluded = IndexedShot(3, excludedPath);
        using var workspace = new PhotoFuseViewModel((_, _) => Task.FromResult(new List<ImageEntry> { excluded }),
            (_, _) => Task.FromResult<IReadOnlyList<FaceRegion>>([]), _ => Task.FromResult(new List<FaceRegion>()));
        await workspace.StartAsync(new PhotoFuseSelection(basis, [selected, basis]));
        var area = new PhotoFuseArea(Face.X, Face.Y, Face.Width, Face.Height);
        var donor = Assert.Single(await workspace.FindAreaDonorsAsync(area));
        Assert.Equal(donorPath, donor.Image.FilePath);
        await workspace.SelectAreaAsync(area, donor);
        Assert.True(workspace.HasChanges, workspace.Status);
        Assert.Throws<IOException>(() => File.Open(donorPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite));
        Assert.Equal(1600, workspace.Width);
        string? saved = await workspace.FinishAsync();
        Assert.True(saved is not null, workspace.Status);
        Assert.EndsWith("base - Fused (2).png", saved, StringComparison.Ordinal);
        using var decoded = new WicTileSource(saved);
        Assert.Equal(width, decoded.Width);
        Assert.Equal(height, decoded.Height);
        int x = (int)((Face.X + Face.Width / 2) * width), y = (int)((Face.Y + Face.Height / 2) * height);
        var repaired = new byte[4];
        decoded.Read(new(x, y, 1, 1), repaired, Token);
        Assert.InRange(Math.Abs(repaired[0] - new Pattern(width, height).Level(x, y, 0)), 0, 1);
        var xmp = ImageMetadataReader.ReadMetadata(saved).OfType<XmpDirectory>().Single().XmpMeta!;
        using var sources = JsonDocument.Parse(xmp.GetPropertyString(PhotoFuseSession.ProvenanceNamespace, "Sources"));
        Assert.Equal(new[] { "base.png", "selected.png" },
            sources.RootElement.EnumerateArray().Select(source => source.GetProperty("Name").GetString()));
        Assert.Equal(new[] { baseHash, donorHash },
            sources.RootElement.EnumerateArray().Select(source => source.GetProperty("Sha256").GetString()));
        Assert.Equal(baseHash, await HashAsync(basePath));
        Assert.Equal(baseHash, await HashAsync(collision));
        Assert.Equal(donorHash, await HashAsync(donorPath));
        Assert.Equal(donorHash, await HashAsync(excludedPath));
        AssertNoStagingFiles();

        static ImageEntry IndexedShot(long id, string path)
        {
            var file = new FileInfo(path);
            return new ImageEntry
            {
                Id = id, FilePath = path, FileName = file.Name, FileSize = file.Length, DateModified = file.LastWriteTimeUtc
            };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativePngRoundTripsAdam7InputAndActualOutputMaskWithExactOutsidePixels(bool manual)
    {
        const int width = 3201, height = 2401;
        var basis = new Pattern(width, height, replace: manual);
        var donor = new Pattern(width, height, replace: !manual);
        var basePath = Path.Combine(_folder, "base.png");
        var donorPath = Path.Combine(_folder, "donor.png");
        TileCodecFeasibility.Encode(basis, basePath, ProbeImageFormat.Png, Token);
        TileCodecFeasibility.Encode(donor, donorPath, ProbeImageFormat.InterlacedPng, Token);
        using (var png = File.OpenRead(donorPath))
        {
            png.Position = 28;
            Assert.Equal(1, png.ReadByte());
        }
        string[] hashes = [await HashAsync(basePath), await HashAsync(donorPath)];
        string sidecar = basePath + ".xmp";
        const string packet = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description xmlns:dc="http://purl.org/dc/elements/1.1/" dc:description="Source-only description" />
              </rdf:RDF>
            </x:xmpmeta>
            """;
        File.WriteAllText(sidecar, packet);
        using var session = await PrepareAsync(basePath, donorPath);
        var preview = await PreviewAsync(session, manual);
        Assert.Equal(1600, session.Width);
        string saved = PhotoFuseTests.SavedPath(await session.ExportAsync(preview, _folder, true, Token));
        using var decoded = new WicTileSource(saved);
        Assert.Equal(width, decoded.Width);
        Assert.Equal(height, decoded.Height);

        var xmp = ImageMetadataReader.ReadMetadata(saved).OfType<XmpDirectory>().Single().XmpMeta!;
        const string tiff = "http://ns.adobe.com/tiff/1.0/";
        string ns = PhotoFuseSession.ProvenanceNamespace;
        Assert.Equal("3", xmp.GetPropertyString(ns, "Version"));
        Assert.Equal(1, xmp.GetPropertyInteger(tiff, "Orientation"));
        Assert.Equal(width, xmp.GetPropertyInteger(tiff, "ImageWidth"));
        Assert.Equal(height, xmp.GetPropertyInteger(tiff, "ImageLength"));
        Assert.False(xmp.DoesPropertyExist("http://purl.org/dc/elements/1.1/", "description"));
        using var sources = JsonDocument.Parse(xmp.GetPropertyString(ns, "Sources"));
        Assert.Equal(hashes, sources.RootElement.EnumerateArray().Select(s => s.GetProperty("Sha256").GetString()));
        Assert.Equal(new[] { "base.png", "donor.png" },
            sources.RootElement.EnumerateArray().Select(s => s.GetProperty("Name").GetString()));
        string regionJson = xmp.GetPropertyString(ns, "Regions")!;
        using var description = JsonDocument.Parse(regionJson);
        Assert.Equal(manual ? "Region" : "Face", description.RootElement[0].GetProperty("Kind").GetString());
        var regions = JsonSerializer.Deserialize<PhotoFuseNativeComposer.NativeRegion[]>(regionJson)!;
        var region = Assert.Single(regions);
        Assert.Equal(1, region.Frame);
        var reviewed = Assert.Single(preview.Regions);
        Assert.True(region.Width > reviewed.Width && region.Height > reviewed.Height);
        double sx = width / (double)session.Width, sy = height / (double)session.Height;
        foreach (var (x, y) in new[] { (region.Left, region.Top), (region.Left + region.Width, region.Top + region.Height) })
        {
            var expected = reviewed.SubjectTransform!.Value.SourceAt((x + 0.5) / sx - 0.5,
                (y + 0.5) / sy - 0.5, session.Width, session.Height);
            var actual = region.Transform.At(x, y);
            Assert.Equal((expected.X + 0.5) * sx - 0.5, actual.X, 8);
            Assert.Equal((expected.Y + 0.5) * sy - 0.5, actual.Y, 8);
        }
        var mask = new byte[region.Width * region.Height];
        using (var zipped = new MemoryStream(Convert.FromBase64String(region.Mask)))
        using (var unzip = new ZLibStream(zipped, CompressionMode.Decompress))
        {
            unzip.ReadExactly(mask);
            Assert.Equal(-1, unzip.ReadByte());
        }

        // Verify every pixel against the independently generated source and the *stored* native map and mask.
        byte[] row = new byte[width * 4], original = new byte[row.Length];
        int different = 0, feather = 0, untouched = 0;
        for (int y = 0; y < height; y++)
        {
            var band = new PixelTile(0, y, width, 1);
            decoded.Read(band, row, Token);
            basis.Read(band, original, Token);
            bool matches = true;
            for (int x = 0; x < width; x++)
            {
                int i = x * 4;
                byte alpha = x >= region.Left && x < region.Left + region.Width &&
                    y >= region.Top && y < region.Top + region.Height
                    ? mask[(y - region.Top) * region.Width + x - region.Left] : (byte)0;
                if (manual && x >= Face.X * width && x <= (Face.X + Face.Width) * width &&
                    y >= Face.Y * height && y <= (Face.Y + Face.Height) * height)
                    matches &= alpha == 255;
                if (alpha == 0)
                {
                    if (!row.AsSpan(i, 4).SequenceEqual(original.AsSpan(i, 4))) matches = false;
                    untouched++;
                    continue;
                }
                if (alpha != 255) feather++;
                if (!row.AsSpan(i, 4).SequenceEqual(original.AsSpan(i, 4))) different++;
                matches &= row[i + 3] == 255;
                var (donorX, donorY) = region.Transform.At(x, y);
                for (int c = 0; c < 3; c++)
                {
                    double weight = alpha / 255.0;
                    byte expected = PhotoFuseComposer.FromLinear(
                        PhotoFuseComposer.ToLinear(donor.Sample(donorX, donorY, c)) * weight +
                        PhotoFuseComposer.ToLinear(original[i + c]) * (1 - weight));
                    if (Math.Abs(expected - row[i + c]) > 1) matches = false;
                }
            }
            Assert.True(matches, $"Native mask replay or outside-mask match failed in row {y}.");
        }
        int cx = (int)((Face.X + Face.Width / 2) * width), cy = (int)((Face.Y + Face.Height / 2) * height);
        Assert.Equal(255, mask[(cy - region.Top) * region.Width + cx - region.Left]);
        if (manual)
        {
            byte[] repaired = new byte[4];
            decoded.Read(new(cx, cy, 1, 1), repaired, Token);
            int beforeError = Math.Abs(basis.Level(cx, cy, 0) - donor.Level(cx, cy, 0));
            int afterError = Math.Abs(repaired[0] - donor.Level(cx, cy, 0));
            Assert.True(beforeError >= 50 && afterError <= 1, $"The selected clean shot improved error from {beforeError} to {afterError}.");
        }
        Assert.True(untouched > width * height / 2 && feather > 0 && different > 100);
        Assert.Equal(hashes, new[] { await HashAsync(basePath), await HashAsync(donorPath) });
        Assert.Equal(packet, File.ReadAllText(sidecar));
        Assert.False(File.Exists(saved + ".xmp"));
        AssertNoStagingFiles();
    }

    [Fact]
    public async Task CameraSizeExifJpegPublishesUprightAtNativeDimensionsWithNoChromaSubsampling()
    {
        const int width = 6001, height = 4001;
        var basePath = Path.Combine(_folder, "portrait.jpeg");
        var donorPath = Path.Combine(_folder, "portrait-donor.jpg");
        await WriteJpegAsync(basePath, new Pattern(width, height, rotate: true));
        await WriteJpegAsync(donorPath, new Pattern(width, height, rotate: true, replace: true));
        using var session = await PrepareAsync(basePath, donorPath);
        var preview = await PreviewAsync(session);
        Assert.Equal(1600, session.Height);
        var watch = Stopwatch.StartNew();
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        long baseline = process.PrivateMemorySize64, peak = baseline;
        using var sampling = new CancellationTokenSource();
        var measurement = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
            while (await timer.WaitForNextTickAsync())
            {
                if (sampling.IsCancellationRequested) return;
                process.Refresh();
                peak = Math.Max(peak, process.PrivateMemorySize64);
            }
        }, Token);
        PhotoFuseSession.ExportResult result;
        try { result = await session.ExportAsync(preview, _folder, true, Token); }
        finally
        {
            sampling.Cancel();
            await measurement;
        }
        string saved = PhotoFuseTests.SavedPath(result);
        output.WriteLine($"24 MP JPEG, EXIF 6: {watch.Elapsed.TotalSeconds:F2}s, " +
            $"peak private growth {(peak - baseline) / 1048576.0:F1} MiB in the test process.");
        Assert.EndsWith(".jpeg", saved, StringComparison.Ordinal);
        var metadata = ImageMetadataReader.ReadMetadata(saved);
        var jpeg = metadata.OfType<JpegDirectory>().Single();
        Assert.Equal(height, jpeg.GetInt32(JpegDirectory.TagImageWidth));
        Assert.Equal(width, jpeg.GetInt32(JpegDirectory.TagImageHeight));
        for (int c = 0; c < 3; c++)
        {
            var component = jpeg.GetComponent(c)!;
            Assert.Equal(1, component.HorizontalSamplingFactor);
            Assert.Equal(1, component.VerticalSamplingFactor);
        }
        var xmp = metadata.OfType<XmpDirectory>().Single().XmpMeta!;
        Assert.Equal(1, xmp.GetPropertyInteger("http://ns.adobe.com/tiff/1.0/", "Orientation"));
        using var reopened = new WicTileSource(saved);
        var changed = new byte[4];
        int fx = (int)((Face.X + Face.Width / 2) * height), fy = (int)((Face.Y + Face.Height / 2) * width);
        reopened.Read(new(fx, fy, 1, 1), changed, Token);
        Assert.True(changed[0] - changed[1] > 45, "The selected donor's facial patch was not present.");
        var outside = new byte[4];
        reopened.Read(new(20, 45, 1, 1), outside, Token);
        Assert.InRange(Math.Abs(outside[0] - new Pattern(width, height, rotate: true).Level(45, height - 21, 0)), 0, 8);
        AssertNoStagingFiles();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RefusesPreviewHiddenNativeMismatchAndPreservesReviewForRetry(bool onlyFeather, bool manual)
    {
        const int width = 3200, height = 2400;
        var basePath = Path.Combine(_folder, "base.png");
        var donorPath = Path.Combine(_folder, "checker.png");
        TileCodecFeasibility.Encode(new Pattern(width, height, phaseLocked: true), basePath, ProbeImageFormat.Png, Token);
        Func<int, int, bool> checker = (_, _) => true;
        if (onlyFeather)
        {
            // Make the mismatch invisible at preview size and restrict it to the native feather:
            // most of the independent alignment holdout still matches.
            TileCodecFeasibility.Encode(new Pattern(width, height, replace: true, phaseLocked: true, change: 10),
                donorPath, ProbeImageFormat.Png, Token);
            using (var clean = await PrepareAsync(basePath, donorPath))
            {
                var region = Assert.Single((await PreviewAsync(clean, manual)).Regions);
                var alpha = PhotoFuseNativeComposer.ReadMask(region);
                checker = (x, y) => NearPartialAlpha(alpha, region, x / 2, y / 2);
            }
            File.Delete(donorPath);
        }
        TileCodecFeasibility.Encode(new Pattern(width, height, replace: true, phaseLocked: true, change: 10, checker: checker),
            donorPath, ProbeImageFormat.Png, Token);
        using var session = await PrepareAsync(basePath, donorPath);
        var preview = await PreviewAsync(session, manual);
        var review = preview.CopyPixels();
        var result = await session.ExportAsync(preview, _folder, true, Token);
        Assert.Null(result.FilePath);
        Assert.Contains(onlyFeather ? "no clean seam at full resolution" : "full resolution", result.Rejection);
        Assert.Equal(review, preview.CopyPixels());
        Assert.Empty(System.IO.Directory.GetFiles(_folder, "*Fused*"));
        AssertNoStagingFiles();
    }

    private static bool NearPartialAlpha(byte[] alpha, PhotoFuseRegion region, int x, int y)
    {
        int cx = x - region.Left, cy = y - region.Top;
        for (int dy = Math.Max(0, cy - 1); dy <= Math.Min(region.Height - 1, cy + 1); dy++)
        for (int dx = Math.Max(0, cx - 1); dx <= Math.Min(region.Width - 1, cx + 1); dx++)
            if (alpha[dy * region.Width + dx] is > 0 and < 255) return true;
        return false;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanceledAndChangedSidecarExportsDoNotPublishOrLeaveStagingFiles(bool manual)
    {
        const int width = 3200, height = 2400;
        var basePath = Path.Combine(_folder, "base.png");
        var donorPath = Path.Combine(_folder, "donor.png");
        TileCodecFeasibility.Encode(new Pattern(width, height), basePath, ProbeImageFormat.Png, Token);
        TileCodecFeasibility.Encode(new Pattern(width, height, replace: true), donorPath, ProbeImageFormat.Png, Token);
        using var session = await PrepareAsync(basePath, donorPath);
        var preview = await PreviewAsync(session, manual);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var watcher = new FileSystemWatcher(_folder, ".photolibrarian-fuse-*");
        watcher.Created += (_, _) => cancel.Cancel();
        watcher.EnableRaisingEvents = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ExportAsync(preview, _folder, true, cancel.Token));
        File.WriteAllText(donorPath + ".xmp", "new sidecar");
        var result = await session.ExportAsync(preview, _folder, true, Token);
        Assert.Null(result.FilePath);
        Assert.Contains("metadata changed", result.Rejection);
        Assert.Empty(System.IO.Directory.GetFiles(_folder, "*Fused*"));
        AssertNoStagingFiles();
        Assert.Throws<IOException>(() => File.Open(donorPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite));
    }

    private async Task<PhotoFuseSession> PrepareAsync(string basis, string donor)
    {
        var result = await PhotoFuseSession.TryPrepareFacesAsync([basis, donor], Token);
        Assert.True(result.Session is not null, result.Rejection);
        return result.Session;
    }

    private async Task<PhotoFusePreview> PreviewAsync(PhotoFuseSession session, bool manual = false)
    {
        var area = new PhotoFuseArea(Face.X, Face.Y, Face.Width, Face.Height);
        var result = manual
            ? await session.TryPreviewSelectionsAsync([], [new(1, area, [Neighbor])], Token, [Neighbor])
            : await session.TryPreviewFacesAsync([new(1, Face, Face)], Token, [Face, Neighbor]);
        Assert.True(result.Preview is not null, result.Rejection);
        return result.Preview;
    }

    private async Task<string> HashAsync(string path)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, Token));
    }

    private async Task WriteJpegAsync(string path, Pattern pattern)
    {
        var whole = new PixelTile(0, 0, pattern.Width, pattern.Height);
        var pixels = new byte[whole.ByteCount];
        pattern.Read(whole, pixels, Token);
        await RenderQualityFixtures.WriteImageAsync(path, (uint)pattern.Width, (uint)pattern.Height, pixels, orientation: 6);
    }

    private void AssertNoStagingFiles() =>
        Assert.Empty(System.IO.Directory.GetFiles(_folder, ".photolibrarian-fuse-*"));

    public void Dispose() => System.IO.Directory.Delete(_folder, recursive: true);

    private sealed class Pattern(int width, int height, bool replace = false, bool rotate = false,
        bool phaseLocked = false, int change = 52, Func<int, int, bool>? checker = null) : IBgraTileSource
    {
        public int Width => width;
        public int Height => height;

        public void Read(PixelTile tile, byte[] destination, CancellationToken token)
        {
            tile.Validate(width, height, destination.Length);
            for (int y = 0; y < tile.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < tile.Width; x++)
                {
                    int offset = y * tile.Stride + x * 4;
                    Pixel(x + tile.X, y + tile.Y, destination.AsSpan(offset, 4));
                }
            }
        }

        private void Pixel(int x, int y, Span<byte> pixel)
        {
            var (gray, change) = Value(x, y);
            pixel[0] = (byte)(gray + change);
            pixel[1] = (byte)(gray - change / 2);
            pixel[2] = (byte)(gray + change / 2);
            pixel[3] = 255;
        }

        public byte Level(int x, int y, int c)
        {
            var (gray, change) = Value(x, y);
            return (byte)(gray + (c == 0 ? change : c == 1 ? -change / 2 : change / 2));
        }

        private (int Gray, int Change) Value(int x, int y)
        {
            double bx = rotate ? (height - 1 - y) * 1600.0 / height : x * 1600.0 / width;
            double by = rotate ? x * 1200.0 / width : y * 1200.0 / height;
            if (phaseLocked) { bx = Math.Floor(bx); by = Math.Floor(by); }
            int gray = (int)Math.Round(128 + 27 * Math.Sin(bx * 0.18 + Math.Sin(by * 0.044) * 4) +
                19 * Math.Cos(by * 0.23 + Math.Cos(bx * 0.021) * 3) +
                16 * Math.Sin(bx * 0.057 + by * 0.081) + 10 * Math.Cos(bx * by * 0.0007));
            int patch = replace && bx is >= 348 and <= 357 && by is >= 318 and <= 326 ? change : 0;
            if (checker?.Invoke(x, y) == true) gray += ((x + y) & 1) == 0 ? 44 : -44;
            return (gray, patch);
        }

        public double Sample(double x, double y, int c)
        {
            int ix = (int)x, iy = (int)y;
            double u = x - ix, v = y - iy;
            double upper = (1 - u) * Level(ix, iy, c) + u * Level(ix + 1, iy, c);
            double lower = (1 - u) * Level(ix, iy + 1, c) + u * Level(ix + 1, iy + 1, c);
            return (1 - v) * upper + v * lower;
        }
    }
}
