using System.IO;
using DesktopPallet.Core;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Widgets;

namespace DesktopPallet.Host.Services;

/// <summary>一个已发现并通过校验的主题包（图标包或背景包）。</summary>
internal sealed class ThemePackInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public string Description { get; init; } = "";
    public string Kind { get; init; } = "";
    public string FilePath { get; init; } = "";
    public long Stamp { get; init; }
    /// <summary>资源源标识（含内容戳，包文件被替换后缓存键自动失效）。</summary>
    public string CacheId => $"{Id}@{Stamp:X}";
}

/// <summary>一个已加载的主题包快照：清单 + 只读资源存储。</summary>
internal sealed class ThemePackSnapshot
{
    public ThemePackInfo Info { get; init; } = new();
    public ThemePackManifest Manifest { get; init; } = new();
    public PackageAssetStore Store { get; init; } = null!;
    /// <summary>图标包：别名 → 规范化后的 assets/ 路径。</summary>
    public IReadOnlyDictionary<string, string> Icons { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 主题包服务（全局单例）：扫描 theme/icons 与 theme/backgrounds，校验并按配置解析当前生效的
/// 图标包与背景包；任一选择变化后广播 Changed，由宿主刷新全部托盘实例与已打开对话框。
/// </summary>
internal sealed class ThemePackageService
{
    public static ThemePackageService Shared { get; } = new();

    private readonly object _gate = new();
    private List<ThemePackInfo> _iconPacks = new();
    private List<ThemePackInfo> _bgPacks = new();
    private readonly Dictionary<string, ThemePackSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private ThemePackSnapshot? _activeIcon;
    private ThemePackSnapshot? _activeBackground;
    private bool _scanned;

    /// <summary>当前选中的图标包 / 背景包发生变化（UI 线程事件）。</summary>
    public event Action? Changed;

    private ThemePackageService() { }

    public IReadOnlyList<ThemePackInfo> IconPacks { get { lock (_gate) return _iconPacks; } }
    public IReadOnlyList<ThemePackInfo> BackgroundPacks { get { lock (_gate) return _bgPacks; } }
    public ThemePackSnapshot? ActiveIcon { get { lock (_gate) return _activeIcon; } }
    public ThemePackSnapshot? ActiveBackground { get { lock (_gate) return _activeBackground; } }
    public string ActiveIconId => ActiveIcon?.Info.Id ?? "";
    public string ActiveBackgroundId => ActiveBackground?.Info.Id ?? "";

    /// <summary>按 id 取图标包快照（不存在/校验失败返回 null）。</summary>
    public ThemePackSnapshot? GetIconSnapshot(string id) => GetOrLoad(ThemePacks.KindIcons, id);
    /// <summary>按 id 取背景包快照（不存在/校验失败返回 null）。</summary>
    public ThemePackSnapshot? GetBackgroundSnapshot(string id) => GetOrLoad(ThemePacks.KindBackground, id);

    private static void Log(string message)
    {
        try { Program.AppendHostLog(message); } catch { }
    }

    /// <summary>启动初始化：扫描目录并按配置解析当前包（不广播）。</summary>
    public void Initialize()
    {
        Scan();
        AppConfig cfg;
        try { cfg = new ConfigStore().Load(); }
        catch { cfg = new AppConfig(); }
        ApplyConfig(cfg);
    }

    /// <summary>重新扫描目录并加载当前配置选中的包（供配置重载与对话框打开时调用）。</summary>
    public bool SyncFromConfig(AppConfig cfg)
    {
        Scan();
        return ApplyConfig(cfg);
    }

    /// <summary>重新扫描目录（供对话框打开/激活时读取最新包列表）。</summary>
    public void Rescan()
    {
        Scan();
        RefreshSnapshotsFromManifest();
    }

    /// <summary>选中某个包并持久化到 config.json；成功返回 true 并广播 Changed。</summary>
    public bool Select(string kind, string packId)
    {
        try
        {
            var store = new ConfigStore();
            var cfg = store.Load();
            if (string.Equals(kind, ThemePacks.KindIcons, StringComparison.OrdinalIgnoreCase))
                cfg.IconPackId = packId;
            else
                cfg.BackgroundPackId = packId;
            cfg.Normalize();
            store.Save(cfg);
            ApplyConfig(cfg);
            Changed?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            Log("theme-select-fail: " + ex.Message);
            return false;
        }
    }

    private void Scan()
    {
        lock (_gate)
        {
            _iconPacks = ScanDirectory(ConfigPaths.ThemeIconsDirectory, ThemePacks.KindIcons);
            _bgPacks = ScanDirectory(ConfigPaths.ThemeBackgroundsDirectory, ThemePacks.KindBackground);
            _scanned = true;
        }
    }

    private static List<ThemePackInfo> ScanDirectory(string dir, string kind)
    {
        var list = new List<ThemePackInfo>();
        try
        {
            if (!Directory.Exists(dir)) return list;
            var files = Directory.GetFiles(dir, "*.zip", SearchOption.TopDirectoryOnly);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                if (!ThemePackReader.TryRead(file, kind, out var m, out var err))
                {
                    Log($"theme-skip: {Path.GetFileName(file)}: {err}");
                    continue;
                }
                if (!seen.Add(m.Id))
                {
                    Log($"theme-skip: {Path.GetFileName(file)}: duplicate id {m.Id}");
                    continue;
                }
                FileInfo fi;
                try { fi = new FileInfo(file); } catch { continue; }
                list.Add(new ThemePackInfo
                {
                    Id = m.Id,
                    Name = m.Name,
                    Version = m.Version,
                    Description = m.Description ?? "",
                    Kind = kind,
                    FilePath = file,
                    Stamp = fi.Length ^ fi.LastWriteTimeUtc.Ticks,
                });
            }
        }
        catch (Exception ex)
        {
            Log($"theme-scan-fail({kind}): {ex.Message}");
        }
        return list;
    }

    private ThemePackSnapshot? GetOrLoad(string kind, string id)
    {
        ThemePackInfo? info;
        lock (_gate)
        {
            var list = kind == ThemePacks.KindIcons ? _iconPacks : _bgPacks;
            info = list.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        }
        if (info == null) return null;
        lock (_gate)
        {
            if (_snapshots.TryGetValue(info.CacheId, out var existing)) return existing;
        }
        if (!ThemePackReader.TryRead(info.FilePath, kind, out var manifest, out var err))
        {
            Log($"theme-load-fail: {Path.GetFileName(info.FilePath)}: {err}");
            return null;
        }
        var snapshot = new ThemePackSnapshot
        {
            Info = info,
            Manifest = manifest,
            Store = PackageAssetStore.ForZip(info.FilePath, info.CacheId),
            Icons = manifest.Icons ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        };
        lock (_gate)
        {
            _snapshots[info.CacheId] = snapshot;
            // 清理同 id 的旧内容戳快照
            foreach (var key in _snapshots.Keys.Where(k => k.StartsWith(info.Id + "@", StringComparison.OrdinalIgnoreCase)
                         && !string.Equals(k, info.CacheId, StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                _snapshots.Remove(key);
            }
        }
        return snapshot;
    }

    private void RefreshSnapshotsFromManifest()
    {
        // 包列表变化时按当前生效 id 重新解析快照（不广播，避免在对话框打开时递归刷新）。
        ThemePackSnapshot? icon = null, bg = null;
        string iconId, bgId;
        lock (_gate)
        {
            iconId = _activeIcon?.Info.Id ?? ThemePacks.DefaultIconPackId;
            bgId = _activeBackground?.Info.Id ?? ThemePacks.DefaultBackgroundPackId;
        }
        icon = GetOrLoad(ThemePacks.KindIcons, iconId);
        bg = GetOrLoad(ThemePacks.KindBackground, bgId);
        lock (_gate)
        {
            if (icon != null) _activeIcon = icon;
            if (bg != null) _activeBackground = bg;
        }
    }

    private bool ApplyConfig(AppConfig cfg)
    {
        string wantIcon = string.IsNullOrWhiteSpace(cfg.IconPackId) ? ThemePacks.DefaultIconPackId : cfg.IconPackId.Trim();
        string wantBg = string.IsNullOrWhiteSpace(cfg.BackgroundPackId) ? ThemePacks.DefaultBackgroundPackId : cfg.BackgroundPackId.Trim();
        if (!_scanned) Scan();
        var newIcon = GetOrLoad(ThemePacks.KindIcons, wantIcon);
        if (newIcon == null)
        {
            Log($"theme-missing(icon): {wantIcon}; fallback to host built-in icons");
            newIcon = GetOrLoad(ThemePacks.KindIcons, ThemePacks.DefaultIconPackId);
        }
        var newBg = GetOrLoad(ThemePacks.KindBackground, wantBg);
        if (newBg == null)
        {
            Log($"theme-missing(background): {wantBg}; fallback to host default panel");
            newBg = GetOrLoad(ThemePacks.KindBackground, ThemePacks.DefaultBackgroundPackId);
        }
        lock (_gate)
        {
            bool changed = !ReferenceEquals(_activeIcon, newIcon) || !ReferenceEquals(_activeBackground, newBg);
            _activeIcon = newIcon;
            _activeBackground = newBg;
            return changed;
        }
    }
}

/// <summary>
/// 主题图片解码缓存（按内容戳资源源 + 变体 + 着色缓存解码后的托管位图；D2D 位图由各窗口渲染器按同一键注入）。
/// 背景大图与列表缩略图共用；解码走 WIC（IconLoader.DecodeAssetSync），失败返回 null 并保持界面降级。
/// </summary>
internal static class ThemeImageCache
{
    private static readonly Dictionary<string, IconBitmap?> Cache = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    public static bool TryGet(ThemePackSnapshot pack, string asset, double dpiScale, bool isLight, uint tintRgb, int maxSize,
        out string key, out string resolved, out IconBitmap? bitmap)
    {
        key = "";
        resolved = "";
        bitmap = null;
        if (string.IsNullOrWhiteSpace(asset)) return false;
        string? res = pack.Store.ResolveVariant(asset, dpiScale, isLight);
        if (res == null) return false;
        resolved = res;
        key = $"asset:{pack.Store.Id}:{res}:{(tintRgb == 0 ? "none" : tintRgb.ToString("X6"))}";
        lock (Gate)
        {
            if (Cache.TryGetValue(key, out bitmap)) return bitmap != null;
        }
        IconBitmap? decoded = null;
        try
        {
            byte[]? bytes = pack.Store.Read(res);
            if (bytes != null) decoded = IconLoader.DecodeAssetSync(bytes, maxSize, tintRgb, out _);
        }
        catch
        {
            decoded = null;
        }
        lock (Gate)
        {
            Cache[key] = decoded;
        }
        bitmap = decoded;
        return decoded != null;
    }
}
