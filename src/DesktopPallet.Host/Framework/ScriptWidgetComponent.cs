using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Interop;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// v3 脚本组件：manifest 登记描述符，逻辑运行在 ScriptHost 子进程的 QuickJS 中。
/// Core 侧只做三件事：构造权限上下文快照、转发 tick/command、解析 display-list 帧。
/// 首次 GetFrame/Invoke 时才 load 到 Host（懒加载），未使用的组件零 runtime 占用。
/// </summary>
internal sealed class ScriptWidgetComponent : IWidgetComponent
{
    private readonly WidgetDescriptor _descriptor;
    private readonly string _script;
    private readonly string _publisher;
    private readonly string _fingerprint;
    private readonly string _version;
    private readonly string _theme;
    private readonly double _dpiScale;
    private readonly int _memoryLimit;
    private readonly int _budgetMs;
    private readonly object _gate = new();
    private bool _loaded;
    private bool _disposed;
    private readonly Stopwatch _uptime = Stopwatch.StartNew();

    public string IsolationTier => "quickjs-vm";
    public string Publisher => _publisher;
    public string Fingerprint => _fingerprint;
    public string Version => _version;
    public WidgetDescriptor Descriptor => _descriptor;
    public bool SupportsCanvas => false; // v3 首批不含 Canvas

    private ScriptWidgetComponent(WidgetDescriptor descriptor, string script, string publisher,
        string fingerprint, string version, string theme, double dpiScale, int memoryLimit, int budgetMs)
    {
        _descriptor = descriptor;
        _script = script;
        _publisher = publisher;
        _fingerprint = fingerprint;
        _version = version;
        _theme = theme;
        _dpiScale = dpiScale;
        _memoryLimit = memoryLimit;
        _budgetMs = budgetMs;
    }

