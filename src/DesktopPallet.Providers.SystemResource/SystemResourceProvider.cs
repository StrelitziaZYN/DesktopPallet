using System.Text.Json;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.Providers.SystemResource;

/// <summary>
/// 系统资源插件自带 provider（EV-18）：底层性能采集与指标投影全部在本进程内，
/// 通用声明式引擎来自 ProviderSdk（与宿主共用的唯一实现），本类只负责性能数据源。
/// manifest 交互面与既有 sample.system-resource 完全一致。
/// </summary>
internal sealed class SystemResourceProvider : DeclarativeFrameEngine, IWidgetProvider, IProviderEvents
{
    private readonly Dictionary<string, string> _perfTooltips = new(StringComparer.Ordinal);

    public override string Kind => "native";

    public SystemResourceProvider(ProviderRequest init)
        : base(ParseManifest(init), ParseInstance(init), null)
    {
        WriteLog($"provider started: {Descriptor.Id} instance={InstanceId}");
    }

    private static WidgetPackageManifest ParseManifest(ProviderRequest init)
        => JsonSerializer.Deserialize(init.Manifest, PackageJsonContext.Default.WidgetPackageManifest)
           ?? throw new InvalidOperationException("invalid manifest");

    private static WidgetInstanceConfig? ParseInstance(ProviderRequest init)
        => string.IsNullOrWhiteSpace(init.Instance)
            ? null : JsonSerializer.Deserialize(init.Instance, SdkJsonContext.Default.WidgetInstanceConfig);

    public override void OnTick() { }

    // ---------------- 性能数据源（provider 自有能力） ----------------

