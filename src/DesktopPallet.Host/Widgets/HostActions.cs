using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 宿主动作唯一门面：CLI / 托盘 / 组件管理 / 媒体源 / 导入器共用同一组操作。
/// 组件管理所需的 8 个操作、对话框保存后的重载、声明式效果（pickFolder / selectMediaSource）、
/// 以及 CLI 的组件诊断列表都只在这里实现一次；<see cref="WidgetManagerContext"/> 是其视图。
/// 本门面不持有 UI 状态，只把注册表、配置与日志能力通过委托注入，避免窗口与数据层互相直读。
/// </summary>
internal sealed class HostActions
{
    // ---- 组件管理 8 个操作（唯一实现）----
    public required Func<IReadOnlyList<WidgetManagerItem>> LoadItems { get; init; }
    public required Func<string, IReadOnlyList<WidgetManagerInstance>> LoadInstances { get; init; }
    public required Func<WidgetManagerItem, bool> Toggle { get; init; }
    public required Func<WidgetManagerItem, string?, bool> AddInstance { get; init; }
    public required Func<string, bool> CloseInstance { get; init; }
    public required Func<string, bool> StartInstance { get; init; }
    public Func<string> RuntimeSummary { get; init; } = () => "";
    public Func<int> RejectedCount { get; init; } = () => 0;

    // ---- 宿主级动作 ----
    public Action<string> Log { get; init; } = _ => { };
    public Action Reload { get; init; } = () => { };
    /// <summary>媒体源弹窗选中后写回实例私有存储并重载托盘。</summary>
    public Action<string, string> ApplyMediaSource { get; init; } = (_, _) => { };
    /// <summary>媒体源重新检测（弹窗「确定」在无媒体源时的入口）。</summary>
    public Action MediaKick { get; init; } = () => { };
    /// <summary>规范 v2.1：按 id 取已加载插件声明的对话框（无声明返回 null，弹窗回退内置文案）。</summary>
    public Func<string, DialogSpec?> DialogSpecFor { get; init; } = _ => null;

    /// <summary>组件管理上下文只是本门面的一个视图，不再单独定义操作实现。</summary>
    public WidgetManagerContext AsManagerView() => new()
    {
        LoadItems = LoadItems,
        LoadInstances = LoadInstances,
        Toggle = Toggle,
        AddInstance = AddInstance,
        CloseInstance = CloseInstance,
        StartInstance = StartInstance,
        RuntimeSummary = RuntimeSummary,
        RejectedCount = RejectedCount,
    };

    /// <summary>对话框保存后的统一动作（原 ResidentHost.OnDialogSaved）。</summary>
    public void OnDialogSaved() => Reload();

    /// <summary>打开创建托盘 / 更改路径对话框；保存回调一律走本门面。</summary>
    public void OpenDialog(DialogMode mode, string? changeId = null)
    {
        try
        {
            DialogWindow.Open(mode, changeId, quitOnDestroy: false, onSaved: OnDialogSaved);
        }
        catch (Exception ex)
        {
            Log($"dialog-open-fail: {ex.Message}");
        }
    }

    /// <summary>任务栏菜单「组件管理…」。</summary>
    public void OpenWidgetManager()
    {
        try
        {
            DialogWindow.Open(DialogMode.WidgetManager, null,
                quitOnDestroy: false, onSaved: null, manager: AsManagerView());
        }
        catch (Exception ex)
        {
            Log("widget-manager-fail: " + ex.Message);
        }
    }

    /// <summary>声明式组件排队的宿主动作统一入口（pickFolder / selectMediaSource）。</summary>
    public void DispatchEffect(WidgetEffect effect)
    {
        if (string.Equals(effect.Type, "pickFolder", StringComparison.OrdinalIgnoreCase))
        {
            OpenDialog(DialogMode.ChangePath,
                string.IsNullOrEmpty(effect.InstanceId) ? null : effect.InstanceId);
            return;
        }
        if (string.Equals(effect.Type, "selectMediaSource", StringComparison.OrdinalIgnoreCase))
        {
            OpenMediaSource(effect.InstanceId ?? "", effect.Ref ?? "", DialogSpecFor("mediaSource"));
            return;
        }
        Log($"widget-effect-unhandled: {effect.Type}");
    }

