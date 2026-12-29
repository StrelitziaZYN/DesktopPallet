using System.Text;
using DesktopPallet.Host.Native;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.System.Com;
using Windows.Win32.System.Variant;
using Windows.Win32.UI.Shell;
using Win32ServiceProvider = Windows.Win32.System.Com.IServiceProvider;

namespace DesktopPallet.Host.Interop;

internal sealed record LiveMetricsResult(
    bool Success,
    int ViewMode,
    int IconSize,
    int SpacingX,
    int SpacingY,
    int DefaultSpacingX,
    int DefaultSpacingY,
    bool AutoArrange,
    uint FolderFlags,
    string Chain,
    string Error)
{
    public static LiveMetricsResult Fail(string chain, string error) =>
        new(false, -1, -1, -1, -1, -1, -1, false, 0, chain, error);
}

internal enum ShellImageKind
{
    IconOnly,
    ThumbnailOnly,
}

internal readonly record struct ShellImageResult(bool Success, IntPtr HBitmap, int HResult, string Flags, int Width, int Height);

/// <summary>Shell COM 互操作。使用 CsWin32 blittable 投影（allowMarshaling=false），NativeAOT 可用。</summary>
internal static unsafe class ShellBridge
{
    private static readonly Guid ClsidShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid SidSTopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    /// <summary>单次跨进程 Shell COM 查询的最大等待；超时即回退注册表，避免 Explorer 无响应时拖住调用方。</summary>
    private const int ProbeTimeoutMs = 1500;
    /// <summary>挂起查询超过 60s 才允许替换（旧线程无法中止，但至多每分钟一次，不会堆积）。</summary>
    private const long ProbeReplaceMs = 60_000;
    private static readonly object ProbeGate = new();
    private static Thread? _probeThread;
    private static long _probeStartedTick;

    /// <summary>
    /// 读取桌面 Shell 视图的实时度量（带超时与在飞守卫）。
    /// 跨进程 COM 在独立 MTA 后台线程执行，调用方最多等待 <see cref="ProbeTimeoutMs"/>；
    /// Explorer 僵死时返回失败结果，由调用方回退注册表/旧快照，绝不阻塞托盘 UI 线程。
    /// </summary>
    public static LiveMetricsResult QueryDesktopViewMetrics(IntPtr defViewHwnd)
    {
        lock (ProbeGate)
        {
            if (_probeThread != null && _probeThread.IsAlive)
            {
                long waited = Environment.TickCount64 - _probeStartedTick;
                if (waited < ProbeReplaceMs)
                    return LiveMetricsResult.Fail("", $"probe-busy: previous query in flight ({waited}ms)");
            }
        }

        LiveMetricsResult result = LiveMetricsResult.Fail("", "probe-no-result");
        var thread = new Thread(() =>
        {
            bool comInitialized = false;
            try
            {
                // 独立 MTA 线程：CoCreateInstance/ShellWindows 在同线程内创建、使用并释放
                comInitialized = Win32.CoInitializeEx(IntPtr.Zero, 0x0) >= 0;
                result = QueryDesktopViewMetricsCore(defViewHwnd);
            }
            catch (Exception ex)
            {
                result = LiveMetricsResult.Fail("", "probe-exception: " + ex.Message);
            }
            finally
            {
                try { if (comInitialized) Win32.CoUninitialize(); } catch { }
                lock (ProbeGate)
                {
                    if (ReferenceEquals(_probeThread, Thread.CurrentThread)) _probeThread = null;
                }
            }
        })
        {
            IsBackground = true,
            Name = "DesktopPallet.ShellMetricsProbe",
        };
        lock (ProbeGate)
        {
            _probeThread = thread;
            _probeStartedTick = Environment.TickCount64;
        }
        thread.Start();
        if (!thread.Join(ProbeTimeoutMs))
            return LiveMetricsResult.Fail("", $"probe-timeout: Shell view metrics did not respond (>{ProbeTimeoutMs}ms)");
        return result;
    }

