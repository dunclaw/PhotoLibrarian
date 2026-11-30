// Copyright (c) Duncan Lawler. All Rights Reserved.
using PhotoLibrarian.Core.Models;

namespace PhotoLibrarian.Core.Services;

public readonly record struct PhotoFuseFaceBounds(double X, double Y, double Width, double Height)
{
    public static PhotoFuseFaceBounds From(FaceRegion face) => new(face.X, face.Y, face.Width, face.Height);
    internal bool IsValid => double.IsFinite(X) && double.IsFinite(Y) &&
        double.IsFinite(Width) && double.IsFinite(Height) && X >= 0 && Y >= 0 &&
        Width > 0 && Height > 0 && X + Width <= 1 && Y + Height <= 1;
}

public sealed record PhotoFuseFaceSelection(int Frame, PhotoFuseFaceBounds Target, PhotoFuseFaceBounds Donor);

public readonly record struct PhotoFuseArea(double X, double Y, double Width, double Height)
{
    internal PhotoFuseFaceBounds Bounds => new(X, Y, Width, Height);

    public string? GetRejection(int width, int height, IReadOnlyList<PhotoFuseFaceBounds> protectedFaces)
    {
        if (!Bounds.IsValid) return "The selected region is outside the photo.";
        if (Math.Min(Width * width, Height * height) < PhotoFuseSubjectAlignment.MinimumPreviewSide)
            return "This region is too small in the preview for a reliable replacement.";
        foreach (var face in protectedFaces)
            if (X <= face.X + face.Width && X + Width >= face.X && Y <= face.Y + face.Height && Y + Height >= face.Y)
                return "The selected region overlaps a protected face. Use the face replacement instead.";
        return null;
    }
}

public sealed record PhotoFuseAreaSelection(int Frame, PhotoFuseArea Area,
    IReadOnlyList<PhotoFuseFaceBounds> DonorFaces);

internal readonly record struct PhotoFusePatchSelection(int Frame, PhotoFuseFaceBounds Target,
    PhotoFuseFaceBounds? DonorFace, PhotoFuseFaceBounds[]? DonorFaces = null)
{
    public static implicit operator PhotoFusePatchSelection(PhotoFuseFaceSelection face) =>
        new(face.Frame, face.Target, face.Donor);

    internal bool IsArea => DonorFace is null;

    internal bool IsValid => Target.IsValid && (DonorFace?.IsValid ?? true) &&
        (DonorFaces?.All(face => face.IsValid) ?? true);

    internal bool HitsBaseFace(double x, double y, IReadOnlyList<PhotoFuseFaceBounds> faces, int width, int height) =>
        PhotoFuseSubjectAlignment.WithinOtherFace(x, y, faces, IsArea ? default : Target, width, height);

    // Include all bilinear taps, not only the center of the donor sample.
    internal bool HitsDonorFace(double x, double y, int width, int height)
    {
        if (DonorFaces is not { Length: > 0 }) return false;
        double left = Math.Floor(x), top = Math.Floor(y);
        foreach (var face in DonorFaces)
            if (left <= (face.X + face.Width) * width && left + 1 >= face.X * width &&
                top <= (face.Y + face.Height) * height && top + 1 >= face.Y * height)
                return true;
        return false;
    }

    internal bool InCore(double x, double y, double sx, double sy, int width, int height) =>
        DonorFace is { } source
            ? PhotoFuseSeamFinder.WithinEllipse(x, y, Target, width, height, 0.60) ||
              PhotoFuseSeamFinder.WithinEllipse(sx, sy, source, width, height, 0.60)
            : PhotoFuseSubjectAlignment.WithinFace(x, y, Target, width, height);

    internal bool IsAlignmentSample(double x, double y, double sx, double sy,
        IReadOnlyList<PhotoFuseFaceBounds> faces, int width, int height, bool matchFacialPixels) =>
        !HitsBaseFace(x, y, faces, width, height) && !HitsDonorFace(sx, sy, width, height) &&
        (matchFacialPixels || (!PhotoFuseSubjectAlignment.WithinFace(x, y, Target, width, height) &&
            (DonorFace is not { } source || !PhotoFuseSubjectAlignment.WithinFace(sx, sy, source, width, height))));

    internal int ContextQuadrant(double x, double y, int width, int height) =>
        (x >= (Target.X + Target.Width / 2) * width ? 1 : 0) +
        (y >= (Target.Y + Target.Height / 2) * height ? 2 : 0);
}

