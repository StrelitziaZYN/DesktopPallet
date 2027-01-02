using System.Drawing;
using System.Threading;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Providers;
using DesktopPallet.Host.Rendering;
using DesktopPallet.Host.Services;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// DialogWindow 的设置分部（DialogMode.Settings）：
/// 收集 manifest.tab = "config" 的插件为底部外延标题区（区 6）的标签页；点击标签时按需创建该插件的实例
/// （WidgetRegistry.CreateInstance，走既有模块/provider 管道）并取其 WidgetFrame，经统一帧管线绘制与命中。
/// 标签页之外不引入新协议：元素命令（元素级 CommandId）原样回传当前插件实例，滚轮 / 滚动条拖动也回传为命令。
/// </summary>
internal sealed partial class DialogWindow
{
    /// <summary>设置标签组标识（manifest.tab = "config"）。</summary>
    private const string SettingsTabGroup = "config";

    // ---- 异步取帧（修复切换标签后 UI 冻结）：provider 的 pipe 往返（GetFrame / Invoke）一律在后台线程执行，
    // 完成后 PostMessage(WM_APP_SETTINGS_REFRESH) 回 UI 线程重绘；UI 线程只做落帧成场景与渲染，不阻塞等 provider。 ----
    /// <summary>设置对话框异步刷新通知消息（wParam=结果代号：0=帧到达；1=命令/效果完成）。</summary>
    private const uint WM_SETTINGS_REFRESH = Win32.WM_APP + 42;
    private const int SettingsFramePending = 0;
    private const int SettingsCommandDone = 1;
    /// <summary>每页最近一次拿到的插件帧（按页 id 索引；切页保留，切换回来立即命中；后台写、UI 读）。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, WidgetFrame> _tabFrames = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>正在取帧的页 id（避免同一页并发发起多次 GetFrame；UI 线程读写）。</summary>
    private readonly HashSet<string> _tabFrameLoading = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>最近一次取帧失败的页 id（显示错误占位；重新请求时清除）。</summary>
    private readonly HashSet<string> _tabFrameFailed = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>最近一次成功取到的帧（每页一份）：后台取帧期间继续绘制旧帧、保持布局/滚动状态不抖动，
    /// 避免切换瞬间画空帧把 ItemScrolls / 单元格滚动状态清掉。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, WidgetFrame> _lastTabFrames = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>最近一次请求取帧的时间（节流：定时刷新未到间隔不重复请求）。</summary>
    private long _tabFrameRequestedAt;
    /// <summary>丢弃迟到帧的代号：切页或关闭时递增，旧请求的结果按代号丢弃。</summary>
    private int _settingsEpoch;

    // ---- 按单元格（合并条目）独立滚动（通用机制）：provider 一次性输出全部内容，宿主按「内容高度是否超出
    // 该条目所占单元格显示上限（SpanRows × CellH）」判断该条目是否需要滚动；超出则纳入条目滚动集，
    // 各自维护偏移与缓动动画（180ms ease-out cubic），滚轮控制指针所在条目。
    // 滚动条显示在对话框右外延区中部（与外延八区一致的右中区域；多条目垂直错开），不常驻不交互，
    // 仅滚动动画期间淡入淡出（_settingsBarAlpha 0..1）。
    private sealed class SettingsCellScrollState
    {
        public float Offset;
        public float From;
        public float To;
        public long StartTick;
        public bool Animating;
        public float ContentHeight;
        public float ViewHeight;
        public float MaxScroll;
        public bool BarFadingOut;
        public long BarFadeStartTick;
    }
    /// <summary>按网格条目索引（placement.Index）维护的条目滚动状态；仅在条目被判定为溢出（MaxScroll>0）时存在。</summary>
    private readonly Dictionary<int, SettingsCellScrollState> _settingsCellScrolls = new();
    /// <summary>当前帧参与滚动的条目索引（按 GridCol / Row 排序，滚动条顺序与此一致）。</summary>
    private readonly List<int> _settingsCellOrder = new();
    /// <summary>最近一次绘制时帧是否含「按单元格滚动」条目（用于滚轮/键盘判断）。</summary>
    private bool _settingsPerCellScroll;
    /// <summary>键盘滚动焦点条目（指针不在窗口内时上下/翻页键作用于此条目；滚轮不改变它）。</summary>
    private int _settingsFocusCell = -1;
    /// <summary>整页滚动路径（ScrollTarget 缺省/"page"）的状态：偏移与滚动条（单条右外延）。</summary>
    private float _settingsPageScroll;
    private float _settingsPageFrom, _settingsPageTo;
    private long _settingsPageStartTick;
    private bool _settingsPageAnimating;
    private bool _settingsPageBarFadingOut;
    private long _settingsPageBarFadeStartTick;
    private float _settingsPageViewH, _settingsPageMax;
    private bool _settingsPageScrollMode;

    private const uint SettingsScrollTimerId = 4;
    private const int SettingsScrollTimerIntervalMs = 15;
    private const double SettingsScrollAnimMs = 180.0;
    private const float SettingsWheelStepPx = 64f;
    private const float SettingsCellBarW = 4f;
    private const float SettingsCellBarGap = 10f;
    /// <summary>滚动条淡出时长：取 0（严格「仅动画期间可见」，动画结束即刻消失）。</summary>
    private const double SettingsBarFadeMs = 0.0;

    /// <summary>打开「设置」对话框：收集 manifest.tab = "config" 的插件作为底部标签页（懒加载）。</summary>
    public static DialogWindow? OpenSettings()
    {
        var existing = FindOpen(DialogMode.Settings);
        if (existing != null && !existing._disposed && Win32.IsWindow(existing._hwnd))
        {
            existing.BringToFront();
            return existing;
        }
        var win = Open(DialogMode.Settings, null, quitOnDestroy: false, onSaved: null);
        Current = win;
        return win;
    }

