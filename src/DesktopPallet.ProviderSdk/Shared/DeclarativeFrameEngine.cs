using System.Text;
using System.Text.Json;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.ProviderProtocol;
using DesktopPallet.Host.Framework;

namespace DesktopPallet.ProviderSdk;

    /// <summary>
    /// 通用声明式帧引擎（宿主与插件 provider 共享的唯一实现）：
    /// manifest.ui 声明内容原语（条目网格/媒体/按钮/数值/进度/文本），编译为 display-list 帧；
    /// manifest.settings 由引擎统一渲染设置表单。纯声明式引擎，不认识任何具体业务能力。
    ///
    /// 业务词汇一律经「泛型钩子」注入，引擎自身只保留中性语义（方案 A §4 项 5）：
    ///   - items(source) → <see cref="AppendItemsSource"/> 可重写；
    ///   - 动态选项源（如 optionsSource）→ <see cref="ResolveOptionSource"/> / <see cref="GetSourceOptions"/>；
    ///   - 动态图标（如播放/暂停切换）→ <see cref="ResolveDynamicIcon"/> 的通用别名表（PlayAlias/PauseAlias）；
    ///   - 多源槽位（left/right）→ <see cref="Devices"/> 列表非空即下发。
    /// </summary>
public class DeclarativeFrameEngine : IWidgetProvider, IWidgetCommandProvider, IDisposable
{
    private const int ScopeEntryLimit = 2000;

    protected readonly WidgetPackageManifest _manifest;
    protected readonly WidgetDescriptor _descriptor;
    protected readonly WidgetInstanceConfig? _instance;
    private readonly string _version;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    protected readonly InstanceStore _store;
    private bool _settingsMode;
    private bool _disposed;
    private long _sequence;
    protected int _hiddenSkipped;
    private string _statusOverride = "";
    private long _statusOverrideAt;
    /// <summary>宿主实时下发的托盘网格尺寸（resize 后更新；0 = 未下发，回退创建时配置）。</summary>
    protected int _liveCols;
    protected int _liveRows;

    /// <summary>插件 provider 声明需要转发的舞台级效果（pickFolder / shell.open）。</summary>
    public event Action<ProviderEffect>? EffectRequested;

    /// <summary>provider 日志回调（与 IProviderEvents.Log 对接）。</summary>
    public event Action<string>? Log;

    /// <summary>向宿主管道输出一天日志（子类使用）。</summary>
    protected void EmitLog(string message)
    {
        _log?.Invoke(message);
        Log?.Invoke(message);
    }

    /// <summary>向宿主舞台发起一个舞台级效果（子类使用）。</summary>
    protected void EmitEffect(ProviderEffect effect) => EffectRequested?.Invoke(effect);

    public virtual string Kind => "declarative";

    public string Version => _version;
    public WidgetDescriptor Descriptor => _descriptor;
    public string InstanceId => _instance?.InstanceId ?? "";
    public WidgetPackageManifest Manifest => _manifest;

    /// <summary>宿主下发实时网格尺寸：resize/重建后更新，组件自适应布局按此判定。</summary>
    public void SetGridSize(int columns, int rows)
    {
        if (columns > 0) _liveCols = columns;
        if (rows > 0) _liveRows = rows;
    }

    public DeclarativeFrameEngine(WidgetPackageManifest manifest, WidgetInstanceConfig? instance,
        Action<string>? log = null, WidgetDescriptor? descriptor = null)
    {
        _manifest = manifest;
        _instance = instance;
        _version = manifest.Version;
        _log = log;
        _descriptor = (descriptor ?? new WidgetDescriptor
        {
            Id = manifest.Id,
            DisplayName = string.IsNullOrWhiteSpace(manifest.Name) ? manifest.Id : manifest.Name,
            Kind = string.IsNullOrWhiteSpace(manifest.Kind) ? "generic" : manifest.Kind,
            AbiVersion = WidgetAbi.Version,
            Capabilities = manifest.Capabilities,
            Columns = manifest.Columns,
            Rows = manifest.Rows,
            IntervalMs = manifest.IntervalMs,
        }).Normalize();
        string? storePath = null;
        if (instance != null && instance.InstanceId.Length > 0)
            storePath = ConfigPaths.WidgetConfigFile(_descriptor.Id, instance.InstanceId);
        _store = new InstanceStore(storePath, log);
    }

