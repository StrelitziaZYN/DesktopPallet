using System.Text;
using DesktopPallet.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;

namespace DesktopPallet.WinUI;

/// <summary>
/// 组件管理窗口（WinUI 3，MicaBackdrop 材质）：左栏组件列表（开关 / 增加托盘 / 版本·隔离·实例运行统计），
/// 右栏所选组件的实例管理（名称、标识、资源占用、状态标签、关闭/启动），底部版本/隔离/尺寸与脚本宿主占用。
/// </summary>
internal sealed class ManagerDialog
{
    private sealed class RowViews
    {
        public required Grid Container { get; init; }
        public required ToggleSwitch Toggle { get; init; }
    }

    private readonly WidgetManagerContext _ctx;
    private readonly Window _window;
    private readonly IntPtr _hwnd;
    private readonly ListView _componentList;
    private readonly ListView _instanceList;
    private readonly TextBlock _componentEmpty;
    private readonly TextBlock _instanceEmpty;
    private readonly TextBlock _footer;
    private readonly TextBlock _runtime;
    private readonly TextBlock _rejected;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;

    private List<WidgetManagerItem> _items = new();
    private List<WidgetManagerInstance> _instances = new();
    private string _selectedId = "";
    private bool _suppressSelection;
    private bool _suppressToggle;
    private string _lastSig = "";
    private bool _closed;

    public Window Window => _window;
    public event Action? Closed;

