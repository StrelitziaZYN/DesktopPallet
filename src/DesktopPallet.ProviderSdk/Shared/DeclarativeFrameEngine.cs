using System.Text;
using System.Text.Json;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.ProviderProtocol;
using DesktopPallet.Host.Framework;

namespace DesktopPallet.ProviderSdk;

    /// <summary>
    /// 共享运行时声明式引擎（宿主与插件 provider 共享的唯一实现）：
    /// 单一画面模型 —— manifest.ui 就是与 WidgetFrame 同型的静态基础帧，引擎默认原样克隆后套用
    /// 实例标题与临时状态栏；插件 provider 在 <see cref="BuildFrame"/> 中按自身能力产出/改写帧。
    /// manifest.settings 由引擎统一渲染设置表单（动态选项源经 <see cref="ResolveOptionSource"/> / <see cref="GetSourceOptions"/>）。
    /// 引擎不认识任何具体业务能力，也不再有原语词汇、数据源分支或业务钩子。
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
        // 单一画面模型：manifest.ui 是静态基础帧，克隆后套用实例标题/图标与临时状态栏；
        // 需要动态内容的插件 provider 重写本方法并在克隆结果上改写 Items/Slots/TopButtons。
        var ui = _manifest.Ui;
        var frame = ui != null ? ui.Clone() : new WidgetFrame();
        frame.Title = InstanceTitle;
        frame.Icon = string.IsNullOrWhiteSpace(ui?.Icon) ? _manifest.Icon : ui!.Icon;
        if (_statusOverride.Length > 0 && Environment.TickCount64 - _statusOverrideAt <= 3000)
            frame.Status = _statusOverride;
        frame.Sequence = ++_sequence;
        return frame;
    }

    /// <summary>动画速率缺省值：rotate 默认 0.6 度/拍；其余默认 1/240 相位/拍。</summary>
    protected static double DefaultAnimSpeed(string type) => type.Trim().ToLowerInvariant() switch
    {
        "rotate" => 0.6,
        _ => 1.0 / 240.0,
    };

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

    // ---------------- 设置项的 provider 扩展点 ----------------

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
