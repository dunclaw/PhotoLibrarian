// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using PhotoLibrarian.Core.Services;

const int Rate = 48_000;
const int Frame = Rate / 50;
const int Lead = Rate * 3 / 4;

switch (args)
{
    case ["filter", var input, var output]:
        Filter(input, output);
        return 0;
    case ["mix", var speech, var noise, var mix, var clean, var snr]
        when double.TryParse(snr, CultureInfo.InvariantCulture, out double db) && double.IsFinite(db):
        Mix(speech, noise, mix, clean, db);
        return 0;
    case ["score", var source, var rendered]:
        Score(source, rendered, null);
        return 0;
    case ["score", var source, var rendered, var reference]:
        Score(source, rendered, reference);
        return 0;
    case ["words", var expected, var actual]:
        WordErrors(expected, actual);
        return 0;
    default:
        Console.Error.WriteLine("Expected filter <in> <out>, mix <speech> <noise> <mix> <stem> <SNR in dB>, " +
            "score <in> <out> [stem], or words <expected text> <ASR text file>.");
        return 2;
}

static void Filter(string input, string output)
{
    using var source = File.OpenRead(input);
    using var destination = File.Create(output);
    int[] packetSizes = [960, 1024, 1536];
    long readFrames = 0, writtenFrames = 0;
    var filter = new VideoAudioCleanup(Rate, 1, reduceWind: false, enhanceSpeech: true);
    foreach (var packet in filter.Process(ReadPackets(), CancellationToken.None))
    {
        int frames = packet.Data.Length / sizeof(short);
        if (packet.Timestamp != Ticks(writtenFrames) || packet.Duration != Ticks(frames))
            throw new InvalidDataException("The speech filter changed the PCM timeline.");
        destination.Write(packet.Data);
        writtenFrames += frames;
    }

    if (destination.Length != source.Length)
        throw new InvalidDataException("The speech filter changed the PCM sample count.");

    IEnumerable<DecodedSample> ReadPackets()
    {
        for (int p = 0; source.Position < source.Length; p = (p + 1) % packetSizes.Length)
        {
            long bytes = Math.Min(packetSizes[p] * sizeof(short), source.Length - source.Position);
            if (bytes % sizeof(short) != 0)
                throw new InvalidDataException("The input ends with a partial PCM sample.");
            var data = new byte[bytes];
            source.ReadExactly(data);
            int frames = data.Length / sizeof(short);
            yield return new DecodedSample(data, Ticks(readFrames), Ticks(frames));
            readFrames += frames;
        }
    }
}

static long Ticks(long frames) => (long)Math.Round(frames * (double)TimeSpan.TicksPerSecond / Rate);

static short[] ReadPcm(string path)
{
    byte[] bytes = File.ReadAllBytes(path);
    if (bytes.Length % sizeof(short) != 0)
        throw new InvalidDataException($"Partial PCM sample: {path}");
    return MemoryMarshal.Cast<byte, short>(bytes.AsSpan()).ToArray();
}

static void WritePcm(string path, short[] samples)
{
    using var stream = File.Create(path);
    stream.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
}

static void Mix(string speechPath, string noisePath, string mixPath, string stemPath, double snr)
{
    var speech = ReadPcm(speechPath);
    var stem = new short[speech.Length + 2 * Lead];
    speech.CopyTo(stem, Lead);
    var noise = ReadPcm(noisePath);
    if (noise.Length < stem.Length)
        throw new InvalidDataException($"Noise excerpt is shorter than the padded speech: {noisePath}");

    double speechEnergy = 0, noiseEnergy = 0;
    foreach (int start in ActiveWindows(stem))
    {
        int count = Math.Min(Frame, stem.Length - start);
        speechEnergy += Energy(stem.AsSpan(start, count));
        noiseEnergy += Energy(noise.AsSpan(start, count));
    }
    if (speechEnergy == 0 || noiseEnergy == 0)
        throw new InvalidDataException("The requested mixture has a silent speech or noise stem.");

    double noiseGain = Math.Sqrt(speechEnergy / noiseEnergy) * Math.Pow(10, -snr / 20);
    double peak = 0;
    for (int i = 0; i < stem.Length; i++)
        peak = Math.Max(peak, Math.Abs((int)stem[i]) + noiseGain * Math.Abs((int)noise[i]));
    double headroom = Math.Min(1, 25_000 / peak);
    var mix = new short[stem.Length];
    for (int i = 0; i < stem.Length; i++)
    {
        mix[i] = (short)Math.Round((stem[i] + noiseGain * noise[i]) * headroom);
        stem[i] = (short)Math.Round(stem[i] * headroom);
    }
    WritePcm(mixPath, mix);
    WritePcm(stemPath, stem);
}

