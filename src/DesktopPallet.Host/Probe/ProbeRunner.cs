using System.Diagnostics;
using System.Text.Json;
using DesktopPallet.Core;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Probe;

internal static class ProbeRunner
{
    public static int Run(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var iconsDir = Path.Combine(outDir, "icons");
        Directory.CreateDirectory(iconsDir);

        var sw = Stopwatch.StartNew();
        var report = new ProbeReport
        {
            TimestampUtc = DateTime.UtcNow.ToString("o"),
            OsVersion = Environment.OSVersion.VersionString,
            RuntimeVersion = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            ProcessId = Environment.ProcessId,
            DesktopDirectory = DesktopCatalog.DesktopDirectory,
        };

        uint dpi = Win32.GetDpiForSystem();
        var accent = MetricsResolver.ReadAccentColor();
        report.Theme = new ThemeProbe
        {
            AppsUseLightTheme = MetricsResolver.ReadAppsUseLightTheme(),
            SystemUsesLightTheme = MetricsResolver.ReadSystemUsesLightTheme(),
            IconsOnly = MetricsResolver.ReadIconsOnly(),
            AccentColorAbgr = accent,
            AccentColorHex = "0x" + accent.ToString("X8"),
            SystemDpi = dpi,
            Scale = Math.Round(dpi / 96.0, 3),
        };

        foreach (var folder in DesktopCatalog.ListDesktopFolders())
        {
            var entries = FolderReader.Read(folder.FullPath);
            report.DesktopFolders.Add(new DesktopFolderDto
            {
                Name = folder.Name,
                FullPath = folder.FullPath,
                FolderCount = entries.Count(e => e.IsDirectory),
                FileCount = entries.Count(e => !e.IsDirectory),
            });
        }

        // 桌面窗口层级（先观察，再补 0x052C 后观察）
        var snapBefore = DesktopProbe.Capture(prepareWorkerW: false);
        var snapAfter = DesktopProbe.Capture(prepareWorkerW: true);
        report.Hierarchy = new HierarchyProbe
        {
            Summary = snapBefore.Summary,
            SummaryAfterPrepare052C = snapAfter.Summary,
            HostClass = snapAfter.HostWorkerWClass,
            HostHex = snapAfter.HostWorkerWHex,
            HostAfterPrepareHex = snapAfter.HostWorkerWHex,
            DefViewHex = snapAfter.DefViewHex,
            DefViewParentClass = snapAfter.DefViewParentClass,
            DefViewParentHex = snapAfter.DefViewParentHex,
            WorkerWBehindHex = snapAfter.WorkerWBehindHex,
            TopsBefore = snapBefore.Tops.Select(ToDto).ToList(),
            TopsAfterPrepare = snapAfter.Tops.Select(ToDto).ToList(),
        };

        var live = ShellBridge.QueryDesktopViewMetrics(snapAfter.DefViewHwnd);
        report.LiveMetrics = new LiveMetricsProbe
        {
            Success = live.Success,
            ViewMode = live.ViewMode,
            IconSize = live.IconSize,
            SpacingX = live.SpacingX,
            SpacingY = live.SpacingY,
            DefaultSpacingX = live.DefaultSpacingX,
            DefaultSpacingY = live.DefaultSpacingY,
            AutoArrange = live.AutoArrange,
            FolderFlags = live.FolderFlags,
            Chain = live.Chain,
            Error = live.Error,
        };

        var reg = MetricsResolver.ReadRegistryMetrics();
        var spi = MetricsResolver.ReadSpi();
        report.RegistryMetrics = new RegistryMetricsProbeDto { IconSize = reg.IconSize, FFlags = reg.FFlags, RawValues = reg.RawValues };
        report.Spi = new SpiProbeDto { Horizontal = spi.Horizontal, Vertical = spi.Vertical, RawValues = spi.RawValues };

        DesktopProbe.TryGetListViewOrigin(snapAfter, out var gridOriginX, out var gridOriginY);
        var metrics = MetricsResolver.Resolve(dpi, live, reg, spi, gridOriginX, gridOriginY);
        report.Resolved = new ResolvedProbe
        {
            IconSize = metrics.IconSize,
            SpacingX = metrics.SpacingX,
            SpacingY = metrics.SpacingY,
            Source = metrics.Source,
        };

        try
        {
            CollectIconSamples(report, iconsDir, metrics, report.Theme.IconsOnly);
        }
        catch (Exception ex)
        {
            report.Icons.Add(new IconProbe { ItemName = "probe-error", ItemPath = ex.ToString(), Success = false });
        }

        var proc = Process.GetCurrentProcess();
        report.WorkingSetBytes = proc.WorkingSet64;
        report.PrivateBytes = proc.PrivateMemorySize64;
        report.ElapsedMs = sw.Elapsed.TotalMilliseconds;
        proc.Dispose();

        var jsonPath = Path.Combine(outDir, "probe-report.json");
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(report, ProbeJsonContext.Default.ProbeReport));
        return 0;
    }

    private static WindowNodeDto ToDto(WindowNode node) => new()
    {
        Hwnd = node.Hex,
        Class = node.Class,
        Text = node.Text.Length > 80 ? node.Text[..80] : node.Text,
        Visible = node.Visible,
        X = node.X,
        Y = node.Y,
        W = node.W,
        H = node.H,
        Children = node.Children.Select(ToDto).ToList(),
    };

    private static void CollectIconSamples(ProbeReport report, string iconsDir, DesktopMetrics metrics, bool iconsOnly)
    {
        var entries = new List<FolderEntry>();
        foreach (var folder in DesktopCatalog.ListDesktopFolders())
        {
            var items = FolderReader.Read(folder.FullPath);
            if (items.Count > 0)
            {
                entries = items.ToList();
                break;
            }
        }
        if (entries.Count == 0)
        {
            entries = FolderReader.Read(DesktopCatalog.DesktopDirectory).ToList();
        }

        int index = 0;
        foreach (var entry in entries.Take(6))
        {
            var placeholder = ShellBridge.IsCloudPlaceholder(entry.Attributes);
            var thumbnailCandidate = !iconsOnly && ShellBridge.IsThumbnailCandidate(entry.FullPath, entry.IsDirectory, entry.Attributes);

            if (thumbnailCandidate)
            {
                report.Icons.Add(CaptureSample(iconsDir, entry, ShellImageKind.ThumbnailOnly, metrics.IconSize, placeholder, index, "thumb"));
                index++;
            }
            report.Icons.Add(CaptureSample(iconsDir, entry, ShellImageKind.IconOnly, metrics.IconSize, placeholder, index, "icon"));
            index++;
        }
    }

    private static IconProbe CaptureSample(string iconsDir, FolderEntry entry, ShellImageKind kind, int size, bool cacheOnly, int index, string tag)
    {
        var sw = Stopwatch.StartNew();
        var result = ShellBridge.GetShellImage(entry.FullPath, size, kind, cacheOnly);
        var probe = new IconProbe
        {
            ItemName = entry.Name,
            ItemPath = entry.FullPath,
            IsDirectory = entry.IsDirectory,
            Kind = kind == ShellImageKind.ThumbnailOnly ? "thumbnail" : "icon",
            Flags = result.Flags,
            Success = result.Success,
            HResult = result.HResult,
            Width = result.Width,
            Height = result.Height,
        };
        try
        {
            if (result.Success)
            {
                var bmp = IconBitmap.FromHBitmap(result.HBitmap);
                if (bmp != null)
                {
                    probe.AlphaGuess = bmp.RawAlphaWasStraight ? "straight->premultiplied" : "premultiplied-or-opaque";
                    probe.Width = bmp.Width;
                    probe.Height = bmp.Height;
                    var file = $"{index:00}_{tag}_{SafeName(entry.Name)}.bmp";
                    BmpWriter.SaveComposite(bmp, Path.Combine(iconsDir, file));
                    probe.PreviewFile = "icons/" + file;
                }
            }
        }
        finally
        {
            if (result.HBitmap != IntPtr.Zero) Win32.DeleteObject(result.HBitmap);
            probe.ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
        }
        return probe;
    }

    private static string SafeName(string name)
    {
        var chars = name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        var s = new string(chars);
        return s.Length > 24 ? s[..24] : s;
    }
}
