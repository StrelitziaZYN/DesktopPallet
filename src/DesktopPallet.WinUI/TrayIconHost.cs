using System.Runtime.InteropServices;
using DesktopPallet.Core;
using DesktopPallet.Host.Native;

namespace DesktopPallet.WinUI;

/// <summary>
/// 应用级单托盘（任务栏通知区域）图标的消息窗口（与 V2.0 Host 同窗口类名 "DesktopPalletTrayHost"）。
/// 负责 Shell_NotifyIcon 注册/重注册（TaskbarCreated）、配置变更广播消息与点击回调；菜单本身由 WinUI MenuFlyout 呈现。
/// </summary>
internal sealed class TrayIconHost : IDisposable
{
    private const string ClassName = "DesktopPalletTrayHost";
    private const uint WM_TRAY = Win32.WM_APP + 20;
    private const uint TrayId = 1;

    private static readonly Dictionary<IntPtr, TrayIconHost> Instances = new();
    private static Win32.WndProc? _wndProc;
    private static bool _classRegistered;
    private static readonly uint WmConfigChanged = Win32.RegisterWindowMessageW(ConfigMessages.ConfigChanged);
    private static readonly uint WmTaskbarCreated = Win32.RegisterWindowMessageW("TaskbarCreated");

    private readonly IntPtr _hwnd;
    private bool _added;
    private readonly string _tip;

    public event Action? MenuRequested;
    public event Action? ConfigChanged;
    public event Action? IconAdded;

    public bool BootEnabled { get; set; }
    public string ThemeMode { get; set; } = ThemeModes.System;
    public IntPtr Handle => _hwnd;

    public TrayIconHost(string tip)
    {
        _tip = tip;
        EnsureClass();
        _hwnd = Win32.CreateWindowExW(0, ClassName, "DesktopPalletTray", Win32.WS_POPUP, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, Win32.GetModuleHandleW(null), IntPtr.Zero);
        Instances[_hwnd] = this;
        AddIcon();
    }

    private static void EnsureClass()
    {
        if (_classRegistered) return;
        _wndProc = StaticWndProc;
        var wc = new Win32.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = Win32.GetModuleHandleW(null),
            lpszClassName = ClassName,
        };
        Win32.RegisterClassExW(ref wc);
        _classRegistered = true;
    }

    private unsafe void AddIcon()
    {
        var data = new Win32.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<Win32.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayId,
            uFlags = Win32.NIF_MESSAGE | Win32.NIF_ICON | Win32.NIF_TIP,
            uCallbackMessage = WM_TRAY,
            hIcon = Win32.LoadAppIcon(16),
        };
        int n = Math.Min(_tip.Length, 127);
        for (int i = 0; i < n; i++) data.szTip[i] = _tip[i];
        data.szTip[n] = '\0';
        _added = Win32.Shell_NotifyIconW(Win32.NIM_ADD, ref data);
    }

    private static IntPtr StaticWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (Instances.TryGetValue(hWnd, out var self)) return self.WndProc(hWnd, msg, wParam, lParam);
        return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_TRAY)
        {
            uint evt = (uint)(lParam.ToInt64() & 0xFFFF);
            if (evt == Win32.WM_LBUTTONUP || evt == Win32.WM_RBUTTONUP || evt == Win32.WM_CONTEXTMENU)
            {
                MenuRequested?.Invoke();
            }
            return IntPtr.Zero;
        }
        if (msg == WmConfigChanged)
        {
            ConfigChanged?.Invoke();
            return IntPtr.Zero;
        }
        if (msg == WmTaskbarCreated)
        {
            _added = false;
            AddIcon();
            IconAdded?.Invoke();
            return IntPtr.Zero;
        }
        if (msg == Win32.WM_DESTROY)
        {
            RemoveIcon();
            Instances.Remove(hWnd);
            return IntPtr.Zero;
        }
        return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void RemoveIcon()
    {
        if (!_added) return;
        var data = new Win32.NOTIFYICONDATAW { cbSize = (uint)Marshal.SizeOf<Win32.NOTIFYICONDATAW>(), hWnd = _hwnd, uID = TrayId };
        Win32.Shell_NotifyIconW(Win32.NIM_DELETE, ref data);
        _added = false;
    }

    public void Dispose()
    {
        RemoveIcon();
        if (_hwnd != IntPtr.Zero) Win32.DestroyWindow(_hwnd);
    }
}
