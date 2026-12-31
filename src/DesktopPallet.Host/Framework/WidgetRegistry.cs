using System.IO.Compression;
using System.Text.Json;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Providers;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 组件注册中心（规范 v2.0）：仅扫描 widget/packages/ 下的声明式 .zip 包与 &lt;id&gt;/manifest.json 开发目录并登记。
/// v2 起不再支持脚本插件（无 --host 子进程、无 QuickJS）：所有组件均由宿主声明式引擎直接渲染。
///
/// 安全口径：widget/packages/ 目录内即视为操作者自行安装的本地内容，不做签名/信任校验；
/// 约束由 manifest 能力声明、WidgetSpecLinter 静态校验与宿主作用域/效果分发约束。
/// 加载只做必要的形式检查：
///   1. manifest.Id 非空
///   2. manifest.MinCoreAbi &lt;= 当前 ABI
///   3. 通过 WidgetSpecLinter（ui 必填、entry 必须为空、能力位与字段合法）
/// </summary>
internal sealed class WidgetRegistry : IDisposable
{
    private sealed class PackageTemplate
    {
        public required WidgetPackageManifest Manifest { get; init; }
        /// <summary>自带 provider 的实现文件路径（native）；为空表示进程内声明式路径。</summary>
        public string? ProviderExePath { get; init; }
        /// <summary>
        /// 方案 A：模块载体（kind: "module"）的指派模块 id；非空时宿主拉起共享底座 provider-host.exe
        /// 并传 --module &lt;id&gt;，与 native 同走 ExternalProvider 管道，不解包 provider.exe。
        /// </summary>
        public string? ModuleId { get; init; }
    }

    private readonly Dictionary<string, IWidgetComponent> _components = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PackageTemplate> _templates = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _errors = new();
    private readonly WidgetHostContext _hostContext;
    private readonly Action<string> _log;
    private readonly string _widgetsRoot;
    private bool _disposed;

    /// <summary>
    /// 方案 A：共享底座 provider-host.exe 的路径（widget\providers\ 下）。存在时官方 module 承运插件优先走共享底座；
    /// 缺失时不静默降级到 native，对应插件明确报「provider-host 不可用」（只增不改的显式版本协商）。
    /// </summary>
    public string? ProviderHostPath { get; }

    public IReadOnlyDictionary<string, IWidgetComponent> Components => _components;
    public IReadOnlyList<string> LoadErrors => _errors;
    public string WidgetsRoot => _widgetsRoot;

    public WidgetRegistry(string appDirectory, WidgetHostContext hostContext, Action<string>? log = null)
    {
        _hostContext = hostContext;
        _log = log ?? (_ => { });
        _widgetsRoot = ConfigPaths.WidgetPackagesDirectory;
        string hostExe = ConfigPaths.ProviderHostFile;
        ProviderHostPath = File.Exists(hostExe) ? hostExe : null;
    }

