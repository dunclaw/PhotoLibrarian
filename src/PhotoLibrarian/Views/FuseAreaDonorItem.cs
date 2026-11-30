// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using PhotoLibrarian.ViewModels;

namespace PhotoLibrarian.Views;

public sealed partial class FuseAreaDonorItem(PhotoFuseAreaDonor donor)
{
    public PhotoFuseAreaDonor Donor => donor;
    public string FileName => donor.FileName;
    public WriteableBitmap Before => CreateBitmap(donor.Thumbnail.Original);
    public WriteableBitmap After => CreateBitmap(donor.Thumbnail.Result);

    private WriteableBitmap CreateBitmap(byte[] pixels)
    {
        var bitmap = new WriteableBitmap(donor.Thumbnail.Width, donor.Thumbnail.Height);
        using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(pixels);
        bitmap.Invalidate();
        return bitmap;
    }
}
