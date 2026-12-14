// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Runtime.InteropServices.WindowsRuntime;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Services;
using Vortice.MediaFoundation;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.Media.Transcoding;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class VideoFrameExportTests : IDisposable
{
    private const int Width = 192, Height = 128;
    private static readonly Guid RotationKey = new("C380465D-2271-428C-9B83-ECEA3B4A85C1");
    private readonly string _directory = Directory.CreateTempSubdirectory("PhotoLibrarian-frame-").FullName;
    private string Source => Path.Combine(_directory, "sequence.mp4");
    private CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task ExportsExactPresentationFramesAtNonsequentialPositionsWithoutOverwriting()
    {
        await CreateFixtureAsync();
        byte[] original = File.ReadAllBytes(Source);
        var firstPath = Path.Combine(_directory, "sequence - Frame.png");
        File.WriteAllText(firstPath, "leave this alone");
        TimeSpan lastFrame = TimeSpan.FromMilliseconds(2750);
        var cases = new (TimeSpan Position, int Channel, bool LastFrame)[]
        {
            (TimeSpan.FromMilliseconds(1500), 1, false),
            (TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1), 2, false),
            (TimeSpan.FromSeconds(2), 0, false),
            (TimeSpan.FromSeconds(1), 1, false),
            (TimeSpan.FromSeconds(3), 0, true),
            (TimeSpan.Zero, 2, false),
            (lastFrame - TimeSpan.FromTicks(1), 0, false),
            (lastFrame, 0, true)
        };
        var savedPaths = new HashSet<string>();
        foreach (var (position, channel, isLast) in cases)
        {
            var result = await SaveAsync(position);
            Assert.Equal(VideoFrameExportStatus.Saved, result.Status);
            Assert.True(savedPaths.Add(result.FilePath!));
            var (width, height, pixels) = await ReadPngAsync(result.FilePath!);
            Assert.Equal((Width, Height), (width, height));
            AssertColorAt(pixels, width, width / 2, height / 2, channel);
            int lastMarker = ((height * 7 / 8) * width + width * 7 / 8) * 4;
            bool hasLastMarker = pixels[lastMarker] > 220 &&
                pixels[lastMarker + 1] > 220 && pixels[lastMarker + 2] > 220;
            Assert.Equal(isLast, hasLastMarker);
        }

        Assert.Equal("leave this alone", File.ReadAllText(firstPath));
        Assert.Equal(original, File.ReadAllBytes(Source));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void UnsettledPositionCannotBecomeEligibleThroughAnUnrelatedPauseEvent()
    {
        var tracking = new VideoFramePlaybackState();
        var state = MediaPlaybackState.Paused;
        var position = TimeSpan.Zero;
        void Observe(VideoFramePlaybackEvent signal) => tracking.Observe(signal, () => (state, position));
        Observe(VideoFramePlaybackEvent.Opened);
        Assert.True(tracking.TryGetRevision(state, position, out long beforeSeek));

        position = TimeSpan.FromSeconds(1);
        Assert.False(tracking.TryGetRevision(state, position, out _));
        Observe(VideoFramePlaybackEvent.PositionChanged);
        Observe(VideoFramePlaybackEvent.StateChanged);
        Assert.False(tracking.TryGetRevision(state, position, out _));

        Observe(VideoFramePlaybackEvent.SeekCompleted);
        Assert.True(tracking.TryGetRevision(state, position, out long afterSeek));
        Assert.NotEqual(beforeSeek, afterSeek);
        Observe(VideoFramePlaybackEvent.SeekStarted);
        Assert.False(tracking.TryGetRevision(state, position, out _));
    }

    [Fact]
    public void MediaEndedAfterSeekCompletionKeepsFinalFrameEligible()
    {
        var tracking = new VideoFramePlaybackState();
        var end = TimeSpan.FromSeconds(3);
        tracking.Observe(VideoFramePlaybackEvent.Opened, () => (MediaPlaybackState.Paused, TimeSpan.Zero));
        tracking.Observe(VideoFramePlaybackEvent.PositionChanged, () => (MediaPlaybackState.Paused, end));
        tracking.Observe(VideoFramePlaybackEvent.SeekCompleted, () => (MediaPlaybackState.Paused, end));
        Assert.True(tracking.TryGetRevision(MediaPlaybackState.Paused, end, out long revision));

        tracking.Observe(VideoFramePlaybackEvent.Ended, () => (MediaPlaybackState.Paused, end), end);

        Assert.True(tracking.TryGetRevision(MediaPlaybackState.Paused, end, out long afterEnd));
        Assert.Equal(revision, afterEnd);
    }

    [Fact]
    public void PausingPlaybackMakesTheCurrentPositionEligible()
    {
        var tracking = new VideoFramePlaybackState();
        var position = TimeSpan.FromSeconds(1.5);
        tracking.Observe(VideoFramePlaybackEvent.Opened, () => (MediaPlaybackState.Playing, TimeSpan.Zero));
        Assert.False(tracking.TryGetRevision(MediaPlaybackState.Playing, position, out _));

        tracking.Observe(VideoFramePlaybackEvent.StateChanged, () => (MediaPlaybackState.Paused, position));

        Assert.True(tracking.TryGetRevision(MediaPlaybackState.Paused, position, out _));
    }

    [Theory]
    [InlineData(90, 1, 1, Height, Width)]
    [InlineData(270, 1, 1, Height, Width)]
    [InlineData(180, 1, 2, Width, Height * 2)]
    public async Task BakesDisplayRotationAndPixelAspectWithoutViewportScaling(
        uint rotation, uint aspectX, uint aspectY, int expectedWidth, int expectedHeight)
    {
        await CreateFixtureAsync(rotation, aspectX, aspectY);
        AssertFixtureAspect(aspectX, aspectY);
        var result = await SaveAsync(TimeSpan.Zero);

        Assert.Equal(VideoFrameExportStatus.Saved, result.Status);
        var (width, height, pixels) = await ReadPngAsync(result.FilePath!);
        Assert.Equal((expectedWidth, expectedHeight), (width, height));
        // The small white marker moves clockwise from the native top-left.
        int x = rotation is 90 or 180 ? width * 7 / 8 : width / 8;
        int y = rotation is 180 or 270 ? height * 7 / 8 : height / 8;
        int offset = (y * width + x) * 4;
        for (int channel = 0; channel < 3; channel++)
            Assert.InRange(pixels[offset + channel], 220, 255);
        AssertColorAt(pixels, width, width / 2, height / 2, 2);
    }

    private void AssertFixtureAspect(uint aspectX, uint aspectY)
    {
        MediaFactory.MFStartup().CheckError();
        try
        {
            using var reader = MediaFactory.MFCreateSourceReaderFromURL(Source, null);
            using var native = reader.GetNativeMediaType(SourceReaderIndex.FirstVideoStream, 0);
            ulong aspect = native.GetUInt64(MediaTypeAttributeKeys.PixelAspectRatio);
            Assert.Equal(((ulong)aspectX << 32) | aspectY, aspect);
        }
        finally { MediaFactory.MFShutdown().CheckError(); }
    }

    [Fact]
    public async Task ChecksPlaybackAgainBeforePublishingAndRemovesStagedOutput()
    {
        await CreateFixtureAsync();
        bool checkedWhileStaging = false;
        var result = await SaveAsync(TimeSpan.Zero, () =>
        {
            if (Directory.GetFiles(_directory, "*.tmp").Length == 0) return true;
            checkedWhileStaging = true;
            return false;
        });

        Assert.Equal(VideoFrameExportStatus.PlaybackChanged, result.Status);
        Assert.True(checkedWhileStaging);
        Assert.Null(result.FilePath);
        Assert.Equal(new[] { Source }, Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task SkipsOrphanSidecarsAndOtherImagesWithTheSameStem()
    {
        await CreateFixtureAsync();
        string[] existing = ["sequence - Frame.xmp", "sequence - Frame (2).png.xmp", "sequence - Frame (3).jpg"];
        foreach (var name in existing)
            File.WriteAllText(Path.Combine(_directory, name), name);

        var result = await SaveAsync(TimeSpan.Zero);

        Assert.Equal(VideoFrameExportStatus.Saved, result.Status);
        Assert.Equal(Path.Combine(_directory, "sequence - Frame (4).png"), result.FilePath);
        foreach (var name in existing)
            Assert.Equal(name, File.ReadAllText(Path.Combine(_directory, name)));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task SkipsSidecarThatAppearsJustBeforePublication()
    {
        await CreateFixtureAsync();
        var sidecar = Path.Combine(_directory, "sequence - Frame.png.xmp");
        bool staged = false;
        bool appeared = false;
        var result = await SaveAsync(TimeSpan.Zero, () =>
        {
            if (!Directory.EnumerateFiles(_directory, "*.tmp").Any()) return true;
            if (staged && !appeared)
            {
                File.WriteAllText(sidecar, "late sidecar");
                appeared = true;
            }
            staged = true;
            return true;
        });

        Assert.True(appeared);
        Assert.Equal(VideoFrameExportStatus.Saved, result.Status);
        Assert.Equal(Path.Combine(_directory, "sequence - Frame (2).png"), result.FilePath);
        Assert.Equal("late sidecar", File.ReadAllText(sidecar));
        Assert.False(File.Exists(Path.Combine(_directory, "sequence - Frame.png")));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task RefusesSourceChangedSincePlaybackOpened()
    {
        await CreateFixtureAsync();
        var info = new FileInfo(Source);
        long length = info.Length;
        DateTime openedUtc = info.LastWriteTimeUtc;
        File.SetLastWriteTimeUtc(Source, openedUtc.AddMinutes(1));

        var result = await VideoFrameExportService.SaveAsync(Source, length, openedUtc,
            TimeSpan.Zero, _directory, () => true, Token);

        Assert.Equal(VideoFrameExportStatus.SourceChanged, result.Status);
        Assert.Equal(new[] { Source }, Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task RejectsNonSdrVideoBeforePublishing()
    {
        await CreateFixtureAsync(color: new(2, 4, 9, 15, 0));
        Assert.Equal(15u, VideoColorMetadata.ReadEncoded(Source).Transfer);

        var result = await SaveAsync(TimeSpan.Zero);

        Assert.Equal(VideoFrameExportStatus.UnsupportedColor, result.Status);
        Assert.Equal(new[] { Source }, Directory.GetFiles(_directory));
    }

    private Task<VideoFrameExportResult> SaveAsync(TimeSpan position, Func<bool>? isCurrent = null)
    {
        var info = new FileInfo(Source);
        return VideoFrameExportService.SaveAsync(Source, info.Length, info.LastWriteTimeUtc, position,
            _directory, isCurrent ?? (() => true), Token);
    }

    private async Task CreateFixtureAsync(uint rotation = 0, uint aspectX = 1, uint aspectY = 1,
        VideoColorMetadata? color = null)
    {
        const int fps = 4;
        var input = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, Width, Height);
        input.FrameRate.Numerator = fps;
        input.FrameRate.Denominator = 1;
        input.PixelAspectRatio.Numerator = aspectX;
        input.PixelAspectRatio.Denominator = aspectY;
        var stream = new MediaStreamSource(new VideoStreamDescriptor(input))
        {
            Duration = TimeSpan.FromSeconds(3), BufferTime = TimeSpan.Zero
        };
        int frame = 0;
        stream.Starting += (_, args) => args.Request.SetActualStartPosition(TimeSpan.Zero);
        stream.SampleRequested += (_, args) =>
        {
            if (frame >= fps * 3) return;
            var pixels = new byte[Width * Height * 4];
            for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                int offset = ((Height - 1 - y) * Width + x) * 4;
                bool firstMarker = x < Width / 4 && y < Height / 4;
                bool lastMarker = frame == fps * 3 - 1 && x >= Width * 3 / 4 && y >= Height * 3 / 4;
                if (firstMarker || lastMarker)
                    pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = 255;
                else
                    pixels[offset + 2 - frame / fps] = 235;
                pixels[offset + 3] = 255;
            }
            var sample = MediaStreamSample.CreateFromBuffer(
                pixels.AsBuffer(), TimeSpan.FromTicks(frame++ * TimeSpan.TicksPerSecond / fps));
            sample.Duration = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / fps);
            args.Request.Sample = sample;
        };

        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Auto);
        profile.Audio = null;
        var video = profile.Video;
        video.Width = Width;
        video.Height = Height;
        video.FrameRate.Numerator = fps;
        video.FrameRate.Denominator = 1;
        video.PixelAspectRatio.Numerator = aspectX;
        video.PixelAspectRatio.Denominator = aspectY;
        video.ProfileId = H264ProfileIds.Baseline;
        video.Bitrate = 1_000_000;
        video.Properties[RotationKey] = rotation;
        color?.SetOn(video);
        using var file = new FileStream(Source, FileMode.CreateNew, FileAccess.ReadWrite);
        using var output = file.AsRandomAccessStream();
        var prepared = await new MediaTranscoder { HardwareAccelerationEnabled = false }
            .PrepareMediaStreamSourceTranscodeAsync(stream, output, profile).AsTask(Token);
        Assert.True(prepared.CanTranscode, prepared.FailureReason.ToString());
        await prepared.TranscodeAsync().AsTask(Token);
    }

    private async Task<(int Width, int Height, byte[] Pixels)> ReadPngAsync(string path)
    {
        using var file = File.OpenRead(path);
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(Token);
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)
            .AsTask(Token);
        return ((int)decoder.PixelWidth, (int)decoder.PixelHeight, data.DetachPixelData());
    }

    private static void AssertColorAt(byte[] pixels, int width, int x, int y, int expectedChannel)
    {
        int offset = (y * width + x) * 4;
        for (int channel = 0; channel < 3; channel++)
        {
            if (channel == expectedChannel)
                Assert.InRange(pixels[offset + channel], 205, 255);
            else
                Assert.InRange(pixels[offset + channel], 0, 35);
        }
    }
}
