// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Numerics;
using System.Runtime.InteropServices;

namespace PhotoLibrarian.Core.Services;

/// <summary>Attenuates wind rumble and/or steady noise in source PCM, without retiming it.</summary>
internal sealed class VideoAudioCleanup
{
    private const int NoiseBlocks = 5;
    private const int NoiseWarmupBlocks = 3;
    private readonly bool _reduceWind;
    private readonly bool _enhanceSpeech;
    private readonly Channel[] _channels;
    private readonly int _frameBytes;
    private readonly int _hop;
    private readonly double _ticksPerFrame;
    private readonly int _noiseBlockLength;
    private readonly int _comparisonBins;
    private readonly double[] _windDetection;
    private readonly double[] _windRejection;
    private readonly double[] _window;
    private readonly Complex[] _spectrum;
    private readonly Complex[] _roots;
    private readonly int[] _reversed;
    private readonly double _powerUpdate;
    private readonly double _gainAttack;
    private readonly double _gainRelease;
    private readonly double _windRelease;

    public VideoAudioCleanup(uint sampleRate, int channels, bool reduceWind, bool enhanceSpeech)
    {
        _reduceWind = reduceWind;
        _enhanceSpeech = enhanceSpeech;
        int size = (int)BitOperations.RoundUpToPowerOf2(Math.Max(2u, sampleRate / 32));
        _hop = size / 2;
        _frameBytes = checked(channels * sizeof(short));
        double hopSeconds = _hop / (double)sampleRate;
        _ticksPerFrame = (double)TimeSpan.TicksPerSecond / sampleRate;
        _noiseBlockLength = Math.Max(1, (int)Math.Round(0.18 / hopSeconds));
        _powerUpdate = 1 - Math.Exp(-hopSeconds / 0.035);
        _gainAttack = 1 - Math.Exp(-hopSeconds / 0.012);
        _gainRelease = 1 - Math.Exp(-hopSeconds / 0.075);
        _windRelease = 1 - Math.Exp(-hopSeconds / 0.140);

        _channels = new Channel[channels];
        for (int i = 0; i < channels; i++)
            _channels[i] = new Channel(_hop, enhanceSpeech);
        _spectrum = new Complex[size];
        _window = new double[size];
        _reversed = new int[size];
        _roots = new Complex[_hop];
        _windRejection = new double[_hop + 1];
        _windDetection = new double[Math.Min(_hop + 1, (int)(80d * size / sampleRate) + 1)];
        _comparisonBins = Math.Min(_hop + 1, (int)(3_500d * size / sampleRate) + 1);
        for (int i = 0; i < size; i++)
        {
            // The two overlapping squared windows sum to one (including the padded end hops).
            _window[i] = Math.Sin(Math.PI * i / size);
            _reversed[i] = (_reversed[i / 2] >> 1) | ((i & 1) * _hop);
            if (i < _hop)
                _roots[i] = Complex.FromPolarCoordinates(1, -2 * Math.PI * i / size);
            double frequency = i * (double)sampleRate / size;
            if (i < _windDetection.Length)
                _windDetection[i] = 1 - SmoothStep((frequency - 45) / 35);
            if (i <= _hop)
                _windRejection[i] = 0.94 * (1 - SmoothStep((frequency - 55) / 105));
        }
    }

