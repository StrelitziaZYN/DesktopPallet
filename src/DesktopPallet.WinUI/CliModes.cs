using System.Diagnostics;
using System.Text;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Native;

namespace DesktopPallet.WinUI;

/// <summary>不依赖 WinUI 的命令行模式（在 WinUI 初始化之前执行）：--pack / --purge-widget / --launch / --open / --list-widgets / --desktop-toggle。</summary>
internal static class CliModes
{
    public static int? TryRun(string[] args)
    {
        if (args.Length == 0) return null;
        string mode = args[0];
        bool isCli = mode is "--pack" or "--purge-widget" or "--launch" or "--open" or "--list-widgets" or "--desktop-toggle";
        if (!isCli) return null;
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        try { Directory.CreateDirectory(ConfigPaths.RootDirectory); } catch { }
        AppLog.LogPath = ConfigPaths.HostLogFile;

        try
        {
            return mode switch
            {
                "--pack" when args.Length >= 2 => PackWidget(args),
                "--purge-widget" when args.Length >= 2 => PurgeWidget(args[1]),
                "--launch" when args.Length >= 2 => Launch(args),
                "--open" when args.Length >= 2 => Open(args),
                "--list-widgets" => ListWidgets(),
                "--desktop-toggle" => DesktopToggle(),
                _ => null,
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            AppLog.Write($"cli-fail {mode}: {ex}");
            return 2;
        }
    }

    private static bool TryEnsureConfigReady()
    {
        try
        {
            ConfigPaths.EnsureInitialized();
            return true;
        }
        catch (ConfigAccessException ex)
        {
            try { Console.Error.WriteLine(ex.Message); } catch { }
            return false;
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
                Console.Error.WriteLine("usage: --pack --dir <scriptDir> --out <x.zip> [--entry widget.js] [--id id] [--name name] [--kind kind] [--version 1.0.0] [--min-abi 3] [--caps 831] [--columns 3] [--rows 2] [--interval 2000]");
                return 2;
            }
            var manifest = new WidgetPackageManifest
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
            string entryName = flag("entry", "widget.js");
            WidgetPackageReader.Pack(inputDir, entryName, manifest, outPath, Console.WriteLine);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("pack failed: " + ex.Message);
            return 2;
        }
    }

    private static int PurgeWidget(string raw)
    {
        if (!TryEnsureConfigReady()) return 4;
        raw = Path.GetFileName(raw);
        string cfgDir = ConfigPaths.WidgetConfigDirectory(raw);
        string dataDir = Path.Combine(ConfigPaths.RootDirectory, "widget-data", ConfigPaths.SafeDirName(raw));
        string cacheRoot = Path.Combine(ConfigPaths.RootDirectory, "widget-cache");
        int removed = 0;
        try { if (Directory.Exists(cfgDir)) { Directory.Delete(cfgDir, true); removed++; } } catch { }
        try { if (Directory.Exists(dataDir)) { Directory.Delete(dataDir, true); removed++; } } catch { }
        try
        {
            if (Directory.Exists(cacheRoot))
                foreach (var d in Directory.EnumerateDirectories(cacheRoot).Where(d => Path.GetFileName(d).StartsWith(raw + "-", StringComparison.OrdinalIgnoreCase)))
                {
                    Directory.Delete(d, true);
                    removed++;
                }
        }
        catch { }
        Console.WriteLine($"purged widget '{raw}': {removed} director(y/ies) removed");
        return 0;
    }

    private static int Launch(string[] args)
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
        AppLog.Write($"launch-diag: pid={p.Id}; exited={exited}; code={(exited ? p.ExitCode : 0)}");
        if (!exited) p.Kill();
        return 0;
    }

    private static int Open(string[] args)
    {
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
            AppLog.Write("open-fail: " + ex.Message);
            return 3;
        }
    }

    private static int ListWidgets()
    {
        if (!TryEnsureConfigReady()) return 4;
        using var scriptHost = ScriptHostClient.Initialize(HostServices.ExePath, msg => AppLog.Write(msg));
        using var registry = HostServices.CreateRegistry();
        int count = registry.DiscoverAndLoad();
        Console.WriteLine($"widgets root: {registry.WidgetsRoot}");
        Console.WriteLine($"loaded: {count}");
        foreach (var kv in registry.Components)
        {
            var d = kv.Value.Descriptor;
            Console.WriteLine($"  - {d.Id} [{d.Kind}] caps={d.Capabilities} abi={d.AbiVersion} isolation={kv.Value.IsolationTier} canvas={kv.Value.SupportsCanvas}");
            try
            {
                if (kv.Value.SupportsCanvas)
                {
                    var canvas = kv.Value.RenderCanvas(320, 200, Win32.GetDpiForSystem() / 96.0, "dark", 1);
                    Console.WriteLine($"    canvas: ok={canvas?.Reply.Ok} unchanged={canvas?.Reply.Unchanged} pixels={canvas?.Pixels?.Length ?? 0} hotspots={canvas?.Reply.Hotspots.Count}");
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
        foreach (var err in registry.LoadErrors) Console.WriteLine($"  ! {err}");
        return 0;
    }

    private static int DesktopToggle()
    {
        // 模拟 Win+D（显示桌面 / 恢复）
        Win32.keybd_event(0x5B, 0, 0, UIntPtr.Zero);
        Win32.keybd_event(0x44, 0, 0, UIntPtr.Zero);
        Win32.keybd_event(0x44, 0, 2, UIntPtr.Zero);
        Win32.keybd_event(0x5B, 0, 2, UIntPtr.Zero);
        Thread.Sleep(700);
        return 0;
    }
}