    public string GetConfig() => _store.ToJsonObjectText();

    // ---------------- 帧构建 ----------------

    /// <summary>IWidgetProvider 契约入口：宿主/管道每帧传入的舞台上下文只用于刷新网格与主题。</summary>
    public WidgetFrame GetFrame(ProviderContext ctx)
    {
        SetGridSize(ctx.Columns, ctx.Rows);
        return GetFrame();
    }

    /// <summary>IWidgetProvider 契约入口：字符串命令转交命令分发。</summary>
    public virtual WidgetResult Invoke(string command) => Invoke(new WidgetCommand { Id = command ?? "" });

    /// <summary>IWidgetProvider 契约入口：定时节拍（默认无周期工作）。</summary>
    public virtual void OnTick() { }

    /// <summary>宿主下发的实例配置变更（JSON 字符串）；默认忽略，provider 可覆盖。</summary>
    public virtual bool UpdateConfig(string configJson) => true;

    public virtual WidgetFrame GetFrame()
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
    /// <summary>设置状态栏临时文案（如媒体控制结果），供 provider 子类在命令后展示。</summary>
    protected void SetStatusOverride(string text)
    {
        _statusOverride = text ?? "";
        _statusOverrideAt = Environment.TickCount64;
    }

    protected string InstanceTitle => _instance != null && !string.IsNullOrWhiteSpace(_instance.DisplayName)
        ? _instance.DisplayName
        : DefaultTitle;

    protected virtual WidgetFrame BuildFrame()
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

