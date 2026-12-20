using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace DesktopPallet.Widget.Sample;

/// <summary>
/// 示例外部 widget：系统资源托盘（CPU / 内存 / 磁盘）。
/// 完全按 DesktopPallet.Core.Widgets.WidgetAbi 定义的 C ABI 独立实现，
/// 不引用 core 程序集、不依赖任何源码目录结构——编译为原生 DLL 后
/// 放到 widgets/system-resource/ 即被 core 自动发现加载。
///
/// 双通道渲染（ABI 2）：
///   · dpw_frame      —— 旧版 display-list 通道（保留，ABI 1 宿主仍可用）
///   · dpw_canvas_draw—— 内容区自绘通道：把预乘 BGRA 像素写入 core 下发的
///                        共享内存段（MapName），并返回热点区域供点击命中。
/// </summary>
public static unsafe class SampleWidget
{
    // 与 core 保持一致的 ABI 版本（契约值，故意硬编码以证明无源码依赖）
    private const int AbiVersion = 2;

    // 授权能力：渲染 + 交互 + 定时 + 主题 + 画布
    private const int CapRender = 1 << 0;
    private const int CapInteract = 1 << 1;
    private const int CapTimer = 1 << 2;
    private const int CapTheme = 1 << 5;
    private const int CapCanvas = 1 << 6;

    private static int _seq;
    private static int _granted = CapRender;
    private static string _theme = "system";

    // 画布 unchanged 去重：内容键不变时回复 unchanged=true，由 core 复用上一帧
    private static string _lastCanvasKey = "";

    // ---- 导出函数（Cdecl，供 core 绑定）----

    [UnmanagedCallersOnly(EntryPoint = "dpw_abi_version", CallConvs = [typeof(CallConvCdecl)])]
    public static int dpw_abi_version() => AbiVersion;

    [UnmanagedCallersOnly(EntryPoint = "dpw_describe", CallConvs = [typeof(CallConvCdecl)])]
    public static int dpw_describe(byte* buf, int cap) =>
        Write(
            "{\"id\":\"sample.system-resource\",\"displayName\":\"系统资源\"," +
            "\"kind\":\"system-resource\",\"abiVersion\":2,\"capabilities\":" + (CapRender | CapInteract | CapTimer | CapTheme | CapCanvas) + "," +
            "\"columns\":3,\"rows\":3,\"intervalMs\":2000}", buf, cap);

