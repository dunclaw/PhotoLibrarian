// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.WindBench;

return Run(args);

static int Run(string[] args)
{
    if (args is ["--self-test"])
        return SelfTest();
    if (args.Length < 3 || args[2] is not ("unprocessed" or "current" or "coherence"))
        return Fail("Usage: WindBench input.wav output.wav unprocessed|current|coherence " +
            "[--independent-stereo] [--reference clean.wav]");

    bool independent = false;
    string? referencePath = null;
    for (int i = 3; i < args.Length; i++)
    {
        if (args[i] == "--independent-stereo" && !independent && args[2] == "coherence")
            independent = true;
        else if (args[i] == "--reference" && referencePath is null && i + 1 < args.Length)
            referencePath = args[++i];
        else
            return Fail($"Invalid option: {args[i]}");
    }
    if (!File.Exists(args[0]) || (referencePath is not null && !File.Exists(referencePath)))
        return Fail("The input or reference WAV file does not exist.");
    if (File.Exists(args[1]))
        return Fail("The output already exists; choose a new file.");

    try
    {
        var wave = PcmWave.Read(args[0]);
        if (wave is null)
            return Fail("Expected a PCM16 RIFF WAV at 8-192 kHz with conventional mono or stereo channel order.");
        var warmup = wave with { Samples = wave.Samples.AsSpan(0, Math.Min(wave.Samples.Length,
            wave.Rate * wave.Channels)).ToArray() };
        _ = Apply(warmup, args[2], independent, out _);
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        long beforePeak = process.PeakWorkingSet64;
        var elapsed = new double[5];
        var allocated = new long[elapsed.Length];
        string applied = "";
        var output = wave;
        for (int i = 0; i < elapsed.Length; i++)
        {
            GC.Collect();
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            output = Apply(wave, args[2], independent, out applied);
            elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocated[i] = GC.GetAllocatedBytesForCurrentThread() - bytes;
        }
        process.Refresh();
        long afterPeak = process.PeakWorkingSet64;

        var reference = referencePath is null ? null : PcmWave.Read(referencePath);
        if (referencePath is not null && (reference is null || reference.Rate != output.Rate ||
            reference.Channels != output.Channels || reference.Frames != output.Frames))
            return Fail("The reference must be an aligned PCM16 WAV with the same rate, channels and frame count.");
        output.Write(args[1]);
        var reread = PcmWave.Read(args[1]);
        if (reread is null || wave.Rate != reread.Rate || wave.Channels != reread.Channels ||
            wave.Frames != reread.Frames || !reread.Samples.AsSpan().SequenceEqual(output.Samples))
            return Fail("Output WAV did not preserve the expected PCM layout, frame count or samples.");

        var windows = new List<AudioMetrics>();
        int step = wave.Rate * 2;
        for (int start = 0; start < wave.Frames; start += step)
            windows.Add(AudioMetrics.Measure(output, reference, start, Math.Min(step, wave.Frames - start)));
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Requested = args[2], Applied = applied, wave.Rate, wave.Channels, wave.Frames,
            MedianMs = elapsed.Order().ElementAt(elapsed.Length / 2),
            MinMs = elapsed.Min(), MaxMs = elapsed.Max(),
            MedianAllocatedBytes = allocated.Order().ElementAt(allocated.Length / 2),
            PeakWorkingSetBeforeBytes = beforePeak, PeakWorkingSetAfterBytes = afterPeak,
            Whole = AudioMetrics.Measure(output, reference, 0, wave.Frames), Windows = windows
        }));
        return 0;
    }
    catch (IOException error)
    {
        return Fail(error.Message);
    }
    catch (UnauthorizedAccessException error)
    {
        return Fail(error.Message);
    }
}

