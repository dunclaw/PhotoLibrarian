// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.IO.Compression;

namespace PhotoLibrarian.Core.Services;

internal static class PhotoFuseSubjectComposer
{
    internal sealed record Patch(PhotoFuseRegion Region, PhotoFuseTransform Transform, byte[] Alpha, bool MatchFacialPixels);
    internal sealed record Preparation(Patch? Patch, string? Rejection);
    internal sealed record Rendering(byte[]? Pixels, PhotoFuseRegion[] Regions, string? Rejection,
        bool[]? MatchFacialPixels = null);

    internal static PhotoFuseSession.AreaThumbnail CreateAreaThumbnail(byte[] basis, byte[] donor, int width, int height,
        PhotoFuseFaceBounds area, Patch patch, CancellationToken token)
    {
        const int longestSide = 192;
        int left = Math.Max(0, (int)Math.Floor((area.X - area.Width / 8) * width));
        int top = Math.Max(0, (int)Math.Floor((area.Y - area.Height / 8) * height));
        int right = Math.Min(width, (int)Math.Ceiling((area.X + area.Width * 1.125) * width));
        int bottom = Math.Min(height, (int)Math.Ceiling((area.Y + area.Height * 1.125) * height));
        int cropWidth = right - left, cropHeight = bottom - top;
        double scale = Math.Min(1, longestSide / (double)Math.Max(cropWidth, cropHeight));
        int outputWidth = Math.Max(1, (int)Math.Round(cropWidth * scale));
        int outputHeight = Math.Max(1, (int)Math.Round(cropHeight * scale));
        var before = new byte[outputWidth * outputHeight * 4];
        var after = new byte[before.Length];
        var mask = patch.Region;
        var map = PhotoFuseSampleMap.FromPreview(patch.Transform, width, height);
        for (int y = 0; y < outputHeight; y++)
        {
            token.ThrowIfCancellationRequested();
            int by = top + (int)((y + 0.5) * cropHeight / outputHeight);
            for (int x = 0; x < outputWidth; x++)
            {
                int bx = left + (int)((x + 0.5) * cropWidth / outputWidth);
                int pixel = (by * width + bx) * 4, output = (y * outputWidth + x) * 4;
                basis.AsSpan(pixel, 4).CopyTo(before.AsSpan(output, 4));
                basis.AsSpan(pixel, 4).CopyTo(after.AsSpan(output, 4));
                int mx = bx - mask.Left, my = by - mask.Top;
                if ((uint)mx >= mask.Width || (uint)my >= mask.Height) continue;
                byte alpha = patch.Alpha[my * mask.Width + mx];
                if (alpha == 0) continue;
                var (sx, sy) = map.At(bx, by);
                BlendPixel(after, output, donor, width, sx, sy, alpha);
            }
        }
        return new(outputWidth, outputHeight, before, after);
    }

    internal static Preparation BuildPatch(IReadOnlyList<byte[]> frames, int width, int height,
        PhotoFusePatchSelection selection, PhotoFuseTransform? searchHint,
        IReadOnlyList<PhotoFuseFaceBounds> originalFaces, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (originalFaces.Any(face => !face.IsValid)) return new(null, "A protected face box is outside the photo.");
        if (selection.Frame < 1 || selection.Frame >= frames.Count)
            return new(null, "Choose a source photo for this replacement.");
        var face = selection.Target;
        if (!selection.IsValid) return new(null, "A selection or protected face is outside its photo.");
        if (selection.IsArea &&
            new PhotoFuseArea(face.X, face.Y, face.Width, face.Height).GetRejection(width, height, originalFaces) is { } invalidArea)
            return new(null, invalidArea);
        int left = Math.Max(0, (int)Math.Floor((face.X - face.Width) * width));
        int top = Math.Max(0, (int)Math.Floor((face.Y - face.Height) * height));
        int right = Math.Min(width, (int)Math.Ceiling((face.X + face.Width * 2) * width));
        int bottom = Math.Min(height, (int)Math.Ceiling((face.Y + face.Height * 2) * height));
        var region = new PhotoFuseRegion(selection.Frame, left, top, right - left, bottom - top);
        string? rejection = null;
        // Blink/expression edits can be measured on facial detail. A changed pose instead uses
        // surrounding stationary detail; desired facial differences are not alignment failures.
        foreach (bool matchFace in selection.IsArea ? new[] { false } : new[] { true, false })
        {
            var alignment = PhotoFuseSubjectAlignment.Align(frames[selection.Frame], frames[0], width, height,
                selection, searchHint, originalFaces, matchFace, token);
            if (alignment.Transform is not { } transform) { rejection = alignment.Rejection; continue; }
            var seam = PhotoFuseSeamFinder.Find(frames[selection.Frame], frames[0], transform, width, height,
                region, selection, originalFaces, token);
            if (seam.Alpha is { } alpha) return new(new(region, transform, alpha, matchFace), null);
            rejection = seam.Rejection;
        }
        return new(null, rejection);
    }

