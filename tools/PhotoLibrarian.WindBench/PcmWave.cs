// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Runtime.InteropServices;

namespace PhotoLibrarian.WindBench;

internal sealed record PcmWave(int Rate, int Channels, short[] Samples)
{
    public int Frames => Samples.Length / Channels;

    public static PcmWave? Read(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 12 || reader.ReadUInt32() != 0x46464952) // RIFF
            return null;
        long end = 8L + reader.ReadUInt32();
        if (end > stream.Length || reader.ReadUInt32() != 0x45564157) // WAVE
            return null;

        int channels = 0, rate = 0, dataSize = 0;
        long dataStart = 0;
        while (stream.Position + 8 <= end)
        {
            uint id = reader.ReadUInt32();
            uint size = reader.ReadUInt32();
            long next = stream.Position + size + (size & 1);
            if (next > end)
                return null;
            if (id == 0x20746d66 && size >= 16) // fmt
            {
                if (reader.ReadUInt16() != 1) // Standard PCM, implicit mono or left/right stereo order.
                    return null;
                channels = reader.ReadUInt16();
                rate = reader.ReadInt32();
                _ = reader.ReadUInt32();
                if (reader.ReadUInt16() != channels * sizeof(short) || reader.ReadUInt16() != 16)
                    return null;
            }
            if (id == 0x61746164 && size <= int.MaxValue) // data
            {
                dataStart = stream.Position;
                dataSize = (int)size;
            }
            stream.Position = next;
        }
        if (channels is not (1 or 2) || rate is < 8000 or > 192000 ||
            dataSize == 0 || dataSize % (channels * sizeof(short)) != 0)
            return null;

        var samples = new short[dataSize / sizeof(short)];
        stream.Position = dataStart;
        stream.ReadExactly(MemoryMarshal.AsBytes(samples.AsSpan()));
        return new(rate, channels, samples);
    }

    public void Write(string path)
    {
        using var stream = new FileStream(path, FileMode.CreateNew);
        using var writer = new BinaryWriter(stream);
        uint bytes = (uint)Samples.Length * sizeof(short);
        writer.Write("RIFF"u8);
        writer.Write(36 + bytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16u);
        writer.Write((ushort)1);
        writer.Write((ushort)Channels);
        writer.Write(Rate);
        writer.Write(Rate * Channels * sizeof(short));
        writer.Write((ushort)(Channels * sizeof(short)));
        writer.Write((ushort)16);
        writer.Write("data"u8);
        writer.Write(bytes);
        writer.Write(MemoryMarshal.AsBytes(Samples.AsSpan()));
    }
}