    /// <summary>
    /// 列出当前媒体会话作为可选媒体源，选中后由 ApplyMediaSource 落盘。
    /// 统一声明式对话框管线：界面来自插件 manifest 的 dialogs["mediaSource"]（<paramref name="spec"/>），
    /// 由 DialogWindow 的 MediaSource 模式 + DialogRenderer.DrawSpec（DialogControlPainter / DisplayList）绘制；
    /// 未声明 spec 时记录并回退无对话框（不再有手写自绘窗口）。
    /// </summary>
    private void OpenMediaSource(string instanceId, string current, DialogSpec? spec = null)
    {
        try
        {
            var manifest = spec?.Manifest;
            var sources = BuildMediaSourceList(manifest);
            // 始终弹窗：0/1 个源时也给出明确状态与「重新检测」入口，避免点击设置按钮无反馈。
            Log($"media-source-dialog: sources={sources.Count}");
            if (spec == null)
            {
                Log("media-source-dialog: missing dialogs[mediaSource] in manifest");
                return;
            }
            var host = new MediaSourceDialogHost
            {
                OnSelected = appId => ApplyMediaSource(instanceId, appId),
                OnRetry = MediaKick,
                Log = Log,
                SourceFeed = selected => BuildMediaSourceList(manifest, selected),
            };
            host.ApplySources(sources, current);
            DialogWindow.OpenMediaSource(spec, host);
        }
        catch (Exception ex)
        {
            Log("media-source-dialog-fail: " + ex.Message);
        }
    }

    /// <summary>当前 GSMTC 会话 → 媒体源选项（appId 去重；AppName 已做包名可读化）。
    /// preferred 为当前选中（弹窗当前高亮或实例已选）。</summary>
    private static List<(string AppId, string Label)> BuildMediaSourceList(
        DesktopPallet.Core.Widgets.WidgetPackageManifest? manifest, string preferred = "")
    {
        var sources = new List<(string AppId, string Label)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string playingSuffix = manifest.Text("mediaSource.playing", " (playing)");
        string currentSuffix = manifest.Text("mediaSource.current", " (current)");
        foreach (var s in MediaProbe.GetSessions())
        {
            if (string.IsNullOrWhiteSpace(s.AppId) || !seen.Add(s.AppId)) continue;
            string label = s.AppName;
            if (!string.IsNullOrWhiteSpace(s.Title)) label += " — " + s.Title;
            if (s.Playing) label += playingSuffix;
            if (preferred.Length > 0 && string.Equals(s.AppId, preferred, StringComparison.OrdinalIgnoreCase))
                label += currentSuffix;
            sources.Add((s.AppId, label));
        }
        return sources;
    }

    /// <summary>
    /// CLI 诊断「--list-widgets」的唯一实现：与运行期共用同一套注册表构造与取帧路径，
    /// 避免 CLI 分支自己再写一遍「找组件 → 打印帧」的逻辑。
    /// </summary>
    public static void ListWidgets(Action<string> write, Func<WidgetRegistry> createRegistry,
        Action<string> log)
    {
        using var probeRegistry = createRegistry();
        int count = probeRegistry.DiscoverAndLoad();
        write($"widgets root: {probeRegistry.WidgetsRoot}");
        write($"loaded: {count}");
        foreach (var kv in probeRegistry.Components)
        {
            var d = kv.Value.Descriptor;
            write($"  - {d.Id} [{d.Kind}] caps={d.Capabilities} abi={d.AbiVersion} isolation={kv.Value.IsolationTier} canvas={kv.Value.SupportsCanvas}");
            // 顺带做一次取帧，验证组件数据面（含沙箱 IPC 往返）可用。
            try
            {
                if (kv.Value.SupportsCanvas)
                {
                    var canvas = kv.Value.RenderCanvas(320, 200, Win32.GetDpiForSystem() / 96.0, "dark", 1);
                    write($"    canvas: ok={canvas?.Reply.Ok} unchanged={canvas?.Reply.Unchanged} pixels={canvas?.Pixels?.Length ?? 0} hotspots={canvas?.Reply.Hotspots.Count} msg=\"{canvas?.Reply.Message}\"");
                    // 内容键未变化时第二次请求应回复 unchanged=true 且不带像素（core 复用上一帧）。
                    var again = kv.Value.RenderCanvas(320, 200, Win32.GetDpiForSystem() / 96.0, "dark", 2);
                    write($"    canvas(2nd): ok={again?.Reply.Ok} unchanged={again?.Reply.Unchanged} pixels={again?.Pixels?.Length ?? 0} hotspots={again?.Reply.Hotspots.Count} msg=\"{again?.Reply.Message}\"");
                }
                else
                {
                    var frame = kv.Value.GetFrame();
                    write($"    frame: title=\"{frame.Title}\" items={frame.Items.Count} seq={frame.Sequence}");
                }
            }
            catch (Exception ex)
            {
                write($"    frame: error {ex.Message}");
            }
        }
        foreach (var err in probeRegistry.LoadErrors)
        {
            write($"  ! {err}");
        }
    }
}