internal static class PhotoFuseSubjectAlignment
{
    private const int MaximumFitSamples = 4096;
    internal const int MinimumPreviewSide = 24;
    internal const int MinimumAgreementSamples = 400;
    internal const double ContextAgreement = 0.70;
    internal const int RgbTolerance = 24;
    internal sealed record Result(PhotoFuseTransform? Transform, string? Rejection);
    private readonly record struct Fit(double X, double Y, double Angle, double Scale, double Inliers);

    internal static Result Align(byte[] donor, byte[] basis, int width, int height,
        PhotoFusePatchSelection selection, PhotoFuseTransform? searchHint,
        IReadOnlyList<PhotoFuseFaceBounds> originalFaces, bool matchFacialPixels, CancellationToken token)
    {
        var target = selection.Target;
        var source = selection.DonorFace ?? target;
        string subject = selection.IsArea ? "region" : "face";
        if (!selection.IsValid) return new(null, "A selection or protected face is outside its photo.");
        double faceWidth = target.Width * width, faceHeight = target.Height * height;
        if (Math.Min(faceWidth, faceHeight) < MinimumPreviewSide ||
            Math.Min(source.Width * width, source.Height * height) < MinimumPreviewSide)
            return new(null, $"This {subject} is too small in the preview for a reliable replacement.");
        double initialScale = Math.Sqrt(target.Width * target.Height / (source.Width * source.Height));
        if (initialScale is < 0.75 or > 1.33)
            return new(null, "The replacement face differs too much in size.");
        double tx = (target.X + target.Width / 2) * width - (width - 1) / 2.0;
        double ty = (target.Y + target.Height / 2) * height - (height - 1) / 2.0;
        double sx = (source.X + source.Width / 2) * width - (width - 1) / 2.0;
        double sy = (source.Y + source.Height / 2) * height - (height - 1) / 2.0;
        var boxTransform = new PhotoFuseTransform(tx - initialScale * sx, ty - initialScale * sy, 0, initialScale - 1);
        var initial = matchFacialPixels ? boxTransform : searchHint ?? boxTransform;
        double baseScale = 1 + initial.ScaleDelta;
        double context = matchFacialPixels ? 1.3 : 2.5;
        int analysisScale = Math.Max(1, (int)Math.Ceiling(Math.Max(faceWidth, faceHeight) * context / 256));
        int aw = Math.Max(24, (int)Math.Round(faceWidth * context / analysisScale));
        int ah = Math.Max(24, (int)Math.Round(faceHeight * context / analysisScale));
        var first = new byte[aw * ah];
        var second = new byte[first.Length];
        var valid = new bool[first.Length];
        var initialMap = PhotoFuseSampleMap.FromPreview(initial, width, height);
        double cx = tx + (width - 1) / 2.0, cy = ty + (height - 1) / 2.0;
        for (int y = 0; y < ah; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < aw; x++)
            {
                double bx = cx + (x - (aw - 1) / 2.0) * analysisScale;
                double by = cy + (y - (ah - 1) / 2.0) * analysisScale;
                var p = initialMap.At(bx, by);
                if (!PhotoFuseRegistration.Inside(bx, by, width, height) ||
                    !PhotoFuseRegistration.Inside(p.X, p.Y, width, height)) continue;
                first[y * aw + x] = Luma(donor, width, p.X, p.Y);
                second[y * aw + x] = Luma(basis, width, bx, by);
                valid[y * aw + x] = selection.IsAlignmentSample(bx, by, p.X, p.Y,
                    originalFaces, width, height, matchFacialPixels);
            }
        }
        var current = AlignmentImage.FromNv12(first, aw, ah, 1, token);
        var reference = AlignmentImage.FromNv12(second, aw, ah, 1, token);
        var samples = current.Samples.Where(index => valid[index] && valid[index - 1] &&
            valid[index + 1] && valid[index - aw] && valid[index + aw]).ToArray();
        if (samples.Length < 80 || selection.IsArea &&
            samples.GroupBy(index => (index % aw >= aw / 2, index / aw >= ah / 2)).Count(group => group.Count() >= 20) != 4)
            return new(null, "There is not enough surrounding detail to align this replacement reliably.");
        // Bound the fit work, not photo/face counts. The RGB holdout and feather are checked
        // across the working grid, then checked against the native source pixels before export.
        int sampleStride = Math.Max(1, (samples.Length + MaximumFitSamples - 1) / MaximumFitSamples);
        if (sampleStride > 1) samples = samples.Where((_, index) => index % sampleStride == 0).ToArray();
        double step = Math.Min(faceWidth, faceHeight) * 0.12 / analysisScale;
        var (hintSin, hintCos) = Math.SinCos(initial.Angle);
        double mappedX = baseScale * (hintCos * sx - hintSin * sy) + initial.X;
        double mappedY = baseScale * (hintSin * sx + hintCos * sy) + initial.Y;
        double boxScale = initialScale / baseScale;
        Fit[] seeds = [new(0, 0, 0, 1, 0), new(step, 0, 0, 1, 0), new(-step, 0, 0, 1, 0),
            new(0, step, 0, 1, 0), new(0, -step, 0, 1, 0),
            new(0, 0, Math.PI / 30, 1, 0), new(0, 0, -Math.PI / 30, 1, 0),
            new(-boxScale * (mappedX - tx) / analysisScale, -boxScale * (mappedY - ty) / analysisScale,
                -initial.Angle, boxScale, 0)];
        var fits = new List<(PhotoFuseTransform Transform, double Error)>();
        foreach (var seed in seeds.Distinct())
        {
            var result = FitPixels(current, reference, samples, seed, selection.IsArea ? valid : null, token);
            if (result is not { Inliers: >= 0.80 } fit) continue;
            if (Math.Sqrt(fit.X * fit.X + fit.Y * fit.Y) * analysisScale >
                Math.Min(faceWidth, faceHeight) * 0.35 || Math.Abs(fit.Angle) > Math.PI / 12) continue;
            double totalScale = baseScale * fit.Scale;
            if (totalScale is < 0.75 or > 1.33) continue;
            var (sin, cos) = Math.SinCos(fit.Angle);
            var found = new PhotoFuseTransform(
                fit.Scale * (cos * initial.X - sin * initial.Y) + fit.X * analysisScale +
                    (1 - fit.Scale * cos) * tx + fit.Scale * sin * ty,
                fit.Scale * (sin * initial.X + cos * initial.Y) + fit.Y * analysisScale -
                    fit.Scale * sin * tx + (1 - fit.Scale * cos) * ty,
                initial.Angle + fit.Angle, totalScale - 1);
            var quality = CheckContext(donor, basis, width, height, selection, originalFaces, found, matchFacialPixels, token);
            if (quality.Accepted) fits.Add((found, quality.Error));
        }
        if (fits.Count == 0) return new(null, selection.IsArea
            ? "The detail around this region does not align reliably."
            : "The surrounding head, clothing or background does not align reliably.");
        var best = fits.MinBy(fit => fit.Error);
        foreach (var fit in fits)
        {
            if (fit.Error > best.Error + 0.5) continue;
            foreach (double y in new[] { target.Y * height, (target.Y + target.Height) * height })
            foreach (double x in new[] { target.X * width, (target.X + target.Width) * width })
            {
                var a = fit.Transform.SourceAt(x, y, width, height);
                var b = best.Transform.SourceAt(x, y, width, height);
                if (Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2)) > 1.5)
                    return new(null, $"This {subject} has multiple competing alignments.");
            }
        }
        return new(best.Transform, null);
    }

    private static Fit? FitPixels(AlignmentImage current, AlignmentImage reference, int[] samples,
        Fit seed, bool[]? valid, CancellationToken token)
    {
        const int parameters = 5;
        int width = current.Width, height = current.Height;
        double cx = (width - 1) / 2.0, cy = (height - 1) / 2.0;
        double x = seed.X, y = seed.Y, angle = seed.Angle, logScale = Math.Log(seed.Scale), offset = 0, sigma = 12;
        int inliers = 0;
        var matrix = new double[parameters * parameters];
        var gradient = new double[parameters];
        var errors = new List<double>(2048);
        int stride = Math.Max(1, samples.Length / 2048);
        for (int iteration = 0; iteration < 30; iteration++)
        {
            token.ThrowIfCancellationRequested();
            Array.Clear(matrix);
            Array.Clear(gradient);
            errors.Clear();
            var (sin, cos) = Math.SinCos(angle);
            double scale = Math.Exp(logScale), threshold = Math.Max(4, 4.685 * sigma);
            inliers = 0;
            int sampleNumber = 0;
            foreach (int index in samples)
            {
                double px = index % width - cx, py = index / width - cy;
                double rx = scale * (cos * px - sin * py), ry = scale * (sin * px + cos * py);
                double qx = rx + x + cx, qy = ry + y + cy;
                if (qx < 1 || qy < 1 || qx >= width - 2 || qy >= height - 2) continue;
                int cellX = (int)qx, cellY = (int)qy;
                int cell = cellY * width + cellX;
                if (valid is not null && !(valid[cell] && valid[cell + 1] && valid[cell + width] && valid[cell + width + 1]))
                    continue;
                double fx = qx - cellX, fy = qy - cellY;
                double error = Sample(reference.Pixels, width, cell, fx, fy) + offset - current.Pixels[index];
                if (sampleNumber++ % stride == 0) errors.Add(Math.Abs(error));
                if (Math.Abs(error) >= threshold) continue;
                inliers++;
                double gx = Sample(reference.GradientX, width, cell, fx, fy);
                double gy = Sample(reference.GradientY, width, cell, fx, fy);
                double rotation = -gx * ry + gy * rx;
                double zoom = gx * rx + gy * ry;
                double ratio = error / threshold;
                double residual = 1 - ratio * ratio;
                double weight = residual * residual;
                AccumulateSimilarity(matrix, gradient, gx, gy, rotation, zoom, weight, error);
            }
            if (inliers < 80 || errors.Count == 0) return null;
            errors.Sort();
            sigma = Math.Max(1, 1.4826 * errors[errors.Count / 2]);
            for (int r = 0; r < parameters; r++)
                for (int c = 0; c < r; c++) matrix[r * parameters + c] = matrix[c * parameters + r];
            if (RigidAligner.Solve(matrix, gradient) is not { } delta) return null;
            x -= delta[0]; y -= delta[1]; angle -= delta[2]; logScale -= delta[3]; offset -= delta[4];
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(angle) ||
                !double.IsFinite(logScale) || Math.Abs(x) > width * 0.35 || Math.Abs(y) > height * 0.35 ||
                Math.Abs(angle) > 0.3 || Math.Abs(logScale) > 0.3 || Math.Abs(offset) > 30) return null;
            if (Math.Abs(delta[0]) + Math.Abs(delta[1]) < 0.004 &&
                (Math.Abs(delta[2]) + Math.Abs(delta[3])) * Math.Max(width, height) < 0.008) break;
        }
        return new(x, y, angle, Math.Exp(logScale), inliers / (double)samples.Length);
    }

    private static void AccumulateSimilarity(double[] matrix, double[] gradient, double gx, double gy,
        double rotation, double zoom, double weight, double error)
    {
        // Upper triangle of the weighted outer product for [x, y, angle, log-scale, offset].
        double wx = weight * gx, wy = weight * gy, wr = weight * rotation, wz = weight * zoom;
        matrix[0] += wx * gx;
        matrix[1] += wx * gy;
        matrix[2] += wx * rotation;
        matrix[3] += wx * zoom;
        matrix[4] += wx;
        matrix[6] += wy * gy;
        matrix[7] += wy * rotation;
        matrix[8] += wy * zoom;
        matrix[9] += wy;
        matrix[12] += wr * rotation;
        matrix[13] += wr * zoom;
        matrix[14] += wr;
        matrix[18] += wz * zoom;
        matrix[19] += wz;
        matrix[24] += weight;
        gradient[0] += wx * error;
        gradient[1] += wy * error;
        gradient[2] += wr * error;
        gradient[3] += wz * error;
        gradient[4] += weight * error;
    }

    private static (bool Accepted, double Error) CheckContext(byte[] donor, byte[] basis, int width, int height,
        PhotoFusePatchSelection selection, IReadOnlyList<PhotoFuseFaceBounds> originalFaces,
        PhotoFuseTransform transform, bool matchFacialPixels, CancellationToken token)
    {
        var face = selection.Target;
        var source = selection.DonorFace ?? face;
        double scale = 1 + transform.ScaleDelta;
        var (sin, cos) = Math.SinCos(transform.Angle);
        double px = (source.X + source.Width / 2) * width - (width - 1) / 2.0;
        double py = (source.Y + source.Height / 2) * height - (height - 1) / 2.0;
        double mx = scale * (cos * px - sin * py) + transform.X + (width - 1) / 2.0;
        double my = scale * (sin * px + cos * py) + transform.Y + (height - 1) / 2.0;
        if (Math.Pow((mx - (face.X + face.Width / 2) * width) / (face.Width * width), 2) +
            Math.Pow((my - (face.Y + face.Height / 2) * height) / (face.Height * height), 2) > 0.5 * 0.5)
            return (false, double.MaxValue);
        Span<long> counts = stackalloc long[selection.IsArea ? 4 : 1];
        Span<long> inliers = stackalloc long[counts.Length];
        counts.Clear();
        inliers.Clear();
        double total = 0;
        double padding = matchFacialPixels ? 0 : 0.75;
        int left = Math.Max(0, (int)Math.Ceiling((face.X - face.Width * padding) * width));
        int top = Math.Max(0, (int)Math.Ceiling((face.Y - face.Height * padding) * height));
        int right = Math.Min(width - 1, (int)Math.Floor((face.X + face.Width * (1 + padding)) * width));
        int bottom = Math.Min(height - 1, (int)Math.Floor((face.Y + face.Height * (1 + padding)) * height));
        var map = PhotoFuseSampleMap.FromPreview(transform, width, height);
        for (int y = top; y <= bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = left; x <= right; x++)
            {
                var point = map.At(x, y);
                if (!PhotoFuseRegistration.Inside(point.X, point.Y, width, height) ||
                    !selection.IsAlignmentSample(x, y, point.X, point.Y, originalFaces, width, height, matchFacialPixels))
                    continue;
                double error = PhotoFuseRegistration.RgbError(donor, width, point.X, point.Y, basis, (y * width + x) * 4);
                total += Math.Min(40, error);
                int sector = selection.IsArea ? selection.ContextQuadrant(x, y, width, height) : 0;
                counts[sector]++;
                if (error <= RgbTolerance) inliers[sector]++;
            }
        }
        long count = 0;
        foreach (long sectorCount in counts) count += sectorCount;
        return (HasContextAgreement(counts, inliers), count == 0 ? double.MaxValue : total / count);
    }

    internal static bool HasContextAgreement(ReadOnlySpan<long> counts, ReadOnlySpan<long> inliers)
    {
        for (int i = 0; i < counts.Length; i++)
            if (counts[i] < MinimumAgreementSamples / counts.Length || inliers[i] < counts[i] * ContextAgreement)
                return false;
        return true;
    }

    internal static bool WithinFace(double x, double y, PhotoFuseFaceBounds face, int width, int height) =>
        x >= face.X * width && x <= (face.X + face.Width) * width &&
        y >= face.Y * height && y <= (face.Y + face.Height) * height;

    internal static bool WithinOtherFace(double x, double y, IReadOnlyList<PhotoFuseFaceBounds> faces,
        PhotoFuseFaceBounds selected, int width, int height)
    {
        for (int i = 0; i < faces.Count; i++)
        {
            var face = faces[i];
            if (face != selected && WithinFace(x, y, face, width, height)) return true;
        }
        return false;
    }

    private static byte Luma(byte[] pixels, int width, double x, double y) =>
        (byte)((29 * PhotoFuseRegistration.Sample(pixels, width, x, y, 0) +
            150 * PhotoFuseRegistration.Sample(pixels, width, x, y, 1) +
            77 * PhotoFuseRegistration.Sample(pixels, width, x, y, 2)) / 256);

    private static double Sample(float[] pixels, int width, int index, double fx, double fy)
    {
        double top = pixels[index] + (pixels[index + 1] - pixels[index]) * fx;
        double bottom = pixels[index + width] + (pixels[index + width + 1] - pixels[index + width]) * fx;
        return top + (bottom - top) * fy;
    }
}
