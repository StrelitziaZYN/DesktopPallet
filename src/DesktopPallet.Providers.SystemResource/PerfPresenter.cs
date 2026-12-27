using System.Globalization;
using System.Text.Json;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Providers.SystemResource;

/// <summary>
/// 系统性能快照（perfJson）→ 帧条目的唯一转换实现：CPU/内存/GPU/磁盘/网络/音量/电池/运行时间；
/// 每个条目的 CommandId 为稳定指标 id（cpu/mem/gpu/disk:{mount}/net/volume/battery/uptime），
/// 供声明式 items.source=perf 的排序（orderField）、显隐（enabledField）与单击查看详情复用。
/// 全部显示文案来自插件 manifest.texts（perf.*），核心只保留中性英文兜底，不含插件专属中文。
/// </summary>
internal static class PerfPresenter
{
    public static void BuildItems(List<WidgetFrameItem> items, JsonElement root, WidgetPackageManifest? manifest = null)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        double cpu = GetNum(root, "cpuPercent", 0);
        double cores = GetNum(root, "logicalCores", 0);
        items.Add(new WidgetFrameItem
        {
            Text = manifest.Text("perf.cpu.label", "CPU"),
            SubText = Fmt(cpu) + "%", Icon = "cpu", Value = Math.Clamp(cpu / 100.0, 0, 1), CommandId = "cpu",
            Tooltip = manifest.Text("perf.cpu.tooltip", "CPU {v}% · {cores} logical cores",
                ("v", Fmt(cpu)), ("cores", ((int)Math.Round(cores)).ToString(CultureInfo.InvariantCulture))),
        });
        if (root.TryGetProperty("memory", out var mem) && mem.ValueKind == JsonValueKind.Object)
        {
            double used = GetNum(mem, "usedPercent", 0);
            double avail = GetNum(mem, "availableMb", 0);
            double total = GetNum(mem, "totalMb", 0);
            items.Add(new WidgetFrameItem
            {
                Text = manifest.Text("perf.mem.label", "Memory"),
                SubText = Fmt(used) + "%", Icon = "mem", Value = Math.Clamp(used / 100.0, 0, 1), CommandId = "mem",
                Tooltip = manifest.Text("perf.mem.tooltip", "Memory used {v}% · available {avail} / {total} MB",
                    ("v", Fmt(used)), ("avail", Fmt(avail)), ("total", Fmt(total))),
            });
        }
        if (root.TryGetProperty("gpu", out var gpuObj) && gpuObj.ValueKind == JsonValueKind.Object)
        {
            double gpu = GetNum(gpuObj, "percent", -1);
            if (gpu >= 0)
            {
                items.Add(new WidgetFrameItem
                {
                    Text = manifest.Text("perf.gpu.label", "GPU"),
                    SubText = Fmt(gpu) + "%", Icon = "gpu", Value = Math.Clamp(gpu / 100.0, 0, 1), CommandId = "gpu",
                    Tooltip = manifest.Text("perf.gpu.tooltip", "GPU utilization {v}%", ("v", Fmt(gpu))),
                });
            }
        }
        if (root.TryGetProperty("disks", out var disks) && disks.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in disks.EnumerateArray())
            {
                if (d.ValueKind != JsonValueKind.Object) continue;
                string mount = d.TryGetProperty("mount", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() ?? "" : "";
                double usedPct = GetNum(d, "usedPercent", 0);
                double freeGb = GetNum(d, "freeGb", 0);
                double totalGb = GetNum(d, "totalGb", 0);
                string label = d.TryGetProperty("label", out var lEl) && lEl.ValueKind == JsonValueKind.String ? lEl.GetString() ?? "" : "";
                items.Add(new WidgetFrameItem
                {
                    Text = manifest.Text("perf.disk.label", "Disk {mount}", ("mount", mount)),
                    SubText = Fmt(usedPct) + "%", Icon = "disk", CommandId = "disk:" + mount,
                    Value = Math.Clamp(usedPct / 100.0, 0, 1),
                    Tooltip = manifest.Text("perf.disk.tooltip", "{mount} used {v}% · {free} GB free / {total} GB total",
                        ("mount", mount), ("v", Fmt(usedPct)), ("free", Fmt(freeGb)), ("total", Fmt(totalGb)))
                        + (label.Length > 0 ? " · " + label : ""),
                });
            }
        }
        if (root.TryGetProperty("network", out var net) && net.ValueKind == JsonValueKind.Object)
        {
            double down = GetNum(net, "recvKbPerSec", 0);
            double up = GetNum(net, "sentKbPerSec", 0);
            items.Add(new WidgetFrameItem
            {
                Text = manifest.Text("perf.net.label", "Network"),
                SubText = manifest.Text("perf.net.sub", "↓{down} ↑{up}", ("down", FmtRate(down)), ("up", FmtRate(up))),
                Icon = "net", Value = -1, CommandId = "net",
                Tooltip = manifest.Text("perf.net.tooltip", "Down {v} KB/s · Up {u} KB/s",
                    ("v", Fmt(down)), ("u", Fmt(up))),
            });
        }
        if (root.TryGetProperty("volume", out var volObj) && volObj.ValueKind == JsonValueKind.Object)
        {
            double vol = GetNum(volObj, "percent", -1);
            if (vol >= 0)
            {
                items.Add(new WidgetFrameItem
                {
                    Text = manifest.Text("perf.volume.label", "Volume"),
                    SubText = Fmt(vol) + "%", Icon = "volume", Value = Math.Clamp(vol / 100.0, 0, 1), CommandId = "volume",
                    Tooltip = manifest.Text("perf.volume.tooltip", "System volume {v}%", ("v", Fmt(vol))),
                });
            }
        }
        if (root.TryGetProperty("battery", out var bat) && bat.ValueKind == JsonValueKind.Object)
        {
            bool present = bat.TryGetProperty("present", out var pEl) && pEl.ValueKind == JsonValueKind.True;
            if (present)
            {
                double pct = GetNum(bat, "percent", 0);
                bool ac = bat.TryGetProperty("acOnline", out var aEl) && aEl.ValueKind == JsonValueKind.True;
                items.Add(new WidgetFrameItem
                {
                    Text = manifest.Text("perf.battery.label", "Battery"),
                    SubText = Fmt(pct) + "%", Icon = "battery", Value = Math.Clamp(pct / 100.0, 0, 1), CommandId = "battery",
                    Tooltip = manifest.Text("perf.battery.tooltip", "Battery {v}% · {power}",
                        ("v", Fmt(pct)), ("power", manifest.Text(ac ? "perf.battery.ac" : "perf.battery.dc", ac ? "AC" : "Battery"))),
                });
            }
        }
        double uptime = GetNum(root, "uptimeSec", 0);
        items.Add(new WidgetFrameItem
        {
            Text = manifest.Text("perf.uptime.label", "Uptime"),
            SubText = FmtUptimeShort(uptime, manifest), Icon = "time", Value = -1, CommandId = "uptime",
            Tooltip = manifest.Text("perf.uptime.tooltip", "System uptime {time}",
                ("time", FmtUptime(uptime, manifest))),
        });
    }

    public static string Fmt(double v) => Math.Round(v, 1).ToString("0.#", CultureInfo.InvariantCulture);

    public static string FmtRate(double kb)
    {
        if (kb >= 1024) return (kb / 1024).ToString("0.#", CultureInfo.InvariantCulture) + "M";
        if (kb >= 100) return Math.Round(kb).ToString(CultureInfo.InvariantCulture);
        return (Math.Round(kb * 10) / 10.0).ToString("0.#", CultureInfo.InvariantCulture);
    }

    public static string FmtUptime(double sec, WidgetPackageManifest? manifest = null)
    {
        sec = Math.Max(0, Math.Floor(sec));
        int d = (int)(sec / 86400);
        int h = (int)((sec % 86400) / 3600);
        int m = (int)((sec % 3600) / 60);
        string day = manifest.Text("perf.uptime.days", " d ");
        string hour = manifest.Text("perf.uptime.hours", " h ");
        string minute = manifest.Text("perf.uptime.minutes", " min");
        if (d > 0) return (d + day + h + hour).TrimEnd();
        if (h > 0) return (h + hour + m + minute).TrimEnd();
        return (m + minute).TrimEnd();
    }

    public static string FmtUptimeShort(double sec, WidgetPackageManifest? manifest = null)
    {
        sec = Math.Max(0, Math.Floor(sec));
        int d = (int)(sec / 86400);
        int h = (int)((sec % 86400) / 3600);
        int m = (int)((sec % 3600) / 60);
        string day = manifest.Text("perf.uptime.daysShort", "d");
        string hour = manifest.Text("perf.uptime.hoursShort", "h");
        string minute = manifest.Text("perf.uptime.minutesShort", "m");
        if (d > 0) return (d + day + h + hour).TrimEnd();
        if (h > 0) return (h + hour + m + minute).TrimEnd();
        return (m + minute).TrimEnd();
    }

    private static double GetNum(JsonElement obj, string name, double fallback)
    {
        if (obj.ValueKind != JsonValueKind.Object) return fallback;
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Number) return fallback;
        return el.TryGetDouble(out var v) ? v : fallback;
    }
}
