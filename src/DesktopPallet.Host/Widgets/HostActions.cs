using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 宿主动作唯一门面：CLI / 托盘 / 组件管理 / 导入器共用同一组操作。
/// 组件管理所需的 8 个操作、对话框保存后的重载、声明式效果（pickFolder / shell.open）、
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

    // ---- 插件即插即用/热插拔（组件管理「加载插件 / 卸载插件」）----
    /// <summary>从 zip 加载插件包；返回是否成功。</summary>
    public Func<string, bool> LoadPlugin { get; init; } = _ => false;
    /// <summary>按插件 id 卸载并删除包；返回是否成功。</summary>
    public Func<string, bool> UnloadPlugin { get; init; } = _ => false;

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
        LoadPlugin = LoadPlugin,
        UnloadPlugin = UnloadPlugin,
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

    /// <summary>声明式组件排队的宿主动作统一入口（pickFolder / shell.open）。</summary>
    public void DispatchEffect(WidgetEffect effect)
    {
        if (string.Equals(effect.Type, "pickFolder", StringComparison.OrdinalIgnoreCase))
        {
            OpenDialog(DialogMode.ChangePath,
                string.IsNullOrEmpty(effect.InstanceId) ? null : effect.InstanceId);
            return;
        }
        if (string.Equals(effect.Type, "shell.open", StringComparison.OrdinalIgnoreCase))
        {
            string target = effect.Ref ?? "";
            if (WidgetSpecLinter.IsAllowedShellOpenTarget(target))
            {
                try
                {
                    Win32.ShellExecuteW(IntPtr.Zero, "open", target.Trim(), null, null, Win32.SW_SHOWNORMAL);
                    Log($"shell-open: {effect.InstanceId} -> {target.Trim()}");
                }
                catch (Exception ex) { Log("shell-open-fail: " + ex.Message); }
            }
            else Log($"shell-open-rejected: {target}");
            return;
        }
        Log($"widget-effect-unhandled: {effect.Type}");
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
        foreach (var (d, version, tier) in probeRegistry.GetTemplateDescriptors())
        {
            write($"  - {d.Id} [{d.Kind}] caps={d.Capabilities} abi={d.AbiVersion} isolation={tier} version={version}");
            // 顺带按实例创建路径取帧，验证数据面可用（含自带 provider 的 IPC 出帧）。
            try
            {
                var cfg = new WidgetConfig
                {
                    Id = "probe-" + d.Id, Kind = d.Kind, WidgetId = d.Id,
                    DisplayName = d.DisplayName, Columns = d.Columns, Rows = d.Rows, Visible = true,
                };
                using var inst = probeRegistry.CreateInstance(cfg, log);
                if (inst == null) { write("    frame: instance create failed"); continue; }
                var frame = inst.GetFrame();
                write($"    frame: title=\"{frame.Title}\" items={frame.Items.Count} seq={frame.Sequence}");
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
