// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Services;
using PhotoLibrarian.ViewModels;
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

    [Fact]
    public async Task FasterPlaybackRejectsIrregularFrameTimingWithoutPublishingOrChangingTheSource()
    {
        await CreateFixtureAsync(0, withAudio: false, baselineProfile: true);
        string irregular = Path.Combine(_directory, "irregular.mp4");
        CreateIrregularVideo(irregular);
        byte[] originalBytes = await File.ReadAllBytesAsync(irregular, Token);
        foreach (int speed in new[] { 150, 200 })
        {
            using var editing = await VideoEditingService.CreateAsync(irregular, new(PlaybackSpeedPercent: speed), Token);
            Assert.Equal(VideoPreviewPreparationResult.UnsupportedFastPlayback, await editing.PreparePreviewAsync(token: Token));
            Assert.Null(editing.PreviewPath);
            Assert.False(File.Exists(editing.TemporaryPreviewPath));
            await Assert.ThrowsAsync<InvalidOperationException>(() => editing.ExportAsync(Output, Token));
            Assert.False(File.Exists(Output));
        }
        using var normal = await VideoEditingService.CreateAsync(irregular, new(), Token);
        Assert.Equal(VideoPreviewPreparationResult.Ready, await normal.PreparePreviewAsync(token: Token));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(irregular, Token));
    }

    private void CreateIrregularVideo(string path)
    {
        MediaFactory.MFStartup().CheckError();
        try
        {
            using var reader = MediaFactory.MFCreateSourceReaderFromURL(Source, null);
            using var writer = MediaFactory.MFCreateSinkWriterFromURL(path, null, null);
            using var mediaType = reader.GetNativeMediaType(SourceReaderIndex.FirstVideoStream, 0);
            int outputStream = writer.AddStream(mediaType);
            writer.SetInputMediaType(outputStream, mediaType, null);
            writer.BeginWriting();
            int frame = 0;
            long offset = TimeSpan.FromMilliseconds(12).Ticks;
            while (true)
            {
                Token.ThrowIfCancellationRequested();
                using var sample = reader.ReadSample(SourceReaderIndex.FirstVideoStream, SourceReaderControlFlag.None,
                    out _, out var flags, out _);
                Assert.False(flags.HasFlag(SourceReaderFlag.Error));
                if (sample is not null)
                {
                    // Remux the encoded frames without a frame-rate converter that would hide the irregular timing.
                    long currentOffset = frame % 4 == 1 ? offset : 0;
                    long nextOffset = ++frame % 4 == 1 ? offset : 0;
                    sample.SampleTime += currentOffset;
                    sample.SampleDuration += nextOffset - currentOffset;
                    writer.WriteSample(outputStream, sample);
                }
                if (flags.HasFlag(SourceReaderFlag.EndOfStream)) break;
            }
            writer.Finalize();
        }
        finally
        {
            MediaFactory.MFShutdown().CheckError();
        }
    }

    [Theory]
    [InlineData(150, 24, 48_000, 1)]
    [InlineData(200, 24, 48_000, 1)]
    [InlineData(150, 30, 44_100, 2)]
    [InlineData(200, 30, 44_100, 2)]
    [InlineData(150, 60, 48_000, 0)]
    [InlineData(200, 60, 48_000, 0)]
    public async Task FasterPlaybackRetainsTrimmedFramesAndSynchronizesSourceAudio(
        int speed, int framesPerSecond, int audioRate, int channels)
    {
        bool withAudio = channels > 0;
        await CreateFixtureAsync(0, withAudio,
            audioSample: time => time is >= 0.6 and < 1.4 ? (short)(8_000 * Math.Sin(2 * Math.PI * 440 * time)) : (short)0,
            framesPerSecond: framesPerSecond, audioRate: audioRate, audioChannels: Math.Max(1, channels),
            frameGray: frame => (byte)(32 + 5 * (frame % 38)));
        byte[] sourceBytes = await File.ReadAllBytesAsync(Source, Token);
        using var editing = await VideoEditingService.CreateAsync(Source,
            new(TrimStart: TimeSpan.FromSeconds(0.5), TrimEnd: TimeSpan.FromSeconds(1.5), PlaybackSpeedPercent: speed), Token);
        Assert.Equal(VideoPreviewPreparationResult.Ready, await editing.PreparePreviewAsync(token: Token));
        byte[] previewBytes = await File.ReadAllBytesAsync(editing.PreviewPath!, Token);
        await editing.ExportAsync(Output, Token);
        Assert.Equal(previewBytes, await File.ReadAllBytesAsync(Output, Token));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(Source, Token));

        double targetRate = framesPerSecond * speed / 100.0;
        double expectedDuration = 100.0 / speed;
        double frameInterval = 1 / targetRate;
        var file = await StorageFile.GetFileFromPathAsync(Output);
        var profile = await MediaEncodingProfile.CreateFromFileAsync(file);
        Assert.Equal(targetRate, (double)profile.Video.FrameRate.Numerator / profile.Video.FrameRate.Denominator, 2);
        Assert.Equal(withAudio, profile.Audio is not null);
        var properties = await file.Properties.GetVideoPropertiesAsync();
        Assert.InRange(properties.Duration.TotalSeconds, expectedDuration - frameInterval, expectedDuration + frameInterval);
        using var source = new MediaFoundationFrameReader(Source, 192, 128, includeAudio: false);
        using var output = new MediaFoundationFrameReader(Output, 192, 128, includeAudio: withAudio);
        var selectedLuma = new List<byte>();
        double halfFrame = 0.5 / framesPerSecond;
        while (source.Read(video: true, Token) is { } frame)
        {
            // The fixture's encoder can offset the track by a frame. Find the actual
            // pictures nearest the trim handles using the decoded presentation timeline.
            double time = TimeSpan.FromTicks(frame.Timestamp).TotalSeconds;
            if (time >= 0.5 - halfFrame && time < 1.5 - halfFrame) selectedLuma.Add(frame.Data[0]);
        }
        Assert.Equal(framesPerSecond, selectedLuma.Count);
        for (int i = 0; i < selectedLuma.Count; i++)
        {
            var edited = Assert.IsType<DecodedSample>(output.Read(video: true, Token));
            Assert.InRange(edited.Data[0], selectedLuma[i] - 3, selectedLuma[i] + 3);
            Assert.InRange(TimeSpan.FromTicks(edited.Timestamp).TotalSeconds,
                i * frameInterval - 0.002, i * frameInterval + 0.002);
        }
        Assert.Null(output.Read(video: true, Token));
        if (!withAudio) return;

        Assert.Equal((uint)channels, output.AudioChannels);
        var samples = new List<short>();
        long audioStart = long.MinValue, audioEnd = 0;
        while (output.Read(video: false, Token) is { } packet)
        {
            if (audioStart == long.MinValue) audioStart = packet.Timestamp;
            audioEnd = packet.Timestamp + packet.Duration;
            for (int offset = 0; offset < packet.Data.Length; offset += channels * sizeof(short))
                samples.Add(BitConverter.ToInt16(packet.Data, offset));
        }
        const double aacTolerance = 0.035;
        Assert.InRange(TimeSpan.FromTicks(audioStart).TotalSeconds, -aacTolerance, aacTolerance);
        Assert.InRange(TimeSpan.FromTicks(audioEnd).TotalSeconds,
            expectedDuration - aacTolerance, expectedDuration + aacTolerance);
        Assert.InRange(samples.Count / (double)output.AudioRate,
            expectedDuration - aacTolerance, expectedDuration + aacTolerance);
        int toneStart = samples.FindIndex(value => Math.Abs((int)value) > 1_500);
        int toneEnd = samples.FindLastIndex(value => Math.Abs((int)value) > 1_500);
        Assert.InRange(toneStart / (double)output.AudioRate + TimeSpan.FromTicks(audioStart).TotalSeconds,
            expectedDuration * 0.1 - aacTolerance, expectedDuration * 0.1 + aacTolerance);
        Assert.InRange(toneEnd / (double)output.AudioRate + TimeSpan.FromTicks(audioStart).TotalSeconds,
            expectedDuration * 0.9 - aacTolerance, expectedDuration * 0.9 + aacTolerance);
        int first = (int)(expectedDuration * 0.25 * output.AudioRate);
        int last = (int)(expectedDuration * 0.75 * output.AudioRate);
        int crossings = 0;
        for (int i = first + 1; i < last; i++)
            if (samples[i - 1] <= 0 && samples[i] > 0) crossings++;
        double expectedPitch = 440 * speed / 100.0;
        Assert.InRange(crossings / ((last - first) / (double)output.AudioRate), expectedPitch - 10, expectedPitch + 10);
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
    public async Task KeepThenDiscardRotatedPreviewReopensTheOriginalFromTheGrid()
    {
        await CreateFixtureAsync(0, withAudio: false);
        await using var library = await StabilizedVideoLibraryTests.LibraryFixture.CreateAsync();
        var main = library.Main;
        string path = Path.Combine(library.Photos, "original.mp4");
        File.Move(Source, path);
        byte[] original = await File.ReadAllBytesAsync(path, Token);
        await main.IndexDerivativeAsync(path);
        await main.ImageGrid.FilterByFolderAsync(library.Photos);
        var entry = Assert.Single(main.ImageGrid.Images).Entry;
        var viewer = main.ImageViewer;
        viewer.OpenImage(entry, main.ImageGrid.GetViewerImages());
        using var editing = await VideoEditingService.CreateAsync(path, new(ClockwiseQuarterTurns: 3), Token);
        var decision = PendingEditDecision.Cancel;
        var edit = viewer.VideoEdit = new VideoEditSession(path, ready =>
        {
            Assert.True(ready);
            return Task.FromResult(decision);
        }, () =>
        {
            editing.Dispose();
            viewer.VideoEdit = null;
            return Task.CompletedTask;
        }, () => throw new InvalidOperationException("No export requested."));
        int revision = edit.ChangeOptions(hasChanges: true);
        Assert.Equal(VideoPreviewPreparationResult.Ready, await editing.PreparePreviewAsync(token: Token));
        string preview = Assert.IsType<string>(editing.PreviewPath);
        var prepared = await StorageFile.GetFileFromPathAsync(preview);
        Assert.Equal(270u, (uint)(await prepared.Properties.GetVideoPropertiesAsync()).Orientation);
        Assert.True(edit.AcceptPreview(revision));

        viewer.CloseCommand.Execute(null);
        await main.Search.SubmitAsync("no-matches");
        Assert.True(File.Exists(preview));
        Assert.Same(edit, viewer.VideoEdit);
        Assert.Equal(path, viewer.VideoPath);
        Assert.Same(entry, Assert.Single(main.ImageGrid.Images).Entry);

        decision = PendingEditDecision.Discard;
        Assert.True(await viewer.TryCloseAsync());
        Assert.False(File.Exists(preview));
        Assert.Equal([path], Directory.GetFiles(library.Photos, "*.mp4"));
        Assert.Same(entry, main.ImageGrid.SelectedImage?.Entry);
        var thumbnail = await RecipeThumbnailService.GetThumbnailForEntryAsync(entry, 180, true, Token);
        Assert.NotNull(thumbnail.PixelData);
        Assert.True(thumbnail.PixelData.Value.Width > thumbnail.PixelData.Value.Height);
        main.ImageGrid.OpenViewerCommand.Execute(null);
        Assert.Null(viewer.VideoEdit);
        Assert.Equal(path, viewer.VideoPath);
        Assert.Equal(original, await File.ReadAllBytesAsync(viewer.VideoPath!, Token));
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
    [InlineData(".wav", 3.0, 44_100, 2, 150, true, false, 50)]
    [InlineData(".mp3", 0.25, 44_100, 2, 200, false, false, 100)]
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
            Assert.Equal(playbackSpeed > 100 ? 24 : (int)Math.Round(24 * duration), frames);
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

    [Theory]
    [InlineData(75, false)]
    [InlineData(150, true)]
    [InlineData(200, false)]
    public async Task SoundtrackMixKeepsBothClocksAndTheOriginalOutlastsShortMusic(int speed, bool mp3)
    {
        const int originalPitch = 425;
        await CreateFixtureAsync(0, withAudio: true, audioRate: speed > 100 ? 48_000 : 44_100,
            audioChannels: mp3 ? 1 : 2, audioSample: time =>
                time is >= 0.72 and < 1.46 ? (short)(8_000 * Math.Sin(2 * Math.PI * originalPitch * time)) : (short)0);
        double duration = 100d / speed;
        string wave = CreateSoundtrackWave(duration * 0.52, speed > 100 ? 44_100 : 48_000, mp3 ? 2 : 1);
        string music = mp3 ? await CreateSoundtrackMp3Async(wave) : wave;
        byte[] sourceBytes = await File.ReadAllBytesAsync(Source, Token);
        byte[] musicBytes = await File.ReadAllBytesAsync(music, Token);
        // Opting in overrides the pending Remove audio choice while music is selected.
        var options = new VideoEditOptions(RemoveAudio: true, TrimStart: TimeSpan.FromSeconds(0.5),
            TrimEnd: TimeSpan.FromSeconds(1.5), PlaybackSpeedPercent: speed, SoundtrackPath: music,
            AudioVolumePercent: 80) { OriginalAudioMixPercent = 25 };
        using var editing = await VideoEditingService.CreateAsync(Source, options, Token);

        Assert.Equal(VideoPreviewPreparationResult.Ready, await editing.PreparePreviewAsync(token: Token));
        byte[] prepared = await File.ReadAllBytesAsync(editing.PreviewPath!, Token);
        await editing.ExportAsync(Output, Token);
        Assert.Equal(prepared, await File.ReadAllBytesAsync(Output, Token));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(Source, Token));
        Assert.Equal(musicBytes, await File.ReadAllBytesAsync(music, Token));
        var file = await StorageFile.GetFileFromPathAsync(Output);
        var properties = await file.Properties.GetVideoPropertiesAsync();
        Assert.InRange(properties.Duration.TotalSeconds, duration - 0.065, duration + 0.065);
        var pcm = ReadSoundtrackPcm(Output, expectedChannels: 2);
        Assert.InRange(pcm[0].Time, -0.03, 0.03);
        Assert.InRange(pcm[^1].Time, duration - 0.06, duration + 0.06);

        double retimedPitch = originalPitch * speed / 100d;
        Assert.InRange(TonePeak(pcm, retimedPitch, 0.04 * duration, 0.16 * duration), 0, 360);
        Assert.InRange(TonePeak(pcm, 730, 0.04 * duration, 0.18 * duration), 2_900, 4_250);
        Assert.InRange(TonePeak(pcm, 730, 0.30 * duration, 0.47 * duration), 2_900, 4_250);
        Assert.InRange(TonePeak(pcm, retimedPitch, 0.30 * duration, 0.47 * duration), 1_150, 2_050);
        Assert.InRange(TonePeak(pcm, 730, 0.72 * duration, 0.90 * duration), 0, 220);
        Assert.InRange(TonePeak(pcm, retimedPitch, 0.72 * duration, 0.90 * duration), 1_250, 1_950);
    }

    [Fact]
    public async Task SoundtrackMixWithoutASourceTrackKeepsMusicAtFullLevel()
    {
        await CreateFixtureAsync(0, withAudio: false);
        string music = CreateSoundtrackWave(3, 48_000, 1);
        using var editing = await VideoEditingService.CreateAsync(Source,
            new(SoundtrackPath: music, ReduceWindNoise: true, EnhanceSpeech: true)
            { OriginalAudioMixPercent = 100 }, Token);

        Assert.Equal(VideoPreviewPreparationResult.Ready, await editing.PreparePreviewAsync(token: Token));
        var pcm = ReadSoundtrackPcm(editing.PreviewPath!, expectedChannels: 1);
        Assert.InRange(TonePeak(pcm, 730, 0.05, 0.3), 5_200, 6_800);
        Assert.InRange(TonePeak(pcm, 730, 1.65, 1.9), 5_200, 6_800);
    }

    [Fact]
    public async Task CleanupInAMixAttenuatesOriginalWindWithoutChangingMusicLevel()
    {
        await CreateFixtureAsync(0, withAudio: true, audioSample: time =>
            (short)(5_500 * Math.Sin(2 * Math.PI * 45 * time) + 4_000 * Math.Sin(2 * Math.PI * 440 * time)));
        string music = CreateSoundtrackWave(3, 48_000, 1);
        var options = new VideoEditOptions(SoundtrackPath: music) { OriginalAudioMixPercent = 50 };
        using var original = await VideoEditingService.CreateAsync(Source, options, Token);
        using var cleaned = await VideoEditingService.CreateAsync(Source, options with { ReduceWindNoise = true }, Token);
        Assert.Equal(VideoPreviewPreparationResult.Ready, await original.PreparePreviewAsync(token: Token));
        Assert.Equal(VideoPreviewPreparationResult.Ready, await cleaned.PreparePreviewAsync(token: Token));

        var before = ReadSoundtrackPcm(original.PreviewPath!, expectedChannels: 1);
        var after = ReadSoundtrackPcm(cleaned.PreviewPath!, expectedChannels: 1);
        double Ratio(double frequency) => TonePeak(after, frequency, 0.6, 1.7) / TonePeak(before, frequency, 0.6, 1.7);
        Assert.InRange(Ratio(45), 0, 0.4);
        Assert.InRange(Ratio(440), 0.85, 1.15);
        Assert.InRange(Ratio(730), 0.95, 1.05);
    }

    [Fact]
    public void SoundtrackMixPreservesStereoAndHeadroomAcrossSourceGaps()
    {
        short[] original = [short.MaxValue, short.MinValue, short.MinValue, short.MaxValue];
        short[] music = [0, short.MaxValue, short.MinValue, 0];
        var source = new DecodedSample(PcmBytes(original), TimeSpan.TicksPerMillisecond, 2 * TimeSpan.TicksPerMillisecond);
        using var mixer = new VideoSoundtrackMixer([source], 1_000, 2, 0, 100, 1_000, 1, 2, 50, Token);
        var mixed = mixer.Mix(new DecodedSample(PcmBytes(music), 0, 4 * TimeSpan.TicksPerMillisecond));
        var pcm = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(mixed.Data.AsSpan());
        Assert.Equal(new short[] { 0, 0, short.MaxValue, 0, short.MinValue, 0, 0, 0 }, pcm.ToArray());

        static byte[] PcmBytes(short[] samples) =>
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
    }

    [Fact]
    public void SoundtrackMixFiltersAliasingWhenDoublingSourceSpeed()
    {
        const int sourceRate = 48_000;
        const int outputRate = 44_100;
        var source = new byte[sourceRate / 10 * sizeof(short)];
        var input = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(source.AsSpan());
        for (int i = 0; i < input.Length; i++)
        {
            double time = i / (double)sourceRate;
            input[i] = (short)(6_000 * (Math.Sin(2 * Math.PI * 1_000 * time) + Math.Sin(2 * Math.PI * 15_000 * time)));
        }
        var packet = new DecodedSample(source, 0, TimeSpan.TicksPerSecond / 10);
        using var mixer = new VideoSoundtrackMixer([packet], sourceRate, 1, 0, 200, outputRate, 1, 1, 100, Token);
        var result = mixer.Mix(new DecodedSample(new byte[outputRate / 20 * sizeof(short)], 0,
            TimeSpan.TicksPerSecond / 20));
        var pcm = new List<(double Time, short Sample)>();
        for (int i = 0; i < result.Data.Length / sizeof(short); i++)
            pcm.Add((i / (double)outputRate, BitConverter.ToInt16(result.Data, i * sizeof(short))));
        Assert.InRange(TonePeak(pcm, 2_000, 0.01, 0.04), 5_800, 6_200);
        Assert.InRange(TonePeak(pcm, 14_100, 0.01, 0.04), 0, 200);
    }

    private List<(double Time, short Sample)> ReadSoundtrackPcm(string path, uint expectedChannels)
    {
        using var reader = new MediaFoundationFrameReader(path, 192, 128, includeAudio: true);
        Assert.Equal(expectedChannels, reader.AudioChannels);
        int blockSize = checked((int)reader.AudioChannels * sizeof(short));
        var pcm = new List<(double Time, short Sample)>();
        while (reader.Read(video: false, Token) is { } packet)
        {
            for (int frame = 0; frame < packet.Data.Length / blockSize; frame++)
            {
                double time = packet.Timestamp / (double)TimeSpan.TicksPerSecond + frame / (double)reader.AudioRate;
                pcm.Add((time, BitConverter.ToInt16(packet.Data, frame * blockSize)));
            }
        }
        Assert.NotEmpty(pcm);
        return pcm;
    }

    private static double TonePeak(List<(double Time, short Sample)> pcm, double frequency, double start, double end)
    {
        double cos = 0, sin = 0;
        int count = 0;
        foreach (var (time, sample) in pcm)
        {
            if (time < start || time >= end) continue;
            double phase = time * 2 * Math.PI * frequency;
            cos += sample * Math.Cos(phase);
            sin += sample * Math.Sin(phase);
            count++;
        }
        Assert.True(count > 0);
        return 2 * Math.Sqrt(cos * cos + sin * sin) / count;
    }

    [Fact]
    public async Task UnsupportedSoundtrackDoesNotFallBackToOriginalAudio()
    {
        await CreateFixtureAsync(0, withAudio: true);
        string music = CreateSoundtrackWave(1, 32_000, 1);
        using var editing = await VideoEditingService.CreateAsync(Source,
            new(SoundtrackPath: music, AudioVolumePercent: 50) { OriginalAudioMixPercent = 50 }, Token);

        Assert.Equal(VideoPreviewPreparationResult.UnsupportedSoundtrack,
            await editing.PreparePreviewAsync(token: Token));
        Assert.Null(editing.PreviewPath);
        Assert.False(File.Exists(editing.TemporaryPreviewPath));
        await Assert.ThrowsAsync<InvalidOperationException>(() => editing.ExportAsync(Output, Token));
        Assert.False(File.Exists(Output));
    }

    [Theory]
    [InlineData("moved")]
    [InlineData("deleted")]
    [InlineData("locked")]
    public async Task UnavailableSoundtrackDoesNotPublishPreviewAndCanRetry(string failure)
    {
        await CreateFixtureAsync(0, withAudio: true);
        string music = CreateSoundtrackWave(1, 48_000, 2);
        byte[] sourceBefore = await File.ReadAllBytesAsync(Source, Token);
        byte[] musicBefore = await File.ReadAllBytesAsync(music, Token);
        using var editing = await VideoEditingService.CreateAsync(Source,
            new(SoundtrackPath: music) { OriginalAudioMixPercent = 50 }, Token);

        string moved = Path.Combine(_directory, "moved.wav");
        if (failure == "moved") File.Move(music, moved);
        if (failure == "deleted") File.Delete(music);
        using (failure == "locked" ? File.Open(music, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            Assert.Equal(VideoPreviewPreparationResult.SoundtrackUnavailable,
                await editing.PreparePreviewAsync(token: Token));
            Assert.Null(editing.PreviewPath);
            Assert.False(File.Exists(editing.TemporaryPreviewPath));
            await Assert.ThrowsAsync<InvalidOperationException>(() => editing.ExportAsync(Output, Token));
            Assert.False(File.Exists(Output));
            Assert.False(File.Exists(Path.ChangeExtension(Output, ".xmp")));
            AssertNoTemporaryFiles();
        }

        if (failure == "moved") File.Move(moved, music);
        if (failure == "deleted") await File.WriteAllBytesAsync(music, musicBefore, Token);
        Assert.Equal(VideoPreviewPreparationResult.Ready, await editing.PreparePreviewAsync(token: Token));
        var preview = await StorageFile.GetFileFromPathAsync(editing.PreviewPath!);
        var profile = await MediaEncodingProfile.CreateFromFileAsync(preview);
        Assert.Equal(2u, profile.Audio?.ChannelCount);
        byte[] previewBytes = await File.ReadAllBytesAsync(editing.PreviewPath!, Token);
        await editing.ExportAsync(Output, Token);
        Assert.Equal(previewBytes, await File.ReadAllBytesAsync(Output, Token));
        Assert.Equal(sourceBefore, await File.ReadAllBytesAsync(Source, Token));
        Assert.Equal(musicBefore, await File.ReadAllBytesAsync(music, Token));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task LockedSourceVideoIsNotAnUnavailableSoundtrack()
    {
        await CreateFixtureAsync(0, withAudio: true);
        string music = CreateSoundtrackWave(1, 48_000, 1);
        using var editing = await VideoEditingService.CreateAsync(Source, new(SoundtrackPath: music), Token);
        using var sourceLock = File.Open(Source, FileMode.Open, FileAccess.Read, FileShare.None);

        await Assert.ThrowsAnyAsync<IOException>(() => editing.PreparePreviewAsync(token: Token));
        Assert.Null(editing.PreviewPath);
        Assert.False(File.Exists(editing.TemporaryPreviewPath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(50)]
    public async Task CanceledSoundtrackPreparationLeavesNeitherPreviewNorChangesAndCanRetry(int? mixPercent)
    {
        await CreateFixtureAsync(0, withAudio: true);
        string music = CreateSoundtrackWave(0.6, 48_000, 1);
        byte[] sourceBefore = await File.ReadAllBytesAsync(Source, Token);
        byte[] musicBefore = await File.ReadAllBytesAsync(music, Token);
        using var editing = await VideoEditingService.CreateAsync(Source,
            new(SoundtrackPath: music, AudioVolumePercent: 50) { OriginalAudioMixPercent = mixPercent }, Token);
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
    [InlineData(1u, 1u, 2u, 100)]
    [InlineData(2u, 2u, 5u, 150)]
    public async Task SepiaWarmsPreparedVideoWithoutChangingLumaAudioOrTiming(
        uint range, uint matrix, uint primaries, int saturation)
    {
        var color = new VideoColorMetadata(range, matrix, primaries, Transfer: 5, ChromaSiting: 0);
        await CreateFixtureAsync(0, withAudio: true, nv12Color: color);
        Assert.True(color.IsPreservedIn(VideoColorMetadata.ReadEncoded(Source)));
        byte[] source = await File.ReadAllBytesAsync(Source, Token);
        var options = new VideoEditOptions(Brightness: 7, Contrast: 112, Stabilization: StabilizationOptions.Default,
            TrimStart: TimeSpan.FromSeconds(0.25), TrimEnd: TimeSpan.FromSeconds(1.75), PlaybackSpeedPercent: 75);
        using var baseline = await VideoEditingService.CreateAsync(Source, options, Token);
        using var sepia = await VideoEditingService.CreateAsync(Source,
            options with { Sepia = true, SaturationPercent = saturation }, Token);
        Assert.Equal(VideoPreviewPreparationResult.Ready, await baseline.PreparePreviewAsync(token: Token));
        Assert.Equal(VideoPreviewPreparationResult.Ready, await sepia.PreparePreviewAsync(token: Token));
        string previewPath = Assert.IsType<string>(sepia.PreviewPath);
        byte[] preview = await File.ReadAllBytesAsync(previewPath, Token);
        await sepia.ExportAsync(Output, Token);
        Assert.Equal(preview, await File.ReadAllBytesAsync(Output, Token));
        Assert.Equal(source, await File.ReadAllBytesAsync(Source, Token));
        var encodedColor = VideoColorMetadata.ReadEncoded(Output);
        Assert.True(color.IsPreservedIn(encodedColor));

        var sourcePatches = ReadColorPatches(Source);
        var neutralPatches = ReadColorPatches(baseline.PreviewPath!);
        var sepiaPatches = ReadColorPatches(previewPath);
        for (int i = 0; i < sepiaPatches.Length; i++)
        {
            Assert.InRange(Math.Abs(sourcePatches[i].U - neutralPatches[i].U), 0, 4);
            Assert.InRange(Math.Abs(sourcePatches[i].V - neutralPatches[i].V), 0, 4);
            Assert.InRange(Math.Abs(sepiaPatches[i].Y - neutralPatches[i].Y), 0, 3);
            double luma = range == 1 ? neutralPatches[i].Y / 255 : (neutralPatches[i].Y - 16) / 219;
            double strength = 2 * Math.Min(luma, 1 - luma) * saturation / 100;
            Assert.InRange(Math.Abs(sepiaPatches[i].U - (128 - (range == 1 ? 36 : 32) * strength)), 0, 4);
            Assert.InRange(Math.Abs(sepiaPatches[i].V - (128 + (range == 1 ? 27 : 24) * strength)), 0, 4);
            var (red, green, blue) = ToSdrRgb(sepiaPatches[i], encodedColor.Range, encodedColor.Matrix);
            Assert.InRange(red - green, 0.04, 0.35);
            Assert.InRange(green - blue, 0.04, 0.40);
        }

        var baselineTiming = ReadTiming(baseline.PreviewPath!);
        var editedTiming = ReadTiming(Output);
        Assert.NotEmpty(editedTiming.Video);
        Assert.Equal(baselineTiming.Video, editedTiming.Video);
        Assert.Equal(baselineTiming.Audio, editedTiming.Audio);
        Assert.InRange(editedTiming.AudioLevel / baselineTiming.AudioLevel, 0.98, 1.02);
        var (videoStart, videoDuration) = editedTiming.Video[^1];
        var (audioStart, audioDuration, _) = editedTiming.Audio[^1];
        long videoEnd = videoStart + videoDuration;
        Assert.InRange(TimeSpan.FromTicks(videoEnd).TotalSeconds, 1.95, 2.05);
        Assert.InRange(Math.Abs(audioStart + audioDuration - videoEnd), 0, TimeSpan.FromMilliseconds(65).Ticks);

        if (saturation == 100)
        {
            using var monochrome = await VideoEditingService.CreateAsync(Source,
                options with { Sepia = true, SaturationPercent = 0 }, Token);
            Assert.Equal(VideoPreviewPreparationResult.Ready, await monochrome.PreparePreviewAsync(token: Token));
            Assert.All(ReadColorPatches(monochrome.PreviewPath!), patch =>
            {
                Assert.InRange(patch.U, 125, 131);
                Assert.InRange(patch.V, 125, 131);
            });
        }

        (List<(long Timestamp, long Duration)> Video, List<(long Timestamp, long Duration, int Bytes)> Audio,
            double AudioLevel) ReadTiming(string path)
        {
            using var reader = new MediaFoundationFrameReader(path, 192, 128, includeAudio: true);
            var video = new List<(long, long)>();
            while (reader.Read(video: true, Token) is { } frame)
                video.Add((frame.Timestamp, frame.Duration));
            var audio = new List<(long, long, int)>();
            var samples = new List<short>();
            while (reader.Read(video: false, Token) is { } packet)
            {
                audio.Add((packet.Timestamp, packet.Duration, packet.Data.Length));
                for (int offset = 0; offset < packet.Data.Length; offset += sizeof(short))
                    samples.Add(BitConverter.ToInt16(packet.Data, offset));
            }
            Assert.NotEmpty(samples);
            return (video, audio, Rms(samples));
        }
    }

    [Theory]
    [InlineData(1u, 1u)]
    [InlineData(1u, 2u)]
    [InlineData(1u, 3u)]
    [InlineData(2u, 1u)]
    [InlineData(2u, 2u)]
    [InlineData(2u, 3u)]
    public void Nv12SepiaUsesLumaForWarmMidtonesAndProtectsBlackWhiteAndEdges(uint range, uint matrix)
    {
        byte black = range == 1 ? (byte)0 : (byte)16;
        byte white = range == 1 ? (byte)255 : (byte)235;
        byte middle = (byte)((black + white) / 2);
        byte[] luma = [black, black, middle, middle, white, white, middle, middle,
                       black, black, middle, middle, white, white, black, white];
        byte[] first = [.. luma, 150, 128, 40, 180, 90, 150, 130, 131];
        byte[] second = [.. luma, 50, 230, 200, 30, 104, 151, 92, 83];
        VideoToneAdjustment.ApplySepiaNv12(first, 8, 2, range, Token);
        VideoToneAdjustment.ApplySepiaNv12(second, 8, 2, range, Token);
        Assert.Equal(luma, first[..luma.Length]);
        Assert.Equal(first, second);
        var (red, green, blue) = ToSdrRgb((middle, first[18], first[19]), range, matrix);
        Assert.InRange(red, 0.63, 0.70);
        Assert.InRange(green, 0.44, 0.51);
        Assert.InRange(blue, 0.22, 0.27);
        Assert.Equal<byte>([128, 128], first[16..18]);
        Assert.Equal<byte>([128, 128, 128, 128], first[20..]);
    }

    private static (double R, double G, double B) ToSdrRgb((double Y, double U, double V) patch,
        uint range, uint matrix)
    {
        (double kr, double kb) = matrix switch
        {
            1 => (0.2126, 0.0722),
            2 => (0.299, 0.114),
            3 => (0.212, 0.087),
            _ => throw new ArgumentOutOfRangeException(nameof(matrix))
        };
        double luma = range == 1 ? patch.Y / 255 : (patch.Y - 16) / 219;
        double chromaSpan = range == 1 ? 255 : 224;
        double red = luma + 2 * (1 - kr) * (patch.V - 128) / chromaSpan;
        double blue = luma + 2 * (1 - kb) * (patch.U - 128) / chromaSpan;
        return (red, (luma - kr * red - kb * blue) / (1 - kr - kb), blue);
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
    public async Task UnsupportedColorLeavesNoPreparedCopyAndDoesNotBlockNeutralEdits()
    {
        var wideGamut = new VideoColorMetadata(Range: 2, Matrix: 4, Primaries: 9, Transfer: 5, ChromaSiting: 0);
        await CreateFixtureAsync(0, withAudio: false, nv12Color: wideGamut);
        Assert.True(wideGamut.IsPreservedIn(VideoColorMetadata.ReadEncoded(Source)));

        using var active = await VideoEditingService.CreateAsync(Source, new(SaturationPercent: 0), Token);
        Assert.Equal(VideoPreviewPreparationResult.UnsupportedSaturationColor, await active.PreparePreviewAsync(token: Token));
        Assert.Null(active.PreviewPath);
        Assert.False(File.Exists(active.TemporaryPreviewPath));

        using var sepia = await VideoEditingService.CreateAsync(Source, new() { Sepia = true }, Token);
        Assert.Equal(VideoPreviewPreparationResult.UnsupportedSepiaColor, await sepia.PreparePreviewAsync(token: Token));
        Assert.Null(sepia.PreviewPath);
        Assert.False(File.Exists(sepia.TemporaryPreviewPath));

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
                PlaybackSpeedPercent: 200, SaturationPercent: 125) { Sepia = true }, Token);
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
        byte[] preview = await File.ReadAllBytesAsync(editing.PreviewPath!, Token);
        await editing.ExportAsync(Output, Token);
        Assert.Equal(preview, await File.ReadAllBytesAsync(Output, Token));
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
        string music = CreateSoundtrackWave(1, 48_000, 1);
        using var editing = await VideoEditingService.CreateAsync(Source, new(1, SoundtrackPath: music), Token);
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
        Func<double, short>? audioSample = null, VideoColorMetadata? nv12Color = null,
        int framesPerSecond = 24, int audioRate = 48_000, int audioChannels = 1, Func<int, byte>? frameGray = null,
        bool baselineProfile = false)
    {
        const int width = 192, height = 128;
        int frames = 2 * framesPerSecond;
        bool nv12 = nv12Color is not null;
        var video = VideoEncodingProperties.CreateUncompressed(
            nv12 ? MediaEncodingSubtypes.Nv12 : MediaEncodingSubtypes.Bgra8, width, height);
        nv12Color?.SetOn(video);
        byte[]? patches = nv12 ? CreateNv12Patches(width, height) : null;
        video.FrameRate.Numerator = (uint)framesPerSecond;
        video.FrameRate.Denominator = 1;
        var descriptor = new VideoStreamDescriptor(video);
        var audio = new AudioStreamDescriptor(AudioEncodingProperties.CreatePcm((uint)audioRate, (uint)audioChannels, 16));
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
            int firstAudioSample = frame * audioRate / framesPerSecond;
            int audioSamples = (frame + 1) * audioRate / framesPerSecond - firstAudioSample;
            byte[] data = isVideo && patches is not null ? patches :
                new byte[isVideo ? width * height * 4 : audioSamples * audioChannels * sizeof(short)];
            if (isVideo && !nv12)
            {
                byte? gray = frameGray?.Invoke(frame);
                for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int quadrant = (y >= height / 2 ? 2 : 0) + (x >= width / 2 ? 1 : 0);
                    // RGB Media Foundation buffers use a bottom-up row layout.
                    int offset = ((height - 1 - y) * width + x) * 4;
                    data[offset] = gray ?? (quadrant is 2 or 3 ? (byte)255 : (byte)0);
                    data[offset + 1] = gray ?? (quadrant is 1 or 3 ? (byte)255 : (byte)0);
                    data[offset + 2] = gray ?? (quadrant is 0 or 3 ? (byte)255 : (byte)0);
                    data[offset + 3] = 255;
                }
            }
            else if (!isVideo)
            {
                for (int sampleIndex = 0; sampleIndex < audioSamples; sampleIndex++)
                {
                    double time = (firstAudioSample + sampleIndex) / (double)audioRate;
                    short value = audioSample?.Invoke(time) ?? (short)(4000 * Math.Sin(2 * Math.PI * 440 * time));
                    for (int channel = 0; channel < audioChannels; channel++)
                    {
                        int offset = (sampleIndex * audioChannels + channel) * sizeof(short);
                        data[offset] = (byte)value;
                        data[offset + 1] = (byte)(value >> 8);
                    }
                }
            }
            var sample = MediaStreamSample.CreateFromBuffer(data.AsBuffer(), TimeSpan.FromSeconds(frame / (double)framesPerSecond));
            sample.Duration = TimeSpan.FromSeconds(1.0 / framesPerSecond);
            args.Request.Sample = sample;
        };
        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto);
        profile.Video.Width = width;
        profile.Video.Height = height;
        profile.Video.FrameRate.Numerator = (uint)framesPerSecond;
        profile.Video.FrameRate.Denominator = 1;
        profile.Video.Bitrate = 1_000_000;
        if (baselineProfile) profile.Video.ProfileId = H264ProfileIds.Baseline;
        profile.Video.Properties[RotationKey] = orientation;
        if (videoNominalRange is { } range)
            profile.Video.Properties[VideoNominalRangeKey] = range;
        nv12Color?.SetOn(profile.Video);
        profile.Audio = withAudio ? AudioEncodingProperties.CreateAac((uint)audioRate, (uint)audioChannels, 128_000) : null;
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
