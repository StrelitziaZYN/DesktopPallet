using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 声明式插件组件（规范 v1）：manifest.ui 声明内容原语（条目网格/媒体/按钮/数值/进度/文本），
/// 宿主直接编译为 display-list 帧并统一渲染；manifest.settings 由宿主统一渲染设置表单。
/// 纯声明式插件无需脚本宿主子进程（不启动 QuickJS）；状态仅用实例键值存储。
/// </summary>
internal sealed class DeclarativeWidgetComponent : IWidgetComponent
{
    private const int StoreKeyLimit = 64;
    private const int StoreValueLimitBytes = 8 * 1024;
    private const int StoreTotalLimitBytes = 32 * 1024;
    private const int ScopeEntryLimit = 2000;

    private readonly WidgetPackageManifest _manifest;
    private readonly WidgetDescriptor _descriptor;
    private readonly WidgetInstanceConfig? _instance;
    private readonly string? _storePath;
    private readonly string _version;
    private readonly string _theme;
    private readonly double _dpiScale;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private Dictionary<string, string> _store = new(StringComparer.Ordinal);
    private bool _settingsMode;
    private bool _disposed;
    private long _sequence;
    private readonly Stopwatch _uptime = Stopwatch.StartNew();

    public event Action<WidgetEffect>? EffectRequested;

    public string IsolationTier => "declarative-host";
    public string Version => _version;
    public long MemoryBytes => 0;
    public WidgetDescriptor Descriptor => _descriptor;
    public bool SupportsCanvas => false;
    public string InstanceId => _instance?.InstanceId ?? "";

    private DeclarativeWidgetComponent(WidgetPackageManifest manifest, WidgetDescriptor descriptor,
        string theme, double dpiScale, WidgetInstanceConfig? instance, Action<string>? log)
    {
        _manifest = manifest;
        _descriptor = descriptor;
        _theme = theme;
        _dpiScale = dpiScale;
        _instance = instance;
        _version = manifest.Version;
        _log = log;
        if (instance != null && instance.InstanceId.Length > 0
            && (descriptor.Capabilities & WidgetCapability.LocalStorage) != 0)
        {
            _storePath = ConfigPaths.WidgetConfigFile(descriptor.Id, instance.InstanceId);
        }
        LoadStore();
    }

    // ---------------- 构造 ----------------

    public static DeclarativeWidgetComponent? TryCreate(WidgetPackageManifest m,
        WidgetHostContext hostContext, Action<string>? log = null)
        => Create(m, hostContext, null, log);

    public static DeclarativeWidgetComponent? TryCreateInstance(WidgetPackageManifest m,
        WidgetHostContext hostContext, WidgetInstanceConfig instance, Action<string>? log = null)
        => Create(m, hostContext, instance, log);

    private static DeclarativeWidgetComponent? Create(WidgetPackageManifest m, WidgetHostContext hostContext,
        WidgetInstanceConfig? instance, Action<string>? log)
    {
        try
        {
            var granted = m.Capabilities & hostContext.GrantedCapabilities;
            var allowed = granted & (WidgetCapability.Render | WidgetCapability.Interact
                | WidgetCapability.Timer | WidgetCapability.DesktopMetrics | WidgetCapability.Theme
                | WidgetCapability.LocalStorage | WidgetCapability.System | WidgetCapability.Performance
                | WidgetCapability.File | WidgetCapability.Shell | WidgetCapability.FileOps
                | WidgetCapability.Media);
            var descriptor = new WidgetDescriptor
            {
                Id = m.Id,
                DisplayName = string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name,
                Kind = string.IsNullOrWhiteSpace(m.Kind) ? "generic" : m.Kind,
                AbiVersion = WidgetAbi.Version,
                Capabilities = allowed,
                Columns = m.Columns,
                Rows = m.Rows,
                IntervalMs = m.IntervalMs,
            }.Normalize();
            var cmp = new DeclarativeWidgetComponent(m, descriptor, hostContext.Theme, hostContext.DpiScale, instance, log);
            log?.Invoke($"declarative widget created: {descriptor.Id} instance={cmp.InstanceId} caps={allowed} " +
                        $"primitives={m.Ui?.Primitives.Count ?? 0} settings={m.Settings?.Fields.Count ?? 0}");
            return cmp;
        }
        catch (Exception ex)
        {
            log?.Invoke($"declarative widget create failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>声明式引擎不启动后台进程；保留接口以满足 IWidgetComponent。</summary>
    public void StopWorker() { }

    public bool UpdateConfig(string configJson) => true;

    public CanvasRenderResult? RenderCanvas(int width, int height, double dpiScale, string theme, long sequence) => null;

    // ---------------- 实例存储（与脚本组件同文件格式，每实例一份） ----------------

    private void LoadStore()
    {
        _store = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_storePath == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
            if (!File.Exists(_storePath))
            {
                ConfigStore.WriteAtomic(_storePath, "{\"schemaVersion\":1}");
                return;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(_storePath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == "schemaVersion") continue;
                _store[prop.Name] = prop.Value.GetRawText();
            }
        }
        catch (Exception ex)
        {
            Log($"store-load-fail: {ex.Message}");
        }
    }

    private void SaveStore()
    {
        if (_storePath == null) return;
        try
        {
            if (_store.Count > StoreKeyLimit)
            {
                Log("store-reject: key-limit");
                return;
            }
            foreach (var kv in _store)
            {
                if (Encoding.UTF8.GetByteCount(kv.Value) > StoreValueLimitBytes)
                {
                    Log($"store-reject: value-limit key={kv.Key}");
                    return;
                }
            }
            var sb = new StringBuilder(128);
            sb.Append("{\"schemaVersion\":1");
            foreach (var kv in _store)
            {
                sb.Append(',');
                AppendJsonString(sb, kv.Key);
                sb.Append(':').Append(kv.Value);
            }
            sb.Append('}');
            if (Encoding.UTF8.GetByteCount(sb.ToString()) > StoreTotalLimitBytes)
            {
                Log("store-reject: total-limit");
                return;
            }
            ConfigStore.WriteAtomic(_storePath, sb.ToString());
        }
        catch (Exception ex)
        {
            Log($"store-write-fail: {ex.Message}");
        }
    }

    private string? GetRaw(string key) => _store.TryGetValue(key, out var v) ? v : null;

    private bool GetBool(string key, bool fallback)
    {
        var raw = GetRaw(key);
        return raw != null && bool.TryParse(raw, out var v) ? v : fallback;
    }

    private void SetRaw(string key, string jsonLiteral)
    {
        _store[key] = jsonLiteral;
        SaveStore();
    }

    private List<string> GetStringList(string key)
    {
        var raw = GetRaw(key);
        if (string.IsNullOrWhiteSpace(raw)) return new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var list = new List<string>();
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                    if (el.ValueKind == JsonValueKind.String) list.Add(el.GetString() ?? "");
            }
            return list;
        }
        catch
        {
            return new List<string>();
        }
    }

