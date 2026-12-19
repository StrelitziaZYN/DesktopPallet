using System.Diagnostics;
using System.Runtime.InteropServices;
using DeskWidgets.Core;
using DeskWidgets.Host.Interop;
using DeskWidgets.Host.Native;
using DeskWidgets.Host.Rendering;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;

namespace DeskWidgets.Host.Widgets;

internal enum DialogMode
{
    CreateTray,
    ChangePath,
}

/// <summary>
/// 原生自绘的 Run 风格对话框（创建托盘 / 更改路径）：
/// 单一标题（标题栏），文件夹路径输入框 + 系统文件管理器选择按钮 + 取消 / 主操作；
/// 与主程序同一 NativeAOT exe，无独立 WinUI Manager 进程。
/// </summary>
internal sealed class DialogWindow : IDisposable
{
    private const string ClassName = "DesktopPalletDialogWindow";
    private const int EditId = 1001;
    private const uint WM_APP_FOCUS = Win32.WM_APP + 42;
    private const uint EM_SETCUEBANNER = 0x1501;

    private static readonly Dictionary<IntPtr, DialogWindow> Instances = new();
    private static Win32.WndProc? _classProc;
    private static bool _classRegistered;

    private readonly DialogMode _mode;
    private readonly string? _changeId;
    private readonly bool _quitOnDestroy;
    private readonly ConfigStore _store = new();
    private readonly DialogRenderer _renderer;
    private readonly DialogScene _scene = new();
    private readonly IntPtr _hwnd;
    private readonly IntPtr _edit;
    private readonly IntPtr _oldEditProc;
    private readonly Win32.WndProc _editProc;
    private readonly IntPtr _editBrush;
    private readonly IntPtr _editFont;
    private uint _dpi;
    private float _scale;
    private bool _trackingLeave;
    private bool _editEmpty = true;
    private bool _disposed;

    public event Action? Saved;

    public IntPtr Handle => _hwnd;

    /* ---------------- 静态入口 ---------------- */

    public static DialogWindow? Current { get; private set; }

    public static DialogWindow Open(DialogMode mode, string? changeId, bool quitOnDestroy, Action? onSaved)
    {
        if (Current != null && Win32.IsWindow(Current._hwnd))
        {
            Current.BringToFront();
            return Current;
        }
        var win = new DialogWindow(mode, changeId, quitOnDestroy, onSaved);
        Current = win;
        return win;
    }

    private DialogWindow(DialogMode mode, string? changeId, bool quitOnDestroy, Action? onSaved)
    {
        _mode = mode;
        _changeId = changeId;
        _quitOnDestroy = quitOnDestroy;
        if (onSaved != null) Saved += onSaved;

        EnsureClass();
        _dpi = Win32.GetDpiForSystem();
        if (_dpi == 0) _dpi = 96;
        _scale = _dpi / 96f;

        bool systemLight = MetricsResolver.ReadAppsUseLightTheme();
        string themeMode = ThemeModes.System;
        try { themeMode = ThemeModes.Normalize(_store.Load().ThemeMode); } catch { }
        _scene.IsLight = themeMode switch
        {
            ThemeModes.Light => true,
            ThemeModes.Dark => false,
            _ => systemLight,
        };
        uint accent = MetricsResolver.ReadAccentColor();
        _scene.AccentR = (byte)(accent & 0xFF);
        _scene.AccentG = (byte)((accent >> 8) & 0xFF);
        _scene.AccentB = (byte)((accent >> 16) & 0xFF);
        _scene.Scale = _scale;

        int clientW = (int)Math.Round(DialogLayoutCalculator.LogicalWidth * _scale);
        int clientH = (int)Math.Round(DialogLayoutCalculator.LogicalHeight * _scale);
        const uint style = Win32.WS_CAPTION | Win32.WS_SYSMENU | Win32.WS_CLIPCHILDREN;
        var rc = new Win32.RECT { Left = 0, Top = 0, Right = clientW, Bottom = clientH };
        Win32.AdjustWindowRectExForDpi(ref rc, style, false, 0, _dpi);
        int winW = rc.Right - rc.Left;
        int winH = rc.Bottom - rc.Top;

        Win32.GetCursorPos(out var cursor);
        var monitor = Win32.MonitorFromPoint(cursor, Win32.MONITOR_DEFAULTTONEAREST);
        int x = (Win32.GetSystemMetrics(0) - winW) / 2;
        int y = (Win32.GetSystemMetrics(1) - winH) / 2;
        if (monitor != IntPtr.Zero)
        {
            var mi = new Win32.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32.MONITORINFO>() };
            if (Win32.GetMonitorInfoW(monitor, ref mi))
            {
                x = mi.rcWork.Left + (mi.rcWork.Right - mi.rcWork.Left - winW) / 2;
                y = mi.rcWork.Top + (mi.rcWork.Bottom - mi.rcWork.Top - winH) / 2;
            }
        }

