using DesktopPallet.Core;
using DesktopPallet.Host.Native;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;

namespace DesktopPallet.WinUI;

internal enum PathDialogMode
{
    CreateTray,
    ChangePath,
}

/// <summary>创建托盘 / 更改路径对话框（WinUI 3，DesktopAcrylicBackdrop 材质，FolderPicker 选择文件夹）。</summary>
internal sealed class PathDialog
{
    private readonly PathDialogMode _mode;
    private readonly string? _changeId;
    private readonly Action? _onSaved;
    private readonly Action? _onClosed;
    private readonly ConfigStore _store = new();
    private readonly Window _window;
    private readonly IntPtr _hwnd;
    private readonly TextBox _pathBox;
    private readonly TextBlock _error;
    private readonly Button _primary;
    private bool _finished;

    public Window Window => _window;

    public PathDialog(PathDialogMode mode, string? changeId, Action? onSaved, Action? onClosed)
    {
        _mode = mode;
        _changeId = changeId;
        _onSaved = onSaved;
        _onClosed = onClosed;

        _window = new Window
        {
            Title = mode == PathDialogMode.CreateTray ? "创建托盘" : "更改路径",
        };
        _window.SystemBackdrop = new DesktopAcrylicBackdrop();
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        _window.AppWindow.Resize(new SizeInt32(480, 300));
        CenterOnCursorMonitor(_window, 480, 300);

        var root = new Grid
        {
            Padding = new Thickness(24, 16, 24, 20),
            RowSpacing = 10,
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var heading = new TextBlock
        {
            Text = mode == PathDialogMode.CreateTray ? "创建托盘" : "更改路径",
            FontSize = 20,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        };
        AutomationProperties.SetAutomationId(heading, "path-heading");
        Grid.SetRow(heading, 0);
        root.Children.Add(heading);

        var hint = new TextBlock
        {
            Text = mode == PathDialogMode.CreateTray
                ? "点击「浏览…」在文件管理器中选择要变成托盘的文件夹，或直接输入路径。"
                : "输入或选择新的文件夹路径，保存后立即应用到桌面托盘。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75,
            FontSize = 12.5,
        };
        AutomationProperties.SetAutomationId(hint, "path-hint");
        Grid.SetRow(hint, 1);
        root.Children.Add(hint);

        var inputRow = new Grid { ColumnSpacing = 8 };
        inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _pathBox = new TextBox
        {
            PlaceholderText = "输入文件夹路径",
            FontSize = 13.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(_pathBox, "path-input");
        AutomationProperties.SetName(_pathBox, "文件夹路径");
        _pathBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                Submit();
            }
        };
        Grid.SetColumn(_pathBox, 0);
        inputRow.Children.Add(_pathBox);
        var browse = new Button
        {
            Content = "浏览…",
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(14, 6, 14, 6),
        };
        AutomationProperties.SetAutomationId(browse, "path-browse");
        browse.Click += (_, _) => Browse();
        Grid.SetColumn(browse, 1);
        inputRow.Children.Add(browse);
        Grid.SetRow(inputRow, 2);
        root.Children.Add(inputRow);

        _error = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Visibility = Visibility.Collapsed,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
        };
        AutomationProperties.SetAutomationId(_error, "path-error");
        Grid.SetRow(_error, 3);
        root.Children.Add(_error);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Spacing = 8,
        };
        var cancel = new Button { Content = "取消", MinWidth = 80 };
        AutomationProperties.SetAutomationId(cancel, "path-cancel");
        cancel.Click += (_, _) => _window.Close();
        _primary = new Button
        {
            Content = mode == PathDialogMode.CreateTray ? "创建托盘" : "保存路径",
            MinWidth = 96,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
        };
        AutomationProperties.SetAutomationId(_primary, "path-primary");
        _primary.Click += (_, _) => Submit();
        buttons.Children.Add(cancel);
        buttons.Children.Add(_primary);
        Grid.SetRow(buttons, 4);
        root.Children.Add(buttons);

        _window.Content = root;
        _window.Closed += (_, _) => _onClosed?.Invoke();

        // 初始化内容
        if (mode == PathDialogMode.ChangePath)
        {
            var cfg = _store.Load();
            var w = cfg.Widgets.FirstOrDefault(x => string.Equals(x.Id, _changeId, StringComparison.OrdinalIgnoreCase));
            if (w == null)
            {
                ShowError("该托盘已不存在，可能已被关闭。");
                _primary.IsEnabled = false;
            }
            else
            {
                _pathBox.Text = w.FolderPath;
                _pathBox.SelectAll();
            }
        }

        _window.Activate();
        _pathBox.Focus(FocusState.Programmatic);
    }

    public void BringToFront()
    {
        try { _window.Activate(); } catch { }
        _pathBox.Focus(FocusState.Programmatic);
    }

    internal static void CenterOnCursorMonitor(Window window, int widthDip, int heightDip)
    {
        try
        {
            uint dpi = Win32.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
            if (dpi == 0) dpi = 96;
            double scale = dpi / 96.0;
            int w = (int)Math.Round(widthDip * scale);
            int h = (int)Math.Round(heightDip * scale);
            window.AppWindow.Resize(new SizeInt32(w, h));
            var area = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Primary);
            var work = area.WorkArea;
            window.AppWindow.Move(new PointInt32(work.X + (work.Width - w) / 2, work.Y + (work.Height - h) / 2));
        }
        catch
        {
        }
    }

    private void ShowError(string message)
    {
        _error.Text = message;
        _error.Visibility = Visibility.Visible;
    }

    private void ClearError()
    {
        _error.Text = "";
        _error.Visibility = Visibility.Collapsed;
    }

    private void Browse()
    {
        string path = FolderPicker.Pick(_hwnd, "选择文件夹");
        if (path.Length == 0) return;
        _pathBox.Text = path;
        ClearError();
        _pathBox.Focus(FocusState.Programmatic);
    }

    private static string FolderNameOf(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    private void Submit()
    {
        if (_finished) return;
        string raw = (_pathBox.Text ?? "").Trim().Trim('"').Trim();
        if (raw.Length == 0)
        {
            ShowError("请输入或选择文件夹路径。");
            return;
        }
        string full;
        try
        {
            full = Path.GetFullPath(raw);
        }
        catch
        {
            ShowError("路径格式不正确，请检查后重试。");
            return;
        }
        if (!Directory.Exists(full))
        {
            ShowError("文件夹不存在，请检查路径。");
            return;
        }

        try
        {
            var config = _store.Load();
            if (_mode == PathDialogMode.ChangePath)
            {
                var target = config.Widgets.FirstOrDefault(w => string.Equals(w.Id, _changeId, StringComparison.OrdinalIgnoreCase));
                if (target == null)
                {
                    ShowError("该托盘已不存在，可能已被关闭。");
                    return;
                }
                target.FolderPath = full;
                target.DisplayName = FolderNameOf(full);
                target.Visible = true;
                _store.Save(config);
                FinishSave();
                return;
            }

            var existing = config.Widgets.FirstOrDefault(w => string.Equals(w.FolderPath, full, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                FinishSave();
                return;
            }

            int slot = config.Widgets.Count;
            bool useFolderWidget = FolderPicker.IsFolderTrayWidgetAvailable();
            var cfg = new WidgetConfig
            {
                Id = Guid.NewGuid().ToString("N"),
                Kind = useFolderWidget ? "folder-tray" : "folder",
                WidgetId = useFolderWidget ? "dp.folder-tray" : "",
                FolderPath = full,
                DisplayName = FolderNameOf(full),
                Form = WidgetForm.DesktopWidget,
                Columns = WidgetLimits.DefaultColumns,
                Rows = WidgetLimits.DefaultRows,
                X = 80 + (slot % 3) * 520,
                Y = 80 + (slot / 3) * 660,
                Visible = true,
            };
            config.Widgets.Add(cfg);
            if (!config.HasCreatedWidget)
            {
                config.HasCreatedWidget = true;
                config.StartWithWindows = true;
            }
            _store.Save(config);
            AutoStart.Apply(config.StartWithWindows, ToolLocator.FindHostExe());
            FinishSave();
        }
        catch (Exception ex)
        {
            ShowError("保存失败：" + ex.Message);
        }
    }

    private void FinishSave()
    {
        if (_finished) return;
        _finished = true;
        AppLog.Write($"path-dialog-saved mode={_mode} id={_changeId ?? ""}");
        try { _onSaved?.Invoke(); } catch (Exception ex) { AppLog.Write("path-dialog-saved-cb-fail: " + ex.Message); }
        _window.Close();
    }
}
