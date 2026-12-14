// Copyright (c) Duncan Lawler. All Rights Reserved.
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using System.Collections.Concurrent;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using System.Runtime.InteropServices.WindowsRuntime;

namespace PhotoLibrarian.Services;

internal readonly record struct RecipeThumbnailResult(
    ThumbnailPixelData? PixelData,
    byte[]? EncodedBytes,
    bool? VerifiedHasRecipe,
    string? VerifiedStamp);

internal static class RecipeThumbnailService
{
    private static readonly SemaphoreSlim RenderGate = new(2, 2);
    private const int MaxCachedRecipeEntries = 32768;
    private static readonly ConcurrentDictionary<string, (string Stamp, bool HasRecipe)> VerifiedRecipeCache =
        new(StringComparer.OrdinalIgnoreCase);

    internal static void InvalidateCache(string filePath)
    {
        if (!string.IsNullOrEmpty(filePath))
            VerifiedRecipeCache.TryRemove(filePath, out _);
    }

    internal static void ClearCache() => VerifiedRecipeCache.Clear();

    /// <summary>
    /// Live thumbnail fetch that always checks disk edit recipes without cache shortcuts.
    /// Used by tests and callers expecting encoded PNG/BMP bytes.
    /// </summary>
    internal static async Task<byte[]?> GetThumbnailStreamAsync(string path, int size, CancellationToken token = default)
    {
        if (!ImageEditRenderer.IsSupported(path))
            return await WindowsThumbnailService.GetThumbnailStreamAsync(path, size, token);
        var recipe = await Task.Run(() => ImageEditService.ReadEditParameters(path), token);
        if (!recipe.HasAdjustments)
            return await WindowsThumbnailService.GetThumbnailStreamAsync(path, size, token);

        return await RenderRecipeBytesAsync(path, recipe, size, token);
    }

    /// <summary>
    /// Grid thumbnail fetch returning decoded premultiplied BGRA8 pixels directly (zero UI-thread
    /// image decode or PNG re-encode). Skips XMP parsing when the fast stat-only stamp matches a
    /// previously verified "no pending edit recipe" status.
    /// </summary>
    internal static async Task<RecipeThumbnailResult> GetThumbnailForEntryAsync(
        ImageEntry entry,
        int size,
        bool allowRecipeCache,
        CancellationToken token = default)
    {
        var path = entry.FilePath;
        bool allowExifFastPath = allowRecipeCache;
        if (!ImageEditRenderer.IsSupported(path))
        {
            var pixels = await WindowsThumbnailService.GetThumbnailPixelsAsync(
                path, size, allowExifFastPath, token);
            return new RecipeThumbnailResult(pixels, null, null, null);
        }

        string? currentStamp = null;
        if (allowRecipeCache)
        {
            currentStamp = ImageEditService.CaptureFastRecipeStamp(path);

            // Fast path 1: verified in-memory stamp for this session.
            if (VerifiedRecipeCache.TryGetValue(path, out var cached) &&
                !cached.HasRecipe &&
                string.Equals(cached.Stamp, currentStamp, StringComparison.Ordinal))
            {
                var pixels = await WindowsThumbnailService.GetThumbnailPixelsAsync(
                    path, size, allowExifFastPath, token);
                return new RecipeThumbnailResult(pixels, null, null, null);
            }

            // Fast path 2: verified in SQLite cache across restarts.
            if (entry.HasPendingEditRecipe == false &&
                string.Equals(entry.RecipeStamp, currentStamp, StringComparison.Ordinal))
            {
                RememberVerifiedRecipe(path, currentStamp, hasRecipe: false);
                var pixels = await WindowsThumbnailService.GetThumbnailPixelsAsync(
                    path, size, allowExifFastPath, token);
                return new RecipeThumbnailResult(pixels, null, null, null);
            }
        }

        var stampBefore = currentStamp ?? ImageEditService.CaptureFastRecipeStamp(path);
        var recipe = await Task.Run(() => ImageEditService.ReadEditParameters(path), token);
        var stampAfter = ImageEditService.CaptureFastRecipeStamp(path);
        var stampStable = string.Equals(stampBefore, stampAfter, StringComparison.Ordinal);

        if (stampStable)
        {
            RememberVerifiedRecipe(path, stampBefore, recipe.HasAdjustments);
            entry.HasPendingEditRecipe = recipe.HasAdjustments;
            entry.RecipeStamp = stampBefore;
        }

        ThumbnailPixelData? resultPixels = recipe.HasAdjustments
            ? await RenderRecipePixelsAsync(path, recipe, size, token)
            : await WindowsThumbnailService.GetThumbnailPixelsAsync(path, size, allowExifFastPath, token);

        return new RecipeThumbnailResult(
            resultPixels,
            null,
            stampStable ? recipe.HasAdjustments : null,
            stampStable ? stampBefore : null);
    }

    private static void RememberVerifiedRecipe(string path, string stamp, bool hasRecipe)
    {
        if (VerifiedRecipeCache.Count >= MaxCachedRecipeEntries && !VerifiedRecipeCache.ContainsKey(path))
            VerifiedRecipeCache.Clear();
        VerifiedRecipeCache[path] = (stamp, hasRecipe);
    }

    private static async Task<ThumbnailPixelData?> RenderRecipePixelsAsync(
        string path,
        EditParameters recipe,
        int size,
        CancellationToken token)
    {
        await RenderGate.WaitAsync(token);
        try
        {
            return await Task.Run(async () =>
            {
                var thumbnail = await EffectThumbnailSession.RenderRecipeThumbnailAsync(path, recipe, size, token);
                token.ThrowIfCancellationRequested();
                return new ThumbnailPixelData(thumbnail.Pixels, thumbnail.Width, thumbnail.Height);
            }, token);
        }
        finally { RenderGate.Release(); }
    }

    private static async Task<byte[]?> RenderRecipeBytesAsync(
        string path,
        EditParameters recipe,
        int size,
        CancellationToken token)
    {
        await RenderGate.WaitAsync(token);
        try
        {
            return await Task.Run(async () =>
            {
                var thumbnail = await EffectThumbnailSession.RenderRecipeThumbnailAsync(path, recipe, size, token);
                using var stream = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    (uint)thumbnail.Width, (uint)thumbnail.Height, 96, 96, thumbnail.Pixels);
                await encoder.FlushAsync();
                token.ThrowIfCancellationRequested();
                var bytes = new byte[checked((int)stream.Size)];
                stream.Seek(0);
                await stream.AsStreamForRead().ReadExactlyAsync(bytes, token);
                return bytes;
            }, token);
        }
        finally { RenderGate.Release(); }
    }

    internal static (DateTime Modified, long Length) GetRecipeStamp(string path)
    {
        var sidecarPath = MetadataSidecarLocator.ResolveReadPath(
            path, MetadataSidecarLocator.OwnsPendingEditRecipe);
        var file = new FileInfo(sidecarPath ?? path);
        if (sidecarPath is not null || EmbeddedMetadataWriter.IsSupported(path) && file.Exists)
            return (file.LastWriteTimeUtc, file.Length);
        return default;
    }
}