    protected override bool TryGetNumericField(WidgetPrimitiveDef p, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(p.Field)) return base.TryGetNumericField(p, out value);
        using var doc = JsonDocument.Parse(SystemPerformanceProbe.Shared.TryGetSnapshot(500));
        if (!TryGetPerfValue(doc.RootElement, p.Field, out value)) return false;
        return true;
    }

    protected override string FormatNumericValue(double value, WidgetPrimitiveDef p) => FormatPerfValue(value, p);

    protected override void AppendPerfPrimitive(List<WidgetFrameItem> items, WidgetPrimitiveDef p)
    {
        using var doc = JsonDocument.Parse(SystemPerformanceProbe.Shared.TryGetSnapshot(500));
        var raw = new List<WidgetFrameItem>();
        PerfPresenter.BuildItems(raw, doc.RootElement, Manifest);
        _perfTooltips.Clear();
        foreach (var it in raw)
        {
            if (!string.IsNullOrEmpty(it.CommandId)) _perfTooltips[it.CommandId] = it.Tooltip;
            items.Add(it);
        }
    }

    protected override void AppendPerfItemsSettings(WidgetFrame frame, WidgetSettingField f)
    {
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
                SubText = Manifest.Text(on ? "settings.shown" : "settings.hidden", on ? "Shown" : "Hidden"),
                Icon = it.Icon,
                CommandId = "setting:perf-toggle:" + id,
                Tooltip = Manifest.Text(on ? "settings.clickHide" : "settings.clickShow",
                    on ? "Click to hide" : "Click to show") + " · " + Manifest.Text("settings.dragSort", "Drag to sort"),
            });
        }
    }

    private List<WidgetFrameItem> BuildPerfRawItems()
    {
        var raw = new List<WidgetFrameItem>();
        using var perfDoc = JsonDocument.Parse(SystemPerformanceProbe.Shared.TryGetSnapshot(500));
        PerfPresenter.BuildItems(raw, perfDoc.RootElement, Manifest);
        return raw;
    }

    private WidgetSettingField? FindPerfItemsField()
    {
        var fields = Manifest.Settings?.Fields;
        if (fields == null) return null;
        foreach (var f in fields)
            if (f != null && string.Equals((f.Type ?? "").Trim(), "perfItems", StringComparison.OrdinalIgnoreCase))
                return f;
        return null;
    }

    private List<WidgetFrameItem> OrderPerfItems(List<WidgetFrameItem> raw, string orderKey)
    {
        if (string.IsNullOrWhiteSpace(orderKey)) return raw;
        var order = MergePerfOrder(raw, orderKey);
        var map = new Dictionary<string, WidgetFrameItem>(StringComparer.Ordinal);
        foreach (var it in raw)
            if (!string.IsNullOrEmpty(it.CommandId)) map[it.CommandId] = it;
        var result = new List<WidgetFrameItem>(raw.Count);
        foreach (var id in order)
            if (map.Remove(id, out var it)) result.Add(it);
        foreach (var it in raw)
            if (string.IsNullOrEmpty(it.CommandId) || map.ContainsKey(it.CommandId)) result.Add(it);
        return result;
    }

    private List<string> MergePerfOrder(List<WidgetFrameItem> raw, string orderKey)
    {
        var stored = _store.GetStringList(orderKey);
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var it in raw) if (!string.IsNullOrEmpty(it.CommandId)) known.Add(it.CommandId);
        var result = new List<string>(raw.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in stored)
            if (known.Contains(id) && seen.Add(id)) result.Add(id);
        foreach (var it in raw)
            if (!string.IsNullOrEmpty(it.CommandId) && seen.Add(it.CommandId)) result.Add(it.CommandId);
        return result;
    }

    private Dictionary<string, bool> ReadEnabledMap(string key)
    {
        var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var raw = _store.GetString(key, "");
        if (string.IsNullOrWhiteSpace(raw)) return map;
        foreach (var pair in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int sep = pair.IndexOf('=');
            if (sep <= 0) continue;
            map[pair[..sep]] = string.Equals(pair[(sep + 1)..], "1", StringComparison.Ordinal);
        }
        return map;
    }

    private void WriteEnabledMap(string key, Dictionary<string, bool> map)
    {
        var items = new List<string>(map.Count);
        foreach (var kv in map) items.Add(kv.Key + "=" + (kv.Value ? "1" : "0"));
        _store.SetString(key, string.Join(',', items));
    }

    // ---------------- 命令（性能专属部分；其余交回基类） ----------------

    public override WidgetResult Invoke(WidgetCommand command)
    {
        string id = command?.Id ?? "";
        if (id.StartsWith("reorder:", StringComparison.Ordinal))
        {
            HandlePerfReorder(id);
            return new WidgetResult { Handled = true };
        }
        if (_perfTooltips.TryGetValue(id, out string? tip))
        {
            SetStatusOverride(tip);
            return new WidgetResult { Handled = true };
        }
        return base.Invoke(command ?? new WidgetCommand());
    }

    protected override bool HandlePluginSettingCommand(string id)
    {
        if (!id.StartsWith("setting:perf-toggle:", StringComparison.Ordinal)) return false;
        string metricId = id.Substring("setting:perf-toggle:".Length);
        var pf = FindPerfItemsField();
        if (pf == null || string.IsNullOrWhiteSpace(pf.EnabledField)) return true;
        var map = ReadEnabledMap(pf.EnabledField);
        bool on = !(map.TryGetValue(metricId, out bool v) && !v);
        map[metricId] = !on;
        WriteEnabledMap(pf.EnabledField, map);
        return true;
    }

    /// <summary>perfItems 设置页拖拽排序：reorder:&lt;from&gt;:&lt;to&gt; 作用于合并后的完整指标顺序并写回 orderField。</summary>
    private void HandlePerfReorder(string id)
    {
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

    private void WriteLog(string message) => EmitLog(message);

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

    private static string FormatPerfValue(double value, WidgetPrimitiveDef p)
    {
        string unit = p.Unit ?? "";
        bool percent = unit == "%" || p.Field.EndsWith("Percent", StringComparison.OrdinalIgnoreCase)
            || p.Field.Contains("percent", StringComparison.OrdinalIgnoreCase);
        if (percent) return PerfPresenter.Fmt(value) + "%";
        return PerfPresenter.Fmt(value) + unit;
    }
}
