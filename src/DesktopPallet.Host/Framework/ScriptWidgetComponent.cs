using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Framework;

/// <summary>脚本通过 dp.shell 排队的动作（Core 校验能力位/手势/作用域后执行）。</summary>
internal sealed class WidgetEffect
{
    public string InstanceId { get; init; } = "";
    public string Type { get; init; } = "";
    public string Ref { get; init; } = "";
}

/// <summary>一个 Widget 实例（对应 config.json 中一条 WidgetConfig）的构造参数。</summary>
internal sealed class WidgetInstanceConfig
{
    public string InstanceId { get; init; } = "";
    public string FolderPath { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public int Columns { get; init; } = WidgetLimits.DefaultColumns;
    public int Rows { get; init; } = WidgetLimits.DefaultRows;
}

/// <summary>
/// v3 脚本组件实例：manifest 登记描述符，逻辑运行在 ScriptHost 子进程的 QuickJS 中。
/// 每个 WidgetConfig 实例拥有独立的 ScriptWidgetComponent（独立 Host runtime、独立作用域、独立存储文件）；
/// 注册表里的模板组件（instanceId 为空）仅用于诊断/组件管理。
/// Core 侧负责：构造能力上下文快照（dp.storeData / dp.fsData / dp.perfData / dp.sys）、
/// 转发 tick/command、解析 display-list 帧、原子落盘 store 补丁、校验并执行 shell 动作。
/// </summary>
internal sealed class ScriptWidgetComponent : IWidgetComponent
{
    private const int StoreKeyLimit = 64;
    private const int StoreValueLimitBytes = 8 * 1024;
    private const int StoreTotalLimitBytes = 32 * 1024;
    private const int ScopeEntryLimit = 2000;

    private readonly WidgetDescriptor _descriptor;
    private readonly string _script;
    private readonly string _version;
    private readonly string _theme;
    private readonly double _dpiScale;
    private readonly int _memoryLimit;
    private readonly int _budgetMs;
    private readonly WidgetInstanceConfig? _instance;
    private readonly string _runtimeId;
    private readonly string? _storePath;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private bool _loaded;
    private bool _disposed;
    private long _memoryBytes;
    private readonly Stopwatch _uptime = Stopwatch.StartNew();
    private Dictionary<string, string> _storeData = new(StringComparer.Ordinal);

    public string IsolationTier => "quickjs-vm";
    public string Version => _version;
    /// <summary>该实例脚本 runtime 最近一次上报的内存占用（字节）；未加载/已卸载为 0。</summary>
    public long MemoryBytes => Volatile.Read(ref _memoryBytes);
    public WidgetDescriptor Descriptor => _descriptor;
    public bool SupportsCanvas => false; // v3 首批不含 Canvas
    public string InstanceId => _instance?.InstanceId ?? "";
    public WidgetCapability Capabilities => _descriptor.Capabilities;

    /// <summary>需要由宿主 UI 处理的效果（当前仅 pickFolder：弹文件夹选择/更改路径对话框）。</summary>
    public event Action<WidgetEffect>? EffectRequested;

    private ScriptWidgetComponent(WidgetDescriptor descriptor, string script, string version,
        string theme, double dpiScale, int memoryLimit, int budgetMs,
        WidgetInstanceConfig? instance, Action<string>? log)
    {
        _descriptor = descriptor;
        _script = script;
        _version = version;
        _theme = theme;
        _dpiScale = dpiScale;
        _memoryLimit = memoryLimit;
        _budgetMs = budgetMs;
        _instance = instance;
        _log = log;
        _runtimeId = instance != null && instance.InstanceId.Length > 0
            ? instance.InstanceId
            : "template:" + descriptor.Id;
        if (instance != null && instance.InstanceId.Length > 0
            && (descriptor.Capabilities & WidgetCapability.LocalStorage) != 0)
        {
            _storePath = ConfigPaths.WidgetConfigFile(descriptor.Id, instance.InstanceId);
        }
    }

