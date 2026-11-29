// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.IO.Compression;

namespace PhotoLibrarian.Core.Services;

internal sealed record PhotoFuseReview(PhotoFusePatchSelection[] Selections,
    PhotoFuseFaceBounds[] ProtectedFaces, bool[] MatchFacialPixels);

internal static class PhotoFuseNativeComposer
{
    // Independent X/Y ratios account for rounding the two preview dimensions separately.
    internal readonly record struct BaseToDonor(double XX, double XY, double YX, double YY, double X, double Y)
    {
        internal (double X, double Y) At(double x, double y) => (XX * x + XY * y + X, YX * x + YY * y + Y);

        internal static BaseToDonor Lift(PhotoFuseTransform transform, int previewWidth, int previewHeight,
            int width, int height)
        {
            double sx = width / (double)previewWidth, sy = height / (double)previewHeight;
            var (sin, cos) = Math.SinCos(transform.Angle);
            double inv = 1 / (1 + transform.ScaleDelta);
            double xx = cos * inv, xy = sin * inv * sx / sy, yx = -sin * inv * sy / sx, yy = cos * inv;
            double cx = (width - 1) / 2.0, cy = (height - 1) / 2.0;
            double dx = cx + transform.X * sx, dy = cy + transform.Y * sy;
            return new(xx, xy, yx, yy, cx - xx * dx - xy * dy, cy - yx * dx - yy * dy);
        }
    }

    internal sealed record NativeRegion(int Frame, int Left, int Top, int Width, int Height,
        BaseToDonor Transform, string Mask);
    internal sealed record Result(NativeRegion? Region, string? Rejection);

    internal static byte[] ReadMask(PhotoFuseRegion region)
    {
        using var encoded = new MemoryStream(Convert.FromBase64String(region.CompressedMask!));
        using var zipper = new ZLibStream(encoded, CompressionMode.Decompress);
        var alpha = new byte[checked(region.Width * region.Height)];
        zipper.ReadExactly(alpha);
        if (zipper.ReadByte() != -1) throw new InvalidDataException("The reviewed replacement mask is invalid.");
        return alpha;
    }

