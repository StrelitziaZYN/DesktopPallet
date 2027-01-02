using System.IO.Compression;
using System.Text.Json;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Providers;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 组件注册中心（契约 v3）：仅扫描 widget/packages/ 下的 .zip 包与 &lt;id&gt;/manifest.json 开发目录并登记模板。
/// 所有插件（含未声明 provider 的声明式插件）统一经 provider-host / provider.exe 进程外管道出帧：
/// 声明式插件指派 provider-host 的通用模块 <see cref="ProviderHostContract.DeclarativeModuleId"/>，
/// 宿主进程内不再保留声明式引擎副本。
///
/// 安全口径：widget/packages/ 目录内即视为操作者自行安装的本地内容，不做签名/信任校验；
/// 约束由 manifest 声明、WidgetSpecLinter 静态校验与宿主作用域/效果分发约束。
/// 加载只做必要的形式检查：
///   1. manifest.Id 非空
///   2. manifest.MinCoreAbi &lt;= 当前 ABI
///   3. 通过 WidgetSpecLinter（ui 必填、entry 必须为空、字段合法）
/// </summary>
internal sealed partial class WidgetRegistry : IDisposable
{
    private sealed class PackageTemplate
    {
        public required WidgetPackageManifest Manifest { get; init; }
        /// <summary>自带 provider 的实现文件路径（native）；为空表示由 provider-host 承载（module / declarative）。</summary>
        public string? ProviderExePath { get; init; }
        /// <summary>
        /// 共享底座 provider-host.exe 的指派模块 id：官方 module 载体为 manifest.id，
        /// 声明式插件为 <see cref="ProviderHostContract.DeclarativeModuleId"/>。
        /// 非空时宿主拉起 provider-host.exe 并传 --module &lt;id&gt;，与 native 同走 ExternalProvider 管道。
        /// </summary>
        public string? ModuleId { get; init; }
        /// <summary>包级只读资源存储（R1，zip 或开发目录）；实例窗口按 asset 引用读取图片。</summary>
        public PackageAssetStore? Assets { get; init; }
        /// <summary>包自身声明的图标别名映射（manifest.icons，R1b）；未命中时回退到内置图标包。</summary>
        public IReadOnlyDictionary<string, string>? Icons { get; init; }
    }

    private readonly Dictionary<string, PackageTemplate> _templates = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _errors = new();
    private readonly List<SettingsTabPlugin> _settingsPlugins = new();
    private readonly WidgetHostContext _hostContext;
    private readonly Action<string> _log;
    private readonly string _widgetsRoot;
    private bool _disposed;

    /// <summary>设置页插件（manifest.tab 非空）：来自 widget/builtin（内置页面包）与 widget/packages（第三方设置插件）。</summary>
    public sealed record SettingsTabPlugin(WidgetPackageManifest Manifest, string? ModuleId, string? ProviderExePath, PackageAssetStore? Assets);

    /// <summary>设置页插件清单的最小字段集（AOT 安全：走源生成，不用反射序列化）。</summary>
    private sealed class SettingsManifestDto
    {
        public string? Id { get; set; } = "";
        public string? Name { get; set; } = "";
        public string? Kind { get; set; } = "";
        public string? Tab { get; set; } = "";
        public string? Version { get; set; } = "1.0.0";
        public int MinCoreAbi { get; set; } = WidgetAbi.Version;
        public int Columns { get; set; } = 3;
        public int Rows { get; set; } = 2;
        public int IntervalMs { get; set; } = 2000;
        public string? Title { get; set; } = "";
        public string? Icon { get; set; } = "";
        public string? Description { get; set; }
        public string? Author { get; set; }
        public bool ShowSettingsButton { get; set; } = true;
        public WidgetProviderSpec? Provider { get; set; }
        public Dictionary<string, string>? Texts { get; set; }
    }

    [System.Text.Json.Serialization.JsonSourceGenerationOptions(
        PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
        AllowTrailingCommas = true)]
    [System.Text.Json.Serialization.JsonSerializable(typeof(SettingsManifestDto))]
    private partial class SettingsManifestJsonContext : System.Text.Json.Serialization.JsonSerializerContext
    {
    }

    /// <summary>
    /// 共享底座 provider-host.exe 的路径（widget\providers\ 下）。module 与声明式载体都依赖它；
    /// 缺失时明确报「provider-host 不可用」，不静默降级。
    /// </summary>
    public string? ProviderHostPath { get; }

    public IReadOnlyList<string> LoadErrors => _errors;
    public string WidgetsRoot => _widgetsRoot;

