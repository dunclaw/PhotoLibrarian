// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using PhotoLibrarian.Core.Services;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Vortice.MediaFoundation;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class VideoEditingTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"PhotoLibrarian-Edits-{Guid.NewGuid():N}");
    private string Source => Path.Combine(_directory, "source.mp4");
    private string Output => Path.Combine(_directory, "edited.mp4");
    private static readonly Guid RotationKey = new("C380465D-2271-428C-9B83-ECEA3B4A85C1");
    private static readonly Guid VideoNominalRangeKey = MediaTypeAttributeKeys.VideoNominalRange;
    private CancellationToken Token => TestContext.Current.CancellationToken;

    public VideoEditingTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, recursive: true);

    public static IEnumerable<object[]> RotationCases()
    {
        foreach (int orientation in new[] { 0, 90, 180, 270 })
        foreach (int turns in new[] { 0, 1, 2, 3 })
            yield return [orientation, turns, turns % 2 == 0];
    }

    [Theory]
    [MemberData(nameof(RotationCases))]
    public async Task PreviewAndExportRotatePixelsPreserveTimingAndHandleAudio(
        int orientation, int turns, bool removeAudio)
    {
        await CreateFixtureAsync((uint)orientation, withAudio: true);
        byte[] sourceHash = SHA256.HashData(await File.ReadAllBytesAsync(Source, Token));
        string sidecar = Path.ChangeExtension(Source, ".xmp");
        const string metadata = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:subject><rdf:Bag><rdf:li>fixture-tag</rdf:li></rdf:Bag></dc:subject></rdf:Description>
            </rdf:RDF></x:xmpmeta>
            """;
        await File.WriteAllTextAsync(sidecar, metadata, Token);
        using var editing = await VideoEditingService.CreateAsync(Source,
            new(turns, removeAudio, AudioVolumePercent: removeAudio ? 35 : 100,
                ReduceWindNoise: removeAudio, EnhanceSpeech: removeAudio), Token);
        int totalTurns = (orientation / 90 + turns) % 4;
        uint width = totalTurns % 2 == 0 ? 192u : 128u;
        uint height = totalTurns % 2 == 0 ? 128u : 192u;
        int[] expected = totalTurns switch
        {
            0 => [0, 1, 2, 3],
            1 => [2, 0, 3, 1],
            2 => [3, 2, 1, 0],
            _ => [1, 3, 0, 2]
        };
        var progress = new List<double>();
        await editing.PreparePreviewAsync(new CallbackProgress(value => progress.Add(value)), Token);
        var preview = new MediaComposition();
        preview.Clips.Add(await MediaClip.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(editing.PreviewPath!)));
        Assert.Equal(expected, await ReadQuadrantsAsync(preview, width, height));
        byte[] previewHash = SHA256.HashData(await File.ReadAllBytesAsync(editing.PreviewPath!, Token));
        await editing.ExportAsync(Output, Token);
        var file = await StorageFile.GetFileFromPathAsync(Output);
        var profile = await MediaEncodingProfile.CreateFromFileAsync(file);
        Assert.Equal(192u, profile.Video.Width);
        Assert.Equal(128u, profile.Video.Height);
        Assert.Equal(!removeAudio, profile.Audio is not null);
        Assert.Equal(24u, profile.Video.FrameRate.Numerator / profile.Video.FrameRate.Denominator);
        var properties = await file.Properties.GetVideoPropertiesAsync();
        Assert.InRange(properties.Duration.TotalSeconds, 1.9, 2.1);
        Assert.Equal((uint)totalTurns * 90, (uint)properties.Orientation);
        var composition = new MediaComposition();
        composition.Clips.Add(await MediaClip.CreateFromFileAsync(file));
        Assert.Equal(expected, await ReadQuadrantsAsync(composition, width, height));
        AssertDecodedTimingAndAudio(Output, withAudio: !removeAudio);
        Assert.NotEmpty(progress);
        Assert.All(progress, value => Assert.InRange(value, 0, 100));
        Assert.Contains("fixture-tag", await File.ReadAllTextAsync(Path.ChangeExtension(Output, ".xmp"), Token));
        Assert.Equal(sourceHash, SHA256.HashData(await File.ReadAllBytesAsync(Source, Token)));
        Assert.Equal(metadata, await File.ReadAllTextAsync(sidecar, Token));
        Assert.Equal(previewHash, SHA256.HashData(await File.ReadAllBytesAsync(Output, Token)));
        string previewPath = editing.PreviewPath!;
        editing.Dispose();
        Assert.False(File.Exists(previewPath));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task SilentInputRemainsSilentAndNamingSkipsBothKindsOfCollision()
    {
        await CreateFixtureAsync(0, withAudio: false);
        using var editing = await VideoEditingService.CreateAsync(Source,
            new(1, AudioVolumePercent: 35, ReduceWindNoise: true, EnhanceSpeech: true), Token);
        await editing.PreparePreviewAsync(token: Token);
        await editing.ExportAsync(Output, token: Token);
        var profile = await MediaEncodingProfile.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(Output));
        Assert.Null(profile.Audio);
        string first = VideoEditingService.GetAvailableOutputPath(Source);
        File.WriteAllText(Path.ChangeExtension(first, ".xmp"), "occupied");
        string second = VideoEditingService.GetAvailableOutputPath(Source);
        Assert.NotEqual(first, second);
        Directory.CreateDirectory(second);
        Assert.NotEqual(second, VideoEditingService.GetAvailableOutputPath(Source));
    }

    [Fact]
    public async Task ZeroVolumeKeepsASilentAudioTrackAndExportsThePreparedPreview()
    {
        await CreateFixtureAsync(0, withAudio: true);
        byte[] sourceBytes = await File.ReadAllBytesAsync(Source, Token);
        using var editing = await VideoEditingService.CreateAsync(Source, new(AudioVolumePercent: 0), Token);
        Assert.Equal(VideoPreviewPreparationResult.Ready, await editing.PreparePreviewAsync(token: Token));
        byte[] previewBytes = await File.ReadAllBytesAsync(editing.PreviewPath!, Token);
        await editing.ExportAsync(Output, Token);

        Assert.Equal(previewBytes, await File.ReadAllBytesAsync(Output, Token));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(Source, Token));
        using var reader = new MediaFoundationFrameReader(Output, 192, 128, includeAudio: true);
        var samples = new List<short>();
        while (reader.Read(video: false, Token) is { } audio)
        {
            for (int offset = 0; offset < audio.Data.Length; offset += sizeof(short))
                samples.Add(BitConverter.ToInt16(audio.Data, offset));
        }
        Assert.InRange(samples.Count / (double)(reader.AudioRate * reader.AudioChannels), 1.9, 2.1);
        Assert.InRange(Rms(samples), 0, 5);
    }

    [Theory]
    [InlineData(50, 2.0, 220, 100)]
    [InlineData(75, 4.0 / 3.0, 330, 50)]
    public async Task SlowMotionKeepsAudioSynchronizedAndExportsThePreparedPreview(
        int playbackSpeedPercent, double expectedDurationSeconds, int expectedToneFrequency, int volumePercent)
    {
        await CreateFixtureAsync(0, withAudio: true);
        byte[] sourceHash = SHA256.HashData(await File.ReadAllBytesAsync(Source, Token));
        using var editing = await VideoEditingService.CreateAsync(Source,
            new(TrimStart: TimeSpan.FromSeconds(0.5), TrimEnd: TimeSpan.FromSeconds(1.5),
                PlaybackSpeedPercent: playbackSpeedPercent, AudioVolumePercent: volumePercent), Token);

        Assert.InRange(editing.Duration.TotalSeconds, expectedDurationSeconds - 0.01, expectedDurationSeconds + 0.01);
        await editing.PreparePreviewAsync(token: Token);
        var preview = await StorageFile.GetFileFromPathAsync(editing.PreviewPath!);
        var previewProperties = await preview.Properties.GetVideoPropertiesAsync();
        Assert.InRange(previewProperties.Duration.TotalSeconds,
            expectedDurationSeconds - 0.1, expectedDurationSeconds + 0.1);
        byte[] previewHash = SHA256.HashData(await File.ReadAllBytesAsync(editing.PreviewPath!, Token));

        await editing.ExportAsync(Output, Token);
        Assert.Equal(previewHash, SHA256.HashData(await File.ReadAllBytesAsync(Output, Token)));
        var outputFile = await StorageFile.GetFileFromPathAsync(Output);
        var outputProfile = await MediaEncodingProfile.CreateFromFileAsync(outputFile);
        Assert.Equal(24u, outputProfile.Video.FrameRate.Numerator / outputProfile.Video.FrameRate.Denominator);
        Assert.NotNull(outputProfile.Audio);
        var outputProperties = await outputFile.Properties.GetVideoPropertiesAsync();
        Assert.InRange(outputProperties.Duration.TotalSeconds,
            expectedDurationSeconds - 0.1, expectedDurationSeconds + 0.1);

        using (var reader = new MediaFoundationFrameReader(Output, 192, 128, includeAudio: true))
        {
            long lastVideoEnd = 0;
            while (reader.Read(video: true, Token) is { } frame)
                lastVideoEnd = frame.Timestamp + frame.Duration;
            Assert.InRange(TimeSpan.FromTicks(lastVideoEnd).TotalSeconds,
                expectedDurationSeconds - 0.1, expectedDurationSeconds + 0.1);

            long lastAudioEnd = 0;
            long energy = 0;
            long samples = 0;
            int crossings = 0;
            int previous = 0;
            while (reader.Read(video: false, Token) is { } audio)
            {
                lastAudioEnd = audio.Timestamp + audio.Duration;
                for (int offset = 0; offset < audio.Data.Length; offset += checked((int)reader.AudioChannels * 2))
                {
                    short value = BitConverter.ToInt16(audio.Data, offset);
                    energy += (long)value * value;
                    if (previous < 0 && value >= 0) crossings++;
                    previous = value;
                    samples++;
                }
            }

            Assert.InRange(TimeSpan.FromTicks(lastAudioEnd).TotalSeconds,
                expectedDurationSeconds - 0.1, expectedDurationSeconds + 0.1);
            Assert.InRange(Math.Abs(TimeSpan.FromTicks(lastVideoEnd - lastAudioEnd).TotalSeconds), 0, 0.1);
            double rmsAtFullLevel = Math.Sqrt(energy / (double)samples) / (volumePercent / 100d);
            Assert.InRange(rmsAtFullLevel, 2_000, 3_600);
            double audioDuration = samples / (double)reader.AudioRate;
            Assert.InRange(crossings / audioDuration, expectedToneFrequency - 25, expectedToneFrequency + 25);
        }

        Assert.Equal(sourceHash, SHA256.HashData(await File.ReadAllBytesAsync(Source, Token)));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task BrightnessContrastPreviewAndExportMatchAndPreserveSourceMetadata()
    {
        await CreateFixtureAsync(0, withAudio: true);
        using (var reader = new MediaFoundationFrameReader(Source, 192, 128, includeAudio: false))
            Assert.Equal(2u, reader.VideoNominalRange);
        byte[] sourceHash = SHA256.HashData(await File.ReadAllBytesAsync(Source, Token));
        string sourceSidecar = Path.ChangeExtension(Source, ".xmp");
        const string metadata = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:subject><rdf:Bag><rdf:li>fixture-tag</rdf:li></rdf:Bag></dc:subject></rdf:Description></rdf:RDF></x:xmpmeta>";
        await File.WriteAllTextAsync(sourceSidecar, metadata, Token);
        int[] sourceLuma = ReadQuadrantLuma(Source);
        var edits = new[]
        {
            new VideoEditOptions(),
            new VideoEditOptions(1, Brightness: 30),
            new VideoEditOptions(2, Brightness: -30),
            new VideoEditOptions(RemoveAudio: true, Contrast: 50),
            new VideoEditOptions(3, RemoveAudio: true, Contrast: 150)
        };
        int[]? neutralLuma = null;
        int[]? lowContrastLuma = null;
        int[]? highContrastLuma = null;

        for (int index = 0; index < edits.Length; index++)
        {
            VideoEditOptions options = edits[index];
            string output = Path.Combine(_directory, $"adjusted-{index}.mp4");
            using var editing = await VideoEditingService.CreateAsync(Source, options, Token);
            await editing.PreparePreviewAsync(token: Token);
            int[] previewLuma = ReadQuadrantLuma(editing.PreviewPath!);
            byte[] previewHash = SHA256.HashData(await File.ReadAllBytesAsync(editing.PreviewPath!, Token));
            await editing.ExportAsync(output, Token);

            Assert.Equal(previewLuma, ReadQuadrantLuma(output));
            Assert.Equal(previewHash, SHA256.HashData(await File.ReadAllBytesAsync(output, Token)));
            AssertDecodedTimingAndAudio(output, withAudio: !options.RemoveAudio);
            Assert.Contains("fixture-tag", await File.ReadAllTextAsync(Path.ChangeExtension(output, ".xmp"), Token));

            switch (index)
            {
                case 0:
                    neutralLuma = previewLuma;
                    Assert.Equal(sourceLuma.Length, neutralLuma.Length);
                    for (int quadrant = 0; quadrant < sourceLuma.Length; quadrant++)
                        Assert.InRange(Math.Abs(sourceLuma[quadrant] - neutralLuma[quadrant]), 0, 10);
                    break;
                case 1:
                    Assert.True(AverageLuma(previewLuma) > AverageLuma(neutralLuma!));
                    break;
                case 2:
                    Assert.True(AverageLuma(previewLuma) < AverageLuma(neutralLuma!));
                    break;
                case 3:
                    lowContrastLuma = previewLuma;
                    break;
                case 4:
                    highContrastLuma = previewLuma;
                    break;
            }
        }

        Assert.True(LumaSpread(lowContrastLuma!) < LumaSpread(neutralLuma!));
        Assert.True(LumaSpread(highContrastLuma!) > LumaSpread(lowContrastLuma!));
        Assert.Equal(sourceHash, SHA256.HashData(await File.ReadAllBytesAsync(Source, Token)));
        Assert.Equal(metadata, await File.ReadAllTextAsync(sourceSidecar, Token));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task CombinedToneRotationStabilizationAndTrimUseTheExactPreparedFile()
    {
        await CreateFixtureAsync(90, withAudio: true);
        byte[] sourceHash = SHA256.HashData(await File.ReadAllBytesAsync(Source, Token));
        using var editing = await VideoEditingService.CreateAsync(Source,
            new(ClockwiseQuarterTurns: 1, Brightness: 20, Contrast: 120,
                Stabilization: StabilizationOptions.Default,
                TrimStart: TimeSpan.FromSeconds(0.5), TrimEnd: TimeSpan.FromSeconds(1.5)), Token);
        await editing.PreparePreviewAsync(token: Token);
        byte[] previewHash = SHA256.HashData(await File.ReadAllBytesAsync(editing.PreviewPath!, Token));
        await editing.ExportAsync(Output, Token);
        Assert.Equal(previewHash, SHA256.HashData(await File.ReadAllBytesAsync(Output, Token)));
        var properties = await (await StorageFile.GetFileFromPathAsync(Output)).Properties.GetVideoPropertiesAsync();
        Assert.Equal(180u, (uint)properties.Orientation);
        Assert.InRange(properties.Duration.TotalSeconds, 0.95, 1.05);
        using var reader = new MediaFoundationFrameReader(Output, 192, 128, includeAudio: true);
        int frames = 0;
        long first = -1;
        long lastEnd = 0;
        while (reader.Read(video: true, Token) is { } frame)
        {
            if (frames++ == 0) first = frame.Timestamp;
            lastEnd = frame.Timestamp + frame.Duration;
        }
        Assert.Equal(24, frames);
        Assert.InRange(first, 0, TimeSpan.TicksPerSecond / 24);
        Assert.InRange(lastEnd, TimeSpan.FromSeconds(0.95).Ticks, TimeSpan.FromSeconds(1.05).Ticks);
        long firstAudio = -1;
        long lastAudioEnd = 0;
        while (reader.Read(video: false, Token) is { } audio)
        {
            if (firstAudio < 0) firstAudio = audio.Timestamp;
            lastAudioEnd = audio.Timestamp + audio.Duration;
        }
        Assert.InRange(firstAudio, 0, TimeSpan.FromMilliseconds(30).Ticks);
        Assert.InRange(lastAudioEnd, TimeSpan.FromSeconds(0.95).Ticks, TimeSpan.FromSeconds(1.05).Ticks);
        Assert.Equal(sourceHash, SHA256.HashData(await File.ReadAllBytesAsync(Source, Token)));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SourceCleanupPreservesTrimmedSlowMotionTimingVolumeAndExactPreview(bool wind, bool speech)
    {
        const int lowFrequency = 45;
        const int speechFrequency = 440;
        await CreateFixtureAsync(0, withAudio: true, audioSample: t =>
            (short)(5_500 * Math.Sin(2 * Math.PI * lowFrequency * t) +
                3_900 * Math.Sin(2 * Math.PI * speechFrequency * t) * (t % 0.25 < 0.17 ? 1 : 0)));
        byte[] source = await File.ReadAllBytesAsync(Source, Token);
        var options = new VideoEditOptions(Stabilization: StabilizationOptions.Default,
            TrimStart: TimeSpan.FromSeconds(0.25), TrimEnd: TimeSpan.FromSeconds(1.75),
            PlaybackSpeedPercent: 75, AudioVolumePercent: 55);
        using var original = await VideoEditingService.CreateAsync(Source, options, Token);
        using var edited = await VideoEditingService.CreateAsync(Source,
            options with { ReduceWindNoise = wind, EnhanceSpeech = speech }, Token);
        Assert.Equal(VideoPreviewPreparationResult.Ready, await original.PreparePreviewAsync(token: Token));
        Assert.Equal(VideoPreviewPreparationResult.Ready, await edited.PreparePreviewAsync(token: Token));
        byte[] preview = await File.ReadAllBytesAsync(edited.PreviewPath!, Token);
        await edited.ExportAsync(Output, Token);
        Assert.Equal(preview, await File.ReadAllBytesAsync(Output, Token));
        Assert.Equal(source, await File.ReadAllBytesAsync(Source, Token));
        var baseline = Inspect(original.PreviewPath!);
        var filtered = Inspect(Output);
        Assert.Equal(baseline.Timing, filtered.Timing);
        Assert.InRange(filtered.VideoEnd, TimeSpan.FromSeconds(1.95).Ticks, TimeSpan.FromSeconds(2.05).Ticks);
        var lastAudio = filtered.Timing[^1];
        Assert.InRange(Math.Abs(lastAudio.Timestamp + lastAudio.Duration - filtered.VideoEnd),
            0, TimeSpan.FromMilliseconds(65).Ticks);
        Assert.InRange(filtered.Low / baseline.Low, 0, wind ? 0.40 : 0.65);
        Assert.InRange(filtered.Voice / baseline.Voice, 0.75, 1.15);

        (long VideoEnd, List<(long Timestamp, long Duration, int Bytes)> Timing, double Low, double Voice)
            Inspect(string path)
        {
            using var reader = new MediaFoundationFrameReader(path, 192, 128, includeAudio: true);
            long videoEnd = 0;
            while (reader.Read(video: true, Token) is { } frame)
                videoEnd = frame.Timestamp + frame.Duration;
            var timing = new List<(long Timestamp, long Duration, int Bytes)>();
            double lowCos = 0, lowSin = 0, voiceCos = 0, voiceSin = 0;
            int count = 0;
            while (reader.Read(video: false, Token) is { } audio)
            {
                timing.Add((audio.Timestamp, audio.Duration, audio.Data.Length));
                int block = checked((int)reader.AudioChannels * sizeof(short));
                for (int i = 0; i < audio.Data.Length / block; i++)
                {
                    double time = audio.Timestamp / (double)TimeSpan.TicksPerSecond + i / (double)reader.AudioRate;
                    if (time is < 0.9 or > 1.8) continue;
                    short value = BitConverter.ToInt16(audio.Data, i * block);
                    double phase = time * 0.75 * 2 * Math.PI;
                    lowCos += value * Math.Cos(lowFrequency * phase);
                    lowSin += value * Math.Sin(lowFrequency * phase);
                    voiceCos += value * Math.Cos(speechFrequency * phase);
                    voiceSin += value * Math.Sin(speechFrequency * phase);
                    count++;
                }
            }
            Assert.True(count > 0);
            return (videoEnd, timing, 2 * Math.Sqrt(lowCos * lowCos + lowSin * lowSin) / count,
                2 * Math.Sqrt(voiceCos * voiceCos + voiceSin * voiceSin) / count);
        }
    }

    [Theory]
    [InlineData(".wav", 3.0, 44_100, 2, 50, true, false, 50)]
    [InlineData(".wav", 0.6, 48_000, 1, 100, false, false, 100)]
    [InlineData(".mp3", 0.6, 44_100, 2, 75, true, true, 50)]
    public async Task SoundtrackStartsAtZeroAndKeepsItsSpeedWithoutChangingVideoEdits(
        string extension, double trackSeconds, int rate, int channels, int playbackSpeed,
        bool sourceHasAudio, bool removeAudio, int volumePercent)
    {
        await CreateFixtureAsync(90, sourceHasAudio);
        string wave = CreateSoundtrackWave(trackSeconds, rate, channels);
        string music = extension == ".wav" ? wave : await CreateSoundtrackMp3Async(wave);
        byte[] sourceBytes = await File.ReadAllBytesAsync(Source, Token);
        byte[] musicBytes = await File.ReadAllBytesAsync(music, Token);
        using var editing = await VideoEditingService.CreateAsync(Source,
            new(ClockwiseQuarterTurns: 1, RemoveAudio: removeAudio, Brightness: 20,
                Stabilization: StabilizationOptions.Default,
                TrimStart: TimeSpan.FromSeconds(0.5), TrimEnd: TimeSpan.FromSeconds(1.5),
                PlaybackSpeedPercent: playbackSpeed, SoundtrackPath: music, AudioVolumePercent: volumePercent,
                ReduceWindNoise: true, EnhanceSpeech: true), Token);

        Assert.Equal(VideoPreviewPreparationResult.Ready, await editing.PreparePreviewAsync(token: Token));
        byte[] previewBytes = await File.ReadAllBytesAsync(editing.PreviewPath!, Token);
        await editing.ExportAsync(Output, Token);
        Assert.Equal(previewBytes, await File.ReadAllBytesAsync(Output, Token));
        var properties = await (await StorageFile.GetFileFromPathAsync(Output)).Properties.GetVideoPropertiesAsync();
        Assert.Equal(180u, (uint)properties.Orientation);
        double duration = 100d / playbackSpeed;
        Assert.InRange(properties.Duration.TotalSeconds, duration - 0.07, duration + 0.07);

        using (var reader = new MediaFoundationFrameReader(Output, 192, 128, includeAudio: true))
        {
            long videoEnd = 0;
            int frames = 0;
            while (reader.Read(video: true, Token) is { } frame)
            {
                if (frames++ == 0) Assert.InRange(frame.Timestamp, 0, TimeSpan.FromMilliseconds(42).Ticks);
                videoEnd = frame.Timestamp + frame.Duration;
            }
            Assert.Equal((int)Math.Round(24 * duration), frames);
            Assert.InRange(TimeSpan.FromTicks(videoEnd).TotalSeconds, duration - 0.06, duration + 0.06);
            Assert.Equal((uint)channels, reader.AudioChannels);
            long audioStart = long.MinValue, audioEnd = 0;
            var startTone = new List<short>();
            var endAudio = new List<short>();
            while (reader.Read(video: false, Token) is { } audio)
            {
                if (audioStart == long.MinValue) audioStart = audio.Timestamp;
                audioEnd = audio.Timestamp + audio.Duration;
                for (int offset = 0; offset < audio.Data.Length; offset += channels * sizeof(short))
                {
                    double time = audio.Timestamp / (double)TimeSpan.TicksPerSecond +
                                  offset / (channels * sizeof(short) * (double)reader.AudioRate);
                    short value = BitConverter.ToInt16(audio.Data, offset);
                    if (time is >= 0.04 and < 0.24) startTone.Add(value);
                    if (time >= duration - 0.2 && time < duration - 0.05) endAudio.Add(value);
                }
            }
            Assert.InRange(TimeSpan.FromTicks(audioStart).TotalMilliseconds, -30, 30);
            Assert.InRange(TimeSpan.FromTicks(audioEnd - videoEnd).TotalMilliseconds, -65, 65);
            AssertTone(startTone, reader.AudioRate, volumePercent);
            if (trackSeconds > duration)
                AssertTone(endAudio, reader.AudioRate, volumePercent);
            else
                Assert.InRange(Rms(endAudio), 0, 50);
        }
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(Source, Token));
        Assert.Equal(musicBytes, await File.ReadAllBytesAsync(music, Token));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task UnsupportedSoundtrackDoesNotFallBackToOriginalAudio()
    {
        await CreateFixtureAsync(0, withAudio: true);
        string music = CreateSoundtrackWave(1, 32_000, 1);
        using var editing = await VideoEditingService.CreateAsync(Source,
            new(SoundtrackPath: music, AudioVolumePercent: 50), Token);

        Assert.Equal(VideoPreviewPreparationResult.UnsupportedSoundtrack,
            await editing.PreparePreviewAsync(token: Token));
        Assert.Null(editing.PreviewPath);
        Assert.False(File.Exists(editing.TemporaryPreviewPath));
        await Assert.ThrowsAsync<InvalidOperationException>(() => editing.ExportAsync(Output, Token));
        Assert.False(File.Exists(Output));
    }

    [Fact]
    public async Task CanceledSoundtrackPreparationLeavesNeitherPreviewNorChangesAndCanRetry()
    {
        await CreateFixtureAsync(0, withAudio: true);
        string music = CreateSoundtrackWave(0.6, 48_000, 1);
        byte[] sourceBefore = await File.ReadAllBytesAsync(Source, Token);
        byte[] musicBefore = await File.ReadAllBytesAsync(music, Token);
        using var editing = await VideoEditingService.CreateAsync(Source,
            new(SoundtrackPath: music, AudioVolumePercent: 50), Token);
        using var canceled = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task? cancelTask = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            editing.PreparePreviewAsync(new CallbackProgress(_ =>
            {
                cancelTask ??= Task.Run(() => canceled.Cancel(), CancellationToken.None);
            }), canceled.Token));
        Assert.NotNull(cancelTask);
        await cancelTask;
        Assert.Null(editing.PreviewPath);
        Assert.False(File.Exists(editing.TemporaryPreviewPath));
        Assert.False(File.Exists(Output));
        Assert.Equal(sourceBefore, await File.ReadAllBytesAsync(Source, Token));
        Assert.Equal(musicBefore, await File.ReadAllBytesAsync(music, Token));
        Assert.Equal(VideoPreviewPreparationResult.Ready, await editing.PreparePreviewAsync(token: Token));
    }

    private string CreateSoundtrackWave(double duration, int rate, int channels)
    {
        string path = Path.Combine(_directory, "music.wav");
        int blockSize = channels * sizeof(short);
        int frames = (int)Math.Round(duration * rate);
        int dataLength = frames * blockSize;
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + dataLength);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(rate);
        writer.Write(rate * blockSize);
        writer.Write((short)blockSize);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataLength);
        for (int frame = 0; frame < frames; frame++)
        {
            short sample = (short)(6000 * Math.Sin(2 * Math.PI * 730 * frame / rate));
            for (int channel = 0; channel < channels; channel++)
                writer.Write(sample);
        }
        return path;
    }

    private async Task<string> CreateSoundtrackMp3Async(string wave)
    {
        var input = await StorageFile.GetFileFromPathAsync(wave);
        string path = Path.ChangeExtension(wave, ".mp3");
        var folder = await StorageFolder.GetFolderFromPathAsync(_directory);
        var output = await folder.CreateFileAsync(Path.GetFileName(path), CreationCollisionOption.FailIfExists);
        var prepared = await new MediaTranscoder().PrepareFileTranscodeAsync(
            input, output, MediaEncodingProfile.CreateMp3(AudioEncodingQuality.High)).AsTask(Token);
        Assert.True(prepared.CanTranscode, prepared.FailureReason.ToString());
        await prepared.TranscodeAsync().AsTask(Token);
        return path;
    }

    private static double Rms(List<short> samples)
    {
        Assert.NotEmpty(samples);
        return Math.Sqrt(samples.Average(sample => (double)sample * sample));
    }

    private static void AssertTone(List<short> samples, uint rate, int volumePercent)
    {
        Assert.InRange(Rms(samples) / (volumePercent / 100d), 3_000, 5_000);
        int crossings = 0;
        for (int index = 1; index < samples.Count; index++)
        {
            if (samples[index - 1] < 0 && samples[index] >= 0) crossings++;
        }
        Assert.InRange(crossings * (double)rate / samples.Count, 705, 755);
    }

    [Fact]
    public void VolumeScalesSignedPcmWithoutWrapping()
    {
        short[] samples = [short.MinValue, short.MaxValue, -1, 1, -3, 3, 0];
        var pcm = System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan());
        WindowsStabilizedVideoSource.ApplyAudioVolume(pcm, 100);
        Assert.Equal<short>([short.MinValue, short.MaxValue, -1, 1, -3, 3, 0], samples);

        WindowsStabilizedVideoSource.ApplyAudioVolume(pcm, 50);
        Assert.Equal<short>([-16_384, 16_384, -1, 1, -2, 2, 0], samples);

        WindowsStabilizedVideoSource.ApplyAudioVolume(pcm, 0);
        Assert.All(samples, sample => Assert.Equal(0, sample));
    }

    [Fact]
    public async Task FullRangeSourceRangeIsPreservedForAdjustment()
    {
        await CreateFixtureAsync(0, withAudio: false, videoNominalRange: 1);
        using (var reader = new MediaFoundationFrameReader(Source, 192, 128, includeAudio: false))
        {
            Assert.Equal(1u, reader.SourceVideoNominalRange);
            Assert.Equal(1u, reader.VideoNominalRange);
        }
        Assert.True(ReadQuadrantLuma(Source)[3] > 245);

        byte[] sourceHash = SHA256.HashData(await File.ReadAllBytesAsync(Source, Token));
        using var editing = await VideoEditingService.CreateAsync(Source, new(Brightness: 20), Token);
        await editing.PreparePreviewAsync(token: Token);
        using (var reader = new MediaFoundationFrameReader(editing.PreviewPath!, 192, 128, includeAudio: false))
        {
            Assert.Equal(1u, reader.SourceVideoNominalRange);
            Assert.Equal(1u, reader.VideoNominalRange);
        }
        byte[] previewHash = SHA256.HashData(await File.ReadAllBytesAsync(editing.PreviewPath!, Token));
        await editing.ExportAsync(Output, Token);
        Assert.Equal(previewHash, SHA256.HashData(await File.ReadAllBytesAsync(Output, Token)));
        Assert.Equal(sourceHash, SHA256.HashData(await File.ReadAllBytesAsync(Source, Token)));
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task SaturationComposesWithTrimAndPreservesLumaColorMetadataAndPreparedBytes(uint range)
    {
        var color = new VideoColorMetadata(Range: range, Matrix: 2, Primaries: 5, Transfer: 5, ChromaSiting: 0);
        await CreateFixtureAsync(0, withAudio: true, nv12Color: color);
        Assert.True(color.IsPreservedIn(VideoColorMetadata.ReadEncoded(Source)));
        byte[] sourceBytes = await File.ReadAllBytesAsync(Source, Token);
        var trim = new VideoEditOptions(TrimStart: TimeSpan.FromSeconds(0.5), TrimEnd: TimeSpan.FromSeconds(1.5));
        using var baseline = await VideoEditingService.CreateAsync(Source, trim, Token);
        Assert.Equal(VideoPreviewPreparationResult.Ready, await baseline.PreparePreviewAsync(token: Token));
        var original = ReadColorPatches(Source);
        var originalAudio = ReadAudio(baseline.PreviewPath!);

        foreach (int saturation in new[] { 0, 150 })
        {
            using var editing = await VideoEditingService.CreateAsync(Source, trim with { SaturationPercent = saturation }, Token);
            Assert.Equal(VideoPreviewPreparationResult.Ready, await editing.PreparePreviewAsync(token: Token));
            string destination = Path.Combine(_directory, $"saturation-{saturation}.mp4");
            byte[] preview = await File.ReadAllBytesAsync(editing.PreviewPath!, Token);
            await editing.ExportAsync(destination, Token);
            Assert.Equal(preview, await File.ReadAllBytesAsync(destination, Token));
            Assert.True(color.IsPreservedIn(VideoColorMetadata.ReadEncoded(destination)));

            var edited = ReadColorPatches(destination);
            for (int index = 0; index < original.Length; index++)
            {
                var (y, u, v) = original[index];
                Assert.InRange(Math.Abs(edited[index].Y - y), 0, 3);
                Assert.InRange(Math.Abs(edited[index].U - (128 + (u - 128) * saturation / 100d)), 0, 4);
                Assert.InRange(Math.Abs(edited[index].V - (128 + (v - 128) * saturation / 100d)), 0, 4);
            }

            var outputFile = await StorageFile.GetFileFromPathAsync(destination);
            Assert.InRange((await outputFile.Properties.GetVideoPropertiesAsync()).Duration.TotalSeconds, 0.9, 1.1);
            var editedAudio = ReadAudio(destination);
            Assert.Equal(originalAudio.Count, editedAudio.Count);
            Assert.InRange(Math.Abs(editedAudio.End - originalAudio.End), 0, TimeSpan.FromMilliseconds(10).Ticks);
            Assert.InRange(editedAudio.Level / originalAudio.Level, 0.98, 1.02);
        }
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(Source, Token));
        AssertNoTemporaryFiles();

        (int Count, long End, double Level) ReadAudio(string path)
        {
            using var reader = new MediaFoundationFrameReader(path, 192, 128, includeAudio: true);
            var samples = new List<short>();
            long end = 0;
            while (reader.Read(video: false, Token) is { } packet)
            {
                end = packet.Timestamp + packet.Duration;
                for (int offset = 0; offset < packet.Data.Length; offset += sizeof(short))
                    samples.Add(BitConverter.ToInt16(packet.Data, offset));
            }
            Assert.NotEmpty(samples);
            return (samples.Count, end, Rms(samples));
        }
    }

    [Theory]
    [InlineData(1u, 0, 255, 175, 83)]
    [InlineData(2u, 16, 240, 169, 88)]
    public void Nv12SaturationScalesChromaPairsAround128WithoutChangingLuma(
        uint range, byte uMin, byte vMax, byte pairedV, byte pairedU)
    {
        byte[] source = [0, 16, 64, 127, 128, 180, 235, 255, 108, 168, 128, 128];
        byte[] adjusted = (byte[])source.Clone();
        VideoToneAdjustment.ApplySaturationNv12(adjusted, 4, 2, 0, 100);
        Assert.Equal(source, adjusted);
        VideoToneAdjustment.ApplySaturationNv12(adjusted, 4, 2, range, 50);
        Assert.Equal<byte>([118, 148, 128, 128], adjusted[8..]);
        VideoToneAdjustment.ApplySaturationNv12(adjusted, 4, 2, range, 0);
        Assert.Equal<byte>([128, 128, 128, 128], adjusted[8..]);
        Assert.Equal(source[..8], adjusted[..8]);

        byte[] nearLimits = [.. source[..8], 8, 172, 87, 243];
        VideoToneAdjustment.ApplySaturationNv12(nearLimits, 4, 2, range, 150);
        Assert.Equal<byte>([uMin, pairedV, pairedU, vMax], nearLimits[8..]);
        Assert.Equal(source[..8], nearLimits[..8]);
    }

    [Fact]
    public void SaturationOnlyUsesKnownRangesAndDoesNotInventColorTags()
    {
        var untagged = new VideoColorMetadata();
        Assert.Equal(0u, untagged.Resolve(default, VideoFormatGuids.Mjpg).Range);
        Assert.Equal(new VideoColorMetadata(2, 0, 0, 0, 0), untagged.Resolve(default, VideoFormatGuids.H264));
        var native = new VideoColorMetadata(1, 2, 5, 5, 0);
        Assert.Equal(native, untagged.Resolve(native, VideoFormatGuids.H264));
        Assert.Equal(native with { Range = 2 }, (untagged with { Range = 2 }).Resolve(native, VideoFormatGuids.H264));
        Assert.False(native.IsPreservedIn(native with { Matrix = 1 }));
        Assert.False(native.IsPreservedIn(native with { Range = 2 }));
        Assert.False((native with { Transfer = 15 }).IsSupportedDescription);
        Assert.False((native with { Matrix = 12 }).IsSupportedDescription);
    }

    [Fact]
    public async Task UnsupportedSaturationLeavesNoPreparedCopyAndDoesNotBlockNeutralEdits()
    {
        var wideGamut = new VideoColorMetadata(Range: 2, Matrix: 4, Primaries: 9, Transfer: 5, ChromaSiting: 0);
        await CreateFixtureAsync(0, withAudio: false, nv12Color: wideGamut);
        Assert.True(wideGamut.IsPreservedIn(VideoColorMetadata.ReadEncoded(Source)));

        using var active = await VideoEditingService.CreateAsync(Source, new(SaturationPercent: 0), Token);
        Assert.Equal(VideoPreviewPreparationResult.UnsupportedSaturationColor, await active.PreparePreviewAsync(token: Token));
        Assert.Null(active.PreviewPath);
        Assert.False(File.Exists(active.TemporaryPreviewPath));

        using var neutral = await VideoEditingService.CreateAsync(Source, new(ClockwiseQuarterTurns: 1), Token);
        Assert.Equal(VideoPreviewPreparationResult.Ready, await neutral.PreparePreviewAsync(token: Token));
    }

    [Fact]
    public void Nv12ToneAdjustmentLeavesNeutralFramesUnchangedAndPreservesChroma()
    {
        byte[] source = [16, 64, 128, 235, 80, 180];
        byte[] neutral = (byte[])source.Clone();
        VideoToneAdjustment.ApplyBrightnessContrastNv12(neutral, 2, 2, 2, 0, 100);
        Assert.Equal(source, neutral);

        byte[] brighter = (byte[])source.Clone();
        VideoToneAdjustment.ApplyBrightnessContrastNv12(brighter, 2, 2, 2, 20, 100);
        Assert.True(brighter[1] > source[1]);
        Assert.Equal(source.AsSpan(4).ToArray(), brighter.AsSpan(4).ToArray());

        byte[] darker = (byte[])source.Clone();
        VideoToneAdjustment.ApplyBrightnessContrastNv12(darker, 2, 2, 2, -20, 100);
        Assert.True(darker[1] < source[1]);
        Assert.Equal(source.AsSpan(4).ToArray(), darker.AsSpan(4).ToArray());

        byte[] lowerContrast = (byte[])source.Clone();
        VideoToneAdjustment.ApplyBrightnessContrastNv12(lowerContrast, 2, 2, 2, 0, 50);
        Assert.True(lowerContrast[0] > source[0]);
        Assert.True(lowerContrast[3] < source[3]);
        Assert.Equal(source.AsSpan(4).ToArray(), lowerContrast.AsSpan(4).ToArray());

        byte[] fullRange = [0, 64, 128, 255, 80, 180];
        VideoToneAdjustment.ApplyBrightnessContrastNv12(fullRange, 2, 2, 1, 0, 50);
        Assert.True(fullRange[0] > 0);
        Assert.True(fullRange[3] < 255);
        Assert.Equal(new byte[] { 80, 180 }, fullRange.AsSpan(4).ToArray());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VideoToneAdjustment.ApplyBrightnessContrastNv12(source, 0, 2, 2, 0, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VideoToneAdjustment.ApplyBrightnessContrastNv12(source, 2, -2, 2, 0, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VideoToneAdjustment.ApplyBrightnessContrastNv12(source, 3, 2, 2, 0, 100));
        Assert.Throws<InvalidDataException>(() =>
            VideoToneAdjustment.ApplyBrightnessContrastNv12(source[..^1], 2, 2, 2, 0, 100));
        Assert.Throws<InvalidDataException>(() =>
            VideoToneAdjustment.ApplyBrightnessContrastNv12([.. source, 0], 2, 2, 2, 0, 100));
    }

    [Fact]
    public async Task CancellationFailureAndCollisionsNeverPublishOrChangeExistingFiles()
    {
        await CreateFixtureAsync(0, withAudio: true);
        using var editing = await VideoEditingService.CreateAsync(Source,
            new(1, Brightness: 25, Contrast: 120, ReduceWindNoise: true, EnhanceSpeech: true,
                SaturationPercent: 125), Token);
        byte[] source = await File.ReadAllBytesAsync(Source, Token);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => editing.PreparePreviewAsync(token: canceled.Token));
        using var during = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task? cancelTask = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            editing.PreparePreviewAsync(new CallbackProgress(_ =>
            {
                cancelTask ??= Task.Run(() => during.Cancel(), CancellationToken.None);
            }), during.Token));
        if (cancelTask is not null) await cancelTask;
        Assert.Null(editing.PreviewPath);
        Assert.False(File.Exists(editing.TemporaryPreviewPath));
        Assert.False(File.Exists(Output));
        Assert.False(File.Exists(Path.ChangeExtension(Output, ".xmp")));
        AssertNoTemporaryFiles();
        await editing.PreparePreviewAsync(token: Token);
        await Assert.ThrowsAsync<IOException>(() => editing.ExportAsync(Source, token: Token));
        File.WriteAllText(Output, "existing");
        await Assert.ThrowsAsync<IOException>(() => editing.ExportAsync(Output, token: Token));
        Assert.Equal("existing", File.ReadAllText(Output));
        File.Delete(Output);
        File.WriteAllText(Path.ChangeExtension(Output, ".xmp"), "existing sidecar");
        await Assert.ThrowsAsync<IOException>(() => editing.ExportAsync(Output, token: Token));
        Assert.Equal("existing sidecar", File.ReadAllText(Path.ChangeExtension(Output, ".xmp")));
        File.Delete(Path.ChangeExtension(Output, ".xmp"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => editing.ExportAsync(Output, canceled.Token));
        Assert.False(File.Exists(Output));
        Assert.Equal(source, await File.ReadAllBytesAsync(Source, Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => VideoEditingService.CreateAsync(Source, new(4), Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            VideoEditingService.CreateAsync(Source, new(Brightness: 101), Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            VideoEditingService.CreateAsync(Source, new(Contrast: 201), Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            VideoEditingService.CreateAsync(Source, new(SaturationPercent: 151), Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            VideoEditingService.CreateAsync(Source, new(PlaybackSpeedPercent: 60), Token));
        string invalid = Path.Combine(_directory, "invalid.mp4");
        File.WriteAllText(invalid, "not media");
        await Assert.ThrowsAnyAsync<Exception>(() => VideoEditingService.CreateAsync(invalid, new(1), Token));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task PreparationAndDisposalNeverDeleteAnUnownedTemporaryFile()
    {
        await CreateFixtureAsync(0, withAudio: false);
        using var editing = await VideoEditingService.CreateAsync(Source, new(1), Token);
        string occupied = editing.TemporaryPreviewPath;
        try
        {
            File.WriteAllText(occupied, "preexisting file");
            await Assert.ThrowsAsync<IOException>(() => editing.PreparePreviewAsync(token: Token));
            editing.Dispose();
            Assert.Equal("preexisting file", File.ReadAllText(occupied));
        }
        finally
        {
            File.Delete(occupied);
        }
    }

    [Fact]
    public async Task MalformedSidecarCannotProducePreviewAndDisposedSessionCannotRestart()
    {
        await CreateFixtureAsync(0, withAudio: false);
        File.WriteAllText(Path.ChangeExtension(Source, ".xmp"), "<invalid");
        using var editing = await VideoEditingService.CreateAsync(Source, new(1), Token);
        await Assert.ThrowsAsync<XmpCore.XmpException>(() => editing.PreparePreviewAsync(token: Token));
        Assert.False(File.Exists(editing.TemporaryPreviewPath));
        editing.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => editing.PreparePreviewAsync(token: Token));
    }

    private void AssertDecodedTimingAndAudio(string path, bool withAudio)
    {
        using var reader = new MediaFoundationFrameReader(path, 192, 128, includeAudio: withAudio);
        int frames = 0;
        long lastTimestamp = -1;
        while (reader.Read(video: true, Token) is { } frame)
        {
            Assert.True(frame.Timestamp > lastTimestamp);
            Assert.InRange(frame.Timestamp, 0, TimeSpan.FromSeconds(2.1).Ticks);
            Assert.True(frame.Duration > 0);
            lastTimestamp = frame.Timestamp;
            frames++;
        }
        Assert.Equal(48, frames);
        if (!withAudio) return;
        lastTimestamp = long.MinValue;
        long lastEnd = 0, energy = 0, samples = 0;
        int crossings = 0, previous = 0;
        while (reader.Read(video: false, Token) is { } audio)
        {
            Assert.True(audio.Timestamp > lastTimestamp);
            Assert.InRange(audio.Timestamp, -TimeSpan.FromSeconds(0.1).Ticks, TimeSpan.FromSeconds(2.2).Ticks);
            lastTimestamp = audio.Timestamp;
            lastEnd = audio.Timestamp + audio.Duration;
            for (int offset = 0; offset < audio.Data.Length; offset += checked((int)reader.AudioChannels * 2))
            {
                short value = BitConverter.ToInt16(audio.Data, offset);
                energy += (long)value * value;
                if (previous < 0 && value >= 0) crossings++;
                previous = value;
                samples++;
            }
        }
        Assert.InRange(TimeSpan.FromTicks(lastEnd).TotalSeconds, 1.9, 2.2);
        Assert.InRange(Math.Sqrt(energy / (double)samples), 1500, 4000);
        double duration = samples / (double)reader.AudioRate;
        Assert.InRange(crossings / duration, 400, 480);
    }

    private void AssertNoTemporaryFiles() =>
        Assert.Empty(Directory.GetFiles(_directory, ".photolibrarian-*"));

    private sealed class CallbackProgress(Action<double> callback) : IProgress<double>
    {
        public void Report(double value) => callback(value);
    }

    private int[] ReadQuadrantLuma(string path)
    {
        using var reader = new MediaFoundationFrameReader(path, 192, 128, includeAudio: false);
        byte[] frame = reader.Read(video: true, Token)!.Value.Data;
        int[] means = new int[4];
        for (int quadrant = 0; quadrant < means.Length; quadrant++)
        {
            int xStart = quadrant % 2 * 96;
            int yStart = quadrant / 2 * 64;
            long sum = 0;
            for (int y = yStart; y < yStart + 64; y++)
            for (int x = xStart; x < xStart + 96; x++)
                sum += frame[y * 192 + x];
            means[quadrant] = (int)(sum / (96 * 64));
        }
        return means;
    }

    private static int LumaSpread(int[] values) => values.Max() - values.Min();

    private static double AverageLuma(int[] values) => values.Average();

    private (double Y, double U, double V)[] ReadColorPatches(string path)
    {
        const int width = 192, height = 128;
        using var reader = new MediaFoundationFrameReader(path, width, height, includeAudio: false);
        byte[] data = reader.Read(video: true, Token)!.Value.Data;
        var patches = new (double Y, double U, double V)[4];
        for (int patch = 0; patch < patches.Length; patch++)
        {
            int x = width / 4 + patch % 2 * width / 2;
            int y = height / 4 + patch / 2 * height / 2;
            int luma = 0, u = 0, v = 0;
            for (int row = y - 8; row < y + 8; row += 2)
            for (int col = x - 8; col < x + 8; col += 2)
            {
                int uv = width * height + row / 2 * width + col;
                luma += data[row * width + col];
                u += data[uv];
                v += data[uv + 1];
            }
            patches[patch] = (luma / 64d, u / 64d, v / 64d);
        }
        return patches;
    }

    private async Task<int[]> ReadQuadrantsAsync(MediaComposition composition, uint width, uint height)
    {
        using var image = await composition.GetThumbnailAsync(
            TimeSpan.FromSeconds(0.5), (int)width, (int)height, VideoFramePrecision.NearestFrame).AsTask(Token);
        var decoder = await BitmapDecoder.CreateAsync(image);
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        byte[] data = pixels.DetachPixelData();
        var result = new List<int>();
        foreach (int y in new[] { (int)height / 4, (int)height * 3 / 4 })
        foreach (int x in new[] { (int)width / 4, (int)width * 3 / 4 })
        {
            int offset = (y * (int)width + x) * 4;
            int b = data[offset], g = data[offset + 1], r = data[offset + 2];
            result.Add(r > 180 && g > 180 && b > 180 ? 3 : r > g && r > b ? 0 : g > b ? 1 : 2);
            Assert.True(Math.Max(r, Math.Max(g, b)) > 180, $"Unexpected dark/letterboxed quadrant: {r},{g},{b}");
        }
        return result.ToArray();
    }

    private async Task CreateFixtureAsync(uint orientation, bool withAudio, uint? videoNominalRange = null,
        Func<double, short>? audioSample = null, VideoColorMetadata? nv12Color = null)
    {
        const int width = 192, height = 128, frames = 48;
        bool nv12 = nv12Color is not null;
        var video = VideoEncodingProperties.CreateUncompressed(
            nv12 ? MediaEncodingSubtypes.Nv12 : MediaEncodingSubtypes.Bgra8, width, height);
        nv12Color?.SetOn(video);
        byte[]? patches = nv12 ? CreateNv12Patches(width, height) : null;
        video.FrameRate.Numerator = 24;
        video.FrameRate.Denominator = 1;
        var descriptor = new VideoStreamDescriptor(video);
        var audio = new AudioStreamDescriptor(AudioEncodingProperties.CreatePcm(48_000, 1, 16));
        var stream = withAudio ? new MediaStreamSource(descriptor, audio) : new MediaStreamSource(descriptor);
        stream.BufferTime = TimeSpan.Zero;
        stream.Duration = TimeSpan.FromSeconds(2);
        stream.Starting += (_, args) => args.Request.SetActualStartPosition(TimeSpan.Zero);
        int videoIndex = 0, audioIndex = 0;
        stream.SampleRequested += (_, args) =>
        {
            bool isVideo = args.Request.StreamDescriptor is VideoStreamDescriptor;
            int frame = isVideo ? videoIndex++ : audioIndex++;
            if (frame >= frames) return;
            byte[] data = isVideo && patches is not null ? patches : new byte[isVideo ? width * height * 4 : 4000];
            if (isVideo && !nv12)
            {
                for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int quadrant = (y >= height / 2 ? 2 : 0) + (x >= width / 2 ? 1 : 0);
                    // RGB Media Foundation buffers use a bottom-up row layout.
                    int offset = ((height - 1 - y) * width + x) * 4;
                    data[offset] = quadrant is 2 or 3 ? (byte)255 : (byte)0;
                    data[offset + 1] = quadrant is 1 or 3 ? (byte)255 : (byte)0;
                    data[offset + 2] = quadrant is 0 or 3 ? (byte)255 : (byte)0;
                    data[offset + 3] = 255;
                }
            }
            else if (!isVideo)
            {
                for (int sampleIndex = 0; sampleIndex < 2000; sampleIndex++)
                {
                    double time = (frame * 2000 + sampleIndex) / 48_000d;
                    short value = audioSample?.Invoke(time) ?? (short)(4000 * Math.Sin(2 * Math.PI * 440 * time));
                    data[sampleIndex * 2] = (byte)value;
                    data[sampleIndex * 2 + 1] = (byte)(value >> 8);
                }
            }
            var sample = MediaStreamSample.CreateFromBuffer(data.AsBuffer(), TimeSpan.FromSeconds(frame / 24.0));
            sample.Duration = TimeSpan.FromSeconds(1 / 24.0);
            args.Request.Sample = sample;
        };
        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto);
        profile.Video.Width = width;
        profile.Video.Height = height;
        profile.Video.FrameRate.Numerator = 24;
        profile.Video.FrameRate.Denominator = 1;
        profile.Video.Bitrate = 1_000_000;
        profile.Video.Properties[RotationKey] = orientation;
        if (videoNominalRange is { } range)
            profile.Video.Properties[VideoNominalRangeKey] = range;
        nv12Color?.SetOn(profile.Video);
        if (!withAudio) profile.Audio = null;
        using var file = new FileStream(Source, FileMode.CreateNew, FileAccess.ReadWrite);
        using var output = file.AsRandomAccessStream();
        var prepared = await new MediaTranscoder { HardwareAccelerationEnabled = false }
            .PrepareMediaStreamSourceTranscodeAsync(stream, output, profile).AsTask(Token);
        Assert.True(prepared.CanTranscode, prepared.FailureReason.ToString());
        await prepared.TranscodeAsync().AsTask(Token);
    }

    private static byte[] CreateNv12Patches(int width, int height)
    {
        int lumaLength = width * height;
        var data = new byte[lumaLength * 3 / 2];
        (byte Y, byte U, byte V)[] colors = [(54, 98, 152), (100, 148, 103), (150, 158, 128), (185, 128, 93)];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            var (luma, u, v) = colors[(y >= height / 2 ? 2 : 0) + (x >= width / 2 ? 1 : 0)];
            data[y * width + x] = luma;
            if ((y & 1) == 0)
                data[lumaLength + y / 2 * width + x] = (x & 1) == 0 ? u : v;
        }
        return data;
    }
}