    [UnmanagedCallersOnly(EntryPoint = "dpw_init", CallConvs = [typeof(CallConvCdecl)])]
    public static int dpw_init(byte* ctx, int len)
    {
        try
        {
            var json = Read(ctx, len);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("grantedCapabilities", out var caps))
                _granted = caps.GetInt32();
            if (doc.RootElement.TryGetProperty("theme", out var theme))
                _theme = theme.GetString() ?? "system";
            return 0;
        }
        catch
        {
            return -3; // ErrInvalidArgument
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "dpw_frame", CallConvs = [typeof(CallConvCdecl)])]
    public static int dpw_frame(byte* buf, int cap)
    {
        long total = GC.GetTotalMemory(false);
        int mb = (int)(total / 1024 / 1024);
        int procs = Environment.ProcessorCount;
        _seq++;
        string frame =
            "{\"title\":\"系统资源\",\"status\":\"" + _theme + "\",\"sequence\":" + _seq + "," +
            "\"items\":[" +
            "{\"text\":\"CPU\",\"subText\":\"" + procs + " 逻辑核心\",\"icon\":\"cpu\",\"commandId\":\"cpu\"}," +
            "{\"text\":\"内存\",\"subText\":\"" + mb + " MB 已分配\",\"icon\":\"mem\",\"commandId\":\"mem\",\"value\":" + Math.Clamp(mb / 512.0, 0, 1).ToString("0.00") + "}," +
            "{\"text\":\"运行时间\",\"subText\":\"" + (Environment.TickCount64 / 1000) + " s\",\"icon\":\"time\",\"commandId\":\"uptime\"}" +
            "]}";
        return Write(frame, buf, cap);
    }

    /// <summary>
    /// 内容区自绘（ABI 2）：请求为 WidgetCanvasRequest JSON（camelCase），
    /// 回复为 WidgetCanvasReply JSON。像素写入 core 创建的共享内存段 MapName，
    /// 布局为 width*height 个预乘 BGRA 像素（每像素 4 字节，行主序）。
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "dpw_canvas_draw", CallConvs = [typeof(CallConvCdecl)])]
    public static int dpw_canvas_draw(byte* req, int reqLen, byte* outBuf, int outCap)
    {
        try
        {
            string json = Read(req, reqLen);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            int w = root.TryGetProperty("width", out var pw) ? pw.GetInt32() : 0;
            int h = root.TryGetProperty("height", out var ph) ? ph.GetInt32() : 0;
            double scale = root.TryGetProperty("dpiScale", out var ps) ? ps.GetDouble() : 1.0;
            string theme = root.TryGetProperty("theme", out var pt) ? pt.GetString() ?? "system" : "system";
            string mapName = root.TryGetProperty("mapName", out var pm) ? pm.GetString() ?? "" : "";
            long seq = root.TryGetProperty("sequence", out var pseq) ? pseq.GetInt64() : 0;

            if (w <= 0 || h <= 0 || w > 16384 || h > 16384 || mapName.Length == 0)
                return Write(Reply(seq, false, false, "", "invalid canvas request"), outBuf, outCap);

            long memMb = GC.GetTotalMemory(false) / 1024 / 1024;
            int procs = Environment.ProcessorCount;
            // 内容键：画面内容只随这些值变化（运行时间按 10s 桶取整，演示 unchanged 复用）
            long secBucket = Environment.TickCount64 / 10000;
            string key = w + "x" + h + "|" + theme + "|" + memMb + "|" + procs + "|" + secBucket;
            if (string.Equals(key, _lastCanvasKey, StringComparison.Ordinal))
                return Write(Reply(seq, true, true, "", ""), outBuf, outCap);

            bool dark = string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase);
            if (!TryDrawAndBlit(w, h, scale, dark, memMb, procs, secBucket * 10, mapName, out string err))
                return Write(Reply(seq, false, false, "", err), outBuf, outCap);

            _lastCanvasKey = key;
            return Write(Reply(seq, true, false, HotspotsJson(w, h, scale), ""), outBuf, outCap);
        }
        catch
        {
            return Write(Reply(0, false, false, "", "bad canvas request"), outBuf, outCap);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "dpw_invoke", CallConvs = [typeof(CallConvCdecl)])]
    public static int dpw_invoke(byte* cmd, int len, byte* outBuf, int outCap)
    {
        try
        {
            var json = Read(cmd, len);
            using var doc = JsonDocument.Parse(json);
            string id = doc.RootElement.TryGetProperty("id", out var p) ? p.GetString() ?? "" : "";
            if ((_granted & CapInteract) == 0)
                return Write("{\"handled\":false,\"message\":\"interaction not granted\"}", outBuf, outCap);
            return Write("{\"handled\":true,\"message\":\"ack:" + id + "\"}", outBuf, outCap);
        }
        catch
        {
            return Write("{\"handled\":false,\"message\":\"bad command\"}", outBuf, outCap);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "dpw_config", CallConvs = [typeof(CallConvCdecl)])]
    public static int dpw_config(byte* cfg, int len)
    {
        // 该示例无需持久化配置；真实组件可在此解析并保存自身的 config。
        _ = Read(cfg, len);
        return 0;
    }

    [UnmanagedCallersOnly(EntryPoint = "dpw_shutdown", CallConvs = [typeof(CallConvCdecl)])]
    public static void dpw_shutdown()
    {
        _seq = 0;
        _lastCanvasKey = "";
    }

    // ---- 画布：GDI 绘制 + 共享内存写入 ----

    /// <summary>三个可点击行（CPU / 内存 / 运行时间），坐标为内容区物理像素。</summary>
    private static string HotspotsJson(int w, int h, double scale)
    {
        var (titleH, _, rowH, _) = Layout(w, h, scale);
        var sb = new StringBuilder(256);
        string[] cmds = ["cpu", "mem", "uptime"];
        for (int i = 0; i < 3; i++)
        {
            int y = titleH + i * rowH;
            if (i > 0) sb.Append(',');
            sb.Append("{\"x\":0,\"y\":").Append(y)
              .Append(",\"w\":").Append(w)
              .Append(",\"h\":").Append(rowH)
              .Append(",\"cmd\":\"").Append(cmds[i]).Append("\"}");
        }
        return sb.ToString();
    }

    private static string Reply(long seq, bool ok, bool unchanged, string hotspots, string message)
    {
        var sb = new StringBuilder(320);
        sb.Append("{\"ok\":").Append(ok ? "true" : "false")
          .Append(",\"sequence\":").Append(seq)
          .Append(",\"unchanged\":").Append(unchanged ? "true" : "false")
          .Append(",\"hotspots\":[").Append(hotspots).Append(']')
          .Append(",\"message\":\"").Append(message).Append("\"}");
        return sb.ToString();
    }

    /// <summary>内容区布局：标题带 + 3 行；返回 (titleH, pad, rowH, barH)。</summary>
    private static (int titleH, int pad, int rowH, int barH) Layout(int w, int h, double scale)
    {
        double s = scale <= 0 ? 1.0 : scale;
        int pad = Math.Max(8, (int)(12 * s));
        int titleH = Math.Max(28, (int)(40 * s));
        if (titleH + pad * 2 >= h) titleH = Math.Max(16, h / 4);
        int rowH = Math.Max(12, (h - titleH) / 3);
        int barH = Math.Max(4, (int)(8 * s));
        return (titleH, pad, rowH, barH);
    }

    private static bool TryDrawAndBlit(int w, int h, double scale, bool dark, long memMb, int procs, long uptimeSec,
        string mapName, out string error)
    {
        error = "";
        var (titleH, pad, rowH, barH) = Layout(w, h, scale);
        double s = scale <= 0 ? 1.0 : scale;

        IntPtr dib = IntPtr.Zero, memdc = IntPtr.Zero, oldBmp = IntPtr.Zero, oldFont = IntPtr.Zero, font = IntPtr.Zero;
        try
        {
            IntPtr screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) { error = "gdi: GetDC failed"; return false; }
            memdc = CreateCompatibleDC(screen);
            ReleaseDC(IntPtr.Zero, screen);
            if (memdc == IntPtr.Zero) { error = "gdi: CreateCompatibleDC failed"; return false; }

            var bi = new BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(BITMAPINFOHEADER),
                biWidth = w,
                biHeight = -h, // 顶向下
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0, // BI_RGB
            };
            dib = CreateDIBSection(IntPtr.Zero, ref bi, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) { error = "gdi: CreateDIBSection failed"; return false; }
            oldBmp = SelectObject(memdc, dib);

            // 背景 + 文字颜色
            uint bg = dark ? Rgb(32, 34, 37) : Rgb(245, 247, 250);
            uint fg = dark ? Rgb(232, 232, 232) : Rgb(32, 32, 32);
            uint fgSub = dark ? Rgb(160, 164, 170) : Rgb(110, 114, 120);
            uint accent = Rgb(64, 120, 255);
            uint track = dark ? Rgb(58, 61, 66) : Rgb(224, 227, 232);

            var rc = new RECT { Left = 0, Top = 0, Right = w, Bottom = h };
            IntPtr brush = CreateSolidBrush(bg);
            FillRect(memdc, ref rc, brush);
            DeleteObject(brush);

            // 字体（Segoe UI）
            int fontSize = Math.Max(10, (int)(13 * s));
            int titleSize = Math.Max(12, (int)(16 * s));
            font = CreateFontW(-titleSize, 0, 0, 0, 700 /*FW_BOLD*/, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe UI");
            oldFont = SelectObject(memdc, font);
            SetBkMode(memdc, 1 /*TRANSPARENT*/);
            SetTextColor(memdc, fg);
            Text(memdc, pad, Math.Max(0, (titleH - titleSize) / 2 - 2), "系统资源");

            DeleteObject(SelectObject(memdc, oldFont));
            font = CreateFontW(-fontSize, 0, 0, 0, 400 /*FW_NORMAL*/, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe UI");
            oldFont = SelectObject(memdc, font);

            // 三行内容
            string[] labels = ["CPU", "内存", "运行时间"];
            string[] subs =
            [
                procs + " 逻辑核心",
                memMb + " MB 已分配",
                "≈ " + uptimeSec + " s",
            ];
            int memBarW = Math.Max(40, (int)(w * Math.Clamp(memMb / 512.0, 0, 1)));

            for (int i = 0; i < 3; i++)
            {
                int top = titleH + i * rowH;
                int textY = top + Math.Max(0, (rowH - fontSize) / 2 - 2);

                SetTextColor(memdc, fg);
                Text(memdc, pad, textY, labels[i]);

                SetTextColor(memdc, fgSub);
                int subX = Math.Max(pad + 80, w / 2);
                Text(memdc, subX, textY, subs[i]);

                if (i == 1)
                {
                    // 内存占用条
                    int barY = top + rowH - barH - Math.Max(2, (int)(4 * s));
                    if (barY < top + 2) barY = top + 2;
                    var tr = new RECT { Left = pad, Top = barY, Right = w - pad, Bottom = barY + barH };
                    IntPtr tb = CreateSolidBrush(track);
                    FillRect(memdc, ref tr, tb);
                    DeleteObject(tb);
                    var br = new RECT { Left = pad, Top = barY, Right = pad + Math.Min(memBarW, w - pad * 2), Bottom = barY + barH };
                    IntPtr bb = CreateSolidBrush(accent);
                    FillRect(memdc, ref br, bb);
                    DeleteObject(bb);
                }
            }

            GdiFlush();

            // 共享内存写入：GDI 的 alpha 通道为 0，手动补成不透明（预乘 BGRA，alpha=255）
            int pixels = w * h;
            uint* dst = (uint*)bits;
            for (int i = 0; i < pixels; i++) dst[i] |= 0xFF000000;

            long size = (long)pixels * 4;
            IntPtr hMap = OpenFileMappingW(0x000F001F /*FILE_MAP_ALL_ACCESS*/, false, mapName);
            if (hMap == IntPtr.Zero) { error = "canvas: OpenFileMapping failed"; return false; }
            IntPtr view = MapViewOfFile(hMap, 0x000F001F, 0, 0, (UIntPtr)(ulong)size);
            if (view == IntPtr.Zero)
            {
                CloseHandle(hMap);
                error = "canvas: MapViewOfFile failed";
                return false;
            }
            Buffer.MemoryCopy((void*)bits, (void*)view, size, size);
            UnmapViewOfFile(view);
            CloseHandle(hMap);
            return true;
        }
        catch (Exception ex)
        {
            error = "canvas: " + ex.Message;
            return false;
        }
        finally
        {
            if (oldFont != IntPtr.Zero) SelectObject(memdc, oldFont);
            if (font != IntPtr.Zero) DeleteObject(font);
            if (oldBmp != IntPtr.Zero) SelectObject(memdc, oldBmp);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (memdc != IntPtr.Zero) DeleteDC(memdc);
        }
    }

    private static void Text(IntPtr hdc, int x, int y, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        fixed (char* p = text)
        {
            TextOutW(hdc, x, y, p, text.Length);
        }
    }

    private static uint Rgb(byte r, byte g, byte b) => (uint)(r | (g << 8) | (b << 16));

    // ---- 工具：UTF-8 缓冲区读写（调用方提供缓冲区契约）----

    private static string Read(byte* p, int len) =>
        len <= 0 ? string.Empty : Encoding.UTF8.GetString(p, len);

    private static int Write(string text, byte* buf, int cap)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > cap) return -2; // ErrBufferTooSmall
        fixed (byte* src = bytes)
        {
            Buffer.MemoryCopy(src, buf, cap, bytes.Length);
        }
        return bytes.Length;
    }

    // ---- Win32 / GDI P/Invoke ----

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hDC, ref RECT rect, IntPtr hBrush);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage,
        out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hDC, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();

    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(IntPtr hDC, int mode);

    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(IntPtr hDC, uint color);

    [DllImport("gdi32.dll")]
    private static extern bool TextOutW(IntPtr hDC, int x, int y, char* text, int len);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFontW(int height, int width, int escapement, int orientation, int weight,
        uint italic, uint underline, uint strike, uint charset, uint outPrecision, uint clipPrecision,
        uint quality, uint pitchAndFamily, string faceName);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenFileMappingW(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr hFileMappingObject, uint desiredAccess,
        uint fileOffsetHigh, uint fileOffsetLow, UIntPtr numberOfBytesToMap);

    [DllImport("kernel32.dll")]
    private static extern bool UnmapViewOfFile(IntPtr baseAddress);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