    public ManagerDialog(WidgetManagerContext ctx)
    {
        _ctx = ctx;
        _window = new Window { Title = "组件管理" };
        _window.SystemBackdrop = new MicaBackdrop();
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        _window.AppWindow.Resize(new SizeInt32(760, 492));
        PathDialog.CenterOnCursorMonitor(_window, 760, 492);

        var root = new Grid
        {
            Padding = new Thickness(20, 12, 20, 14),
            RowSpacing = 6,
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 列标题
        var headers = new Grid { ColumnSpacing = 14 };
        headers.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(316) });
        headers.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var leftHeader = new TextBlock { Text = "组件", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        AutomationProperties.SetAutomationId(leftHeader, "manager-header-components");
        var rightHeader = new TextBlock { Text = "实例管理", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        AutomationProperties.SetAutomationId(rightHeader, "manager-header-instances");
        Grid.SetColumn(rightHeader, 1);
        headers.Children.Add(leftHeader);
        headers.Children.Add(rightHeader);
        Grid.SetRow(headers, 0);
        root.Children.Add(headers);

        // 两栏列表
        var content = new Grid { ColumnSpacing = 14 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(316) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(content, 1);

        // 左栏
        var leftWrap = new Grid();
        _componentList = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = false,
            Padding = new Thickness(0),
        };
        AutomationProperties.SetAutomationId(_componentList, "manager-components");
        ScrollViewer.SetVerticalScrollBarVisibility(_componentList, ScrollBarVisibility.Auto);
        _componentList.SelectionChanged += OnComponentSelectionChanged;
        leftWrap.Children.Add(_componentList);
        _componentEmpty = new TextBlock
        {
            Text = "未检测到已安装的组件",
            Opacity = 0.65,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(_componentEmpty, "manager-components-empty");
        leftWrap.Children.Add(_componentEmpty);
        Grid.SetColumn(leftWrap, 0);
        content.Children.Add(leftWrap);

        // 右栏
        var rightWrap = new Grid();
        _instanceList = new ListView
        {
            SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = false,
            Padding = new Thickness(0),
        };
        AutomationProperties.SetAutomationId(_instanceList, "manager-instances");
        rightWrap.Children.Add(_instanceList);
        _instanceEmpty = new TextBlock
        {
            Text = "该组件暂无实例，点击「增加托盘」创建",
            Opacity = 0.65,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(_instanceEmpty, "manager-instances-empty");
        rightWrap.Children.Add(_instanceEmpty);
        Grid.SetColumn(rightWrap, 1);
        content.Children.Add(rightWrap);
        root.Children.Add(content);

        // 底部信息
        var footerRow = new Grid { ColumnSpacing = 8 };
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _footer = new TextBlock { FontSize = 11.5, Opacity = 0.75, TextTrimming = TextTrimming.CharacterEllipsis };
        AutomationProperties.SetAutomationId(_footer, "manager-footer");
        _runtime = new TextBlock { FontSize = 11.5, Opacity = 0.75 };
        AutomationProperties.SetAutomationId(_runtime, "manager-runtime");
        Grid.SetColumn(_runtime, 1);
        footerRow.Children.Add(_footer);
        footerRow.Children.Add(_runtime);
        Grid.SetRow(footerRow, 2);
        root.Children.Add(footerRow);

        _rejected = new TextBlock
        {
            FontSize = 11.5,
            Opacity = 0.75,
            Visibility = Visibility.Collapsed,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
        };
        AutomationProperties.SetAutomationId(_rejected, "manager-rejected");
        Grid.SetRow(_rejected, 3);
        root.Children.Add(_rejected);

        var esc = new KeyboardAccelerator { Key = VirtualKey.Escape };
        esc.Invoked += (_, e) =>
        {
            e.Handled = true;
            _window.Close();
        };
        root.KeyboardAccelerators.Add(esc);

        _timer = _window.DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(1000);
        _timer.IsRepeating = true;
        _timer.Tick += (_, _) => LiveRefresh();

        _window.Content = root;
        _window.Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            Closed?.Invoke();
        };

        _timer.Start();

        _window.Activate();
        Reload(selectId: null);
    }

    public void BringToFront()
    {
        try { _window.Activate(); } catch { }
    }

    private static string TierLabel(string tier)
    {
        return tier.ToLowerInvariant() switch
        {
            "inproc" => "进程内（内置）",
            "quickjs-vm" => "QuickJS 脚本",
            _ => tier,
        };
    }

    private static string TierShort(string tier)
    {
        return tier.ToLowerInvariant() switch
        {
            "inproc" => "进程内",
            "quickjs-vm" => "QuickJS",
            _ => tier,
        };
    }

    private string CurrentSig()
    {
        var sb = new StringBuilder();
        sb.Append(_selectedId).Append('#');
        foreach (var it in _items)
        {
            sb.Append(it.Id).Append(',').Append(it.Enabled).Append(',').Append(it.InstanceCount).Append(',')
              .Append(it.RunningCount).Append(',').Append(it.Name).Append(';');
        }
        sb.Append('|');
        foreach (var inst in _instances)
        {
            sb.Append(inst.Id).Append(',').Append(inst.Running).Append(',').Append(inst.Name).Append(',')
              .Append(inst.Resource).Append(',').Append(inst.Detail).Append(';');
        }
        return sb.ToString();
    }

    private void Reload(string? selectId)
    {
        if (_closed) return;
        try
        {
            _items = _ctx.LoadItems().ToList();
        }
        catch (Exception ex)
        {
            AppLog.Write("manager-load-items-fail: " + ex.Message);
            _items = new List<WidgetManagerItem>();
        }

        string wanted = selectId ?? _selectedId;
        int index = !string.IsNullOrEmpty(wanted)
            ? _items.FindIndex(i => string.Equals(i.Id, wanted, StringComparison.OrdinalIgnoreCase))
            : -1;
        if (index < 0 && _items.Count > 0) index = 0;
        _selectedId = index >= 0 ? _items[index].Id : "";

        _suppressSelection = true;
        try
        {
            _componentList.SelectedIndex = index;
        }
        catch { }
        _suppressSelection = false;

        _instances = LoadInstances(_selectedId);
        RenderAll();
        _lastSig = CurrentSig();
    }

    private List<WidgetManagerInstance> LoadInstances(string widgetId)
    {
        if (string.IsNullOrEmpty(widgetId)) return new List<WidgetManagerInstance>();
        try
        {
            return _ctx.LoadInstances(widgetId).ToList();
        }
        catch (Exception ex)
        {
            AppLog.Write("manager-load-instances-fail: " + ex.Message);
            return new List<WidgetManagerInstance>();
        }
    }

    private void LiveRefresh()
    {
        if (_closed) return;
        try
        {
            var items = _ctx.LoadItems().ToList();
            string selId = _selectedId;
            // 先同步选择：若选中组件仍存在则保持
            var instances = selId.Length > 0 ? LoadInstances(selId) : new List<WidgetManagerInstance>();
            var sb = new StringBuilder();
            sb.Append(selId).Append('#');
            var oldItems = _items;
            var oldInstances = _instances;
            _items = items;
            _instances = instances;
            string sig = CurrentSig();
            if (sig == _lastSig) return;
            _lastSig = sig;
            // 结构变化仅更新内容：保持选择不变
            if (!items.Any(i => string.Equals(i.Id, selId, StringComparison.OrdinalIgnoreCase)) && items.Count > 0)
            {
                _selectedId = items[0].Id;
                _instances = LoadInstances(_selectedId);
                _suppressSelection = true;
                try { _componentList.SelectedIndex = 0; } catch { }
                _suppressSelection = false;
            }
            RenderAll();
        }
        catch (Exception ex)
        {
            AppLog.Write("manager-live-refresh-fail: " + ex.Message);
        }
    }

    private void RenderAll()
    {
        RenderComponents();
        RenderInstances();
        RenderFooter();
    }

    private void RenderComponents()
    {
        _suppressToggle = true;
        // 清空/重建 Items 会触发 SelectionChanged，必须抑制，否则会清掉 _selectedId 与实例列表
        _suppressSelection = true;
        _componentList.Items.Clear();
        for (int i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            var row = new Grid
            {
                Height = 62,
                Padding = new Thickness(10, 6, 8, 6),
                ColumnSpacing = 8,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            };
            AutomationProperties.SetAutomationId(row, "manager-item:" + item.Id);
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            var name = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(item.Name) ? item.Id : item.Name,
                FontSize = 13.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            };
            AutomationProperties.SetAutomationId(name, "manager-name:" + item.Id);
            var sub = new TextBlock
            {
                Text = $"v{(string.IsNullOrEmpty(item.Version) ? "?" : item.Version)} · {TierShort(item.IsolationTier)} · 实例 {item.InstanceCount} · 运行 {item.RunningCount}",
                FontSize = 11.5,
                Opacity = 0.7,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            };
            texts.Children.Add(name);
            texts.Children.Add(sub);
            Grid.SetColumn(texts, 0);
            row.Children.Add(texts);

            var toggle = new ToggleSwitch
            {
                IsOn = item.Enabled,
                OnContent = "",
                OffContent = "",
                MinWidth = 0,
                Width = 44,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0),
                Padding = new Thickness(0),
            };
            AutomationProperties.SetAutomationId(toggle, "manager-toggle:" + item.Id);
            AutomationProperties.SetName(toggle, "启用 " + item.Name);
            string idCapture = item.Id;
            toggle.Toggled += (_, _) =>
            {
                if (_suppressToggle) return;
                ToggleItem(idCapture);
            };
            Grid.SetColumn(toggle, 1);
            row.Children.Add(toggle);

            var add = new Button
            {
                Content = "增加托盘",
                MinWidth = 66,
                Height = 26,
                Padding = new Thickness(8, 0, 8, 0),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAutomationId(add, "manager-add:" + item.Id);
            AutomationProperties.SetName(add, "为 " + item.Name + " 增加托盘");
            add.Click += (_, _) => AddInstance(idCapture);
            Grid.SetColumn(add, 2);
            row.Children.Add(add);

            _componentList.Items.Add(row);
        }
        _componentEmpty.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _componentList.Visibility = _items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        // 重建后恢复原来的组件选择，保持右栏实例列表不跳空
        int selected = _items.FindIndex(i => string.Equals(i.Id, _selectedId, StringComparison.OrdinalIgnoreCase));
        try { _componentList.SelectedIndex = selected; } catch { }
        _suppressSelection = false;
        _suppressToggle = false;
    }

    private void RenderInstances()
    {
        _instanceList.Items.Clear();
        for (int i = 0; i < _instances.Count; i++)
        {
            var inst = _instances[i];
            var row = new Grid
            {
                Height = 62,
                Padding = new Thickness(10, 6, 8, 6),
                ColumnSpacing = 8,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            };
            AutomationProperties.SetAutomationId(row, "instance-row:" + inst.Id);
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
            var name = new TextBlock
            {
                Text = inst.Name,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            };
            AutomationProperties.SetAutomationId(name, "instance-name:" + inst.Id);
            var detail = new TextBlock
            {
                Text = inst.Detail,
                FontSize = 11,
                Opacity = 0.65,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            };
            var resource = new TextBlock
            {
                Text = inst.Resource,
                FontSize = 11,
                Opacity = 0.8,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            };
            texts.Children.Add(name);
            texts.Children.Add(detail);
            texts.Children.Add(resource);
            Grid.SetColumn(texts, 0);
            row.Children.Add(texts);

            var badgeBorder = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8, 3, 8, 3),
                VerticalAlignment = VerticalAlignment.Center,
                Background = inst.Running
                    ? new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x30, 0x00, 0x78, 0xD4))
                    : new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x24, 0x80, 0x80, 0x80)),
                Child = new TextBlock
                {
                    Text = inst.Running ? "运行中" : "已关闭",
                    FontSize = 11,
                },
            };
            AutomationProperties.SetAutomationId(badgeBorder, "instance-badge:" + inst.Id);
            Grid.SetColumn(badgeBorder, 1);
            row.Children.Add(badgeBorder);

            var action = new Button
            {
                Content = inst.Running ? "关闭" : "启动",
                MinWidth = 52,
                Height = 26,
                Padding = new Thickness(8, 0, 8, 0),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAutomationId(action, "instance-action:" + inst.Id);
            string instId = inst.Id;
            bool running = inst.Running;
            action.Click += (_, _) => ToggleInstance(instId, running);
            Grid.SetColumn(action, 2);
            row.Children.Add(action);

            _instanceList.Items.Add(row);
        }
        _instanceEmpty.Visibility = _instances.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _instanceList.Visibility = _instances.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RenderFooter()
    {
        string footer = "";
        int sel = _items.FindIndex(i => string.Equals(i.Id, _selectedId, StringComparison.OrdinalIgnoreCase));
        if (sel >= 0)
        {
            var it = _items[sel];
            string ver = string.IsNullOrEmpty(it.Version) ? "未记录" : "v" + it.Version;
            footer = $"版本：{ver} · 隔离：{TierLabel(it.IsolationTier)} · {it.Columns}×{it.Rows}";
        }
        _footer.Text = footer;
        try { _runtime.Text = _ctx.RuntimeSummary() ?? ""; } catch { _runtime.Text = ""; }
        try
        {
            int rejected = _ctx.RejectedCount();
            _rejected.Text = rejected > 0 ? $"另有 {rejected} 个组件加载失败（详见 host.log）" : "";
            _rejected.Visibility = rejected > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch
        {
            _rejected.Visibility = Visibility.Collapsed;
        }
    }

    private void OnComponentSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        int index = _componentList.SelectedIndex;
        if (index < 0 || index >= _items.Count)
        {
            _selectedId = "";
            _instances = new List<WidgetManagerInstance>();
            RenderInstances();
            RenderFooter();
            return;
        }
        var id = _items[index].Id;
        if (string.Equals(id, _selectedId, StringComparison.OrdinalIgnoreCase) && _instances.Count > 0) return;
        _selectedId = id;
        _instances = LoadInstances(_selectedId);
        RenderInstances();
        RenderFooter();
        _lastSig = CurrentSig();
    }

    private WidgetManagerItem? FindItem(string widgetId) =>
        _items.FirstOrDefault(i => string.Equals(i.Id, widgetId, StringComparison.OrdinalIgnoreCase));

    private void ToggleItem(string widgetId)
    {
        var item = FindItem(widgetId);
        if (item == null) return;
        try { _ctx.Toggle(item); } catch (Exception ex) { AppLog.Write("manager-toggle-fail: " + ex.Message); }
        Reload(widgetId);
    }

    private void AddInstance(string widgetId)
    {
        var item = FindItem(widgetId);
        if (item == null) return;
        string? folder = null;
        if (string.Equals(item.Kind, "folder-tray", StringComparison.OrdinalIgnoreCase))
        {
            folder = FolderPicker.Pick(_hwnd, "选择要添加为托盘的文件夹");
            if (string.IsNullOrEmpty(folder)) return;
        }
        int before = _instances.Count;
        try { _ctx.AddInstance(item, folder); } catch (Exception ex) { AppLog.Write("manager-add-fail: " + ex.Message); }
        Reload(widgetId);
        if (_instances.Count > 0)
        {
            try { _instanceList.ScrollIntoView(_instances[^1]); } catch { }
        }
        AppLog.Write($"manager-add-instance {widgetId}: {before} -> {_instances.Count}");
    }

    private void ToggleInstance(string instanceId, bool running)
    {
        try
        {
            if (running) _ctx.CloseInstance(instanceId);
            else _ctx.StartInstance(instanceId);
        }
        catch (Exception ex)
        {
            AppLog.Write("manager-instance-toggle-fail: " + ex.Message);
        }
        string sel = _selectedId;
        _items = _ctx.LoadItems().ToList();
        _instances = LoadInstances(sel);
        RenderAll();
        _lastSig = CurrentSig();
    }
}