static IEnumerable<int> ActiveWindows(short[] samples)
{
    double max = 0;
    for (int start = 0; start < samples.Length; start += Frame)
        max = Math.Max(max, Energy(samples.AsSpan(start, Math.Min(Frame, samples.Length - start))));
    for (int start = 0; start < samples.Length; start += Frame)
        if (Energy(samples.AsSpan(start, Math.Min(Frame, samples.Length - start))) > max * 0.000316227766)
            yield return start;
}

static double Energy(ReadOnlySpan<short> samples)
{
    double energy = 0;
    foreach (short value in samples)
        energy += (double)value * value;
    return energy;
}

static void Score(string sourcePath, string outputPath, string? referencePath)
{
    var source = ReadPcm(sourcePath);
    var output = ReadPcm(outputPath);
    if (source.Length == 0 || output.Length != source.Length)
        throw new InvalidDataException($"Expected {source.Length} samples, got {output.Length}: {outputPath}");
    double? siSdr = null, projectedGain = null, tailGain = null;
    int? lag = null;
    if (referencePath is not null)
    {
        var reference = referencePath == sourcePath ? source : ReadPcm(referencePath);
        if (reference.Length != source.Length)
            throw new InvalidDataException("The clean reference does not match the input sample count.");
        double sumRef = 0, sumOut = 0, sumDot = 0, meanRef = 0, meanOut = 0;
        int activeSamples = 0;
        foreach (int start in ActiveWindows(reference))
        {
            int count = Math.Min(Frame, reference.Length - start);
            activeSamples += count;
            for (int i = start; i < start + count; i++)
            {
                sumRef += (double)reference[i] * reference[i];
                sumOut += (double)output[i] * output[i];
                sumDot += (double)reference[i] * output[i];
                meanRef += reference[i];
                meanOut += output[i];
            }
        }
        if (activeSamples != 0 && sumRef != 0)
        {
            projectedGain = Level(Math.Pow(sumDot / sumRef, 2));
            sumRef -= meanRef * meanRef / activeSamples;
            sumOut -= meanOut * meanOut / activeSamples;
            sumDot -= meanRef * meanOut / activeSamples;
            double projection = sumRef > 0 ? sumDot * sumDot / sumRef : 0;
            if (projection > 0 && sumOut > projection)
                siSdr = Level(projection / (sumOut - projection));
            lag = FindLag(reference, output);
        }
        if (referencePath != sourcePath && source.Length >= Lead &&
            Energy(reference.AsSpan(^Lead)) == 0)
            tailGain = Level(Energy(output.AsSpan(^Lead)) / Energy(source.AsSpan(^Lead)));
    }
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        Samples = source.Length,
        SiSdrDb = siSdr,
        ProjectedGainDb = projectedGain,
        LagSamples = lag,
        TailGainDb = tailGain,
        InputRmsDbfs = Level(Energy(source) / (source.Length * 32768d * 32768d)),
        OutputRmsDbfs = Level(Energy(output) / (output.Length * 32768d * 32768d)),
        ClippedSamples = output.Count(sample => sample is short.MinValue or short.MaxValue)
    }));
}

static int FindLag(short[] reference, short[] output)
{
    const int Radius = 2_400;
    double best = double.NegativeInfinity;
    int lag = 0;
    for (int offset = -Radius; offset <= Radius; offset += 8)
        Check(offset);
    int coarse = lag;
    for (int offset = coarse - 7; offset <= coarse + 7; offset++)
        if (Math.Abs(offset) <= Radius)
            Check(offset);
    return lag;

    void Check(int offset)
    {
        double dot = 0, energy = 0;
        for (int i = Radius; i < reference.Length - Radius; i += 29)
        {
            dot += reference[i] * (double)output[i + offset];
            energy += output[i + offset] * (double)output[i + offset];
        }
        if (energy > 0 && dot / Math.Sqrt(energy) > best)
        {
            best = dot / Math.Sqrt(energy);
            lag = offset;
        }
    }
}

static double? Level(double power) => power > 0 && double.IsFinite(power) ? 10 * Math.Log10(power) : null;

static void WordErrors(string expected, string actualPath)
{
    string[] reference = Tokens(expected);
    string[] recognized = Tokens(File.ReadAllText(actualPath));
    var costs = Enumerable.Range(0, recognized.Length + 1).ToArray();
    for (int i = 0; i < reference.Length; i++)
    {
        int diagonal = costs[0]++;
        for (int j = 0; j < recognized.Length; j++)
        {
            int next = Math.Min(diagonal + (reference[i] == recognized[j] ? 0 : 1),
                1 + Math.Min(costs[j], costs[j + 1]));
            diagonal = costs[j + 1];
            costs[j + 1] = next;
        }
    }
    Console.WriteLine(JsonSerializer.Serialize(new { Errors = costs[^1], Words = reference.Length }));

    static string[] Tokens(string text)
    {
        string normalized = Regex.Replace(text.ToLowerInvariant().Replace('\u2019', '\''), @"\bmr\.", "mister");
        return Regex.Matches(normalized, "[a-z0-9]+(?:'[a-z]+)?").Select(match => match.Value).ToArray();
    }
}
