using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Widgets;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 声明式插件组件（规范 v1）：manifest.ui 声明内容原语（条目网格/媒体/按钮/数值/进度/文本），
/// 宿主直接编译为 display-list 帧并统一渲染；manifest.settings 由宿主统一渲染设置表单。
/// 纯声明式插件无需脚本宿主子进程（不启动 QuickJS）；状态仅用实例键值存储。
/// </summary>
internal sealed class DeclarativeWidgetComponent : IWidgetComponent
{
    private const int ScopeEntryLimit = 2000;

    private readonly WidgetPackageManifest _manifest;
    private readonly WidgetDescriptor _descriptor;
    private readonly WidgetInstanceConfig? _instance;
    private readonly string _version;
    private readonly string _theme;
    private readonly double _dpiScale;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly InstanceStore _store;
    private bool _settingsMode;
    private bool _disposed;
    private long _sequence;
    private int _hiddenSkipped;
    // perf 指标条目：单击条目时把详情（tooltip）作为状态栏文案短暂展示（对齐旧系统资源脚本行为）。
    private readonly Dictionary<string, string> _perfTooltips = new(StringComparer.Ordinal);
    private string _statusOverride = "";
    private long _statusOverrideAt;
    /// <summary>宿主实时下发的托盘网格尺寸（resize 后更新；0 = 未下发，回退创建时配置）。</summary>
    private int _liveCols;
    private int _liveRows;
    private readonly Stopwatch _uptime = Stopwatch.StartNew();

    public event Action<WidgetEffect>? EffectRequested;

    public string IsolationTier => "declarative-host";
    public string Version => _version;
    public long MemoryBytes => 0;
    public WidgetDescriptor Descriptor => _descriptor;
    public string InstanceId => _instance?.InstanceId ?? "";

    /// <summary>宿主下发实时网格尺寸：resize/重建后更新，组件自适应布局按此判定。</summary>
    public void SetGridSize(int columns, int rows)
    {
        if (columns > 0) _liveCols = columns;
        if (rows > 0) _liveRows = rows;
    }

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
        string? storePath = null;
        if (instance != null && instance.InstanceId.Length > 0
            && (descriptor.Capabilities & WidgetCapability.LocalStorage) != 0)
        {
            storePath = ConfigPaths.WidgetConfigFile(descriptor.Id, instance.InstanceId);
        }
        // 实例存储与脚本组件、宿主媒体源写回共用唯一实现（限额/原子落盘/JSON 表示一致）。
        _store = new InstanceStore(storePath, log);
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
            // 能力授予统一走 WidgetCapabilityPolicy（脚本与声明式同一份白名单）。
            var allowed = WidgetCapabilityPolicy.Grant(m.Capabilities, hostContext.GrantedCapabilities);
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

    // ---------------- 帧构建 ----------------

    public WidgetFrame GetFrame()
    {
        lock (_gate)
        {
            if (_disposed) return new WidgetFrame { Title = _descriptor.DisplayName };
            try
            {
                return AttachManifestDeclarations(_settingsMode ? BuildSettingsFrame() : BuildFrame());
            }
            catch (Exception ex)
            {
                return new WidgetFrame { Title = _descriptor.DisplayName, Status = ex.Message };
            }
        }
    }

    /// <summary>把 manifest.ui.iconBadges / animations 解析后随帧下发给宿主，核心不认识任何插件专属图标。</summary>
    private WidgetFrame AttachManifestDeclarations(WidgetFrame frame)
    {
        var badges = _manifest.Ui?.IconBadges;
        if (badges != null)
        {
            foreach (var kv in badges)
            {
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                string raw = (kv.Value?.Glyph ?? "").Trim();
                if (raw.Length > 0 && !raw.StartsWith("glyph:", StringComparison.OrdinalIgnoreCase)) raw = "glyph:" + raw;
                string glyph = WidgetLayoutSpec.TryResolveGlyph(raw, out var g) ? g : "";
                string text = !string.IsNullOrWhiteSpace(kv.Value?.TextKey)
                    ? _manifest.Text(kv.Value!.TextKey, kv.Value.Text ?? "")
                    : (kv.Value?.Text ?? "");
                frame.IconBadges[kv.Key] = new WidgetIconBadgeSpec { Glyph = glyph, Text = text };
            }
        }
        return frame;
    }

    private string DefaultTitle => string.IsNullOrWhiteSpace(_manifest.Ui?.Title)
        ? _descriptor.DisplayName
        : _manifest.Ui!.Title;

    private string DefaultIcon => !string.IsNullOrWhiteSpace(_manifest.Ui?.Icon) ? _manifest.Ui!.Icon : _manifest.Icon;

    /// <summary>实例标题：优先实例显示名（如文件夹名），否则回退 manifest 声明标题/组件名。</summary>
    private string InstanceTitle => _instance != null && !string.IsNullOrWhiteSpace(_instance.DisplayName)
        ? _instance.DisplayName
        : DefaultTitle;