    /// <summary>模板组件（诊断 / 组件管理使用；无实例作用域，不落盘）。</summary>
    public static ScriptWidgetComponent? TryCreate(WidgetPackageManifest m, string script,
        WidgetHostContext hostContext, Action<string>? log = null)
        => Create(m, script, hostContext, null, log);

    /// <summary>为 config.json 中一个实例创建独立组件（独立 runtime/作用域/存储文件）。</summary>
    public static ScriptWidgetComponent? TryCreateInstance(WidgetPackageManifest m, string script,
        WidgetHostContext hostContext, WidgetInstanceConfig instance, Action<string>? log = null)
        => Create(m, script, hostContext, instance, log);

    private static ScriptWidgetComponent? Create(WidgetPackageManifest m, string script,
        WidgetHostContext hostContext, WidgetInstanceConfig? instance, Action<string>? log)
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
            // 基础能力默认授予（仍须 manifest 显式声明）；File/Shell/FileOps 为敏感能力，仅当 manifest 显式声明才授予；
            // Network 仍不授予。
            var allowed = granted & (WidgetCapability.Render | WidgetCapability.Interact
                | WidgetCapability.Timer | WidgetCapability.DesktopMetrics | WidgetCapability.Theme
                | WidgetCapability.LocalStorage | WidgetCapability.System | WidgetCapability.Performance
                | WidgetCapability.File | WidgetCapability.Shell | WidgetCapability.FileOps
                | WidgetCapability.Media);
            descriptor.Capabilities = allowed;