    /// <summary>主题包切换后刷新全部已打开对话框的图标解析器与画面（不重建窗口）。</summary>
    public static void NotifyThemePacksChanged()
    {
        PageServices.Invalidate();
        foreach (var w in Instances.Values.ToArray())
        {
            if (w._disposed || !Win32.IsWindow(w._hwnd)) continue;
            try
            {
                w._widgetRenderer?.SetIconResolver(DialogIconResolver(), Math.Max(1.0, w._dpi / 96.0));
                w.Invalidate();
            }
            catch
            {
                // 单个对话框刷新失败不影响其它窗口
            }
        }
    }
    /// <summary>
    /// 发现 tab = SettingsTabGroup（"config"）的设置页插件：扫描 widget/builtin（内置页面包，目录或 zip）与
    /// widget/packages（manifest.tab 非空的已安装插件），按 id 排序生成标签页清单。
    /// </summary>
    private void ReloadSettingsTabs()
    {
        _tabPlugins.Clear();
        _tabManifests.Clear();
        _activeTab = 0;
        var registry = Catalog.Shared.Registry;
        if (registry == null)
        {
            Program.AppendHostLog("settings-tabs: registry unavailable");
            return;
        }
        try
        {
            var plugins = registry.DiscoverSettingsTab(SettingsTabGroup);
            _tabPlugins.AddRange(plugins);
            _tabManifests.AddRange(plugins.Select(p => p.Manifest));
            Program.AppendHostLog($"settings-tabs: discovered {plugins.Count} tab='{SettingsTabGroup}' plugin(s)");
        }
        catch (Exception ex)
        {
            Program.AppendHostLog("settings-tabs-discover-fail: " + ex.Message);
        }
    }

    /// <summary>通用输入命令的序列化参数（PageCommandArgs）。</summary>
    private static string SettingsArgs(PageCommandArgs args)
        => System.Text.Json.JsonSerializer.Serialize(args, PageJsonContext.Default.PageCommandArgs);

    private WidgetPackageManifest? ActiveTabManifest
        => _activeTab >= 0 && _activeTab < _tabManifests.Count ? _tabManifests[_activeTab] : null;

    /// <summary>
    /// 取当前活动标签的设置页 provider；首次访问时才创建（懒加载），切走保留，关窗释放。
    /// 设置页插件（widget/builtin 内置页面包 + widget/packages 中声明 tab 的第三方插件）直接从清单解析载体：
    /// module / declarative 走 provider-host.exe，native 走包内 provider.exe；不经组件注册表（不要求进 packages 管理列表）。
    /// </summary>
    private ExternalProvider? EnsureTabComponent(string pageId)
    {
        lock (_settingsProviderGate)
        {
            if (_tabProviders.TryGetValue(pageId, out var existing)) return existing;
            var registry = Catalog.Shared.Registry;
            if (registry == null) return null;
            var plugin = _tabPlugins.FirstOrDefault(p => string.Equals(p.Manifest.Id, pageId, StringComparison.OrdinalIgnoreCase));
            if (plugin == null) return null;
            try
            {
                string instanceId = "settings-" + pageId;
                var ext = registry.CreateSettingsProvider(plugin, instanceId,
                    msg => Program.AppendHostLog("settings " + pageId + ": " + msg));
                if (ext == null)
                {
                    Program.AppendHostLog("settings-tab-fail: " + pageId + " provider create failed");
                    return null;
                }
                // 效果在后台线程收到：排队回 UI 线程执行宿主动作（涉及窗口/文件对话框，不能在工作线程直接操作 UI）。
                ext.EffectRequested += e => PostSettingsEffect(e);
                _tabProviders[pageId] = ext;
                return ext;
            }
            catch (Exception ex)
            {
                Program.AppendHostLog("settings-tab-fail: " + pageId + " " + ex.Message);
                return null;
            }
        }
    }

    private readonly object _settingsProviderGate = new();
    private readonly Queue<WidgetEffect> _settingsEffects = new();

    /// <summary>provider 效果（可能从后台线程触发）入队并通知 UI 线程分发。</summary>
    private void PostSettingsEffect(WidgetEffect e)
    {
        try
        {
            if (e == null) return;
            lock (_settingsPostGate) _settingsEffects.Enqueue(e);
            if (!_disposed && _hwnd != IntPtr.Zero)
                Win32.PostMessageW(_hwnd, WM_SETTINGS_REFRESH, (IntPtr)SettingsCommandDone, IntPtr.Zero);
        }
        catch { }
    }

    /// <summary>定时/激活刷新：向活动页发起一次后台取帧并重绘（UI 线程不做 provider 往返）。</summary>
    private void RefreshActiveTab()
    {
        if (_mode != DialogMode.Settings) return;
        RequestActiveTabFrame(force: false);
        Invalidate();
    }