    public IEnumerable<DecodedSample> Process(IEnumerable<DecodedSample> source, CancellationToken token)
    {
        var pending = new Queue<DecodedSample>();
        var input = new byte[checked(_hop * _frameBytes)];
        var output = new byte[input.Length];
        int filled = 0, previousLength = 0, written = 0;
        long? expectedTimestamp = null;
        foreach (var packet in source)
        {
            token.ThrowIfCancellationRequested();
            if (packet.Data.Length % _frameBytes != 0)
                throw new InvalidDataException("The audio decoder returned a partial PCM frame.");
            if (packet.Data.Length == 0) continue;

            // Do not blend PCM across a discontinuity. Tolerate timestamp rounding.
            if (expectedTimestamp is long expected &&
                Math.Abs(packet.Timestamp - (double)expected) > TimeSpan.TicksPerMillisecond * 2)
            {
                foreach (var ready in Flush()) yield return ready;
                foreach (var channel in _channels) channel.Reset();
            }
            expectedTimestamp = packet.Timestamp +
                (long)Math.Round((packet.Data.Length / _frameBytes) * _ticksPerFrame);
            pending.Enqueue(packet);
            for (int offset = 0; offset < packet.Data.Length;)
            {
                int count = Math.Min(input.Length - filled, packet.Data.Length - offset);
                Buffer.BlockCopy(packet.Data, offset, input, filled, count);
                filled += count;
                offset += count;
                if (filled != input.Length) continue;
                FilterHop(input, output, token);
                foreach (var ready in WriteReady(previousLength)) yield return ready;
                previousLength = filled;
                filled = 0;
            }
        }
        foreach (var ready in Flush()) yield return ready;

        IEnumerable<DecodedSample> Flush()
        {
            if (filled > 0)
            {
                Array.Clear(input, filled, input.Length - filled);
                FilterHop(input, output, token);
                foreach (var ready in WriteReady(previousLength)) yield return ready;
                previousLength = filled;
                filled = 0;
            }
            if (previousLength > 0)
            {
                Array.Clear(input);
                FilterHop(input, output, token);
                foreach (var ready in WriteReady(previousLength)) yield return ready;
                previousLength = 0;
            }
        }

        IEnumerable<DecodedSample> WriteReady(int length)
        {
            // The transform needs one hop of lookahead. Return the original packet boundaries
            // and timestamps; padding and latency are never passed to the encoder.
            for (int offset = 0; offset < length;)
            {
                token.ThrowIfCancellationRequested();
                var packet = pending.Peek();
                int count = Math.Min(length - offset, packet.Data.Length - written);
                Buffer.BlockCopy(output, offset, packet.Data, written, count);
                offset += count;
                written += count;
                if (written != packet.Data.Length) continue;
                written = 0;
                yield return pending.Dequeue();
            }
        }
    }

    private void FilterHop(byte[] input, byte[] output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pcm = MemoryMarshal.Cast<byte, short>(input.AsSpan());
        var filtered = MemoryMarshal.Cast<byte, short>(output.AsSpan());
        for (int c = 0; c < _channels.Length; c++)
        {
            var channel = _channels[c];
            for (int i = 0, offset = c; i < _hop; i++, offset += _channels.Length)
            {
                _spectrum[i] = channel.Previous[i] * _window[i];
                _spectrum[i + _hop] = pcm[offset] * _window[i + _hop];
                channel.Previous[i] = pcm[offset];
            }
            Transform(inverse: false);
            ApplyGains(channel);
            Transform(inverse: true);
            for (int i = 0, offset = c; i < _hop; i++, offset += _channels.Length)
            {
                double value = _spectrum[i].Real * _window[i] / _spectrum.Length + channel.Overlap[i];
                filtered[offset] = (short)Math.Clamp(Math.Round(value), short.MinValue, short.MaxValue);
                channel.Overlap[i] = _spectrum[i + _hop].Real * _window[i + _hop] / _spectrum.Length;
            }
        }
    }

    private void ApplyGains(Channel channel)
    {
        if (_reduceWind)
        {
            // Weight the sub-bass more than bins near the bottom of the vocal range.
            double rumble = 0, total = 0;
            for (int i = 0; i < _windDetection.Length; i++)
            {
                double power = Power(_spectrum[i]);
                rumble += power * _windDetection[i];
                total += power;
            }
            for (int i = _windDetection.Length; i < _comparisonBins; i++) total += Power(_spectrum[i]);
            double fraction = rumble / (total + 1);
            double rms = Math.Sqrt(rumble) * 2 / _spectrum.Length;
            double target = SmoothStep((fraction - 0.18) / 0.38) * SmoothStep((rms - 120) / 250);
            channel.Wind += (target - channel.Wind) * (target > channel.Wind ? _gainAttack : _windRelease);
        }
        for (int i = 0; i <= _hop; i++)
        {
            double gain = 1 - channel.Wind * _windRejection[i];
            if (_enhanceSpeech)
                gain = Math.Min(gain, SpeechGain(channel, i, Power(_spectrum[i])));
            _spectrum[i] *= gain;
            if (i > 0 && i < _hop)
                _spectrum[_spectrum.Length - i] *= gain;
        }
        if (_enhanceSpeech && ++channel.NoiseFrames == _noiseBlockLength)
        {
            channel.NoiseFrames = 0;
            channel.NoiseWrite = (channel.NoiseWrite + 1) % NoiseBlocks;
            Array.Fill(channel.NoiseMinima[channel.NoiseWrite], double.PositiveInfinity);
            channel.NoiseHistory = Math.Min(channel.NoiseHistory + 1, NoiseBlocks - 1);
        }
    }

