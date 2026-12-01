// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Numerics;

namespace PhotoLibrarian.WindBench;

internal sealed record AudioMetrics(int StartFrame, int Frames, double? LowDbfs, double? SpeechBandDbfs,
    double? LeftToRightDb, double? SideToMidDb, double? LowSideToMidDb, double? ChannelCorrelation,
    int RailSamples, double? SpeechBandReferenceSnrDb, double? SpeechBandReferenceProjectionDb)
{
    public static AudioMetrics Measure(PcmWave wave, PcmWave? reference, int start, int count)
    {
        int channels = wave.Channels;
        var pcm = wave.Samples.AsSpan(start * channels, count * channels);
        var clean = reference is null ? default : reference.Samples.AsSpan(start * channels, count * channels);
        var fft = new Spectrum(wave.Rate);
        var left = new Complex[fft.Size];
        var right = new Complex[fft.Size];
        var target = new Complex[fft.Size];
        double low = 0, speech = 0, lowMid = 0, lowSide = 0;
        double cleanSpeech = 0, error = 0, projection = 0;
        for (int p = -fft.Hop; p < count; p += fft.Hop)
        {
            fft.Read(left, pcm, channels, 0, p);
            if (channels == 2)
                fft.Read(right, pcm, channels, 1, p);
            for (int i = 0; i <= fft.Hop && fft.Frequency(i) < 3500; i++)
            {
                int weight = i == 0 || i == fft.Hop ? 1 : 2;
                double power = weight * (Spectrum.Power(left[i]) + Spectrum.Power(right[i]));
                if (fft.Frequency(i) < 160)
                {
                    low += power;
                    lowMid += weight * Spectrum.Power(left[i] + right[i]);
                    lowSide += weight * Spectrum.Power(left[i] - right[i]);
                }
                else
                    speech += power;
            }
            if (clean.IsEmpty)
                continue;
            double frameClean = 0, frameError = 0, frameProjection = 0;
            for (int channel = 0; channel < channels; channel++)
            {
                fft.Read(target, clean, channels, channel, p);
                var signal = channel == 0 ? left : right;
                for (int i = 1; i < fft.Hop && fft.Frequency(i) < 3500; i++)
                {
                    if (fft.Frequency(i) < 160)
                        continue;
                    frameClean += Spectrum.Power(target[i]);
                    frameError += Spectrum.Power(signal[i] - target[i]);
                    frameProjection += (signal[i] * Complex.Conjugate(target[i])).Real;
                }
            }
            // Reference-only gate: exclude leading/trailing silence, not difficult noisy speech.
            if (frameClean > 0.00001 * fft.Size * fft.Size * channels * 32768d * 32768 / 4)
            {
                cleanSpeech += frameClean;
                error += frameError;
                projection += frameProjection;
            }
        }
        double leftPower = 0, rightPower = 0, cross = 0;
        int rails = 0;
        for (int i = 0; i < pcm.Length; i += channels)
        {
            double l = pcm[i], r = channels == 2 ? pcm[i + 1] : 0;
            leftPower += l * l;
            rightPower += r * r;
            cross += l * r;
            if (pcm[i] is short.MinValue or short.MaxValue)
                rails++;
            if (channels == 2 && pcm[i + 1] is short.MinValue or short.MaxValue)
                rails++;
        }
        double scale = fft.Size * (double)pcm.Length * 32768 * 32768;
        bool stereo = channels == 2;
        return new(start, count, Db(low, scale), Db(speech, scale), Db(leftPower, rightPower),
            stereo ? Db(leftPower + rightPower - 2 * cross, leftPower + rightPower + 2 * cross) : null,
            stereo ? Db(lowSide, lowMid) : null, leftPower > 0 && rightPower > 0 ? cross / Math.Sqrt(leftPower * rightPower) : null,
            rails, Db(cleanSpeech, error), projection > 0 ? Db(projection * projection, cleanSpeech * cleanSpeech) : null);

        double? Db(double numerator, double denominator) =>
            numerator > 0 && denominator > 0 ? 10 * Math.Log10(numerator / denominator) : null;
    }
}
