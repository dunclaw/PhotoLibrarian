// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Numerics;
using System.Runtime.InteropServices;

namespace PhotoLibrarian.Core.Services;

/// <summary>Mixes trimmed source PCM onto the soundtrack's continuous, unscaled PCM clock.</summary>
internal sealed class VideoSoundtrackMixer : IDisposable
{
    private const int PhaseCount = 64;
    private readonly IEnumerator<DecodedSample> _original;
    private readonly CancellationToken _token;
    private readonly uint _sourceRate;
    private readonly int _sourceChannels;
    private readonly int _musicChannels;
    private readonly int _outputChannels;
    private readonly double _sourceStep;
    private readonly double _originalGain;
    private readonly Stereo[] _downmix;
    private readonly double[][] _filter;
    private readonly Stereo[] _history;
    private DecodedSample? _packet;
    private long _packetStart;
    private long _packetEnd;
    private bool _sourceEnded;
    private long _outputFrame;
    private long _nextSourceFrame;

    public VideoSoundtrackMixer(IEnumerable<DecodedSample> original, uint sourceRate, uint sourceChannels,
        uint sourceChannelMask, int speedPercent, uint musicRate, uint musicChannels, uint outputChannels,
        int originalPercent, CancellationToken token)
    {
        if (sourceRate == 0 || sourceChannels == 0)
            throw new InvalidDataException("Windows did not provide the original audio format.");
        _sourceRate = sourceRate;
        _sourceChannels = checked((int)sourceChannels);
        _musicChannels = checked((int)musicChannels);
        _outputChannels = checked((int)outputChannels);
        _sourceStep = sourceRate * (speedPercent / 100d) / musicRate;
        _originalGain = originalPercent / 100d;
        _downmix = _sourceChannels > 2 ? StereoWeights(_sourceChannels, sourceChannelMask) : [];
        _filter = _sourceStep == 1 ? [] : CreateFilter(_sourceStep);
        _history = _filter.Length == 0 ? [] : new Stereo[_filter[0].Length];
        _token = token;
        _original = original.GetEnumerator();
    }

    public DecodedSample Mix(DecodedSample music)
    {
        var input = MemoryMarshal.Cast<byte, short>(music.Data.AsSpan());
        int frames = input.Length / _musicChannels;
        byte[] data = _musicChannels == _outputChannels ? music.Data : new byte[frames * _outputChannels * sizeof(short)];
        var output = MemoryMarshal.Cast<byte, short>(data.AsSpan());
        for (int frame = 0; frame < frames; frame++, _outputFrame++)
        {
            if ((frame & 255) == 0) _token.ThrowIfCancellationRequested();
            Stereo original = _filter.Length == 0 ? ReadOriginalFrame(_outputFrame) : ResampleOriginal();
            int offset = frame * _musicChannels;
            short left = input[offset];
            short right = input[offset + _musicChannels - 1];
            if (_outputChannels == 1)
                output[frame] = Blend(left, (original.Left + original.Right) * 0.5);
            else
            {
                output[frame * 2] = Blend(left, original.Left);
                output[frame * 2 + 1] = Blend(right, original.Right);
            }
        }
        return music with { Data = data };
    }

    private short Blend(short music, double original)
    {
        // A resampling filter can overshoot. Clamp that operand before summing gains that total one.
        double source = Math.Clamp(original, short.MinValue, short.MaxValue);
        return (short)Math.Round(music + (source - music) * _originalGain);
    }

    private Stereo ResampleOriginal()
    {
        double position = _outputFrame * _sourceStep;
        long center = (long)position;
        var weights = _filter[(int)((position - center) * PhaseCount)];
        long last = center + weights.Length / 2;
        long first = last - weights.Length + 1;
        while (_nextSourceFrame <= last)
        {
            _history[_nextSourceFrame % _history.Length] = ReadOriginalFrame(_nextSourceFrame);
            _nextSourceFrame++;
        }

        double left = 0, right = 0;
        for (int tap = 0; tap < weights.Length; tap++)
        {
            long frame = first + tap;
            if (frame < 0) continue;
            var sample = _history[frame % _history.Length];
            left += sample.Left * weights[tap];
            right += sample.Right * weights[tap];
        }
        return new Stereo(left, right);
    }