    private double SpeechGain(Channel channel, int bin, double power)
    {
        double smoothed = channel.Power[bin] += (power - channel.Power[bin]) * _powerUpdate;
        var current = channel.NoiseMinima[channel.NoiseWrite];
        current[bin] = Math.Min(current[bin], smoothed);
        double target = 1;
        if (channel.NoiseHistory >= NoiseWarmupBlocks)
        {
            // A band must stay energized across recent minima to be treated as noise.
            // Open quickly for speech onsets; avoid a hard gate or a noise-only startup assumption.
            double floor = current[bin];
            for (int i = 0; i < NoiseBlocks; i++)
                floor = Math.Min(floor, channel.NoiseMinima[i][bin]);
            // Recent minima underestimate the average of a fluctuating noise band.
            double ratio = (0.65 * smoothed + 0.35 * power) / Math.Max(1, 1.35 * floor);
            target = 0.40 + 0.60 * SmoothStep((ratio - 1.7) / 6.3);
        }
        ref double gain = ref channel.Gain[bin];
        gain += (target - gain) * (target > gain ? _gainAttack : _gainRelease);
        return gain;
    }

    private void Transform(bool inverse)
    {
        for (int i = 1; i < _spectrum.Length; i++)
        {
            int j = _reversed[i];
            if (j > i) (_spectrum[i], _spectrum[j]) = (_spectrum[j], _spectrum[i]);
        }
        for (int half = 1; half < _spectrum.Length; half *= 2)
        {
            int width = half * 2;
            int stride = _spectrum.Length / width;
            for (int start = 0; start < _spectrum.Length; start += width)
            for (int i = 0; i < half; i++)
            {
                int even = start + i;
                int odd = even + half;
                var root = _roots[i * stride];
                var term = _spectrum[odd] * (inverse ? Complex.Conjugate(root) : root);
                _spectrum[odd] = _spectrum[even] - term;
                _spectrum[even] += term;
            }
        }
    }

    private static double Power(Complex sample) =>
        sample.Real * sample.Real + sample.Imaginary * sample.Imaginary;

    private static double SmoothStep(double value)
    {
        value = Math.Clamp(value, 0, 1);
        return value * value * (3 - 2 * value);
    }

    private sealed class Channel
    {
        public readonly short[] Previous;
        public readonly double[] Overlap;
        public readonly double[] Power;
        public readonly double[] Gain;
        public readonly double[][] NoiseMinima;
        public int NoiseFrames, NoiseWrite, NoiseHistory;
        public double Wind;

        public Channel(int hop, bool enhanceSpeech)
        {
            Previous = new short[hop];
            Overlap = new double[hop];
            Power = enhanceSpeech ? new double[hop + 1] : [];
            Gain = enhanceSpeech ? new double[hop + 1] : [];
            NoiseMinima = enhanceSpeech ? new double[NoiseBlocks][] : [];
            for (int i = 0; i < NoiseMinima.Length; i++)
                NoiseMinima[i] = new double[hop + 1];
            Reset();
        }

        public void Reset()
        {
            Array.Clear(Previous);
            Array.Clear(Overlap);
            Array.Clear(Power);
            Array.Fill(Gain, 1);
            foreach (var minimum in NoiseMinima) Array.Fill(minimum, double.PositiveInfinity);
            NoiseFrames = NoiseWrite = NoiseHistory = 0;
            Wind = 0;
        }
    }
}
