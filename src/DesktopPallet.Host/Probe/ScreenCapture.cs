using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Probe;

/// <summary>屏幕截图（GDI BitBlt → 24bpp BMP），用于验证桌面层渲染效果。</summary>
internal static class ScreenCapture
{
    public static string Capture(string path, int x, int y, int w, int h)
    {
        var screenDc = Win32.GetDC(IntPtr.Zero);
        var memDc = Win32.CreateCompatibleDC(screenDc);
        var bmp = Win32.CreateCompatibleBitmap(screenDc, w, h);
        var old = Win32.SelectObject(memDc, bmp);
        try
        {
            if (!Win32.BitBlt(memDc, 0, 0, w, h, screenDc, x, y, Win32.SRCCOPY))
            {
                return "BitBlt failed";
            }

            var pixels = new byte[w * h * 4];
            var bmi = new Win32.BITMAPINFOHEADER
            {
                biSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = Win32.BI_RGB,
            };
            if (Win32.GetDIBits(memDc, bmp, 0, (uint)h, pixels, ref bmi, Win32.DIB_RGB_COLORS) == 0)
            {
                return "GetDIBits failed";
            }

            int stride = (w * 3 + 3) & ~3;
            int pixelBytes = stride * h;
            var data = new byte[54 + pixelBytes];
            data[0] = (byte)'B'; data[1] = (byte)'M';
            BitConverter.TryWriteBytes(data.AsSpan(2), data.Length);
            BitConverter.TryWriteBytes(data.AsSpan(10), 54);
            BitConverter.TryWriteBytes(data.AsSpan(14), 40);
            BitConverter.TryWriteBytes(data.AsSpan(18), w);
            BitConverter.TryWriteBytes(data.AsSpan(22), h);
            BitConverter.TryWriteBytes(data.AsSpan(26), (short)1);
            BitConverter.TryWriteBytes(data.AsSpan(28), (short)24);
            BitConverter.TryWriteBytes(data.AsSpan(34), pixelBytes);
            for (int row = 0; row < h; row++)
            {
                int dst = 54 + (h - 1 - row) * stride;
                for (int col = 0; col < w; col++)
                {
                    int si = (row * w + col) * 4;
                    data[dst + col * 3] = pixels[si];
                    data[dst + col * 3 + 1] = pixels[si + 1];
                    data[dst + col * 3 + 2] = pixels[si + 2];
                }
            }
            File.WriteAllBytes(path, data);
            return "";
        }
        finally
        {
            Win32.SelectObject(memDc, old);
            Win32.DeleteObject(bmp);
            Win32.DeleteDC(memDc);
            Win32.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