    public WidgetRegistry(string appDirectory, WidgetHostContext hostContext, Action<string>? log = null)
    {
        _hostContext = hostContext;
        _log = log ?? (_ => { });
        _widgetsRoot = ConfigPaths.WidgetPackagesDirectory;
        string hostExe = ConfigPaths.ProviderHostFile;
        ProviderHostPath = File.Exists(hostExe) ? hostExe : null;
        // 内置图标包优先加载（R1b）：宿主与核心不含图标内容，缺失时仅记录错误并按占位降级。
        IconRegistry.Instance.EnsureLoaded(_log);
    }

    /// <summary>诊断用：把 DiscoverSettingsTab 的发现结果写入宿主日志（--list-widgets 时调用，便于核对设置页插件识别）。</summary>
    public void LogSettingsTabDiscovery(string tab)
    {
        var tabs = DiscoverSettingsTab(tab);
        _log($"settings-tabs: {tabs.Count} plugin(s) for tab='{tab}'");
        foreach (var t in tabs)
            _log($"  - {t.Manifest.Id} name='{t.Manifest.Name}' kind='{t.Manifest.Kind}' module={t.ModuleId ?? ""} exe={t.ProviderExePath ?? ""}");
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
        return _templates.Count;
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
            var assetIssues = WidgetSpecLinter.ValidateZipAssets(packagePath, manifest);
            if (assetIssues.Count > 0)
            {
                foreach (var e in assetIssues) _errors.Add($"{name}: {e}");
                _log($"package {name} rejected by asset audit: {string.Join("; ", assetIssues)}");
                return;
            }

            var provider = ResolveProvider(manifest, name, zipEntry => ReadZipEntry(packagePath, zipEntry));
            if (provider.Rejected) return;
            _templates[manifest.Id] = new PackageTemplate
            {
                Manifest = manifest,
                ProviderExePath = provider.ExePath,
                ModuleId = provider.ModuleId,
                Assets = PackageAssetStore.ForZip(packagePath, manifest.Id),
                Icons = manifest.Icons,
            };
            // 实例由 ExternalProvider 按需创建（provider-host 或包内 provider.exe）。
            _log($"widget loaded: {manifest.Id} ({manifest.Kind}) {TierOf(provider.ModuleId, provider.ExePath)}-provider from {packagePath}");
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
            var assetIssues = WidgetSpecLinter.ValidateDirectoryAssets(dir, manifest);
            if (assetIssues.Count > 0)
            {
                foreach (var e in assetIssues) _errors.Add($"{dirName}: {e}");
                _log($"dev widget {dirName} rejected by asset audit: {string.Join("; ", assetIssues)}");
                return;
            }

            var provider = ResolveProvider(manifest, dirName,
                rel => File.Exists(Path.Combine(dir, rel)) ? File.ReadAllBytes(Path.Combine(dir, rel)) : null);
            if (provider.Rejected) return;
            _templates[manifest.Id] = new PackageTemplate
            {
                Manifest = manifest,
                ProviderExePath = provider.ExePath,
                ModuleId = provider.ModuleId,
                Assets = PackageAssetStore.ForDirectory(dir, manifest.Id),
                Icons = manifest.Icons,
            };
            _log($"widget loaded: {manifest.Id} ({manifest.Kind}) {TierOf(provider.ModuleId, provider.ExePath)}-provider from {manifestPath}");
        }
        catch (Exception ex)
        {
            _errors.Add($"{dirName}: {ex.Message}");
            _log($"dev widget {dirName} load error: {ex.Message}");
        }
    }

    /// <summary>
    /// 扫描设置页插件：widget/builtin 下的内置页面包（目录或 zip，kind = "settings" 或声明 tab）与
    /// widget/packages 中 manifest.tab 非空的已安装插件。返回 tab = 指定组的清单，按订单/ id 排序。
    /// </summary>
    public IReadOnlyList<SettingsTabPlugin> DiscoverSettingsTab(string tab)
    {
        _settingsPlugins.Clear();
        string builtinDir = ConfigPaths.WidgetBuiltinDirectory;
        if (Directory.Exists(builtinDir))
        {
            foreach (var dir in Directory.EnumerateDirectories(builtinDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                string manifestPath = Path.Combine(dir, "manifest.json");
                if (!File.Exists(manifestPath)) continue;
                TryAddSettingsTab(dir, manifestPath, null);
            }
            foreach (var zip in Directory.EnumerateFiles(builtinDir, "*" + WidgetPackageReader.Extension).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                TryAddSettingsTab(zip, zip, zip);
        }
        var seen = new HashSet<string>(_settingsPlugins.Select(p => p.Manifest.Id), StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _templates)
        {
            var m = kv.Value.Manifest;
            if (!string.Equals((m.Tab ?? "").Trim(), tab, StringComparison.OrdinalIgnoreCase)) continue;
            if (!seen.Add(m.Id)) continue; // 同 id 已由 widget/builtin 提供时不重复登记
            _settingsPlugins.Add(new SettingsTabPlugin(m, kv.Value.ModuleId, kv.Value.ProviderExePath, kv.Value.Assets));
        }
        return _settingsPlugins
            .Where(p => string.Equals((p.Manifest.Tab ?? "").Trim(), tab, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Manifest.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void TryAddSettingsTab(string path, string manifestJsonPath, string? zipPath)
    {
        try
        {
            string json = zipPath != null ? ReadZipEntryAsText(zipPath, "manifest.json") : File.ReadAllText(manifestJsonPath);
            if (json.Length == 0) return;
            var dto = System.Text.Json.JsonSerializer.Deserialize(json, SettingsManifestJsonContext.Default.SettingsManifestDto);
            if (dto == null || string.IsNullOrWhiteSpace(dto.Id)) return;
            string id = dto.Id!;
            string name = string.IsNullOrWhiteSpace(dto.Name) ? id : dto.Name!;
            string tab = (dto.Tab ?? "").Trim();
            bool isSettingsKind = string.Equals((dto.Kind ?? "").Trim(), "settings", StringComparison.OrdinalIgnoreCase);
            if (tab.Length == 0 && !isSettingsKind) return;
            if (dto.MinCoreAbi > WidgetAbi.Version) { _log($"settings {id} rejected: minCoreAbi {dto.MinCoreAbi}"); return; }
            var manifest = new WidgetPackageManifest
            {
                Id = id,
                Name = name,
                Kind = dto.Kind ?? "",
                Tab = tab,
                Version = string.IsNullOrWhiteSpace(dto.Version) ? "1.0.0" : dto.Version!,
                MinCoreAbi = dto.MinCoreAbi,
                Columns = dto.Columns,
                Rows = dto.Rows,
                IntervalMs = dto.IntervalMs,
                Ui = new WidgetFrame { Title = string.IsNullOrWhiteSpace(dto.Title) ? name : dto.Title!, Icon = dto.Icon ?? "", ShowSettingsButton = dto.ShowSettingsButton },
                Provider = dto.Provider,
                Texts = dto.Texts,
                Description = dto.Description ?? "",
                Author = dto.Author ?? "",
            };
            var provider = ResolveProvider(manifest, manifest.Id,
                rel => zipPath != null ? ReadZipEntry(zipPath, rel) : (File.Exists(Path.Combine(path, rel)) ? File.ReadAllBytes(Path.Combine(path, rel)) : null));
            if (provider.Rejected) return;
            if (_settingsPlugins.Any(p => string.Equals(p.Manifest.Id, manifest.Id, StringComparison.OrdinalIgnoreCase))) return;
            _settingsPlugins.Add(new SettingsTabPlugin(manifest, provider.ModuleId, provider.ExePath,
                zipPath != null ? PackageAssetStore.ForZip(zipPath, manifest.Id) : PackageAssetStore.ForDirectory(path, manifest.Id)));
            _log($"settings tab plugin: {manifest.Id} tab='{tab}' kind='{manifest.Kind}' from {manifestJsonPath}");
        }
        catch (Exception ex)
        {
            _log($"settings tab load error {manifestJsonPath}: {ex.Message}");
        }
    }

    private static string ReadZipEntryAsText(string zipPath, string entry)
    {
        using var fs = File.OpenRead(zipPath);
        using var za = new ZipArchive(fs, ZipArchiveMode.Read);
        var e = za.GetEntry(entry);
        if (e == null) return "";
        using var s = e.Open();
        using var r = new StreamReader(s, System.Text.Encoding.UTF8);
        return r.ReadToEnd();
    }

    /// <summary>为设置页插件创建进程外 provider（模块载体或声明式走 provider-host，native 走包内实现）。</summary>
    public ExternalProvider? CreateSettingsProvider(SettingsTabPlugin plugin, string instanceId, Action<string> log, Action<string>? onLog = null)
    {
        if (plugin.ModuleId == null && plugin.ProviderExePath == null)
        {
            _log($"settings {plugin.Manifest.Id}: no provider carrier resolved");
            return null;
        }
        if (plugin.ModuleId != null && ProviderHostPath == null)
        {
            _log($"settings {plugin.Manifest.Id}: provider-host.exe missing");
            return null;
        }
        string exe = plugin.ModuleId != null ? ProviderHostPath! : plugin.ProviderExePath!;
        string tier = TierOf(plugin.ModuleId, plugin.ProviderExePath);
        var ext = new ExternalProvider(exe,
            JsonSerializer.Serialize(plugin.Manifest, PackageJsonContext.Default.WidgetPackageManifest),
            "{}", plugin.Manifest.Version, tier, _hostContext.DpiScale, _hostContext.Theme, log,
            instanceId: instanceId, moduleId: plugin.ModuleId ?? "");
        onLog?.Invoke($"settings provider started: {plugin.Manifest.Id} ({tier})");
        return ext;
    }

    /// <summary>为一个配置实例创建进程外 provider 桥（每实例独立进程/存储文件）。</summary>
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
        // 宿主只启动进程并转发契约，不认识任何具体能力；module 与声明式载体走 provider-host，native 走包内 provider.exe。
        var descriptor = new WidgetDescriptor
        {
            Id = tpl.Manifest.Id,
            DisplayName = string.IsNullOrWhiteSpace(tpl.Manifest.Name) ? tpl.Manifest.Id : tpl.Manifest.Name,
            Kind = string.IsNullOrWhiteSpace(tpl.Manifest.Kind) ? "generic" : tpl.Manifest.Kind,
            AbiVersion = WidgetAbi.Version,
            Columns = tpl.Manifest.Columns,
            Rows = tpl.Manifest.Rows,
            IntervalMs = tpl.Manifest.IntervalMs,
        }.Normalize();
        string exePath = tpl.ModuleId != null ? ProviderHostPath! : tpl.ProviderExePath!;
        string tier = TierOf(tpl.ModuleId, tpl.ProviderExePath);
        var ext = new ExternalProvider(exePath,
            JsonSerializer.Serialize(tpl.Manifest, PackageJsonContext.Default.WidgetPackageManifest),
            JsonSerializer.Serialize(instance, ExternalProviderJsonContext.Default.WidgetInstanceConfig),
            tpl.Manifest.Version, tier, _hostContext.DpiScale, _hostContext.Theme, log,
            instanceId: cfg.Id, moduleId: tpl.ModuleId ?? "");
        var adapter = new WidgetProviderAdapter(ext, descriptor, tpl.Manifest.Version, tier,
            cfg.Columns, cfg.Rows, _hostContext.DpiScale, _hostContext.Theme, tpl.Assets, tpl.Icons);
        ext.EffectRequested += e => { e.InstanceId = cfg.Id; adapter.RequestEffect(e); };
        IWidgetComponent cmp = adapter;
        log($"external provider started: {descriptor.Id} instance={cfg.Id} ({tier})");
        if (onEffect != null) cmp.EffectRequested += onEffect;
        return cmp;
    }

    /// <summary>载体档位：声明式通用模块 / 官方业务模块 / 包内 native provider。</summary>
    private static string TierOf(string? moduleId, string? providerExePath) =>
        moduleId == ProviderHostContract.DeclarativeModuleId ? "declarative-provider"
        : moduleId != null ? "module-provider"
        : providerExePath != null ? "native-provider" : "declarative-provider";

    private readonly record struct ProviderResolution(bool Rejected, string? ExePath, string? ModuleId);

    /// <summary>
    /// 解析 manifest.provider 声明并决定载体（全部为进程外管道）：
    /// declarative/省略 → 指派 provider-host 的通用声明式模块（--module @declarative）；
    /// module  → 不解包、不落盘，指派共享底座 provider-host.exe 并传模块 id；
    /// native  → 解包自带实现文件（既有路径，零改动）。
    /// </summary>
    private ProviderResolution ResolveProvider(WidgetPackageManifest manifest, string name,
        Func<string, byte[]?> readFile)
    {
        var spec = manifest.Provider ?? new WidgetProviderSpec();
        string kind = (spec.Kind ?? "").Trim().ToLowerInvariant();
        if (kind.Length == 0 || kind == "declarative")
        {
            if (ProviderHostPath == null)
            {
                _errors.Add($"{name}: 声明式插件需要共享底座 provider-host.exe（widget\\providers 下未找到）");
                _log($"widget {name} rejected: provider-host.exe missing for declarative carrier");
                return new ProviderResolution(Rejected: true, null, null);
            }
            return new ProviderResolution(false, null, ProviderHostContract.DeclarativeModuleId);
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
            _errors.Add($"{name}: provider '{spec.Kind}' 未知实现形态（允许 declarative / native / module）");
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
    /// provider.minRuntimeVersion（三段式）与 provider-host 运行时版本的比对（版本常量单一来源：ProviderHostContract）。
    /// </summary>
    private static bool RuntimeSatisfies(string minRuntimeVersion, out string hostVersion)
    {
        hostVersion = ProviderHostContract.RuntimeVersion;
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
                Columns = m.Columns,
                Rows = m.Rows,
                IntervalMs = m.IntervalMs,
            }.Normalize();
            list.Add((d, m.Version, TierOf(kv.Value.ModuleId, kv.Value.ProviderExePath)));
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
        _templates.Clear();
    }
}