    private static string SerializeStringList(List<string> values)
    {
        var sb = new StringBuilder(64);
        sb.Append('[');
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0) sb.Append(',');
            AppendJsonString(sb, values[i]);
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static string SerializeString(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        AppendJsonString(sb, value);
        return sb.ToString();
    }

    private static string TrimJsonString(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.String) return doc.RootElement.GetString() ?? "";
            return raw;
        }
        catch
        {
            return raw;
        }
    }

    // ---------------- 帧构建 ----------------

    public WidgetFrame GetFrame()
    {
        lock (_gate)
        {
            if (_disposed) return new WidgetFrame { Title = _descriptor.DisplayName };
            try
            {
                return _settingsMode ? BuildSettingsFrame() : BuildFrame();
            }
            catch (Exception ex)
            {
                return new WidgetFrame { Title = _descriptor.DisplayName, Status = ex.Message };
            }
        }
    }

    private string DefaultTitle => string.IsNullOrWhiteSpace(_manifest.Ui?.Title)
        ? _descriptor.DisplayName
        : _manifest.Ui!.Title;

    private string DefaultIcon => !string.IsNullOrWhiteSpace(_manifest.Ui?.Icon) ? _manifest.Ui!.Icon : _manifest.Icon;

    private WidgetFrame BuildFrame()
    {
        var ui = _manifest.Ui;
        var frame = new WidgetFrame
        {
            Title = DefaultTitle,
            Icon = DefaultIcon,
            EmptyText = ui?.EmptyText ?? "",
            Sequence = ++_sequence,
        };
        AppendZoneSlots(frame);
        if (ui == null) return frame;

        using var perfDoc = (ui.Primitives.Any(p => p != null && (p.Type == "items" && p.Source == "perf"
                || p.Type == "value" || p.Type == "progress"))
                && (_descriptor.Capabilities & WidgetCapability.Performance) != 0)
            ? JsonDocument.Parse(SystemPerformanceProbe.Shared.TryGetSnapshot(500))
            : null;
        var perfRoot = perfDoc?.RootElement ?? default;

        foreach (var p in ui.Primitives)
        {
            if (p == null) continue;
            AppendPrimitive(frame.Items, p, perfRoot);
        }
        return frame;
    }

    private void AppendZoneSlots(WidgetFrame frame)
    {
        if (_manifest.Zones == null) return;
        foreach (var kv in _manifest.Zones)
        {
            var z = kv.Value;
            if (z == null) continue;
            string slot = kv.Key.ToLowerInvariant() switch
            {
                "top" => "top",
                "bottomright" => "bottomRight",
                "left" => "left",
                _ => "",
            };
            if (slot.Length == 0) continue;
            // 上外延区按钮组：按声明顺序水平居中固定在顶部中央（播放控制）
            if (slot == "top" && z.Buttons != null && z.Buttons.Count > 0)
            {
                foreach (var b in z.Buttons)
                {
                    if (b == null) continue;
                    string bi = ResolveZoneIcon(b.Icon ?? "");
                    if (!WidgetLayoutSpec.IsAllowedIcon(bi)) continue;
                    frame.TopButtons.Add(new WidgetFrameSlot
                    {
                        Slot = "top",
                        Icon = bi,
                        CommandId = b.CommandId ?? "",
                        Tooltip = b.Tooltip ?? "",
                    });
                }
                continue;
            }
            string icon = ResolveZoneIcon(z.Icon ?? "");
            if (!WidgetLayoutSpec.IsAllowedIcon(icon)) continue;
            frame.Slots.Add(new WidgetFrameSlot
            {
                Slot = slot,
                Icon = icon,
                CommandId = z.CommandId ?? "",
                Tooltip = z.Tooltip ?? "",
            });
        }
    }

    /// <summary>playpause 为动态图标：按当前选定媒体源的播放状态切换暂停 / 播放。</summary>
    private string ResolveZoneIcon(string icon)
    {
        if (string.Equals(icon, "playpause", StringComparison.OrdinalIgnoreCase)
            && (_descriptor.Capabilities & WidgetCapability.Media) != 0)
            return SelectedSession()?.Playing == true ? "pause" : "play";
        return icon;
    }

    private static void ApplyLayout(WidgetFrameItem item, WidgetPrimitiveDef p)
    {
        item.SpanCols = p.SpanCols > 0 ? p.SpanCols : 1;
        item.SpanRows = p.SpanRows > 0 ? p.SpanRows : 1;
        item.CellAnchor = string.IsNullOrWhiteSpace(p.CellAnchor) ? WidgetLayoutSpec.DefaultCellAnchor : p.CellAnchor;
    }

    private static void ApplyStaticLayout(WidgetFrameItem item, WidgetDeclarativeItem it)
    {
        // 内联条目仅覆盖其显式声明的字段；未声明的维度继承原语级声明
        if (it.SpanCols.HasValue) item.SpanCols = it.SpanCols.Value;
        if (it.SpanRows.HasValue) item.SpanRows = it.SpanRows.Value;
        if (!string.IsNullOrWhiteSpace(it.CellAnchor)) item.CellAnchor = it.CellAnchor;
    }

    private void AppendPrimitive(List<WidgetFrameItem> items, WidgetPrimitiveDef p, JsonElement perfRoot)
    {
        string type = (p.Type ?? "").Trim().ToLowerInvariant();
        int start = items.Count;
        switch (type)
        {
            case "items":
                AppendItemsSource(items, p, perfRoot);
                break;
            case "media":
                AppendMediaItems(items);
                break;
            case "media-control":
                AppendMediaControl(items);
                break;
            case "button":
                items.Add(new WidgetFrameItem
                {
                    Text = p.Text ?? "",
                    Icon = p.Icon ?? "",
                    CommandId = p.Command ?? "",
                    Tooltip = p.Tooltip ?? "",
                });
                break;
            case "value":
                if (TryGetPerfValue(perfRoot, p.Field, out double vv))
                {
                    items.Add(new WidgetFrameItem
                    {
                        Text = string.IsNullOrWhiteSpace(p.Text) ? p.Field : p.Text,
                        SubText = FormatPerfValue(vv, p),
                        Icon = p.Icon ?? "",
                        Tooltip = p.Tooltip ?? "",
                    });
                }
                else
                {
                    items.Add(new WidgetFrameItem
                    {
                        Text = string.IsNullOrWhiteSpace(p.Text) ? p.Field : p.Text,
                        SubText = "--",
                        Icon = p.Icon ?? "",
                        Tooltip = p.Tooltip ?? "",
                    });
                }
                break;
            case "progress":
                if (TryGetPerfValue(perfRoot, p.Field, out double pv))
                {
                    double norm = NormalizeProgress(pv, p);
                    items.Add(new WidgetFrameItem
                    {
                        Text = string.IsNullOrWhiteSpace(p.Text) ? p.Field : p.Text,
                        SubText = FormatPerfValue(pv, p),
                        Icon = p.Icon ?? "",
                        Value = norm,
                        Tooltip = p.Tooltip ?? "",
                    });
                }
                break;
            case "text":
                items.Add(new WidgetFrameItem
                {
                    Text = p.Text ?? "",
                    Icon = p.Icon ?? "",
                    Tooltip = p.Tooltip ?? "",
                });
                break;
        }
        // 原语级布局声明（spanCols/spanRows/cellAnchor）应用到该原语产生的全部条目；
        // items(static) 的内联条目可再以条目自身的布局字段覆盖（逐项声明占格与锚点）。
        // media-control 是复合布局（封面 + 信息区），占格与锚点由引擎按实例网格自行决定。
        if (type != "media-control")
        {
            for (int i = start; i < items.Count; i++) ApplyLayout(items[i], p);
        }
        if (type == "items" && string.Equals((p.Source ?? "").Trim(), "static", StringComparison.OrdinalIgnoreCase) && p.Items != null)
        {
            int k = start;
            foreach (var si in p.Items)
            {
                if (si == null) continue;
                if (k >= items.Count) break;
                ApplyStaticLayout(items[k], si);
                k++;
            }
        }
    }

    private void AppendItemsSource(List<WidgetFrameItem> items, WidgetPrimitiveDef p, JsonElement perfRoot)
    {
        string src = (p.Source ?? "").Trim().ToLowerInvariant();
        switch (src)
        {
            case "fs":
                if ((_descriptor.Capabilities & WidgetCapability.File) == 0) return;
                string root = _instance?.FolderPath ?? "";
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
                var entries = FolderReader.Read(root);
                int n = Math.Min(entries.Count, ScopeEntryLimit);
                for (int i = 0; i < n; i++)
                {
                    var e = entries[i];
                    items.Add(new WidgetFrameItem
                    {
                        Text = e.Name,
                        Target = e.Name,
                        Action = string.IsNullOrWhiteSpace(p.Action) ? "open" : p.Action,
                        Tooltip = e.Name,
                    });
                }
                break;
            case "perf":
                AppendPerfItems(items, perfRoot);
                break;
            case "media":
                AppendMediaItems(items);
                break;
            case "static":
                if (p.Items == null) return;
                foreach (var it in p.Items)
                {
                    if (it == null) continue;
                    items.Add(new WidgetFrameItem
                    {
                        Text = it.Text ?? "",
                        SubText = it.SubText ?? "",
                        Icon = it.Icon ?? "",
                        Value = it.Value,
                        CommandId = it.CommandId ?? "",
                        Tooltip = it.Tooltip ?? "",
                    });
                }
                break;
        }
    }

    private void AppendPerfItems(List<WidgetFrameItem> items, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        double cpu = GetNum(root, "cpuPercent", 0);
        double cores = GetNum(root, "logicalCores", 0);
        items.Add(new WidgetFrameItem
        {
            Text = "CPU", SubText = Fmt(cpu) + "%", Icon = "cpu", Value = Math.Clamp(cpu / 100.0, 0, 1),
            Tooltip = $"CPU {Fmt(cpu)}% · {(int)Math.Round(cores)} 逻辑核心",
        });
        if (root.TryGetProperty("memory", out var mem) && mem.ValueKind == JsonValueKind.Object)
        {
            double used = GetNum(mem, "usedPercent", 0);
            double avail = GetNum(mem, "availableMb", 0);
            double total = GetNum(mem, "totalMb", 0);
            items.Add(new WidgetFrameItem
            {
                Text = "内存", SubText = Fmt(used) + "%", Icon = "mem", Value = Math.Clamp(used / 100.0, 0, 1),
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
                    Text = "GPU", SubText = Fmt(gpu) + "%", Icon = "gpu", Value = Math.Clamp(gpu / 100.0, 0, 1),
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
                    Text = "磁盘 " + mount, SubText = Fmt(usedPct) + "%", Icon = "disk",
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
                Text = "网络", SubText = "↓" + FmtRate(down) + " ↑" + FmtRate(up), Icon = "net", Value = -1,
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
                    Text = "音量", SubText = Fmt(vol) + "%", Icon = "volume", Value = Math.Clamp(vol / 100.0, 0, 1),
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
                    Text = "电池", SubText = Fmt(pct) + "%", Icon = "battery", Value = Math.Clamp(pct / 100.0, 0, 1),
                    Tooltip = $"电池 {Fmt(pct)}% · " + (ac ? "已接通电源" : "使用电池"),
                });
            }
        }
        double uptime = GetNum(root, "uptimeSec", 0);
        items.Add(new WidgetFrameItem
        {
            Text = "运行时间", SubText = FmtUptimeShort(uptime), Icon = "time", Value = -1,
            Tooltip = "系统已运行 " + FmtUptime(uptime),
        });
    }

    private void AppendMediaItems(List<WidgetFrameItem> items)
    {
        if ((_descriptor.Capabilities & WidgetCapability.Media) == 0) return;
        var visibleField = FindVisibleAppsField();
        foreach (var s in MediaProbe.GetSessions())
        {
            if (visibleField != null && !IsAppVisible(visibleField, s.AppId)) continue;
            string sub;
            if (!string.IsNullOrWhiteSpace(s.Title))
                sub = string.IsNullOrWhiteSpace(s.Artist) ? s.Title : s.Title + " · " + s.Artist;
            else
                sub = s.Playing ? "正在播放" : "已暂停";
            string state = s.Playing ? "正在播放" : "已暂停";
            var tipSb = new StringBuilder();
            tipSb.Append(s.AppName);
            if (!string.IsNullOrWhiteSpace(s.Title)) tipSb.Append(" · ").Append(s.Title);
            if (!string.IsNullOrWhiteSpace(s.Artist)) tipSb.Append(" · ").Append(s.Artist);
            tipSb.Append("（").Append(state).Append("）· 单击播放 / 暂停");
            items.Add(new WidgetFrameItem
            {
                Text = MediaProbe.ShortAppName(s.AppId),
                SubText = sub,
                Icon = s.Playing ? "pause" : "play",
                CommandId = "media.toggle:" + s.AppId,
                Tooltip = tipSb.ToString(),
            });
        }
    }

    /// <summary>
    /// 媒体控制专用原语（v1.1）：
    /// · 封面为正方形黑胶（spanCols == spanRows，至少 1 格），播放时缓慢旋转、暂停时停止；
    /// · 歌曲信息正常占「一行三列」，与进度条共享该单元格（名称 + 作者 + 进度条）；
    /// · 单元格空间不足时信息移入封面的悬停提示，进度条改为显示在封面下方。
    /// </summary>
    private void AppendMediaControl(List<WidgetFrameItem> items)
    {
        if ((_descriptor.Capabilities & WidgetCapability.Media) == 0) return;
        var s = SelectedSession();
        if (s == null)
        {
            // 无会话时给出可见的降级状态与重试入口，而不是空白托盘
            string err = MediaProbe.LastError;
            bool timeout = err.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                || err.Contains("超时", StringComparison.OrdinalIgnoreCase);
            string reason = timeout ? "系统媒体服务无响应" : "未检测到正在播放的媒体";
            items.Add(new WidgetFrameItem
            {
                Text = reason,
                SubText = "点击重新检测",
                Icon = "media",
                Tooltip = reason + "。请确认音乐软件或浏览器正在播放媒体后点击重试。"
                    + (err.Length > 0 ? "（" + err + "）" : ""),
                CommandId = "media.retry",
                SpanCols = 1,
                SpanRows = 1,
                CellAnchor = "center",
            });
            return;
        }

        int cols = Math.Max(1, _instance?.Columns ?? _descriptor.Columns);
        int rows = Math.Max(1, _instance?.Rows ?? _descriptor.Rows);
        // 横纵占格数保持一致（正方形），至少 1 格；网格够大时放大到 2×2
        int coverSpan = (cols >= 4 && rows >= 2) ? 2 : 1;
        double progress = s.DurationSec > 0 ? Math.Clamp(s.PositionSec / s.DurationSec, 0, 1) : -1;
        string title = string.IsNullOrWhiteSpace(s.Title) ? "未知曲目" : s.Title;
        string artist = string.IsNullOrWhiteSpace(s.Artist) ? "未知作者" : s.Artist;
        string state = s.Playing ? "正在播放" : "已暂停";
        string tip = title + "\n" + artist + " · " + s.AppName + "（" + state + "）";

        // 与宿主一致的 Pack 判定：信息区「一行三列」必须落在可见网格内
        var probe = WidgetGridLayout.Pack(cols, new[]
        {
            new WidgetGridSpan(coverSpan, coverSpan),
            new WidgetGridSpan(3, 1),
        });
        bool infoFits = false;
        if (probe.Placements.Count > 1)
        {
            var ip = probe.Placements[1];
            // 3 列被夹小说明单元格空间不足：此时信息改走封面悬浮提示，进度条落到封面下方
            infoFits = ip.SpanCols == 3 && ip.Col + ip.SpanCols <= cols && ip.Row + ip.SpanRows <= rows;
        }

        items.Add(new WidgetFrameItem
        {
            Text = "",
            Icon = "",
            CoverPath = s.CoverPath,
            Vinyl = true,
            Spin = s.Playing,
            SpanCols = coverSpan,
            SpanRows = coverSpan,
            CellAnchor = "center",
            CommandId = "media.toggle:" + s.AppId,
            Tooltip = tip,
            // 信息移入悬浮提示后，进度条挂在封面条目上，绘制在封面下方
            Value = infoFits ? -1 : progress,
        });

        if (infoFits)
        {
            items.Add(new WidgetFrameItem
            {
                Text = title,
                SubText = artist,
                Icon = "",
                Tooltip = tip,
                Value = progress,
                SpanCols = 3,
                SpanRows = 1,
                CellAnchor = "center",
            });
        }
    }

    /// <summary>当前选定媒体源：实例存储 selectedApp 优先，其次首个正在播放，最后首个会话。</summary>
    private MediaProbe.Session? SelectedSession()
    {
        var sessions = MediaProbe.GetSessions();
        if (sessions.Count == 0) return null;
        string selected = GetRaw("selectedApp") is string raw && raw.Length > 0 ? TrimJsonString(raw) : "";
        if (selected.Length > 0)
        {
            foreach (var s in sessions)
                if (string.Equals(s.AppId, selected, StringComparison.OrdinalIgnoreCase)) return s;
        }
        foreach (var s in sessions) if (s.Playing) return s;
        return sessions[0];
    }

    private WidgetSettingField? FindVisibleAppsField()
    {
        var fields = _manifest.Settings?.Fields;
        if (fields == null) return null;
        foreach (var f in fields)
        {
            if (f != null && string.Equals(f.Type, "multiSelect", StringComparison.OrdinalIgnoreCase)
                && string.Equals(f.OptionsSource, "media.apps", StringComparison.OrdinalIgnoreCase))
                return f;
        }
        return null;
    }

    private WidgetSettingField? FindField(string key)
    {
        var fields = _manifest.Settings?.Fields;
        if (fields == null) return null;
        foreach (var f in fields)
            if (f != null && string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase)) return f;
        return null;
    }

    // ---------------- 设置表单（宿主统一渲染） ----------------

    private WidgetFrame BuildSettingsFrame()
    {
        var frame = new WidgetFrame
        {
            Title = _descriptor.DisplayName + " · 设置",
            Icon = DefaultIcon,
            Status = "设置：由插件 schema 声明，宿主统一渲染",
            Sequence = ++_sequence,
        };
        frame.Slots.Add(new WidgetFrameSlot { Slot = "topLeft", Icon = "back", CommandId = "back", Tooltip = "返回" });
        var schema = _manifest.Settings;
        if (schema?.Fields == null || schema.Fields.Count == 0)
        {
            frame.Items.Add(new WidgetFrameItem { Text = "此插件无可配置项", Tooltip = "该插件未声明 settings schema" });
            return frame;
        }

        foreach (var f in schema.Fields)
        {
            if (f == null || string.IsNullOrWhiteSpace(f.Key)) continue;
            string type = (f.Type ?? "toggle").Trim().ToLowerInvariant();
            switch (type)
            {
                case "toggle":
                {
                    bool fallback = string.Equals(f.Default, "true", StringComparison.OrdinalIgnoreCase);
                    bool on = GetBool(f.Key, fallback);
                    frame.Items.Add(new WidgetFrameItem
                    {
                        Text = string.IsNullOrWhiteSpace(f.Label) ? f.Key : f.Label,
                        SubText = on ? "开" : "关",
                        Icon = "settings",
                        CommandId = "setting:toggle:" + f.Key,
                        Tooltip = string.IsNullOrWhiteSpace(f.Help) ? "点击切换" : f.Help,
                    });
                    break;
                }
                case "select":
                {
                    string current = GetRaw(f.Key) is string raw && raw.Length > 0
                        ? TrimJsonString(raw)
                        : (!string.IsNullOrWhiteSpace(f.Default) ? f.Default : (f.Options.Count > 0 ? f.Options[0] : ""));
                    frame.Items.Add(new WidgetFrameItem
                    {
                        Text = string.IsNullOrWhiteSpace(f.Label) ? f.Key : f.Label,
                        SubText = current.Length > 0 ? current : "未选择",
                        Icon = "settings",
                        CommandId = "setting:cycle:" + f.Key,
                        Tooltip = string.IsNullOrWhiteSpace(f.Help) ? "点击切换选项" : f.Help,
                    });
                    break;
                }
                case "multiSelect":
                {
                    bool all = IsAllApps(f);
                    frame.Items.Add(new WidgetFrameItem
                    {
                        Text = string.IsNullOrWhiteSpace(f.Label) ? "全部显示" : f.Label,
                        SubText = all ? "全部显示" : "仅所选",
                        Icon = "settings",
                        CommandId = "setting:multi-all:" + f.Key,
                        Tooltip = string.IsNullOrWhiteSpace(f.Help) ? "点击在全部显示 / 仅所选之间切换" : f.Help,
                    });
                    if (string.Equals(f.OptionsSource, "media.apps", StringComparison.OrdinalIgnoreCase))
                    {
                        var apps = DistinctMediaApps();
                        if (apps.Count == 0)
                        {
                            frame.Items.Add(new WidgetFrameItem
                            {
                                Text = "当前无媒体应用",
                                SubText = "启动音乐软件或浏览器播放媒体后出现",
                                Tooltip = "系统媒体会话为空",
                            });
                        }
                        else
                        {
                            foreach (var (appId, appName) in apps)
                            {
                                bool on = IsAppVisible(f, appId);
                                frame.Items.Add(new WidgetFrameItem
                                {
                                    Text = appName,
                                    SubText = on ? "显示" : "隐藏",
                                    Icon = on ? "media" : "pause",
                                    CommandId = "setting:multi:" + f.Key + ":" + appId,
                                    Tooltip = appId + " · 单击切换显示 / 隐藏",
                                });
                            }
                        }
                    }
                    else
                    {
                        foreach (var option in f.Options)
                        {
                            bool on = IsAppVisible(f, option);
                            frame.Items.Add(new WidgetFrameItem
                            {
                                Text = option,
                                SubText = on ? "显示" : "隐藏",
                                Icon = on ? "media" : "pause",
                                CommandId = "setting:multi:" + f.Key + ":" + option,
                                Tooltip = "单击切换",
                            });
                        }
                    }
                    break;
                }
                default:
                {
                    string value = GetRaw(f.Key) is string raw && raw.Length > 0 ? TrimJsonString(raw) : f.Default;
                    frame.Items.Add(new WidgetFrameItem
                    {
                        Text = string.IsNullOrWhiteSpace(f.Label) ? f.Key : f.Label,
                        SubText = value,
                        Icon = "settings",
                        Tooltip = string.IsNullOrWhiteSpace(f.Help) ? "该类型 v1 仅展示" : f.Help,
                    });
                    break;
                }
            }
        }
        return frame;
    }

    private List<(string AppId, string AppName)> DistinctMediaApps()
    {
        var result = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in MediaProbe.GetSessions())
        {
            if (string.IsNullOrWhiteSpace(s.AppId)) continue;
            if (!seen.Add(s.AppId)) continue;
            result.Add((s.AppId, s.AppName));
        }
        return result;
    }

    private bool IsAllApps(WidgetSettingField field)
    {
        var raw = GetRaw(field.Key);
        if (raw == null)
        {
            // 默认：全部显示
            if (string.Equals(field.OptionsSource, "media.apps", StringComparison.OrdinalIgnoreCase)) return true;
            return true;
        }
        var list = GetStringList(field.Key);
        if (list.Count == 0) return false;
        if (list.Contains("*")) return true;
        if (string.Equals(field.OptionsSource, "media.apps", StringComparison.OrdinalIgnoreCase))
        {
            // 显式列表覆盖了当前所有应用也视为全部
            var all = DistinctMediaApps();
            if (all.Count == 0) return false;
            foreach (var (appId, _) in all)
                if (!list.Contains(appId)) return false;
            return true;
        }
        return field.Options.Count > 0 && field.Options.All(o => list.Contains(o));
    }

    private bool IsAppVisible(WidgetSettingField field, string value)
    {
        var raw = GetRaw(field.Key);
        if (raw == null)
            return true; // 默认全部显示
        var list = GetStringList(field.Key);
        if (list.Count == 0) return false;
        if (list.Contains("*")) return true;
        return list.Contains(value);
    }

    private void ToggleAll(WidgetSettingField field)
    {
        bool all = IsAllApps(field);
        SetRaw(field.Key, all ? "[]" : "[\"*\"]");
    }

    private void ToggleApp(WidgetSettingField field, string value)
    {
        var list = GetStringList(field.Key);
        var raw = GetRaw(field.Key);
        if (raw == null)
        {
            // 首次切换：从“全部显示”转为显式列表（当前所有应用）
            list = new List<string>();
            if (string.Equals(field.OptionsSource, "media.apps", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var (appId, _) in DistinctMediaApps()) list.Add(appId);
            }
        }
        else if (list.Contains("*"))
        {
            list = new List<string>();
            if (string.Equals(field.OptionsSource, "media.apps", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var (appId, _) in DistinctMediaApps()) list.Add(appId);
            }
            else
            {
                list.AddRange(field.Options);
            }
        }
        if (list.Contains(value)) list.Remove(value);
        else list.Add(value);
        SetRaw(field.Key, SerializeStringList(list));
    }

    // ---------------- 命令 ----------------

    public WidgetResult Invoke(WidgetCommand command)
    {
        string id = command?.Id ?? "";
        if (_disposed || id.Length == 0) return new WidgetResult { Handled = false };
        if ((_descriptor.Capabilities & WidgetCapability.Interact) == 0) return new WidgetResult { Handled = false };
        lock (_gate)
        {
            if (id == "settings")
            {
                // 有媒体能力时始终弹出媒体源选择窗口：即使当前 0/1 个源，也让用户看到
                // 明确状态与"重新检测"入口，避免点击设置按钮后毫无反馈。
                if ((_descriptor.Capabilities & WidgetCapability.Media) != 0)
                {
                    try
                    {
                        EffectRequested?.Invoke(new WidgetEffect
                        {
                            InstanceId = InstanceId,
                            Type = "selectMediaSource",
                            Ref = SelectedSession()?.AppId ?? "",
                        });
                    }
                    catch (Exception ex) { Log("select-source-effect-fail: " + ex.Message); }
                    return new WidgetResult { Handled = true };
                }
                _settingsMode = true;
                return new WidgetResult { Handled = true };
            }
            if (id == "back") { _settingsMode = false; return new WidgetResult { Handled = true }; }
            if (id == "media.retry") { MediaProbe.Kick(); return new WidgetResult { Handled = true }; }
            if (id.StartsWith("media.select:", StringComparison.Ordinal))
            {
                SetRaw("selectedApp", SerializeString(id.Substring("media.select:".Length)));
                _settingsMode = false;
                return new WidgetResult { Handled = true };
            }
            if (id.StartsWith("setting:", StringComparison.Ordinal))
            {
                HandleSettingCommand(id);
                return new WidgetResult { Handled = true };
            }
            if (id.StartsWith("media.", StringComparison.Ordinal))
            {
                HandleMediaCommand(id);
                return new WidgetResult { Handled = true };
            }
            if (id == "openFolder")
            {
                ExecuteOpenFolder();
                return new WidgetResult { Handled = true };
            }
            if (id == "pickFolder" || id == "shell.pickFolder")
            {
                try { EffectRequested?.Invoke(new WidgetEffect { InstanceId = InstanceId, Type = "pickFolder" }); }
                catch (Exception ex) { Log("pick-folder-fail: " + ex.Message); }
                return new WidgetResult { Handled = true };
            }
        }
        return new WidgetResult { Handled = true };
    }

    private void HandleSettingCommand(string id)
    {
        string rest = id.Substring("setting:".Length);
        if (rest.StartsWith("toggle:", StringComparison.Ordinal))
        {
            string key = rest.Substring(7);
            var f = FindField(key);
            bool fallback = f != null && string.Equals(f.Default, "true", StringComparison.OrdinalIgnoreCase);
            SetRaw(key, GetBool(key, fallback) ? "false" : "true");
            return;
        }
        if (rest.StartsWith("cycle:", StringComparison.Ordinal))
        {
            string key = rest.Substring(6);
            var f = FindField(key);
            if (f == null || f.Options == null || f.Options.Count == 0) return;
            string current = GetRaw(key) is string raw && raw.Length > 0 ? TrimJsonString(raw)
                : (!string.IsNullOrWhiteSpace(f.Default) ? f.Default : f.Options[0]);
            int idx = f.Options.IndexOf(current);
            int next = (idx + 1) % f.Options.Count;
            SetRaw(key, SerializeString(f.Options[next]));
            return;
        }
        if (rest.StartsWith("multi-all:", StringComparison.Ordinal))
        {
            var f = FindField(rest.Substring(10));
            if (f != null) ToggleAll(f);
            return;
        }
        if (rest.StartsWith("multi:", StringComparison.Ordinal))
        {
            string tail = rest.Substring(6);
            int sep = tail.IndexOf(':');
            if (sep <= 0) return;
            string key = tail.Substring(0, sep);
            string value = tail.Substring(sep + 1);
            var f = FindField(key);
            if (f != null) ToggleApp(f, value);
            return;
        }
    }

    private void HandleMediaCommand(string id)
    {
        if ((_descriptor.Capabilities & WidgetCapability.Media) == 0) return;
        string rest = id.Substring("media.".Length);
        int sep = rest.IndexOf(':');
        string action = sep >= 0 ? rest.Substring(0, sep) : rest;
        string appId = sep >= 0 ? rest.Substring(sep + 1) : "";
        // 未指定 appId 的外延区播放控制命令作用于当前选定媒体源
        if (appId.Length == 0) appId = SelectedSession()?.AppId ?? "";
        action = action.Trim().ToLowerInvariant();
        if (action == "playpause") action = "toggle";
        if (action is not ("toggle" or "play" or "pause" or "next" or "prev")) return;
        bool ok = MediaProbe.Control(appId, action);
        Log($"media-command: {action} app={appId} ok={ok}");
    }

    private void ExecuteOpenFolder()
    {
        if ((_descriptor.Capabilities & WidgetCapability.Shell) == 0) return;
        string root = _instance?.FolderPath ?? "";
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        try { Win32.ShellExecuteW(IntPtr.Zero, "open", root, null, null, Win32.SW_SHOWNORMAL); }
        catch (Exception ex) { Log("open-folder-fail: " + ex.Message); }
    }

    private void Log(string message) => _log?.Invoke(message);

    // ---------------- 小工具 ----------------

    private static double GetNum(JsonElement obj, string name, double fallback)
    {
        if (obj.ValueKind != JsonValueKind.Object) return fallback;
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Number) return fallback;
        return el.TryGetDouble(out var v) ? v : fallback;
    }

    private static bool TryGetPerfValue(JsonElement root, string field, out double value)
    {
        value = 0;
        if (root.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(field)) return false;
        JsonElement cur = root;
        foreach (var part in field.Split('.'))
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(part, out cur)) return false;
        }
        return cur.ValueKind == JsonValueKind.Number && cur.TryGetDouble(out value);
    }

    private static double NormalizeProgress(double value, WidgetPrimitiveDef p)
    {
        if (value < 0) return 0;
        bool percent = string.Equals(p.Unit, "%", StringComparison.Ordinal)
            || p.Field.EndsWith("Percent", StringComparison.OrdinalIgnoreCase)
            || p.Field.Contains("percent", StringComparison.OrdinalIgnoreCase);
        double norm = percent ? value / 100.0 : value;
        return Math.Clamp(norm, 0, 1);
    }

    private static string FormatPerfValue(double value, WidgetPrimitiveDef p)
    {
        string unit = p.Unit ?? "";
        bool percent = unit == "%" || p.Field.EndsWith("Percent", StringComparison.OrdinalIgnoreCase)
            || p.Field.Contains("percent", StringComparison.OrdinalIgnoreCase);
        if (percent) return Fmt(value) + "%";
        return Fmt(value) + unit;
    }

    private static string Fmt(double v) => Math.Round(v, 1).ToString("0.#", CultureInfo.InvariantCulture);

    private static string FmtRate(double kb)
    {
        if (kb >= 1024) return (kb / 1024).ToString("0.#", CultureInfo.InvariantCulture) + "M";
        if (kb >= 100) return Math.Round(kb).ToString(CultureInfo.InvariantCulture);
        return (Math.Round(kb * 10) / 10.0).ToString("0.#", CultureInfo.InvariantCulture);
    }

    private static string FmtUptime(double sec)
    {
        sec = Math.Max(0, Math.Floor(sec));
        int d = (int)(sec / 86400);
        int h = (int)((sec % 86400) / 3600);
        int m = (int)((sec % 3600) / 60);
        if (d > 0) return d + " 天 " + h + " 小时";
        if (h > 0) return h + " 小时 " + m + " 分";
        return m + " 分";
    }

    private static string FmtUptimeShort(double sec)
    {
        sec = Math.Max(0, Math.Floor(sec));
        int d = (int)(sec / 86400);
        int h = (int)((sec % 86400) / 3600);
        int m = (int)((sec % 3600) / 60);
        if (d > 0) return d + "天" + h + "时";
        if (h > 0) return h + "时" + m + "分";
        return m + "分";
    }

    private static void AppendJsonString(StringBuilder sb, string value)
    {
        sb.Append('"');
        foreach (char c in value ?? "")
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
    }
}
