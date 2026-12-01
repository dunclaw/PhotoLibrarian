// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Numerics;

namespace PhotoLibrarian.WindBench;

internal sealed class Spectrum
{
    private readonly int _rate;
    private readonly double[] _window;
    private readonly Complex[] _roots;

    public int Size => _window.Length;
    public int Hop => Size / 2;
    public double Frequency(int bin) => bin * (double)_rate / Size;
    public double Window(int i) => _window[i];

    public Spectrum(int rate)
    {
        _rate = rate;
        int size = (int)BitOperations.RoundUpToPowerOf2((uint)(rate / 32));
        _window = new double[size];
        _roots = new Complex[size / 2];
        for (int i = 0; i < size; i++)
        {
            _window[i] = Math.Sin(Math.PI * i / size);
            if (i < _roots.Length)
                _roots[i] = Complex.FromPolarCoordinates(1, -2 * Math.PI * i / size);
        }
    }

    public void Read(Complex[] data, ReadOnlySpan<short> samples, int channels, int channel, int start)
    {
        int frames = samples.Length / channels;
        for (int i = 0; i < Size; i++)
        {
            int frame = start + i;
            data[i] = (uint)frame < (uint)frames ? samples[frame * channels + channel] * _window[i] : 0;
        }
        Transform(data, inverse: false);
    }

    public void Transform(Complex[] data, bool inverse)
    {
        for (int i = 1, j = 0; i < Size; i++)
        {
            int bit = Hop;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;
            if (i < j)
                (data[i], data[j]) = (data[j], data[i]);
        }
        for (int half = 1; half < Size; half *= 2)
        {
            int width = half * 2;
            for (int start = 0; start < Size; start += width)
            for (int i = 0; i < half; i++)
            {
                var root = _roots[i * (Size / width)];
                var even = data[start + i];
                var odd = data[start + i + half] * (inverse ? Complex.Conjugate(root) : root);
                data[start + i] = even + odd;
                data[start + i + half] = even - odd;
            }
        }
    }

    public static double Power(Complex sample) => sample.Real * sample.Real + sample.Imaginary * sample.Imaginary;
}

internal static class CoherenceProbe
{
    public static bool IsUsable(short[] pcm)
    {
        double left = 0, right = 0, cross = 0;
        for (int i = 0; i < pcm.Length; i += 2)
        {
            double l = pcm[i], r = pcm[i + 1];
            left += l * l;
            right += r * r;
            cross += l * r;
        }
        // Reject effectively empty channels and scaled/polarity-flipped copies. This cannot prove microphone provenance.
        return Math.Min(left, right) > 0.0001 * Math.Max(left, right) &&
            cross * cross < 0.999999 * left * right;
    }

    public static short[] Filter(short[] pcm, int rate, bool identity = false)
    {
        var fft = new Spectrum(rate);
        var left = new Complex[fft.Size];
        var right = new Complex[fft.Size];
        var overlap = new Complex[fft.Hop]; // Real/imaginary hold left/right overlap respectively.
        var cross = new Complex[fft.Hop + 1];
        var leftPower = new double[cross.Length];
        var rightPower = new double[cross.Length];
        var gain = new double[cross.Length];
        Array.Fill(gain, 1);
        var output = new short[pcm.Length];
        double hopSeconds = fft.Hop / (double)rate;
        double update = 1 - Math.Exp(-hopSeconds / 0.100);
        double attack = 1 - Math.Exp(-hopSeconds / 0.020);
        double release = 1 - Math.Exp(-hopSeconds / 0.120);
        int frames = pcm.Length / 2;
        for (int start = -fft.Hop; start < frames; start += fft.Hop)
        {
            fft.Read(left, pcm, 2, 0, start);
            fft.Read(right, pcm, 2, 1, start);
            if (!identity)
                ApplyMask();
            fft.Transform(left, inverse: true);
            fft.Transform(right, inverse: true);
            for (int i = 0; i < fft.Hop; i++)
            {
                double scale = fft.Window(i) / fft.Size;
                int frame = start + i;
                if ((uint)frame < (uint)frames)
                {
                    output[2 * frame] = RoundPcm(left[i].Real * scale + overlap[i].Real);
                    output[2 * frame + 1] = RoundPcm(right[i].Real * scale + overlap[i].Imaginary);
                }
                scale = fft.Window(i + fft.Hop) / fft.Size;
                overlap[i] = new(left[i + fft.Hop].Real * scale, right[i + fft.Hop].Real * scale);
            }
        }
        return output;

        void ApplyMask()
        {
            double low = 0, total = 0;
            for (int i = 0; i <= fft.Hop && fft.Frequency(i) < 3500; i++)
            {
                double power = (Spectrum.Power(left[i]) + Spectrum.Power(right[i])) * (i == 0 ? 1 : 2);
                total += power;
                low += power * (1 - SmoothStep((fft.Frequency(i) - 65) / 65));
            }
            double strength = SmoothStep((low / Math.Max(1, total) - 0.15) / 0.35) *
                SmoothStep((Math.Sqrt(low) / fft.Size - 125) / 425);
            for (int i = 0; i < fft.Hop && fft.Frequency(i) < 320; i++)
            {
                leftPower[i] += update * (Spectrum.Power(left[i]) - leftPower[i]);
                rightPower[i] += update * (Spectrum.Power(right[i]) - rightPower[i]);
                cross[i] += update * (left[i] * Complex.Conjugate(right[i]) - cross[i]);
                double coherence = Spectrum.Power(cross[i]) / Math.Max(1, leftPower[i] * rightPower[i]);
                double incoherence = 1 - SmoothStep((coherence - 0.15) / 0.55);
                double taper = 1 - SmoothStep((fft.Frequency(i) - 80) / 240);
                double target = 1 - 0.90 * strength * incoherence * taper;
                gain[i] += (target - gain[i]) * (target < gain[i] ? attack : release);

                // Link gains, not signal paths: never add the opposite mic into either output.
                left[i] *= gain[i];
                right[i] *= gain[i];
                if (i > 0)
                {
                    left[fft.Size - i] *= gain[i];
                    right[fft.Size - i] *= gain[i];
                }
            }
        }
    }

    private static short RoundPcm(double value) => (short)Math.Clamp(Math.Round(value), short.MinValue, short.MaxValue);

    private static double SmoothStep(double value)
    {
        value = Math.Clamp(value, 0, 1);
        return value * value * (3 - 2 * value);
    }
}
