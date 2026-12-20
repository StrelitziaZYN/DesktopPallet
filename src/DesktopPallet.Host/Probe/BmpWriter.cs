using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Probe;

internal static class BmpWriter
{
    /// <summary>把图标合成到棋盘格背景并保存为 24bpp BMP，便于肉眼检查透明通道是否正确。</summary>
    public static void SaveComposite(IconBitmap bmp, string path)
    {
        int w = bmp.Width, h = bmp.Height;
        int stride = (w * 3 + 3) & ~3;
        int pixelBytes = stride * h;
        int fileSize = 54 + pixelBytes;
        var data = new byte[fileSize];

        // BITMAPFILEHEADER
        data[0] = (byte)'B';
        data[1] = (byte)'M';
        BitConverter.TryWriteBytes(data.AsSpan(2), fileSize);
        BitConverter.TryWriteBytes(data.AsSpan(10), 54);
        // BITMAPINFOHEADER
        BitConverter.TryWriteBytes(data.AsSpan(14), 40);
        BitConverter.TryWriteBytes(data.AsSpan(18), w);
        BitConverter.TryWriteBytes(data.AsSpan(22), h);
        BitConverter.TryWriteBytes(data.AsSpan(26), (short)1);
        BitConverter.TryWriteBytes(data.AsSpan(28), (short)24);
        BitConverter.TryWriteBytes(data.AsSpan(34), pixelBytes);

        for (int y = 0; y < h; y++)
        {
            int dstRow = 54 + (h - 1 - y) * stride;
            for (int x = 0; x < w; x++)
            {
                int si = (y * w + x) * 4;
                int b = bmp.Pixels[si], g = bmp.Pixels[si + 1], r = bmp.Pixels[si + 2], a = bmp.Pixels[si + 3];
                int bg = ((x / 8 + y / 8) & 1) == 0 ? 238 : 51;
                int inv = 255 - a;
                int ob = Math.Min(255, b + bg * inv / 255);
                int og = Math.Min(255, g + bg * inv / 255);
                int or = Math.Min(255, r + bg * inv / 255);
                int di = dstRow + x * 3;
                data[di] = (byte)ob;
                data[di + 1] = (byte)og;
                data[di + 2] = (byte)or;
            }
        }

        File.WriteAllBytes(path, data);
    }
}
