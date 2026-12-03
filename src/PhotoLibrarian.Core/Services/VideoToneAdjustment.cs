// Copyright (c) Duncan Lawler. All Rights Reserved.
namespace PhotoLibrarian.Core.Services;

internal static class VideoToneAdjustment
{
    internal static void ApplyBrightnessContrastNv12(
        byte[] frame, int width, int height, uint nominalRange, int brightness, int contrast)
    {
        int lumaLength = GetLumaLength(frame, width, height);
        if (brightness is < -100 or > 100)
            throw new ArgumentOutOfRangeException(nameof(brightness));
        if (contrast is < 0 or > 200)
            throw new ArgumentOutOfRangeException(nameof(contrast));
        if (brightness == 0 && contrast == 100)
            return;

        (int minimum, int maximum) = nominalRange switch
        {
            1 => (0, 255),
            2 => (16, 235),
            3 => (48, 208),
            4 => (64, 127),
            _ => throw new NotSupportedException(
                "Windows did not report a supported NV12 nominal range for brightness and contrast.")
        };
        int midpointTwice = minimum + maximum;
        int lumaRange = maximum - minimum;

        for (int index = 0; index < lumaLength; index++)
        {
            int numerator = midpointTwice * 100 +
                (frame[index] * 2 - midpointTwice) * contrast + brightness * (lumaRange * 2);
            int adjusted = numerator >= 0
                ? (numerator + 100) / 200
                : (numerator - 100) / 200;
            frame[index] = (byte)Math.Clamp(adjusted, minimum, maximum);
        }
    }

    internal static void ApplySaturationNv12(byte[] frame, int width, int height, uint nominalRange, int saturationPercent)
    {
        if (saturationPercent == 100) return;
        if (saturationPercent is < 0 or > 150)
            throw new ArgumentOutOfRangeException(nameof(saturationPercent));
        var (minimum, maximum) = nominalRange switch
        {
            1 => (0, 255),
            2 => (16, 240),
            _ => throw new ArgumentOutOfRangeException(nameof(nominalRange), "Expected full- or limited-range NV12.")
        };
        const int center = 128;
        var chroma = frame.AsSpan(GetLumaLength(frame, width, height));
        if (saturationPercent == 0)
        {
            chroma.Fill(center);
            return;
        }

        for (int index = 0; index < chroma.Length; index += 2)
        {
            int u = chroma[index] - center, v = chroma[index + 1] - center;
            int uLimit = u < 0 ? center - minimum : maximum - center;
            int vLimit = v < 0 ? center - minimum : maximum - center;
            int absU = Math.Abs(u), absV = Math.Abs(v);
            int gain = saturationPercent, divisor = 100;
            if (absU * gain > uLimit * divisor || absV * gain > vLimit * divisor)
            {
                // Limit the pair by the same factor rather than clipping U and V independently.
                (gain, divisor) = absU * vLimit >= absV * uLimit ? (uLimit, absU) : (vLimit, absV);
            }
            chroma[index] = (byte)((center * divisor + u * gain + divisor / 2) / divisor);
            chroma[index + 1] = (byte)((center * divisor + v * gain + divisor / 2) / divisor);
        }
    }

    internal static void ApplySepiaNv12(byte[] frame, int width, int height, uint nominalRange, CancellationToken token)
    {
        int chroma = GetLumaLength(frame, width, height);
        var (minimum, maximum, peakCb, peakCr) = nominalRange switch
        {
            1 => (0, 255, 36, 27),
            2 => (16, 235, 32, 24),
            _ => throw new ArgumentOutOfRangeException(nameof(nominalRange), "Expected full- or limited-range NV12.")
        };
        int span = maximum - minimum;
        const int center = 128;
        for (int row = 0; row < height; row += 2)
        {
            token.ThrowIfCancellationRequested();
            int top = row * width;
            int bottom = top + width;
            for (int col = 0; col < width; col += 2)
            {
                int a = frame[top + col], b = frame[top + col + 1];
                int c = frame[bottom + col], d = frame[bottom + col + 1];
                int darkest = Math.Min(Math.Min(a, b), Math.Min(c, d));
                int brightest = Math.Max(Math.Max(a, b), Math.Max(c, d));

                // Negative Cb and positive Cr give warm midtones in all supported SDR matrices.
                // Fade the shared tint near black and white using all four luma samples.
                int strength = 2 * Math.Max(0, Math.Min(darkest - minimum, maximum - brightest));
                frame[chroma++] = (byte)(center - (peakCb * strength + span / 2) / span);
                frame[chroma++] = (byte)(center + (peakCr * strength + span / 2) / span);
            }
        }
    }

    private static int GetLumaLength(byte[] frame, int width, int height)
    {
        if (width <= 0 || (width & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(width), "NV12 frame width must be positive and even.");
        if (height <= 0 || (height & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(height), "NV12 frame height must be positive and even.");

        int lumaLength = checked(width * height);
        if (frame.Length != checked(lumaLength + lumaLength / 2))
            throw new InvalidDataException("Windows returned an incomplete NV12 video frame.");
        return lumaLength;
    }
}