            var cmp = new ScriptWidgetComponent(descriptor, script, m.Version,
                hostContext.Theme, hostContext.DpiScale, 16 * 1024 * 1024, 30, instance, log);
            log?.Invoke($"script widget created: {descriptor.Id} instance={cmp.InstanceId} caps={allowed}");
            if ((allowed & (WidgetCapability.File | WidgetCapability.Shell | WidgetCapability.FileOps)) != 0)
            {
                log?.Invoke($"[audit] capability-grant widget={descriptor.Id} instance={cmp.InstanceId} " +
                    $"file={(allowed & WidgetCapability.File) != 0} shell={(allowed & WidgetCapability.Shell) != 0} fileOps={(allowed & WidgetCapability.FileOps) != 0}");
            }
            return cmp;
        }
        catch (Exception ex)
        {
            log?.Invoke($"script widget create failed: {ex.Message}");
            return null;
        }
    }

    private void Audit(string evt, string detail) =>
        _log?.Invoke($"[audit] {evt} widget={_descriptor.Id} instance={(InstanceId.Length > 0 ? InstanceId : "-")} {detail}");

    private void EnsureLoadedLocked()
    {
        if (_loaded || _disposed) return;
        var client = ScriptHostClient.Shared;
        if (client == null) throw new InvalidOperationException("script host not initialized");
        LoadStoreLocked();
        if (!client.Load(_runtimeId, _script, BuildContext(), BuildEnv(), _memoryLimit, _budgetMs))
            throw new InvalidOperationException("script host load failed");
        _loaded = true;
    }

    // ---------------- 实例存储（每实例一份 JSON，保存于 widgets\config\<widgetId>\<instanceId>.json） ----------------

    private void LoadStoreLocked()
    {
        _storeData = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_storePath == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
            if (!File.Exists(_storePath))
            {
                ConfigStore.WriteAtomic(_storePath, "{\"schemaVersion\":1}");
                return;
            }
            var json = File.ReadAllText(_storePath);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == "schemaVersion") continue;
                _storeData[prop.Name] = prop.Value.GetRawText();
            }
        }
        catch (Exception ex)
        {
            Audit("store-load-fail", $"path={_storePath} error={ex.Message}");
        }
    }

    private string BuildStoreDataJson()
    {
        var sb = new StringBuilder(128);
        sb.Append('{');
        bool first = true;
        foreach (var kv in _storeData)
        {
            if (!first) sb.Append(',');
            first = false;
            AppendJsonString(sb, kv.Key);
            sb.Append(':').Append(kv.Value);
        }
        sb.Append('}');
        return sb.ToString();
    }

    private static string BuildStoreFile(Dictionary<string, string> data)
    {
        var sb = new StringBuilder(128);
        sb.Append("{\"schemaVersion\":1");
        foreach (var kv in data)
        {
            sb.Append(',');
            AppendJsonString(sb, kv.Key);
            sb.Append(':').Append(kv.Value);
        }
        sb.Append('}');
        return sb.ToString();
    }

    private void ApplyStorePatch(string patchJson)
    {
        if ((_descriptor.Capabilities & WidgetCapability.LocalStorage) == 0) return;
        try
        {
            using var doc = JsonDocument.Parse(patchJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            var candidate = new Dictionary<string, string>(_storeData, StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == "schemaVersion" || prop.Name.Length == 0) continue;
                if (prop.Value.ValueKind == JsonValueKind.Null) candidate.Remove(prop.Name);
                else candidate[prop.Name] = prop.Value.GetRawText();
            }
            if (candidate.Count > StoreKeyLimit)
            {
                Audit("store-reject", $"reason=key-limit count={candidate.Count}");
                return;
            }
            foreach (var kv in candidate)
            {
                if (Encoding.UTF8.GetByteCount(kv.Value) > StoreValueLimitBytes)
                {
                    Audit("store-reject", $"reason=value-limit key={kv.Key}");
                    return;
                }
            }
            string fileText = BuildStoreFile(candidate);
            if (Encoding.UTF8.GetByteCount(fileText) > StoreTotalLimitBytes)
            {
                Audit("store-reject", $"reason=total-limit bytes={Encoding.UTF8.GetByteCount(fileText)}");
                return;
            }
            if (_storePath != null)
            {
                ConfigStore.WriteAtomic(_storePath, fileText);
            }
            _storeData = candidate;
        }
        catch (Exception ex)
        {
            Audit("store-write-fail", $"error={ex.Message}");
        }
    }

    // ---------------- 上下文快照（只读，注入 dp） ----------------

    private string BuildContext()
    {
        // 手工构造 JSON（AOT 友好，避免 object/匿名类型的源生成限制）
        var sb = new StringBuilder(512);
        sb.Append("{\"dp\":{\"grant\":");
        AppendJsonString(sb, _descriptor.Capabilities.ToString());

        // 能力开关：脚本桥接据此决定是否安装 dp.store / dp.fs / dp.shell / dp.perf
        var caps = _descriptor.Capabilities;
        sb.Append(",\"caps\":{\"storage\":").Append((caps & WidgetCapability.LocalStorage) != 0 ? "true" : "false");
        sb.Append(",\"file\":").Append((caps & WidgetCapability.File) != 0 ? "true" : "false");
        sb.Append(",\"shell\":").Append((caps & WidgetCapability.Shell) != 0 ? "true" : "false");
        sb.Append(",\"fileOps\":").Append((caps & WidgetCapability.FileOps) != 0 ? "true" : "false");
        sb.Append(",\"perf\":").Append((caps & WidgetCapability.Performance) != 0 ? "true" : "false");
        sb.Append(",\"media\":").Append((caps & WidgetCapability.Media) != 0 ? "true" : "false");
        sb.Append('}');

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

        if ((caps & WidgetCapability.Theme) != 0)
        {
            sb.Append(",\"theme\":{\"current\":");
            AppendJsonString(sb, _theme);
            sb.Append(",\"dpiScale\":").Append(_dpiScale.ToString("0.###", CultureInfo.InvariantCulture)).Append('}');
        }

        if ((caps & WidgetCapability.LocalStorage) != 0)
        {
            sb.Append(",\"storeData\":").Append(BuildStoreDataJson());
        }

        if ((caps & WidgetCapability.File) != 0)
        {
            sb.Append(",\"fsData\":").Append(BuildFsDataJson());
        }

        if ((caps & WidgetCapability.Performance) != 0)
        {
            // Core 侧节流采集系统级快照，注入 dp.perfData；脚本经 dp.perf.snapshot() 只读取用。
            sb.Append(",\"perfData\":").Append(SystemPerformanceProbe.Shared.TryGetSnapshot(500));
        }

        if ((caps & WidgetCapability.Media) != 0)
        {
            // 系统媒体会话只读快照（GSMTC）：注入 dp.mediaData，脚本经 dp.media.list() 读取。
            sb.Append(",\"mediaData\":").Append(MediaProbe.BuildJson());
        }

        if ((caps & WidgetCapability.System) != 0)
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
              .Append("\"cpuPercent\":").Append(Math.Round(cpuPercent, 1).ToString("0.#", CultureInfo.InvariantCulture))
              .Append(",\"logicalCores\":").Append(Environment.ProcessorCount)
              .Append(",\"managedMemMb\":").Append(Math.Round(GC.GetTotalMemory(false) / 1024.0 / 1024.0, 1).ToString("0.#", CultureInfo.InvariantCulture))
              .Append(",\"uptimeSec\":").Append(Environment.TickCount64 / 1000)
              .Append(",\"osVersion\":");
            AppendJsonString(sb, Environment.OSVersion.VersionString);
            sb.Append('}');
        }

        if ((caps & WidgetCapability.DesktopMetrics) != 0)
        {
            sb.Append(",\"metrics\":{\"dpiScale\":")
              .Append(_dpiScale.ToString("0.###", CultureInfo.InvariantCulture)).Append('}');
        }

        sb.Append("}}");
        return sb.ToString();
    }

    /// <summary>作用域根一层枚举快照（只读）：ref = 一级子项名字；排序沿用 FolderReader（文件夹优先 + 自然序）。</summary>
    private string BuildFsDataJson()
    {
        var sb = new StringBuilder(256);
        string root = _instance?.FolderPath ?? "";
        string rootName = "";
        try
        {
            if (!string.IsNullOrWhiteSpace(root))
                rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(root.Trim()));
        }
        catch
        {
            rootName = "";
        }
        sb.Append("{\"rootName\":");
        AppendJsonString(sb, rootName);
        sb.Append(",\"entries\":[");
        bool truncated = false;
        if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
        {
            var entries = FolderReader.Read(root);
            int n = Math.Min(entries.Count, ScopeEntryLimit);
            truncated = entries.Count > ScopeEntryLimit;
            for (int i = 0; i < n; i++)
            {
                var e = entries[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"ref\":");
                AppendJsonString(sb, e.Name);
                sb.Append(",\"name\":");
                AppendJsonString(sb, e.Name);
                sb.Append(",\"isDir\":").Append(e.IsDirectory ? "true" : "false");
                // 隐藏属性（FileAttributes.Hidden）：供文件夹插件设置页“显示/隐藏隐藏文件”过滤
                sb.Append(",\"hidden\":").Append((e.Attributes & (uint)FileAttributes.Hidden) != 0 ? "true" : "false");
                sb.Append(",\"size\":").Append(e.Length);
                sb.Append(",\"modifiedUtc\":");
                AppendJsonString(sb, e.LastWriteUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                sb.Append('}');
            }
        }
        sb.Append("],\"truncated\":").Append(truncated ? "true" : "false").Append('}');
        return sb.ToString();
    }

    private string BuildEnv()
    {
        var inst = _instance;
        var sb = new StringBuilder(192);
        sb.Append("{\"id\":");
        AppendJsonString(sb, inst?.InstanceId ?? "");
        sb.Append(",\"widgetId\":");
        AppendJsonString(sb, _descriptor.Id);
        sb.Append(",\"config\":{\"folderPath\":");
        AppendJsonString(sb, inst?.FolderPath ?? "");
        sb.Append(",\"displayName\":");
        AppendJsonString(sb, inst?.DisplayName ?? "");
        sb.Append(",\"columns\":").Append(inst?.Columns ?? _descriptor.Columns);
        sb.Append(",\"rows\":").Append(inst?.Rows ?? _descriptor.Rows);
        sb.Append("},\"locale\":\"zh-CN\"}");
        return sb.ToString();
    }

    // ---------------- 效果执行（手势门 + 作用域校验 + 审计） ----------------

    private void ApplyReply(ScriptHostReply reply, bool gesture)
    {
        if (reply.MemBytes > 0) Volatile.Write(ref _memoryBytes, reply.MemBytes);
        if (!string.IsNullOrWhiteSpace(reply.StorePatch))
        {
            lock (_gate) { ApplyStorePatch(reply.StorePatch); }
        }
        if (!string.IsNullOrWhiteSpace(reply.Effects))
        {
            ApplyEffects(reply.Effects, gesture);
        }
    }

    private void ApplyEffects(string effectsJson, bool gesture)
    {
        try
        {
            using var doc = JsonDocument.Parse(effectsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                string type = el.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
                string refName = el.TryGetProperty("ref", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
                string action = el.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "";
                if (type.Length == 0) continue;
                // 按动作类型匹配所需能力位：文件/Shell 动作需要 Shell；媒体控制需要 Media
                var needed = string.Equals(type, "media", StringComparison.OrdinalIgnoreCase)
                    ? WidgetCapability.Media
                    : WidgetCapability.Shell;
                if ((_descriptor.Capabilities & needed) == 0)
                {
                    Audit("effect-denied", $"type={type} ref={refName} reason=capability");
                    continue;
                }
                if (!gesture)
                {
                    Audit("effect-denied", $"type={type} ref={refName} reason=non-gesture");
                    continue;
                }
                ExecuteEffect(type, refName, action);
            }
        }
        catch (Exception ex)
        {
            Audit("effect-invalid", $"error={ex.Message}");
        }
    }

    private void ExecuteEffect(string type, string refName, string action = "")
    {
        switch (type)
        {
            case "media":
            {
                bool ok = MediaProbe.Control(refName, action);
                Audit("effect-exec", $"type=media action={action} app={refName} result={(ok ? "ok" : "fail")}");
                return;
            }
            case "open":
            {
                string? full = ValidateScopeRef(refName);
                if (full == null)
                {
                    Audit("effect-denied", $"type=open ref={refName} reason=scope");
                    return;
                }
                try
                {
                    Win32.ShellExecuteW(IntPtr.Zero, "open", full, null, null, Win32.SW_SHOWNORMAL);
                    Audit("effect-exec", $"type=open ref={refName} result=ok");
                }
                catch (Exception ex)
                {
                    Audit("effect-exec", $"type=open ref={refName} result=fail error={ex.Message}");
                }
                return;
            }
            case "openFolder":
            {
                string root = _instance?.FolderPath ?? "";
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                {
                    Audit("effect-denied", "type=openFolder reason=scope");
                    return;
                }
                try
                {
                    Win32.ShellExecuteW(IntPtr.Zero, "open", root, null, null, Win32.SW_SHOWNORMAL);
                    Audit("effect-exec", "type=openFolder result=ok");
                }
                catch (Exception ex)
                {
                    Audit("effect-exec", $"type=openFolder result=fail error={ex.Message}");
                }
                return;
            }
            case "pickFolder":
            {
                Audit("effect-request", "type=pickFolder");
                try { EffectRequested?.Invoke(new WidgetEffect { InstanceId = InstanceId, Type = "pickFolder" }); }
                catch (Exception ex) { Audit("effect-exec", $"type=pickFolder result=fail error={ex.Message}"); }
                return;
            }
            default:
                Audit("effect-denied", $"type={type} reason=unknown");
                return;
        }
    }

    /// <summary>ref 必须精确等于当前作用域一级枚举结果中的名字（拒绝路径分隔符/相对路径/盘符/ADS）。</summary>
    private string? ValidateScopeRef(string refName)
    {
        if (string.IsNullOrEmpty(refName)) return null;
        if (refName is "." or "..") return null;
        if (refName.IndexOfAny(new[] { '/', '\\', ':' }) >= 0) return null;
        if (refName.Length > 255) return null;
        string root = _instance?.FolderPath ?? "";
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return null;
        try
        {
            foreach (var e in FolderReader.Read(root))
            {
                if (string.Equals(e.Name, refName, StringComparison.Ordinal)) return e.FullPath;
            }
        }
        catch
        {
            // 枚举失败视为未命中
        }
        return null;
    }

    private static void AppendJsonString(StringBuilder sb, string value)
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

    // ---------------- 帧 / 命令 ----------------

    public WidgetFrame GetFrame()
    {
        ScriptHostReply? reply;
        lock (_gate)
        {
            if (_disposed) return new WidgetFrame { Title = _descriptor.DisplayName };
            try
            {
                EnsureLoadedLocked();
                reply = ScriptHostClient.Shared!.Tick(_runtimeId, BuildContext());
            }
            catch (Exception ex)
            {
                return new WidgetFrame { Title = _descriptor.DisplayName, Status = ex.Message };
            }
        }
        if (reply == null)
            return new WidgetFrame { Title = _descriptor.DisplayName, Status = "script error" };
        ApplyReply(reply, gesture: false);
        if (string.IsNullOrEmpty(reply.Payload))
            return new WidgetFrame { Title = _descriptor.DisplayName };
        try
        {
            var frame = JsonSerializer.Deserialize(reply.Payload, WidgetJsonContext.Default.WidgetFrame);
            return frame ?? new WidgetFrame { Title = _descriptor.DisplayName };
        }
        catch (Exception ex)
        {
            return new WidgetFrame { Title = _descriptor.DisplayName, Status = ex.Message };
        }
    }

    public WidgetResult Invoke(WidgetCommand command)
    {
        if (_disposed || (_descriptor.Capabilities & WidgetCapability.Interact) == 0)
            return new WidgetResult { Handled = false };
        ScriptHostReply? reply;
        lock (_gate)
        {
            try
            {
                EnsureLoadedLocked();
                reply = ScriptHostClient.Shared!.Command(_runtimeId, command.Id, BuildContext());
            }
            catch (Exception ex)
            {
                return new WidgetResult { Handled = false, Message = ex.Message };
            }
        }
        if (reply == null) return new WidgetResult { Handled = true };
        ApplyReply(reply, gesture: true);
        if (string.IsNullOrEmpty(reply.Payload)) return new WidgetResult { Handled = true };
        try
        {
            var result = JsonSerializer.Deserialize(reply.Payload, WidgetJsonContext.Default.WidgetResult);
            return result ?? new WidgetResult { Handled = true };
        }
        catch
        {
            // widget 的 onCommand 常直接返回帧 JSON；对 WidgetResult 反序列化失败时视为已处理
            return new WidgetResult { Handled = true };
        }
    }

    public bool UpdateConfig(string configJson) => true;

    public CanvasRenderResult? RenderCanvas(int width, int height, double dpiScale, string theme, long sequence) => null;

    public void StopWorker()
    {
        lock (_gate)
        {
            if (!_loaded) return;
            ScriptHostClient.Shared?.Unload(_runtimeId);
            _loaded = false;
            Volatile.Write(ref _memoryBytes, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_gate)
        {
            _disposed = true;
            if (_loaded) ScriptHostClient.Shared?.Unload(_runtimeId);
            _loaded = false;
        }
    }
}
