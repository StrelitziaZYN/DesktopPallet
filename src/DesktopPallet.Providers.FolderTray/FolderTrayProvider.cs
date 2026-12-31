using System.Text.Json;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.Providers.FolderTray;

/// <summary>
/// 文件夹托盘插件自带 provider：文件投影（目录枚举、隐藏过滤）与打开文件夹动作在本进程内实现；
/// 通用声明式引擎来自 ProviderSdk（与宿主共用的唯一实现），本类只负责文件数据源。
/// manifest 交互面与既有 dp.folder-tray 完全一致。
/// </summary>
internal sealed class FolderTrayProvider : DeclarativeFrameEngine, IWidgetProvider, IProviderEvents
{
    private const int ScopeEntryLimit = 2000;

    public override string Kind => "native";

    public FolderTrayProvider(ProviderRequest init)
        : base(ParseManifest(init), ParseInstance(init), null)
    {
        EmitLog($"provider started: {Descriptor.Id} instance={InstanceId}");
    }

    private static WidgetPackageManifest ParseManifest(ProviderRequest init)
        => JsonSerializer.Deserialize(init.Manifest, PackageJsonContext.Default.WidgetPackageManifest)
           ?? throw new InvalidOperationException("invalid manifest");

    private static WidgetInstanceConfig? ParseInstance(ProviderRequest init)
        => string.IsNullOrWhiteSpace(init.Instance)
            ? null : JsonSerializer.Deserialize(init.Instance, SdkJsonContext.Default.WidgetInstanceConfig);

    public override void OnTick() { }

    // ---------------- 文件夹投影（provider 自有能力） ----------------

    /// <summary>主页面：目录枚举 + 隐藏过滤；隐藏项全部被跳过时改用专用占位文案。</summary>
    protected override WidgetFrame BuildFrame()
    {
        var frame = base.BuildFrame();
        string root = _instance?.FolderPath ?? "";
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return frame;
        // hiddenKey 为 folder-tray 设置页 toggle 键：为关/缺省时跳过具有 Hidden 属性的条目。
        const string hiddenKey = "showHidden";
        var toggle = FindField(hiddenKey);
        bool showHidden = _store.GetBool(hiddenKey,
            toggle != null && string.Equals(toggle.Default, "true", StringComparison.OrdinalIgnoreCase));
        var entries = FolderReader.Read(root);
        int added = 0;
        int hiddenSkipped = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (!showHidden && (e.Attributes & (uint)FileAttributes.Hidden) != 0)
            {
                hiddenSkipped++;
                continue;
            }
            if (added >= ScopeEntryLimit) break;
            added++;
            frame.Items.Add(new WidgetFrameItem
            {
                Text = e.Name,
                Target = e.Name,
                Action = "open",
                Tooltip = e.Name,
            });
        }
        if (frame.Items.Count == 0 && hiddenSkipped > 0)
            frame.EmptyText = Manifest.Text("tray.emptyHidden", "此文件夹仅包含隐藏项目");
        return frame;
    }

    public override WidgetResult Invoke(WidgetCommand command)
    {
        string id = command?.Id ?? "";
        if (id == "openFolder")
        {
            ExecuteOpenFolder();
            return new WidgetResult { Handled = true };
        }
        return base.Invoke(command ?? new WidgetCommand());
    }

    private void ExecuteOpenFolder()
    {
        string root = _instance?.FolderPath ?? "";
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        try
        {
            // 打开文件夹：以舞台级通用动作 shell.open 交给宿主执行（由舞台按允许目标校验）。
            EmitEffect(new ProviderEffect { Type = "shell.open", Ref = root });
        }
        catch (Exception ex) { EmitLog("open-folder-fail: " + ex.Message); }
    }
}
