using System.Text.Json;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Framework;

/// <summary>解析后的图标资源：来自哪个资源源（内置图标包或插件包）以及包内 assets/ 路径。</summary>
internal readonly record struct IconAsset(PackageAssetStore Store, string Asset);

/// <summary>
/// 内置图标注册表（R1b）：从 widget/builtin/dp.chrome-icons/manifest.json 读取 icons 别名映射。
/// 宿主与核心均不内置任何图标内容；图标文件随包提供，按当前主题与 DPI 出变体并着色。
/// 读取失败时不崩溃：所有未知别名解析为空，由渲染端跳过或使用占位。
/// </summary>
internal sealed class IconRegistry
{
    public const string FallbackAlias = "chrome.fallback";
    public const string AppIconAlias = "dp.app";

    public static IconRegistry Instance { get; } = new();

    private readonly Dictionary<string, IconAsset> _builtin = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private bool _attempted;
    private string _loadError = "";

    public bool IsLoaded => _builtin.Count > 0;
    public string LoadError => _loadError;
    public int Count => _builtin.Count;

    public void EnsureLoaded(Action<string>? log = null)
    {
        lock (_gate)
        {
            if (_attempted) return;
            _attempted = true;
            string dir = ConfigPaths.BuiltinIconsDirectory;
            string manifestPath = Path.Combine(dir, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                _loadError = $"builtin icon manifest missing: {manifestPath}";
                log?.Invoke(_loadError);
                return;
            }
            try
            {
                var json = File.ReadAllText(manifestPath);
                var manifest = JsonSerializer.Deserialize(json, PackageJsonContext.Default.WidgetPackageManifest);
                if (manifest?.Icons == null || manifest.Icons.Count == 0)
                {
                    _loadError = "builtin icon manifest has no icons map";
                    log?.Invoke(_loadError);
                    return;
                }
                var store = PackageAssetStore.ForDirectory(dir, string.IsNullOrWhiteSpace(manifest.Id) ? "dp.chrome-icons" : manifest.Id);
                foreach (var kv in manifest.Icons)
                {
                    string alias = (kv.Key ?? "").Trim();
                    if (alias.Length == 0) continue;
                    if (!WidgetAssetRef.TryNormalize(kv.Value, out string asset, out _)) continue;
                    if (!store.Exists(asset)) continue;
                    _builtin[alias] = new IconAsset(store, asset);
                }
                if (_builtin.Count == 0) _loadError = "builtin icon manifest resolved no usable icons";
            }
            catch (Exception ex)
            {
                _loadError = "builtin icon load failed: " + ex.Message;
                log?.Invoke(_loadError);
            }
        }
    }

    public bool TryGet(string alias, out IconAsset asset)
    {
        EnsureLoaded();
        return _builtin.TryGetValue((alias ?? "").Trim(), out asset);
    }
}

/// <summary>
/// 单个窗口/组件的图标解析器：优先插件包自身 manifest.icons，再回退内置图标包，最后回退 chrome.fallback。
/// 每次解析返回确定性的位图缓存键（同一资源源 + 变体 + 着色 → 同一键），窗口负责预加载，渲染器按同一键取位图。
/// </summary>
internal sealed class IconResolver
{
    private readonly PackageAssetStore? _ownStore;
    private readonly IReadOnlyDictionary<string, string>? _ownIcons;
    /// <summary>当前图标包（theme/icons/*.zip，kind=icons）；null 表示仅用内置图标包。</summary>
    private readonly Host.Services.ThemePackSnapshot? _pack;

    public IconResolver(PackageAssetStore? ownStore = null, IReadOnlyDictionary<string, string>? ownIcons = null,
        Host.Services.ThemePackSnapshot? pack = null)
    {
        _ownStore = ownStore;
        _ownIcons = ownIcons;
        _pack = pack;
    }

    /// <summary>没有插件包上下文的窗口（内置文件夹托盘、对话框）只使用内置图标包。</summary>
    public static IconResolver BuiltinOnly { get; } = new();

    public static IconResolver For(IWidgetComponent? component, Host.Services.ThemePackSnapshot? iconPack = null)
        => component == null ? WithIconPack(iconPack) : new IconResolver(component.Assets, component.PackageIcons, iconPack);

