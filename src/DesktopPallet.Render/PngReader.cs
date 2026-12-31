using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace DesktopPallet.Render;

/// <summary>解码后的 PNG 图像：8-bit 不透明 RGB（3 字节/像素，行优先）。</summary>
public sealed class PngImage
{
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary>RGB 像素缓冲（长度 = Width × Height × 3）。</summary>
    public byte[] Rgb { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// 极简 PNG 解码器（D1-06 快照像素比对用）：支持 8-bit 灰度 / RGB / 灰度+Alpha / RGBA、非隔行、
/// 全部 5 种扫描行滤波（None/Sub/Up/Average/Paeth）、多个 IDAT；不引入第三方图像包。
/// 调色板（colorType=3）、16-bit、Adam7 隔行不支持（抛 <see cref="InvalidDataException"/>）。
/// </summary>
public static class PngReader
{
    private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    public static PngImage DecodeFile(string path) => Decode(File.ReadAllBytes(path));

    public static PngImage Decode(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (png.Length < 8 || !png.AsSpan(0, 8).SequenceEqual(Signature))
            throw new InvalidDataException("不是 PNG 文件（签名不匹配）");

        int width = 0, height = 0, bitDepth = 0, colorType = -1, interlace = 0;
        bool sawIhdr = false;
        using var idat = new MemoryStream();
        int pos = 8;
        while (pos + 8 <= png.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos, 4));
            if (len < 0 || pos + 12 + len > png.Length)
                throw new InvalidDataException("PNG 数据块越界");
            string type = Encoding.ASCII.GetString(png, pos + 4, 4);
            var data = png.AsSpan(pos + 8, len);
            uint storedCrc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos + 8 + len, 4));
            if (Crc32(png.AsSpan(pos + 4, 4 + len)) != storedCrc)
                throw new InvalidDataException($"PNG 数据块 CRC 校验失败：{type}");
            switch (type)
            {
                case "IHDR":
                    if (len < 13) throw new InvalidDataException("PNG IHDR 长度非法");
                    width = BinaryPrimitives.ReadInt32BigEndian(data[..4]);
                    height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(4, 4));
                    bitDepth = data[8];
                    colorType = data[9];
                    if (data[10] != 0) throw new InvalidDataException("不支持的 PNG 压缩方法");
                    if (data[11] != 0) throw new InvalidDataException("不支持的 PNG 滤波方法");
                    interlace = data[12];
                    sawIhdr = true;
                    break;
                case "IDAT":
                    idat.Write(data);
                    break;
                case "IEND":
                    pos = png.Length;
                    continue;
            }
            pos += 12 + len;
        }
        if (!sawIhdr || width <= 0 || height <= 0)
            throw new InvalidDataException("PNG 缺少有效的 IHDR");
        if (bitDepth != 8)
            throw new InvalidDataException($"不支持的 PNG 位深：{bitDepth}（仅支持 8-bit）");
        if (interlace != 0)
            throw new InvalidDataException("不支持隔行（Adam7）PNG");
        int channels = colorType switch
        {
            0 => 1, // 灰度
            2 => 3, // RGB
            4 => 2, // 灰度 + Alpha
            6 => 4, // RGBA
            _ => throw new InvalidDataException($"不支持的 PNG 颜色类型：{colorType}（支持 0/2/4/6）"),
        };

        int stride = checked(width * channels);
        int expected = checked((stride + 1) * height);
        var raw = new byte[expected];
        idat.Position = 0;
        using (var z = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true))
        {
            int read = 0;
            while (read < expected)
            {
                int n = z.Read(raw, read, expected - read);
                if (n == 0) break;
                read += n;
            }
            if (read != expected)
                throw new InvalidDataException($"PNG 图像数据长度不符：期望 {expected} 字节，实际 {read}");
        }

        // 反滤波（原地按扫描行处理）
        for (int y = 0; y < height; y++)
        {
            int rowStart = y * (stride + 1);
            byte filter = raw[rowStart];
            int baseIdx = rowStart + 1;
            int prevBase = baseIdx - (stride + 1);
            switch (filter)
            {
                case 0:
                    break;
                case 1: // Sub
                    for (int i = channels; i < stride; i++)
                        raw[baseIdx + i] = (byte)(raw[baseIdx + i] + raw[baseIdx + i - channels]);
                    break;
                case 2: // Up
                    if (y > 0)
                        for (int i = 0; i < stride; i++)
                            raw[baseIdx + i] = (byte)(raw[baseIdx + i] + raw[prevBase + i]);
                    break;
                case 3: // Average
                    for (int i = 0; i < stride; i++)
                    {
                        int a = i >= channels ? raw[baseIdx + i - channels] : 0;
                        int b = y > 0 ? raw[prevBase + i] : 0;
                        raw[baseIdx + i] = (byte)(raw[baseIdx + i] + ((a + b) >> 1));
                    }
                    break;
                case 4: // Paeth
                    for (int i = 0; i < stride; i++)
                    {
                        int a = i >= channels ? raw[baseIdx + i - channels] : 0;
                        int b = y > 0 ? raw[prevBase + i] : 0;
                        int c = i >= channels && y > 0 ? raw[prevBase + i - channels] : 0;
                        raw[baseIdx + i] = (byte)(raw[baseIdx + i] + Paeth(a, b, c));
                    }
                    break;
                default:
                    throw new InvalidDataException($"PNG 扫描行滤波类型非法：{filter}");
            }
        }

        var rgb = new byte[checked(width * height * 3)];
        int dst = 0;
        for (int y = 0; y < height; y++)
        {
            int src = y * (stride + 1) + 1;
            for (int x = 0; x < width; x++)
            {
                switch (channels)
                {
                    case 1:
                        byte g = raw[src++];
                        rgb[dst++] = g; rgb[dst++] = g; rgb[dst++] = g;
                        break;
                    case 2:
                        byte ga = raw[src];
                        src += 2;
                        rgb[dst++] = ga; rgb[dst++] = ga; rgb[dst++] = ga;
                        break;
                    case 3:
                        rgb[dst++] = raw[src++];
                        rgb[dst++] = raw[src++];
                        rgb[dst++] = raw[src++];
                        break;
                    case 4:
                        rgb[dst++] = raw[src];
                        rgb[dst++] = raw[src + 1];
                        rgb[dst++] = raw[src + 2];
                        src += 4;
                        break;
                }
            }
        }
        return new PngImage { Width = width, Height = height, Rgb = rgb };
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < bytes.Length; i++)
            crc = CrcTable[(crc ^ bytes[i]) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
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
