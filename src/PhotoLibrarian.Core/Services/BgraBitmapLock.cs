// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using WinRT;

namespace PhotoLibrarian.Core.Services;

/// <summary>Row access for an owned SoftwareBitmap, without making another image-size copy.</summary>
internal sealed unsafe class BgraBitmapLock : IDisposable
{
    private static readonly Guid MemoryBufferByteAccess = new("5b0d3235-4dba-4d44-865e-8f1d0e4fd04d");
    private readonly BitmapBuffer _buffer;
    private readonly Windows.Foundation.IMemoryBufferReference _reference;
    private readonly BitmapPlaneDescription _plane;
    private byte* _data;

    internal BgraBitmapLock(SoftwareBitmap bitmap, BitmapBufferAccessMode mode)
    {
        if (bitmap.BitmapPixelFormat != BitmapPixelFormat.Bgra8)
            throw new InvalidDataException("Expected a BGRA bitmap.");
        _buffer = bitmap.LockBuffer(mode);
        try
        {
            _reference = _buffer.CreateReference();
            try
            {
                _plane = _buffer.GetPlaneDescription(0);
                using var access = ((IWinRTObject)_reference).NativeObject.As(MemoryBufferByteAccess);
                var vtable = *(nint**)access.ThisPtr;
                var getBuffer = (delegate* unmanaged[Stdcall]<nint, byte**, uint*, int>)vtable[3];
                byte* data = null;
                uint capacity = 0;
                Marshal.ThrowExceptionForHR(getBuffer(access.ThisPtr, &data, &capacity));
                long rowBytes = (long)bitmap.PixelWidth * 4;
                if (data == null || _plane.StartIndex < 0 || _plane.Width != bitmap.PixelWidth ||
                    _plane.Height != bitmap.PixelHeight || _plane.Stride < rowBytes ||
                    _plane.StartIndex + (long)(_plane.Height - 1) * _plane.Stride + rowBytes > capacity)
                    throw new InvalidDataException("The locked bitmap has an invalid pixel layout.");
                _data = data + _plane.StartIndex;
            }
            catch
            {
                _reference.Dispose();
                throw;
            }
        }
        catch
        {
            _buffer.Dispose();
            throw;
        }
    }

    internal Span<byte> Row(int y)
    {
        ObjectDisposedException.ThrowIf(_data == null, this);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, _plane.Height);
        return new Span<byte>(_data + (long)y * _plane.Stride, checked(_plane.Width * 4));
    }

    public void Dispose()
    {
        if (_data == null) return;
        _data = null;
        _reference.Dispose();
        _buffer.Dispose();
    }
}