        _hiddenSkipped = 0;
        foreach (var p in ui.Primitives)
        {
            if (p == null) continue;
            AppendPrimitive(frame.Items, p);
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
            // 左右槽位仅在存在多个「多源项」时下发（归属插件 zones 声明；槽位不下发即不绘制、不命中）。
            // 多源项以 <see cref="GetSourceOptions"/> 的列表为准（媒体会话 / 便签列表 等均由插件提供）。
            if ((slot == "left" || slot == "right") && !HasMultiOption()) continue;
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

    /// <summary>
    /// 动态图标（通用别名表，框架中立）：
    /// playpause 为「播放/暂停」双向别名，按 <see cref="ResolveDynamicIcon"/> 的通用状态返回
    /// 对应图标（播放中 → PauseAlias，否则 PlayAlias）。引擎不认识任何插件语义。
    /// </summary>
    private string ResolveZoneIcon(string icon)
    {
        string resolved = ResolveDynamicIcon(icon ?? "");
        return string.IsNullOrEmpty(resolved) ? icon ?? "" : resolved;
    }

    /// <summary>
    /// 动态图标解析（框架中立，可重写）：
    /// 通用别名 playpause → 由宿主/插件按 <see cref="IsRunning"/> 状态解析为 PlayAlias / PauseAlias。
    /// 返回 null 或空串表示按原图标原样下发。
    /// </summary>
    protected virtual string ResolveDynamicIcon(string icon)
    {
        if (string.Equals(icon, "playpause", StringComparison.OrdinalIgnoreCase))
            return IsRunning() ? PauseAlias : PlayAlias;
        return "";
    }

    /// <summary>动态图标别名：播放中 / 停止时分别使用的图标（可由插件覆盖）。</summary>
    protected virtual string PlayAlias => "play";
    protected virtual string PauseAlias => "pause";

    /// <summary>当前是否处于「运行中」状态（用于动态图标，默认 false）。</summary>
    protected virtual bool IsRunning() => false;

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
    protected static double DefaultAnimSpeed(string type) => type.Trim().ToLowerInvariant() switch
    {
        "rotate" => 0.6,
        _ => 1.0 / 240.0,
    };

    protected static void ApplyStaticLayout(WidgetFrameItem item, WidgetDeclarativeItem it)
    {
        // 内联条目仅覆盖其显式声明的字段；未声明的维度继承原语级声明
        if (it.SpanCols.HasValue) item.SpanCols = it.SpanCols.Value;
        if (it.SpanRows.HasValue) item.SpanRows = it.SpanRows.Value;
        if (!string.IsNullOrWhiteSpace(it.CellAnchor)) item.CellAnchor = it.CellAnchor;
    }

    private void AppendPrimitive(List<WidgetFrameItem> items, WidgetPrimitiveDef p)
    {
        string type = (p.Type ?? "").Trim().ToLowerInvariant();
        int start = items.Count;
        switch (type)
        {
            case "items":
                AppendItemsSource(items, p);
                break;
            case "media":
            case "media-control":
                // 复合/业务原语统一经插件钩子产出；引擎自身不认识其语义。
                if (!AppendPluginPrimitive(items, p)) break;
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
            case "progress":
            {
                // 数值/进度原语：优先由插件 provider 提供数据源，否则回退实例存储键值。
                bool has = TryGetNumericField(p, out double v);
                string sub = has ? FormatNumericValue(v, p) : "--";
                items.Add(new WidgetFrameItem
                {
                    Text = string.IsNullOrWhiteSpace(p.Text) ? (p.Field ?? "") : p.Text,
                    SubText = sub,
                    Icon = p.Icon ?? "",
                    Value = type == "progress" && has ? NormalizeProgress(v, p) : -1,
                    Tooltip = p.Tooltip ?? "",
                });
                break;
            }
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

    protected virtual void AppendItemsSource(List<WidgetFrameItem> items, WidgetPrimitiveDef p)
    {
        string src = (p.Source ?? "").Trim().ToLowerInvariant();
        switch (src)
        {
            case "fs":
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
            case "sourced":
            case "perf": // 兼容别名（v2.x 旧清单）：与 sourced 等价，语义由插件钩子决定。
                // 通用「外部数据源」原语：具体数据源与条目投影全部由插件钩子提供（引擎不认识任何指标语义）。
                AppendSourcedPrimitive(items, p);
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

    protected WidgetSettingField? FindField(string key)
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
    private static WidgetDialogSpec? FindSettingsDialog(WidgetPackageManifest m)
    {
        if (m.Dialogs == null) return null;
        foreach (var d in m.Dialogs)
            if (d != null && string.Equals(d.Id, "settings", StringComparison.OrdinalIgnoreCase))
                return d;
        return null;
    }

    private static List<WidgetSettingField> OrderFieldsByDialog(
        List<WidgetSettingField> fields, WidgetDialogSpec dlg)
    {
        var result = new List<WidgetSettingField>(fields.Count);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in dlg.Elements)
        {
            if (string.IsNullOrWhiteSpace(e.Key)) continue;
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
        var dlg = FindSettingsDialog(_manifest);
        var frame = new WidgetFrame
        {
            Title = _manifest.Text("settings.title", "{name} · Settings", ("name", InstanceTitle)),
            Icon = "settings",
            Status = !string.IsNullOrEmpty(dlg?.Status)
                ? dlg!.Status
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
                    // 常驻单位字段：选项值保持纯数值，单位由字段声明单独给出，宿主把两个字段拼接显示。
                    string valueSuffix = (f.ValueSuffix ?? "").Trim();
                    frame.Items.Add(new WidgetFrameItem
                    {
                        Text = string.IsNullOrWhiteSpace(f.Label) ? f.Key : f.Label,
                        SubText = current.Length > 0 ? current : _manifest.Text("settings.unselected", "Not selected"),
                        ValueSuffix = valueSuffix,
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
                    bool all = IsAllSelected(f);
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
                    // 动态选项源（框架中立）：由插件按 optionsSource 提供候选项；未声明的按静态 options 展开。
                    var sourceOptions = ResolveOptionSource(f);
                    if (sourceOptions != null)
                    {
                        if (sourceOptions.Count == 0)
                        {
                            frame.Items.Add(new WidgetFrameItem
                            {
                                Text = _manifest.Text("settings.noOptions", "No options"),
                                SubText = _manifest.Text("settings.noOptionsSub", "Nothing to select yet"),
                                Tooltip = _manifest.Text("settings.noOptionsTip", "No options from source"),
                            });
                        }
                        else
                        {
                            foreach (var (optionKey, optionName) in sourceOptions)
                            {
                                bool on = IsOptionSelected(f, optionKey);
                                frame.Items.Add(new WidgetFrameItem
                                {
                                    Text = optionName,
                                    SubText = _manifest.Text(on ? "settings.show" : "settings.hide", on ? "Show" : "Hide"),
                                    Icon = on ? "media" : "pause",
                                    CommandId = "setting:multi:" + f.Key + ":" + optionKey,
                                    Tooltip = optionKey + " · " + _manifest.Text("settings.itemHint", "Click to toggle show / hide"),
                                });
                            }
                        }
                    }
                    else
                    {
                        foreach (var option in f.Options)
                        {
                            bool on = IsOptionSelected(f, option);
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
                case "sourceditems":
                case "perfitems": // 兼容别名（v2.x 旧清单）
                    AppendSourcedItemsSettings(frame, f);
                    break;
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

    /// <summary>multiSelect 当前是否处于「全选」状态（框架中立）。</summary>
    protected bool IsAllSelected(WidgetSettingField field)
    {
        var raw = _store.GetRaw(field.Key);
        if (raw == null) return true; // 默认：全部显示
        var list = _store.GetStringList(field.Key);
        if (list.Count == 0) return false;
        if (list.Contains("*")) return true;
        // 动态选项源：显式列表覆盖了当前全部候选项也视为全部。
        var sourceOptions = ResolveOptionSource(field);
        if (sourceOptions != null)
        {
            if (sourceOptions.Count == 0) return false;
            foreach (var (key, _) in sourceOptions)
                if (!list.Contains(key)) return false;
            return true;
        }
        return field.Options.Count > 0 && field.Options.All(o => list.Contains(o));
    }

    /// <summary>multiSelect 候选项是否处于「选中可见」状态（框架中立）。</summary>
    protected bool IsOptionSelected(WidgetSettingField field, string value)
    {
        var raw = _store.GetRaw(field.Key);
        if (raw == null) return true; // 默认全部显示
        var list = _store.GetStringList(field.Key);
        if (list.Count == 0) return false;
        if (list.Contains("*")) return true;
        return list.Contains(value);
    }

    private void ToggleAll(WidgetSettingField field)
    {
        bool all = IsAllSelected(field);
        _store.SetRaw(field.Key, all ? "[]" : "[\"*\"]");
    }

    private void ToggleOption(WidgetSettingField field, string value)
    {
        var list = _store.GetStringList(field.Key);
        var raw = _store.GetRaw(field.Key);
        if (raw == null || list.Contains("*"))
        {
            // 首次切换 / 由「全部显示」转为显式列表：以当前候选项全集为起点。
            list = new List<string>();
            var sourceOptions = ResolveOptionSource(field);
            if (sourceOptions != null)
            {
                foreach (var (key, _) in sourceOptions) list.Add(key);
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

    /// <summary>
    /// 解析设置项的动态选项源（框架中立，可重写）：
    /// 返回 null 表示该字段未声明 optionsSource 或引擎不认识的源（按静态 options 处理）；
    /// 返回 (key, 显示名) 列表表示由插件提供的候选项（可为空列表 = 当前无候选项）。
    /// 默认实现识别通用源名 <see cref="GetSourceOptions"/>；插件可通过重写 <see cref="GetSourceOptions"/>
    /// 提供自有数据源，或在 manifest 中声明 optionsSource。
    /// </summary>
    protected virtual List<(string Key, string Name)>? ResolveOptionSource(WidgetSettingField field)
    {
        string src = (field.OptionsSource ?? "").Trim();
        if (src.Length == 0) return null;
        return GetSourceOptions(src);
    }

    /// <summary>按选项源名返回候选项（key, 显示名）；默认无数据源，插件按需重写。</summary>
    protected virtual List<(string Key, string Name)> GetSourceOptions(string sourceName) => new();

    /// <summary>当前是否存在多个「多源项」——left/right 外延槽位据此决定是否下发。</summary>
    protected virtual bool HasMultiOption() => GetSourceOptions("").Count > 1;

    // ---------------- 命令 ----------------

    public virtual WidgetResult Invoke(WidgetCommand command)
    {
        string id = command?.Id ?? "";
        if (_disposed || id.Length == 0) return new WidgetResult { Handled = false };
        lock (_gate)
        {
            if (id == "settings")
            {
                _settingsMode = true;
                return new WidgetResult { Handled = true };
            }
            if (id == "back") { _settingsMode = false; return new WidgetResult { Handled = true }; }
            if (id.StartsWith("setting:pick:", StringComparison.Ordinal))
            {
                // folder 类型设置项：交由宿主弹出更改路径对话框（选中后写回实例配置并重载）。
                try { EffectRequested?.Invoke(new ProviderEffect { Type = "pickFolder" }); }
                catch (Exception ex) { WriteLog("pick-folder-fail: " + ex.Message); }
                return new WidgetResult { Handled = true };
            }
            if (id.StartsWith("setting:", StringComparison.Ordinal))
            {
                if (!HandlePluginSettingCommand(id)) HandleSettingCommand(id);
                return new WidgetResult { Handled = true };
            }
            if (id.StartsWith(WidgetSpecLinter.ShellOpenPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string target = id.Substring(WidgetSpecLinter.ShellOpenPrefix.Length).Trim();
                if (WidgetSpecLinter.IsAllowedShellOpenTarget(target))
                {
                    try
                    {
                        EffectRequested?.Invoke(new ProviderEffect
                        {
                            Type = "shell.open",
                            Ref = target,
                        });
                    }
                    catch (Exception ex) { WriteLog("shell-open-effect-fail: " + ex.Message); }
                }
                else WriteLog($"shell-open-rejected: {target}");
                return new WidgetResult { Handled = true };
            }
            if (id == "pickFolder" || id == "shell.pickFolder")
            {
                try { EffectRequested?.Invoke(new ProviderEffect { Type = "pickFolder" }); }
                catch (Exception ex) { WriteLog("pick-folder-fail: " + ex.Message); }
                return new WidgetResult { Handled = true };
            }
        }
        // EV-19：未知命令不再静默落空，记录 widget-invoke 日志并明确返回未处理。
        WriteLog($"widget-invoke-unknown: {InstanceId} command={id}");
        return new WidgetResult { Handled = false };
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
            if (f != null) ToggleOption(f, value);
            return;
        }
    }

    private void WriteLog(string message) => EmitLog(message);

    // ---------------- 小工具 ----------------

    private static double NormalizeProgress(double value, WidgetPrimitiveDef p)
    {
        if (value < 0) return 0;
        string field = p.Field ?? "";
        bool percent = string.Equals(p.Unit, "%", StringComparison.Ordinal)
            || field.EndsWith("Percent", StringComparison.OrdinalIgnoreCase)
            || field.Contains("percent", StringComparison.OrdinalIgnoreCase);
        return Math.Clamp(percent ? value / 100.0 : value, 0, 1);
    }


    // ---------------- provider 扩展点（通用声明式引擎不认识的业务原语） ----------------

    /// <summary>处理插件专属原语（media / media-control 等）；返回 false 表示本引擎无此原语。</summary>
    protected virtual bool AppendPluginPrimitive(List<WidgetFrameItem> items, WidgetPrimitiveDef p) => false;

    /// <summary>数值/进度原语的数据源（默认从实例存储读取）；插件 provider 可覆盖为自有数据源。</summary>
    protected virtual bool TryGetNumericField(WidgetPrimitiveDef p, out double value)
    {
        value = 0;
        string raw = _store.GetString(p.Field ?? "", "");
        return double.TryParse(raw, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    protected virtual string FormatNumericValue(double value, WidgetPrimitiveDef p)
        => value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + (p.Unit ?? "");

    /// <summary>
    /// 通用「外部数据源」原语（items.source = sourced）的条目投影；插件 provider 覆盖提供自有数据。
    /// 引擎不保留任何具体指标语义。
    /// </summary>
    protected virtual void AppendSourcedPrimitive(List<WidgetFrameItem> items, WidgetPrimitiveDef p) { }

    /// <summary>sourcedItems 类型设置项的逐项显隐 + 排序；插件 provider 覆盖提供条目列表。</summary>
    protected virtual void AppendSourcedItemsSettings(WidgetFrame frame, WidgetSettingField f) { }

    /// <summary>插件 provider 专属 setting:* 命令；返回 true 表示已处理。</summary>
    protected virtual bool HandlePluginSettingCommand(string id) => false;

    /// <summary>随帧回传给宿主的二进制附件（如内存封面）；默认无。</summary>
    public virtual void CollectAttachments(List<ProviderAttachment> outAttachments) { }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
    }
}
