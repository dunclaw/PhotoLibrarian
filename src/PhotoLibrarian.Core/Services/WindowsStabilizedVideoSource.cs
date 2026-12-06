// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Vortice.MediaFoundation;
using Windows.Media.Core;
using Windows.Media.MediaProperties;

namespace PhotoLibrarian.Core.Services;

/// <summary>
/// Feeds decoded frames to the Windows MP4 encoder, optionally warping them with corrections
/// planned in a prior analysis pass (see <see cref="VideoFrameStabilizer"/>).
/// </summary>
internal sealed class WindowsStabilizedVideoSource : IDisposable
{
    private const long FastClockRoundingTicks = TimeSpan.TicksPerMillisecond;
    private readonly MediaFoundationFrameReader _reader;
    private readonly VideoSoundtrackSource? _soundtrack;
    private readonly VideoSoundtrackMixer? _mixer;
    private readonly IEnumerator<DecodedSample>? _cleanedAudio;
    private readonly object _gate = new();
    private readonly CancellationToken _cancellationToken;
    private readonly VideoFrameStabilizer? _stabilizer;
    private readonly IReadOnlyList<VideoFrameStabilizer.Correction> _corrections;
    private readonly int _brightness;
    private readonly int _contrast;
    private readonly int _saturationPercent;
    private readonly bool _sepia;
    private readonly int _width;
    private readonly int _height;
    private readonly long _trimStart;
    private readonly long _trimEnd;
    private readonly bool _isTrimming;
    private readonly double _playbackTimeScale;
    private readonly double _fastFrameInterval;
    private readonly int _audioVolumePercent;
    private long _firstFastFrameTimestamp;
    private int _frameIndex;
    private bool _disposed;

    public MediaStreamSource StreamSource { get; }
    public VideoColorMetadata? ColorToPreserve { get; }
    public Exception? Failure { get; private set; }
    public bool UnsupportedFastCadence { get; private set; }
    public long SubmittedFastFrames { get; private set; }

