using System.Runtime.InteropServices;
using DesktopPallet.Host.Native;

namespace DesktopPallet.WinUI;

/// <summary>WinUI 宿主补充的 Win32 互操作（窗口样式、子类化、显示器）。</summary>
internal static class NativeExt
{
    public const int GWLP_WNDPROC = -4;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;
    public const uint SWP_SHOWWINDOW = 0x0040;
    public const uint SWP_HIDEWINDOW = 0x0080;
    public const uint WM_WINDOWPOSCHANGING = 0x0046;
    public const uint WM_GETMINMAXINFO = 0x0024;
    public const uint WM_SYSCOMMAND = 0x0112;
    public const uint SC_MINIMIZE = 0xF020;
    public const uint SC_RESTORE = 0xF120;
    public const uint WM_MOUSEMOVE = 0x0200;
    public const uint WM_LBUTTONDOWN = 0x0201;
    public const uint WM_LBUTTONUP = 0x0202;
    public const uint WM_RBUTTONUP = 0x0205;
    public const uint WM_MOUSELEAVE = 0x02A3;
    public const uint WS_POPUP = 0x80000000;
    public const uint WS_CAPTION = 0x00C00000;
    public const uint WS_THICKFRAME = 0x00040000;
    public const uint WS_SYSMENU = 0x00080000;
    public const uint WS_MINIMIZEBOX = 0x00020000;
    public const uint WS_MAXIMIZEBOX = 0x00010000;
    public const uint WS_EX_TOOLWINDOW = 0x00000080;
    public const uint WS_EX_APPWINDOW = 0x00040000;
    public const uint WS_EX_NOACTIVATE = 0x08000000;
    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;

    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MINMAXINFO
    {
        public Win32.POINT ptReserved;
        public Win32.POINT ptMaxSize;
        public Win32.POINT ptMaxPosition;
        public Win32.POINT ptMinTrackSize;
        public Win32.POINT ptMaxTrackSize;
    }

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    public static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    public static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll")]
    public static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool bErase);

    [DllImport("user32.dll")]
    public static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    public static extern uint GetDoubleClickTime();

    // 前台窗口事件钩子：用于识别“显示桌面（Win+D）”激活桌面 Progman 的时机，托盘在该状态下临时位于桌面上方。
    public delegate void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint idEventThread, uint msEventTime);
    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    public const uint GA_ROOT = 2;
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;

    [DllImport("user32.dll")]
    public static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    public const uint GW_HWNDNEXT = 2;
    public const uint GW_HWNDPREV = 3;

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassNameW(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);


    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPLACEMENT
    {
        public uint length;
        public uint flags;
        public uint showCmd;
        public Win32.POINT ptMinPosition;
        public Win32.POINT ptMaxPosition;
        public Win32.RECT rcNormalPosition;
    }

    public const uint SW_SHOWMINIMIZED = 2;
    public const uint SW_SHOWNOACTIVATE = 4;
}

/// <summary>
/// 给 WinUI 窗口的 HWND 挂接额外消息处理（拖放文件、置底约束、显示桌面例外等）。
/// 委托必须保持存活，避免 GC 回收后回调到已释放的托管对象。
/// </summary>
internal sealed class WndProcHook
{
    private delegate IntPtr HookProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private readonly IntPtr _hwnd;
    private readonly IntPtr _oldProc;
    private HookProc? _proc;
    private readonly Func<IntPtr, uint, IntPtr, IntPtr, (bool handled, IntPtr result)> _handler;

    public WndProcHook(IntPtr hwnd, Func<IntPtr, uint, IntPtr, IntPtr, (bool handled, IntPtr result)> handler)
    {
        _hwnd = hwnd;
        _handler = handler;
        _proc = WndProc;
        _oldProc = Win32.SetWindowLongPtr(hwnd, NativeExt.GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_proc));
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            var (handled, result) = _handler(hWnd, msg, wParam, lParam);
            if (handled) return result;
        }
        catch
        {
            // 钩子异常不能穿透到原生窗口过程
        }
        return Win32.CallWindowProcW(_oldProc, hWnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_proc != null)
        {
            try { Win32.SetWindowLongPtr(_hwnd, NativeExt.GWLP_WNDPROC, _oldProc); } catch { }
            _proc = null;
        }
    }
}
