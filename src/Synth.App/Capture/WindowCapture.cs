using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Synth.Capture;

public static class WindowCapture
{
    public static string ForegroundAppId(IntPtr targetWindow = default)
    {
        var window = targetWindow != IntPtr.Zero ? targetWindow : GetForegroundWindow();
        if (window == IntPtr.Zero || window == GetDesktopWindow() || window == GetShellWindow() ||
            GetWindowThreadProcessId(window, out var pid) == 0)
            throw new InvalidOperationException("Focus an app window before using the shortcut.");
        try
        {
            using var process = Process.GetProcessById((int)pid);
            try
            {
                var path = process.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(path)) return path.ToLowerInvariant();
            }
            catch (System.ComponentModel.Win32Exception) { }
            return process.ProcessName.ToLowerInvariant() + ".exe";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException("Could not identify the focused app. Try again.", ex);
        }
    }

    private const int OutputEdge = 1920;
    private const uint PrintFullContent = 2;
    private const uint ExtendedFrameBounds = 9;
    private const int MaxFileSize = 32 * 1024 * 1024;
    private static int _captureInFlight;
    private static readonly Lazy<ImageCodecInfo> Jpeg = new(() =>
        ImageCodecInfo.GetImageEncoders().First(codec => codec.FormatID == ImageFormat.Jpeg.Guid));

    public static async Task<byte[]> CaptureAsync(int quality, CancellationToken token, IntPtr targetWindow = default)
    {
        token.ThrowIfCancellationRequested();
        // Snapshot identity on the caller's thread, before the pet appears or focus moves.
        IntPtr target = targetWindow != IntPtr.Zero ? targetWindow : GetForegroundWindow();
        if (target == IntPtr.Zero || target == GetDesktopWindow() || target == GetShellWindow())
            throw new InvalidOperationException("Focus an app window before using the shortcut.");
        uint threadId = GetWindowThreadProcessId(target, out uint processId);
        if (threadId == 0) throw new InvalidOperationException("The focused window is no longer available.");

        // PrintWindow is a synchronous cross-process call. Never block the UI on a
        // stalled app, and never build up more than one outstanding native capture.
        var work = Task.Run(() =>
        {
            if (Interlocked.CompareExchange(ref _captureInFlight, 1, 0) != 0)
                throw new InvalidOperationException("The previous window is still processing its screenshot.");
            try
            {
                token.ThrowIfCancellationRequested();
                if (GetWindowThreadProcessId(target, out uint owner) != threadId || owner != processId
                    || !IsWindowVisible(target) || IsIconic(target) || !GetWindowRect(target, out var bounds))
                    throw new InvalidOperationException("Keep the focused window open and visible during capture.");
                if (GetWindowDisplayAffinity(target, out uint affinity) && affinity != 0)
                    throw new InvalidOperationException("This window does not allow screenshots.");
                if (IsHungAppWindow(target))
                    throw new InvalidOperationException("The focused app isnâ€™t responding. Try again when itâ€™s ready.");

                return CaptureWindow(target, bounds, quality, token);
            }
            finally
            {
                Volatile.Write(ref _captureInFlight, 0);
            }
        }, token);

        try
        {
            return await work.WaitAsync(TimeSpan.FromSeconds(6), token).ConfigureAwait(false);
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException("The focused window took too long to provide a screenshot.", error);
        }
    }

    private static byte[] CaptureWindow(IntPtr target, NativeRect bounds, int quality, CancellationToken token)
    {
        // The app is PerMonitorV2, so both sets of bounds use physical pixels.
        var outer = bounds.ToRectangle();
        CheckDimensions(outer.Width, outer.Height);
        var crop = new Rectangle(Point.Empty, outer.Size);
        if (DwmGetWindowAttribute(target, ExtendedFrameBounds, out var frame, Marshal.SizeOf<NativeRect>()) == 0)
        {
            var visible = Rectangle.Intersect(outer, frame.ToRectangle());
            if (visible.Width > 0 && visible.Height > 0)
                crop = new Rectangle(visible.Left - outer.Left, visible.Top - outer.Top, visible.Width, visible.Height);
        }

        using var pixels = new Bitmap(outer.Width, outer.Height, PixelFormat.Format32bppRgb);
        using (var draw = Graphics.FromImage(pixels))
        {
            // Only the target window paints this DC. A desktop fallback could leak
            // unrelated windows or the overlay, so capture failure is surfaced.
            token.ThrowIfCancellationRequested();
            IntPtr dc = draw.GetHdc();
            try
            {
                if (!PrintWindow(target, dc, PrintFullContent))
                    throw new InvalidOperationException("The focused window couldnâ€™t provide a screenshot.");
            }
            finally
            {
                draw.ReleaseHdc(dc);
            }
        }
        token.ThrowIfCancellationRequested();
        return Encode(pixels, crop, quality, token, rejectBlank: true);
    }

    public static Task<byte[]> LoadImageAsync(string path, int quality, CancellationToken token) =>
        Task.Run(() =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > MaxFileSize)
                throw new InvalidDataException("Choose a non-empty image up to 32 MB.");
            token.ThrowIfCancellationRequested();
            try
            {
                using var source = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);
                if (source is not Bitmap bitmap)
                    throw new InvalidDataException("Choose a bitmap image such as PNG or JPEG.");
                CheckDimensions(bitmap.Width, bitmap.Height);
                ApplyOrientation(bitmap);
                token.ThrowIfCancellationRequested();
                return Encode(bitmap, new Rectangle(Point.Empty, bitmap.Size), quality, token, rejectBlank: false);
            }
            catch (Exception error) when (error is ArgumentException or ExternalException)
            {
                throw new InvalidDataException("This image couldnâ€™t be decoded. Try a PNG or JPEG file.", error);
            }
        }, token);

    private static void CheckDimensions(int width, int height)
    {
        if (width is <= 0 or > 16_384 || height is <= 0 or > 16_384 || (long)width * height > 40_000_000)
            throw new InvalidDataException("The image must be at most 40 megapixels and 16,384 pixels per side.");
    }

    private static void ApplyOrientation(Bitmap bitmap)
    {
        const int orientation = 0x0112;
        if (!bitmap.PropertyIdList.Contains(orientation)) return;
        if (bitmap.GetPropertyItem(orientation)?.Value is not { Length: >= 2 } value) return;
        var transform = BitConverter.ToUInt16(value, 0) switch
        {
            2 => RotateFlipType.RotateNoneFlipX,
            3 => RotateFlipType.Rotate180FlipNone,
            4 => RotateFlipType.RotateNoneFlipY,
            5 => RotateFlipType.Rotate90FlipX,
            6 => RotateFlipType.Rotate90FlipNone,
            7 => RotateFlipType.Rotate270FlipX,
            8 => RotateFlipType.Rotate270FlipNone,
            _ => RotateFlipType.RotateNoneFlipNone
        };
        if (transform != RotateFlipType.RotateNoneFlipNone) bitmap.RotateFlip(transform);
    }

    private static byte[] Encode(Bitmap source, Rectangle crop, int quality, CancellationToken token, bool rejectBlank)
    {
        double scale = Math.Min(1, (double)OutputEdge / Math.Max(crop.Width, crop.Height));
        int width = Math.Max(1, (int)Math.Round(crop.Width * scale));
        int height = Math.Max(1, (int)Math.Round(crop.Height * scale));

        // Rendering into a new bitmap also strips EXIF, GPS and embedded thumbnails.
        using var output = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var draw = Graphics.FromImage(output))
        using (var attributes = new ImageAttributes())
        {
            draw.Clear(Color.White);
            draw.InterpolationMode = scale < 1 ? InterpolationMode.HighQualityBicubic : InterpolationMode.NearestNeighbor;
            draw.PixelOffsetMode = PixelOffsetMode.Half;
            attributes.SetWrapMode(WrapMode.TileFlipXY);
            draw.DrawImage(source, new Rectangle(0, 0, width, height), crop.X, crop.Y, crop.Width, crop.Height,
                GraphicsUnit.Pixel, attributes);
        }
        token.ThrowIfCancellationRequested();
        if (rejectBlank && IsBlack(output))
            throw new InvalidOperationException("This window returned a black screenshot. It may use protected content.");

        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, (long)Math.Clamp(quality, 1, 100));
        using var stream = new MemoryStream();
        output.Save(stream, Jpeg.Value, parameters);
        token.ThrowIfCancellationRequested();
        return stream.ToArray();
    }

    private static bool IsBlack(Bitmap image)
    {
        // Normal screenshots nearly always exit at the first pixel. Verify every
        // row for dark terminal windows with only a few visible characters.
        if (image.GetPixel(0, 0).ToArgb() != Color.Black.ToArgb()) return false;
        var bits = image.LockBits(new Rectangle(Point.Empty, image.Size),
            ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var row = new byte[bits.Width * 3];
            for (int y = 0; y < bits.Height; y++)
            {
                Marshal.Copy(bits.Scan0 + y * bits.Stride, row, 0, row.Length);
                if (row.AsSpan().ContainsAnyExcept((byte)0)) return false;
            }
            return true;
        }
        finally
        {
            image.UnlockBits(bits);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);

    [DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);

    [DllImport("user32.dll")]
    private static extern bool IsHungAppWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out NativeRect value, int size);
}