        string title = mode == DialogMode.CreateTray ? "创建托盘" : "更改路径";
        _scene.PrimaryText = mode == DialogMode.CreateTray ? "创建托盘" : "保存路径";
        _scene.Hint = mode == DialogMode.CreateTray
            ? "点击文件夹按钮，在文件管理器中选择要变成托盘的文件夹"
            : "输入或选择新的文件夹路径，保存后立即应用到桌面托盘";

        _hwnd = Win32.CreateWindowExW(0, ClassName, title, style, x, y, winW, winH,
            IntPtr.Zero, IntPtr.Zero, Win32.GetModuleHandleW(null), IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException("CreateWindowExW(dialog) failed, err=" + Marshal.GetLastWin32Error());
        }
        Instances[_hwnd] = this;

        try
        {
            var iconSmall = Win32.LoadAppIcon(16);
            var iconBig = Win32.LoadAppIcon(32);
            Win32.SendMessageW(_hwnd, Win32.WM_SETICON, new IntPtr(Win32.ICON_SMALL), iconSmall);
            Win32.SendMessageW(_hwnd, Win32.WM_SETICON, new IntPtr(Win32.ICON_BIG), iconBig);
        }
        catch { }

        ApplyDwmChrome();

        // 原生 EDIT 子窗口（输入/IME/剪贴板沿用系统组件）
        UpdateSceneLayout(clientW, clientH);
        var e = _scene.Layout.EditNative;
        _editFont = Win32.CreateFontW(-(int)Math.Round(14 * _scale), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        _edit = Win32.CreateWindowExW(0, "EDIT", "",
            Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_TABSTOP | Win32.ES_LEFT | Win32.ES_AUTOHSCROLL,
            (int)e.X, (int)e.Y, (int)e.Width, (int)e.Height,
            _hwnd, new IntPtr(EditId), Win32.GetModuleHandleW(null), IntPtr.Zero);
        if (_edit != IntPtr.Zero)
        {
            Win32.SendMessageW(_edit, Win32.WM_SETFONT, _editFont, new IntPtr(1));
            Win32.SendMessageW(_edit, (uint)Win32.EM_LIMITTEXT, new IntPtr(32767), IntPtr.Zero);
            Win32.SetWindowTheme(_edit, _scene.IsLight ? "Explorer" : "DarkMode_Explorer", null);
            Win32.SendMessageStringW(_edit, EM_SETCUEBANNER, new IntPtr(1), "输入文件夹路径");
            var bgColor = _scene.IsLight ? 0xFFFFFFu : 0x2B2B2Bu;
            _editBrush = Win32.CreateSolidBrush(ColorRef(bgColor));
            _editProc = EditProc;
            _oldEditProc = Win32.SetWindowLongPtr(_edit, Win32.GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_editProc));
        }
        else
        {
            _editBrush = IntPtr.Zero;
            _editProc = EditProc;
            _oldEditProc = IntPtr.Zero;
        }

        _renderer = new DialogRenderer(_hwnd, clientW, clientH);

