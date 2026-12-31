using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace DesktopPallet.Render;

/// <summary>
/// 极简 PNG 编码器（D1-05）：8-bit RGB（color type 2）、filter 0、单 IDAT、zlib（内置 ZLibStream）。
/// 不引入第三方图像包；同一运行时版本内输出字节稳定（无时间戳/文本块等易变 chunk）。
/// </summary>
internal static class PngWriter
{
    private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>BGRA（D2D/DIB 原生顺序，4 字节/像素）→ 不透明 RGB PNG。</summary>
    public static byte[] EncodeRgbFromBgra(int width, int height, ReadOnlySpan<byte> bgra)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "PNG 宽高必须为正数");
        int stride = width * 3;
        // 过滤扫描行：每行首字节 filter=0（None）+ RGB 数据
        var raw = new byte[checked((stride + 1) * height)];
        int di = 0;
        int si = 0;
        for (int y = 0; y < height; y++)
        {
            raw[di++] = 0;
            int rowEnd = si + width * 4;
            for (; si < rowEnd; si += 4)
            {
                // BGRA → RGB（忽略 alpha：画布背景恒为不透明）
                raw[di++] = bgra[si + 2];
                raw[di++] = bgra[si + 1];
                raw[di++] = bgra[si];
            }
        }
        return Wrap(width, height, raw);
    }

    /// <summary>不透明 8-bit RGB（3 字节/像素）→ PNG（filter 0）。</summary>
    public static byte[] EncodeRgb(int width, int height, ReadOnlySpan<byte> rgb)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "PNG 宽高必须为正数");
        int stride = width * 3;
        if (rgb.Length < stride * height)
            throw new ArgumentException("RGB 缓冲区长度不足", nameof(rgb));
        var raw = new byte[checked((stride + 1) * height)];
        int di = 0;
        for (int y = 0; y < height; y++)
        {
            raw[di++] = 0;
            rgb.Slice(y * stride, stride).CopyTo(raw.AsSpan(di));
            di += stride;
        }
        return Wrap(width, height, raw);
    }

    private static byte[] Wrap(int width, int height, ReadOnlySpan<byte> raw)
    {
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                z.Write(raw);
            compressed = ms.ToArray();
        }

        using var output = new MemoryStream();
        output.Write(Signature, 0, Signature.Length);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), height);
        ihdr[8] = 8;   // bit depth
        ihdr[9] = 2;   // color type: RGB
        ihdr[10] = 0;  // compression: deflate
        ihdr[11] = 0;  // filter method 0
        ihdr[12] = 0;  // interlace: none
        WriteChunk(output, "IHDR", ihdr);

        WriteChunk(output, "IDAT", compressed);
        WriteChunk(output, "IEND", ReadOnlySpan<byte>.Empty);
        return output.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        stream.Write(len);

        Span<byte> typeBytes = stackalloc byte[4];
        Encoding.ASCII.GetBytes(type, typeBytes);
        stream.Write(typeBytes);
        if (!data.IsEmpty) stream.Write(data);

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, typeBytes);
        crc = UpdateCrc(crc, data);
        crc ^= 0xFFFFFFFFu;

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
            crc = CrcTable[(crc ^ bytes[i]) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
