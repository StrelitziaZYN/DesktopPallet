using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Providers;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 组件注册中心（规范 v2.0）：仅扫描 widgets/ 下的声明式 .zip 包与 &lt;id&gt;/manifest.json 开发目录并登记。
/// v2 起不再支持脚本插件（无 --host 子进程、无 QuickJS）：所有组件均由宿主声明式引擎直接渲染。
///
/// 安全口径：widgets/ 目录内即视为操作者自行安装的本地内容，不做签名/信任校验；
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
    }

    private readonly Dictionary<string, IWidgetComponent> _components = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PackageTemplate> _templates = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _errors = new();
    private readonly WidgetHostContext _hostContext;
    private readonly Action<string> _log;
    private readonly string _widgetsRoot;
    private bool _disposed;

    public IReadOnlyDictionary<string, IWidgetComponent> Components => _components;
    public IReadOnlyList<string> LoadErrors => _errors;
    public string WidgetsRoot => _widgetsRoot;

    public WidgetRegistry(string appDirectory, WidgetHostContext hostContext, Action<string>? log = null)
    {
        _hostContext = hostContext;
        _log = log ?? (_ => { });
        _widgetsRoot = Path.Combine(appDirectory, WidgetAbi.WidgetsDirectory);
    }

    /// <summary>扫描 widgets/ 下的 .zip 包与声明式开发目录并登记（不执行任何脚本）。</summary>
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

        // 开发目录形态：widgets/<id>/manifest.json（跳过 config 配置目录），始终加载。
        // v2 起仅支持声明式目录；残留 widget.js 的目录按「不支持脚本入口」拒绝并记录错误。
        foreach (var dir in Directory.EnumerateDirectories(_widgetsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            if (string.Equals(Path.GetFileName(dir), "config", StringComparison.OrdinalIgnoreCase)) continue;
            if (File.Exists(Path.Combine(dir, "manifest.json")) || File.Exists(Path.Combine(dir, "widget.js")))
                LoadDevDirectory(dir);
        }
        return _components.Count;
    }

    /// <summary>
    /// 清理已登记的模板与进程内声明式组件后重新扫描 widgets/（热插拔：新包加载、删包移除、改包替换）。
    /// 自带 provider 的插件实例由窗口持有并在窗口回收时释放，不在此处管理。
    /// </summary>
    public int Rescan()
    {
        if (_disposed) return 0;
        foreach (var c in _components.Values) { try { c.Dispose(); } catch { } }
        _components.Clear();
        _templates.Clear();
        return DiscoverAndLoad();
    }

    /// <summary>
    /// 即插即用：校验并安装一个插件 zip 到 widgets/（文件名取清单 id，需通过 lint/ABI 检查），
    /// 返回 (成功, 消息, 清单 id)。包若已存在则覆盖（同 id 更新包）。
    /// </summary>
    public (bool Ok, string Message, string Id) InstallPackage(string zipPath)
    {
        if (_disposed) return (false, "registry disposed", "");
        try
        {
            if (!File.Exists(zipPath)) return (false, "file not found", "");
            if (!string.Equals(Path.GetExtension(zipPath), WidgetPackageReader.Extension, StringComparison.OrdinalIgnoreCase))
                return (false, "not a .zip package", "");
            var contents = WidgetPackageReader.Read(zipPath);
            var manifest = contents.Manifest;
            if (string.IsNullOrWhiteSpace(manifest.Id)) return (false, "manifest missing id", "");
            if (manifest.MinCoreAbi > WidgetAbi.Version)
                return (false, $"requires core ABI {manifest.MinCoreAbi} > {WidgetAbi.Version}", manifest.Id);
            var lint = WidgetSpecLinter.Validate(manifest);
            if (lint.Count > 0) return (false, "lint: " + string.Join("; ", lint), manifest.Id);
            if (manifest.Provider != null && !string.IsNullOrWhiteSpace(manifest.Provider.Kind)
                && !string.Equals(manifest.Provider.Kind, "declarative", StringComparison.OrdinalIgnoreCase)
                && !FolderHasProviderFile(zipPath, manifest))
                return (false, $"provider file missing in package ({manifest.Provider.File})", manifest.Id);

            Directory.CreateDirectory(_widgetsRoot);
            string safeId = SafeFileName(manifest.Id);
            string target = Path.Combine(_widgetsRoot, safeId + WidgetPackageReader.Extension);
            // 先把包复制为临时文件再落位，避免半写文件被扫描到。
            string tmp = target + ".installing";
            File.Copy(zipPath, tmp, overwrite: true);
            if (File.Exists(target)) File.Delete(target);
            File.Move(tmp, target);
            _log($"widget-install: {manifest.Id} {manifest.Version} -> {target}");
            return (true, "ok", manifest.Id);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, "");
        }
    }

    private static bool FolderHasProviderFile(string zipPath, WidgetPackageManifest manifest)
    {
        try
        {
            string rel = (manifest.Provider?.File ?? "").Replace('\\', '/').TrimStart('/');
            if (rel.Length == 0) return false;
            using var fs = File.OpenRead(zipPath);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            return zip.GetEntry(rel) != null;
        }
        catch { return false; }
    }

    /// <summary>
    /// 卸载插件：删除 widgets/ 下对应的 zip 包或开发目录（按清单 id 匹配文件名/目录名，也匹配包内 manifest.id）。
    /// 返回 (成功, 消息, 找到的包文件/目录路径列表)。
    /// </summary>
    public (bool Ok, string Message, List<string> Removed) UninstallPackage(string id)
    {
        var removed = new List<string>();
        if (_disposed) return (false, "registry disposed", removed);
        if (string.IsNullOrWhiteSpace(id)) return (false, "empty id", removed);
        try
        {
            if (Directory.Exists(_widgetsRoot))
            {
                // 1) 同名安全文件名 zip（InstallPackage 的落点）
                string target = Path.Combine(_widgetsRoot, SafeFileName(id) + WidgetPackageReader.Extension);
                if (File.Exists(target))
                {
                    File.Delete(target);
                    removed.Add(target);
                }
                // 2) 任意 zip 内 manifest.id 匹配（兼容外部手工命名的包）
                foreach (var pkg in Directory.EnumerateFiles(_widgetsRoot, "*" + WidgetPackageReader.Extension))
                {
                    if (removed.Contains(pkg)) continue;
                    try
                    {
                        var m = WidgetPackageReader.Read(pkg).Manifest;
                        if (string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)) { File.Delete(pkg); removed.Add(pkg); }
                    }
                    catch { }
                }
                // 3) 开发目录形态：widgets/<id>/manifest.json
                foreach (var dir in Directory.EnumerateDirectories(_widgetsRoot))
                {
                    if (string.Equals(Path.GetFileName(dir), "config", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        string mp = Path.Combine(dir, "manifest.json");
                        if (!File.Exists(mp)) continue;
                        var m = JsonSerializer.Deserialize(File.ReadAllText(mp), PackageJsonContext.Default.WidgetPackageManifest);
                        if (m != null && string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
                        {
                            Directory.Delete(dir, recursive: true);
                            removed.Add(dir);
                        }
                    }
                    catch { }
                }
            }
            if (removed.Count == 0) return (false, "package not found", removed);
            _log($"widget-uninstall: {id} ({removed.Count} removed)");
            return (true, "ok", removed);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, removed);
        }
    }

    private static string SafeFileName(string id)
    {
        var chars = id.Select(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' ? c : '_').ToArray();
        return new string(chars).Trim('.');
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

            string? providerExe = ExtractProviderExe(manifest, zipEntry => ReadZipEntry(packagePath, zipEntry));
            if (manifest.Provider != null && !string.IsNullOrWhiteSpace(manifest.Provider.Kind)
                && !string.Equals(manifest.Provider.Kind, "declarative", StringComparison.OrdinalIgnoreCase)
                && providerExe == null)
            {
                _errors.Add($"{name}: provider '{manifest.Provider.Kind}' 未启用或实现文件缺失（{manifest.Provider.File}）");
                _log($"package {name} rejected: provider '{manifest.Provider.Kind}' not available");
                return;
            }
            _templates[manifest.Id] = new PackageTemplate { Manifest = manifest, ProviderExePath = providerExe };
            if (providerExe != null)
            {
                // 自带 provider 的插件：实例由 ExternalProvider 按需创建，不再注册进程内声明式组件。
                _log($"widget loaded: {manifest.Id} ({manifest.Kind}) native-provider from {packagePath}");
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

            string? providerExe = ExtractProviderExe(manifest,
                rel => File.Exists(Path.Combine(dir, rel)) ? File.ReadAllBytes(Path.Combine(dir, rel)) : null);
            if (manifest.Provider != null && !string.IsNullOrWhiteSpace(manifest.Provider.Kind)
                && !string.Equals(manifest.Provider.Kind, "declarative", StringComparison.OrdinalIgnoreCase)
                && providerExe == null)
            {
                _errors.Add($"{dirName}: provider '{manifest.Provider.Kind}' 未启用或实现文件缺失（{manifest.Provider.File}）");
                return;
            }
            _templates[manifest.Id] = new PackageTemplate { Manifest = manifest, ProviderExePath = providerExe };
            if (providerExe != null)
            {
                _log($"widget loaded: {manifest.Id} ({manifest.Kind}) native-provider from {manifestPath}");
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
        if (tpl.ProviderExePath != null)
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
            var ext = new ExternalProvider(tpl.ProviderExePath,
                JsonSerializer.Serialize(tpl.Manifest, PackageJsonContext.Default.WidgetPackageManifest),
                JsonSerializer.Serialize(instance, ExternalProviderJsonContext.Default.WidgetInstanceConfig),
                tpl.Manifest.Version, "native-provider", _hostContext.DpiScale, _hostContext.Theme, log);
            var adapter = new WidgetProviderAdapter(ext, descriptor, tpl.Manifest.Version, "native-provider",
                cfg.Columns, cfg.Rows, _hostContext.DpiScale, _hostContext.Theme);
            ext.EffectRequested += e => { e.InstanceId = cfg.Id; adapter.RequestEffect(e); };
            cmp = adapter;
            log($"external provider started: {descriptor.Id} instance={cfg.Id}");
        }
        else
        {
            cmp = DeclarativeWidgetComponent.TryCreateInstance(tpl.Manifest, _hostContext, instance, log);
        }
        if (cmp != null && onEffect != null) cmp.EffectRequested += onEffect;
        return cmp;
    }

    /// <summary>按 manifest.provider 声明提取包内实现文件；未声明或 declarative 时返回 null。</summary>
    private static string? ExtractProviderExe(WidgetPackageManifest manifest, Func<string, byte[]?> readFile)
    {
        var spec = manifest.Provider;
        if (spec == null) return null;
        if (string.Equals(spec.Kind, "script", StringComparison.OrdinalIgnoreCase))
        {
            // 预留：script provider（QuickJS）本阶段不启用；不回落 builtin，也不静默按声明式加载。
            return null;
        }
        if (!string.Equals(spec.Kind, "native", StringComparison.OrdinalIgnoreCase)) return null;
        string rel = (spec.File ?? "").Replace('\\', '/').TrimStart('/');
        if (rel.Length == 0) return null;
        byte[]? bytes = readFile(rel);
        if (bytes == null) return null;
        // 按内容哈希分目录：同一 id 新版本落到新目录，旧版本进程仍锁定旧 exe 也不影响热更新，
        // 热插拔/升级只需切换目录，不需等待旧进程退出。
        string hash = Convert.ToHexString(SHA256.HashData(bytes)).AsSpan(0, 16).ToString().ToLowerInvariant();
        string dir = Path.Combine(ConfigPaths.RootDirectory, "providers", ConfigPaths.SafeDirName(manifest.Id), hash);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, Path.GetFileName(rel));
        if (!File.Exists(path))
        {
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            try { File.Move(tmp, path); }
            catch { try { File.Delete(tmp); } catch { } if (!File.Exists(path)) throw; }
        }
        return path;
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
            string tier = kv.Value.ProviderExePath != null ? "native-provider" : "declarative-host";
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