        string initial = "";
        if (mode == DialogMode.ChangePath)
        {
            var cfg = _store.Load();
            var w = cfg.Widgets.FirstOrDefault(x => string.Equals(x.Id, _changeId, StringComparison.OrdinalIgnoreCase));
            if (w == null)
            {
                _scene.Error = "该托盘已不存在，可能已被关闭。";
            }
            else
            {
                initial = w.FolderPath;
            }
        }
        if (_edit != IntPtr.Zero && initial.Length > 0)
        {
            Win32.SetWindowTextW(_edit, initial);
            _editEmpty = initial.Length == 0;
            Win32.SendMessageW(_edit, (uint)Win32.EM_SETSEL, IntPtr.Zero, new IntPtr(-1));
        }
        else
        {
            _editEmpty = true;
        }
        _scene.EditEmpty = _editEmpty;

        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.UpdateWindow(_hwnd);
        Win32.SetForegroundWindow(_hwnd);
        if (_edit != IntPtr.Zero) Win32.SetFocus(_edit);
        Invalidate();
    }

    private static uint ColorRef(uint rgb) => (rgb & 0xFF) << 16 | (rgb & 0xFF00) | (rgb >> 16 & 0xFF);

    private void BringToFront()
    {
        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.SetForegroundWindow(_hwnd);
        if (_edit != IntPtr.Zero) Win32.SetFocus(_edit);
    }

    private void ApplyDwmChrome()
    {
        try
        {
            int dark = _scene.IsLight ? 0 : 1;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int round = Win32.DWMWCP_ROUND;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        }
        catch { }
    }

    private static void EnsureClass()
    {
        if (_classRegistered) return;
        _classProc = StaticWndProc;
        var wc = new Win32.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEXW>(),
            style = 0,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_classProc),
            hInstance = Win32.GetModuleHandleW(null),
            hIcon = Win32.LoadAppIcon(32),
            hCursor = Win32.LoadCursorW(IntPtr.Zero, new IntPtr(Win32.IDC_ARROW)),
            lpszClassName = ClassName,
        };
        Win32.RegisterClassExW(ref wc);
        _classRegistered = true;
    }

    private static IntPtr StaticWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (Instances.TryGetValue(hWnd, out var self))
        {
            return self.WndProc(hWnd, msg, wParam, lParam);
        }
        return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void UpdateSceneLayout(int width, int height)
    {
        _scene.Width = width;
        _scene.Height = height;
        _scene.Scale = _scale;
        _scene.Layout = DialogLayoutCalculator.Compute(width, height, _scale);
    }

    private void Invalidate()
    {
        if (_hwnd != IntPtr.Zero) Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
    }

    private IntPtr EditProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win32.WM_KEYDOWN:
                if (wParam.ToInt64() == Win32.VK_RETURN)
                {
                    Win32.PostMessageW(_hwnd, Win32.WM_APP_SUBMIT, IntPtr.Zero, IntPtr.Zero);
                    return IntPtr.Zero;
                }
                if (wParam.ToInt64() == Win32.VK_ESCAPE)
                {
                    Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    return IntPtr.Zero;
                }
                break;
            case Win32.WM_CHAR:
                if (wParam.ToInt64() == Win32.VK_RETURN || wParam.ToInt64() == Win32.VK_ESCAPE || wParam.ToInt64() == Win32.VK_TAB)
                {
                    return IntPtr.Zero;
                }
                break;
            case Win32.WM_SETFOCUS:
            case Win32.WM_KILLFOCUS:
            {
                var r = Win32.CallWindowProcW(_oldEditProc, hWnd, msg, wParam, lParam);
                Win32.PostMessageW(_hwnd, WM_APP_FOCUS, IntPtr.Zero, IntPtr.Zero);
                return r;
            }
        }
        return Win32.CallWindowProcW(_oldEditProc, hWnd, msg, wParam, lParam);
    }

    private int HitButton(int x, int y)
    {
        var l = _scene.Layout;
        if (l.Browse.Contains(x, y)) return DialogButton.Browse;
        if (l.Cancel.Contains(x, y)) return DialogButton.Cancel;
        if (l.Primary.Contains(x, y)) return DialogButton.Primary;
        return DialogButton.None;
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win32.WM_PAINT:
            {
                var ps = new Win32.PAINTSTRUCT();
                Win32.BeginPaint(hWnd, out ps);
                try
                {
                    _scene.EditFocused = _edit != IntPtr.Zero && Win32.GetFocus() == _edit;
                    _renderer.Draw(_scene);
                }
                catch { }
                Win32.EndPaint(hWnd, ref ps);
                return IntPtr.Zero;
            }
            case Win32.WM_SIZE:
            {
                int w = (int)(lParam.ToInt64() & 0xFFFF);
                int h = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
                if (w > 0 && h > 0)
                {
                    UpdateSceneLayout(w, h);
                    var e = _scene.Layout.EditNative;
                    if (_edit != IntPtr.Zero)
                    {
                        Win32.SetWindowPos(_edit, IntPtr.Zero, (int)e.X, (int)e.Y, (int)e.Width, (int)e.Height,
                            Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                    }
                    _renderer.Resize(w, h);
                    Invalidate();
                }
                return IntPtr.Zero;
            }
            case Win32.WM_ERASEBKGND:
                return new IntPtr(1);
            case Win32.WM_CTLCOLOREDIT:
            {
                if (_editBrush != IntPtr.Zero)
                {
                    var hdc = wParam;
                    uint bg = _scene.IsLight ? 0xFFFFFFu : 0x2B2B2Bu;
                    uint fg = _scene.IsLight ? 0x1F1814u : 0xFAF7F5u;
                    Win32.SetTextColor(hdc, ColorRef(fg));
                    Win32.SetBkColor(hdc, ColorRef(bg));
                    return _editBrush;
                }
                break;
            }
            case WM_APP_FOCUS:
                Invalidate();
                return IntPtr.Zero;
            case Win32.WM_MOUSEMOVE:
            {
                var (x, y) = ClientXY(lParam);
                if (_scene.PressedButton != DialogButton.None)
                {
                    break;
                }
                int hit = HitButton(x, y);
                if (hit != _scene.HoverButton)
                {
                    _scene.HoverButton = hit;
                    Invalidate();
                }
                bool hand = hit != DialogButton.None;
                Win32.SetCursor(Win32.LoadCursorW(IntPtr.Zero, new IntPtr(hand ? Win32.IDC_HAND : Win32.IDC_ARROW)));
                if (!_trackingLeave)
                {
                    var tme = new Win32.TRACKMOUSEEVENT
                    {
                        cbSize = (uint)Marshal.SizeOf<Win32.TRACKMOUSEEVENT>(),
                        dwFlags = Win32.TME_LEAVE,
                        hwndTrack = _hwnd,
                        dwHoverTime = 0,
                    };
                    Win32.TrackMouseEvent(ref tme);
                    _trackingLeave = true;
                }
                return IntPtr.Zero;
            }
            case Win32.WM_MOUSELEAVE:
                _trackingLeave = false;
                if (_scene.HoverButton != DialogButton.None)
                {
                    _scene.HoverButton = DialogButton.None;
                    Invalidate();
                }
                return IntPtr.Zero;
            case Win32.WM_LBUTTONDOWN:
            {
                var (x, y) = ClientXY(lParam);
                int hit = HitButton(x, y);
                if (hit != DialogButton.None)
                {
                    _scene.PressedButton = hit;
                    _scene.HoverButton = hit;
                    Win32.SetCapture(_hwnd);
                    Invalidate();
                }
                return IntPtr.Zero;
            }
            case Win32.WM_LBUTTONUP:
            {
                int pressed = _scene.PressedButton;
                _scene.PressedButton = DialogButton.None;
                if (pressed != DialogButton.None)
                {
                    Win32.ReleaseCapture();
                    var (x, y) = ClientXY(lParam);
                    int hit = HitButton(x, y);
                    _scene.HoverButton = hit;
                    Invalidate();
                    if (hit == pressed) PerformButton(hit);
                }
                return IntPtr.Zero;
            }
            case Win32.WM_CAPTURECHANGED:
                if (_scene.PressedButton != DialogButton.None)
                {
                    _scene.PressedButton = DialogButton.None;
                    Invalidate();
                }
                return IntPtr.Zero;
            case Win32.WM_APP_SUBMIT:
                Submit();
                return IntPtr.Zero;
            case Win32.WM_CLOSE:
                Win32.DestroyWindow(_hwnd);
                return IntPtr.Zero;
            case Win32.WM_DPICHANGED:
                OnDpiChanged(wParam, lParam);
                return IntPtr.Zero;
            case Win32.WM_DESTROY:
                Cleanup();
                return IntPtr.Zero;
        }
        return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void OnDpiChanged(IntPtr wParam, IntPtr lParam)
    {
        uint newDpi = (uint)(wParam.ToInt64() & 0xFFFF);
        if (newDpi > 0) _dpi = newDpi;
        _scale = _dpi / 96f;
        try
        {
            var suggested = Marshal.PtrToStructure<Win32.RECT>(lParam);
            Win32.SetWindowPos(_hwnd, IntPtr.Zero, suggested.Left, suggested.Top,
                suggested.Right - suggested.Left, suggested.Bottom - suggested.Top,
                Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
        }
        catch { }
        Invalidate();
    }

    private void PerformButton(int button)
    {
        switch (button)
        {
            case DialogButton.Browse:
                BrowseFolder();
                break;
            case DialogButton.Cancel:
                Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                break;
            case DialogButton.Primary:
                Submit();
                break;
        }
    }

    private unsafe void BrowseFolder()
    {
        try
        {
            var clsid = new Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");
            var iid = typeof(IFileOpenDialog).GUID;
            int hr = Win32.CoCreateInstance(ref clsid, IntPtr.Zero, 1 /*CLSCTX_INPROC_SERVER*/, ref iid, out var pDlg);
            if (hr < 0 || pDlg == IntPtr.Zero)
            {
                ShowError("无法打开文件夹选择器");
                return;
            }
            var dlg = (IFileOpenDialog*)pDlg;
            try
            {
                FILEOPENDIALOGOPTIONS opts;
                dlg->GetOptions(&opts);
                dlg->SetOptions(opts | FILEOPENDIALOGOPTIONS.FOS_PICKFOLDERS | FILEOPENDIALOGOPTIONS.FOS_FORCEFILESYSTEM | FILEOPENDIALOGOPTIONS.FOS_PATHMUSTEXIST);
                var title = "选择文件夹";
                fixed (char* pTitle = title)
                {
                    dlg->SetTitle(pTitle);
                }
                var hrShow = dlg->Show(new HWND(_hwnd));
                if (hrShow.Failed) return;
                IShellItem* item = null;
                if (dlg->GetResult(&item).Failed || item == null) return;
                try
                {
                    var hrName = item->GetDisplayName(SIGDN.SIGDN_FILESYSPATH, out var pszPath);
                    if (hrName.Succeeded && pszPath.Value != null)
                    {
                        string path = pszPath.ToString();
                        if (path.Length > 0)
                        {
                            if (_edit != IntPtr.Zero)
                            {
                                Win32.SetWindowTextW(_edit, path);
                                Win32.SendMessageW(_edit, (uint)Win32.EM_SETSEL, IntPtr.Zero, new IntPtr(-1));
                                Win32.SetFocus(_edit);
                            }
                            _editEmpty = false;
                            _scene.EditEmpty = false;
                            _scene.Error = "";
                            Invalidate();
                        }
                    }
                }
                finally
                {
                    item->Release();
                }
            }
            finally
            {
                dlg->Release();
            }
        }
        catch (Exception ex)
        {
            ShowError("无法打开文件夹选择器：" + ex.Message);
        }
    }

    private void ShowError(string message)
    {
        _scene.Error = message;
        Invalidate();
    }

    private void Submit()
    {
        if (_scene.Error.StartsWith("该托盘已不存在", StringComparison.Ordinal)) return;
        string raw = _edit != IntPtr.Zero ? Win32.GetWindowTextString(_edit) : "";
        raw = raw.Trim().Trim('"').Trim();
        if (raw.Length == 0)
        {
            ShowError("请输入或选择文件夹路径。");
            return;
        }
        string full;
        try
        {
            full = Path.GetFullPath(raw);
        }
        catch
        {
            ShowError("路径格式不正确，请检查后重试。");
            return;
        }
        if (!Directory.Exists(full))
        {
            ShowError("文件夹不存在，请检查路径。");
            return;
        }

        try
        {
            var config = _store.Load();
            if (_mode == DialogMode.ChangePath)
            {
                var target = config.Widgets.FirstOrDefault(w => string.Equals(w.Id, _changeId, StringComparison.OrdinalIgnoreCase));
                if (target == null)
                {
                    ShowError("该托盘已不存在，可能已被关闭。");
                    return;
                }
                target.FolderPath = full;
                target.DisplayName = FolderNameOf(full);
                target.Visible = true;
                _store.Save(config);
                FinishSave();
                return;
            }

            var existing = config.Widgets.FirstOrDefault(w => string.Equals(w.FolderPath, full, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                FinishSave();
                return;
            }

            int slot = config.Widgets.Count;
            var cfg = new WidgetConfig
            {
                Id = Guid.NewGuid().ToString("N"),
                FolderPath = full,
                DisplayName = FolderNameOf(full),
                Form = WidgetForm.DesktopWidget,
                Columns = WidgetLimits.DefaultColumns,
                Rows = WidgetLimits.DefaultRows,
                X = 80 + (slot % 3) * 520,
                Y = 80 + (slot / 3) * 660,
                Visible = true,
                BackgroundOpacity = WidgetLimits.DefaultBackgroundOpacity,
            };
            config.Widgets.Add(cfg);
            if (!config.HasCreatedWidget)
            {
                config.HasCreatedWidget = true;
                config.StartWithWindows = true;
            }
            _store.Save(config);
            AutoStart.Apply(config.StartWithWindows, ToolLocator.FindHostExe());
            FinishSave();
        }
        catch (Exception ex)
        {
            ShowError("保存失败：" + ex.Message);
        }
    }

    private static string FolderNameOf(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    private void FinishSave()
    {
        try
        {
            Saved?.Invoke();
        }
        catch
        {
            // 回调失败不影响保存结果
        }
        Win32.DestroyWindow(_hwnd);
    }

    private static (int x, int y) ClientXY(IntPtr lParam)
    {
        long v = lParam.ToInt64();
        return ((short)(v & 0xFFFF), (short)((v >> 16) & 0xFFFF));
    }

    private void Cleanup()
    {
        if (_disposed) return;
        _disposed = true;
        Instances.Remove(_hwnd);
        if (ReferenceEquals(Current, this)) Current = null;
        try { _renderer.Dispose(); } catch { }
        if (_editBrush != IntPtr.Zero) Win32.DeleteObject(_editBrush);
        if (_editFont != IntPtr.Zero) Win32.DeleteObject(_editFont);
        if (_quitOnDestroy) Win32.PostQuitMessage(0);
    }

    public void Dispose()
    {
        if (!_disposed && Win32.IsWindow(_hwnd)) Win32.DestroyWindow(_hwnd);
    }
}

/// <summary>独立对话框进程（--create-tray / --change-path）：保存后通知/拉起常驻宿主。</summary>
internal static class DialogApp
{
    public static int Run(string[] args)
    {
        DialogMode mode = DialogMode.CreateTray;
        string? changeId = null;
        if (args.Length >= 1 && string.Equals(args[0], "--change-path", StringComparison.OrdinalIgnoreCase))
        {
            mode = DialogMode.ChangePath;
            changeId = args.Length >= 2 ? args[1] : "";
        }
        else if (args.Length >= 1 && string.Equals(args[0], "--create-tray", StringComparison.OrdinalIgnoreCase))
        {
            mode = DialogMode.CreateTray;
        }

        try
        {
            DialogWindow.Open(mode, changeId, quitOnDestroy: true, onSaved: () =>
            {
                bool hostRunning = Win32.FindWindowW("DesktopPalletTrayHost", null) != IntPtr.Zero;
                if (!hostRunning)
                {
                    try
                    {
                        var exe = ToolLocator.FindHostExe();
                        if (!string.IsNullOrEmpty(exe))
                        {
                            Process.Start(new ProcessStartInfo(exe)
                            {
                                UseShellExecute = false,
                                WorkingDirectory = Path.GetDirectoryName(exe)!,
                            });
                        }
                    }
                    catch { }
                }
                var msg = Win32.RegisterWindowMessageW(ConfigMessages.ConfigChanged);
                if (msg != 0) Win32.PostMessageW(new IntPtr(0xFFFF), msg, IntPtr.Zero, IntPtr.Zero);
            });
        }
        catch (Exception ex)
        {
            try
            {
                Directory.CreateDirectory(ConfigPaths.RootDirectory);
                File.AppendAllText(Path.Combine(ConfigPaths.RootDirectory, "host.log"),
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} dialog-init-fail: {ex}\n");
            }
            catch { }
            return 3;
        }

        while (Win32.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessageW(ref msg);
        }
        return 0;
    }
}
