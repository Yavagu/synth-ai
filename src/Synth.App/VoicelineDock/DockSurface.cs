using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Synth.VoicelineDock;

// A reusable, premultiplied BGRA surface keeps the dock edges and shadow translucent.
internal sealed class DockSurface : IDisposable
{
    readonly nint dc, dib, previous, bits;
    readonly Size size;
    public Size Size => size;

    public DockSurface(Size size)
    {
        this.size = size;
        var info = new BitmapHeader { Size = 40, Width = size.Width, Height = -size.Height, Planes = 1, Bits = 32 };
        dc = CreateCompatibleDC(0);
        if (dc == 0) throw new Win32Exception();
        dib = CreateDIBSection(dc, ref info, 0, out bits, 0, 0);
        if (dib != 0) previous = SelectObject(dc, dib);
        if (previous == 0)
        {
            var failure = new Win32Exception();
            Dispose();
            throw failure;
        }
    }

    public void Present(nint handle, Point at, Action<Bitmap> draw)
    {
        using (var bitmap = new Bitmap(size.Width, size.Height, size.Width * 4, PixelFormat.Format32bppPArgb, bits))
            draw(bitmap);
        Update(handle, at, 255);
    }

    void Update(nint handle, Point at, byte alpha)
    {
        var blend = new Blend { Alpha = alpha, Format = 1 };
        var origin = Point.Empty;
        var extent = size;
        if (!UpdateLayeredWindow(handle, 0, ref at, ref extent, dc, ref origin, 0, ref blend, 2))
            throw new Win32Exception();
    }

    public void Dispose()
    {
        if (previous != 0) SelectObject(dc, previous);
        if (dib != 0) DeleteObject(dib);
        DeleteDC(dc);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapHeader
    {
        public int Size, Width, Height;
        public short Planes, Bits;
        public int Compression, ImageSize, XPels, YPels, Colors, Important;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Blend { public byte Operation, Flags, Alpha, Format; }

    [DllImport("gdi32.dll", SetLastError = true)] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll", SetLastError = true)] static extern nint CreateDIBSection(nint dc,
        ref BitmapHeader info, uint usage, out nint data, nint section, uint offset);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("user32.dll", SetLastError = true)] static extern bool UpdateLayeredWindow(nint window, nint desktop,
        ref Point at, ref Size size, nint source, ref Point origin, uint key, ref Blend blend, uint flags);
}
