using System.Diagnostics;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;
using Vortice.WIC;

namespace DesktopPallet.Host.Widgets;

/// <summary>受限并发的图标/封面图像加载队列（不阻塞 UI 线程）。</summary>
internal sealed class IconLoader
{
    public readonly record struct Update(string Path, ShellImageKind Kind, IconBitmap? Bitmap, int ElapsedMs, int HResult = 0, string Flags = "", bool IsAsset = false);

    private sealed class Request
    {
        public string Path = "";
        public int Size;
        public ShellImageKind Kind;
        public bool CacheOnly;
        public Action<Update>? Done;
        /// <summary>内存封面字节：非空时走内存解码（不经过 Shell 文件缩略图）。</summary>
        public byte[]? CoverBytes;
        /// <summary>包内资源读取器（R1）：在解码工作线程上取字节，避免阻塞 UI 线程。</summary>
        public Func<byte[]>? ReadBytes;
        /// <summary>着色 RGB（0xRRGGBB，0 = 不着色）：解码后对预乘 BGRA 做正片叠底。</summary>
        public uint TintRgb;
        public bool IsAsset;
    }

    private readonly object _gate = new();
    private readonly Queue<Request> _pending = new();
    private int _active;
    private readonly int _maxConcurrency;
    /// <summary>关闭标记：置位后不再接单、队列清空、已排队请求丢弃（退出/销毁窗口时加速收敛）。</summary>
    private volatile bool _closed;

    public IconLoader(int maxConcurrency = 3)
    {
        _maxConcurrency = Math.Max(1, maxConcurrency);
    }

    public void Enqueue(string path, int size, ShellImageKind kind, bool cacheOnly, Action<Update> done)
        => EnqueueCore(new Request { Path = path, Size = size, Kind = kind, CacheOnly = cacheOnly, Done = done });