    /// <summary>
    /// 读取桌面 Shell 视图的实时度量核心实现（必须在已初始化 COM 的线程上调用）。
    /// 首选文档化路径：IShellWindows::FindWindowSW(SWC_DESKTOP) → IServiceProvider → IShellBrowser → QueryActiveShellView → IFolderView2；
    /// 失败后再尝试 WM_GETISHELLBROWSER。
    /// </summary>
    private static LiveMetricsResult QueryDesktopViewMetricsCore(IntPtr defViewHwnd)
    {
        var chain = new StringBuilder();
        IShellBrowser* browser = null;
        try
        {
            browser = AcquireDesktopBrowserViaShellWindows(chain);
            if (browser == null && defViewHwnd != IntPtr.Zero)
            {
                browser = AcquireBrowserViaWindowMessage(defViewHwnd, chain);
            }
            if (browser == null)
            {
                return LiveMetricsResult.Fail(chain.ToString(), "no IShellBrowser acquired");
            }

            IShellView* shellView = null;
            HRESULT hr = browser->QueryActiveShellView(&shellView);
            chain.Append($"QueryActiveShellView=0x{hr.Value:X8}; ");
            if (hr.Failed || shellView == null)
            {
                return LiveMetricsResult.Fail(chain.ToString(), $"QueryActiveShellView failed (0x{hr.Value:X8})");
            }

            try
            {
                Guid iid = typeof(IFolderView2).GUID;
                void* pv = null;
                hr = shellView->QueryInterface(&iid, &pv);
                chain.Append($"QI(IFolderView2)=0x{hr.Value:X8}; ");
                if (hr.Failed || pv == null)
                {
                    return LiveMetricsResult.Fail(chain.ToString(), $"QueryInterface(IFolderView2) failed (0x{hr.Value:X8})");
                }

                var fv = (IFolderView2*)pv;
                try
                {
                    FOLDERVIEWMODE mode = default;
                    int iconSize = -1;
                    hr = fv->GetViewModeAndIconSize(&mode, &iconSize);
                    chain.Append($"GetViewModeAndIconSize=0x{hr.Value:X8}(mode={(int)mode},icon={iconSize}); ");

                    var spacing = new System.Drawing.Point();
                    hr = fv->GetSpacing(&spacing);
                    chain.Append($"GetSpacing=0x{hr.Value:X8}({spacing.X},{spacing.Y}); ");

                    var defSpacing = new System.Drawing.Point();
                    hr = fv->GetDefaultSpacing(&defSpacing);
                    chain.Append($"GetDefaultSpacing=0x{hr.Value:X8}({defSpacing.X},{defSpacing.Y}); ");

                    hr = fv->GetAutoArrange();
                    chain.Append($"GetAutoArrange=0x{hr.Value:X8}; ");

                    uint flags = 0;
                    hr = fv->GetCurrentFolderFlags(&flags);
                    chain.Append($"GetCurrentFolderFlags=0x{hr.Value:X8}(0x{flags:X8}); ");

                    bool success = iconSize > 0 && spacing.X > 0 && spacing.Y > 0;
                    return new LiveMetricsResult(success, (int)mode, iconSize, spacing.X, spacing.Y,
                        defSpacing.X, defSpacing.Y, false, flags, chain.ToString(),
                        success ? "" : "live metrics returned non-positive values");
                }
                finally
                {
                    fv->Release();
                }
            }
            finally
            {
                shellView->Release();
            }
        }
        catch (Exception ex)
        {
            return LiveMetricsResult.Fail(chain.ToString(), "exception: " + ex.Message);
        }
        finally
        {
            if (browser != null) browser->Release();
        }
    }

