using DesktopPallet.Core;
using DesktopPallet.Host.Native;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;

namespace DesktopPallet.WinUI;

/// <summary>
/// 任务栏托盘图标菜单的锚点窗口 + WinUI MenuFlyout：
/// 点击托盘图标时在光标处显示 XAML 菜单（组件管理… / 开机启动 / 主题 ▸ 深色·浅色·跟随系统 / 退出）。
/// </summary>
internal sealed class TrayMenuWindow : IDisposable
{
    private readonly Window _window;
    private readonly Grid _anchor;
    private bool _shown;
    private bool _flyoutOpen;
    private bool _loaded;
    private bool _disposed;
    private Action? _pendingShow;

    public TrayMenuWindow()
    {
        _anchor = new Grid
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Width = 1,
            Height = 1,
        };
        _anchor.Loaded += OnAnchorLoaded;
        _window = new Window { Title = "DesktopPallet Menu", Content = _anchor };
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        try
        {
            var p = _window.AppWindow.Presenter as OverlappedPresenter;
            if (p != null)
            {
                p.SetBorderAndTitleBar(false, false);
                p.IsResizable = false;
                p.IsMaximizable = false;
                p.IsMinimizable = false;
                p.IsAlwaysOnTop = true;
            }
        }
        catch { }
        long style = Win32.GetWindowLongPtr(hwnd, NativeExt.GWL_STYLE).ToInt64();
        style &= ~(long)(NativeExt.WS_CAPTION | NativeExt.WS_THICKFRAME | NativeExt.WS_SYSMENU | NativeExt.WS_MINIMIZEBOX | NativeExt.WS_MAXIMIZEBOX);
        Win32.SetWindowLongPtr(hwnd, NativeExt.GWL_STYLE, new IntPtr(style));
        long ex = Win32.GetWindowLongPtr(hwnd, NativeExt.GWL_EXSTYLE).ToInt64();
        ex = (ex | NativeExt.WS_EX_TOOLWINDOW) & ~(long)NativeExt.WS_EX_APPWINDOW;
        Win32.SetWindowLongPtr(hwnd, NativeExt.GWL_EXSTYLE, new IntPtr(ex));
    }

    private void OnAnchorLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        if (_pendingShow != null)
        {
            _shown = true;
            OnAnchorLoadedShowPending();
        }
    }

    public void ShowMenu(bool bootEnabled, string themeMode,
        Action onManager, Action<bool> onBoot, Action<string> onTheme, Action onExit)
    {
        if (_disposed || _flyoutOpen || _pendingShow != null) return;
        Win32.GetCursorPos(out var pt);
        try { _window.AppWindow.MoveAndResize(new RectInt32(pt.X, pt.Y, 1, 1)); } catch { }
        if (!_loaded)
        {
            // 首次显示：锚点尚未进入 XAML 树，等 Loaded 后再弹出 MenuFlyout
            _pendingShow = () => ShowFlyout(bootEnabled, themeMode, onManager, onBoot, onTheme, onExit);
            try { _window.AppWindow.Show(); } catch { }
            try { _window.Activate(); } catch { }
            return;
        }
        ShowWindowAtCursor();
        ShowFlyout(bootEnabled, themeMode, onManager, onBoot, onTheme, onExit);
    }

    private void ShowWindowAtCursor()
    {
        Win32.GetCursorPos(out var pt);
        try { _window.AppWindow.MoveAndResize(new RectInt32(pt.X, pt.Y, 1, 1)); } catch { }
        if (!_shown)
        {
            try { _window.AppWindow.Show(); } catch { }
            _shown = true;
        }
        try { _window.Activate(); } catch { }
    }

    private void OnAnchorLoadedShowPending()
    {
        var pending = _pendingShow;
        _pendingShow = null;
        if (_disposed || pending == null) return;
        _shown = true;
        pending();
    }

    private void ShowFlyout(bool bootEnabled, string themeMode,
        Action onManager, Action<bool> onBoot, Action<string> onTheme, Action onExit)
    {
        if (_disposed) return;
        string theme = ThemeModes.Normalize(themeMode);
        var flyout = new MenuFlyout();
        var manager = new MenuFlyoutItem { Text = "组件管理…" };
        AutomationProperties.SetAutomationId(manager, "tray-menu-manager");
        manager.Click += (_, _) => onManager();
        flyout.Items.Add(manager);
        flyout.Items.Add(new MenuFlyoutSeparator());

        var boot = new ToggleMenuFlyoutItem { Text = "开机启动", IsChecked = bootEnabled };
        AutomationProperties.SetAutomationId(boot, "tray-menu-boot");
        boot.Click += (_, _) => onBoot(boot.IsChecked);
        flyout.Items.Add(boot);
        flyout.Items.Add(new MenuFlyoutSeparator());

        var themeMenu = new MenuFlyoutSubItem { Text = "主题" };
        AutomationProperties.SetAutomationId(themeMenu, "tray-menu-theme");
        var dark = new RadioMenuFlyoutItem { Text = "深色", GroupName = "dp-theme", IsChecked = theme == ThemeModes.Dark };
        AutomationProperties.SetAutomationId(dark, "tray-menu-theme-dark");
        dark.Click += (_, _) => onTheme(ThemeModes.Dark);
        var light = new RadioMenuFlyoutItem { Text = "浅色", GroupName = "dp-theme", IsChecked = theme == ThemeModes.Light };
        AutomationProperties.SetAutomationId(light, "tray-menu-theme-light");
        light.Click += (_, _) => onTheme(ThemeModes.Light);
        var system = new RadioMenuFlyoutItem { Text = "跟随系统", GroupName = "dp-theme", IsChecked = theme == ThemeModes.System };
        AutomationProperties.SetAutomationId(system, "tray-menu-theme-system");
        system.Click += (_, _) => onTheme(ThemeModes.System);
        themeMenu.Items.Add(dark);
        themeMenu.Items.Add(light);
        themeMenu.Items.Add(system);
        flyout.Items.Add(themeMenu);
        flyout.Items.Add(new MenuFlyoutSeparator());

        var exit = new MenuFlyoutItem { Text = "退出" };
        AutomationProperties.SetAutomationId(exit, "tray-menu-exit");
        exit.Click += (_, _) => onExit();
        flyout.Items.Add(exit);

        _flyoutOpen = true;
        flyout.Closed += (_, _) =>
        {
            _flyoutOpen = false;
            try { _window.AppWindow.Hide(); } catch { }
        };
        try
        {
            flyout.ShowAt(_anchor, new FlyoutShowOptions
            {
                Position = new Point(0, 0),
                Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            });
        }
        catch (Exception ex)
        {
            _flyoutOpen = false;
            AppLog.Write("tray-menu-fail: " + ex.Message);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pendingShow = null;
        try { _window.Close(); } catch { }
    }
}