    /// <summary>入队内存封面解码：按内容键 key 从原始图片字节解码为位图（不落盘、不经 Shell）。</summary>
    /// <summary>关停队列：不再接受新请求，清空待处理队列（正在执行的单个请求自然结束）。</summary>
    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _pending.Clear();
        }
    }

    public void EnqueueMemoryCover(string key, int size, byte[] bytes, Action<Update> done)
        => EnqueueCore(new Request { Path = key, Size = size, Kind = ShellImageKind.ThumbnailOnly, CoverBytes = bytes, Done = done });

    /// <summary>入队包内图片资源（R1）：工作线程读取字节并 WIC 解码；TintRgb 非 0 时按主题令牌着色。</summary>
    public void EnqueueAsset(string key, Func<byte[]> readBytes, int size, uint tintRgb, Action<Update> done)
        => EnqueueCore(new Request
        {
            Path = key, Size = Math.Max(1, size), Kind = ShellImageKind.ThumbnailOnly,
            ReadBytes = readBytes, TintRgb = tintRgb, IsAsset = true, Done = done,
        });

    private void EnqueueCore(Request request)
    {
        if (_closed) return;
        lock (_gate)
        {
            if (_closed) return;
            _pending.Enqueue(request);
            if (_active < _maxConcurrency)
            {
                _active++;
                ThreadPool.QueueUserWorkItem(static state => ((IconLoader)state!).Worker(), this);
            }
        }
    }

    private void Worker()
    {
        // 工作线程需自行初始化 COM（MTA），否则 SHCreateItemFromParsingName / WIC 返回 CO_E_NOTINITIALIZED
        Win32.CoInitializeEx(IntPtr.Zero, 0x0);
        try
        {
            WorkerLoop();
        }
        finally
        {
            Win32.CoUninitialize();
        }
    }

    private void WorkerLoop()
    {
        while (true)
        {
            Request req;
            lock (_gate)
            {
                if (_closed || _pending.Count == 0)
                {
                    _active--;
                    return;
                }
                req = _pending.Dequeue();
            }

            var sw = Stopwatch.StartNew();
            IconBitmap? bitmap = null;
            int hresult = 0;
            string flagsText = "";
            if (req.ReadBytes != null)
            {
                // 包内图片资源（R1）：先取字节再 WIC 解码（可带着色令牌），失败按资源占位降级。
                try
                {
                    byte[] bytes = req.ReadBytes();
                    bitmap = DecodeImageBytes(bytes, req.Size, req.TintRgb, out hresult);
                }
                catch
                {
                    bitmap = null;
                }
                flagsText = req.TintRgb != 0 ? "asset-decode+tint" : "asset-decode";
            }
            else if (req.CoverBytes != null)
            {
                // 内存封面：WIC 直接解码原始图片字节（jpeg/png/webp/bmp），不写磁盘
                try
                {
                    bitmap = DecodeImageBytes(req.CoverBytes, req.Size, 0, out hresult);
                }
                catch
                {
                    bitmap = null;
                }
                flagsText = "mem-decode";
            }
            else
            {
                try
                {
                    // Shell 对尚未就绪的图标返回 E_PENDING(0x8000000A)：短暂退避后重试，不视为最终失败
                    for (int attempt = 0; attempt < 4; attempt++)
                    {
                        var result = ShellBridge.GetShellImage(req.Path, req.Size, req.Kind, req.CacheOnly);
                        hresult = result.HResult;
                        flagsText = result.Flags;
                        if (result.Success && result.HBitmap != IntPtr.Zero)
                        {
                            try
                            {
                                bitmap = IconBitmap.FromHBitmap(result.HBitmap);
                            }
                            catch
                            {
                                bitmap = null;
                            }
                            Win32.DeleteObject(result.HBitmap);
                            if (bitmap != null) break;
                        }
                        if (hresult != unchecked((int)0x8000000A) || _closed) break;
                        Thread.Sleep(60 * (attempt + 1));
                    }
                }
                catch
                {
                    bitmap = null;
                }
            }

            try
            {
                req.Done?.Invoke(new Update(req.Path, req.Kind, bitmap, (int)sw.Elapsed.TotalMilliseconds, hresult, flagsText, req.IsAsset));
            }
            catch
            {
                // UI 已销毁等场景忽略
            }
        }
    }

    // ---------------- 内存封面解码（WIC，不落盘） ----------------

    /// <summary>
    /// 把原始图片字节解码为预乘 BGRA 位图（可选缩放到 maxSize 以内），失败返回 null。
    /// tintRgb 非 0 时对预乘像素做正片叠底着色（单色透明蒙版 → 主题色图标）。
    /// </summary>
    public static IconBitmap? DecodeAssetSync(byte[]? bytes, int maxSize, uint tintRgb, out int hresult)
        => DecodeImageBytes(bytes, maxSize, tintRgb, out hresult);

    private static IconBitmap? DecodeImageBytes(byte[]? bytes, int maxSize, uint tintRgb, out int hresult)
    {
        hresult = 0;
        if (bytes == null || bytes.Length == 0) return null;
        try
        {
            using var factory = new IWICImagingFactory();
            using var stream = factory.CreateStream(bytes);
            using var decoder = factory.CreateDecoderFromStream(stream, DecodeOptions.CacheOnDemand);
            if (decoder.FrameCount == 0) return null;
            using var frame = decoder.GetFrame(0);
            using var converter = factory.CreateFormatConverter();
            converter.Initialize(frame, PixelFormat.Format32bppPBGRA);

            var size = converter.Size;
            int srcW = (int)size.Width, srcH = (int)size.Height;
            if (srcW <= 0 || srcH <= 0 || srcW > 4096 || srcH > 4096) return null;

            int w = srcW, h = srcH;
            if (maxSize > 0 && (srcW > maxSize || srcH > maxSize))
            {
                // 等比缩放到 maxSize 以内（复用 WIC 缩放器，Fant 插值）
                double scale = Math.Min((double)maxSize / srcW, (double)maxSize / srcH);
                w = Math.Max(1, (int)Math.Round(srcW * scale));
                h = Math.Max(1, (int)Math.Round(srcH * scale));
                using var scaler = factory.CreateBitmapScaler();
                scaler.Initialize(converter, (uint)w, (uint)h, BitmapInterpolationMode.Fant);
                var pixels = new byte[w * h * 4];
                scaler.CopyPixels((uint)(w * 4), pixels);
                ApplyTint(pixels, tintRgb);
                return IconBitmap.FromBgra(w, h, pixels);
            }
            else
            {
                var pixels = new byte[w * h * 4];
                converter.CopyPixels((uint)(w * 4), pixels);
                ApplyTint(pixels, tintRgb);
                return IconBitmap.FromBgra(w, h, pixels);
            }
        }
        catch (Exception ex)
        {
            hresult = ex.HResult;
            return null;
        }
    }

    /// <summary>对预乘 BGRA 像素做正片叠底着色（tintRgb = 0xRRGGBB；0 或空像素跳过）。</summary>
    private static void ApplyTint(byte[] pixels, uint tintRgb)
    {
        if (tintRgb == 0) return;
        byte tr = (byte)((tintRgb >> 16) & 0xFF);
        byte tg = (byte)((tintRgb >> 8) & 0xFF);
        byte tb = (byte)(tintRgb & 0xFF);
        for (int i = 0; i + 3 < pixels.Length; i += 4)
        {
            byte a = pixels[i + 3];
            if (a == 0) continue;
            pixels[i] = (byte)((pixels[i] * tb + 127) / 255);
            pixels[i + 1] = (byte)((pixels[i + 1] * tg + 127) / 255);
            pixels[i + 2] = (byte)((pixels[i + 2] * tr + 127) / 255);
        }
    }
}
