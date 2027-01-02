using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Services;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 宿主服务通道（页面包专用，唯一的宿主 ↔ 页面 provider 数据/动作桥）：
///   BuildState  : 把宿主只读服务（应用信息 / 舞台度量 / 组件与实例 / 主题包）打包成 PageHostState 快照下发；
///   DispatchEffect : 执行页面 provider 请求的宿主动作（PageEffects.*），完成后刷新快照并驱动托盘重载。
/// 快照按 500ms 节流缓存；组件/实例数据每次重建读取宿主配置与窗口状态，页面 provider 自身不接触宿主内部对象。
/// </summary>
internal static class PageServices
{
    private const long CacheTtlMs = 500;
    private static readonly object Gate = new();
    private static HostActions? _actions;
    private static Action<string>? _log;
    private static PageHostState? _cache;
    private static long _cacheAt;

    public static void Configure(HostActions actions, Action<string> log)
    {
        _actions = actions;
        _log = log;
        Invalidate();
    }

    public static void Invalidate()
    {
        lock (Gate)
        {
            _cache = null;
        }
    }

    /// <summary>构造某一页面当前帧的宿主服务快照（窗口尺寸为本窗口客户区物理像素）。</summary>
    public static PageHostState BuildState(float width, float height, string pageId)
    {
        PageHostState baseState;
        lock (Gate)
        {
            long now = Environment.TickCount64;
            if (_cache == null || now - _cacheAt > CacheTtlMs)
            {
                _cache = BuildBase();
                _cacheAt = now;
            }
            baseState = _cache;
        }
        return new PageHostState
        {
            Version = baseState.Version,
            IsLight = baseState.IsLight,
            ThemeMode = baseState.ThemeMode,
            PageId = pageId,
            Window = new PageWindowInfo { Width = width, Height = height },
            Metrics = baseState.Metrics,
            Widgets = baseState.Widgets,
            Themes = baseState.Themes,
        };
    }