    /// <summary>对话框/内置托盘使用的解析器：当前图标包 → 内置图标包 → chrome.fallback。</summary>
    public static IconResolver WithIconPack(Host.Services.ThemePackSnapshot? iconPack)
        => iconPack == null ? BuiltinOnly : new IconResolver(null, null, iconPack);

    public bool TryResolve(string alias, out IconAsset asset)
    {
        string key = (alias ?? "").Trim();
        if (key.Length > 0 && _ownStore != null && _ownIcons != null
            && _ownIcons.TryGetValue(key, out var ownAsset)
            && WidgetAssetRef.TryNormalize(ownAsset, out string normalized, out _)
            && _ownStore.Exists(normalized))
        {
            asset = new IconAsset(_ownStore, normalized);
            return true;
        }
        // 主题图标层：当前图标包（dp.app 原色应用标识不覆盖）。
        if (key.Length > 0 && _pack != null
            && !string.Equals(key, IconRegistry.AppIconAlias, StringComparison.OrdinalIgnoreCase)
            && _pack.Icons.TryGetValue(key, out var packAsset)
            && WidgetAssetRef.TryNormalize(packAsset, out string packNormalized, out _)
            && _pack.Store.Exists(packNormalized))
        {
            asset = new IconAsset(_pack.Store, packNormalized);
            return true;
        }
        if (key.Length > 0 && IconRegistry.Instance.TryGet(key, out asset)) return true;
        if (IconRegistry.Instance.TryGet(IconRegistry.FallbackAlias, out asset)) return true;
        asset = default;
        return false;
    }
}

/// <summary>图标着色取值（与渲染器画刷颜色同源；0 = 不着色）。</summary>
internal static class IconTints
{
    /// <summary>原色应用标识（不经主题着色，与 app.ico / 任务栏托盘图标同源）。</summary>
    public static bool IsColorIcon(string? alias)
        => string.Equals((alias ?? "").Trim(), IconRegistry.AppIconAlias, StringComparison.OrdinalIgnoreCase);

    public static uint ForAlias(string? alias, uint defaultTint)
        => IsColorIcon(alias) ? 0u : defaultTint;

    public static uint Primary(bool light) => light ? 0x1B1B1Bu : 0xFFFFFFu;
    public static uint IconDefault(bool light) => light ? 0x2B313Cu : 0xE6EAF2u;
    public static uint Secondary(bool light) => light ? 0x5B616Bu : 0xA9B0BCu;
    public static uint Error(bool light) => light ? 0xC42B1Cu : 0xFF99A4u;
    public const uint White = 0xFFFFFFu;

    /// <summary>
    /// 通用语义着色令牌 → RGB（0 = 不着色）：text / muted / accent / error（与控件 Tone、图片 Tint 同义）。
    /// 宿主各窗口（托盘、设置页）共用同一映射，避免三份重复 switch。
    /// </summary>
    public static uint Resolve(string? tint, bool light, byte accentR, byte accentG, byte accentB)
    {
        switch ((tint ?? "").Trim().ToLowerInvariant())
        {
            case "text": return Primary(light);
            case "muted": return Secondary(light);
            case "accent": return ((uint)accentR << 16) | ((uint)accentG << 8) | accentB;
            case "error": return Error(light);
            default: return 0;
        }
    }
}

/// <summary>资源变体 + 着色的位图缓存键（窗口预加载与渲染器查找共用同一算法）。</summary>
internal static class IconKeys
{
    public static bool TryBuild(IconResolver? resolver, string alias, double dpiScale, bool isLight, uint tintRgb,
        out string key, out IconAsset asset, out string resolvedAsset)
    {
        key = "";
        asset = default;
        resolvedAsset = "";
        if (resolver == null) return false;
        if (!resolver.TryResolve(alias, out asset)) return false;
        string? resolved = asset.Store.ResolveVariant(asset.Asset, dpiScale, isLight);
        if (resolved == null) return false;
        resolvedAsset = resolved;
        key = BuildAssetKey(asset.Store.Id, resolved, tintRgb);
        return true;
    }

    /// <summary>资源位图缓存键（窗口 / 设置页 / 主题图缓存共用）：asset:{包id}:{变体路径}:{着色|none}。</summary>
    public static string BuildAssetKey(string storeId, string resolvedAsset, uint tintRgb)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"asset:{storeId}:{resolvedAsset}:{(tintRgb == 0 ? "none" : tintRgb.ToString("X6"))}");
}