    /// <summary>扫描 widget\packages\ 下的 .zip 包与声明式开发目录并登记（不执行任何脚本）。</summary>
    public int DiscoverAndLoad()
    {
        _errors.Clear();
        if (!Directory.Exists(_widgetsRoot))
        {
            _log($"widgets directory not present: {_widgetsRoot}");
            return 0;
        }

        foreach (var pkg in Directory.EnumerateFiles(_widgetsRoot, "*" + WidgetPackageReader.Extension)
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            LoadPackage(pkg);
        }

        // 开发目录形态：widget/packages/<id>/manifest.json（跳过 config 配置目录），始终加载。
        // v2 起仅支持声明式目录；残留 widget.js 的目录按「不支持脚本入口」拒绝并记录错误。
        foreach (var dir in Directory.EnumerateDirectories(_widgetsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            if (string.Equals(Path.GetFileName(dir), "config", StringComparison.OrdinalIgnoreCase)) continue;
            if (File.Exists(Path.Combine(dir, "manifest.json")) || File.Exists(Path.Combine(dir, "widget.js")))
                LoadDevDirectory(dir);
        }
        return _components.Count;
    }

    private bool RejectLintErrors(WidgetPackageManifest manifest, string name)
    {
        var lint = WidgetSpecLinter.Validate(manifest);
        if (lint.Count == 0) return false;
        foreach (var e in lint) _errors.Add($"{name}: {e}");
        _log($"package {name} rejected by spec lint: {string.Join("; ", lint)}");
        return true;
    }

    private void LoadPackage(string packagePath)
    {
        string name = Path.GetFileName(packagePath);
        try
        {
            var contents = WidgetPackageReader.Read(packagePath);
            var manifest = contents.Manifest;
            if (string.IsNullOrWhiteSpace(manifest.Id))
            {
                _errors.Add($"{name}: manifest missing id");
                return;
            }
            if (manifest.MinCoreAbi > WidgetAbi.Version)
            {
                _errors.Add($"{name}: requires core ABI {manifest.MinCoreAbi} > {WidgetAbi.Version}");
                _log($"package {name} rejected: minCoreAbi {manifest.MinCoreAbi}");
                return;
            }
            if (RejectLintErrors(manifest, name)) return;

            var provider = ResolveProvider(manifest, name, zipEntry => ReadZipEntry(packagePath, zipEntry));
            if (provider.Rejected) return;
            _templates[manifest.Id] = new PackageTemplate
            {
                Manifest = manifest,
                ProviderExePath = provider.ExePath,
                ModuleId = provider.ModuleId,
            };
            if (provider.ExePath != null || provider.ModuleId != null)
            {
                // 自带 provider 的插件（native / module）：实例由 ExternalProvider 按需创建，不再注册进程内声明式组件。
                string tier = provider.ModuleId != null ? "module" : "native";
                _log($"widget loaded: {manifest.Id} ({manifest.Kind}) {tier}-provider from {packagePath}");
                return;
            }
            var component = DeclarativeWidgetComponent.TryCreate(manifest, _hostContext, _log);
            if (component == null)
            {
                _errors.Add($"{name}: component create failed");
                return;
            }
            RegisterComponent(component, packagePath);
        }
        catch (Exception ex)
        {
            _errors.Add($"{name}: {ex.Message}");
            _log($"package {name} load error: {ex.Message}");
        }
    }

    private void LoadDevDirectory(string dir)
    {
        string dirName = Path.GetFileName(dir);
        try
        {
            string manifestPath = Path.Combine(dir, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                _errors.Add($"{dirName}: 本版本核心不支持脚本入口（仅支持声明式插件的 manifest.json 目录）");
                _log($"dev widget {dirName} rejected: script-only directory is not supported");
                return;
            }
            var json = File.ReadAllText(manifestPath);
            var manifest = System.Text.Json.JsonSerializer.Deserialize(json, PackageJsonContext.Default.WidgetPackageManifest)
                ?? throw new InvalidDataException("manifest.json invalid");
            if (string.IsNullOrWhiteSpace(manifest.Id)) manifest.Id = dirName;
            if (string.IsNullOrWhiteSpace(manifest.Name)) manifest.Name = manifest.Id;
            if (manifest.MinCoreAbi > WidgetAbi.Version)
            {
                _errors.Add($"{dirName}: requires core ABI {manifest.MinCoreAbi} > {WidgetAbi.Version}");
                _log($"dev widget {dirName} rejected: minCoreAbi {manifest.MinCoreAbi}");
                return;
            }
            if (RejectLintErrors(manifest, dirName)) return;

            var provider = ResolveProvider(manifest, dirName,
                rel => File.Exists(Path.Combine(dir, rel)) ? File.ReadAllBytes(Path.Combine(dir, rel)) : null);
            if (provider.Rejected) return;
            _templates[manifest.Id] = new PackageTemplate
            {
                Manifest = manifest,
                ProviderExePath = provider.ExePath,
                ModuleId = provider.ModuleId,
            };
            if (provider.ExePath != null || provider.ModuleId != null)
            {
                string tier = provider.ModuleId != null ? "module" : "native";
                _log($"widget loaded: {manifest.Id} ({manifest.Kind}) {tier}-provider from {manifestPath}");
                return;
            }
            var component = DeclarativeWidgetComponent.TryCreate(manifest, _hostContext, _log);
            if (component != null) RegisterComponent(component, manifestPath);
        }
        catch (Exception ex)
        {
            _errors.Add($"{dirName}: {ex.Message}");
            _log($"dev widget {dirName} load error: {ex.Message}");
        }
    }

    /// <summary>为一个配置实例创建独立声明式组件（每实例独立作用域/存储文件）。</summary>
    public IWidgetComponent? CreateInstance(WidgetConfig cfg, Action<string> log, Action<WidgetEffect>? onEffect = null)
    {
        if (!_templates.TryGetValue(cfg.WidgetId, out var tpl)) return null;
        var instance = new WidgetInstanceConfig
        {
            InstanceId = cfg.Id,
            FolderPath = cfg.FolderPath ?? "",
            DisplayName = cfg.DisplayName ?? "",
            Columns = cfg.Columns,
            Rows = cfg.Rows,
        };
        IWidgetComponent? cmp;
        if (tpl.ProviderExePath != null || tpl.ModuleId != null)
        {
            // 插件自带 provider：宿主只启动进程并转发冻结契约，不认识任何具体能力。
            var descriptor = new WidgetDescriptor
            {
                Id = tpl.Manifest.Id,
                DisplayName = string.IsNullOrWhiteSpace(tpl.Manifest.Name) ? tpl.Manifest.Id : tpl.Manifest.Name,
                Kind = string.IsNullOrWhiteSpace(tpl.Manifest.Kind) ? "generic" : tpl.Manifest.Kind,
                AbiVersion = WidgetAbi.Version,
                Capabilities = tpl.Manifest.Capabilities,
                Columns = tpl.Manifest.Columns,
                Rows = tpl.Manifest.Rows,
                IntervalMs = tpl.Manifest.IntervalMs,
            }.Normalize();
            // module 载体：拉起共享底座 provider-host.exe 并传 --module <id>；native：自带 provider.exe。
            string exePath = tpl.ModuleId != null ? ProviderHostPath! : tpl.ProviderExePath!;
            string tier = tpl.ModuleId != null ? "module-provider" : "native-provider";
            var ext = new ExternalProvider(exePath,
                JsonSerializer.Serialize(tpl.Manifest, PackageJsonContext.Default.WidgetPackageManifest),
                JsonSerializer.Serialize(instance, ExternalProviderJsonContext.Default.WidgetInstanceConfig),
                tpl.Manifest.Version, tier, _hostContext.DpiScale, _hostContext.Theme, log,
                instanceId: cfg.Id, moduleId: tpl.ModuleId ?? "");
            var adapter = new WidgetProviderAdapter(ext, descriptor, tpl.Manifest.Version, tier,
                cfg.Columns, cfg.Rows, _hostContext.DpiScale, _hostContext.Theme);
            ext.EffectRequested += e => { e.InstanceId = cfg.Id; adapter.RequestEffect(e); };
            cmp = adapter;
            log($"external provider started: {descriptor.Id} instance={cfg.Id} ({tier})");
        }
        else
        {
            cmp = DeclarativeWidgetComponent.TryCreateInstance(tpl.Manifest, _hostContext, instance, log);
        }
        if (cmp != null && onEffect != null) cmp.EffectRequested += onEffect;
        return cmp;
    }

    private readonly record struct ProviderResolution(bool Rejected, string? ExePath, string? ModuleId);

    /// <summary>
    /// 解析 manifest.provider 声明并决定载体：
    /// native  → 解包自带实现文件（既有路径，零改动）；
    /// module  → 不解包、不落盘，指派共享底座 provider-host.exe 并传模块 id（方案 A）；
    /// declarative/省略 → null（进程内声明式）。
    /// </summary>
    private ProviderResolution ResolveProvider(WidgetPackageManifest manifest, string name,
        Func<string, byte[]?> readFile)
    {
        var spec = manifest.Provider;
        if (spec == null) return default;
        string kind = (spec.Kind ?? "").Trim().ToLowerInvariant();
        if (kind.Length == 0 || kind == "declarative") return default;
        if (kind == "script")
        {
            // 预留：script provider（QuickJS）本阶段不启用；不回落 builtin，也不静默按声明式加载。
            _errors.Add($"{name}: provider 'script' 未启用（预留载体）");
            return new ProviderResolution(Rejected: true, null, null);
        }
        if (kind == "module")
        {
            if (ProviderHostPath == null)
            {
                _errors.Add($"{name}: provider 'module' 需要共享底座 provider-host.exe（widget\\providers 下未找到）");
                _log($"widget {name} rejected: provider-host.exe missing for module carrier");
                return new ProviderResolution(Rejected: true, null, null);
            }
            // 版本协商（只增不改）：manifest 声明 minRuntimeVersion 时，与 provider-host 运行时版本比对，
            // 不足则明确报错，不静默回落声明式或 native。
            if (!string.IsNullOrWhiteSpace(spec.MinRuntimeVersion)
                && !RuntimeSatisfies(spec.MinRuntimeVersion, out string hostVersion))
            {
                _errors.Add($"{name}: provider.minRuntimeVersion {spec.MinRuntimeVersion} 不满足共享底座版本（provider-host {hostVersion}）");
                _log($"widget {name} rejected: minRuntimeVersion {spec.MinRuntimeVersion} > provider-host {hostVersion}");
                return new ProviderResolution(Rejected: true, null, null);
            }
            return new ProviderResolution(false, null, manifest.Id);
        }
        if (kind != "native")
        {
            _errors.Add($"{name}: provider '{spec.Kind}' 未知实现形态（允许 declarative / native / module / script）");
            return new ProviderResolution(Rejected: true, null, null);
        }
        string? providerExe = ExtractProviderExe(manifest, readFile);
        if (providerExe == null)
        {
            _errors.Add($"{name}: provider '{spec.Kind}' 未启用或实现文件缺失（{spec.File}）");
            _log($"widget {name} rejected: provider '{spec.Kind}' not available");
            return new ProviderResolution(Rejected: true, null, null);
        }
        return new ProviderResolution(false, providerExe, null);
    }

    /// <summary>按 manifest.provider 声明提取包内实现文件；未声明或 declarative 时返回 null。</summary>
    private static string? ExtractProviderExe(WidgetPackageManifest manifest, Func<string, byte[]?> readFile)
    {
        var spec = manifest.Provider;
        if (spec == null) return null;
        if (!string.Equals(spec.Kind, "native", StringComparison.OrdinalIgnoreCase)) return null;
        string rel = (spec.File ?? "").Replace('\\', '/').TrimStart('/');
        if (rel.Length == 0) return null;
        byte[]? bytes = readFile(rel);
        if (bytes == null) return null;
        string dir = Path.Combine(ConfigPaths.WidgetProvidersDirectory, ConfigPaths.SafeDirName(manifest.Id));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, Path.GetFileName(rel));
        try { File.WriteAllBytes(path, bytes); }
        catch { if (!File.Exists(path)) throw; } // 已运行的同名实现保持原文件
        return path;
    }

