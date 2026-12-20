using System.Diagnostics;
using System.Text.Json;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Probe;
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
            if (args.Length >= 2 && args[0] == "--host")
            {
                // v3 Host 子进程：QuickJS 脚本执行与权限管控，全局单例，服务 Core 的请求。
                try { return ScriptHostRunner.Run(args); }
                catch { return 9; }
            }

            if (args.Length >= 2 && args[0] == "--make-key")
            {
                return MakePublisherKey(args[1]);
            }

            if (args.Length >= 2 && args[0] == "--pack")
            {
                return PackWidget(args);
            }

            if (args.Length >= 2 && args[0] == "--purge-widget")
            {
                // v3：删除组件数据与缓存目录（不再涉及 ACL/AppContainer 撤销）
                string id = Path.GetFileName(args[1]);
                string dataDir = Path.Combine(ConfigPaths.RootDirectory, "widget-data", id);
                string cacheRoot = Path.Combine(ConfigPaths.RootDirectory, "widget-cache");
                int removed = 0;
                try { if (Directory.Exists(dataDir)) { Directory.Delete(dataDir, true); removed++; } } catch { }
                try
                {
                    if (Directory.Exists(cacheRoot))
                        foreach (var d in Directory.EnumerateDirectories(cacheRoot).Where(d => Path.GetFileName(d).StartsWith(id + "-", StringComparison.OrdinalIgnoreCase)))
                        { Directory.Delete(d, true); removed++; }
                }
                catch { }
                Console.WriteLine($"purged widget '{id}': {removed} director(y/ies) removed");
                return 0;
            }

            if (args.Length >= 2 && args[0] == "--trust-key")
            {
                return TrustKey(args);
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

            if (args.Length >= 1 && args[0] == "--list-widgets")
            {
                // 诊断：列出同目录 widgets/ 下发现并加载的所有外部组件，验证"放入即加载"。
                bool allowUnsigned = args.Contains("--allow-unsigned") || AllowUnsignedEnv;
                using var probeHost = ScriptHostClient.Initialize(
                    Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "DesktopPallet.exe"),
                    msg => AppendHostLog(msg));
                using var probeRegistry = CreateRegistry(allowUnsigned, promptTrust: false);
                int count = probeRegistry.DiscoverAndLoad();
                Console.WriteLine($"widgets root: {probeRegistry.WidgetsRoot}");
                Console.WriteLine($"loaded: {count}");
                foreach (var kv in probeRegistry.Components)
                {
                    var d = kv.Value.Descriptor;
                    Console.WriteLine($"  - {d.Id} [{d.Kind}] caps={d.Capabilities} abi={d.AbiVersion} isolation={kv.Value.IsolationTier} canvas={kv.Value.SupportsCanvas}");
                    // 顺带做一次取帧，验证组件数据面（含沙箱 IPC 往返）可用
                    try
                    {
                        if (kv.Value.SupportsCanvas)
                        {
                            var canvas = kv.Value.RenderCanvas(320, 200, Win32.GetDpiForSystem() / 96.0, "dark", 1);
                            Console.WriteLine($"    canvas: ok={canvas?.Reply.Ok} unchanged={canvas?.Reply.Unchanged} pixels={canvas?.Pixels?.Length ?? 0} hotspots={canvas?.Reply.Hotspots.Count} msg=\"{canvas?.Reply.Message}\"");
                            // 内容键未变化时第二次请求应回复 unchanged=true 且不带像素（core 复用上一帧）
                            var again = kv.Value.RenderCanvas(320, 200, Win32.GetDpiForSystem() / 96.0, "dark", 2);
                            Console.WriteLine($"    canvas(2nd): ok={again?.Reply.Ok} unchanged={again?.Reply.Unchanged} pixels={again?.Pixels?.Length ?? 0} hotspots={again?.Reply.Hotspots.Count} msg=\"{again?.Reply.Message}\"");
                        }
                        else
                        {
                            var frame = kv.Value.GetFrame();
                            Console.WriteLine($"    frame: title=\"{frame.Title}\" items={frame.Items.Count} seq={frame.Sequence}");
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"    frame: error {ex.Message}");
                    }
                }
                foreach (var err in probeRegistry.LoadErrors)
                {
                    Console.WriteLine($"  ! {err}");
                }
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
            return RunResident(args.Contains("--allow-unsigned") || AllowUnsignedEnv);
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

    private static int RunResident(bool allowUnsigned)
    {
        // v3 装配：先初始化 ScriptHost 管理器（懒启动子进程），再发现并登记脚本组件。
        // 组件注册表由宿主消费：按配置 Kind/WidgetId 创建对应托盘窗口。
        using var scriptHost = ScriptHostClient.Initialize(
            Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "DesktopPallet.exe"),
            msg => AppendHostLog(msg));
        using var registry = CreateRegistry(allowUnsigned, promptTrust: true);
        registry.DiscoverAndLoad();

        var host = new ResidentHost(ProcessWatch, registry);
        while (Win32.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessageW(ref msg);
        }
        host.Dispose();
        return 0;
    }

    private static void AppendHostLog(string msg)
    {
        try
        {
            Directory.CreateDirectory(ConfigPaths.RootDirectory);
            File.AppendAllText(Path.Combine(ConfigPaths.RootDirectory, "host.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}");
        }
        catch { }
    }

    private static bool AllowUnsignedEnv =>
        string.Equals(Environment.GetEnvironmentVariable("DESKPALLET_ALLOW_UNSIGNED"), "1", StringComparison.Ordinal);

    /// <summary>
    /// 构造组件注册表。宿主能力按 capability-gate 原则授予：
    /// 渲染/交互/定时/主题/度量/自绘画布/本地存储默认授予；网络（Network）需组件在签名清单中显式声明
    /// （未声明即不授予，AppContainer 子进程零网络出口）。
    /// </summary>
    private static WidgetRegistry CreateRegistry(bool allowUnsigned = false, bool promptTrust = false)
    {
        var hostContext = new WidgetHostContext
        {
            AbiVersion = WidgetAbi.Version,
            DataDirectory = ConfigPaths.RootDirectory,
            Theme = ThemeModes.System,
            DpiScale = Win32.GetDpiForSystem() / 96.0,
            // v3：基础能力 + System 只读 + Performance（系统快照，组件须在 manifest 显式声明）；
            // Network/Canvas/File 不授予（门控保留但默认关闭）
            GrantedCapabilities = WidgetCapability.Render
                                  | WidgetCapability.Interact
                                  | WidgetCapability.Timer
                                  | WidgetCapability.DesktopMetrics
                                  | WidgetCapability.Theme
                                  | WidgetCapability.LocalStorage
                                  | WidgetCapability.System
                                  | WidgetCapability.Performance,
        };

        // 首次遇到未知发布者：宿驻模式弹出指纹确认框；诊断命令不弹（默认拒绝，需 --trust-key）
        Func<string, string, bool>? trustPrompt = null;
        if (promptTrust)
        {
            trustPrompt = (fingerprint, publisher) =>
            {
                string text = "发现未受信任的组件发布者。\n\n" +
                              $"指纹: {fingerprint}\n" +
                              $"发布者: {(publisher.Length > 0 ? publisher : "(未声明)")}\n\n" +
                              "是否信任并加载该组件？";
                int r = Win32.MessageBoxW(IntPtr.Zero, text, "DesktopPallet 组件信任确认",
                    Win32.MB_YESNO | Win32.MB_ICONWARNING | Win32.MB_TOPMOST);
                return r == Win32.IDYES;
            };
        }

        return new WidgetRegistry(AppContext.BaseDirectory, hostContext, msg =>
        {
            try
            {
                Directory.CreateDirectory(ConfigPaths.RootDirectory);
                File.AppendAllText(Path.Combine(ConfigPaths.RootDirectory, "host.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}");
            }
            catch { }
        }, allowUnsigned, WidgetTrustStore.Default, trustPrompt);
    }

    /// <summary>生成发布者密钥对（ECDSA P-256）：publisher.key（私钥）+ publisher.pub（公钥）。</summary>
    private static int MakePublisherKey(string outDir)
    {
        try
        {
            Directory.CreateDirectory(outDir);
            var (priv, pub) = WidgetPackageCrypto.GenerateKeyPair();
            File.WriteAllText(Path.Combine(outDir, "publisher.key"), priv);
            File.WriteAllText(Path.Combine(outDir, "publisher.pub"), pub);
            Console.WriteLine($"fingerprint: {WidgetPackageCrypto.Fingerprint(pub)}");
            Console.WriteLine($"private key: {Path.Combine(outDir, "publisher.key")}");
            Console.WriteLine($"public key:  {Path.Combine(outDir, "publisher.pub")}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("make-key failed: " + ex.Message);
            return 2;
        }
    }

    /// <summary>打包组件目录为签名 .dpwpkg。</summary>
    private static int PackWidget(string[] args)
    {
        try
        {
            var flags = ParseFlags(args, 1);
            string flag(string name, string fallback = "") =>
                flags.TryGetValue("--" + name, out var v) ? v : fallback;

            string inputDir = flag("dir");
            string keyPath = flag("key");
            string pubPath = flag("pub");
            string outPath = flag("out");
            if (inputDir.Length == 0 || keyPath.Length == 0 || pubPath.Length == 0 || outPath.Length == 0)
            {
                Console.Error.WriteLine("usage: --pack --dir <scriptDir> --key <publisher.key> --pub <publisher.pub> --out <x.dpwpkg> [--entry widget.js] [--id id] [--name name] [--kind kind] [--version 1.0.0] [--publisher name] [--min-abi 2] [--caps 517]");
                return 2;
            }
            var manifest = new WidgetPackageManifest
            {
                Id = flag("id", "widget.sample"),
                Name = flag("name", flag("id", "widget.sample")),
                Version = flag("version", "1.0.0"),
                Kind = flag("kind", "generic"),
                Publisher = flag("publisher", ""),
                MinCoreAbi = int.TryParse(flag("min-abi", WidgetAbi.Version.ToString()), out var abi) ? abi : WidgetAbi.Version,
                Columns = int.TryParse(flag("columns", "3"), out var cols) ? cols : 3,
                Rows = int.TryParse(flag("rows", "2"), out var rowsVal) ? rowsVal : 2,
                IntervalMs = int.TryParse(flag("interval", "2000"), out var interval) ? interval : 2000,
            };
            if (int.TryParse(flag("caps", ""), out var caps))
            {
                manifest.Capabilities = (WidgetCapability)caps;
            }
            string entryName = flag("entry", "widget.js");
            string priv = File.ReadAllText(keyPath).Trim();
            string pub = File.ReadAllText(pubPath).Trim();
            WidgetPackageReader.Pack(inputDir, entryName, manifest, priv, pub, outPath, Console.WriteLine);
            Console.WriteLine($"fingerprint: {WidgetPackageCrypto.Fingerprint(pub)}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("pack failed: " + ex.Message);
            return 2;
        }
    }

    /// <summary>把发布者公钥（Base64 字符串或公钥文件）加入信任列表。</summary>
    private static int TrustKey(string[] args)
    {
        try
        {
            string keyArg = args[1];
            string pub = File.Exists(keyArg) ? File.ReadAllText(keyArg).Trim() : keyArg.Trim();
            var flags = ParseFlags(args, 1);
            string publisher = flags.TryGetValue("--publisher", out var p) ? p : "";
            var store = WidgetTrustStore.Default;
            var entry = store.AddTrusted(pub, publisher);
            Console.WriteLine($"trusted: {entry.Fingerprint} ({entry.Publisher}) -> {store.Path}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("trust-key failed: " + ex.Message);
            return 2;
        }
    }
}