    private Stereo ReadOriginalFrame(long frame)
    {
        while (!_sourceEnded && (_packet is null || frame >= _packetEnd))
        {
            _token.ThrowIfCancellationRequested();
            if (!_original.MoveNext())
            {
                _sourceEnded = true;
                _packet = null;
                break;
            }
            var packet = _original.Current;
            int frameBytes = checked(_sourceChannels * sizeof(short));
            if (packet.Data.Length % frameBytes != 0)
                throw new InvalidDataException("Windows returned a partial original audio frame.");
            if (packet.Data.Length == 0) continue;
            long start = (long)Math.Round(packet.Timestamp * (_sourceRate / (double)TimeSpan.TicksPerSecond));
            // Avoid an inserted or repeated frame due to rounding adjacent timestamps.
            if (_packet is not null && Math.Abs(start - _packetEnd) <= 1)
                start = _packetEnd;
            _packetStart = start;
            _packetEnd = start + packet.Data.Length / frameBytes;
            _packet = packet;
        }
        if (_packet is not { } current || frame < _packetStart) return default;

        var pcm = MemoryMarshal.Cast<byte, short>(current.Data.AsSpan());
        int offset = checked((int)(frame - _packetStart) * _sourceChannels);
        if (_sourceChannels <= 2)
            return new Stereo(pcm[offset], pcm[offset + _sourceChannels - 1]);
        double left = 0, right = 0;
        for (int channel = 0; channel < _sourceChannels; channel++)
        {
            short sample = pcm[offset + channel];
            left += sample * _downmix[channel].Left;
            right += sample * _downmix[channel].Right;
        }
        return new Stereo(left, right);
    }

    private static double[][] CreateFilter(double step)
    {
        // A windowed sinc suppresses aliasing when speed-up or a sample-rate change discards frames.
        double cutoff = Math.Min(1, 1 / step);
        int radius = checked((int)Math.Ceiling(12 / cutoff));
        var filter = new double[PhaseCount][];
        for (int phase = 0; phase < filter.Length; phase++)
        {
            var weights = new double[2 * radius];
            double sum = 0;
            for (int tap = 0; tap < weights.Length; tap++)
            {
                double offset = tap - radius + 1 - phase / (double)PhaseCount;
                double angle = Math.PI * offset * cutoff;
                double sinc = angle == 0 ? 1 : Math.Sin(angle) / angle;
                weights[tap] = sinc * (0.5 + 0.5 * Math.Cos(Math.PI * offset / radius));
                sum += weights[tap];
            }
            for (int tap = 0; tap < weights.Length; tap++)
                weights[tap] /= sum;
            filter[phase] = weights;
        }
        return filter;
    }

    private static Stereo[] StereoWeights(int channels, uint mask)
    {
        var weights = new Stereo[channels];
        if (BitOperations.PopCount(mask) != channels)
        {
            // With no reliable speaker positions, keep every channel in a neutral, centered fold-down.
            Array.Fill(weights, new Stereo(1d / channels, 1d / channels));
            return weights;
        }

        double left = 0, right = 0;
        for (int channel = 0; channel < channels; channel++)
        {
            // WAVEFORMATEXTENSIBLE orders channels by ascending speaker-mask bit.
            weights[channel] = BitOperations.TrailingZeroCount(mask) switch
            {
                0 => new Stereo(1, 0),            // Front left
                1 => new Stereo(0, 1),            // Front right
                3 => default,                     // LFE
                4 or 6 or 9 or 12 or 15 => new Stereo(0.707, 0),
                5 or 7 or 10 or 14 or 17 => new Stereo(0, 0.707),
                _ => new Stereo(0.707, 0.707)     // Center speakers
            };
            mask &= mask - 1;
            left += weights[channel].Left;
            right += weights[channel].Right;
        }
        double peak = Math.Max(1, Math.Max(left, right));
        for (int channel = 0; channel < channels; channel++)
            weights[channel] = new Stereo(weights[channel].Left / peak, weights[channel].Right / peak);
        return weights;
    }

    public void Dispose() => _original.Dispose();

    private readonly record struct Stereo(double Left, double Right);
}