    private static PageHostState BuildBase()
    {
        var metrics = Catalog.Shared.Metrics;
        double dpiScale = Math.Max(0.5, Catalog.Shared.Dpi / 96.0);
        var state = new PageHostState
        {
            Version = AppVersion(),
            IsLight = Catalog.Shared.Theme.IsLight,
            ThemeMode = Catalog.Shared.Config.ThemeMode,
            Metrics = new PageMetricsInfo
            {
                CellWidth = metrics.CellWidth,
                CellHeight = metrics.CellHeight,
                ExtX = WidgetGeometry.ExtX(metrics),
                ExtY = WidgetGeometry.ExtY(metrics),
                ChromeScale = (float)metrics.ChromeScale(dpiScale),
            },
        };

        var actions = _actions;
        if (actions != null)
        {
            try
            {
                var items = actions.LoadItems();
                foreach (var it in items)
                {
                    state.Widgets.Items.Add(new PageWidgetItem
                    {
                        Id = it.Id,
                        Name = it.Name,
                        Kind = it.Kind,
                        Version = it.Version,
                        Tier = it.IsolationTier,
                        Enabled = it.Enabled,
                        Columns = it.Columns,
                        Rows = it.Rows,
                        InstanceCount = it.InstanceCount,
                        RunningCount = it.RunningCount,
                    });
                }
                foreach (var it in items)
                {
                    try
                    {
                        foreach (var inst in actions.LoadInstances(it.Id))
                        {
                            state.Widgets.Instances.Add(new PageWidgetInstance
                            {
                                Id = inst.Id,
                                Name = inst.Name,
                                Detail = inst.Detail,
                                Resource = inst.Resource,
                                Running = inst.Running,
                                WidgetId = inst.WidgetId,
                            });
                        }
                    }
                    catch
                    {
                        // 单个组件的实例读取失败不影响其它行
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke("page-state-widgets: " + ex.Message);
            }
        }

        try
        {
            var svc = ThemePackageService.Shared;
            state.Themes.ActiveIconId = svc.ActiveIconId;
            state.Themes.ActiveBackgroundId = svc.ActiveBackgroundId;
            foreach (var p in svc.IconPacks)
            {
                var snap = svc.GetIconSnapshot(p.Id);
                string preview = snap != null ? snap.Icons.Values.FirstOrDefault() ?? "" : "";
                state.Themes.IconPacks.Add(new PageThemePack
                {
                    Id = p.Id,
                    Name = p.Name,
                    Version = p.Version,
                    Description = p.Description,
                    File = Path.GetFileName(p.FilePath),
                    Path = p.FilePath,
                    Stamp = p.Stamp,
                    IconCount = snap?.Icons.Count ?? 0,
                    PreviewAsset = preview,
                });
            }
            // 背景预览缩略图按当前明暗取对应变体（纯色包：深色纯黑 / 浅色纯白），缺失回退基础 asset。
            bool isLight = state.IsLight;
            foreach (var p in svc.BackgroundPacks)
            {
                var snap = svc.GetBackgroundSnapshot(p.Id);
                var bg = snap?.Manifest.Background;
                string previewAsset = bg?.Asset ?? "";
                if (bg != null && isLight && !string.IsNullOrEmpty(bg.LightAsset)) previewAsset = bg.LightAsset;
                else if (bg != null && !isLight && !string.IsNullOrEmpty(bg.DarkAsset)) previewAsset = bg.DarkAsset;
                state.Themes.BackgroundPacks.Add(new PageThemePack
                {
                    Id = p.Id,
                    Name = p.Name,
                    Version = p.Version,
                    Description = p.Description,
                    File = Path.GetFileName(p.FilePath),
                    Path = p.FilePath,
                    Stamp = p.Stamp,
                    PreviewAsset = previewAsset,
                    Fit = bg?.Fit ?? "",
                    Align = bg?.Align ?? "",
                    Opacity = bg?.Opacity ?? 0,
                    Dim = bg?.Dim ?? 0,
                });
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke("page-state-themes: " + ex.Message);
        }
        return state;
    }

    private static string AppVersion()
    {
        try
        {
            var v = typeof(PageServices).Assembly.GetName().Version;
            return v == null ? "" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>执行页面 provider 请求的宿主动作；返回是否已处理。owner 为需要弹出系统对话框时的父窗口。</summary>
    public static bool DispatchEffect(WidgetEffect effect, IntPtr owner)
    {
        Invalidate();
        var actions = _actions;
        var log = _log;
        string type = effect.Type ?? "";
        string reference = effect.Ref ?? "";
        try
        {
            switch (type)
            {
                case PageEffects.WidgetsToggle:
                    return actions != null && ToggleWidget(actions, reference);
                case PageEffects.WidgetsAddInstance:
                    return actions != null && AddInstance(actions, reference, owner);
                case PageEffects.WidgetsCloseInstance:
                    return actions != null && actions.CloseInstance(reference);
                case PageEffects.WidgetsStartInstance:
                    return actions != null && actions.StartInstance(reference);
                case PageEffects.WidgetsClearInstance:
                    return actions != null && actions.ClearInstance(reference);
                case PageEffects.ThemeSelect:
                    return SelectTheme(reference, log);
                case PageEffects.ThemeRescan:
                    // 重扫后让页面快照失效：主题管理页下次取帧就能拿到最新包列表（如新增的 dp.pure-color）。
                    ThemePackageService.Shared.Rescan();
                    Invalidate();
                    return true;
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"page-effect-fail {type}: {ex.Message}");
            return false;
        }
        log?.Invoke("page-effect-unhandled: " + type);
        return false;
    }

    private static bool ToggleWidget(HostActions actions, string id)
    {
        WidgetManagerItem? item = null;
        foreach (var it in actions.LoadItems())
        {
            if (string.Equals(it.Id, id, StringComparison.OrdinalIgnoreCase)) { item = it; break; }
        }
        if (item == null) return false;
        actions.Toggle(item);
        return true;
    }

    private static bool AddInstance(HostActions actions, string id, IntPtr owner)
    {
        WidgetManagerItem? item = null;
        foreach (var it in actions.LoadItems())
        {
            if (string.Equals(it.Id, id, StringComparison.OrdinalIgnoreCase)) { item = it; break; }
        }
        if (item == null) return false;
        string? folder = null;
        if (string.Equals(item.Kind, WidgetFolderScope.Kind, StringComparison.OrdinalIgnoreCase))
        {
            folder = DialogWindow.PickFolder(owner, "选择要添加为托盘的文件夹");
            if (string.IsNullOrEmpty(folder)) return false;
        }
        return actions.AddInstance(item, folder);
    }

    private static bool SelectTheme(string reference, Action<string>? log)
    {
        int sep = reference.IndexOf(':');
        if (sep <= 0) return false;
        string kind = reference[..sep];
        string id = reference[(sep + 1)..];
        if (kind != ThemePacks.KindIcons && kind != ThemePacks.KindBackground) return false;
        bool ok = ThemePackageService.Shared.Select(kind, id);
        if (!ok) log?.Invoke($"page-theme-select-fail: {reference}");
        return ok;
    }
}
