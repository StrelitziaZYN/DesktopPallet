using System.Diagnostics;
using DesktopPallet.Core;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Native;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace DesktopPallet.WinUI;

/// <summary>
/// WinUI 3 宿主装配：
///  - 默认 / --resident：配置初始化 → ScriptHost 管理器 → 组件注册表（widgets/ 包与开发目录）→ 常驻托盘管理；
///  - --change-path &lt;instanceId&gt; / --create-tray：独立路径对话框（保存后通知或拉起常驻宿主并退出）；
///  - --list-widgets / --pack / --purge-widget 等纯 CLI 由 Program 在 WinUI 初始化前处理。
/// </summary>
public sealed class AppHost
{
    private ResidentManager? _resident;
    private ScriptHostClient? _scriptHost;
    private WidgetRegistry? _registry;
    private PathDialog? _standaloneDialog;
    private bool _shuttingDown;

    public void Start(string[] args)
    {
        AppLog.LogPath = ConfigPaths.HostLogFile;
        try
        {
            ConfigPaths.EnsureInitialized();
        }
        catch (ConfigAccessException ex)
        {
            AppLog.Write("config-init-fail: " + ex.Message);
            try
            {
                Win32.MessageBoxW(IntPtr.Zero, ex.Message, "DesktopPallet 启动失败",
                    Win32.MB_OK | Win32.MB_ICONERROR | Win32.MB_TOPMOST);
            }
            catch { }
            Environment.Exit(4);
            return;
        }

        string argLine = args.Length > 0 ? string.Join(' ', args) : "(resident)";
        AppLog.Write($"winui-host-start args={argLine} root={ConfigPaths.RootDirectory}");

        if (args.Length >= 1 && (string.Equals(args[0], "--change-path", StringComparison.OrdinalIgnoreCase)
            || string.Equals(args[0], "--create-tray", StringComparison.OrdinalIgnoreCase)))
        {
            RunStandaloneDialog(args);
            return;
        }

        RunResident();
    }

    private void RunStandaloneDialog(string[] args)
    {
        bool change = string.Equals(args[0], "--change-path", StringComparison.OrdinalIgnoreCase);
        string? id = change ? (args.Length >= 2 ? args[1] : "") : null;
        AppLog.Write($"standalone-dialog mode={(change ? "change-path" : "create-tray")} id={id}");
        _standaloneDialog = new PathDialog(
            change ? PathDialogMode.ChangePath : PathDialogMode.CreateTray,
            id,
            onSaved: AfterStandaloneSave,
            onClosed: () =>
            {
                if (_shuttingDown) return;
                _shuttingDown = true;
                AppLog.Write("standalone-dialog-closed");
                Application.Current.Exit();
                Environment.Exit(0);
            });
    }

    private static void AfterStandaloneSave()
    {
        try
        {
            bool hostRunning = Win32.FindWindowW("DesktopPalletTrayHost", null) != IntPtr.Zero;
            if (!hostRunning)
            {
                try
                {
                    var exe = HostServices.ExePath;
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
        }
        catch (Exception ex)
        {
            AppLog.Write("standalone-notify-fail: " + ex.Message);
        }
    }

    private void RunResident()
    {
        _scriptHost = ScriptHostClient.Initialize(HostServices.ExePath, msg => AppLog.Write(msg));
        _registry = HostServices.CreateRegistry();
        int loaded = _registry.DiscoverAndLoad();
        AppLog.Write($"widgets-loaded: {loaded} root={_registry.WidgetsRoot}");
        try { AppLog.Write($"backdrop-support acrylic={DesktopAcrylicController.IsSupported()} mica={MicaController.IsSupported()}"); } catch (Exception ex) { AppLog.Write("backdrop-support-fail: " + ex.Message); }
        foreach (var err in _registry.LoadErrors) AppLog.Write("widget-load-error: " + err);

        var dq = DispatcherQueue.GetForCurrentThread();
        if (dq == null)
        {
            AppLog.Write("no-dispatcher-queue");
            Environment.Exit(5);
            return;
        }
        _resident = new ResidentManager(dq, _registry);
        _resident.ExitRequested += Shutdown;
    }

    private void Shutdown()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        AppLog.Write("exit-requested");
        try { _resident?.Dispose(); } catch (Exception ex) { AppLog.Write("dispose-resident-fail: " + ex.Message); }
        try { _registry?.Dispose(); } catch (Exception ex) { AppLog.Write("dispose-registry-fail: " + ex.Message); }
        try { _scriptHost?.Dispose(); } catch (Exception ex) { AppLog.Write("dispose-scripthost-fail: " + ex.Message); }
        _resident = null;
        _registry = null;
        _scriptHost = null;
        try { Application.Current.Exit(); } catch { }
        Environment.Exit(0);
    }
}