    /// <summary>
    /// 后台取帧：活动页已有缓存帧时直接返回（不重复请求）；无帧或 force 时在后台线程创建 provider 并 GetFrame，
    /// 完成后 PostMessage 通知 UI 线程重绘。provider 调用失败/超时只影响该页（显示错误占位），不会阻塞消息循环。
    /// </summary>
    private void RequestActiveTabFrame(bool force)
    {
        var manifest = ActiveTabManifest;
        if (manifest == null) return;
        string id = manifest.Id;
        if (!force && _tabFrames.ContainsKey(id)) return;
        if (!_tabFrameLoading.Add(id)) return;
        _tabFrameFailed.Remove(id);
        _tabFrameRequestedAt = Environment.TickCount64;
        int epoch = _settingsEpoch;
        IntPtr hwnd = _hwnd;
        // 取帧参数先在 UI 线程收集（PageServices 快照需读宿主状态、配置与窗口表），再交给后台线程。
        string stateJson = "";
        try
        {
            var hostState = PageServices.BuildState(_state.Width, _state.Height, id);
            stateJson = System.Text.Json.JsonSerializer.Serialize(hostState, PageJsonContext.Default.PageHostState);
        }
        catch (Exception ex)
        {
            Program.AppendHostLog("settings-frame-state-fail: " + id + " " + ex.Message);
        }
        int cols = ExtWindowLayout.ManagerCells.Cols, rows = ExtWindowLayout.ManagerCells.Rows;
        double dpiScale = Math.Max(1.0, _dpi / 96.0);
        string themeMode = Catalog.Shared.Config.ThemeMode;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            WidgetFrame? frame;
            try
            {
                frame = FetchTabFrame(manifest, id, stateJson, cols, rows, dpiScale, themeMode);
            }
            catch (Exception ex)
            {
                Program.AppendHostLog("settings-frame-fail: " + id + " " + ex.Message);
                frame = null;
            }
            // 结果回投：页 id 在 UI 线程按 epoch 校验并写入 _tabFrames，随后重绘。
            PostSettingsRefresh(SettingsFramePending, id, epoch);
        });
    }

    /// <summary>后台线程：创建 provider（首次）并取一帧；与 UI 线程只通过 ExternalProvider 自身的管道往返交互。</summary>
    private WidgetFrame? FetchTabFrame(WidgetPackageManifest manifest, string id, string stateJson, int cols, int rows, double dpiScale, string themeMode)
    {
        var component = EnsureTabComponent(id);
        if (component == null) return null;
        var frame = component.GetFrame(new ProviderContext
        {
            InstanceId = "settings-" + id,
            Columns = cols,
            Rows = rows,
            DpiScale = dpiScale,
            Theme = themeMode,
            HostState = stateJson,
        });
        // 帧为托管对象（已反序列化），直接写入并发字典供 UI 线程下一帧取用。
        if (frame == null) return null;
        _tabFrames[id] = frame;
        _lastTabFrames[id] = frame;
        return frame;
    }

    /// <summary>向设置窗口投递异步刷新通知（后台线程调用；窗口已销毁时静默丢弃）。</summary>
    private void PostSettingsRefresh(int kind, string pageId, int epoch)
    {
        try
        {
            if (_disposed || _hwnd == IntPtr.Zero) return;
            // 用同步锁保护「待投递结果」队列，消息到达时在 UI 线程消费。
            lock (_settingsPostGate)
            {
                _settingsPosts.Enqueue((kind, pageId, epoch));
            }
            Win32.PostMessageW(_hwnd, WM_SETTINGS_REFRESH, (IntPtr)kind, IntPtr.Zero);
        }
        catch { }
    }

    private readonly object _settingsPostGate = new();
    private readonly Queue<(int Kind, string PageId, int Epoch)> _settingsPosts = new();

    /// <summary>UI 线程消费后台结果：帧到达写入缓存并重绘；过期 epoch 或非当前页的结果按缓存保留但不立即重绘。</summary>
    private void OnSettingsRefreshMessage(int kind)
    {
        if (_mode != DialogMode.Settings) return;
        while (true)
        {
            (int Kind, string PageId, int Epoch) post;
            lock (_settingsPostGate)
            {
                if (_settingsPosts.Count == 0) break;
                post = _settingsPosts.Dequeue();
            }
            _tabFrameLoading.Remove(post.PageId);
            if (!_tabFrames.ContainsKey(post.PageId)) _tabFrameFailed.Add(post.PageId);
            else _tabFrameFailed.Remove(post.PageId);
            if (post.Epoch != _settingsEpoch) continue;
            // FetchTabFrame 已把帧写入 _tabFrames；这里在 UI 线程只负责让当前页重绘。
            if (string.Equals(post.PageId, ActiveTabManifest?.Id, StringComparison.OrdinalIgnoreCase))
                Invalidate();
        }
        // 后台线程收到 provider 效果：在 UI 线程统一分发给宿主（可能弹系统对话框/重建窗口，必须 UI 线程）。
        while (true)
        {
            WidgetEffect effect;
            lock (_settingsPostGate)
            {
                if (_settingsEffects.Count == 0) break;
                effect = _settingsEffects.Dequeue();
            }
            try { PageServices.DispatchEffect(effect, _hwnd); } catch (Exception ex) { Program.AppendHostLog("settings-effect-fail: " + ex.Message); }
        }
        if (kind == SettingsCommandDone)
        {
            PageServices.Invalidate();
            // 命令（如关闭/启动实例、切换主题）完成后立即后台重取当前页帧（全量刷新），
            // 而不是等下一次绘制在无帧时兜底触发，保证帧及时更新且中间不出现空帧。
            // 此时若上一次取帧仍在途（_tabFrameLoading 占用），则该在途结果到达后会自动再刷新，
            // 这里主动松掉「在途」标记以便立刻重取（旧请求的 epoch 校验仍保证迟到结果不会覆盖新帧）。
            var mf = ActiveTabManifest;
            if (mf != null)
            {
                _tabFrameLoading.Remove(mf.Id);
                RequestActiveTabFrame(force: true);
            }
            Invalidate();
        }
    }

    /// <summary>设置对话框的统一帧绘制入口：活动标签插件的帧 + 底部标签组（不阻塞：无帧时后台请求，先画占位/上一帧）。</summary>
    private void DrawSettingsUnified()
    {
        var manifest = ActiveTabManifest;
        var component = manifest != null ? EnsureTabComponent(manifest.Id) : null;
        WidgetFrame? frame = null;
        if (manifest != null)
        {
            if (!_tabFrames.TryGetValue(manifest.Id, out frame))
            {
                // 帧缓存为空（首次加载 / 命令后正在重新取帧）：发起后台取帧；
                // 若已有上一帧则继续绘制上一帧（不掉进空帧，避免把逐格滚动状态 ItemScrolls 清空导致「滚动冻结」）。
                if (!_tabFrameLoading.Contains(manifest.Id)) RequestActiveTabFrame(force: true);
                _lastTabFrames.TryGetValue(manifest.Id, out frame);
            }
        }
        if (frame == null)
        {
            // 不再绘制「正在加载」占位文字：首次取帧期间只显示空内容区（标签组仍在），帧到达后直接重绘；
            // 只有探测不到插件包、或取帧已结束仍失败时才给出错误提示。
            frame = new WidgetFrame { Title = "", ShowSettingsButton = false };
            string? errorText = manifest == null
                ? "未检测到 tab = config 的插件（widget/packages）"
                : (_tabFrameFailed.Contains(manifest.Id)
                    ? "页面插件加载失败（" + manifest.Id + "）"
                    : null);
            if (errorText != null)
            {
                frame.Items.Add(new WidgetFrameItem
                {
                    SpanCols = 8, SpanRows = 3, GridCol = 0, GridRow = 0,
                    Elements = new List<WidgetFrameElement>
                    {
                        new WidgetFrameElement
                        {
                            Units = "px", Control = "status", Tone = "error", Value = -1,
                            Text = errorText,
                            CellAnchor = "centerLeft", X = 24f, Y = 20f, W = 640f, H = 22f,
                        },
                    },
                });
            }
        }
        // 对话框帧不使用标题胶囊：底部区 6 由标签组占据。
        frame.Title = "";
        frame.Icon = "";
        DrawWidgetFrame(frame, ExtWindowLayout.ManagerCells.Cols, ExtWindowLayout.ManagerCells.Rows, ms =>
        {
            ms.Title = "";
            ms.TitleIcon = "";
            ms.TitleTabs.Clear();
            // 滚动两条路径由组件声明模式：ScrollTarget = "cell" 走「逐格（每个占用单元格）独立滚动」；
            // "page" 或缺省走整页（全部单元格）滚动——缺省时由帧管线按 ScrollMode/ContentHeight 走全局内容滚动。
            string target = frame.ScrollTarget ?? "";
            bool perCellMode = string.Equals(target, "cell", StringComparison.OrdinalIgnoreCase);
            if (perCellMode)
            {
                // 逐格：逐条目判断内容高度是否超出所占单元格显示上限（SpanRows × CellH）；
                // 溢出的条目纳入滚动集并写入场景，滚动条绘于对话框右外延区中部（仅动画期间可见）。
                SetupSettingsPerCellScroll(ms);
            }
            else
            {
                // 整页模式（ScrollTarget = "page" 或缺省）：由帧管线按 ScrollMode/ContentHeight 走全局内容滚动，
                // 此处不启用逐格滚动（清空上一模式的逐格状态），并补上整页偏移与单条外延滚动条映射。
                _settingsCellScrolls.Clear();
                _settingsCellOrder.Clear();
                _settingsPerCellScroll = false;
                _settingsFocusCell = -1;
                SetupSettingsPageScroll(ms);
            }
            for (int i = 0; i < _tabManifests.Count; i++)
            {
                var tm = _tabManifests[i];
                ms.TitleTabs.Add(new WidgetSceneTitleTab
                {
                    Label = string.IsNullOrWhiteSpace(tm.Name) ? tm.Id : tm.Name,
                    Active = i == _activeTab,
                    CommandId = "tab:" + tm.Id,
                });
            }
            if (_tabHover >= 0) ms.HoverButton = TrayButton.HubTabBase + _tabHover;
            if (_tabPressed >= 0) ms.PressedButton = TrayButton.HubTabBase + _tabPressed;
            ms.HoverIndex = _tabHoverItem;
            ResolveSettingsFrameImages(ms, component);
        });
    }

    /// <summary>
    /// 插件帧图片元素解析（R1）：按插件包资源存储与当前 DPI/主题选变体，生成位图缓存键并同步解码注入渲染器。
    /// 对话框没有独立 IconLoader，图片量小（页面图标/缩略图），同步解码一次后复用缓存。
    /// </summary>
    private void ResolveSettingsFrameImages(WidgetScene ms, ExternalProvider? component)
    {
        var renderer = _widgetRenderer;
        var manifest = ActiveTabManifest;
        if (renderer == null || manifest == null) return;
        var plugin = _tabPlugins.FirstOrDefault(p => string.Equals(p.Manifest.Id, manifest.Id, StringComparison.OrdinalIgnoreCase));
        var store = plugin?.Assets;
        double dpi = Math.Max(1.0, _dpi / 96.0);
        string pkg = store?.Id ?? manifest.Id;
        string instanceId = "settings-" + manifest.Id;
        foreach (var item in ms.Items)
        {
            if (item.Elements == null) continue;
            foreach (var el in item.Elements)
            {
                if (!el.IsImage) continue;
                byte[]? bytes = null;
                uint tint = SettingsTintRgb(el.Tint, ms);
                string key;
                if (store != null && el.Asset.Length > 0)
                {
                    string? resolved = store.ResolveVariant(el.Asset, dpi, ms.IsLight);
                    if (resolved == null) continue;
                    el.ResolvedAsset = resolved;
                    el.AssetTintRgb = tint;
                    key = $"asset:{pkg}:{resolved}:{(tint == 0 ? "none" : tint.ToString("X6"))}";
                    bytes = store.Read(resolved);
                }
                else if (!string.IsNullOrEmpty(el.Key))
                {
                    // 页面 provider 随帧附件（如主题预览缩略图）：按实例附件键取字节。
                    bytes = WidgetBlobStore.Get(instanceId, el.Key);
                    if (bytes == null) continue;
                    el.AssetTintRgb = tint;
                    key = $"mem:{instanceId}:{el.Key}:{(tint == 0 ? "none" : tint.ToString("X6"))}";
                }
                else continue;
                el.AssetKey = key;
                if (renderer.HasBitmap(key) || bytes == null) { if (bytes == null) continue; }
                var bmp = IconLoader.DecodeAssetSync(bytes, 512, tint, out _);
                if (bmp != null) renderer.SetIcon(key, bmp);
            }
        }
    }

    private uint SettingsTintRgb(string tint, WidgetScene ms)
    {
        switch ((tint ?? "").Trim().ToLowerInvariant())
        {
            case "text": return ms.IsLight ? 0x1B1B1Bu : 0xFFFFFFu;
            case "muted": return ms.IsLight ? 0x5B616Bu : 0xA9B0BCu;
            case "accent": return ((uint)ms.AccentR << 16) | ((uint)ms.AccentG << 8) | ms.AccentB;
            case "error": return ms.IsLight ? 0xC42B1Cu : 0xFF99A4u;
            default: return 0;
        }
    }

    /* ---------------- 命中与输入 ---------------- */

    /// <summary>底部标签组命中（与渲染器 DisplayList 同源）：返回活动标签序号，未命中 -1。</summary>
    private int HitSettingsTab(float x, float y)
    {
        if (_widgetRenderer == null) return -1;
        var disp = _widgetRenderer.Display;
        if (disp.Entries.Count == 0) DrawSettingsUnified();
        int id = disp.Hit(x, y, DisplayEntryKind.Button,
            DisplayIds.ButtonBase + TrayButton.HubTabBase,
            DisplayIds.ButtonBase + TrayButton.HubTabBase + TrayButton.HubTabMax - 1);
        if (id < 0) return -1;
        int idx = id - DisplayIds.ButtonBase - TrayButton.HubTabBase;
        return idx >= 0 && idx < _tabManifests.Count ? idx : -1;
    }

    /// <summary>当前指针下插件帧元素命令（与绘制同源）；无则 null。</summary>
    private string? HitSettingsElementCommand(float x, float y)
    {
        if (_widgetRenderer == null) return null;
        var disp = _widgetRenderer.Display;
        if (disp.Entries.Count == 0) DrawSettingsUnified();
        int entryId = disp.Hit(x, y, DisplayEntryKind.TrayItem);
        if (entryId < 0 || !disp.TryGet(entryId, out var e)) return null;
        return _widgetRenderer.HitElementCommand(e.Index, x, y);
    }

    private void SettingsMouseMove(float x, float y, IntPtr hWnd, bool closeHover)
    {
        int hoverTab = HitSettingsTab(x, y);
        if (hoverTab != _tabHover)
        {
            _tabHover = hoverTab;
            Invalidate();
        }
        if (_widgetRenderer == null) return;
        var disp = _widgetRenderer.Display;
        if (disp.Entries.Count == 0) DrawSettingsUnified();
        int item = -1;
        int entryId = disp.Hit(x, y, DisplayEntryKind.TrayItem);
        if (entryId >= 0 && disp.TryGet(entryId, out var e))
        {
            string? cmd = _widgetRenderer.HitElementCommand(e.Index, x, y);
            if (!string.IsNullOrEmpty(cmd)) item = e.Index;
        }
        if (item != _tabHoverItem)
        {
            _tabHoverItem = item;
            Invalidate();
        }
        bool hand = hoverTab >= 0 || _tabHoverItem >= 0 || closeHover;
        Win32.SetCursor(Win32.LoadCursorW(IntPtr.Zero, new IntPtr(hand ? Win32.IDC_HAND : Win32.IDC_ARROW)));
        EnsureMouseLeaveTracking(hWnd);
    }

    private void SettingsLButtonDown(float x, float y)
    {
        int tab = HitSettingsTab(x, y);
        if (tab >= 0)
        {
            _tabPressed = tab;
            Win32.SetCapture(_hwnd);
            Invalidate();
            return;
        }
        string? cmd = HitSettingsElementCommand(x, y);
        if (!string.IsNullOrEmpty(cmd)) InvokeSettingsCommand(cmd);
    }

    private void SettingsLButtonUp(float x, float y)
    {
        if (_tabPressed >= 0)
        {
            int pressed = _tabPressed;
            _tabPressed = -1;
            Win32.ReleaseCapture();
            int tab = HitSettingsTab(x, y);
            if (tab == pressed && tab != _activeTab) SetActiveTab(tab);
            else Invalidate();
        }
    }

    /// <summary>切换活动标签：更新活动序号；该页未缓存帧时后台取帧，已缓存则直接用并后台刷新。</summary>
    private void SetActiveTab(int index)
    {
        if (index < 0 || index >= _tabManifests.Count || index == _activeTab) return;
        _activeTab = index;
        _tabHover = -1;
        _tabPressed = -1;
        _tabHoverItem = -1;
        StopSettingsScrollAnimation();
        _settingsCellScrolls.Clear();
        _settingsCellOrder.Clear();
        _settingsFocusCell = -1;
        _settingsPerCellScroll = false;
        _settingsPageScroll = 0f;
        _settingsPageTo = 0f;
        _settingsPageAnimating = false;
        _settingsPageBarFadingOut = false;
        _settingsPageScrollMode = false;
        _tabFrameFailed.Remove(ActiveTabManifest?.Id ?? "");
        // 切页后让旧的在途取帧结果作废（避免旧页迟到帧误刷当前画面），再对当前页发起取帧。
        _settingsEpoch++;
        var manifest = ActiveTabManifest;
        if (manifest != null)
        {
            RequestActiveTabFrame(force: !_tabFrames.ContainsKey(manifest.Id));
            // @activate 在后台线程下发（主题页收到后会请求宿主重扫 theme 目录）。
            InvokeSettingsCommand(PageCommands.Activate);
        }
        Invalidate();
    }

    /// <summary>
    /// 滚轮：只滚动指针所在的条目（合并单元格）的独立内容；指针不在任何可滚动条目上时无动作
    /// （不滚其它单元格、也不产生滚动条动画）。指针落在条目网格列区间内才归属到该条目。
    /// </summary>
    private void SettingsWheel(int x, int y, int delta)
    {
        float step = SettingsWheelStepPx * (delta / 120f);
        if (_settingsPerCellScroll)
        {
            int item = SettingsCellAt(x, y);
            if (item < 0) return;
            // 指针所在条目必须自身可滚动（置于静态条目上不滚动、不显示滚动条）。
            if (!_settingsCellScrolls.TryGetValue(item, out var st) || st.MaxScroll <= 0.5f) return;
            _settingsFocusCell = item; // 最近滚动的条目即键盘焦点
            SettingsCellScrollTo(item, SettingsCellTarget(item) - step, animate: true);
            return;
        }
        if (_settingsPageScrollMode)
            SettingsPageScrollTo(SettingsPageTarget() - step, animate: true);
    }

    /// <summary>整页滚动当前目标偏移（动画中取终点，便于连续滚轮累加）。</summary>
    private float SettingsPageTarget() => _settingsPageAnimating ? _settingsPageTo : _settingsPageScroll;

    /// <summary>
    /// 整页（全部单元格）滚动路径：帧管线已按 ScrollMode/ContentHeight 算出全局 ContentHeight/MaxScroll，
    /// 此处把宿主维护的整页偏移写入场景（ScrollOffset），并生成单条右外延滚动条（仅动画期间可见）。
    /// </summary>
    private void SetupSettingsPageScroll(WidgetScene ms)
    {
        float view = Math.Max(1f, ms.GridHeight);
        float total = ms.ContentHeight, max = Math.Max(0f, total - view);
        _settingsPageViewH = view;
        _settingsPageMax = max;
        _settingsPageScrollMode = ms.ContentScroll && max > 0.5f;
        if (!_settingsPageScrollMode)
        {
            _settingsPageScroll = 0f;
            _settingsPageTo = 0f;
            _settingsPageAnimating = false;
            _settingsPageBarFadingOut = false;
            return;
        }
        _settingsPageScroll = Math.Clamp(_settingsPageScroll, 0f, max);
        // 动画目标仅在动画进行中保留（可为 0，如向上滚回顶部）；静止时目标 = 当前偏移。
        _settingsPageTo = _settingsPageAnimating ? Math.Clamp(_settingsPageTo, 0f, max) : _settingsPageScroll;
        ms.ScrollOffset = _settingsPageScroll;
        float opacity = SettingsPageBarOpacity();
        if (opacity <= 0.01f) return;
        float barW = SettingsCellBarW * Math.Max(0.5f, ms.Scale);
        float trackH = view;
        float thumb = Math.Clamp(trackH * (view / Math.Max(1f, total)), 22f * Math.Max(0.5f, ms.Scale), trackH);
        ms.Scrollbars.Add(new WidgetScrollbarSpec
        {
            Id = DisplayIds.SettingsPageScrollbar,
            TrackX = ms.Width - ms.ExtX / 2f - barW / 2f,
            TrackY = ms.ExtY,
            TrackW = barW,
            TrackH = trackH,
            ThumbH = thumb,
            Value = Math.Clamp(_settingsPageScroll / Math.Max(1f, max), 0f, 1f),
            Active = false,
            Opacity = opacity,
            Interactive = false,
        });
    }

    private float SettingsPageBarOpacity()
    {
        if (_settingsPageAnimating) return 1f;
        if (!_settingsPageBarFadingOut) return 0f;
        double fadeMs = SettingsBarFadeMs;
        if (fadeMs <= 0.0) { _settingsPageBarFadingOut = false; return 0f; }
        double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - _settingsPageBarFadeStartTick) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        double t = Math.Clamp(1.0 - elapsed / fadeMs, 0.0, 1.0);
        return (float)(t * t);
    }

    /// <summary>整页滚动到目标偏移（缓动动画，180ms ease-out cubic）；目标夹在 [0, MaxScroll]。</summary>
    private void SettingsPageScrollTo(float target, bool animate)
    {
        if (!_settingsPageScrollMode) return;
        target = Math.Clamp(target, 0f, _settingsPageMax);
        if (!animate || Math.Abs(target - _settingsPageScroll) < 0.5f)
        {
            _settingsPageAnimating = false;
            _settingsPageScroll = target;
            _settingsPageTo = target;
            _settingsPageBarFadingOut = false;
            Invalidate();
            return;
        }
        _settingsPageFrom = _settingsPageScroll;
        _settingsPageTo = target;
        _settingsPageStartTick = System.Diagnostics.Stopwatch.GetTimestamp();
        _settingsPageBarFadingOut = false;
        if (!_settingsPageAnimating)
        {
            _settingsPageAnimating = true;
            Win32.SetTimer(_hwnd, (UIntPtr)SettingsScrollTimerId, SettingsScrollTimerIntervalMs, IntPtr.Zero);
        }
        Invalidate();
    }

    private void SettingsKeyDown(int vk)
    {
        if (vk == Win32.VK_ESCAPE)
        {
            Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            return;
        }
        // 左右方向键切换标签页（通用，与插件无关）。
        if (vk == Win32.VK_LEFT && _activeTab > 0) { SetActiveTab(_activeTab - 1); return; }
        if (vk == Win32.VK_RIGHT && _activeTab < _tabManifests.Count - 1) { SetActiveTab(_activeTab + 1); return; }
        // 上下 / 翻页键：指针所在条目（不在窗口内时取第一个可滚动条目 / 键盘焦点）平滑滚动该条目内容；
        // 整页模式下滚动整页。同时把按键转发给插件（插件的键盘选择 / 切换等仍可用）。
        if (vk is Win32.VK_UP or Win32.VK_DOWN or Win32.VK_PRIOR or Win32.VK_NEXT)
        {
            if (_settingsPerCellScroll)
            {
                int item = _state.PointerX >= 0 ? SettingsCellAt(_state.PointerX, _state.PointerY) : -1;
                if (item < 0 && _settingsCellOrder.Count > 0)
                    item = _settingsFocusCell >= 0 && _settingsCellScrolls.ContainsKey(_settingsFocusCell)
                        ? _settingsFocusCell
                        : _settingsCellOrder[0];
                if (item >= 0 && _settingsCellScrolls.TryGetValue(item, out var st) && st.MaxScroll > 0.5f)
                {
                    float baseTarget = SettingsCellTarget(item);
                    float view = Math.Max(1f, st.ViewHeight);
                    float? target = vk switch
                    {
                        Win32.VK_UP => baseTarget - SettingsWheelStepPx,
                        Win32.VK_DOWN => baseTarget + SettingsWheelStepPx,
                        Win32.VK_PRIOR => baseTarget - view * 0.9f,
                        Win32.VK_NEXT => baseTarget + view * 0.9f,
                        _ => null,
                    };
                    if (target.HasValue)
                    {
                        SettingsCellScrollTo(item, target.Value, animate: true);
                        return;
                    }
                }
            }
            else if (_settingsPageScrollMode)
            {
                float baseTarget = SettingsPageTarget();
                float view = Math.Max(1f, _settingsPageViewH);
                float? target = vk switch
                {
                    Win32.VK_UP => baseTarget - SettingsWheelStepPx,
                    Win32.VK_DOWN => baseTarget + SettingsWheelStepPx,
                    Win32.VK_PRIOR => baseTarget - view * 0.9f,
                    Win32.VK_NEXT => baseTarget + view * 0.9f,
                    _ => null,
                };
                if (target.HasValue)
                {
                    SettingsPageScrollTo(target.Value, animate: true);
                    return;
                }
            }
        }
        string? key = vk switch
        {
            Win32.VK_UP => "up",
            Win32.VK_DOWN => "down",
            Win32.VK_PRIOR => "pageUp",
            Win32.VK_NEXT => "pageDown",
            Win32.VK_SPACE => "space",
            Win32.VK_RETURN => "return",
            0x74 => "f5",
            _ => null,
        };
        if (key != null) InvokeSettingsCommand(PageCommands.Key, SettingsArgs(new PageCommandArgs { Key = key }));
    }

    /* ---------------- 按单元格（合并条目）独立滚动（通用机制） ---------------- */

    /// <summary>
    /// 逐条目计算并应用独立滚动：
    /// 1) 条目内容总高 = max(元素底边 y 最大值 + 底部留白, 帧声明 ContentHeight 的对应值)；
    ///    显示上限 = 条目所占单元格高度（SpanRows × CellH）。
    /// 2) ContentHeight &gt; 显示上限 + 阈值 → 该条目可滚动（保留既有偏移并按新范围夹紧），
    ///    否则移出滚动集并把偏移归零（重新变成静态条目）。
    /// 3) 可滚动条目按（GridRow, GridCol）排序，滚动条在对话框右外延区纵向排列（中部对齐）。
    /// 4) 每帧把当前偏移与滚动条进度写入场景（滚动条 Opacity 由动画状态决定；不常驻、不交互）。
    /// </summary>
    private void SetupSettingsPerCellScroll(WidgetScene ms)
    {
        // 逐帧重建条目滚动映射：条目不再溢出（如关闭实例后内容变短）时必须移除旧偏移，
        // 否则场景仍按旧偏移平移该条目、内容错位且看起来像「滚动状态被冻结」。
        ms.ItemScrolls.Clear();
        // 保留上一帧状态以延续偏移与动画；仅对仍存在且仍溢出的条目保留。
        var next = new Dictionary<int, SettingsCellScrollState>();
        float extX = ms.ExtX, extY = ms.ExtY;
        float cellW = ms.CellW, cellH = ms.CellH;
        var scrollItems = new List<(int Index, int Row, int Col, float SpanRows)>();
        for (int i = 0; i < ms.Items.Count; i++)
        {
            var item = ms.Items[i];
            int spanCols = Math.Max(1, item.SpanCols);
            int spanRows = Math.Max(1, item.SpanRows);
            int gridCol = item.GridCol >= 0 ? item.GridCol : 0;
            int gridRow = item.GridRow >= 0 ? item.GridRow : 0;
            float itemH = spanRows * cellH;
            // 内容总高：扫描条目内元素（与渲染器同一坐标口径：PhysicalPx 原值，其余 × scale）。
            float contentH = 0f;
            if (item.Elements is { Count: > 0 } els)
            {
                foreach (var el in els)
                {
                    if (el.ListRowHeight > 0f) continue; // 清单流由渲染器实测，此处仅按声明坐标
                    float uY = el.Fractional ? el.Y * itemH : el.PhysicalPx ? el.Y : el.Y * _scale;
                    float uH = el.Fractional ? el.H * itemH : el.PhysicalPx ? el.H : el.H * _scale;
                    contentH = Math.Max(contentH, uY + uH);
                }
            }
            // 帧声明的 ContentHeight 是整页滚动用的全局总高，逐格模式下不参与单条目内容高度
            // （条目高度只由该条目自身元素的声明坐标决定，否则整页总高会污染每个条目）。
            float max = Math.Max(0f, contentH - itemH);
            if (max <= 0.5f) continue; // 未超出单元格显示上限 → 静态条目
            var st = _settingsCellScrolls.TryGetValue(i, out var existing) ? existing : new SettingsCellScrollState();
            st.ContentHeight = contentH;
            st.ViewHeight = itemH;
            st.MaxScroll = max;
            if (st.Animating)
            {
                // 动画进行中：偏移由 tick 推进，目标与当前偏移都夹到新范围，避免内容变短后动画目标越界。
                st.To = Math.Clamp(st.To, 0f, max);
                st.From = Math.Clamp(st.From, 0f, max);
                st.Offset = Math.Clamp(st.Offset, 0f, max);
            }
            else
            {
                // 静止时：保留上一帧实际偏移（帧内容变化导致 MaxScroll 变小则夹到新上限，变大则按原偏移保持，
                // 不得重置为 0 或回填旧目标），并让 To 与当前偏移保持一致。
                st.Offset = Math.Clamp(st.Offset, 0f, max);
                st.To = st.Offset;
            }
            next[i] = st;
            scrollItems.Add((i, gridRow, gridCol, spanRows));
            ms.ItemScrolls[i] = new WidgetSceneCellScroll
            {
                Index = i,
                ContentHeight = contentH,
                ViewHeight = itemH,
                Offset = st.Offset,
            };
        }
        // 只保留仍可滚动的条目状态（其余归零丢弃）。
        _settingsCellScrolls.Clear();
        foreach (var kv in next) _settingsCellScrolls[kv.Key] = kv.Value;
        scrollItems.Sort((a, b) => a.Row != b.Row ? a.Row.CompareTo(b.Row) : a.Col.CompareTo(b.Col));
        _settingsCellOrder.Clear();
        foreach (var s in scrollItems) _settingsCellOrder.Add(s.Index);
        _settingsPerCellScroll = scrollItems.Count > 0;

        // ---- 外延滚动条：对话框右外延区中部，按可滚动条目横向并排（不常驻、不交互）----
        // 轨道高度 = 条目所占单元格高度（显示上限），与条目可视高度一致（满高 GridHeight，绝不压缩）。
        // 多条可滚动条目时在右外延带内横向并排（每条各自满高、居中于带中线），
        // 避免纵向串排把总高挤成一半（之前两条各只剩一半长度的缺陷）。
        // 仅滚动动画期间（含淡出收尾）可见：opacity 为 0 的不写入场景，避免空滚动条常驻。
        int n = scrollItems.Count;
        if (n == 0) return;
        float scale = Math.Max(0.5f, ms.Scale);
        float barW = Math.Max(1f, SettingsCellBarW * scale);
        float hbarGap = Math.Max(2f, SettingsCellBarGap * scale * 0.5f);
        float totW = n * barW + (n - 1) * hbarGap;
        float startX = ms.Width - extX / 2f - totW / 2f;
        float trackH = Math.Max(1f, ms.GridHeight);
        float trackY = extY;
        for (int k = 0; k < n; k++)
        {
            int itemIdx = scrollItems[k].Index;
            if (!_settingsCellScrolls.TryGetValue(itemIdx, out var st)) continue;
            float opacity = SettingsCellBarOpacity(st);
            if (opacity <= 0.01f) continue;
            float thumb = Math.Clamp(trackH * (st.ViewHeight / Math.Max(1f, st.ContentHeight)), 22f * scale, trackH);
            ms.Scrollbars.Add(new WidgetScrollbarSpec
            {
                Id = DisplayIds.SettingsColumnScrollbarBase + k,
                TrackX = startX + k * (barW + hbarGap),
                TrackY = trackY,
                TrackW = barW,
                TrackH = trackH,
                ThumbH = thumb,
                Value = Math.Clamp(st.Offset / Math.Max(1f, st.MaxScroll), 0f, 1f),
                Active = false,
                Opacity = opacity,
                Interactive = false,
            });
        }
    }

    /// <summary>滚动条不透明度：动画中为 1；动画结束后按淡出曲线降为 0（SettingsBarFadeMs 为 0 时立即消失）。</summary>
    private static float SettingsCellBarOpacity(SettingsCellScrollState st)
    {
        if (st.Animating) return 1f;
        if (!st.BarFadingOut) return 0f;
        double fadeMs = SettingsBarFadeMs;
        if (fadeMs <= 0.0)
        {
            st.BarFadingOut = false;
            return 0f;
        }
        double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - st.BarFadeStartTick) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        double t = Math.Clamp(1.0 - elapsed / fadeMs, 0.0, 1.0);
        return (float)(t * t); // 淡出
    }

    /// <summary>
    /// 指针归属的可滚动条目：必须同时落在条目所占的网格矩形内
    /// （x ∈ [ExtX+GridCol*CellW, +SpanCols*CellW)，y ∈ [ExtY+GridRow*CellH, +SpanRows*CellH)）。
    /// 只判 x 会把底部标签栏（y 位于外延带）也算进去，导致鼠标在标签/外延时滚轮误滚动。
    /// </summary>
    private int SettingsCellAt(float x, float y)
    {
        if (_settingsCellOrder.Count == 0) return -1;
        float extX = WidgetGeometry.ExtX(_metrics);
        float extY = WidgetGeometry.ExtY(_metrics);
        float cellW = Math.Max(1, _metrics.CellWidth);
        float cellH = Math.Max(1, _metrics.CellHeight);
        // 指针落在外延带（左/右外延、上/下外延、标签栏）：不归属任何条目。
        if (x < extX || x >= msGridRight() || y < extY || y >= extY + msGridHeight()) return -1;
        foreach (var idx in _settingsCellOrder)
        {
            if (idx < 0 || idx >= _widgetScene.Items.Count) continue;
            var item = _widgetScene.Items[idx];
            int gridCol = item.GridCol >= 0 ? item.GridCol : 0;
            int gridRow = item.GridRow >= 0 ? item.GridRow : 0;
            int spanCols = Math.Max(1, item.SpanCols);
            int spanRows = Math.Max(1, item.SpanRows);
            float left = extX + gridCol * cellW;
            float right = left + spanCols * cellW;
            float top = extY + gridRow * cellH;
            float bottom = top + spanRows * cellH;
            if (x >= left && x < right && y >= top && y < bottom) return idx;
        }
        // 指针在功能区但不在任何可滚动条目的网格矩形（如静态条目播放区）：不归属。
        return -1;

        float msGridRight() => extX + Math.Max(1, _widgetScene.GridWidth);
        float msGridHeight() => Math.Max(1, _widgetScene.GridHeight);
    }

    private float SettingsCellTarget(int item)
        => _settingsCellScrolls.TryGetValue(item, out var st) ? (st.Animating ? st.To : st.Offset) : 0f;

    /// <summary>滚动目标条目到指定偏移（缓动动画，180ms ease-out cubic）；目标夹在 [0, 该条目 MaxScroll]。</summary>
    private void SettingsCellScrollTo(int item, float target, bool animate)
    {
        if (!_settingsCellScrolls.TryGetValue(item, out var st)) return;
        if (st.MaxScroll <= 0.5f) return;
        target = Math.Clamp(target, 0f, st.MaxScroll);
        if (!animate || Math.Abs(target - st.Offset) < 0.5f)
        {
            st.Animating = false;
            st.Offset = target;
            st.To = target;
            st.BarFadingOut = false;
            Invalidate();
            return;
        }
        st.From = st.Offset;
        st.To = target;
        st.StartTick = System.Diagnostics.Stopwatch.GetTimestamp();
        st.BarFadingOut = false;
        if (!st.Animating)
        {
            st.Animating = true;
            Win32.SetTimer(_hwnd, (UIntPtr)SettingsScrollTimerId, SettingsScrollTimerIntervalMs, IntPtr.Zero);
        }
        Invalidate();
    }

    private void StopSettingsScrollAnimation()
    {
        bool any = false;
        foreach (var kv in _settingsCellScrolls)
        {
            var st = kv.Value;
            if (!st.Animating && !st.BarFadingOut) continue;
            st.Animating = false;
            st.BarFadingOut = false;
            any = true;
        }
        if (_settingsPageAnimating || _settingsPageBarFadingOut)
        {
            _settingsPageAnimating = false;
            _settingsPageBarFadingOut = false;
            any = true;
        }
        if (any) { try { Win32.KillTimer(_hwnd, (UIntPtr)SettingsScrollTimerId); } catch { } }
    }

    private bool AnySettingsScrollAnimating()
    {
        if (_settingsPageAnimating || _settingsPageBarFadingOut) return true;
        foreach (var kv in _settingsCellScrolls)
            if (kv.Value.Animating || kv.Value.BarFadingOut) return true;
        return false;
    }

    /// <summary>滚动动画 tick（15ms）：各条目从 From 缓动到 To（ease-out cubic），结束后精确停在目标值并开始滚动条淡出。</summary>
    private void OnSettingsScrollTick()
    {
        bool anyAnimating = false;
        bool anyVisible = false;
        foreach (var kv in _settingsCellScrolls)
        {
            var st = kv.Value;
            if (st.Animating)
            {
                anyAnimating = true;
                anyVisible = true;
                double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - st.StartTick) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                double t = Math.Clamp(elapsedMs / SettingsScrollAnimMs, 0.0, 1.0);
                if (t >= 1.0)
                {
                    st.Offset = st.To;
                    st.Animating = false;
                    st.BarFadingOut = SettingsBarFadeMs > 0.0;
                    st.BarFadeStartTick = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (st.BarFadingOut) anyVisible = true;
                }
                else
                {
                    double eased = 1.0 - Math.Pow(1.0 - t, 3.0); // ease-out cubic
                    st.Offset = (float)(st.From + (st.To - st.From) * eased);
                }
            }
            else if (st.BarFadingOut)
            {
                double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - st.BarFadeStartTick) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (elapsed >= SettingsBarFadeMs) st.BarFadingOut = false;
                else anyVisible = true;
            }
        }
        // 整页路径同样推进（与逐格互斥：同一帧只会有其一处于动画中）。
        if (_settingsPageAnimating)
        {
            anyAnimating = true;
            anyVisible = true;
            double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _settingsPageStartTick) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            double t = Math.Clamp(elapsedMs / SettingsScrollAnimMs, 0.0, 1.0);
            if (t >= 1.0)
            {
                _settingsPageScroll = _settingsPageTo;
                _settingsPageAnimating = false;
                _settingsPageBarFadingOut = SettingsBarFadeMs > 0.0;
                _settingsPageBarFadeStartTick = System.Diagnostics.Stopwatch.GetTimestamp();
                if (_settingsPageBarFadingOut) anyVisible = true;
            }
            else
            {
                double eased = 1.0 - Math.Pow(1.0 - t, 3.0);
                _settingsPageScroll = (float)(_settingsPageFrom + (_settingsPageTo - _settingsPageFrom) * eased);
            }
        }
        else if (_settingsPageBarFadingOut)
        {
            double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - _settingsPageBarFadeStartTick) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (elapsed >= SettingsBarFadeMs) _settingsPageBarFadingOut = false;
            else anyVisible = true;
        }
        if (!anyAnimating && !anyVisible)
        {
            try { Win32.KillTimer(_hwnd, (UIntPtr)SettingsScrollTimerId); } catch { }
            Invalidate();
            return;
        }
        Invalidate();
    }

    /// <summary>
    /// 把命令回传给当前活动标签的插件实例：provider 的 invoke 管道往返放到后台线程（不阻塞 UI 线程），
    /// 完成后经 WM_SETTINGS_REFRESH 通知 UI 重绘；活动页帧缓存随后通过重新取帧刷新（不影响流畅度）。
    /// </summary>
    private void InvokeSettingsCommand(string command, string args = "")
    {
        if (string.IsNullOrWhiteSpace(command)) return;
        var manifest = ActiveTabManifest;
        if (manifest == null) return;
        var component = EnsureTabComponent(manifest.Id);
        if (component == null) return;
        string id = manifest.Id;
        int epoch = _settingsEpoch;
        var cmd = new WidgetCommand { Id = command, Args = args ?? "" };
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                component.Invoke(cmd);
            }
            catch (Exception ex)
            {
                Program.AppendHostLog("settings-invoke-fail: " + ex.Message);
            }
            // 命令处理完让该页帧缓存失效（下次绘制后台重取最新快照），并通知 UI。
            _tabFrames.TryRemove(id, out WidgetFrame? _);
            PostSettingsRefresh(SettingsCommandDone, id, epoch);
        });
        Invalidate();
    }
}
