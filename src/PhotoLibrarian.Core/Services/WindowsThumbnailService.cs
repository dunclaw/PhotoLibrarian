// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Buffers.Binary;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;

namespace PhotoLibrarian.Core.Services;

/// <summary>
/// Decoded premultiplied BGRA8 thumbnail pixels ready to copy directly into a WriteableBitmap
/// without an extra encode/decode round-trip on the UI thread.
/// </summary>
public readonly record struct ThumbnailPixelData(byte[] Pixels, int Width, int Height);

/// <summary>
/// Uses Windows Shell thumbnail cache and parallel in-process WIC EXIF thumbnail extraction for
/// fast grid thumbnail generation across photos and videos.
/// </summary>
public static class WindowsThumbnailService
{
    private const uint CoInitMultithreaded = 0x0;
    private const uint SiigbfResizeToFit = 0x00;
    private const uint SiigbfBiggerSizeOk = 0x01;
    private const uint SiigbfThumbnailOnly = 0x08;
    private static readonly Guid ShellItemImageFactoryIid = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");

    /// <summary>
    /// Fast two-tier thumbnail pixel provider:
    /// 1) Parallel in-process WIC EXIF thumbnail for standard-orientation JPEGs at small/medium grid
    ///    sizes (avoids Windows Shell cold-generation serialization on large unvisited libraries).
    /// 2) Native IShellItemImageFactory read/generation (handles RAW, video, portrait orientation,
    ///    PNG/TIFF alpha, non-EXIF JPEGs, and large thumbnail buckets at ~1,300+/s warm).
    /// 3) StorageFile.GetThumbnailAsync safety fallback.
    /// </summary>
    public static async Task<ThumbnailPixelData?> GetThumbnailPixelsAsync(
        string filePath,
        int size,
        bool allowExifFastPath = true,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;
        var clampedSize = Math.Max(32, size);
        bool isVideo = FolderScannerService.IsVideoFile(filePath);
        var stopwatch = isVideo ? System.Diagnostics.Stopwatch.StartNew() : null;

        // Offload to thread pool only if invoked from a thread with a SynchronizationContext (e.g. UI thread).
        if (SynchronizationContext.Current is not null)
        {
            return await Task.Run(
                () => GetThumbnailPixelsCoreAsync(filePath, clampedSize, allowExifFastPath, stopwatch, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        return await GetThumbnailPixelsCoreAsync(filePath, clampedSize, allowExifFastPath, stopwatch, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<ThumbnailPixelData?> GetThumbnailPixelsCoreAsync(
        string filePath,
        int clampedSize,
        bool allowExifFastPath,
        System.Diagnostics.Stopwatch? stopwatch,
        CancellationToken cancellationToken)
    {
        // Tier 1 (JPEGs at small/medium tile sizes): parallel in-process WIC EXIF thumbnail avoids
        // Windows Shell COM surrogate overhead and cold thumbcache serialization on large libraries.
        if (allowExifFastPath && clampedSize <= 200 && IsJpegPath(filePath))
        {
            var exif = await TryDecodeOrientedExifThumbnailAsync(filePath, clampedSize, cancellationToken)
                .ConfigureAwait(false);
            if (exif.HasValue)
                return exif;
        }

        // Tier 2: native IShellItemImageFactory (fast Shell cache read/generation for RAW, video,
        // PNG/TIFF alpha, portrait JPEGs, non-EXIF JPEGs, and high-resolution buckets).
        var shell = TryGetShellThumbnailPixels(filePath, clampedSize, cancellationToken);
        if (shell.HasValue)
        {
            LogVideoTiming(filePath, clampedSize, stopwatch);
            return shell;
        }

        // Tier 3: WinRT StorageFile fallback if IShellItemImageFactory failed for an unusual path.
        var fallbackBytes = await GetThumbnailStreamAsync(filePath, clampedSize, cancellationToken)
            .ConfigureAwait(false);
        if (fallbackBytes is null || fallbackBytes.Length == 0)
            return null;

        return await DecodeEncodedBytesToPixelsAsync(fallbackBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    private static void LogVideoTiming(string filePath, int size, System.Diagnostics.Stopwatch? stopwatch)
    {
        if (stopwatch is not null)
            Diagnostics.DebugLog.WriteLine(
                $"Video thumbnail {Path.GetFileName(filePath)} ({size}px) in {stopwatch.ElapsedMilliseconds} ms");
    }

    private static bool IsJpegPath(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".jpe", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".jfif", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<ThumbnailPixelData?> TryDecodeOrientedExifThumbnailAsync(
        string filePath,
        int targetSize,
        CancellationToken cancellationToken)
    {
        if (!TryExtractUnrotatedExifThumbnail(filePath, out var exifJpegBytes, out var mainWidth, out var mainHeight, cancellationToken))
            return null;

        try
        {
            using var memStream = new MemoryStream(exifJpegBytes, writable: false);
            var thumbDecoder = await BitmapDecoder.CreateAsync(memStream.AsRandomAccessStream())
                .AsTask(cancellationToken).ConfigureAwait(false);
            uint thumbWidth = thumbDecoder.PixelWidth;
            uint thumbHeight = thumbDecoder.PixelHeight;
            uint thumbMax = Math.Max(thumbWidth, thumbHeight);
            if (thumbWidth == 0 || thumbHeight == 0 || thumbMax < 120)
                return null;

            // Reject stale EXIF thumbnails whose aspect ratio diverges from a cropped main image.
            double mainAspect = (double)mainWidth / mainHeight;
            double thumbAspect = (double)thumbWidth / thumbHeight;
            if (Math.Abs(mainAspect - thumbAspect) / mainAspect > 0.08)
                return null;

            var transform = new BitmapTransform();
            uint outWidth = thumbWidth;
            uint outHeight = thumbHeight;
            uint maxAllowed = (uint)Math.Max(256, targetSize * 2);
            if (thumbMax > maxAllowed)
            {
                double scale = (double)targetSize / thumbMax;
                outWidth = Math.Max(1u, (uint)Math.Round(thumbWidth * scale));
                outHeight = Math.Max(1u, (uint)Math.Round(thumbHeight * scale));
                transform.ScaledWidth = outWidth;
                transform.ScaledHeight = outHeight;
                transform.InterpolationMode = BitmapInterpolationMode.Linear;
            }

            var pixelData = await thumbDecoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            return new ThumbnailPixelData(
                pixelData.DetachPixelData(),
                checked((int)outWidth),
                checked((int)outHeight));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads only JPEG APP1/SOF header segments (no main-image decode) to extract an embedded
    /// IFD1 JPEG thumbnail when both IFD0 and IFD1 orientation are normal (1). Returns false
    /// immediately on Pixel/phone JPEGs lacking an IFD1 thumbnail or on rotated photos so callers
    /// fall through to IShellItemImageFactory without triggering WIC full-frame synthesis.
    /// </summary>
    internal static bool TryExtractUnrotatedExifThumbnail(
        string filePath,
        out byte[] exifJpegBytes,
        out int mainWidth,
        out int mainHeight,
        CancellationToken cancellationToken = default)
    {
        exifJpegBytes = [];
        mainWidth = 0;
        mainHeight = 0;

        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                16384,
                FileOptions.SequentialScan);

            if (stream.Length < 4 || stream.ReadByte() != 0xFF || stream.ReadByte() != 0xD8)
                return false;

            Span<byte> lenBuf = stackalloc byte[2];
            Span<byte> sofBuf = stackalloc byte[5];
            byte[]? foundThumb = null;
            bool sawExif = false;

            while (stream.Position < stream.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int b = stream.ReadByte();
                if (b != 0xFF)
                    return false;
                int marker = stream.ReadByte();
                while (marker == 0xFF)
                    marker = stream.ReadByte();
                if (marker < 0 || marker == 0xDA || marker == 0xD9) // SOS or EOI
                    break;
                if (marker is >= 0xD0 and <= 0xD7 or 0x01)
                    continue;
                if (stream.Length - stream.Position < 2)
                    return false;

                stream.ReadExactly(lenBuf);
                int segLen = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
                int payloadLen = segLen - 2;
                if (payloadLen < 0 || stream.Position + payloadLen > stream.Length)
                    return false;

                if (marker == 0xE1 && !sawExif && payloadLen >= 14)
                {
                    var payload = new byte[payloadLen];
                    stream.ReadExactly(payload);
                    if (payload.AsSpan(0, 6).SequenceEqual("Exif\0\0"u8))
                    {
                        sawExif = true;
                        if (!TryParseExifIfd1Jpeg(payload.AsSpan(6), out foundThumb))
                            return false; // Rotated or no embedded IFD1 JPEG thumbnail
                    }
                }
                else if (IsSofMarker(marker) && payloadLen >= 5)
                {
                    stream.ReadExactly(sofBuf);
                    mainHeight = BinaryPrimitives.ReadUInt16BigEndian(sofBuf.Slice(1, 2));
                    mainWidth = BinaryPrimitives.ReadUInt16BigEndian(sofBuf.Slice(3, 2));
                    stream.Position += payloadLen - 5;
                    if (foundThumb is not null && mainWidth > 0 && mainHeight > 0)
                        break;
                }
                else
                {
                    stream.Position += payloadLen;
                }
            }

            if (foundThumb is null || mainWidth <= 0 || mainHeight <= 0)
                return false;

            exifJpegBytes = foundThumb;
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsSofMarker(int marker) =>
        marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF;

    private static bool TryParseExifIfd1Jpeg(ReadOnlySpan<byte> tiff, out byte[]? thumbBytes)
    {
        thumbBytes = null;
        if (tiff.Length < 8)
            return false;

        bool littleEndian;
        if (tiff[0] == (byte)'I' && tiff[1] == (byte)'I')
            littleEndian = true;
        else if (tiff[0] == (byte)'M' && tiff[1] == (byte)'M')
            littleEndian = false;
        else
            return false;

        if (ReadUInt16(tiff.Slice(2, 2), littleEndian) != 42)
            return false;

        uint ifd0Offset = ReadUInt32(tiff.Slice(4, 4), littleEndian);
        if (ifd0Offset > (uint)tiff.Length - 2)
            return false;

        int pos = (int)ifd0Offset;
        int ifd0Count = ReadUInt16(tiff.Slice(pos, 2), littleEndian);
        pos += 2;
        if ((long)pos + (ifd0Count * 12L) + 4 > tiff.Length)
            return false;

        for (int i = 0; i < ifd0Count; i++)
        {
            int entryPos = pos + (i * 12);
            ushort tag = ReadUInt16(tiff.Slice(entryPos, 2), littleEndian);
            if (tag == 0x0112) // IFD0 Orientation
            {
                ushort orient = ReadUInt16(tiff.Slice(entryPos + 8, 2), littleEndian);
                if (orient != 1)
                    return false;
            }
        }

        uint ifd1Offset = ReadUInt32(tiff.Slice(pos + (ifd0Count * 12), 4), littleEndian);
        if (ifd1Offset == 0 || ifd1Offset > (uint)tiff.Length - 2)
            return false;

        int ifd1Pos = (int)ifd1Offset;
        int ifd1Count = ReadUInt16(tiff.Slice(ifd1Pos, 2), littleEndian);
        ifd1Pos += 2;
        if ((long)ifd1Pos + (ifd1Count * 12L) > tiff.Length)
            return false;

        uint thumbOffset = 0;
        uint thumbLength = 0;
        ushort compression = 6; // Default assume JPEG unless explicitly non-JPEG
        for (int i = 0; i < ifd1Count; i++)
        {
            int entryPos = ifd1Pos + (i * 12);
            ushort tag = ReadUInt16(tiff.Slice(entryPos, 2), littleEndian);
            switch (tag)
            {
                case 0x0103: // Compression
                    compression = ReadUInt16(tiff.Slice(entryPos + 8, 2), littleEndian);
                    break;
                case 0x0112: // IFD1 Orientation
                    ushort ifd1Orient = ReadUInt16(tiff.Slice(entryPos + 8, 2), littleEndian);
                    if (ifd1Orient != 1)
                        return false;
                    break;
                case 0x0201: // JPEGInterchangeFormat
                    thumbOffset = ReadUInt32(tiff.Slice(entryPos + 8, 4), littleEndian);
                    break;
                case 0x0202: // JPEGInterchangeFormatLength
                    thumbLength = ReadUInt32(tiff.Slice(entryPos + 8, 4), littleEndian);
                    break;
            }
        }

        if (compression != 6 || thumbLength < 100 || (ulong)thumbOffset + thumbLength > (ulong)tiff.Length)
            return false;

        var slice = tiff.Slice((int)thumbOffset, (int)thumbLength);
        if (slice[0] != 0xFF || slice[1] != 0xD8)
            return false;

        thumbBytes = slice.ToArray();
        return true;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, bool littleEndian) =>
        littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(data) : BinaryPrimitives.ReadUInt16BigEndian(data);

    private static uint ReadUInt32(ReadOnlySpan<byte> data, bool littleEndian) =>
        littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(data) : BinaryPrimitives.ReadUInt32BigEndian(data);

    private static ThumbnailPixelData? TryGetShellThumbnailPixels(
        string filePath,
        int size,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int coHr = CoInitializeEx(IntPtr.Zero, CoInitMultithreaded);
        bool shouldUninit = coHr is 0 or 1; // S_OK or S_FALSE; never uninit on RPC_E_CHANGED_MODE.
        try
        {
            var iid = ShellItemImageFactoryIid;
            int hr = SHCreateItemFromParsingName(filePath, IntPtr.Zero, ref iid, out var factory);
            if (hr != 0 || factory is null)
                return null;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                uint flags = SiigbfThumbnailOnly | SiigbfBiggerSizeOk;
                hr = factory.GetImage(new NativeSize { cx = size, cy = size }, flags, out var hbm);
                if (hr != 0 || hbm == IntPtr.Zero)
                    return null;

                try
                {
                    if (GetObject(hbm, Marshal.SizeOf<NativeBitmap>(), out var bm) == 0 ||
                        bm.bmWidth <= 0 || bm.bmHeight <= 0)
                        return null;

                    int maxDim = Math.Max(bm.bmWidth, bm.bmHeight);
                    int maxAcceptable = Math.Max(512, size * 2);

                    // If BiggerSizeOk returned an oversized cached frame, retry with ResizeToFit.
                    if (maxDim > maxAcceptable)
                    {
                        DeleteObject(hbm);
                        hbm = IntPtr.Zero;
                        hr = factory.GetImage(
                            new NativeSize { cx = size, cy = size },
                            SiigbfThumbnailOnly | SiigbfResizeToFit,
                            out hbm);
                        if (hr != 0 || hbm == IntPtr.Zero ||
                            GetObject(hbm, Marshal.SizeOf<NativeBitmap>(), out bm) == 0 ||
                            bm.bmWidth <= 0 || bm.bmHeight <= 0)
                            return null;
                    }

                    return ExtractPremultipliedBgra8(hbm, bm.bmWidth, bm.bmHeight);
                }
                finally
                {
                    if (hbm != IntPtr.Zero)
                        DeleteObject(hbm);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (shouldUninit)
                CoUninitialize();
        }
    }

    private static ThumbnailPixelData? ExtractPremultipliedBgra8(IntPtr hbm, int width, int height)
    {
        var pixels = new byte[checked(width * height * 4)];
        var bmi = new NativeBitmapInfoHeader
        {
            biSize = (uint)Marshal.SizeOf<NativeBitmapInfoHeader>(),
            biWidth = width,
            biHeight = -height, // top-down scanlines
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0 // BI_RGB
        };

        var hdc = GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero)
            return null;
        try
        {
            int copied = GetDIBits(hdc, hbm, 0, (uint)height, pixels, ref bmi, 0);
            if (copied == 0)
                return null;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, hdc);
        }

        NormalizeShellBgra8Alpha(pixels);
        return new ThumbnailPixelData(pixels, width, height);
    }

    internal static void NormalizeShellBgra8Alpha(byte[] pixels)
    {
        bool anyNonZeroAlpha = false;
        bool anyNonZeroRgb = false;
        bool anyPartialAlpha = false;
        bool anyUnmaskedZeroAlpha = false;

        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte b = pixels[i];
            byte g = pixels[i + 1];
            byte r = pixels[i + 2];
            byte a = pixels[i + 3];
            if (a == 0)
            {
                if ((b | g | r) != 0)
                {
                    anyNonZeroRgb = true;
                    anyUnmaskedZeroAlpha = true;
                }
            }
            else
            {
                anyNonZeroAlpha = true;
                if (a < 255)
                    anyPartialAlpha = true;
            }
        }

        if (!anyNonZeroAlpha)
        {
            if (anyNonZeroRgb)
            {
                for (int i = 3; i < pixels.Length; i += 4)
                    pixels[i] = 255;
            }
            return;
        }

        if (!anyPartialAlpha && !anyUnmaskedZeroAlpha)
            return;

        // IShellItemImageFactory supplies straight BGRA when alpha is present; premultiply for WriteableBitmap.
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte a = pixels[i + 3];
            if (a == 255) continue;
            if (a == 0)
            {
                pixels[i] = 0;
                pixels[i + 1] = 0;
                pixels[i + 2] = 0;
                continue;
            }

            pixels[i] = (byte)((pixels[i] * a + 127) / 255);
            pixels[i + 1] = (byte)((pixels[i + 1] * a + 127) / 255);
            pixels[i + 2] = (byte)((pixels[i + 2] * a + 127) / 255);
        }
    }

    private static async Task<ThumbnailPixelData?> DecodeEncodedBytesToPixelsAsync(
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer()).AsTask(cancellationToken);
        stream.Seek(0);

        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken);
        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform(),
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask(cancellationToken);

        return new ThumbnailPixelData(
            pixelData.DetachPixelData(),
            checked((int)decoder.OrientedPixelWidth),
            checked((int)decoder.OrientedPixelHeight));
    }

    /// <summary>
    /// Gets thumbnail as encoded bytes (PNG/BMP from cache).
    /// Used by surfaces that load directly into BitmapImage.SetSourceAsync().
    /// </summary>
    public static async Task<byte[]?> GetThumbnailStreamAsync(
        string filePath, int size, CancellationToken cancellationToken = default)
    {
        bool isVideo = FolderScannerService.IsVideoFile(filePath);
        var stopwatch = isVideo ? System.Diagnostics.Stopwatch.StartNew() : null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = await StorageFile.GetFileFromPathAsync(filePath).AsTask(cancellationToken);
            
            // Request cached thumbnail - UseCurrentScale avoids DPI scaling overhead
            using var thumb = await file.GetThumbnailAsync(
                ThumbnailMode.SingleItem,
                (uint)size,
                ThumbnailOptions.UseCurrentScale).AsTask(cancellationToken);
            
            if (thumb == null || thumb.Size == 0)
                return null;
            
            // Return the encoded stream bytes (PNG/BMP from cache)
            var bytes = new byte[thumb.Size];
            await thumb.AsStreamForRead().ReadExactlyAsync(bytes, cancellationToken);
            LogVideoTiming(filePath, size, stopwatch);
            return bytes;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Diagnostics.DebugLog.WriteLine($"WindowsThumbnailService.GetThumbnailStreamAsync failed for {System.IO.Path.GetFileName(filePath)}: {ex.Message}");
            return null;
        }
    }
    
    /// <summary>
    /// Gets thumbnail as decoded BGRA8 pixels. Use this for WriteableBitmap.
    /// </summary>
    public static async Task<(byte[] pixels, int width, int height)?> GenerateThumbnailPixelsAsync(string filePath, int size)
    {
        var result = await GetThumbnailPixelsAsync(filePath, size);
        return result.HasValue ? (result.Value.Pixels, result.Value.Width, result.Value.Height) : null;
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, uint flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBitmap
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        IntPtr pbc,
        ref Guid riid,
        out IShellItemImageFactory ppv);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr hObject, int cbBuffer, out NativeBitmap lpvObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hbm,
        uint start,
        uint cLines,
        byte[] lpvBits,
        ref NativeBitmapInfoHeader lpbmi,
        uint usage);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
}