    internal static Rendering TryRender(IReadOnlyList<byte[]> frames, int width, int height,
        IReadOnlyList<PhotoFuseFaceSelection> selections, IReadOnlyList<PhotoFuseTransform?> searchHints,
        IReadOnlyList<PhotoFuseFaceBounds> originalFaces, CancellationToken token) =>
        TryRenderSelections(frames, width, height, selections.Select(face => (PhotoFusePatchSelection)face).ToArray(),
            searchHints, originalFaces, token);

    internal static Rendering TryRenderSelections(IReadOnlyList<byte[]> frames, int width, int height,
        IReadOnlyList<PhotoFusePatchSelection> selections, IReadOnlyList<PhotoFuseTransform?> searchHints,
        IReadOnlyList<PhotoFuseFaceBounds> originalFaces, CancellationToken token)
    {
        var output = (byte[])frames[0].Clone();
        var occupied = new byte[width * height];
        var regions = new List<PhotoFuseRegion>();
        var matchFacialPixels = new List<bool>();
        long maskCharacters = 0;
        foreach (var selection in selections)
        {
            PhotoFuseTransform? hint = selection.Frame >= 0 && selection.Frame < searchHints.Count
                ? searchHints[selection.Frame] : null;
            var prepared = BuildPatch(frames, width, height, selection, hint, originalFaces, token);
            if (prepared.Patch is not { } patch) return new(null, [], prepared.Rejection);
            var region = patch.Region;
            var map = PhotoFuseSampleMap.FromPreview(patch.Transform, width, height);
            for (int y = 0; y < region.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < region.Width; x++)
                {
                    byte alpha = patch.Alpha[y * region.Width + x];
                    if (alpha == 0) continue;
                    int bx = region.Left + x, by = region.Top + y, pixel = by * width + bx;
                    if (occupied[pixel] != 0)
                        return new(null, [], "These replacement seams overlap. Restore one replacement to its original.");
                    occupied[pixel] = 1;
                    var point = map.At(bx, by);
                    BlendPixel(output, pixel * 4, frames[selection.Frame], width, point.X, point.Y, alpha);
                }
            }
            using var compressed = new MemoryStream();
            using (var zipper = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
                zipper.Write(patch.Alpha);
            maskCharacters += (compressed.Length + 2) / 3 * 4;
            if (maskCharacters > PhotoFuseSession.MaximumLineageBytes)
                return new(null, [], "The replacement masks exceed the portable metadata budget. Restore some replacements to their originals.");
            regions.Add(region with { SubjectTransform = patch.Transform,
                CompressedMask = Convert.ToBase64String(compressed.ToArray()) });
            matchFacialPixels.Add(patch.MatchFacialPixels);
        }
        return new(output, regions.ToArray(), null, matchFacialPixels.ToArray());
    }

    private static void BlendPixel(byte[] output, int offset, byte[] donor, int width, double x, double y, byte alpha)
    {
        double weight = alpha / 255.0;
        for (int c = 0; c < 3; c++)
        {
            double sample = PhotoFuseRegistration.Sample(donor, width, x, y, c);
            double value = PhotoFuseComposer.ToLinear(sample) * weight +
                PhotoFuseComposer.ToLinear(output[offset + c]) * (1 - weight);
            output[offset + c] = PhotoFuseComposer.FromLinear(value);
        }
    }
}