    public WindowsStabilizedVideoSource(
        string sourcePath, MediaEncodingProfile profile, TimeSpan duration,
        VideoFrameStabilizer? stabilizer, IReadOnlyList<VideoFrameStabilizer.Correction> corrections,
        CancellationToken cancellationToken, int brightness = 0, int contrast = 100,
        TimeSpan trimStart = default, TimeSpan? trimEnd = null, int playbackSpeedPercent = 100,
        VideoSoundtrackSource? soundtrack = null, int audioVolumePercent = 100,
        bool reduceWindNoise = false, bool enhanceSpeech = false, int saturationPercent = 100, bool sepia = false,
        int originalAudioMixPercent = 0)
    {
        _cancellationToken = cancellationToken;
        _soundtrack = soundtrack;
        _audioVolumePercent = audioVolumePercent;
        _playbackTimeScale = 100d / playbackSpeedPercent;
        _stabilizer = stabilizer;
        _corrections = corrections;
        _brightness = brightness;
        _contrast = contrast;
        _saturationPercent = saturationPercent;
        _sepia = sepia;
        _trimStart = trimStart.Ticks;
        _trimEnd = trimEnd?.Ticks ?? long.MaxValue;
        _isTrimming = trimEnd is not null || trimStart != TimeSpan.Zero;
        int width = checked((int)profile.Video.Width), height = checked((int)profile.Video.Height);
        _width = width;
        _height = height;
        bool decodeOriginalAudio = profile.Audio is not null && (soundtrack is null || originalAudioMixPercent > 0);
        _reader = new MediaFoundationFrameReader(sourcePath, width, height,
            includeAudio: decodeOriginalAudio, cancellationToken,
            inspectVideoColor: saturationPercent != 100, requireSourceColorMatch: sepia);
        try
        {
            var video = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Nv12, (uint)width, (uint)height);
            if ((sepia || saturationPercent != 100) && _reader.SupportsColorAdjustment)
            {
                ColorToPreserve = _reader.VideoColor;
                _reader.VideoColor.SetOn(video);
                _reader.VideoColor.SetOn(profile.Video);
            }
            else if (_reader.VideoNominalRange != 0)
            {
                video.Properties[MediaTypeAttributeKeys.VideoNominalRange] = _reader.VideoNominalRange;
                profile.Video.Properties[MediaTypeAttributeKeys.VideoNominalRange] = _reader.VideoNominalRange;
            }
            video.FrameRate.Numerator = profile.Video.FrameRate.Numerator;
            video.FrameRate.Denominator = profile.Video.FrameRate.Denominator;
            if (playbackSpeedPercent > 100)
                _fastFrameInterval = (double)TimeSpan.TicksPerSecond * video.FrameRate.Denominator / video.FrameRate.Numerator;
            video.PixelAspectRatio.Numerator = profile.Video.PixelAspectRatio.Numerator;
            video.PixelAspectRatio.Denominator = profile.Video.PixelAspectRatio.Denominator;
            var videoDescriptor = new VideoStreamDescriptor(video);
            if (profile.Audio is { } outputAudio)
            {
                uint rate = soundtrack?.Rate ?? checked((uint)Math.Round(
                    _reader.AudioRate * (playbackSpeedPercent / 100d)));
                if (rate == 0)
                    throw new NotSupportedException("The selected playback speed is not supported by this audio track.");
                uint channels = soundtrack is null ? _reader.AudioChannels : outputAudio.ChannelCount;
                var audio = AudioEncodingProperties.CreatePcm(rate, channels, 16);
                StreamSource = new MediaStreamSource(videoDescriptor, new AudioStreamDescriptor(audio));
                if (decodeOriginalAudio)
                {
                    var original = ReadSourceAudioPackets();
                    if (reduceWindNoise || enhanceSpeech)
                    {
                        var cleanup = new VideoAudioCleanup(_reader.AudioRate, checked((int)_reader.AudioChannels),
                            reduceWindNoise, enhanceSpeech);
                        original = cleanup.Process(original, cancellationToken);
                    }
                    if (soundtrack is not null)
                        _mixer = new VideoSoundtrackMixer(original, _reader.AudioRate, _reader.AudioChannels,
                            _reader.AudioChannelMask, playbackSpeedPercent, soundtrack.Rate, soundtrack.Channels,
                            channels, originalAudioMixPercent, cancellationToken);
                    else if (reduceWindNoise || enhanceSpeech)
                        _cleanedAudio = original.GetEnumerator();
                }
            }
            else
            {
                StreamSource = new MediaStreamSource(videoDescriptor);
            }
            StreamSource.BufferTime = TimeSpan.Zero;
            long sourceDuration = ((trimEnd ?? duration) - trimStart).Ticks;
            StreamSource.Duration = TimeSpan.FromTicks(ScaleTicks(sourceDuration));
            StreamSource.Starting += OnStarting;
            StreamSource.SampleRequested += OnSampleRequested;
        }
        catch
        {
            _mixer?.Dispose();
            _cleanedAudio?.Dispose();
            _reader.Dispose();
            throw;
        }
    }

    private static void OnStarting(MediaStreamSource sender, MediaStreamSourceStartingEventArgs args) =>
        args.Request.SetActualStartPosition(TimeSpan.Zero);

    private void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        lock (_gate)
        {
            if (_disposed || UnsupportedFastCadence) return;
            try
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (args.Request.StreamDescriptor is not VideoStreamDescriptor)
                {
                    if (ReadAudio() is { } audio)
                        args.Request.Sample = CreateAudioSample(audio);
                    return;
                }
                DecodedSample sample;
                VideoFrameStabilizer.Correction correction = default;
                while (true)
                {
                    if (_reader.Read(video: true, _cancellationToken) is not { } decoded) return;
                    if (_corrections.Count > 0)
                        correction = _corrections[Math.Min(_frameIndex, _corrections.Count - 1)];
                    _frameIndex++;
                    if (!_isTrimming)
                    {
                        sample = decoded;
                        break;
                    }
                    // Trim handles are on the nominal source frame grid. MP4 clocks can put
                    // a frame a few ticks before either boundary; include start, exclude end.
                    long rounding = _fastFrameInterval > 0 ? FastClockRoundingTicks : 0;
                    if (decoded.Timestamp >= _trimEnd - rounding) return;
                    if (decoded.Timestamp < _trimStart - rounding) continue;
                    sample = decoded with
                    {
                        Timestamp = Math.Max(0, decoded.Timestamp - _trimStart),
                        Duration = Math.Min(decoded.Duration, _trimEnd - decoded.Timestamp)
                    };
                    break;
                }
                sample = Retime(sample);
                if (_fastFrameInterval > 0 && !AcceptFastVideoFrame(sample.Timestamp))
                {
                    UnsupportedFastCadence = true;
                    sender.NotifyError(MediaStreamSourceErrorStatus.Other);
                    return;
                }

                byte[] data = sample.Data;
                if (_stabilizer is not null)
                    data = _stabilizer.Render(data, correction, _cancellationToken);
                if (_brightness != 0 || _contrast != 100)
                    VideoToneAdjustment.ApplyBrightnessContrastNv12(
                        data, _width, _height, ColorToPreserve?.Range ?? _reader.VideoNominalRange, _brightness, _contrast);
                if (ColorToPreserve is { } color)
                {
                    if (_sepia)
                        VideoToneAdjustment.ApplySepiaNv12(data, _width, _height, color.Range, _cancellationToken);
                    VideoToneAdjustment.ApplySaturationNv12(data, _width, _height, color.Range, _saturationPercent);
                }
                args.Request.Sample = CreateSample(data, sample);
            }
            catch (Exception ex)
            {
                Failure = ex;
                sender.NotifyError(MediaStreamSourceErrorStatus.Other);
            }
        }
    }

    private bool AcceptFastVideoFrame(long timestamp)
    {
        if (SubmittedFastFrames == 0) _firstFastFrameTimestamp = timestamp;
        double expectedOffset = SubmittedFastFrames * _fastFrameInterval;
        // Media Transcoder can replace frames on an irregular clock even when the output count
        // is unchanged. Allow container clock rounding, not a fraction of a frame's motion.
        if (Math.Abs(timestamp - _firstFastFrameTimestamp - expectedOffset) > FastClockRoundingTicks)
            return false;
        SubmittedFastFrames++;
        return true;
    }

    private DecodedSample? ReadAudio()
    {
        if (_soundtrack is { } soundtrack)
        {
            var music = soundtrack.Read(_cancellationToken);
            return music is { } packet && _mixer is not null ? _mixer.Mix(packet) : music;
        }
        DecodedSample? pcm = _cleanedAudio is { } cleaned
            ? (cleaned.MoveNext() ? cleaned.Current : null)
            : ReadSourceAudio();
        return pcm is { } audio ? Retime(audio) : null;
    }

    private IEnumerable<DecodedSample> ReadSourceAudioPackets()
    {
        while (ReadSourceAudio() is { } packet)
            yield return packet;
    }

    private DecodedSample? ReadSourceAudio()
    {
        while (_reader.Read(video: false, _cancellationToken) is { } decoded)
        {
            if (!_isTrimming) return decoded;
            if (decoded.Timestamp >= _trimEnd) return null;
            int blockSize = checked((int)_reader.AudioChannels * sizeof(short));
            int sampleCount = decoded.Data.Length / blockSize;
            double ticksPerSample = (double)TimeSpan.TicksPerSecond / _reader.AudioRate;
            int first = (int)Math.Clamp(Math.Ceiling((_trimStart - decoded.Timestamp) / ticksPerSample),
                0, sampleCount);
            int last = (int)Math.Clamp(Math.Ceiling((_trimEnd - decoded.Timestamp) / ticksPerSample),
                0, sampleCount);
            if (last <= first) continue;
            byte[] audio = first == 0 && last == sampleCount
                ? decoded.Data : decoded.Data.AsSpan(first * blockSize, (last - first) * blockSize).ToArray();
            return new DecodedSample(audio,
                Math.Max(0, decoded.Timestamp + (long)Math.Round(first * ticksPerSample) - _trimStart),
                (long)Math.Round((last - first) * ticksPerSample));
        }
        return null;
    }

    private DecodedSample Retime(DecodedSample sample) => sample with
    {
        Timestamp = ScaleTicks(sample.Timestamp),
        Duration = ScaleTicks(sample.Duration)
    };

    private MediaStreamSample CreateAudioSample(DecodedSample sample)
    {
        ApplyAudioVolume(sample.Data, _audioVolumePercent);
        return CreateSample(sample.Data, sample);
    }

    internal static void ApplyAudioVolume(Span<byte> pcm, int volumePercent)
    {
        if (volumePercent == 100) return;
        if (volumePercent == 0)
        {
            pcm.Clear();
            return;
        }

        // Windows supplies interleaved signed 16-bit PCM. The product fits in an int,
        // and rounding both signs to nearest keeps the result within the input range.
        foreach (ref short sample in MemoryMarshal.Cast<byte, short>(pcm))
        {
            int scaled = sample * volumePercent;
            sample = (short)((scaled + (scaled < 0 ? -50 : 50)) / 100);
        }
    }

    private static MediaStreamSample CreateSample(byte[] data, DecodedSample sample)
    {
        var output = MediaStreamSample.CreateFromBuffer(data.AsBuffer(), TimeSpan.FromTicks(sample.Timestamp));
        output.Duration = TimeSpan.FromTicks(sample.Duration);
        return output;
    }

    private long ScaleTicks(long ticks)
    {
        double scaled = ticks * _playbackTimeScale;
        if (!double.IsFinite(scaled) || scaled > long.MaxValue || scaled < long.MinValue)
            throw new InvalidDataException("A video sample timestamp exceeds the supported duration.");
        return checked((long)Math.Round(scaled));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StreamSource.SampleRequested -= OnSampleRequested;
            StreamSource.Starting -= OnStarting;
            _mixer?.Dispose();
            _cleanedAudio?.Dispose();
            _reader.Dispose();
        }
    }
}
