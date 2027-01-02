using System.Runtime.InteropServices;
using DesktopPallet.Core;
using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 应用级单托盘（任务栏通知区域）图标：
/// 左键单击 / 右键打开菜单；菜单项：组件管理（含新增托盘实例）、开机启动（勾选）、主题（深色/浅色/跟随系统）、调试日志（勾选）、关于、退出。
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const string ClassName = "DesktopPalletTrayHost";
    private const uint WM_TRAY = Win32.WM_APP + 20;
    private const uint WM_APP_CONFIG = Win32.WM_APP + 30;
    private const uint TIMER_CONFIG_DEBOUNCE = 5;
    private const uint TIMER_RELOAD_DEBOUNCE = 6;
    private volatile bool _reloadTimerPending;
    private const uint TrayId = 1;
    private const int CmdBoot = 101;
    private const int CmdWidgetManager = 102;
    private const int CmdExit = 103;
    private const int CmdThemeDark = 104;
    private const int CmdThemeLight = 105;
    private const int CmdThemeSystem = 106;
    private const int CmdToggleDebug = 107;
    private const int CmdAbout = 108;
    private const uint MF_DISABLED = 0x00000002;
    private const uint MF_GRAYED = 0x00000001;

    private static readonly Dictionary<IntPtr, TrayIcon> Instances = new();
    private static Win32.WndProc? _wndProc;
    private static bool _classRegistered;
    private static readonly uint WM_CONFIG_CHANGED = Win32.RegisterWindowMessageW(ConfigMessages.ConfigChanged);
    private static readonly uint WM_TASKBAR_CREATED = Win32.RegisterWindowMessageW("TaskbarCreated");

    private readonly IntPtr _hwnd;
    private bool _added;
    private readonly string _tip;

    /// <summary>打开组件管理界面（组件开关、增加托盘、实例管理）。</summary>
    public event Action? WidgetManagerRequested;
    /// <summary>开机启动勾选切换（参数为切换后的目标状态）。</summary>
    public event Action<bool>? BootToggleRequested;
    /// <summary>主题切换：system / dark / light。</summary>
    public event Action<string>? ThemeRequested;
    public event Action? ExitRequested;
    public event Action? ConfigChanged;
    /// <summary>Shell 登记变更通知（桌面图标尺寸/视图等可能已变化）。</summary>
    public event Action? ShellNotify;
    /// <summary>explorer.exe 重启后任务栏重建（TaskbarCreated）：宿主需恢复桌面层托盘窗口。</summary>
    public event Action? ShellRestarted;
    /// <summary>调试日志开关切换请求（勾选态由 ConfigPaths.HostLogEnabled 决定）。</summary>
    public event Action? DebugLogToggleRequested;
    /// <summary>右键菜单「关于」请求（宿主展示版本与项目信息）。</summary>
    public event Action? AboutRequested;

    /// <summary>当前“开机启动”勾选状态（由宿主在显示菜单前同步）。</summary>
    public bool BootEnabled { get; set; }

    /// <summary>当前主题偏好：system / dark / light。</summary>
    public string ThemeMode { get; set; } = ThemeModes.System;

    public IntPtr Handle => _hwnd;

    public TrayIcon(string tip)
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
            uFlags = Win32.NIF_MESSAGE | Win32.NIF_ICON | Win32.NIF_TIP | Win32.NIF_SHOWTIP,
            uCallbackMessage = WM_TRAY,
            hIcon = Win32.LoadAppIcon(16),
            uVersion = Win32.NOTIFYICON_VERSION_4,
        };
        int n = Math.Min(_tip.Length, 127);
        for (int i = 0; i < n; i++) data.szTip[i] = _tip[i];
        data.szTip[n] = '\0';
        _added = Win32.Shell_NotifyIconW(Win32.NIM_ADD, ref data);
        if (!_added) return;
        // 现代通知区需显式切换 v4 并刷新 szTip，否则隐藏图标浮层可能退化为应用名首字母提示
        var version = new Win32.NOTIFYICONDATAW
        {
            cbSize = data.cbSize,
            hWnd = _hwnd,
            uID = TrayId,
            uVersion = Win32.NOTIFYICON_VERSION_4,
        };
        Win32.Shell_NotifyIconW(Win32.NIM_SETVERSION, ref version);
        Win32.Shell_NotifyIconW(Win32.NIM_MODIFY, ref data);
    }

    /// <summary>Shell 重启恢复重试：新 explorer 尚未就绪导致首次 NIM_ADD 失败时补加图标。</summary>
    public void EnsureIconAdded()
    {
        if (!_added) AddIcon();
    }

    private static IntPtr StaticWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (Instances.TryGetValue(hWnd, out var self))
        {
            return self.WndProc(hWnd, msg, wParam, lParam);
        }
        return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_TRAY)
        {
            uint evt = (uint)(lParam.ToInt64() & 0xFFFF);
            // 左键单击 / 右键 / 键盘上下文菜单均打开菜单
            if (evt == Win32.WM_LBUTTONUP || evt == Win32.WM_RBUTTONUP || evt == Win32.WM_CONTEXTMENU)
            {
                ShowMenu();
            }
            return IntPtr.Zero;
        }

        if (msg == WM_CONFIG_CHANGED)
        {
            ConfigChanged?.Invoke();
            return IntPtr.Zero;
        }

        if (msg == WM_TASKBAR_CREATED)
        {
            // 资源管理器重启后重新注册图标（Shell_NotifyIconW 同步到 Explorer，无超时）
            Program.AppendHostLog("taskbar-created: AddIcon begin");
            RemoveIcon();
            AddIcon();
            Program.AppendHostLog($"taskbar-created: AddIcon end ok={_added}");
            // 桌面层父窗口（Progman/WorkerW）随 explorer 重建，托盘子窗口已被销毁，需由宿主重建
            ShellRestarted?.Invoke();
            return IntPtr.Zero;
        }

        if (msg == WM_APP_CONFIG)
        {
            // 合并短时间内的多次文件变更
            Win32.SetTimer(_hwnd, (UIntPtr)TIMER_CONFIG_DEBOUNCE, 150, IntPtr.Zero);
            return IntPtr.Zero;
        }

        if (msg == Win32.WM_TIMER && (uint)wParam.ToInt64() == TIMER_CONFIG_DEBOUNCE)
        {
            Win32.KillTimer(_hwnd, (UIntPtr)TIMER_CONFIG_DEBOUNCE);
            ConfigChanged?.Invoke();
            return IntPtr.Zero;
        }

        if (msg == Win32.WM_TIMER && (uint)wParam.ToInt64() == TIMER_RELOAD_DEBOUNCE)
        {
            Win32.KillTimer(_hwnd, (UIntPtr)TIMER_RELOAD_DEBOUNCE);
            _reloadTimerPending = false;
            ConfigChanged?.Invoke();
            return IntPtr.Zero;
        }

        if (msg == Win32.WM_APP_SHELLNOTIFY)
        {
            ShellNotify?.Invoke();
            return IntPtr.Zero;
        }

        if (msg == Win32.WM_QUERYENDSESSION)
        {
            // 关机/注销：允许结束；主消息循环退出后由 ResidentHost.Dispose 并发关闭 provider。
            ExitRequested?.Invoke();
            return new IntPtr(1);
        }

        if (msg == Win32.WM_DESTROY)
        {
            RemoveIcon();
            Instances.Remove(hWnd);
            return IntPtr.Zero;
        }

        return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    /// <summary>配置文件发生变更：去抖后触发 ConfigChanged。</summary>
    public void PostConfigReload()
    {
        if (_hwnd != IntPtr.Zero)
        {
            Win32.PostMessageW(_hwnd, WM_APP_CONFIG, IntPtr.Zero, IntPtr.Zero);
        }
    }

    /// <summary>窗口句柄（供 Shell 变更通知登记使用）。</summary>
    public IntPtr Hwnd => _hwnd;

    /// <summary>去抖后的重载：经窗口定时器回到消息线程（同一时刻只保留一次，不用 Task.Delay 闭包）。</summary>
    public void PostReloadDebounce()
    {
        if (_hwnd == IntPtr.Zero || _reloadTimerPending) return;
        _reloadTimerPending = true;
        Win32.SetTimer(_hwnd, (UIntPtr)TIMER_RELOAD_DEBOUNCE, 350, IntPtr.Zero);
    }

    private void ShowMenu()
    {
        var menu = Win32.CreatePopupMenu();
        string theme = ThemeModes.Normalize(ThemeMode);
        uint checkedFlag = Win32.MF_CHECKED;

        Win32.AppendMenuW(menu, Win32.MF_STRING, (UIntPtr)CmdWidgetManager, "组件管理…");
        Win32.AppendMenuW(menu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
        Win32.AppendMenuW(menu, Win32.MF_STRING | (BootEnabled ? checkedFlag : 0), (UIntPtr)CmdBoot, "开机启动");
        Win32.AppendMenuW(menu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
        Win32.AppendMenuW(menu, Win32.MF_STRING | MF_DISABLED | MF_GRAYED, UIntPtr.Zero, "主题");
        Win32.AppendMenuW(menu, Win32.MF_STRING | (theme == ThemeModes.Dark ? checkedFlag : 0), (UIntPtr)CmdThemeDark, "深色");
        Win32.AppendMenuW(menu, Win32.MF_STRING | (theme == ThemeModes.Light ? checkedFlag : 0), (UIntPtr)CmdThemeLight, "浅色");
        Win32.AppendMenuW(menu, Win32.MF_STRING | (theme == ThemeModes.System ? checkedFlag : 0), (UIntPtr)CmdThemeSystem, "跟随系统");
        Win32.AppendMenuW(menu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
        Win32.AppendMenuW(menu, Win32.MF_STRING | (ConfigPaths.HostLogEnabled ? checkedFlag : 0),
            (UIntPtr)CmdToggleDebug, "调试日志");
        Win32.AppendMenuW(menu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
        Win32.AppendMenuW(menu, Win32.MF_STRING, (UIntPtr)CmdAbout, "关于");
        Win32.AppendMenuW(menu, Win32.MF_STRING, (UIntPtr)CmdExit, "退出");

        Win32.GetCursorPos(out var pt);
        Win32.SetForegroundWindow(_hwnd);
        Program.AppendHostLog("menu-begin: TrackPopupMenuEx");
        var cmd = Win32.TrackPopupMenuEx(menu, Win32.TPM_RETURNCMD | Win32.TPM_RIGHTBUTTON, pt.X, pt.Y, _hwnd, IntPtr.Zero);
        Program.AppendHostLog($"menu-end: cmd={cmd}");
        Win32.DestroyMenu(menu);
        Win32.PostMessageW(_hwnd, 0, IntPtr.Zero, IntPtr.Zero);

        switch (cmd)
        {
            case CmdWidgetManager: WidgetManagerRequested?.Invoke(); break;
            case CmdBoot: BootToggleRequested?.Invoke(!BootEnabled); break;
            case CmdThemeDark: ThemeRequested?.Invoke(ThemeModes.Dark); break;
            case CmdThemeLight: ThemeRequested?.Invoke(ThemeModes.Light); break;
            case CmdThemeSystem: ThemeRequested?.Invoke(ThemeModes.System); break;
            case CmdToggleDebug: DebugLogToggleRequested?.Invoke(); break;
            case CmdAbout: AboutRequested?.Invoke(); break;
            case CmdExit: ExitRequested?.Invoke(); break;
        }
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
        if (_hwnd != IntPtr.Zero)
        {
            Win32.DestroyWindow(_hwnd);
        }
    }
}
