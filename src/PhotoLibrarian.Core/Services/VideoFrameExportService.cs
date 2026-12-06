// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Runtime.InteropServices;
using Vortice.MediaFoundation;
using Windows.Graphics.Imaging;
using Windows.Media.MediaProperties;
using Windows.Storage;
using static Vortice.MediaFoundation.MediaFactory;

namespace PhotoLibrarian.Core.Services;

public enum VideoFrameExportStatus
{
    Saved,
    PlaybackChanged,
    SourceChanged,
    NoFrame,
    UnsupportedVideo,
    UnsupportedColor
}

public sealed record VideoFrameExportResult(VideoFrameExportStatus Status, string? FilePath = null);

/// <summary>Decodes a still from the video timeline, independently of the player's viewport.</summary>
public static class VideoFrameExportService
{
    private static readonly Guid RotationKey = new("C380465D-2271-428C-9B83-ECEA3B4A85C1");
    private const SourceReaderIndex Video = SourceReaderIndex.FirstVideoStream;

    // Keep the source read-only and prevent replacement while its frame is being prepared and published.
    // The callback is evaluated on the caller's context, including immediately before publication.
    public static async Task<VideoFrameExportResult> SaveAsync(
        string sourcePath, long sourceLength, DateTime sourceLastWriteUtc, TimeSpan position,
        string outputFolder, Func<bool> isCurrent, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!isCurrent()) return new(VideoFrameExportStatus.PlaybackChanged);
        var info = new FileInfo(sourcePath);
        if (!info.Exists) return new(VideoFrameExportStatus.SourceChanged);
        using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        info.Refresh();
        if (source.Length != sourceLength || info.LastWriteTimeUtc != sourceLastWriteUtc)
            return new(VideoFrameExportStatus.SourceChanged);

