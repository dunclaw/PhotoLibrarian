// Copyright (c) Duncan Lawler. All Rights Reserved.
using Vortice.MediaFoundation;
using Windows.Media.MediaProperties;
using static Vortice.MediaFoundation.MediaFactory;

namespace PhotoLibrarian.Core.Services;

internal readonly record struct VideoColorMetadata(
    uint Range, uint Matrix, uint Primaries, uint Transfer, uint ChromaSiting)
{
    // MF_MT_VIDEO_PRIMARIES and MF_MT_TRANSFER_FUNCTION are not exposed by Vortice.
    private static readonly Guid PrimariesKey = new("DBFBE4D7-0740-4EE0-8192-850AB0E21935");
    private static readonly Guid TransferKey = new("5FB0FCE9-BE5C-4935-A811-EC838F8EED93");

    // Media Foundation's SDR BT.601/709 and SMPTE 240M descriptions, or unspecified.
    // No RGB conversion takes place, so an unspecified matrix/primaries can stay unspecified.
    public bool IsSupportedDescription => Matrix <= 3 && (Primaries is 0 or >= 2 and <= 8) &&
        Transfer is <= 8 or 11;

    public static VideoColorMetadata Read(IMFMediaType type) => new(
        GetAttribute(type, MediaTypeAttributeKeys.VideoNominalRange),
        GetAttribute(type, MediaTypeAttributeKeys.YuvMatrix),
        GetAttribute(type, PrimariesKey),
        GetAttribute(type, TransferKey),
        GetAttribute(type, MediaTypeAttributeKeys.VideoChromaSiting));

    public VideoColorMetadata Resolve(VideoColorMetadata native, Guid subtype) => new(
        Prefer(Range, Prefer(native.Range, DefaultRange(subtype))),
        Prefer(Matrix, native.Matrix), Prefer(Primaries, native.Primaries),
        Prefer(Transfer, native.Transfer), Prefer(ChromaSiting, native.ChromaSiting));

    public void SetOn(VideoEncodingProperties video)
    {
        SetAttribute(MediaTypeAttributeKeys.VideoNominalRange, Range);
        SetAttribute(MediaTypeAttributeKeys.YuvMatrix, Matrix);
        SetAttribute(PrimariesKey, Primaries);
        SetAttribute(TransferKey, Transfer);
        SetAttribute(MediaTypeAttributeKeys.VideoChromaSiting, ChromaSiting);

        void SetAttribute(Guid key, uint value)
        {
            if (value != 0) video.Properties[key] = value;
        }
    }

    public bool IsPreservedIn(VideoColorMetadata other) =>
        (Range == 0 || Range == other.Range) &&
        (Matrix == 0 || Matrix == other.Matrix) &&
        (Primaries == 0 || Primaries == other.Primaries) &&
        (Transfer == 0 || Transfer == other.Transfer) &&
        (ChromaSiting == 0 || ChromaSiting == other.ChromaSiting);

    public static VideoColorMetadata ReadEncoded(string path)
    {
        MFStartup().CheckError();
        try
        {
            using var reader = MFCreateSourceReaderFromURL(path, null);
            using var type = reader.GetNativeMediaType(SourceReaderIndex.FirstVideoStream, 0);
            return Read(type).Resolve(default, type.GetGUID(MediaTypeAttributeKeys.Subtype));
        }
        finally
        {
            MFShutdown().CheckError();
        }
    }

    private static uint GetAttribute(IMFMediaType type, Guid key) =>
        type.GetUInt32(key, out uint value).Success ? value : 0;

    private static uint Prefer(uint value, uint fallback) => value != 0 ? value : fallback;

    // AVC and HEVC define an absent video_full_range_flag as zero. Don't apply that
    // convention to other codecs if neither the negotiated nor the native type gives a range.
    private static uint DefaultRange(Guid subtype) =>
        subtype == VideoFormatGuids.H264 || subtype == VideoFormatGuids.Hevc ||
        subtype == VideoFormatGuids.HevcEs ? 2u : 0u;
}
