namespace DesktopPallet.WinUI;

/// <summary>组件管理左侧的一行组件（由宿主依据注册表与配置生成）。</summary>
internal sealed class WidgetManagerItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Version { get; init; } = "";
    public string IsolationTier { get; init; } = "quickjs-vm";
    public bool Enabled { get; init; }
    public int Columns { get; init; } = 3;
    public int Rows { get; init; } = 2;
    public int InstanceCount { get; init; }
    public int RunningCount { get; init; }
}

/// <summary>组件管理右侧实例管理区的一行实例：状态、占用资源与快速关闭/启动。</summary>
internal sealed class WidgetManagerInstance
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Resource { get; init; } = "";
    public bool Running { get; init; }
}

/// <summary>组件管理界面的宿主上下文：界面本身不接触注册表与配置文件。</summary>
internal sealed class WidgetManagerContext
{
    public required Func<IReadOnlyList<WidgetManagerItem>> LoadItems { get; init; }
    public required Func<string, IReadOnlyList<WidgetManagerInstance>> LoadInstances { get; init; }
    public required Func<WidgetManagerItem, bool> Toggle { get; init; }
    public required Func<WidgetManagerItem, string?, bool> AddInstance { get; init; }
    public required Func<string, bool> CloseInstance { get; init; }
    public required Func<string, bool> StartInstance { get; init; }
    public Func<string> RuntimeSummary { get; init; } = () => "";
    public Func<int> RejectedCount { get; init; } = () => 0;
}
