using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 组件注册中心（v3）：扫描 widgets/ 下的签名脚本包，验签、信任、哈希校验后登记。
/// 注册期不执行任何脚本、不启动 Host 子进程；首次使用时由 ScriptWidgetComponent 懒加载。
///
/// 安全边界：
///   1. 包必须携带有效签名（manifest.json 原始字节 + publisher.pub 验证通过）
///   2. 公钥指纹必须位于信任列表，或由 trustPrompt 首次提示确认
///   3. manifest.MinCoreAbi 必须 &lt;= 当前 ABI
///   4. 包内 widget.js 的 SHA-256 必须与 manifest.EntrySha256 一致
///   5. 入口必须是 .js 脚本；v2 原生 DLL 包一律拒绝
/// </summary>
internal sealed class WidgetRegistry : IDisposable
{
    private readonly Dictionary<string, IWidgetComponent> _components = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _errors = new();
    private readonly WidgetHostContext _hostContext;
    private readonly Action<string> _log;
    private readonly string _appDirectory;
    private readonly string _widgetsRoot;
    private readonly bool _allowUnsigned;
    private readonly WidgetTrustStore? _trustStore;
    private readonly Func<string, string, bool>? _trustPrompt;
    private bool _disposed;

    public IReadOnlyDictionary<string, IWidgetComponent> Components => _components;
    public IReadOnlyList<string> LoadErrors => _errors;
    public string WidgetsRoot => _widgetsRoot;

    public WidgetRegistry(string appDirectory, WidgetHostContext hostContext, Action<string>? log = null,
        bool allowUnsigned = false, WidgetTrustStore? trustStore = null,
        Func<string, string, bool>? trustPrompt = null)
    {
        _appDirectory = appDirectory;
        _hostContext = hostContext;
        _log = log ?? (_ => { });
        _widgetsRoot = Path.Combine(appDirectory, WidgetAbi.WidgetsDirectory);
        _allowUnsigned = allowUnsigned;
        _trustStore = trustStore;
        _trustPrompt = trustPrompt;
    }

    /// <summary>扫描 widgets/ 下的签名脚本包并登记（不执行脚本、不启动 Host）。</summary>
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

        // 开发模式：加载 widgets/<id>/widget.js 裸脚本目录
        if (_allowUnsigned)
        {
            foreach (var dir in Directory.EnumerateDirectories(_widgetsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var scriptPath = Path.Combine(dir, "widget.js");
                if (File.Exists(scriptPath)) LoadDevDirectory(dir, scriptPath);
            }
        }
        return _components.Count;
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
            if (!contents.VerifySignature())
            {
                _errors.Add($"{name}: signature invalid");
                _log($"package {name} rejected: invalid signature");
                return;
            }
            if (!EnsureTrusted(contents, manifest, name)) return;

            string entry = manifest.Entry;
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
            string actualSha = Convert.ToHexString(SHA256.HashData(entryBytes)).ToLowerInvariant();
            if (!string.Equals(actualSha, manifest.EntrySha256, StringComparison.OrdinalIgnoreCase))
            {
                _errors.Add($"{name}: script hash mismatch");
                _log($"package {name} rejected: entry hash mismatch");
                return;
            }

            string script = Encoding.UTF8.GetString(entryBytes);
            var component = ScriptWidgetComponent.TryCreate(manifest, script, _hostContext, contents.Fingerprint, _log);
            if (component == null) return;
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
        string id = Path.GetFileName(dir);
        var manifest = new WidgetPackageManifest
        {
            Id = id,
            Name = id,
            Version = "0.0.0-dev",
            Kind = "generic",
            Entry = "widget.js",
            MinCoreAbi = WidgetAbi.MinSupportedVersion,
            Capabilities = WidgetCapability.Render | WidgetCapability.Interact | WidgetCapability.Timer
                | WidgetCapability.Theme | WidgetCapability.System,
        };
        try
        {
            var component = ScriptWidgetComponent.TryCreate(manifest, File.ReadAllText(scriptPath), _hostContext, "", _log);
            if (component != null) RegisterComponent(component, scriptPath);
        }
        catch (Exception ex)
        {
            _errors.Add($"{id}: {ex.Message}");
            _log($"dev widget {id} load error: {ex.Message}");
        }
    }

    private bool EnsureTrusted(WidgetPackageContents contents, WidgetPackageManifest manifest, string name)
    {
        bool trusted = _trustStore?.IsTrusted(contents.PublicKeyBase64) == true;
        if (trusted) return true;

        if (_trustPrompt != null && _trustPrompt(contents.Fingerprint, manifest.Publisher ?? ""))
        {
            _trustStore?.AddTrusted(contents.PublicKeyBase64, manifest.Publisher ?? "");
            _log($"trusted publisher on first use: {contents.Fingerprint} ({manifest.Publisher})");
            return true;
        }

        _errors.Add($"{name}: untrusted publisher {contents.Fingerprint} ({manifest.Publisher}); use --trust-key to trust it");
        _log($"package {name} rejected: untrusted publisher {contents.Fingerprint}");
        return false;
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var c in _components.Values)
        {
            try { c.Dispose(); } catch { }
        }
        _components.Clear();
    }
}
