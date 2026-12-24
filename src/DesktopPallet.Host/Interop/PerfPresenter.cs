using System.Globalization;
using System.Text.Json;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Interop;

/// <summary>
/// 系统性能快照（perfJson）→ 帧条目的唯一转换实现：CPU/内存/GPU/磁盘/网络/音量/电池/运行时间；
/// 每个条目的 CommandId 为稳定指标 id（cpu/mem/gpu/disk:{mount}/net/volume/battery/uptime），
/// 供声明式 items.source=perf 的排序（orderField）、显隐（enabledField）与单击查看详情复用。
/// 以及数值格式化（Fmt / FmtRate / FmtUptime*）与 tooltip 文案。声明式 items.source=perf 与宿主
/// 其它性能展示路径共用，避免 C# 侧与绘制侧各写一份指标副本。
/// </summary>
internal static class PerfPresenter
{
    public static void BuildItems(List<WidgetFrameItem> items, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        double cpu = GetNum(root, "cpuPercent", 0);
        double cores = GetNum(root, "logicalCores", 0);
        items.Add(new WidgetFrameItem
        {
            Text = "CPU", SubText = Fmt(cpu) + "%", Icon = "cpu", Value = Math.Clamp(cpu / 100.0, 0, 1), CommandId = "cpu",
            Tooltip = $"CPU {Fmt(cpu)}% · {(int)Math.Round(cores)} 逻辑核心",
        });
        if (root.TryGetProperty("memory", out var mem) && mem.ValueKind == JsonValueKind.Object)
        {
            double used = GetNum(mem, "usedPercent", 0);
            double avail = GetNum(mem, "availableMb", 0);
            double total = GetNum(mem, "totalMb", 0);
            items.Add(new WidgetFrameItem
            {
                Text = "内存", SubText = Fmt(used) + "%", Icon = "mem", Value = Math.Clamp(used / 100.0, 0, 1), CommandId = "mem",
                Tooltip = $"内存已用 {Fmt(used)}% · 可用 {Fmt(avail)} / {Fmt(total)} MB",
            });
        }
        if (root.TryGetProperty("gpu", out var gpuObj) && gpuObj.ValueKind == JsonValueKind.Object)
        {
            double gpu = GetNum(gpuObj, "percent", -1);
            if (gpu >= 0)
            {
                items.Add(new WidgetFrameItem
                {
                    Text = "GPU", SubText = Fmt(gpu) + "%", Icon = "gpu", Value = Math.Clamp(gpu / 100.0, 0, 1), CommandId = "gpu",
                    Tooltip = $"GPU 利用率 {Fmt(gpu)}%",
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
                    Text = "磁盘 " + mount, SubText = Fmt(usedPct) + "%", Icon = "disk", CommandId = "disk:" + mount,
                    Value = Math.Clamp(usedPct / 100.0, 0, 1),
                    Tooltip = $"{mount} 已用 {Fmt(usedPct)}% · 可用 {Fmt(freeGb)} GB / 共 {Fmt(totalGb)} GB" + (label.Length > 0 ? " · " + label : ""),
                });
            }
        }
        if (root.TryGetProperty("network", out var net) && net.ValueKind == JsonValueKind.Object)
        {
            double down = GetNum(net, "recvKbPerSec", 0);
            double up = GetNum(net, "sentKbPerSec", 0);
            items.Add(new WidgetFrameItem
            {
                Text = "网络", SubText = "↓" + FmtRate(down) + " ↑" + FmtRate(up), Icon = "net", Value = -1, CommandId = "net",
                Tooltip = $"下载 {Fmt(down)} KB/s · 上传 {Fmt(up)} KB/s",
            });
        }
        if (root.TryGetProperty("volume", out var volObj) && volObj.ValueKind == JsonValueKind.Object)
        {
            double vol = GetNum(volObj, "percent", -1);
            if (vol >= 0)
            {
                items.Add(new WidgetFrameItem
                {
                    Text = "音量", SubText = Fmt(vol) + "%", Icon = "volume", Value = Math.Clamp(vol / 100.0, 0, 1), CommandId = "volume",
                    Tooltip = $"系统音量 {Fmt(vol)}%",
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
                    Text = "电池", SubText = Fmt(pct) + "%", Icon = "battery", Value = Math.Clamp(pct / 100.0, 0, 1), CommandId = "battery",
                    Tooltip = $"电池 {Fmt(pct)}% · " + (ac ? "已接通电源" : "使用电池"),
                });
            }
        }
        double uptime = GetNum(root, "uptimeSec", 0);
        items.Add(new WidgetFrameItem
        {
            Text = "运行时间", SubText = FmtUptimeShort(uptime), Icon = "time", Value = -1, CommandId = "uptime",
            Tooltip = "系统已运行 " + FmtUptime(uptime),
        });
    }

    public static string Fmt(double v) => Math.Round(v, 1).ToString("0.#", CultureInfo.InvariantCulture);

    public static string FmtRate(double kb)
    {
        if (kb >= 1024) return (kb / 1024).ToString("0.#", CultureInfo.InvariantCulture) + "M";
        if (kb >= 100) return Math.Round(kb).ToString(CultureInfo.InvariantCulture);
        return (Math.Round(kb * 10) / 10.0).ToString("0.#", CultureInfo.InvariantCulture);
    }

    public static string FmtUptime(double sec)
    {
        sec = Math.Max(0, Math.Floor(sec));
        int d = (int)(sec / 86400);
        int h = (int)((sec % 86400) / 3600);
        int m = (int)((sec % 3600) / 60);
        if (d > 0) return d + " 天 " + h + " 小时";
        if (h > 0) return h + " 小时 " + m + " 分";
        return m + " 分";
    }

    public static string FmtUptimeShort(double sec)
    {
        sec = Math.Max(0, Math.Floor(sec));
        int d = (int)(sec / 86400);
        int h = (int)((sec % 86400) / 3600);
        int m = (int)((sec % 3600) / 60);
        if (d > 0) return d + "天" + h + "时";
        if (h > 0) return h + "时" + m + "分";
        return m + "分";
    }

    private static double GetNum(JsonElement obj, string name, double fallback)
    {
        if (obj.ValueKind != JsonValueKind.Object) return fallback;
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Number) return fallback;
        return el.TryGetDouble(out var v) ? v : fallback;
    }
}
