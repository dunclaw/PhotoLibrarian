// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Runtime.InteropServices.WindowsRuntime;
using PhotoLibrarian.Core.Services;
using Windows.Media.SpeechSynthesis;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class VideoAudioCleanupTests(ITestOutputHelper output)
{
    private const int Rate = 48_000;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(VoiceGender.Male, "wind")]
    [InlineData(VoiceGender.Female, "wind")]
    [InlineData(VoiceGender.Male, "fan")]
    [InlineData(VoiceGender.Female, "fan")]
    [InlineData(VoiceGender.Male, "road and hum")]
    [InlineData(VoiceGender.Female, "road and hum")]
    public async Task CleanupImprovesNoisySpeech(VoiceGender gender, string background)
    {
        short[] clean = await SynthesizeSpeechAsync(gender);
        bool wind = background == "wind";
        short[] noisy = MixNoise(clean, background, gender == VoiceGender.Male ? 313 : 331);
        short[] restored = Filter(noisy, 1, wind, !wind);
        double improvement = ErrorRatioDb(clean, restored, speechOnly: true) -
            ErrorRatioDb(clean, noisy, speechOnly: true);
        double speechLevel = ProjectedLevelDb(clean, restored);
        // The final half second has only the generated background, after the tracker has warmed up.
        int tail = Rate / 2;
        double tailAttenuation = Decibels(Energy(restored.AsSpan(^tail..)) / Energy(noisy.AsSpan(^tail..)));
        output.WriteLine($"{background}: active-speech SNR +{improvement:F2} dB, " +
            $"speech projection {speechLevel:F2} dB, background-only tail {tailAttenuation:F2} dB");
        Assert.True(improvement >= (wind ? 5 : 2), $"{background} SNR improvement: {improvement:F2} dB");
        Assert.InRange(speechLevel, -1.5, 0.75);
        Assert.True(tailAttenuation <= -2, $"{background} tail attenuation: {tailAttenuation:F2} dB");
        Assert.DoesNotContain(restored, sample => sample is short.MinValue or short.MaxValue);
    }

    [Theory]
    [InlineData(VoiceGender.Male)]
    [InlineData(VoiceGender.Female)]
    public async Task CleanupDoesNotMateriallyChangeCleanSpeech(VoiceGender gender)
    {
        short[] clean = await SynthesizeSpeechAsync(gender);
        foreach (var (wind, speech) in new[] { (true, false), (false, true), (true, true) })
        {
            short[] restored = Filter(clean, 1, wind, speech);
            double fidelity = ErrorRatioDb(clean, restored);
            output.WriteLine($"Clean (wind {wind}, speech {speech}): reference/error {fidelity:F2} dB");
            Assert.True(fidelity >= 24, $"Clean speech fidelity: {fidelity:F2} dB");
            Assert.InRange(ProjectedLevelDb(clean, restored), -0.5, 0.1);
        }
    }

    [Fact]
    public void PacketBoundariesDoNotAffectSamplesOrMixChannels()
    {
        short[] left = MixNoise(new short[Rate + 703], "wind");
        var stereo = new short[left.Length * 2];
        for (int i = 0; i < left.Length; i++)
            stereo[2 * i] = left[i];

        short[] contiguous = Filter(stereo, 2, wind: true, speech: true, [left.Length]);
        short[] fragmented = Filter(stereo, 2, wind: true, speech: true);
        short[] mono = Filter(left, 1, wind: true, speech: true);
        Assert.Equal(contiguous, fragmented);
        for (int i = 0; i < mono.Length; i++)
        {
            Assert.Equal(mono[i], fragmented[2 * i]);
            Assert.Equal(0, fragmented[2 * i + 1]);
        }
    }

    [Fact]
    public void TimestampGapFlushesOldAudioAndStartsWithFreshState()
    {
        short[] before = MixNoise(new short[Rate + 666], "wind");
        short[] after = MixNoise(new short[517], "wind");
        var packets = new[] { Packet(before, 0, 1), Packet(after, TimeSpan.FromSeconds(2).Ticks, 1) };
        var result = new VideoAudioCleanup(Rate, 1, true, true).Process(packets, Token).ToArray();
        Assert.Equal(packets, result);
        Assert.Equal(Filter(before, 1, true, true), ReadSamples(result[0]));
        Assert.Equal(Filter(after, 1, true, true), ReadSamples(result[1]));
    }

    [Fact]
    public void CancellationStopsBufferedAudioInsteadOfEmittingIt()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        short[] samples = MixNoise(new short[4096], "wind");
        using var result = new VideoAudioCleanup(Rate, 1, true, true)
            .Process([Packet(samples.AsSpan(0, 1024), 0, 1),
                Packet(samples.AsSpan(1024, 3072), AtFrame(1024), 1)], cancel.Token).GetEnumerator();
        Assert.True(result.MoveNext());
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => result.MoveNext());
    }

    private async Task<short[]> SynthesizeSpeechAsync(VoiceGender gender)
    {
        using var synthesizer = new SpeechSynthesizer();
        var voice = SpeechSynthesizer.AllVoices.FirstOrDefault(candidate =>
            candidate.Gender == gender && candidate.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase));
        if (voice is not null) synthesizer.Voice = voice;
        output.WriteLine($"Local speech fixture: {synthesizer.Voice.DisplayName}");
        string text = gender == VoiceGender.Male
            ? "Pack the blue compass and check the map. The trail bends past the creek. Watch for loose stones."
            : "Six bright swallows flew above the garden. We stopped to listen, then walked toward the station.";
        using var wav = await synthesizer.SynthesizeTextToStreamAsync(text).AsTask(Token);
        using var reader = new BinaryReader(wav.AsStreamForRead());
        Assert.Equal("RIFF", new string(reader.ReadChars(4)));
        reader.ReadUInt32();
        Assert.Equal("WAVE", new string(reader.ReadChars(4)));
        int sourceRate = 0;
        short[]? samples = null;
        while (reader.BaseStream.Position + 8 <= reader.BaseStream.Length)
        {
            string chunk = new(reader.ReadChars(4));
            int size = reader.ReadInt32();
            long end = reader.BaseStream.Position + size + (size & 1);
            if (chunk == "fmt ")
            {
                Assert.Equal(1, reader.ReadUInt16()); // PCM, mono, signed 16-bit
                Assert.Equal(1, reader.ReadUInt16());
                sourceRate = reader.ReadInt32();
                reader.ReadUInt32();
                reader.ReadUInt16();
                Assert.Equal(16, reader.ReadUInt16());
            }
            if (chunk == "data")
            {
                samples = new short[size / sizeof(short)];
                for (int i = 0; i < samples.Length; i++) samples[i] = reader.ReadInt16();
                break;
            }
            reader.BaseStream.Position = end;
        }
        Assert.NotNull(samples);
        Assert.True(sourceRate > 0);
        double scale = 15_000d / samples.Max(value => Math.Abs((int)value));
        int length = (int)Math.Floor((samples.Length - 1) * (double)Rate / sourceRate);
        int lead = Rate * 3 / 4;
        var clean = new short[lead + length + Rate * 3 / 4];
        for (int i = 0; i < length; i++)
        {
            double index = i * (double)sourceRate / Rate;
            int first = (int)index;
            clean[lead + i] = (short)Math.Round(scale *
                (samples[first] + (samples[first + 1] - samples[first]) * (index - first)));
        }
        return clean;
    }

    private static short[] MixNoise(short[] clean, string background, int seed = 313)
    {
        var random = new Random(seed);
        var noisy = new short[clean.Length];
        double low = 0, slow = 0, bed = 0, deep = 0;
        for (int i = 0; i < clean.Length; i++)
        {
            double white = random.NextDouble() * 2 - 1;
            double t = i / (double)Rate;
            low += (white - low) * 0.0065;
            slow += (low - slow) * 0.0040;
            bed += (white - bed) * 0.18;
            deep += (bed - deep) * 0.022;
            double phase = t * 2 * Math.PI;
            double noise = background switch
            {
                "wind" => (150_000 * slow + 23_000 * low) *
                    (0.25 + 0.75 * Math.Pow(Math.Sin(phase * 0.73), 4)),
                "fan" => 5_000 * (bed - deep) + 770 * Math.Sin(phase * 231) + 435 * Math.Sin(phase * 462),
                _ => 18_000 * deep + 2_500 * bed + 720 * Math.Sin(phase * 60) + 385 * Math.Sin(phase * 120)
            };
            noisy[i] = checked((short)Math.Round(clean[i] + noise));
        }
        return noisy;
    }

    private static short[] Filter(short[] pcm, int channels, bool wind, bool speech, int[]? packetSizes = null)
    {
        packetSizes ??= [127, 33, 2047, 1, 1500, 384];
        var input = new List<DecodedSample>();
        for (int frame = 0, p = 0; frame < pcm.Length / channels; p++)
        {
            int count = Math.Min(packetSizes[p % packetSizes.Length], pcm.Length / channels - frame);
            input.Add(Packet(pcm.AsSpan(frame * channels, count * channels), AtFrame(frame), channels));
            frame += count;
        }
        var processed = new VideoAudioCleanup(Rate, channels, wind, speech).Process(input, Token).ToArray();
        Assert.Equal(input.Select(packet => (packet.Timestamp, packet.Duration, packet.Data.Length)),
            processed.Select(packet => (packet.Timestamp, packet.Duration, packet.Data.Length)));
        return processed.SelectMany(ReadSamples).ToArray();
    }

    private static long AtFrame(int frame) => (long)Math.Round(frame * (double)TimeSpan.TicksPerSecond / Rate);

    private static DecodedSample Packet(ReadOnlySpan<short> pcm, long timestamp, int channels) =>
        new(System.Runtime.InteropServices.MemoryMarshal.AsBytes(pcm).ToArray(), timestamp, AtFrame(pcm.Length / channels));

    private static short[] ReadSamples(DecodedSample packet) =>
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(packet.Data).ToArray();

    private static double Energy(ReadOnlySpan<short> signal)
    {
        double sum = 0;
        foreach (short sample in signal) sum += (double)sample * sample;
        return sum;
    }

    private static double ErrorRatioDb(short[] reference, short[] signal, bool speechOnly = false)
    {
        const int frame = Rate / 50;
        double energy = 0, error = 0;
        for (int start = 0; start < reference.Length; start += frame)
        {
            int count = Math.Min(frame, reference.Length - start);
            double frameEnergy = Energy(reference.AsSpan(start, count));
            if (speechOnly && frameEnergy < count * 100d * 100) continue;
            energy += frameEnergy;
            for (int i = start; i < start + count; i++)
                error += Math.Pow(reference[i] - signal[i], 2);
        }
        return Decibels(energy / error);
    }

    private static double ProjectedLevelDb(short[] reference, short[] signal)
    {
        double dot = 0;
        for (int i = 0; i < reference.Length; i++) dot += (double)reference[i] * signal[i];
        return 2 * Decibels(dot / Energy(reference));
    }

    private static double Decibels(double powerRatio) => 10 * Math.Log10(powerRatio);
}
