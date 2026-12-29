using System;
using System.Runtime.InteropServices;
using System.Text;
using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 托盘内联编辑的键盘输入通道。托盘画布嵌入 WorkerW 桌面层且带 WS_EX_NOACTIVATE，
/// 无法稳定取得前台键盘焦点。编辑态同时启用两条互补通道：
/// 1) 不可见 0×0 顶层代理窗口：取得焦点时经 WM_CHAR / WM_IME_CHAR 接收字符（含中文 IME）；
/// 2) 全局 WH_KEYBOARD_LL 低级键盘钩子：代理窗口未取得焦点时接管按键与 ToUnicodeW 字符，
///    不依赖前台焦点或跨完整性级别的 AttachThreadInput。
/// 全程不创建任何可见文本框或原生 EDIT 控件。
/// </summary>
internal static class InlineEditKeyboard
{
    private const string ClassName = "DesktopPallet.InlineEdit.Keyboard";
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
    private const int VK_PROCESSKEY = 0xE7;
    private const int VK_CONTROL = 0x11, VK_MENU = 0x12;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    private static bool _classRegistered;
    private static Win32.WndProc? _wndProc;
    private static IntPtr _hwnd;
    private static bool _active;
    private static IntPtr _hook;
    private static LowLevelKeyboardHookProc? _hookProc;

    public static event Action<int>? KeyDown;
    public static event Action<string>? TextInput;
    public static event Action? FocusLost;

    public static bool IsActive => _active;

    public static bool Activate()
    {
        EnsureWindow();
        if (_hwnd == IntPtr.Zero) return false;
        if (_active)
        {
            _active = false;
            FocusLost?.Invoke(); // 让先前编辑中的托盘先提交并退出
        }
        _active = true;
        Win32.ShowWindow(_hwnd, 4 /* SW_SHOWNA */);
        TryTakeFocus();
        InstallHook();
        return true;
    }

    public static void Deactivate()
    {
        bool wasActive = _active;
        _active = false;
        UninstallHook();
        // 不清空事件订阅：多个 WidgetWindow 在初始化时各订阅一次，
        // 跨托盘点击导致的 Deactivate 不应让其它托盘永久失去键盘输入。
        if (wasActive) FocusLost?.Invoke();
        if (_hwnd != IntPtr.Zero)
        {
            try { Win32.ShowWindow(_hwnd, 0 /* SW_HIDE */); } catch { }
        }
    }

    private static void TryTakeFocus()
    {
        uint curThread = GetCurrentThreadId();
        IntPtr fg = GetForegroundWindow();
        uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
        bool attached = false;
        if (fgThread != 0 && fgThread != curThread)
            attached = AttachThreadInput(curThread, fgThread, true);
        try
        {
            Win32.SetForegroundWindow(_hwnd);
            Win32.SetFocus(_hwnd);
        }
        catch { }
        finally
        {
            if (attached) AttachThreadInput(curThread, fgThread, false);
        }
        // Foreground Lock：非前台进程直接 SetForegroundWindow 可能被系统拒绝；
        // 一次 Alt 按下/抬起可解除锁定，使代理窗口获得焦点并支持中文 IME 输入。
        if (Win32.GetFocus() != _hwnd)
        {
            keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
            keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            try
            {
                Win32.SetForegroundWindow(_hwnd);
                Win32.SetFocus(_hwnd);
            }
            catch { }
        }
    }

    private static void InstallHook()
    {
        if (_hook != IntPtr.Zero) return;
        _hookProc = LowLevelKeyboardProc;
        _hook = SetWindowsHookExW(WH_KEYBOARD_LL, _hookProc, Win32.GetModuleHandleW(null), 0);
    }

    private static void UninstallHook()
    {
        if (_hook == IntPtr.Zero) return;
        try { UnhookWindowsHookEx(_hook); } catch { }
        _hook = IntPtr.Zero;
        _hookProc = null;
    }

    private static IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || !_active) return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        // 代理窗口已获得焦点：按键/字符/IME 消息会原样进入 StaticWndProc，钩子放行避免重复输入。
        if (Win32.GetFocus() == _hwnd) return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);

        int msg = (int)wParam.ToInt64();
        bool down = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
        bool up = msg == WM_KEYUP || msg == WM_SYSKEYUP;
        if (!down && !up) return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);

        var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
        int vk = (int)data.vkCode;
        if (vk == VK_PROCESSKEY) return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);

        bool ctrl = (Win32.GetKeyState(VK_CONTROL) & 0x8000) != 0;
        bool alt = (Win32.GetKeyState(VK_MENU) & 0x8000) != 0;
        if (alt || (ctrl && vk != 0x56)) return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);

        bool handled = ctrl
            || vk == Win32.VK_ESCAPE || vk == Win32.VK_BACK || vk == Win32.VK_DELETE
            || vk == Win32.VK_LEFT || vk == Win32.VK_RIGHT || vk == Win32.VK_UP || vk == Win32.VK_DOWN
            || vk == Win32.VK_HOME || vk == Win32.VK_END || vk == Win32.VK_RETURN;
        if (up) return handled ? new IntPtr(1) : CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        if (!handled)
        {
            var state = new byte[256];
            GetKeyboardState(state);
            var sb = new StringBuilder(8);
            int written = ToUnicodeW((uint)vk, data.scanCode, state, sb, sb.Capacity, 0);
            if (written != 0)
            {
                TextInput?.Invoke(sb.ToString(0, Math.Abs(written)));
                return new IntPtr(1);
            }
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }
        KeyDown?.Invoke(vk);
        return new IntPtr(1);
    }

    private static void EnsureWindow()
    {
        if (_hwnd != IntPtr.Zero) return;
        if (!_classRegistered)
        {
            _wndProc = StaticWndProc;
            var wc = new Win32.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEXW>(),
                style = 0,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = Win32.GetModuleHandleW(null),
                lpszClassName = ClassName,
            };
            Win32.RegisterClassExW(ref wc);
            _classRegistered = true;
        }
        _hwnd = Win32.CreateWindowExW(
            Win32.WS_EX_TOOLWINDOW,
            ClassName, "", Win32.WS_POPUP,
            -32000, -32000, 1, 1,
            IntPtr.Zero, IntPtr.Zero, Win32.GetModuleHandleW(null), IntPtr.Zero);
    }

    private static IntPtr StaticWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win32.WM_KEYDOWN:
                if (_active) KeyDown?.Invoke((int)wParam.ToInt64());
                return IntPtr.Zero;
            case Win32.WM_CHAR:
            case Win32.WM_IME_CHAR:
            {
                int code = (int)wParam.ToInt64();
                if (_active && code >= 32 && code != 127)
                    TextInput?.Invoke(((char)code).ToString());
                return IntPtr.Zero;
            }
            case Win32.WM_KILLFOCUS:
                if (_active)
                {
                    _active = false;
                    UninstallHook();
                    FocusLost?.Invoke();
                }
                return IntPtr.Zero;
            default:
                return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    private delegate IntPtr LowLevelKeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardHookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeW(uint wVirtKey, uint wScanCode, byte[] lpKeyState,
        [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pwszBuff, int cchBuff, uint wFlags);
    [DllImport("user32.dll")]
    private static extern bool GetKeyboardState(byte[] lpKeyState);
    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
}
