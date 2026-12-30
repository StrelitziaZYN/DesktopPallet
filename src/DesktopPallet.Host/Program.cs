using System.Diagnostics;
using System.Text.Json;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Probe;
using DesktopPallet.Host.Services;
using DesktopPallet.Host.Widgets;

namespace DesktopPallet.Host;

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
            if (args.Length >= 2 && args[0] == "--lint")
            {
                var errors = WidgetSpecLinter.LintPath(args[1], out var subject);
                if (errors.Count == 0)
                {
                    Console.WriteLine($"lint ok: {subject}");
                    return 0;
                }
                Console.Error.WriteLine($"lint failed: {subject} ({errors.Count} error(s))");
                foreach (var e in errors) Console.Error.WriteLine("  - " + e);
                return 1;
            }

            if (args.Length >= 2 && args[0] == "--pack")
            {
                return PackWidget(args);
            }

            if (args.Length >= 2 && args[0] == "--purge-widget")
            {
                if (!TryEnsureConfigReady(showDialog: false)) return 4;
                // v3：删除组件实例配置与缓存目录（兼容清理旧 widget-data）
                string rawId = Path.GetFileName(args[1]);
                string cfgDir = ConfigPaths.WidgetConfigDirectory(rawId);
                string dataDir = Path.Combine(ConfigPaths.RootDirectory, "widget-data", ConfigPaths.SafeDirName(rawId));
                string cacheRoot = Path.Combine(ConfigPaths.RootDirectory, "widget-cache");
                int removed = 0;
                try { if (Directory.Exists(cfgDir)) { Directory.Delete(cfgDir, true); removed++; } } catch { }
                try { if (Directory.Exists(dataDir)) { Directory.Delete(dataDir, true); removed++; } } catch { }
                try
                {
                    if (Directory.Exists(cacheRoot))
                        foreach (var d in Directory.EnumerateDirectories(cacheRoot).Where(d => Path.GetFileName(d).StartsWith(rawId + "-", StringComparison.OrdinalIgnoreCase)))
                        { Directory.Delete(d, true); removed++; }
                }
                catch { }
                Console.WriteLine($"purged widget '{rawId}': {removed} director(y/ies) removed");
                return 0;
            }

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
                if (ConfigPaths.HostLogEnabled)
                {
                    try
                    {
                        File.AppendAllText(ConfigPaths.HostLogFile,
                            $"{DateTime.Now:HH:mm:ss.fff} launch-diag: pid={p.Id}; exited={exited}; code={(exited ? p.ExitCode : 0)}{Environment.NewLine}");
                    }
                    catch { }
                }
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
                    if (ConfigPaths.HostLogEnabled)
                    {
                        try
                        {
                            Directory.CreateDirectory(ConfigPaths.RootDirectory);
                            File.AppendAllText(ConfigPaths.HostLogFile,
                                $"{DateTime.Now:HH:mm:ss.fff} open-fail: {ex.Message}{Environment.NewLine}");
                        }
                        catch { }
                    }
                    return 3;
                }
            }

            if (args.Length >= 1 && (args[0] == "--create-tray" || args[0] == "--change-path"))
            {
                return DialogApp.Run(args);
            }

            if (args.Length >= 1 && args[0] == "--list-widgets")
            {
                if (!TryEnsureConfigReady(showDialog: false)) return 4;
                // 诊断：列出同目录 widgets/ 下发现并加载的所有外部组件，验证"放入即加载"。
                // 与运行期共用 HostActions.ListWidgets 唯一实现（CLI 不再另写一遍取帧逻辑）。
                HostActions.ListWidgets(Console.WriteLine, CreateRegistry, AppendHostLog);
                return 0;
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

    private static int RunResident()
    {
        if (!TryEnsureConfigReady(showDialog: true)) return 4;
        // 规范 v2.0 装配：仅加载声明式组件（宿主直接渲染，无脚本宿主子进程）。
        // 组件注册表由宿主消费：按配置 Kind/WidgetId 创建对应托盘窗口。
        using var registry = CreateRegistry();
        registry.DiscoverAndLoad();

        var host = new ResidentHost(ProcessWatch, registry);
        // 系统关机/注销：PostQuitMessage 让主机退出后由 host.Dispose 并发关闭 provider；
        // 不阻塞关机流程（每个托盘窗口的 WndProc 也会收到 WM_QUERYENDSESSION）。
        Win32.SetProcessShutdownParameters(0x3FF, 0);
        UiThreadWatchdog.Start();
        while (Win32.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            long startTick = Environment.TickCount64;
            UiThreadWatchdog.BeginMessage(msg.message, msg.hwnd, msg.wParam);
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessageW(ref msg);
            UiThreadWatchdog.EndMessage(msg.message, msg.hwnd, msg.wParam, startTick);
        }
        host.Dispose();
        return 0;
    }

    internal static void AppendHostLog(string msg)
    {
        if (!ConfigPaths.HostLogEnabled) return;
        try
        {
            Directory.CreateDirectory(ConfigPaths.RootDirectory);
            File.AppendAllText(ConfigPaths.HostLogFile,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>
    /// 入口防护：探测程序目录可写、迁移旧配置并生成默认 config.json。
    /// 程序目录不可写时直接报错退出（不做 LocalAppData 回退）。
    /// </summary>
    private static bool TryEnsureConfigReady(bool showDialog)
    {
        try
        {
            ConfigPaths.EnsureInitialized();
            return true;
        }
        catch (ConfigAccessException ex)
        {
            if (showDialog)
            {
                try
                {
                    Win32.MessageBoxW(IntPtr.Zero, ex.Message, "DesktopPallet 启动失败",
                        Win32.MB_OK | Win32.MB_ICONERROR | Win32.MB_TOPMOST);
                }
                catch { }
            }
            else
            {
                try { Console.Error.WriteLine(ex.Message); } catch { }
            }
            return false;
        }
    }

    /// <summary>
    /// 构造组件注册表。宿主能力按 capability-gate 原则授予：
    /// 渲染/交互/定时/主题/度量/自绘画布/本地存储默认授予；敏感能力（File/Shell/FileOps）仅当 manifest 显式声明才授予；
    /// Network/Canvas 不授予。
    /// </summary>
    private static WidgetRegistry CreateRegistry()
    {
        var hostContext = new WidgetHostContext
        {
            AbiVersion = WidgetAbi.Version,
            DataDirectory = ConfigPaths.RootDirectory,
            Theme = ThemeModes.System,
            DpiScale = Win32.GetDpiForSystem() / 96.0,
            // capabilities 仅为 manifest 兼容/能力预览字段，不再作为运行时门控。
        };

        var registry = new WidgetRegistry(AppContext.BaseDirectory, hostContext, AppendHostLog);
        Catalog.Shared.SetRegistry(registry);
        return registry;
    }

    /// <summary>打包组件目录为 .zip。</summary>
    private static int PackWidget(string[] args)
    {
        try
        {
            var flags = ParseFlags(args, 1);
            string flag(string name, string fallback = "") =>
                flags.TryGetValue("--" + name, out var v) ? v : fallback;

            string inputDir = flag("dir");
            string outPath = flag("out");
            if (inputDir.Length == 0 || outPath.Length == 0)
            {
                Console.Error.WriteLine("usage: --pack --dir <dir> --out <x.zip> [--entry widget.js] (dir 内 manifest.json 优先；无清单时回退 [--id id] [--name name] [--kind kind] [--version 1.0.0] [--min-abi 4] [--caps 831] [--columns 3] [--rows 2] [--interval 2000])");
                return 2;
            }
            WidgetPackageManifest manifest;
            string manifestFile = Path.Combine(inputDir, "manifest.json");
            if (File.Exists(manifestFile))
            {
                // 官方规范 v1：以插件源目录 manifest.json 为唯一清单来源（打包前先 lint）
                manifest = JsonSerializer.Deserialize(File.ReadAllText(manifestFile), PackageJsonContext.Default.WidgetPackageManifest)
                    ?? throw new InvalidDataException("manifest.json invalid");
                var lint = WidgetSpecLinter.Validate(manifest);
                if (lint.Count > 0)
                {
                    Console.Error.WriteLine($"lint failed for {manifestFile} ({lint.Count} error(s)):");
                    foreach (var e in lint) Console.Error.WriteLine("  - " + e);
                    return 1;
                }
            }
            else
            {
                manifest = new WidgetPackageManifest
                {
                    Id = flag("id", "widget.sample"),
                    Name = flag("name", flag("id", "widget.sample")),
                    Version = flag("version", "1.0.0"),
                    Kind = flag("kind", "generic"),
                    MinCoreAbi = int.TryParse(flag("min-abi", WidgetAbi.Version.ToString()), out var abi) ? abi : WidgetAbi.Version,
                    Columns = int.TryParse(flag("columns", "3"), out var cols) ? cols : 3,
                    Rows = int.TryParse(flag("rows", "2"), out var rowsVal) ? rowsVal : 2,
                    IntervalMs = int.TryParse(flag("interval", "2000"), out var interval) ? interval : 2000,
                };
                if (int.TryParse(flag("caps", ""), out var caps))
                {
                    manifest.Capabilities = (WidgetCapability)caps;
                }
            }
            WidgetPackageReader.Pack(inputDir, manifest, outPath, Console.WriteLine);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("pack failed: " + ex.Message);
            return 2;
        }
    }
}