    public static ScriptWidgetComponent? TryCreate(WidgetPackageManifest m, string script,
        WidgetHostContext hostContext, string fingerprint, Action<string>? log = null)
    {
        try
        {
            var granted = m.Capabilities & hostContext.GrantedCapabilities;
            var descriptor = new WidgetDescriptor
            {
                Id = m.Id,
                DisplayName = string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name,
                Kind = string.IsNullOrWhiteSpace(m.Kind) ? "generic" : m.Kind,
                AbiVersion = WidgetAbi.Version,
                Capabilities = granted,
                Columns = m.Columns,
                Rows = m.Rows,
                IntervalMs = m.IntervalMs,
            }.Normalize();
            // System 能力：v3 首批授予（Core 侧只读指标）；
            // Performance：签名清单显式声明才授予（敏感能力，Core 侧节流采集系统快照）；
            // File/Network 即便声明也不授予。
            var allowed = granted & (WidgetCapability.Render | WidgetCapability.Interact
                | WidgetCapability.Timer | WidgetCapability.DesktopMetrics | WidgetCapability.Theme
                | WidgetCapability.LocalStorage | WidgetCapability.System | WidgetCapability.Performance);
            descriptor.Capabilities = allowed;

            var cmp = new ScriptWidgetComponent(descriptor, script, m.Publisher ?? "", fingerprint,
                m.Version, hostContext.Theme, hostContext.DpiScale, 16 * 1024 * 1024, 30);
            log?.Invoke($"script widget created: {descriptor.Id} caps={allowed}");
            return cmp!;
        }
        catch (Exception ex)
        {
            log?.Invoke($"script widget create failed: {ex.Message}");
            return null;
        }
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded || _disposed) return;
        var client = ScriptHostClient.Shared;
        if (client == null) throw new InvalidOperationException("script host not initialized");
        if (!client.Load(_descriptor.Id, _script, BuildContext(), _memoryLimit, _budgetMs))
            throw new InvalidOperationException("script host load failed");
        _loaded = true;
    }

    /// <summary>
    /// 构造注入脚本的只读能力上下文。敏感数据全部在 Core 侧读取，
    /// 脚本只能拿到 JSON 快照；未授予的能力不作为字段出现。
    /// </summary>
    private string BuildContext()
    {
        // 手工构造 JSON（AOT 友好，避免 object/匿名类型的源生成限制）
        var sb = new System.Text.StringBuilder(256);
        sb.Append("{\"dp\":{\"grant\":");
        AppendJsonString(sb, _descriptor.Capabilities.ToString());

        // 外框布局规范（只读）：widget 据此在 frame.Slots 中声明槽位图标与命令；Core 解析时同源校验
        sb.Append(",\"layout\":{\"slots\":[");
        for (int i = 0; i < WidgetLayoutSpec.DeclarableSlots.Length; i++)
        {
            if (i > 0) sb.Append(',');
            AppendJsonString(sb, WidgetLayoutSpec.DeclarableSlots[i]);
        }
        sb.Append("],\"icons\":[");
        for (int i = 0; i < WidgetLayoutSpec.AllowedIcons.Length; i++)
        {
            if (i > 0) sb.Append(',');
            AppendJsonString(sb, WidgetLayoutSpec.AllowedIcons[i]);
        }
        sb.Append("]}");

        if ((_descriptor.Capabilities & WidgetCapability.Theme) != 0)
        {
            sb.Append(",\"theme\":{\"current\":");
            AppendJsonString(sb, _theme);
            sb.Append(",\"dpiScale\":").Append(_dpiScale.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append('}');
        }

        if ((_descriptor.Capabilities & WidgetCapability.Performance) != 0)
        {
            // Core 侧节流采集系统级快照，注入 dp.perfData；脚本经 dp.perf.snapshot() 只读取用。
            sb.Append(",\"perfData\":").Append(SystemPerformanceProbe.Shared.TryGetSnapshot(500));
        }

        if ((_descriptor.Capabilities & WidgetCapability.System) != 0)
        {
            using var proc = Process.GetCurrentProcess();
            double cpuPercent = 0;
            try
            {
                double totalMs = proc.TotalProcessorTime.TotalMilliseconds;
                double elapsedMs = _uptime.Elapsed.TotalMilliseconds;
                if (elapsedMs > 0) cpuPercent = Math.Min(100, totalMs / (elapsedMs * Environment.ProcessorCount) * 100);
            }
            catch { }
            sb.Append(",\"sys\":{")
              .Append("\"cpuPercent\":").Append(Math.Round(cpuPercent, 1).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"logicalCores\":").Append(Environment.ProcessorCount)
              .Append(",\"managedMemMb\":").Append(Math.Round(GC.GetTotalMemory(false) / 1024.0 / 1024.0, 1).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"uptimeSec\":").Append(Environment.TickCount64 / 1000)
              .Append(",\"osVersion\":");
            AppendJsonString(sb, Environment.OSVersion.VersionString);
            sb.Append('}');
        }

        if ((_descriptor.Capabilities & WidgetCapability.DesktopMetrics) != 0)
        {
            sb.Append(",\"metrics\":{\"dpiScale\":")
              .Append(_dpiScale.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append('}');
        }

        sb.Append("}}");
        return sb.ToString();
    }

    private static void AppendJsonString(System.Text.StringBuilder sb, string value)
    {
        sb.Append('"');
        foreach (char c in value)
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

    public WidgetFrame GetFrame()
    {
        lock (_gate)
        {
            if (_disposed) return new WidgetFrame { Title = _descriptor.DisplayName };
            try
            {
                EnsureLoadedLocked();
                var client = ScriptHostClient.Shared!;
                string? json = client.Tick(_descriptor.Id, BuildContext());
                if (string.IsNullOrEmpty(json))
                    return new WidgetFrame { Title = _descriptor.DisplayName, Status = "script error" };
                var frame = JsonSerializer.Deserialize(json, WidgetJsonContext.Default.WidgetFrame);
                return frame ?? new WidgetFrame { Title = _descriptor.DisplayName };
            }
            catch (Exception ex)
            {
                return new WidgetFrame { Title = _descriptor.DisplayName, Status = ex.Message };
            }
        }
    }

    public WidgetResult Invoke(WidgetCommand command)
    {
        lock (_gate)
        {
            if (_disposed || (_descriptor.Capabilities & WidgetCapability.Interact) == 0)
                return new WidgetResult { Handled = false };
            try
            {
                EnsureLoadedLocked();
                var json = ScriptHostClient.Shared!.Command(_descriptor.Id, command.Id, BuildContext());
                if (string.IsNullOrEmpty(json)) return new WidgetResult { Handled = true };
                var result = JsonSerializer.Deserialize(json, WidgetJsonContext.Default.WidgetResult);
                return result ?? new WidgetResult { Handled = true };
            }
            catch (Exception ex)
            {
                return new WidgetResult { Handled = false, Message = ex.Message };
            }
        }
    }

    public bool UpdateConfig(string configJson) => true; // 配置热更新由 Core 重建组件；脚本无需额外处理

    public CanvasRenderResult? RenderCanvas(int width, int height, double dpiScale, string theme, long sequence) => null;

    public void StopWorker()
    {
        lock (_gate)
        {
            if (!_loaded) return;
            ScriptHostClient.Shared?.Unload(_descriptor.Id);
            _loaded = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_gate)
        {
            _disposed = true;
            if (_loaded) ScriptHostClient.Shared?.Unload(_descriptor.Id);
            _loaded = false;
        }
    }
}
