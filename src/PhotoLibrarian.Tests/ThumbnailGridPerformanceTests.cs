// Copyright (c) Duncan Lawler. All Rights Reserved.
using PhotoLibrarian.Core.Data;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Services;
using PhotoLibrarian.ViewModels;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using Windows.Graphics.Imaging;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class ThumbnailGridPerformanceTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), $"PhotoLibrarian-thumbperf-{Guid.NewGuid():N}");

    public ThumbnailGridPerformanceTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void BatchObservableCollectionReplaceAllRaisesSingleResetWithAllItems()
    {
        var collection = new BatchObservableCollection<string>();
        var events = new List<(NotifyCollectionChangedAction Action, int CountDuringEvent)>();
        collection.CollectionChanged += (_, args) => events.Add((args.Action, collection.Count));

        collection.ReplaceAll(["GIF", "JPG", "MP4", "PNG"]);

        var single = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, single.Action);
        Assert.Equal(4, single.CountDuringEvent);
        Assert.Equal(["GIF", "JPG", "MP4", "PNG"], collection);
    }

    [Fact]
    public async Task SchedulerNeverDropsTrailingViewportUpdateWithinCoalesceWindow()
    {
        var token = TestContext.Current.CancellationToken;
        var started = new ConcurrentBag<string>();
        var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var scheduler = new ThumbnailLoadScheduler<string>(
            async (item, ct) =>
            {
                started.Add(item);
                if (item == "first")
                    await firstGate.Task.WaitAsync(ct);
                if (item == "final")
                    finalDone.TrySetResult();
            },
            _ => true,
            maxConcurrency: 2,
            coalesceInterval: TimeSpan.FromMilliseconds(50));

        // Rapid burst simulating startup/fast scroll: "final" arrives well inside the 50ms coalesce window.
        scheduler.UpdateViewport(["first"], token);
        scheduler.UpdateViewport(["middle"], token);
        scheduler.UpdateViewport(["final"], token);

        await finalDone.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        firstGate.TrySetResult();
        await scheduler.ResetAsync();

        Assert.Contains("final", started);
    }

    [Fact]
    public async Task SchedulerRunsConcurrentlyAndCancelsOutOfViewportLoads()
    {
        var token = TestContext.Current.CancellationToken;
        int currentActive = 0;
        int peakActive = 0;
        var bothRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var scheduler = new ThumbnailLoadScheduler<string>(
            async (item, ct) =>
            {
                var active = Interlocked.Increment(ref currentActive);
                while (true)
                {
                    var observed = Volatile.Read(ref peakActive);
                    if (active <= observed) break;
                    if (Interlocked.CompareExchange(ref peakActive, active, observed) == observed) break;
                }
                if (active >= 2)
                    bothRunning.TrySetResult();

                try
                {
                    if (item.StartsWith("old-", StringComparison.Ordinal))
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    else
                    {
                        newLoaded.TrySetResult();
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    oldCancelled.TrySetResult();
                    throw;
                }
                finally
                {
                    Interlocked.Decrement(ref currentActive);
                }
            },
            _ => true,
            maxConcurrency: 4,
            coalesceInterval: TimeSpan.FromMilliseconds(10));

        scheduler.UpdateViewport(["old-1", "old-2"], token);
        await bothRunning.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.True(peakActive >= 2, "Thumbnail scheduler must execute multiple workers concurrently.");

        // Scroll away to a new page: old in-flight items must cancel and the new page must load.
        scheduler.UpdateViewport(["new-1"], token);
        await Task.WhenAll(
            oldCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), token),
            newLoaded.Task.WaitAsync(TimeSpan.FromSeconds(5), token));

        await scheduler.ResetAsync();
    }

    [Fact]
    public void ThumbnailLruCacheEvictsOldestUnprotectedItemsOnly()
    {
        var lru = new ThumbnailLruCache<string>(capacity: 3);
        lru.Touch("a");
        lru.Touch("b");
        lru.Touch("c");
        // Promote "a" to MRU so "b" becomes the oldest item.
        lru.Touch("a");
        lru.Touch("d");
        lru.Touch("e");

        var protectedViewport = new HashSet<string> { "b" };
        var evicted = new List<string>();
        int count = lru.EvictExcess(protectedViewport, evicted.Add);

        Assert.Equal(2, count);
        Assert.Equal(["c", "a"], evicted);
        Assert.Equal(3, lru.Count);
        Assert.DoesNotContain("b", evicted);
    }

    [Fact]
    public async Task RecipeCacheInvalidatesWhenEmbeddedRecipeOrSidecarChanges()
    {
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(_directory, "cached-recipe.png");
        await RenderQualityFixtures.WriteImageAsync(path, 16, 12,
            RenderQualityFixtures.CreatePixels(RenderQualityFixtureKind.Gradient, 16, 12));

        var entry = new ImageEntry
        {
            Id = 1,
            FilePath = path,
            FileName = Path.GetFileName(path),
            MediaType = MediaType.Image
        };

        // First call verifies no pending edit recipe and populates the fast stamp.
        var initial = await RecipeThumbnailService.GetThumbnailForEntryAsync(
            entry, 180, allowRecipeCache: true, token);
        Assert.True(initial.PixelData.HasValue);
        Assert.Equal(false, initial.VerifiedHasRecipe);
        Assert.False(string.IsNullOrEmpty(initial.VerifiedStamp));

        // Second call hits the fast recipe cache (no re-verification needed).
        var cachedHit = await RecipeThumbnailService.GetThumbnailForEntryAsync(
            entry, 180, allowRecipeCache: true, token);
        Assert.True(cachedHit.PixelData.HasValue);
        Assert.Null(cachedHit.VerifiedHasRecipe);

        // Editing the photo embeds XMP (changing file size/timestamp), so the fast stamp must miss
        // and render the BlackAndWhite recipe live.
        var edits = new ImageEditService(new OriginalBackupService(Path.Combine(_directory, "backups")));
        await edits.SaveEditParametersAsync(path, new EditParameters { Effect = PhotoEffect.BlackAndWhite });

        var edited = await RecipeThumbnailService.GetThumbnailForEntryAsync(
            entry, 180, allowRecipeCache: true, token);
        Assert.True(edited.PixelData.HasValue);
        Assert.Equal(true, edited.VerifiedHasRecipe);
        var px = edited.PixelData.Value.Pixels;
        for (int i = 0; i < px.Length; i += 4)
        {
            Assert.Equal(px[i], px[i + 1]);
            Assert.Equal(px[i], px[i + 2]);
        }

        // Adding a broken sidecar must also miss the cache and fail closed.
        await File.WriteAllTextAsync(Path.ChangeExtension(path, ".xmp"), "<broken xmp", token);
        await Assert.ThrowsAnyAsync<Exception>(() =>
            RecipeThumbnailService.GetThumbnailForEntryAsync(entry, 180, allowRecipeCache: true, token));
    }

    [Fact]
    public async Task RecipeCacheBatchPersistsAndDimensionUpdatesInvalidateIt()
    {
        var token = TestContext.Current.CancellationToken;
        var dbPath = Path.Combine(_directory, "cache.db");
        using var db = new CacheDatabase(dbPath);
        await db.InitializeAsync();
        var repo = new ImageRepository(db);

        var entry = new ImageEntry
        {
            FilePath = Path.Combine(_directory, "photo.jpg"),
            FileName = "photo.jpg",
            FileSize = 1024,
            Width = 100,
            Height = 80,
            DateModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        var id = await repo.UpsertImageAsync(entry);
        await repo.UpdateRecipeCacheBatchAsync([(id, false, "1024:1|-1:0|-1:0")], token);

        var loaded = await repo.GetByPathAsync(entry.FilePath);
        Assert.NotNull(loaded);
        Assert.Equal(false, loaded.HasPendingEditRecipe);
        Assert.Equal("1024:1|-1:0|-1:0", loaded.RecipeStamp);

        await repo.UpdateDimensionsAsync(id, 80, 100, 1100, entry.DateModified.AddSeconds(5));
        var afterEdit = await repo.GetByPathAsync(entry.FilePath);
        Assert.NotNull(afterEdit);
        Assert.Null(afterEdit.HasPendingEditRecipe);
        Assert.Null(afterEdit.RecipeStamp);
    }

    [Fact]
    public void NormalizeShellBgra8AlphaHandlesOpaqueGdiDibAndStraightAlpha()
    {
        // Opaque 32bpp GDI DIB with unused zero alpha becomes fully opaque.
        byte[] gdiOpaque = [10, 20, 30, 0, 40, 50, 60, 0];
        WindowsThumbnailService.NormalizeShellBgra8Alpha(gdiOpaque);
        Assert.Equal([10, 20, 30, 255, 40, 50, 60, 255], gdiOpaque);

        // Straight BGRA from IShellItemImageFactory is premultiplied for WriteableBitmap.
        byte[] straightAlpha = [0, 0, 0, 0, 0, 255, 255, 128, 10, 20, 30, 255];
        WindowsThumbnailService.NormalizeShellBgra8Alpha(straightAlpha);
        Assert.Equal([0, 0, 0, 0, 0, 128, 128, 128, 10, 20, 30, 255], straightAlpha);

        // Fully transparent buffer stays transparent.
        byte[] allTransparent = [0, 0, 0, 0, 0, 0, 0, 0];
        WindowsThumbnailService.NormalizeShellBgra8Alpha(allTransparent);
        Assert.Equal([0, 0, 0, 0, 0, 0, 0, 0], allTransparent);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(6, false)]
    [InlineData(8, false)]
    public void TryExtractUnrotatedExifThumbnailRespectsOrientation(ushort orientation, bool shouldExtract)
    {
        var jpegPath = Path.Combine(_directory, $"orient-{orientation}.jpg");
        byte[] embeddedThumb = new byte[128];
        embeddedThumb[0] = 0xFF;
        embeddedThumb[1] = 0xD8;
        embeddedThumb[^2] = 0xFF;
        embeddedThumb[^1] = 0xD9;

        File.WriteAllBytes(jpegPath, BuildSyntheticJpegWithExifThumb(4000, 3000, orientation, embeddedThumb));

        var extracted = WindowsThumbnailService.TryExtractUnrotatedExifThumbnail(
            jpegPath, out var bytes, out var width, out var height, TestContext.Current.CancellationToken);

        Assert.Equal(shouldExtract, extracted);
        if (shouldExtract)
        {
            Assert.Equal(4000, width);
            Assert.Equal(3000, height);
            Assert.Equal(embeddedThumb, bytes);
        }
    }

    [Fact]
    public async Task GetThumbnailPixelsAsyncReturnsNullImmediatelyForMissingFile()
    {
        var missingPath = Path.Combine(_directory, "deleted.cr3");
        var result = await WindowsThumbnailService.GetThumbnailPixelsAsync(
            missingPath, 180, allowExifFastPath: true, TestContext.Current.CancellationToken);
        Assert.Null(result);
    }

    [Fact]
    public void ThumbnailSizeBucketsAndFailureTrackingBehavePredictably()
    {
        Assert.Equal(180, ImageGridViewModel.GetThumbnailSizeBucket(180));
        Assert.Equal(256, ImageGridViewModel.GetThumbnailSizeBucket(240));
        Assert.Equal(400, ImageGridViewModel.GetThumbnailSizeBucket(360));

        var entry = new ImageEntry { FilePath = Path.Combine(_directory, "missing.jpg"), FileName = "missing.jpg" };
        var vm = new ImageThumbnailViewModel(entry, captureRecipeStamp: false);
        Assert.True(vm.NeedsThumbnailLoad(180));

        vm.HasThumbnailLoadFailed = true;
        Assert.False(vm.NeedsThumbnailLoad(180));

        vm.InvalidateThumbnail();
        Assert.False(vm.HasThumbnailLoadFailed);
        Assert.True(vm.NeedsThumbnailLoad(180));
    }

    private static byte[] BuildSyntheticJpegWithExifThumb(
        ushort mainWidth, ushort mainHeight, ushort ifd0Orientation, byte[] thumbJpeg)
    {
        // Little-endian TIFF header + IFD0 (1 entry: Orientation) + IFD1 (3 entries: Compression, Offset, Length) + thumb bytes
        const int ifd0Offset = 8;
        const int ifd0Size = 2 + 12 + 4; // 18
        const int ifd1Offset = ifd0Offset + ifd0Size; // 26
        const int ifd1Size = 2 + (3 * 12) + 4; // 42
        const int thumbOffset = ifd1Offset + ifd1Size; // 68

        var tiff = new byte[thumbOffset + thumbJpeg.Length];
        tiff[0] = (byte)'I';
        tiff[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(2, 2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(4, 4), ifd0Offset);

        // IFD0: Orientation tag 0x0112
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(ifd0Offset, 2), 1);
        WriteIfdEntry(tiff.AsSpan(ifd0Offset + 2, 12), 0x0112, 3, 1, ifd0Orientation);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(ifd0Offset + 14, 4), ifd1Offset);

        // IFD1: Compression=6, JPEGInterchangeFormat, JPEGInterchangeFormatLength
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(ifd1Offset, 2), 3);
        WriteIfdEntry(tiff.AsSpan(ifd1Offset + 2, 12), 0x0103, 3, 1, 6);
        WriteIfdEntry(tiff.AsSpan(ifd1Offset + 14, 12), 0x0201, 4, 1, thumbOffset);
        WriteIfdEntry(tiff.AsSpan(ifd1Offset + 26, 12), 0x0202, 4, 1, (uint)thumbJpeg.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(ifd1Offset + 38, 4), 0);
        thumbJpeg.CopyTo(tiff, thumbOffset);

        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]); // SOI

        // APP1 segment
        var app1Len = (ushort)(2 + 6 + tiff.Length);
        ms.Write([0xFF, 0xE1, (byte)(app1Len >> 8), (byte)(app1Len & 0xFF)]);
        ms.Write("Exif\0\0"u8);
        ms.Write(tiff);

        // SOF0 segment (precision=8, height, width, components=3)
        ms.Write([
            0xFF, 0xC0, 0x00, 0x0B, 0x08,
            (byte)(mainHeight >> 8), (byte)(mainHeight & 0xFF),
            (byte)(mainWidth >> 8), (byte)(mainWidth & 0xFF),
            0x01, 0x01, 0x11, 0x00
        ]);

        ms.Write([0xFF, 0xDA, 0x00, 0x04, 0x00, 0x00, 0xFF, 0xD9]); // SOS + EOI
        return ms.ToArray();
    }

    private static void WriteIfdEntry(Span<byte> entry, ushort tag, ushort type, uint count, uint value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(0, 2), tag);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(2, 2), type);
        BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(4, 4), count);
        BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(8, 4), value);
    }
}