    private WidgetFrame BuildFrame()
    {
        var ui = _manifest.Ui;
        string status = ui?.Status ?? "";
        if (_statusOverride.Length > 0 && Environment.TickCount64 - _statusOverrideAt <= 3000)
            status = _statusOverride;
        var frame = new WidgetFrame
        {
            Title = InstanceTitle,
            Icon = DefaultIcon,
            EmptyText = ui?.EmptyText ?? "",
            Status = status,
            TitleCommandId = string.IsNullOrWhiteSpace(ui?.TitleCommand) ? "" : ui!.TitleCommand.Trim(),
            ShowSettingsButton = ui?.ShowSettingsButton ?? true,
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

        _hiddenSkipped = 0;
        _perfTooltips.Clear();
        foreach (var p in ui.Primitives)
        {
            if (p == null) continue;
            AppendPrimitive(frame.Items, p, perfRoot);
        }
        // 条目全部被隐藏过滤跳过时使用专用占位文案（如「此文件夹仅包含隐藏项目」）。
        if (frame.Items.Count == 0 && _hiddenSkipped > 0 && !string.IsNullOrWhiteSpace(ui.EmptyTextHidden))
            frame.EmptyText = ui.EmptyTextHidden;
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
                "right" => "right",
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
        // 原语级动画声明：该原语产出的条目统一带上（条目自身可再覆盖）
        if (p.Anim != null && !string.IsNullOrWhiteSpace(p.Anim.Type))
        {
            item.Anim = new WidgetAnimDef
            {
                Type = p.Anim.Type.Trim().ToLowerInvariant(),
                Speed = p.Anim.Speed ?? DefaultAnimSpeed(p.Anim.Type),
                Running = p.Anim.Running ?? true,
            };
        }
    }

    /// <summary>动画速率缺省值：rotate 默认 0.6 度/拍；其余默认 1/240 相位/拍。</summary>
    private static double DefaultAnimSpeed(string type) => type.Trim().ToLowerInvariant() switch
    {
        "rotate" => 0.6,
        _ => 1.0 / 240.0,
    };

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
        // media-control 是复合布局（封面 + 信息区），占格与锚点由引擎按实例网格自行决定；
        // 但原语级 anim 声明仍需落到它产出的每个条目上（动画是元素共有的视觉属性）。
        for (int i = start; i < items.Count; i++)
        {
            if (type != "media-control") ApplyLayout(items[i], p);
            else if (p.Anim != null && !string.IsNullOrWhiteSpace(p.Anim.Type))
                items[i].Anim = new WidgetAnimDef
                {
                    Type = p.Anim.Type.Trim().ToLowerInvariant(),
                    Speed = p.Anim.Speed ?? DefaultAnimSpeed(p.Anim.Type),
                    Running = p.Anim.Running ?? true,
                };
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
        // 原语浮层元素（v2.5）：通用叠加交互/展示元素，宿主只做落位与命令回传。
        if (p.Overlay is { Count: > 0 })
        {
            for (int i = start; i < items.Count; i++) AttachOverlay(items[i], p.Overlay);
        }
    }

    private static void AttachOverlay(WidgetFrameItem item, IReadOnlyList<WidgetPrimitiveOverlay> overlays)
    {
        var elements = item.Elements is { Count: > 0 } existing
            ? existing
            : new List<WidgetFrameElement>
            {
                new WidgetFrameElement { Units = "cell", X = 0, Y = 0, W = 1, H = 1, CommandId = item.CommandId },
            };
        foreach (var o in overlays)
        {
            if (o == null) continue;
            elements.Add(new WidgetFrameElement
            {
                Icon = o.Icon ?? "",
                Text = o.Text ?? "",
                CommandId = o.CommandId ?? "",
                CellAnchor = string.IsNullOrWhiteSpace(o.CellAnchor) ? "center" : o.CellAnchor,
                Units = string.IsNullOrWhiteSpace(o.Units) ? "cell" : o.Units,
                X = o.X, Y = o.Y, W = o.W, H = o.H,
                IconOnly = string.IsNullOrWhiteSpace(o.Text),
            });
        }
        item.Elements = elements;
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
                // hiddenField 引用 settings.fields 的 toggle 键：为关/缺省时跳过具有 Hidden 属性的条目。
                string hiddenKey = (p.HiddenField ?? "").Trim();
                bool showHidden = false;
                if (hiddenKey.Length > 0)
                {
                    var toggle = FindField(hiddenKey);
                    showHidden = _store.GetBool(hiddenKey,
                        toggle != null && string.Equals(toggle.Default, "true", StringComparison.OrdinalIgnoreCase));
                }
                var entries = FolderReader.Read(root);
                int added = 0;
                for (int i = 0; i < entries.Count; i++)
                {
                    var e = entries[i];
                    if (hiddenKey.Length > 0 && !showHidden && (e.Attributes & (uint)FileAttributes.Hidden) != 0)
                    {
                        _hiddenSkipped++;
                        continue;
                    }
                    if (added >= ScopeEntryLimit) break;
                    added++;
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
                AppendPerfItems(items, p, perfRoot);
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

    /// <summary>
    /// items.source=perf：由 PerfPresenter 生成完整指标条目后，按 orderField（存储的 id 数组）
    /// 合并排序（未知/新指标按默认顺序追加到末尾），并按 enabledField（存储的 { id: bool } 对象）
    /// 跳过显式关闭的指标；默认全部显示。
    /// </summary>
    private void AppendPerfItems(List<WidgetFrameItem> output, WidgetPrimitiveDef p, JsonElement perfRoot)
    {
        var raw = new List<WidgetFrameItem>();
        PerfPresenter.BuildItems(raw, perfRoot, _manifest);
        foreach (var it in raw)
        {
            if (!string.IsNullOrEmpty(it.CommandId)) _perfTooltips[it.CommandId] = it.Tooltip;
        }
        var ordered = OrderPerfItems(raw, p.OrderField ?? "");
        Dictionary<string, bool>? enabled = string.IsNullOrWhiteSpace(p.EnabledField)
            ? null
            : ReadEnabledMap(p.EnabledField!);
        foreach (var it in ordered)
        {
            if (enabled != null && enabled.TryGetValue(it.CommandId, out bool on) && !on) continue;
            output.Add(it);
        }
    }

    private List<WidgetFrameItem> OrderPerfItems(List<WidgetFrameItem> raw, string orderKey)
    {
        if (string.IsNullOrWhiteSpace(orderKey)) return raw;
        var ids = MergePerfOrder(raw, orderKey);
        var map = new Dictionary<string, WidgetFrameItem>(StringComparer.Ordinal);
        foreach (var it in raw)
            if (!string.IsNullOrEmpty(it.CommandId) && !map.ContainsKey(it.CommandId)) map[it.CommandId] = it;
        var result = new List<WidgetFrameItem>(ids.Count);
        foreach (var id in ids)
            if (map.TryGetValue(id, out var it)) result.Add(it);
        return result;
    }

    /// <summary>合并保存顺序与默认顺序：保留已保存的相对顺序（丢弃已不存在的指标），新指标按默认顺序追加。</summary>
    private List<string> MergePerfOrder(List<WidgetFrameItem> raw, string orderKey)
    {
        var defaults = new List<string>(raw.Count);
        foreach (var it in raw)
            if (!string.IsNullOrEmpty(it.CommandId) && !defaults.Contains(it.CommandId)) defaults.Add(it.CommandId);
        var merged = new List<string>();
        if (!string.IsNullOrWhiteSpace(orderKey))
        {
            foreach (var id in _store.GetStringList(orderKey))
                if (defaults.Contains(id) && !merged.Contains(id)) merged.Add(id);
        }
        foreach (var id in defaults)
            if (!merged.Contains(id)) merged.Add(id);
        return merged;
    }

    private Dictionary<string, bool> ReadEnabledMap(string key)
    {
        var map = new Dictionary<string, bool>(StringComparer.Ordinal);
        var raw = _store.GetRaw(key);
        if (string.IsNullOrWhiteSpace(raw)) return map;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.True || prop.Value.ValueKind == JsonValueKind.False)
                        map[prop.Name] = prop.Value.GetBoolean();
                }
            }
        }
        catch { }
        return map;
    }

    private void WriteEnabledMap(string key, Dictionary<string, bool> map)
    {
        var sb = new StringBuilder(64);
        sb.Append('{');
        bool first = true;
        foreach (var kv in map)
        {
            if (!first) sb.Append(',');
            first = false;
            JsonText.AppendString(sb, kv.Key);
            sb.Append(':').Append(kv.Value ? "true" : "false");
        }
        sb.Append('}');
        _store.SetRaw(key, sb.ToString());
    }

    private List<WidgetFrameItem> BuildPerfRawItems()
    {
        var raw = new List<WidgetFrameItem>();
        if ((_descriptor.Capabilities & WidgetCapability.Performance) == 0) return raw;
        using var perfDoc = JsonDocument.Parse(SystemPerformanceProbe.Shared.TryGetSnapshot(500));
        PerfPresenter.BuildItems(raw, perfDoc.RootElement, _manifest);
        return raw;
    }

    private WidgetSettingField? FindPerfItemsField()
    {
        var fields = _manifest.Settings?.Fields;
        if (fields == null) return null;
        foreach (var f in fields)
            if (f != null && string.Equals((f.Type ?? "").Trim(), "perfItems", StringComparison.OrdinalIgnoreCase))
                return f;
        return null;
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
                sub = _manifest.Text(s.Playing ? "media.playing" : "media.paused", s.Playing ? "Playing" : "Paused");
            string state = _manifest.Text(s.Playing ? "media.playing" : "media.paused", s.Playing ? "Playing" : "Paused");
            var tipSb = new StringBuilder();
            tipSb.Append(s.AppName);
            if (!string.IsNullOrWhiteSpace(s.Title)) tipSb.Append(" · ").Append(s.Title);
            if (!string.IsNullOrWhiteSpace(s.Artist)) tipSb.Append(" · ").Append(s.Artist);
            tipSb.Append(_manifest.Text("media.item.suffix", "（{state}）· {hint}",
                ("state", state), ("hint", _manifest.Text("media.toggle.hint", "Click to play / pause"))));
            string tooltip = tipSb.ToString();
            items.Add(new WidgetFrameItem
            {
                Text = MediaProbe.ShortAppName(s.AppId),
                SubText = sub,
                Icon = s.Playing ? "pause" : "play",
                CommandId = "media.toggle:" + s.AppId,
                Tooltip = tooltip,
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
            // 无会话时给出可见的降级状态与重试入口，而不是空白托盘。
            // 已显式选定 selectedApp 但该应用当前没有会话 → 明确提示「已选媒体源未运行」，并允许点击重试。
            string err = MediaProbe.LastError;
            bool timeout = err.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                || err.Contains("超时", StringComparison.OrdinalIgnoreCase);
            string selected = _store.GetString("selectedApp");
            string reason = timeout
                ? _manifest.Text("media.noService", "Media service unavailable")
                : (selected.Length > 0
                    ? _manifest.Text("media.selectedNotRunning", "Selected source not running")
                    : _manifest.Text("media.noSession", "No playing media detected"));
            string retry = _manifest.Text("media.retry", "Click to retry");
            string sub = selected.Length > 0 ? MediaProbe.FriendlyAppName(selected) + " · " + retry : retry;
            string reasonTip = selected.Length > 0
                ? _manifest.Text("media.reasonTip.selected", "Selected source: {app} (no active session). Start playback or reselect in settings.",
                    ("app", MediaProbe.FriendlyAppName(selected)))
                : _manifest.Text("media.reasonTip.default", "{reason}. Start playback in a music app or browser, then retry.",
                    ("reason", reason));
            items.Add(new WidgetFrameItem
            {
                Text = reason,
                SubText = sub,
                Icon = "media",
                Tooltip = reasonTip + (err.Length > 0 ? "（" + err + "）" : ""),
                // 无会话降级条目同样不参与交互（功能区不响应点击/悬停高光），播放控制只走顶部按钮。
                SpanCols = 1,
                SpanRows = 1,
                CellAnchor = "center",
            });
            return;
        }

        // 优先宿主实时下发的网格尺寸（拖动 resize 后会变）；未下发时回退创建时配置。
        int cols = Math.Max(1, _liveCols > 0 ? _liveCols : (_instance?.Columns ?? _descriptor.Columns));
        int rows = Math.Max(1, _liveRows > 0 ? _liveRows : (_instance?.Rows ?? _descriptor.Rows));
        double progress = s.DurationSec > 0 ? Math.Clamp(s.PositionSec / s.DurationSec, 0, 1) : -1;
        string title = string.IsNullOrWhiteSpace(s.Title)
            ? _manifest.Text("media.unknownTitle", "Unknown title") : s.Title;
        string artist = string.IsNullOrWhiteSpace(s.Artist)
            ? _manifest.Text("media.unknownArtist", "Unknown artist") : s.Artist;
        string state = _manifest.Text(s.Playing ? "media.playing" : "media.paused", s.Playing ? "Playing" : "Paused");
        string tip = _manifest.Text("media.tip", "{title}\n{artist} · {app}（{state}）",
            ("title", title), ("artist", artist), ("app", s.AppName), ("state", state));

        // 媒体控制布局：占用单元格由组件声明（§4.3）——封面 N×N（N = min(行, 列)，不放大），
        // 信息条正常占「三列一行」（1 行且列数 ≥ 3 时与封面并排，列数 < 行数时放封面下方），
        // 空间不足时信息移入封面悬停提示（tooltip），进度条不再单独占格。
        // 元素矩形以「单元格占位」表达（col/row/spanCols/spanRows），宿主只做通用落位。
        var elements = new List<WidgetFrameElement>();
        WidgetFrameItem item;
        if (rows == 1 && cols >= 3)
        {
            // 形态 C：1 行 + 列数 ≥ 3 —— 封面 1×1 在左，信息区占其余列（1 行）。
            int infoCols = Math.Max(2, cols - 1);
            // 封面与信息条为纯展示元素：不声明 commandId（功能区不参与交互/悬停高光），
            // 播放控制只通过顶部按钮（zones.top.buttons）进行。
            elements.Add(new WidgetFrameElement
            {
                Col = 0, Row = 0, SpanCols = 1, SpanRows = 1,
                Anim = new WidgetAnimDef { Type = "rotate", Speed = DefaultAnimSpeed("rotate"), Running = s.Playing },
            });
            elements.Add(new WidgetFrameElement
            {
                Col = 1, Row = 0, SpanCols = infoCols, SpanRows = 1,
                Text = title, SubText = artist, Value = progress,
                Anim = new WidgetAnimDef { Type = "marquee", Speed = DefaultAnimSpeed("marquee"), Running = true },
            });
            item = new WidgetFrameItem
            {
                Text = title, SubText = artist, Icon = "", CoverPath = s.CoverPath,
                Tooltip = tip,
                SpanCols = Math.Max(1, cols), SpanRows = 1, CellAnchor = "center", Value = -1,
                Elements = elements,
            };
        }
        else
        {
            // 形态 A / B：封面 N×N（N = min(行, 列)）；列数 < 行数时信息条放封面下方（占满 N 列一行）。
            int coverN = Math.Max(1, Math.Min(rows, cols));
            bool stackedInfo = cols < rows;
            int itemCols = coverN;
            int itemRows = stackedInfo ? coverN + 1 : coverN;
            // 封面与信息条为纯展示元素（不声明 commandId）：功能区不参与交互与悬停高光，
            // 播放控制只通过顶部按钮（zones.top.buttons）进行。
            elements.Add(new WidgetFrameElement
            {
                Col = 0, Row = 0, SpanCols = coverN, SpanRows = coverN,
                Anim = new WidgetAnimDef { Type = "rotate", Speed = DefaultAnimSpeed("rotate"), Running = s.Playing },
            });
            if (stackedInfo)
            {
                elements.Add(new WidgetFrameElement
                {
                    Col = 0, Row = coverN, SpanCols = coverN, SpanRows = 1,
                    Text = title, SubText = artist, Value = progress,
                    Anim = new WidgetAnimDef { Type = "marquee", Speed = DefaultAnimSpeed("marquee"), Running = true },
                });
            }
            item = new WidgetFrameItem
            {
                Text = title, SubText = artist, Icon = "", CoverPath = s.CoverPath,
                Tooltip = tip,
                SpanCols = itemCols, SpanRows = itemRows, CellAnchor = "center", Value = -1,
                Elements = elements,
            };
        }
        items.Add(item);
    }

    /// <summary>
    /// 当前选定媒体源：实例存储 selectedApp 优先；未选定（空）才回退「首个正在播放 / 首个会话」。
    /// 注意：selectedApp 一旦显式选定就始终优先，不能因为未在播放而被播放中的其它源抢走。
    /// </summary>
    private MediaProbe.Session? SelectedSession()
    {
        // 宿主媒体源选择等外部写回会直接改本实例存储文件；先按文件修改时间判断是否需要重读，
        // 否则长期驻留的组件只认构造时读到的旧 selectedApp，切换媒体源后看起来「没生效」。
        _store.TryReloadIfChanged();
        var sessions = MediaProbe.GetSessions();
        if (sessions.Count == 0) return null;
        string selected = _store.GetString("selectedApp");
        if (selected.Length > 0)
        {
            foreach (var s in sessions)
                if (string.Equals(s.AppId, selected, StringComparison.OrdinalIgnoreCase)) return s;
            // 已选定但当前会话列表找不到（应用已关闭/会话尚未注册）：仍返回空，由 AppendMediaControl 给出降级状态，
            // 不再静默回退到其它正在播放的源，否则用户会看到"切了源却还是旧的"。
            return null;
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

    /// <summary>
    /// 规范 v2.1：dialogs["settings"] 的元素声明顺序决定设置行顺序（key 匹配 settings.fields[].key），
    /// 未声明的字段按 schema 原顺序追加；命令 id 与实例存储语义不变。
    /// </summary>
    private static List<WidgetSettingField> OrderFieldsByDialog(
        List<WidgetSettingField> fields, DialogSpec dlg)
    {
        var result = new List<WidgetSettingField>(fields.Count);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in dlg.Elements)
        {
            if (e.Key.Length == 0) continue;
            foreach (var f in fields)
            {
                if (f == null || string.IsNullOrWhiteSpace(f.Key) || used.Contains(f.Key)) continue;
                if (!string.Equals(f.Key, e.Key, StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(f);
                used.Add(f.Key);
                break;
            }
        }
        foreach (var f in fields)
            if (f != null && !used.Contains(f.Key ?? "")) result.Add(f);
        return result;
    }

    private WidgetFrame BuildSettingsFrame()
    {
        var schema = _manifest.Settings;
        // 规范 v2.1：设置页可由 dialogs["settings"] 声明状态栏文案与字段顺序（绘制仍走宿主统一帧）。
        var dlg = DialogSpec.FromManifest(_manifest, "settings");
        var frame = new WidgetFrame
        {
            Title = _manifest.Text("settings.title", "{name} · Settings", ("name", InstanceTitle)),
            Icon = "settings",
            Status = dlg?.Status is { Length: > 0 } dialogStatus
                ? dialogStatus
                : (schema?.Status is { Length: > 0 } customStatus
                    ? customStatus
                    : _manifest.Text("settings.defaultStatus", "Settings declared by plugin schema")),
            Sequence = ++_sequence,
        };
        frame.Slots.Add(new WidgetFrameSlot { Slot = "topLeft", Icon = "back", CommandId = "back",
            Tooltip = _manifest.Text("settings.back", "Back") });
        if (schema?.Fields == null || schema.Fields.Count == 0)
        {
            frame.Items.Add(new WidgetFrameItem
            {
                Text = _manifest.Text("settings.empty", "No configurable items"),
                Tooltip = _manifest.Text("settings.noSchema", "No settings schema declared"),
            });
            return frame;
        }

        var fields = dlg != null ? OrderFieldsByDialog(schema.Fields, dlg) : schema.Fields;
        foreach (var f in fields)
        {
            if (f == null || string.IsNullOrWhiteSpace(f.Key)) continue;
            string type = (f.Type ?? "toggle").Trim().ToLowerInvariant();
            switch (type)
            {
                case "toggle":
                {
                    bool fallback = string.Equals(f.Default, "true", StringComparison.OrdinalIgnoreCase);
                    bool on = _store.GetBool(f.Key, fallback);
                    frame.Items.Add(new WidgetFrameItem
                    {
                        Text = string.IsNullOrWhiteSpace(f.Label) ? f.Key : f.Label,
                        SubText = _manifest.Text(on ? "settings.on" : "settings.off", on ? "On" : "Off"),
                        Icon = "settings",
                        CommandId = "setting:toggle:" + f.Key,
                        Tooltip = string.IsNullOrWhiteSpace(f.Help)
                            ? _manifest.Text("settings.toggleHint", "Click to toggle") : f.Help,
                    });
                    break;
                }
                case "select":
                {
                    string current = _store.GetString(f.Key,
                        !string.IsNullOrWhiteSpace(f.Default) ? f.Default : (f.Options.Count > 0 ? f.Options[0] : ""));
                    frame.Items.Add(new WidgetFrameItem
                    {
                        Text = string.IsNullOrWhiteSpace(f.Label) ? f.Key : f.Label,
                        SubText = current.Length > 0 ? current : _manifest.Text("settings.unselected", "Not selected"),
                        Icon = "settings",
                        CommandId = "setting:cycle:" + f.Key,
                        Tooltip = string.IsNullOrWhiteSpace(f.Help)
                            ? _manifest.Text("settings.selectHint", "Click to cycle options") : f.Help,
                    });
                    break;
                }
                // type 已 ToLowerInvariant，case 必须同样为全小写；否则驼峰字段类型会静默落入 default
                case "multiselect":
                {
                    bool all = IsAllApps(f);
                    string allLabel = _manifest.Text("settings.all", "Show all");
                    frame.Items.Add(new WidgetFrameItem
                    {
                        Text = string.IsNullOrWhiteSpace(f.Label) ? allLabel : f.Label,
                        SubText = all ? allLabel : _manifest.Text("settings.onlySelected", "Selected only"),
                        Icon = "settings",
                        CommandId = "setting:multi-all:" + f.Key,
                        Tooltip = string.IsNullOrWhiteSpace(f.Help)
                            ? _manifest.Text("settings.multiHint", "Click to toggle show all / selected only") : f.Help,
                    });
                    if (string.Equals(f.OptionsSource, "media.apps", StringComparison.OrdinalIgnoreCase))
                    {
                        var apps = DistinctMediaApps();
                        if (apps.Count == 0)
                        {
                            frame.Items.Add(new WidgetFrameItem
                            {
                                Text = _manifest.Text("settings.noApps", "No media apps"),
                                SubText = _manifest.Text("settings.noAppsSub", "Start music app or browser playback"),
                                Tooltip = _manifest.Text("settings.noAppsTip", "No active media sessions"),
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
                                    SubText = _manifest.Text(on ? "settings.show" : "settings.hide", on ? "Show" : "Hide"),
                                    Icon = on ? "media" : "pause",
                                    CommandId = "setting:multi:" + f.Key + ":" + appId,
                                    Tooltip = appId + " · " + _manifest.Text("settings.itemHint", "Click to toggle show / hide"),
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
                                SubText = _manifest.Text(on ? "settings.show" : "settings.hide", on ? "Show" : "Hide"),
                                Icon = on ? "media" : "pause",
                                CommandId = "setting:multi:" + f.Key + ":" + option,
                                Tooltip = _manifest.Text("settings.clickToggle", "Click to toggle"),
                            });
                        }
                    }
                    break;
                }
                case "perfitems":
                {
                    // 系统指标逐项显隐 + 拖拽排序（v2.0）：列表来自 PerfPresenter 与 orderField/enabledField 合并结果。
                    var raw = BuildPerfRawItems();
                    var ordered = OrderPerfItems(raw, f.OrderField ?? "");
                    var enabledMap = string.IsNullOrWhiteSpace(f.EnabledField)
                        ? new Dictionary<string, bool>(StringComparer.Ordinal)
                        : ReadEnabledMap(f.EnabledField!);
                    foreach (var it in ordered)
                    {
                        string id = it.CommandId;
                        if (id.Length == 0) continue;
                        bool on = !(enabledMap.TryGetValue(id, out bool v) && !v);
                        frame.Items.Add(new WidgetFrameItem
                        {
                            Text = it.Text,
                            SubText = _manifest.Text(on ? "settings.shown" : "settings.hidden", on ? "Shown" : "Hidden"),
                            Icon = it.Icon,
                            CommandId = "setting:perf-toggle:" + id,
                            Tooltip = _manifest.Text(on ? "settings.clickHide" : "settings.clickShow",
                                on ? "Click to hide" : "Click to show") + " · " + _manifest.Text("settings.dragSort", "Drag to sort"),
                        });
                    }
                    break;
                }
                case "folder":
                {
                    // 实例文件夹路径（v1.3）：显示当前 folderPath，点击由宿主弹出更改路径对话框。
                    string folder = _instance?.FolderPath ?? "";
                    string sub = folder.Length > 0
                        ? folder
                        : (!string.IsNullOrWhiteSpace(_instance?.DisplayName) ? _instance!.DisplayName
                            : _manifest.Text("settings.unset", "Not set"));
                    frame.Items.Add(new WidgetFrameItem
                    {
                        Text = string.IsNullOrWhiteSpace(f.Label) ? f.Key : f.Label,
                        SubText = sub,
                        Icon = "folder",
                        CommandId = "setting:pick:" + f.Key,
                        Tooltip = string.IsNullOrWhiteSpace(f.Help)
                            ? _manifest.Text("settings.folderHint", "Choose folder path to display") : f.Help,
                    });
                    break;
                }
                default:
                {
                    string value = _store.GetString(f.Key, f.Default);
                    frame.Items.Add(new WidgetFrameItem
                    {
                        Text = string.IsNullOrWhiteSpace(f.Label) ? f.Key : f.Label,
                        SubText = value,
                        Icon = "settings",
                        Tooltip = string.IsNullOrWhiteSpace(f.Help)
                            ? _manifest.Text("settings.unsupported", "Display only in v1") : f.Help,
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
        var raw = _store.GetRaw(field.Key);
        if (raw == null)
        {
            // 默认：全部显示
            if (string.Equals(field.OptionsSource, "media.apps", StringComparison.OrdinalIgnoreCase)) return true;
            return true;
        }
        var list = _store.GetStringList(field.Key);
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
        var raw = _store.GetRaw(field.Key);
        if (raw == null)
            return true; // 默认全部显示
        var list = _store.GetStringList(field.Key);
        if (list.Count == 0) return false;
        if (list.Contains("*")) return true;
        return list.Contains(value);
    }

    private void ToggleAll(WidgetSettingField field)
    {
        bool all = IsAllApps(field);
        _store.SetRaw(field.Key, all ? "[]" : "[\"*\"]");
    }

    private void ToggleApp(WidgetSettingField field, string value)
    {
        var list = _store.GetStringList(field.Key);
        var raw = _store.GetRaw(field.Key);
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
        _store.SetStringList(field.Key, list);
    }

    // ---------------- 命令 ----------------

    public WidgetResult Invoke(WidgetCommand command)
    {
        string id = command?.Id ?? "";
        if (_disposed || id.Length == 0) return new WidgetResult { Handled = false };
        if ((_descriptor.Capabilities & WidgetCapability.Interact) == 0) return new WidgetResult { Handled = false };
        lock (_gate)
        {
            if (id.StartsWith("reorder:", StringComparison.Ordinal))
            {
                HandlePerfReorder(id);
                return new WidgetResult { Handled = true };
            }
            if (id == "settings")
            {
                _settingsMode = true;
                return new WidgetResult { Handled = true };
            }
            if (id == "back") { _settingsMode = false; return new WidgetResult { Handled = true }; }
            if (id == "media.retry") { MediaProbe.Kick(); return new WidgetResult { Handled = true }; }
            if (id.StartsWith("media.select:", StringComparison.Ordinal))
            {
                _store.SetString("selectedApp", id.Substring("media.select:".Length));
                Log($"media-select: {InstanceId} -> {id.Substring("media.select:".Length)}");
                _settingsMode = false;
                return new WidgetResult { Handled = true };
            }
            if (id.StartsWith("setting:pick:", StringComparison.Ordinal))
            {
                // folder 类型设置项：交由宿主弹出更改路径对话框（选中后写回实例配置并重载）。
                try { EffectRequested?.Invoke(new WidgetEffect { InstanceId = InstanceId, Type = "pickFolder" }); }
                catch (Exception ex) { Log("pick-folder-fail: " + ex.Message); }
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
            if (id.StartsWith(WidgetSpecLinter.ShellOpenPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string target = id.Substring(WidgetSpecLinter.ShellOpenPrefix.Length).Trim();
                if (WidgetSpecLinter.IsAllowedShellOpenTarget(target))
                {
                    try
                    {
                        EffectRequested?.Invoke(new WidgetEffect
                        {
                            InstanceId = InstanceId,
                            Type = "shell.open",
                            Ref = target,
                        });
                    }
                    catch (Exception ex) { Log("shell-open-effect-fail: " + ex.Message); }
                }
                else Log($"shell-open-rejected: {target}");
                return new WidgetResult { Handled = true };
            }
            if (id == "pickFolder" || id == "shell.pickFolder")
            {
                try { EffectRequested?.Invoke(new WidgetEffect { InstanceId = InstanceId, Type = "pickFolder" }); }
                catch (Exception ex) { Log("pick-folder-fail: " + ex.Message); }
                return new WidgetResult { Handled = true };
            }
            // 指标条目单击：退出设置并将该项详情作为状态栏文案短暂展示。
            if (_perfTooltips.TryGetValue(id, out string? tip))
            {
                _settingsMode = false;
                _statusOverride = tip;
                _statusOverrideAt = Environment.TickCount64;
                return new WidgetResult { Handled = true };
            }
        }
        return new WidgetResult { Handled = true };
    }

    /// <summary>perfItems 设置页拖拽排序：reorder:&lt;from&gt;:&lt;to&gt; 作用于合并后的完整指标顺序并写回 orderField。</summary>
    private void HandlePerfReorder(string id)
    {
        if (!_settingsMode) return;
        var f = FindPerfItemsField();
        if (f == null || string.IsNullOrWhiteSpace(f.OrderField)) return;
        var parts = id.Split(':');
        if (parts.Length != 3) return;
        if (!int.TryParse(parts[1], out int from) || !int.TryParse(parts[2], out int to)) return;
        var raw = BuildPerfRawItems();
        var order = MergePerfOrder(raw, f.OrderField);
        if (from < 0 || to < 0 || from >= order.Count || to >= order.Count || from == to) return;
        string moved = order[from];
        order.RemoveAt(from);
        order.Insert(to, moved);
        _store.SetStringList(f.OrderField, order);
    }

    private void HandleSettingCommand(string id)
    {
        string rest = id.Substring("setting:".Length);
        if (rest.StartsWith("toggle:", StringComparison.Ordinal))
        {
            string key = rest.Substring(7);
            var f = FindField(key);
            bool fallback = f != null && string.Equals(f.Default, "true", StringComparison.OrdinalIgnoreCase);
            _store.SetBool(key, !_store.GetBool(key, fallback));
            return;
        }
        if (rest.StartsWith("cycle:", StringComparison.Ordinal))
        {
            string key = rest.Substring(6);
            var f = FindField(key);
            if (f == null || f.Options == null || f.Options.Count == 0) return;
            string current = _store.GetString(key,
                !string.IsNullOrWhiteSpace(f.Default) ? f.Default : f.Options[0]);
            int idx = f.Options.IndexOf(current);
            int next = (idx + 1) % f.Options.Count;
            _store.SetString(key, f.Options[next]);
            return;
        }
        if (rest.StartsWith("perf-toggle:", StringComparison.Ordinal))
        {
            string metricId = rest.Substring("perf-toggle:".Length);
            var pf = FindPerfItemsField();
            if (pf == null || string.IsNullOrWhiteSpace(pf.EnabledField)) return;
            var map = ReadEnabledMap(pf.EnabledField);
            bool on = !(map.TryGetValue(metricId, out bool v) && !v);
            map[metricId] = !on;
            WriteEnabledMap(pf.EnabledField, map);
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
        if (id.StartsWith("media.cycle:", StringComparison.OrdinalIgnoreCase))
        {
            HandleMediaCycle(id.Substring("media.cycle:".Length).Trim().ToLowerInvariant());
            return;
        }
        string rest = id.Substring("media.".Length);
        int sep = rest.IndexOf(':');
        string action = sep >= 0 ? rest.Substring(0, sep) : rest;
        string appId = sep >= 0 ? rest.Substring(sep + 1) : "";
        // 未指定 appId 的外延区播放控制命令作用于当前选定媒体源
        if (appId.Length == 0) appId = SelectedSession()?.AppId ?? "";
        action = action.Trim().ToLowerInvariant();
        if (action == "playpause") action = "toggle";
        if (action is not ("toggle" or "play" or "pause" or "next" or "prev")) return;
        bool ok = MediaProbe.Control(appId, action, out string actualAppId, out string error);
        // 诊断日志：同时记录请求目标与 GSMTC 实际命中的会话，目标不一致（例如回退到正在播放的其它源）一目了然。
        Log($"media-command: {action} app={appId} actual={actualAppId} ok={ok}" + (error.Length > 0 ? " err=" + error : ""));
        if (!ok || !string.Equals(appId, actualAppId, StringComparison.OrdinalIgnoreCase))
        {
            _statusOverride = ok
                ? _manifest.Text("media.status.applied", "Media control applied to {app}",
                    ("app", MediaProbe.FriendlyAppName(actualAppId)))
                : _manifest.Text("media.status.failed", "Media control failed: {err}",
                    ("err", error.Length > 0 ? error : _manifest.Text("media.status.unknown", "Unknown reason")));
            _statusOverrideAt = Environment.TickCount64;
        }
    }

    /// <summary>媒体源循环切换（功能区左中/右中箭头）：按 AppId 去重，到首尾回绕；0/1 个源时无效果不报错。</summary>
    private void HandleMediaCycle(string direction)
    {
        if (direction != "prev" && direction != "next") return;
        var apps = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in MediaProbe.GetSessions())
            if (!string.IsNullOrWhiteSpace(s.AppId) && seen.Add(s.AppId)) apps.Add(s.AppId);
        if (apps.Count <= 1)
        {
            Log($"media-cycle: {direction} ignored (sources={apps.Count})");
            return;
        }
        string current = SelectedSession()?.AppId ?? "";
        int idx = apps.FindIndex(a => string.Equals(a, current, StringComparison.OrdinalIgnoreCase));
        int next = idx < 0 ? 0
            : (direction == "next" ? (idx + 1) % apps.Count : (idx - 1 + apps.Count) % apps.Count);
        string target = apps[next];
        _store.SetString("selectedApp", target);
        Log($"media-cycle: {direction} {current} -> {target} (sources={apps.Count})");
        _settingsMode = false;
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
        if (percent) return PerfPresenter.Fmt(value) + "%";
        return PerfPresenter.Fmt(value) + unit;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
    }
}