    private static IShellBrowser* AcquireDesktopBrowserViaShellWindows(StringBuilder chain)
    {
        Guid clsid = ClsidShellWindows;
        Guid riid = typeof(IShellWindows).GUID;
        int hrCI = Win32.CoCreateInstance(ref clsid, IntPtr.Zero, 4 /*CLSCTX_LOCAL_SERVER*/, ref riid, out var pUnk);
        chain.Append($"CoCreateInstance(ShellWindows)=0x{hrCI:X8}; ");
        if (hrCI < 0 || pUnk == IntPtr.Zero) return null;

        var shellWindows = (IShellWindows*)pUnk;
        try
        {
            VARIANT loc = default;
            VARIANT root = default;
            int deskHwnd = 0;
            IDispatch* disp = null;
            HRESULT hr = shellWindows->FindWindowSW(&loc, &root, ShellWindowTypeConstants.SWC_DESKTOP, &deskHwnd,
                ShellWindowFindWindowOptions.SWFO_NEEDDISPATCH, &disp);
            chain.Append($"FindWindowSW=0x{hr.Value:X8}(hwnd=0x{deskHwnd:X}); ");
            if (hr.Failed || disp == null) return null;

            try
            {
                Guid iidSp = typeof(Win32ServiceProvider).GUID;
                void* pSp = null;
                hr = disp->QueryInterface(&iidSp, &pSp);
                chain.Append($"QI(IServiceProvider)=0x{hr.Value:X8}; ");
                if (hr.Failed || pSp == null) return null;

                var sp = (Win32ServiceProvider*)pSp;
                try
                {
                    Guid sid = SidSTopLevelBrowser;
                    Guid iidBrowser = typeof(IShellBrowser).GUID;
                    void* pBrowser = null;
                    hr = sp->QueryService(&sid, &iidBrowser, &pBrowser);
                    chain.Append($"QueryService(STopLevelBrowser)=0x{hr.Value:X8}; ");
                    return hr.Succeeded && pBrowser != null ? (IShellBrowser*)pBrowser : null;
                }
                finally
                {
                    sp->Release();
                }
            }
            finally
            {
                disp->Release();
            }
        }
        finally
        {
            shellWindows->Release();
        }
    }

    private static IShellBrowser* AcquireBrowserViaWindowMessage(IntPtr defViewHwnd, StringBuilder chain)
    {
        var candidates = new List<(string name, IntPtr hwnd)> { ("defview", defViewHwnd) };
        var parent = Win32.GetParent(defViewHwnd);
        if (parent != IntPtr.Zero) candidates.Add(("defview-parent", parent));
        var listView = Win32.FindWindowExW(defViewHwnd, IntPtr.Zero, "SysListView32", null);
        if (listView != IntPtr.Zero) candidates.Add(("syslistview32", listView));

        foreach (var (name, hwnd) in candidates)
        {
            var result = Win32.SendMessageW(hwnd, Win32.WM_GETISHELLBROWSER, IntPtr.Zero, IntPtr.Zero);
            chain.Append($"WM_GETISHELLBROWSER->{name}({Win32.GetClassName(hwnd)})=0x{result.ToInt64():X}; ");
            if (result != IntPtr.Zero) return (IShellBrowser*)result;
        }
        return null;
    }

    /// <summary>通过 IShellItemImageFactory 获取图标或缩略图（返回 HBITMAP，调用方负责 DeleteObject）。</summary>
    public static ShellImageResult GetShellImage(string path, int size, ShellImageKind kind, bool cacheOnly)
    {
        IShellItemImageFactory* factory = null;
        HRESULT hr = PInvoke.SHCreateItemFromParsingName<IShellItemImageFactory>(path, null, out factory);
        string flagsText = "";
        if (hr.Failed || factory == null)
        {
            return new ShellImageResult(false, IntPtr.Zero, hr.Value, "", 0, 0);
        }

        try
        {
            var flags = kind == ShellImageKind.ThumbnailOnly
                ? SIIGBF.SIIGBF_THUMBNAILONLY | SIIGBF.SIIGBF_BIGGERSIZEOK
                : SIIGBF.SIIGBF_ICONONLY | SIIGBF.SIIGBF_BIGGERSIZEOK;
            if (cacheOnly) flags |= SIIGBF.SIIGBF_INCACHEONLY;
            flagsText = flags.ToString();

            SIZE sz = new() { cx = size, cy = size };
            HBITMAP hbm = default;
            hr = factory->GetImage(sz, flags, &hbm);
            if (hr.Failed || hbm.IsNull)
            {
                return new ShellImageResult(false, IntPtr.Zero, hr.Value, flagsText, 0, 0);
            }

            int w = 0, h = 0;
            var bmp = new Win32.BITMAP();
            var hbmPtr = (IntPtr)hbm;
            if (Win32.GetObjectW(hbmPtr, System.Runtime.InteropServices.Marshal.SizeOf<Win32.BITMAP>(), out bmp) > 0)
            {
                w = bmp.bmWidth;
                h = bmp.bmHeight;
            }
            return new ShellImageResult(true, hbmPtr, hr.Value, flagsText, w, h);
        }
        finally
        {
            factory->Release();
        }
    }

