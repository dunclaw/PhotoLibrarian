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
    public async Task SettledPausedSeeksSavePresentationFramesWithoutOverwriting()
    {
        await CreateFixtureAsync();
        byte[] original = File.ReadAllBytes(Source);
        var firstPath = Path.Combine(_directory, "sequence - Frame.png");
        File.WriteAllText(firstPath, "leave this alone");
        using var source = VideoPlaybackSource.Open(Source);
        using var player = new MediaPlayer();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = player.PlaybackSession;
        var state = new VideoFramePlaybackState();
        var events = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Observe(VideoFramePlaybackEvent signal)
        {
            var observed = (session.PlaybackState, session.Position);
            events.Enqueue($"{signal}:{observed.PlaybackState}:{observed.Position.Ticks}");
            state.Observe(signal, () => observed,
                signal == VideoFramePlaybackEvent.Ended ? session.NaturalDuration : null);
        }
        player.MediaOpened += (_, _) =>
        {
            Observe(VideoFramePlaybackEvent.Opened);
            opened.TrySetResult();
        };
        player.MediaFailed += (_, args) => opened.TrySetException(new InvalidOperationException(args.ErrorMessage));
        player.MediaEnded += (_, _) => Observe(VideoFramePlaybackEvent.Ended);
        session.PositionChanged += (_, _) => Observe(VideoFramePlaybackEvent.PositionChanged);
        session.PlaybackStateChanged += (_, _) => Observe(VideoFramePlaybackEvent.StateChanged);
        session.SeekCompleted += (_, _) => Observe(VideoFramePlaybackEvent.SeekCompleted);
        player.Source = source.Source;
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.Equal(TimeSpan.FromSeconds(3), session.NaturalDuration);

        TimeSpan lastFrame = TimeSpan.FromMilliseconds(2750);
        var cases = new (TimeSpan Position, int Channel, bool LastFrame)[]
        {
            (TimeSpan.FromMilliseconds(1500), 1, false),
            (TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1), 2, false),
            (TimeSpan.FromSeconds(2), 0, false),
            (TimeSpan.FromSeconds(1), 1, false),
            (TimeSpan.FromSeconds(3), 0, true),
            (TimeSpan.Zero, 2, false)
        };
        var savedPaths = new HashSet<string>();
        foreach (var (position, channel, isLast) in cases)
        {
            var seeked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnSeeked(MediaPlaybackSession _, object args) => seeked.TrySetResult();
            session.SeekCompleted += OnSeeked;
            try
            {
                session.Position = position;
                await seeked.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            }
            finally { session.SeekCompleted -= OnSeeked; }
            Assert.Equal(position, session.Position);
            Assert.Equal(MediaPlaybackState.Paused, session.PlaybackState);
            Assert.True(session.CanPause && session.CanSeek && !session.IsProtected);
            Assert.True(session.NaturalVideoWidth > 0 && session.NaturalVideoHeight > 0);
            Assert.True(state.TryGetRevision(session.PlaybackState, session.Position, out _),
                $"Seek to {position} did not settle: {string.Join(", ", events)}");

            await AssertSavedFrameAsync(session.Position, channel, isLast);
        }
        // The player may snap near-end seeks to EOF. Test the decoder's exact tick boundary
        // independently, including a marker that only exists in the final blue frame.
        await AssertSavedFrameAsync(lastFrame - TimeSpan.FromTicks(1), 0, false);
        await AssertSavedFrameAsync(lastFrame, 0, true);

        async Task AssertSavedFrameAsync(TimeSpan position, int channel, bool isLast)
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

        var playing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.PositionChanged += (_, _) =>
        {
            if (session.PlaybackState == MediaPlaybackState.Playing && session.Position >= TimeSpan.FromMilliseconds(250))
                playing.TrySetResult();
        };
        session.PlaybackStateChanged += (_, _) =>
        {
            if (session.PlaybackState == MediaPlaybackState.Paused)
                paused.TrySetResult();
        };
        player.Play();
        await playing.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        player.Pause();
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.True(state.TryGetRevision(session.PlaybackState, session.Position, out _),
            $"Normal playback did not settle on pause: {string.Join(", ", events)}");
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