static PcmWave Apply(PcmWave wave, string method, bool independent, out string applied)
{
    applied = method;
    if (method == "unprocessed")
        return wave;
    if (method == "coherence")
    {
        if (independent && wave.Channels == 2 && CoherenceProbe.IsUsable(wave.Samples))
            return wave with { Samples = CoherenceProbe.Filter(wave.Samples, wave.Rate) };
        applied = "current (fallback)";
    }

    var cleanup = new VideoAudioCleanup((uint)wave.Rate, wave.Channels, reduceWind: true, enhanceSpeech: false);
    var output = new short[wave.Samples.Length];
    int next = 0;
    foreach (var packet in cleanup.Process(Packets(), CancellationToken.None))
    {
        var samples = MemoryMarshal.Cast<byte, short>(packet.Data);
        int end = next + samples.Length / wave.Channels;
        if (packet.Timestamp != Ticks(next) || packet.Duration != Ticks(end) - Ticks(next) ||
            samples.Length != PacketFrames(next) * wave.Channels)
            throw new InvalidDataException("Current filter did not preserve PCM packet layout and timeline.");
        samples.CopyTo(output.AsSpan(next * wave.Channels));
        next = end;
    }
    if (next != wave.Frames)
        throw new InvalidDataException("Current filter did not preserve the PCM frame count.");
    return wave with { Samples = output };

    int PacketFrames(int frame) => Math.Min(997, wave.Frames - frame);
    long Ticks(int frame) => (long)Math.Round(frame * (double)TimeSpan.TicksPerSecond / wave.Rate);

    IEnumerable<DecodedSample> Packets()
    {
        for (int start = 0; start < wave.Frames;)
        {
            int count = PacketFrames(start);
            byte[] data = MemoryMarshal.AsBytes(wave.Samples.AsSpan(start * wave.Channels,
                count * wave.Channels)).ToArray();
            yield return new(data, Ticks(start), Ticks(start + count) - Ticks(start));
            start += count;
        }
    }
}

static int SelfTest()
{
    var random = new Random(317);
    foreach (int rate in new[] { 16000, 44100, 48000 })
    {
        foreach (int frames in new[] { 1, 1003, 10467 })
        {
            var samples = new short[frames * 2];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = (short)random.Next(short.MinValue, short.MaxValue + 1);
            if (!samples.AsSpan().SequenceEqual(CoherenceProbe.Filter(samples, rate, identity: true)))
                return Fail($"Identity overlap/add changed samples at {rate} Hz, {frames} frames.");
        }
        int count = rate + 19;
        var leftOnly = new short[count * 2];
        leftOnly[0] = 22000;
        leftOnly[^2] = -13000;
        var filtered = CoherenceProbe.Filter(leftOnly, rate);
        if (!filtered.AsSpan().SequenceEqual(leftOnly))
            return Fail("The candidate shifted an edge impulse or introduced crossfeed.");

        var stereo = new short[count * 2];
        var mono = new short[count];
        var duplicate = new short[count * 2];
        var swapped = new short[stereo.Length];
        for (int i = 0; i < count; i++)
        {
            mono[i] = (short)(8000 * Math.Sin(2 * Math.PI * 53 * i / rate));
            stereo[2 * i] = swapped[2 * i + 1] = mono[i];
            stereo[2 * i + 1] = swapped[2 * i] = (short)(8500 * Math.Sin(2 * Math.PI * 34 * i / rate));
            duplicate[2 * i] = duplicate[2 * i + 1] = mono[i];
        }
        var first = Apply(new(rate, 2, stereo), "coherence", true, out string selected).Samples;
        var second = Apply(new(rate, 2, swapped), "coherence", true, out _).Samples;
        if (selected != "coherence" || stereo.AsSpan().SequenceEqual(first))
            return Fail("The independent-channel test fixture did not exercise the candidate mask.");
        for (int i = 0; i < count; i++)
        {
            if (first[2 * i] != second[2 * i + 1] || first[2 * i + 1] != second[2 * i])
                return Fail("The engaged candidate changed channel ordering or introduced an asymmetric gain.");
        }

        foreach (var (fixture, eligible) in new (PcmWave, bool)[]
        {
            (new(rate, 2, stereo), false), (new(rate, 1, mono), true),
            (new(rate, 2, duplicate), true), (new(rate, 2, leftOnly), true)
        })
        {
            var fallback = Apply(fixture, "coherence", eligible, out selected);
            if (selected != "current (fallback)" ||
                !fallback.Samples.AsSpan().SequenceEqual(Apply(fixture, "current", false, out _).Samples))
                return Fail("Candidate fallback was not sample-identical to current.");
        }
    }
    Console.WriteLine("Passed identity/partial hops, channel ordering/no crossfeed, engaged mask, fallback and packet timeline checks.");
    return 0;
}

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}