        var stage = Path.Combine(outputFolder, $".photolibrarian-frame-{Guid.NewGuid():N}.tmp");
        bool ownsStage = false;
        try
        {
            var status = await Task.Run(async () =>
            {
                var file = await StorageFile.GetFileFromPathAsync(sourcePath).AsTask(token);
                var profile = await MediaEncodingProfile.CreateFromFileAsync(file).AsTask(token);
                if (profile.GetVideoTracks().Count != 1)
                    return VideoFrameExportStatus.UnsupportedVideo;

                var (outcome, frame) = Decode(sourcePath, position.Ticks, token);
                if (frame is null) return outcome;

                using var destination = new FileStream(stage, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                ownsStage = true;
                using var stream = destination.AsRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask(token);
                var geometry = frame.Geometry;
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                    (uint)geometry.Width, (uint)geometry.Height, 96, 96, frame.Pixels);
                geometry.ApplyDisplayTransform(encoder.BitmapTransform);
                await encoder.FlushAsync().AsTask(token);
                await stream.FlushAsync().AsTask(token);
                return outcome;
            }, token);

            token.ThrowIfCancellationRequested();
            if (!isCurrent()) return new(VideoFrameExportStatus.PlaybackChanged);
            if (status != VideoFrameExportStatus.Saved) return new(status);

            var stem = Path.GetFileNameWithoutExtension(sourcePath);
            for (int number = 1; ; number++)
            {
                var suffix = number == 1 ? " - Frame" : $" - Frame ({number})";
                var candidateStem = stem + suffix;
                var output = Path.Combine(outputFolder, candidateStem + ".png");
                token.ThrowIfCancellationRequested();
                if (!isCurrent()) return new(VideoFrameExportStatus.PlaybackChanged);
                // Recheck at publication so neither orphan sidecars nor another image share this stem.
                if (Directory.EnumerateFileSystemEntries(outputFolder, candidateStem + ".*").Any())
                    continue;
                token.ThrowIfCancellationRequested();
                try
                {
                    File.Move(stage, output, overwrite: false);
                    ownsStage = false;
                    return new(VideoFrameExportStatus.Saved, output);
                }
                catch (IOException) when (Path.Exists(output))
                {
                    // Another export or an existing file owns this name.
                }
            }
        }
        finally
        {
            if (ownsStage) File.Delete(stage);
        }
    }

    private static (VideoFrameExportStatus Status, Frame? Frame) Decode(
        string path, long position, CancellationToken token)
    {
        MFStartup().CheckError();
        try
        {
            using var attributes = MFCreateAttributes(1);
            attributes.Set(SourceReaderAttributeKeys.EnableVideoProcessing, 1u).CheckError();
            using var reader = MFCreateSourceReaderFromURL(path, attributes);
            reader.SetStreamSelection(SourceReaderIndex.AllStreams, false);
            reader.SetStreamSelection(Video, true);
            using var native = reader.GetNativeMediaType(Video, 0);
            if (!SupportsColor(native)) return (VideoFrameExportStatus.UnsupportedColor, null);

            using var requested = MFCreateMediaType();
            requested.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
            requested.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.Rgb32).CheckError();
            reader.SetCurrentMediaType(Video, requested);
            if (!TryReadGeometry(reader, native, out var geometry))
                return (VideoFrameExportStatus.UnsupportedVideo, null);

            // MF seeking lands on a keyframe, not necessarily the requested frame. The still is
            // the last presentation timestamp at or before the settled playhead (including EOF).
            // Seek a tick before the target so an exact endpoint is not treated as past EOF.
            if (position > 0) reader.SetCurrentPosition(position - 1);
            var result = ReadAtPosition(reader, geometry, position, token);
            if (result.Status != VideoFrameExportStatus.NoFrame || position == 0) return result;

            // Some sources seek forward instead of to a preceding keyframe.
            reader.SetCurrentPosition(0);
            return ReadAtPosition(reader, geometry, position, token);
        }
        finally
        {
            MFShutdown().CheckError();
        }
    }

    private static (VideoFrameExportStatus Status, Frame? Frame) ReadAtPosition(
        IMFSourceReader reader, FrameGeometry geometry, long position, CancellationToken token)
    {
        IMFSample? frame = null;
        long frameTime = long.MinValue;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                using var sample = reader.ReadSample(Video, SourceReaderControlFlag.None,
                    out _, out var flags, out long timestamp);
                if ((flags & SourceReaderFlag.Error) != 0)
                    throw new InvalidDataException("Windows could not decode the video frame.");
                if ((flags & (SourceReaderFlag.NativeMediaTypeChanged | SourceReaderFlag.CurrentMediaTypeChanged)) != 0)
                {
                    using var native = reader.GetNativeMediaType(Video, 0);
                    if (!SupportsColor(native)) return (VideoFrameExportStatus.UnsupportedColor, null);
                    if (!TryReadGeometry(reader, native, out var updated) || (frame is not null && updated != geometry))
                        return (VideoFrameExportStatus.UnsupportedVideo, null);
                    geometry = updated;
                }
                if (sample is not null && timestamp > position) break;
                if (sample is not null && timestamp >= frameTime)
                {
                    frame?.Dispose();
                    frame = sample.QueryInterface<IMFSample>();
                    frameTime = timestamp;
                }
                if ((flags & SourceReaderFlag.EndOfStream) != 0) break;
            }
            token.ThrowIfCancellationRequested();
            return frame is null
                ? (VideoFrameExportStatus.NoFrame, null)
                : (VideoFrameExportStatus.Saved, new Frame(geometry, CopyPixels(frame, geometry)));
        }
        finally
        {
            frame?.Dispose();
        }
    }

    private static bool SupportsColor(IMFMediaType native)
    {
        var color = VideoColorMetadata.Read(native);
        if (color.Primaries is not (0 or 2) || color.Transfer is not (0 or 5 or 7 or 11) ||
            color.Matrix is not (0 or 1 or 2) || color.Range is not (0 or 1 or 2))
            return false;

        var subtype = native.GetGUID(MediaTypeAttributeKeys.Subtype);
        uint profile = MFGetAttributeUInt32(native, MediaTypeAttributeKeys.Mpeg2Profile, 0);
        // Untagged conventional AVC is treated as SDR. Don't infer SDR for untagged
        // high-bit-depth AVC, HEVC or other codecs.
        if (subtype == VideoFormatGuids.H264)
            return profile is 0 or 66 or 77 or 88 or 100;
        return color.Primaries == 2 && color.Transfer is 5 or 7 or 11;
    }

    private static bool TryReadGeometry(IMFSourceReader reader, IMFMediaType native, out FrameGeometry geometry)
    {
        geometry = default;
        using var decoded = reader.GetCurrentMediaType(Video);
        uint rotation = MFGetAttributeUInt32(native, RotationKey, 0);
        if (rotation is not (0 or 90 or 180 or 270) ||
            decoded.GetGUID(MediaTypeAttributeKeys.Subtype) != VideoFormatGuids.Rgb32)
            return false;

        MFGetAttributeSize(decoded, MediaTypeAttributeKeys.FrameSize, out uint width, out uint height).CheckError();
        int bufferWidth = checked((int)width);
        int bufferHeight = checked((int)height);
        int x = 0, y = 0, displayWidth = bufferWidth, displayHeight = bufferHeight;
        Guid aperture = MediaTypeAttributeKeys.MinimumDisplayAperture;
        if (!decoded.GetBlobSize(aperture, out _).Success)
            aperture = MediaTypeAttributeKeys.GeometricAperture;
        if (decoded.GetBlobSize(aperture, out _).Success)
        {
            var area = MemoryMarshal.Read<VideoArea>(decoded.GetBlob(aperture));
            if (area.OffsetX.Fract != 0 || area.OffsetY.Fract != 0) return false;
            x = area.OffsetX.Value;
            y = area.OffsetY.Value;
            displayWidth = area.Area.Width;
            displayHeight = area.Area.Height;
        }
        if (x < 0 || y < 0 || displayWidth <= 0 || displayHeight <= 0 ||
            displayWidth > bufferWidth - x || displayHeight > bufferHeight - y)
            return false;

        const ulong squarePixels = (1UL << 32) | 1;
        if (native.GetUInt64(MediaTypeAttributeKeys.PixelAspectRatio, out ulong aspect).Failure)
            aspect = squarePixels;
        uint parX = (uint)(aspect >> 32), parY = (uint)aspect;
        if (parX == 0 || parY == 0) return false;
        int stride = unchecked((int)MFGetAttributeUInt32(decoded, MediaTypeAttributeKeys.DefaultStride,
            unchecked((uint)(-checked(bufferWidth * 4)))));
        geometry = new FrameGeometry(bufferWidth, bufferHeight, stride, x, y, displayWidth, displayHeight,
            parX, parY, rotation);
        return true;
    }

    private static byte[] CopyPixels(IMFSample sample, FrameGeometry frame)
    {
        using var buffer = sample.ConvertToContiguousBuffer();
        using var buffer2D = buffer.QueryInterfaceOrNull<IMF2DBuffer>();
        var pixels = new byte[checked(frame.Width * frame.Height * 4)];
        if (buffer2D is not null)
        {
            buffer2D.Lock2D(out nint top, out int pitch);
            try { CopyRows(top, pitch); }
            finally { buffer2D.Unlock2D(); }
        }
        else
        {
            buffer.Lock(out nint start, out _, out int length);
            try
            {
                int pitch = frame.Stride;
                int lastRowOffset = checked((frame.BufferHeight - 1) * Math.Abs(pitch));
                if (length < checked(lastRowOffset + frame.BufferWidth * 4))
                    throw new InvalidDataException("Windows returned an incomplete video frame.");
                CopyRows(pitch < 0 ? start + lastRowOffset : start, pitch);
            }
            finally { buffer.Unlock(); }
        }
        return pixels;

        void CopyRows(nint top, int pitch)
        {
            if (Math.Abs((long)pitch) < frame.BufferWidth * 4L)
                throw new InvalidDataException("Windows returned an invalid video row stride.");
            int rowBytes = frame.Width * 4;
            for (int row = 0; row < frame.Height; row++)
                Marshal.Copy(top + checked((row + frame.Y) * pitch + frame.X * 4), pixels, row * rowBytes, rowBytes);
        }
    }

    private sealed record Frame(FrameGeometry Geometry, byte[] Pixels);

    private readonly record struct FrameGeometry(
        int BufferWidth, int BufferHeight, int Stride, int X, int Y, int Width, int Height,
        uint AspectX, uint AspectY, uint Rotation)
    {
        public void ApplyDisplayTransform(BitmapTransform transform)
        {
            // Keep native sampling for square pixels; for anamorphic video expand only the
            // necessary axis so square-pixel photo viewers display the correct proportions.
            if (AspectX != AspectY)
            {
                transform.ScaledWidth = AspectX > AspectY
                    ? checked((uint)Math.Round(Width * (double)AspectX / AspectY)) : (uint)Width;
                transform.ScaledHeight = AspectY > AspectX
                    ? checked((uint)Math.Round(Height * (double)AspectY / AspectX)) : (uint)Height;
                transform.InterpolationMode = BitmapInterpolationMode.Fant;
            }
            transform.Rotation = Rotation switch
            {
                90 => BitmapRotation.Clockwise90Degrees,
                180 => BitmapRotation.Clockwise180Degrees,
                270 => BitmapRotation.Clockwise270Degrees,
                _ => BitmapRotation.None
            };
        }
    }
}
