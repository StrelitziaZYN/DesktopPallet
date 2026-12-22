using System.Text;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 组件注册中心（v3）：扫描 widgets/ 下的 .zip 脚本包与 &lt;id&gt;/widget.js 开发目录并登记。
/// 注册期不执行任何脚本、不启动 Host 子进程；首次使用时由 ScriptWidgetComponent 懒加载。
///
/// 安全口径：widgets/ 目录内即视为操作者自行安装的本地内容，不做签名/信任校验；
/// 约束由运行期的能力门控（manifest 显式声明 + hostContext 授予）与 Core 作用域校验提供。
/// 加载只做必要的形式检查：
///   1. manifest.Id 非空
///   2. manifest.MinCoreAbi &lt;= 当前 ABI
///   3. 入口必须是 .js 脚本且存在（v2 原生 DLL 包拒绝）
/// </summary>
internal sealed class WidgetRegistry : IDisposable
{
    private sealed class PackageTemplate
    {
        public required WidgetPackageManifest Manifest { get; init; }
        /// <summary>脚本扩展源码；纯声明式插件（ui 非空且无入口脚本）为空串。</summary>
        public required string Script { get; init; }
        public bool IsDeclarative => Manifest.Ui != null && Script.Length == 0;
    }

    private readonly Dictionary<string, IWidgetComponent> _components = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PackageTemplate> _templates = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _errors = new();
    private readonly WidgetHostContext _hostContext;
    private readonly Action<string> _log;
    private readonly string _appDirectory;
    private readonly string _widgetsRoot;
    private bool _disposed;

    public IReadOnlyDictionary<string, IWidgetComponent> Components => _components;
    public IReadOnlyList<string> LoadErrors => _errors;
    public string WidgetsRoot => _widgetsRoot;

    public WidgetRegistry(string appDirectory, WidgetHostContext hostContext, Action<string>? log = null)
    {
        _appDirectory = appDirectory;
        _hostContext = hostContext;
        _log = log ?? (_ => { });
        _widgetsRoot = Path.Combine(appDirectory, WidgetAbi.WidgetsDirectory);
    }

    /// <summary>扫描 widgets/ 下的 .zip 包与开发目录并登记（不执行脚本、不启动 Host）。</summary>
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

        // 开发目录形态：widgets/<id>/widget.js 或 widgets/<id>/manifest.json（跳过 config 配置目录），始终加载
        foreach (var dir in Directory.EnumerateDirectories(_widgetsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            if (string.Equals(Path.GetFileName(dir), "config", StringComparison.OrdinalIgnoreCase)) continue;
            var scriptPath = Path.Combine(dir, "widget.js");
            bool hasManifest = File.Exists(Path.Combine(dir, "manifest.json"));
            if (File.Exists(scriptPath) || hasManifest) LoadDevDirectory(dir, scriptPath);
        }
        return _components.Count;
    }

    /// <summary>按 manifest 是否有 ui 选择组件类型：声明式（宿主直渲染，无脚本）或脚本组件。</summary>
    private IWidgetComponent? CreateComponent(WidgetPackageManifest manifest, string script)
    {
        if (manifest.Ui != null && script.Length == 0)
            return DeclarativeWidgetComponent.TryCreate(manifest, _hostContext, _log);
        return ScriptWidgetComponent.TryCreate(manifest, script, _hostContext, _log);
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

            string entry = manifest.Entry ?? "";
            string script = "";
            if (entry.Length > 0)
            {
                if (!entry.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
                {
                    _errors.Add($"{name}: v3 requires a .js entry (legacy native DLL packages are not supported)");
                    _log($"package {name} rejected: non-script entry '{entry}'");
                    return;
                }
                byte[] entryBytes = contents.ReadEntryBytes(entry);
                if (entryBytes.Length == 0)
                {
                    _errors.Add($"{name}: missing entry {entry}");
                    return;
                }
                script = Encoding.UTF8.GetString(entryBytes);
            }

            _templates[manifest.Id] = new PackageTemplate { Manifest = manifest, Script = script };
            var component = CreateComponent(manifest, script);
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

    private void LoadDevDirectory(string dir, string scriptPath)
    {
        string dirName = Path.GetFileName(dir);
        try
        {
            WidgetPackageManifest manifest;
            string manifestPath = Path.Combine(dir, "manifest.json");
            bool hasScript = File.Exists(scriptPath);
            if (File.Exists(manifestPath))
            {
                var json = File.ReadAllText(manifestPath);
                manifest = System.Text.Json.JsonSerializer.Deserialize(json, PackageJsonContext.Default.WidgetPackageManifest)
                    ?? throw new InvalidDataException("manifest.json invalid");
                if (string.IsNullOrWhiteSpace(manifest.Id)) manifest.Id = dirName;
                if (string.IsNullOrWhiteSpace(manifest.Name)) manifest.Name = manifest.Id;
                if (hasScript) manifest.Entry = "widget.js";
                else if (manifest.Ui != null) manifest.Entry = "";
                else if (manifest.Entry == "widget.js") manifest.Entry = "";
            }
            else
            {
                manifest = new WidgetPackageManifest
                {
                    Id = dirName,
                    Name = dirName,
                    Version = "0.0.0-dev",
                    Kind = "generic",
                    Entry = hasScript ? "widget.js" : "",
                    MinCoreAbi = WidgetAbi.MinSupportedVersion,
                    Capabilities = WidgetCapability.Render | WidgetCapability.Interact | WidgetCapability.Timer
                        | WidgetCapability.Theme | WidgetCapability.System,
                };
            }
            if (manifest.MinCoreAbi > WidgetAbi.Version)
            {
                _errors.Add($"{dirName}: requires core ABI {manifest.MinCoreAbi} > {WidgetAbi.Version}");
                _log($"dev widget {dirName} rejected: minCoreAbi {manifest.MinCoreAbi}");
                return;
            }
            if (RejectLintErrors(manifest, dirName)) return;

            string script = hasScript ? File.ReadAllText(scriptPath) : "";
            _templates[manifest.Id] = new PackageTemplate { Manifest = manifest, Script = script };
            var component = CreateComponent(manifest, script);
            if (component != null) RegisterComponent(component, hasScript ? scriptPath : manifestPath);
        }
        catch (Exception ex)
        {
            _errors.Add($"{dirName}: {ex.Message}");
            _log($"dev widget {dirName} load error: {ex.Message}");
        }
    }

    /// <summary>为一个配置实例创建独立组件（每实例独立 runtime/作用域/存储文件）；声明式插件直接由宿主实例化。</summary>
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
        IWidgetComponent? cmp = tpl.IsDeclarative
            ? DeclarativeWidgetComponent.TryCreateInstance(tpl.Manifest, _hostContext, instance, log)
            : ScriptWidgetComponent.TryCreateInstance(tpl.Manifest, tpl.Script, _hostContext, instance, log);
        if (cmp != null && onEffect != null) cmp.EffectRequested += onEffect;
        return cmp;
    }

    /// <summary>是否为纯声明式插件（组件管理/新建托盘展示用）。</summary>
    public bool IsDeclarative(string id) => _templates.TryGetValue(id, out var tpl) && tpl.IsDeclarative;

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
