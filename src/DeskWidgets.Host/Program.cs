using System.Diagnostics;
using System.Text.Json;
using DeskWidgets.Core;
using DeskWidgets.Host.Interop;
using DeskWidgets.Host.Native;
using DeskWidgets.Host.Probe;
using DeskWidgets.Host.Widgets;

namespace DeskWidgets.Host;

internal static class Program
{
    private static readonly Stopwatch ProcessWatch = Stopwatch.StartNew();
    private static DateTime _processStartTime;

    [STAThread]
    private static int Main(string[] args)
    {
        _processStartTime = Process.GetCurrentProcess().StartTime;
        Win32.SetProcessDpiAwarenessContext(new IntPtr(-4)); // PER_MONITOR_AWARE_V2
        Win32.CoInitializeEx(IntPtr.Zero, 0x2);              // COINIT_APARTMENTTHREADED

        try
        {
            if (args.Length >= 2 && args[0] == "--launch")
            {
                var target = args[1];
                var info = new ProcessStartInfo(target)
                {
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(target)!,
                };
                foreach (var a in args.Skip(2)) info.ArgumentList.Add(a);
                var p = Process.Start(info)!;
                Thread.Sleep(1500);
                bool exited = p.HasExited;
                File.AppendAllText(Path.Combine(ConfigPaths.RootDirectory, "host.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} launch-diag: pid={p.Id}; exited={exited}; code={(exited ? p.ExitCode : 0)}{Environment.NewLine}");
                if (!exited) p.Kill();
                return 0;
            }

            if (args.Length >= 2 && args[0] == "--open")
            {
                // 一次性启动助手：由宿主拉起本进程，再由本进程打开目标程序后立即退出
                var target = args[1];
                try
                {
                    var info = new ProcessStartInfo(target)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = Path.GetDirectoryName(target)!,
                    };
                    foreach (var a in args.Skip(2)) info.ArgumentList.Add(a);
                    Process.Start(info);
                    return 0;
                }
                catch (Exception ex)
                {
                    try
                    {
                        Directory.CreateDirectory(ConfigPaths.RootDirectory);
                        File.AppendAllText(Path.Combine(ConfigPaths.RootDirectory, "host.log"),
                            $"{DateTime.Now:HH:mm:ss.fff} open-fail: {ex.Message}{Environment.NewLine}");
                    }
                    catch { }
                    return 3;
                }
            }

            if (args.Length >= 1 && (args[0] == "--create-tray" || args[0] == "--change-path"))
            {
                return DialogApp.Run(args);
            }

            if (args.Length >= 1 && args[0] == "--probe")
            {
                var outDir = args.Length >= 2 ? args[1] : Path.Combine(AppContext.BaseDirectory, "probe-out");
                return ProbeRunner.Run(outDir);
            }

            if (args.Length >= 1 && args[0] == "--desktop-toggle")
            {
                Win32.keybd_event(0x5B, 0, 0, UIntPtr.Zero);
                Win32.keybd_event(0x44, 0, 0, UIntPtr.Zero);
                Win32.keybd_event(0x44, 0, 2, UIntPtr.Zero);
                Win32.keybd_event(0x5B, 0, 2, UIntPtr.Zero);
                Thread.Sleep(700);
                return 0;
            }

            if (args.Length >= 2 && args[0] == "--screenshot")
            {
                int x = args.Length >= 6 ? int.Parse(args[2]) : Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
                int y = args.Length >= 6 ? int.Parse(args[3]) : Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
                int w = args.Length >= 6 ? int.Parse(args[4]) : Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
                int h = args.Length >= 6 ? int.Parse(args[5]) : Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);
                var err = ScreenCapture.Capture(args[1], x, y, w, h);
                if (err.Length > 0)
                {
                    File.WriteAllText(args[1] + ".err.txt", err);
                    return 1;
                }
                return 0;
            }

            if (args.Length >= 1 && args[0] == "--spike")
            {
                return RunSpike(args);
            }

            // 默认 / --resident：常驻宿主
            return RunResident();
        }
        finally
        {
            Win32.CoUninitialize();
        }
    }

    private static Dictionary<string, string> ParseFlags(string[] args, int startIndex)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = startIndex; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--")) continue;
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
            {
                result[a] = args[++i];
            }
            else
            {
                result[a] = "true";
            }
        }
        return result;
    }

    private static (DesktopMetrics metrics, DesktopProbe.DesktopLayerSnapshot snap, uint dpi) ResolveDesktop()
    {
        var snap = DesktopProbe.Capture(prepareWorkerW: true);
        uint dpi = Win32.GetDpiForSystem();
        DesktopProbe.TryGetListViewOrigin(snap, out var ox, out var oy);
        var live = ShellBridge.QueryDesktopViewMetrics(snap.DefViewHwnd);
        var reg = MetricsResolver.ReadRegistryMetrics();
        var spi = MetricsResolver.ReadSpi();
        var metrics = MetricsResolver.Resolve(dpi, live, reg, spi, ox, oy);
        return (metrics, snap, dpi);
    }

    private static string? DefaultFolder()
    {
        foreach (var folder in DesktopCatalog.ListDesktopFolders())
        {
            var items = FolderReader.Read(folder.FullPath);
            if (items.Count > 0) return folder.FullPath;
        }
        return DesktopCatalog.ListDesktopFolders().FirstOrDefault()?.FullPath;
    }

    private static int RunSpike(string[] args)
    {
        var flags = ParseFlags(args, 1);
        string flag(string name, string fallback) => flags.TryGetValue("--" + name, out var v) ? v : fallback;

        var outDir = flag("out", Path.Combine(AppContext.BaseDirectory, "spike-out"));
        Directory.CreateDirectory(outDir);

        var folder = flag("folder", "");
        if (folder.Length == 0) folder = DefaultFolder() ?? "";
        if (folder.Length == 0 || !Directory.Exists(folder))
        {
            File.WriteAllText(Path.Combine(outDir, "widget-diag.json"), "{\"error\":\"folder not found: " + folder.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"}");
            return 2;
        }

        var seconds = int.TryParse(flag("seconds", "20"), out var s) ? s : 20;
        var mode = flag("mode", "auto");
        var columns = int.TryParse(flag("cols", WidgetLimits.DefaultColumns.ToString()), out var c) ? Math.Clamp(c, WidgetLimits.MinColumns, WidgetLimits.MaxColumns) : WidgetLimits.DefaultColumns;
        var rows = int.TryParse(flag("rows", WidgetLimits.DefaultRows.ToString()), out var r) ? Math.Clamp(r, WidgetLimits.MinRows, WidgetLimits.MaxRows) : WidgetLimits.DefaultRows;
        var x = int.TryParse(flag("x", "80"), out var px) ? px : 80;
        var y = int.TryParse(flag("y", "80"), out var py) ? py : 80;
        var title = flag("title", "");
        var id = flag("id", "spike");
        var noManager = flags.ContainsKey("--no-manager");
        var diag = new WidgetDiag
        {
            StartUtc = DateTime.UtcNow.ToString("o"),
            RequestedMode = mode,
            WidgetId = id,
        };

        try
        {
            var (metrics, snap, dpi) = ResolveDesktop();
            var widgetArgs = new WidgetArgs
            {
                Id = id,
                FolderPath = folder,
                Title = title.Length > 0 ? title : new DirectoryInfo(folder).Name,
                Columns = columns,
                Rows = rows,
                X = x,
                Y = y,
                Metrics = metrics,
                Dpi = dpi,
                RequestedMode = mode,
                Snap = snap,
                EnableAcrylicProbe = !flags.ContainsKey("--no-acrylic"),
            };

            var widget = WidgetWindow.Create(widgetArgs, diag, ProcessWatch);
            diag.StartupMs = Math.Round((DateTime.Now - _processStartTime).TotalMilliseconds, 1);
            widget.ChangePathRequested += wid =>
            {
                if (!noManager)
                {
                    try { DialogWindow.Open(DialogMode.ChangePath, string.IsNullOrEmpty(wid) ? id : wid, false, null); }
                    catch { }
                }
            };
            widget.CloseRequested += wid =>
            {
                if (diag.Events.Count < 200) diag.Events.Add($"close-requested: {wid}");
            };
            widget.PositionCommitted += (wid, nx, ny) =>
            {
                if (diag.Events.Count < 200) diag.Events.Add($"position-committed: {nx},{ny}");
            };
            widget.GeometryCommitted += (wid, nx, ny, cols, rows) =>
            {
                if (diag.Events.Count < 200) diag.Events.Add($"geometry-committed: {nx},{ny} {cols}x{rows}");
            };
            widget.OpacityCommitted += (wid, opacity) =>
            {
                if (diag.Events.Count < 200) diag.Events.Add($"opacity-committed: {opacity:0.00}");
            };

            TrayIcon? tray = null;
            if (!flags.ContainsKey("--no-tray"))
            {
                try
                {
                    tray = new TrayIcon("Desktop Pallet");
                    tray.CreateTrayRequested += () =>
                    {
                        if (!noManager)
                        {
                            try { DialogWindow.Open(DialogMode.CreateTray, null, false, null); }
                            catch { }
                        }
                    };
                    tray.BootToggleRequested += on => { if (diag.Events.Count < 200) diag.Events.Add($"boot-toggle: {on}"); };
                    tray.ThemeRequested += mode => { if (diag.Events.Count < 200) diag.Events.Add($"theme-requested: {mode}"); };
                    tray.ExitRequested += () => Win32.PostQuitMessage(0);
                }
                catch (Exception ex)
                {
                    diag.Errors.Add("tray: " + ex.Message);
                }
            }

            if (seconds > 0)
            {
                Win32.SetTimer(widget.Handle, (UIntPtr)2, (uint)(seconds * 1000), IntPtr.Zero);
            }

            while (Win32.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                Win32.TranslateMessage(ref msg);
                Win32.DispatchMessageW(ref msg);
            }

            var proc = Process.GetCurrentProcess();
            proc.Refresh();
            diag.WorkingSetBytes = proc.WorkingSet64;
            diag.PrivateBytes = proc.PrivateMemorySize64;
            diag.PeakWorkingSetBytes = proc.PeakWorkingSet64;
            diag.CpuTotalMs = Math.Round(proc.TotalProcessorTime.TotalMilliseconds, 1);
            diag.ActiveSeconds = Math.Round(ProcessWatch.Elapsed.TotalSeconds, 2);
            diag.AvgCpuPercent = diag.ActiveSeconds > 0 ? Math.Round(diag.CpuTotalMs / (diag.ActiveSeconds * 1000.0) * 100.0, 3) : 0;

            widget.Dispose();
            tray?.Dispose();
            return WriteDiag(outDir, diag);
        }
        catch (Exception ex)
        {
            diag.Errors.Add("fatal: " + ex);
            return WriteDiag(outDir, diag, 3);
        }
    }

    private static int WriteDiag(string outDir, WidgetDiag diag, int exitCode = 0)
    {
        var json = JsonSerializer.Serialize(diag, DiagJsonContext.Default.WidgetDiag);
        File.WriteAllText(Path.Combine(outDir, "widget-diag.json"), json);
        return exitCode;
    }

    private static int RunResident()
    {
        var host = new ResidentHost(ProcessWatch);
        while (Win32.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessageW(ref msg);
        }
        host.Dispose();
        return 0;
    }
}