    internal static int[] IndexMasks(IReadOnlyList<PhotoFuseRegion> regions, int width, int height,
        CancellationToken token)
    {
        var occupied = new int[checked(width * height)];
        for (int i = 0; i < regions.Count; i++)
        {
            var region = regions[i];
            var alpha = ReadMask(region);
            for (int y = 0; y < region.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < region.Width; x++)
                    if (alpha[y * region.Width + x] != 0)
                        occupied[(y + region.Top) * width + x + region.Left] = i + 1;
            }
        }
        return occupied;
    }

    internal static bool IsOpaque(BgraBitmapLock image, int height, CancellationToken token)
    {
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = image.Row(y);
            for (int i = 3; i < row.Length; i += 4)
                if (row[i] != 255) return false;
        }
        return true;
    }

    internal static Result Apply(BgraBitmapLock basis, BgraBitmapLock donor, int width, int height,
        int previewWidth, int previewHeight, PhotoFuseRegion region, PhotoFuseReview review, int index,
        int[] occupied, long remainingMaskCharacters, CancellationToken token)
    {
        var alpha = ReadMask(region);
        var transform = BaseToDonor.Lift(region.SubjectTransform!.Value, previewWidth, previewHeight, width, height);
        var selection = review.Selections[index];
        var face = selection.Target;
        string subject = selection.IsArea ? "region" : "face";
        int left = NativeEdge(region.Left, width, previewWidth);
        int top = NativeEdge(region.Top, height, previewHeight);
        int right = NativeEdge(region.Left + region.Width, width, previewWidth);
        int bottom = NativeEdge(region.Top + region.Height, height, previewHeight);
        bool covers = selection.DonorFace is { } source
            ? CoresWithinCrop(transform, face, source, width, height, left, top, right, bottom)
            : Math.Ceiling(face.X * width) >= left && Math.Floor((face.X + face.Width) * width) < right &&
              Math.Ceiling(face.Y * height) >= top && Math.Floor((face.Y + face.Height) * height) < bottom;
        if (!covers)
            return new(null, $"The approved mask does not fully cover the selected {subject} at full resolution.");
        if (!CheckAlignment(basis, donor, width, height, previewWidth, previewHeight, occupied,
            transform, review, index, token))
            return new(null, "This replacement does not align reliably at full resolution. Choose a different shot.");

        long count = 0, inliers = 0;
        using var compressed = new MemoryStream();
        using var zipper = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true);
        var maskBuffer = new byte[8192];
        int written = 0;
        for (int y = top; y < bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            var output = basis.Row(y);
            double py = PreviewPoint(y, previewHeight, height) - region.Top;
            int iy = PreviewCell(y, previewHeight, height) - region.Top;
            for (int x = left; x < right; x++)
            {
                double px = PreviewPoint(x, previewWidth, width) - region.Left;
                int ix = PreviewCell(x, previewWidth, width) - region.Left;
                byte weight = InterpolateMask(alpha, region.Width, region.Height, px, py, ix, iy);
                var (sx, sy) = transform.At(x, y);
                if (weight != 255 && selection.InCore(x, y, sx, sy, width, height))
                    return new(null, $"The approved mask does not fully cover the selected {subject} at full resolution.");

                if (weight != 0)
                {
                    if (x == 0 || y == 0 || x == width - 1 || y == height - 1 ||
                        selection.HitsBaseFace(x, y, review.ProtectedFaces, width, height) ||
                        selection.HitsDonorFace(sx, sy, width, height) ||
                        !PhotoFuseRegistration.Inside(sx, sy, width, height))
                        return new(null, "The full-resolution blend would cross an image edge or a protected face.");

                    var pixel = output.Slice(x * 4, 3);
                    var sample = new DonorSample(donor, sx, sy);
                    if (weight != 255)
                    {
                        count++;
                        if (sample.AgreesWith(pixel)) inliers++;
                    }
                    double fraction = weight / 255.0;
                    for (int c = 0; c < pixel.Length; c++)
                        pixel[c] = PhotoFuseComposer.FromLinear(PhotoFuseComposer.ToLinear(sample.Channel(c)) * fraction +
                            PhotoFuseComposer.ToLinear(pixel[c]) * (1 - fraction));
                }
                maskBuffer[written++] = weight;
                if (written == maskBuffer.Length)
                {
                    zipper.Write(maskBuffer);
                    if ((compressed.Length + 2) / 3 * 4 > remainingMaskCharacters)
                        return MetadataBudgetExceeded();
                    written = 0;
                }
            }
        }
        if (!PhotoFuseSeamFinder.HasCleanFeather(count, inliers, face, width, height))
            return new(null, "The approved blend has no clean seam at full resolution. Choose a different shot.");

        zipper.Write(maskBuffer.AsSpan(0, written));
        zipper.Dispose();
        if ((compressed.Length + 2) / 3 * 4 > remainingMaskCharacters)
            return MetadataBudgetExceeded();
        return new(new(region.Frame, left, top, right - left, bottom - top, transform,
            Convert.ToBase64String(compressed.GetBuffer(), 0, checked((int)compressed.Length))), null);
    }

    private static Result MetadataBudgetExceeded() =>
        new(null, "The full-resolution masks exceed the portable metadata budget. Restore some replacements to their originals.");

    private static bool CoresWithinCrop(BaseToDonor map, PhotoFuseFaceBounds face, PhotoFuseFaceBounds source,
        int width, int height, int left, int top, int right, int bottom)
    {
        double determinant = map.XX * map.YY - map.XY * map.YX;
        double sx = (source.X + source.Width / 2) * width - map.X;
        double sy = (source.Y + source.Height / 2) * height - map.Y;
        double rx = source.Width * width * 0.30, ry = source.Height * height * 0.30;
        double cx = (map.YY * sx - map.XY * sy) / determinant;
        double cy = (-map.YX * sx + map.XX * sy) / determinant;
        double dx = Math.Sqrt(Math.Pow(map.YY * rx, 2) + Math.Pow(map.XY * ry, 2)) / determinant;
        double dy = Math.Sqrt(Math.Pow(map.YX * rx, 2) + Math.Pow(map.XX * ry, 2)) / determinant;
        return Covers(cx, cy, dx, dy) &&
            Covers((face.X + face.Width / 2) * width, (face.Y + face.Height / 2) * height,
                face.Width * width * 0.30, face.Height * height * 0.30);

        bool Covers(double x, double y, double radiusX, double radiusY) =>
            x - radiusX > left - 1 && x + radiusX < right &&
            y - radiusY > top - 1 && y + radiusY < bottom;
    }

    private static bool CheckAlignment(BgraBitmapLock basis, BgraBitmapLock donor, int width, int height,
        int previewWidth, int previewHeight, int[] occupied, BaseToDonor transform,
        PhotoFuseReview review, int index, CancellationToken token)
    {
        var selection = review.Selections[index];
        var face = selection.Target;
        bool matchFace = review.MatchFacialPixels[index];
        double padding = matchFace ? 0 : 0.75;
        int left = Math.Max(0, (int)Math.Ceiling((face.X - face.Width * padding) * width));
        int top = Math.Max(0, (int)Math.Ceiling((face.Y - face.Height * padding) * height));
        int right = Math.Min(width - 1, (int)Math.Floor((face.X + face.Width * (1 + padding)) * width));
        int bottom = Math.Min(height - 1, (int)Math.Floor((face.Y + face.Height * (1 + padding)) * height));
        Span<long> counts = stackalloc long[selection.IsArea ? 4 : 1];
        Span<long> inliers = stackalloc long[counts.Length];
        counts.Clear();
        inliers.Clear();
        for (int y = top; y <= bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = basis.Row(y);
            int maskRow = PreviewCell(y, previewHeight, height) * previewWidth;
            for (int x = left; x <= right; x++)
            {
                // Compare only pixels that have not been (and will not be) replaced by another selection.
                int owner = occupied[maskRow + PreviewCell(x, previewWidth, width)];
                if (owner != 0 && owner != index + 1) continue;
                var (sx, sy) = transform.At(x, y);
                if (!PhotoFuseRegistration.Inside(sx, sy, width, height) ||
                    !selection.IsAlignmentSample(x, y, sx, sy, review.ProtectedFaces, width, height, matchFace))
                    continue;
                int sector = selection.IsArea ? selection.ContextQuadrant(x, y, width, height) : 0;
                counts[sector]++;
                if (new DonorSample(donor, sx, sy).AgreesWith(row.Slice(x * 4, 3))) inliers[sector]++;
            }
        }
        return PhotoFuseSubjectAlignment.HasContextAgreement(counts, inliers);
    }

    private static int NativeEdge(int edge, int nativeSize, int previewSize) =>
        (int)(((2L * edge * nativeSize) + previewSize - 1) / (2L * previewSize));

    private static double PreviewPoint(int point, int previewSize, int nativeSize) =>
        (point + 0.5) * previewSize / nativeSize - 0.5;

    private static int PreviewCell(int point, int previewSize, int nativeSize) =>
        (int)(((2L * point + 1) * previewSize) / (2L * nativeSize));

    private static byte InterpolateMask(byte[] alpha, int width, int height, double x, double y, int ix, int iy)
    {
        // Interpolate within the accepted support only. No expansion into protected areas or other masks.
        if (alpha[iy * width + ix] == 0) return 0;
        x = Math.Clamp(x, 0, width - 1);
        y = Math.Clamp(y, 0, height - 1);
        int x0 = (int)x, y0 = (int)y;
        int x1 = Math.Min(width - 1, x0 + 1), y1 = Math.Min(height - 1, y0 + 1);
        double u = x - x0, v = y - y0;
        double top = alpha[y0 * width + x0] * (1 - u) + alpha[y0 * width + x1] * u;
        double bottom = alpha[y1 * width + x0] * (1 - u) + alpha[y1 * width + x1] * u;
        return (byte)Math.Round(top * (1 - v) + bottom * v);
    }

    private readonly ref struct DonorSample
    {
        private readonly ReadOnlySpan<byte> _top, _bottom;
        private readonly double _u, _v;

        internal DonorSample(BgraBitmapLock donor, double x, double y)
        {
            int ix = (int)x, iy = (int)y;
            _top = donor.Row(iy).Slice(ix * 4, 7);
            _bottom = donor.Row(iy + 1).Slice(ix * 4, 7);
            (_u, _v) = (x - ix, y - iy);
        }

        internal double Channel(int c)
        {
            double top = _top[c] + (_top[c + 4] - _top[c]) * _u;
            double bottom = _bottom[c] + (_bottom[c + 4] - _bottom[c]) * _u;
            return top + (bottom - top) * _v;
        }

        internal bool AgreesWith(ReadOnlySpan<byte> pixel)
        {
            for (int c = 0; c < 3; c++)
                if (Math.Abs(Channel(c) - pixel[c]) > PhotoFuseSubjectAlignment.RgbTolerance) return false;
            return true;
        }
    }
}