    public static bool IsThumbnailCandidate(string path, bool isDirectory, uint attributes)
    {
        if (isDirectory) return false;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".webp" or ".tif" or ".tiff" or ".heic" or ".heif"
                or ".mp4" or ".mkv" or ".mov" or ".avi" or ".wmv" or ".webm" or ".m4v"
                or ".pdf" or ".docx" or ".xlsx" or ".pptx" or ".psd" or ".ai" => true,
            _ => false,
        };
    }

    public static bool IsCloudPlaceholder(uint attributes)
    {
        const uint offline = 0x1000;
        const uint recallOnOpen = 0x00040000;
        const uint recallOnDataAccess = 0x00400000;
        return (attributes & (offline | recallOnOpen | recallOnDataAccess)) != 0;
    }
}

internal sealed class IconBitmap
{
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary>BGRA，预乘 alpha（D2D 预乘格式）。</summary>
    public byte[] Pixels { get; init; } = Array.Empty<byte>();
    public bool RawAlphaWasStraight { get; init; }

    /// <summary>将 HBITMAP 解码为 BGRA 像素（调用方负责释放 hBitmap）。</summary>
    public static IconBitmap? FromHBitmap(IntPtr hBitmap)
    {
        if (hBitmap == IntPtr.Zero) return null;
        var bmp = new Win32.BITMAP();
        if (Win32.GetObjectW(hBitmap, System.Runtime.InteropServices.Marshal.SizeOf<Win32.BITMAP>(), out bmp) <= 0) return null;
        int w = Math.Abs(bmp.bmWidth), h = Math.Abs(bmp.bmHeight);
        if (w <= 0 || h <= 0 || w > 4096 || h > 4096) return null;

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
        var hdc = Win32.CreateCompatibleDC(IntPtr.Zero);
        try
        {
            var lines = Win32.GetDIBits(hdc, hBitmap, 0, (uint)h, pixels, ref bmi, Win32.DIB_RGB_COLORS);
            if (lines == 0) return null;
        }
        finally
        {
            Win32.DeleteDC(hdc);
        }

        // 判断 shell 返回的 alpha 是直通还是预乘，并统一成预乘
        int semiTransparent = 0, straightLooking = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2], a = pixels[i + 3];
            if (a is > 0 and < 255)
            {
                semiTransparent++;
                if (Math.Max(r, Math.Max(g, b)) > a) straightLooking++;
            }
        }
        bool straight = semiTransparent > 0 && straightLooking * 2 > semiTransparent;
        if (straight)
        {
            for (int i = 0; i < pixels.Length; i += 4)
            {
                int a = pixels[i + 3];
                pixels[i] = (byte)((pixels[i] * a + 127) / 255);
                pixels[i + 1] = (byte)((pixels[i + 1] * a + 127) / 255);
                pixels[i + 2] = (byte)((pixels[i + 2] * a + 127) / 255);
            }
        }

        return new IconBitmap { Width = w, Height = h, Pixels = pixels, RawAlphaWasStraight = straight };
    }

    /// <summary>从内存解码出的 BGRA 预乘像素构建位图（封面内存路径用）。</summary>
    public static IconBitmap FromBgra(int width, int height, byte[] pixels) =>
        new() { Width = width, Height = height, Pixels = pixels, RawAlphaWasStraight = false };
}