    /// <summary>
    /// provider-host 共享底座的运行时常量（与 DesktopPallet.ProviderHost.Program.RuntimeVersion 同源；
    /// 独立 exe，宿主不引用其程序集，故以常量镜像一份，版本升级时两处同步）。
    /// </summary>
    public const string ProviderHostVersion = "1.0.0";

    /// <summary>
    /// provider.minRuntimeVersion（三段式）与 provider-host 运行时版本的比对。
    /// </summary>
    private static bool RuntimeSatisfies(string minRuntimeVersion, out string hostVersion)
    {
        hostVersion = ProviderHostVersion;
        return CompareVersions(hostVersion, minRuntimeVersion) >= 0;
    }

    private static int CompareVersions(string a, string b)
    {
        var pa = a.Split('.');
        var pb = b.Split('.');
        for (int i = 0; i < 3; i++)
        {
            int va = i < pa.Length && int.TryParse(pa[i], out var x) ? x : 0;
            int vb = i < pb.Length && int.TryParse(pb[i], out var y) ? y : 0;
            if (va != vb) return va.CompareTo(vb);
        }
        return 0;
    }

    private static byte[]? ReadZipEntry(string packagePath, string rel)
    {
        using var fs = File.OpenRead(packagePath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        var entry = zip.GetEntry(rel);
        if (entry == null) return null;
        using var s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>是否已登记（规范 v2.0 下所有已登记插件均为声明式）。</summary>
    public bool IsDeclarative(string id) => _templates.ContainsKey(id);

    /// <summary>插件模板的描述符投影（含自带 provider 的插件；供组件管理列表与能力预览使用）。</summary>
    public IReadOnlyList<(WidgetDescriptor Descriptor, string Version, string IsolationTier)> GetTemplateDescriptors()
    {
        var list = new List<(WidgetDescriptor, string, string)>(_templates.Count);
        foreach (var kv in _templates)
        {
            var m = kv.Value.Manifest;
            var d = new WidgetDescriptor
            {
                Id = m.Id,
                DisplayName = string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name,
                Kind = string.IsNullOrWhiteSpace(m.Kind) ? "generic" : m.Kind,
                AbiVersion = WidgetAbi.Version,
                Capabilities = m.Capabilities,
                Columns = m.Columns,
                Rows = m.Rows,
                IntervalMs = m.IntervalMs,
            }.Normalize();
            string tier = kv.Value.ModuleId != null ? "module-provider"
                : kv.Value.ProviderExePath != null ? "native-provider" : "declarative-host";
            list.Add((d, m.Version, tier));
        }
        return list;
    }

    /// <summary>已登记的插件包清单（新建托盘选择列表来源）。</summary>
    public IReadOnlyList<WidgetPackageManifest> GetPackageManifests()
    {
        var list = new List<WidgetPackageManifest>(_templates.Count);
        foreach (var kv in _templates) list.Add(kv.Value.Manifest);
        return list;
    }

    private void RegisterComponent(IWidgetComponent component, string source)
    {
        if (_components.ContainsKey(component.Descriptor.Id))
        {
            _errors.Add($"duplicate widget id: {component.Descriptor.Id}");
            _log($"duplicate widget id {component.Descriptor.Id}, skipped: {source}");
            try { component.Dispose(); } catch { }
            return;
        }
        _components[component.Descriptor.Id] = component;
        _log($"widget loaded: {component.Descriptor.Id} ({component.Descriptor.Kind}) from {source}");
    }

    public bool TryGet(string id, out IWidgetComponent component) => _components.TryGetValue(id, out component!);

    public bool HasPackage(string id) => _templates.ContainsKey(id);

    /// <summary>按 manifest.kind 查找已登记插件（宿主内置作用域契约，不绑定插件 id）。</summary>
    public WidgetPackageManifest? FindByKind(string kind)
    {
        foreach (var kv in _templates)
            if (string.Equals(kv.Value.Manifest.Kind, kind, StringComparison.OrdinalIgnoreCase))
                return kv.Value.Manifest;
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var c in _components.Values)
        {
            try { c.Dispose(); } catch { }
        }
        _components.Clear();
        _templates.Clear();
    }
}
