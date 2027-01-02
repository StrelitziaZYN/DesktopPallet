using System.Drawing;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Rendering;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// DialogWindow 的统一帧渲染分部：所有对话框（组件管理 / 关于 / 创建托盘 / 更改路径 / 插件输入 / 日历）
/// 都以「内置内容帧 WidgetFrame → WidgetSceneBuilder → WidgetRenderer → DisplayList」这一条链绘制与命中，
/// 与托盘共用同一渲染器、外延 chrome 与命中帧表。
/// </summary>
internal sealed partial class DialogWindow
{
    private const string EditCommand = "dlg:edit";
    private const string BrowseCommand = "dlg:browse";
    private const string SaveCommand = "dlg:save";
    private const string SaveIcon = "save";

    /// <summary>是否为文本输入类对话框（创建托盘 / 更改路径 / 插件通用输入）。</summary>
    private bool IsEditDialog => _mode is DialogMode.CreateTray or DialogMode.ChangePath or DialogMode.ProviderInput;

    /// <summary>区 5（右下外延）保存按钮矩形：与关闭按钮同源的八区外延几何。</summary>
    private RectangleF SaveRect =>
        ExtWindowLayout.Chrome(_state.Width, _state.Height, _scale, _metrics, 0f).BottomRight;

    /// <summary>
    /// 把一张内置内容帧映射进场景并交给帧渲染器整帧绘制：面板、外延 chrome（标题 / 关闭 / 槽位按钮）、
    /// 网格内容与悬浮高光全部由这条管线输出；调用方通过 setup 注入本模式的编辑态、槽位与悬停态。
    /// </summary>
    private void DrawWidgetFrame(WidgetFrame frame, int cols, int rows, Action<WidgetScene>? setup = null)
    {
        var renderer = _widgetRenderer ?? throw new InvalidOperationException("frame renderer not initialized");
        var ms = _widgetScene;
        var prevPhases = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var a in ms.Animations)
            if (!string.IsNullOrEmpty(a.Key)) prevPhases[a.Key] = a.Phase;
        var animations = new List<AnimState>(frame.Items.Count);
        var items = WidgetSceneBuilder.FromFrameItems(frame.Items, null, prevPhases, animations);

        ms.Animations = animations;
        ms.Width = _state.Width;
        ms.Height = _state.Height;
        ms.Scale = _scale;
        ms.IsLight = _state.IsLight;
        ms.AccentR = _state.AccentR;
        ms.AccentG = _state.AccentG;
        ms.AccentB = _state.AccentB;
        ms.Title = frame.Title;
        ms.TitleIcon = frame.Icon;
        ms.Status = frame.Status;
        ms.IsExternal = true;
        // 对话框面板使用 Liquid Glass 不透明基底（与托盘同一路径 / 边框），不额外绘制行卡片。
        // 不透明是必须的：WS_EX_NOREDIRECTIONBITMAP + DComp 下透明基底会透出桌面壁纸。
        ms.NoPanel = false;
        ms.PanelAlpha = LiquidGlass.DialogPanelAlpha;
        ms.SettingsButtonVisible = false;
        ms.Metrics = _metrics;
        ms.ExtX = WidgetGeometry.ExtX(_metrics);
        ms.ExtY = WidgetGeometry.ExtY(_metrics);
        ms.Columns = cols;
        ms.Rows = rows;
        ms.FrameLeft = 0f;
        ms.FrameTop = 0f;
        ms.PackLeft = -1f;
        ms.PackTop = -1f;
        ms.IconSize = _metrics.DisplayIconSize(_dpi / 96.0);
        ms.GridWidth = Math.Max(1, ms.Width - ms.ExtX * 2);
        ms.GridHeight = Math.Max(1, ms.Height - ms.ExtY * 2);
        ms.Items = items;
        WidgetSceneBuilder.ApplyGrid(ms, items);
        WidgetSceneBuilder.ApplyScrollbars(ms, frame, 0f, 0f);
        // 滚动两条路径由组件声明模式（frame.ScrollTarget）决定：
        // - "cell"（逐格）：内容高度超出所占单元格显示上限的条目各自独立滚动（见 SetupSettingsPerCellScroll），
        //   不走全局整页滚动，避免全页偏移/滚动条与逐条目滚动叠加；
        // - "page" 或缺省（整页）：ScrollMode=content 且 ContentHeight>0 时内容在整块功能区内整体平移
        //   （宿主统一管理偏移与滚动条映射），否则沿用逐项静态布局。
        bool perCell = string.Equals(frame.ScrollTarget, "cell", StringComparison.OrdinalIgnoreCase);
        float declaredContentH = !perCell && string.Equals(frame.ScrollMode, "content", StringComparison.OrdinalIgnoreCase)
            && frame.ContentHeight > 0 ? (float)frame.ContentHeight : 0f;
        ms.ContentScroll = declaredContentH > 0f;
        // 内容总高以帧声明 ContentHeight 为准（绝对定位行已按内容坐标布局）；ListRowHeight 清单流由渲染器实测。
        float measured = ms.ContentScroll ? renderer.MeasureContentHeight(ms, Math.Max(0.5f, ms.Scale)) : 0f;
        ms.ContentHeight = ms.ContentScroll ? Math.Max(declaredContentH, measured) : 0f;
        ms.MaxScroll = ms.ContentScroll ? Math.Max(0f, ms.ContentHeight - ms.GridHeight) : 0f;
        if (!ms.ContentScroll) { ms.ScrollOffset = 0f; ms.MaxScroll = 0f; }
        ms.PointerX = _state.PointerX;
        ms.PointerY = _state.PointerY;
        ms.HoverIndex = -1;
        ms.InlineEdit = null;
        ms.DropdownPopover = null;
        ms.FontScaleSpec = null;
        ms.FontPopoverVisible = false;
        ms.PluginSlots.Clear();
        ms.TopButtons.Clear();
        ms.ExtensionButtons.Clear();
        // 外延 chrome 的悬停 / 按下反馈走与托盘同源的 TrayButton 常量（区 3 关闭按钮）。
        ms.HoverButton = _closeHover ? TrayButton.Close : TrayButton.None;
        ms.PressedButton = _closePressed ? TrayButton.Close : TrayButton.None;
        setup?.Invoke(ms);
        DesktopPallet.Host.Services.ThemeBackgroundBinder.Apply(ms, renderer,
            Math.Max(1.0, _dpi / 96.0), ms.IsLight, ref _dialogBackgroundKey);
        WarmUpDialogIcons(ms);
        renderer.Draw(ms);
    }

    /// <summary>对话框图标位图缓存（键 = 资源变体 + 着色；图标为包内小图，同步解码一次后跨对话框复用）。</summary>
    private static readonly Dictionary<string, IconBitmap?> DialogIconCache = new(StringComparer.Ordinal);

    /// <summary>对话框图标解析器：当前图标包 → 内置图标包 dp.chrome-icons → chrome.fallback。</summary>
    private static IconResolver DialogIconResolver()
        => IconResolver.WithIconPack(DesktopPallet.Host.Services.ThemePackageService.Shared.ActiveIcon);

    /// <summary>
    /// 对话框帧图标预热（R1b）：当前图标包/内置图标包按当前主题/DPI 同步解码并按渲染器同一缓存键注入，
    /// 避免异步加载导致对话框首帧缺图标。渲染器仍只按别名取位图，不认识任何图标内容。
    /// </summary>
    private void WarmUpDialogIcons(WidgetScene s)
    {
        var renderer = _widgetRenderer;
        if (renderer == null) return;
        var resolver = DialogIconResolver();
        renderer.SetIconResolver(resolver, Math.Max(1.0, _dpi / 96.0));
        bool light = s.IsLight;
        double dpi = Math.Max(1.0, _dpi / 96.0);
        void Load(string? alias, uint tint)
        {
            if (string.IsNullOrWhiteSpace(alias)) return;
            if (!IconKeys.TryBuild(resolver, alias, dpi, light, tint, out string key, out var asset, out string resolved)) return;
            if (renderer.HasBitmap(key)) return;
            IconBitmap? bmp;
            lock (DialogIconCache)
            {
                if (!DialogIconCache.TryGetValue(key, out bmp))
                {
                    byte[]? bytes = asset.Store.Read(resolved);
                    bmp = IconLoader.DecodeAssetSync(bytes, IconTints.IsColorIcon(alias) ? 256 : 128, tint, out _);
                    DialogIconCache[key] = bmp;
                }
            }
            if (bmp != null) renderer.SetIcon(key, bmp);
        }
        uint primary = IconTints.Primary(light), iconDefault = IconTints.IconDefault(light), secondary = IconTints.Secondary(light);
        Load("chrome.close", iconDefault);
        Load("chrome.edit", iconDefault);
        Load("chrome.settings", iconDefault);
        Load("chrome.fallback", iconDefault);
        Load(IconRegistry.AppIconAlias, 0);
        Load("folder", iconDefault);
        Load("chrome.calendar", secondary);
        Load("chrome.chevronDown", secondary);
        Load(s.TitleIcon, iconDefault);
        foreach (var kv in s.PluginSlots) Load(kv.Value.Icon, kv.Key == TrayButton.BottomRight ? iconDefault : iconDefault);
        foreach (var b in s.TopButtons) Load(b.Icon, iconDefault);
        foreach (var b in s.ExtensionButtons) Load(b.Icon, string.Equals(b.Tone, "danger", StringComparison.OrdinalIgnoreCase) ? IconTints.White : iconDefault);
        foreach (var kv in s.IconBadges) Load(kv.Value.Icon, primary);
        foreach (var item in s.Items)
        {
            if (item.Elements == null)
            {
                Load(item.IconKey, primary);
                continue;
            }
            foreach (var el in item.Elements)
            {
                if (el.IsImage || el.IsSprite) continue;
                string ctrl = (el.Control ?? "").Trim().ToLowerInvariant();
                if (ctrl == "date") Load("chrome.calendar", secondary);
                else if (ctrl == "dropdown") Load("chrome.chevronDown", secondary);
                if (string.IsNullOrEmpty(el.Icon)) continue;
                bool ghost = ctrl == "button" && string.Equals((el.Tone ?? "").Trim(), "ghost", StringComparison.OrdinalIgnoreCase);
                Load(el.Icon, el.IconOnly
                    ? IconTints.ForAlias(el.Icon, primary)
                    : (ctrl == "button" && !ghost ? iconDefault : primary));
            }
        }
    }

    /// <summary>文本输入类对话框（创建托盘 / 更改路径 / 插件输入）的统一帧绘制入口。</summary>
    private void DrawEditUnified()
    {
        var frame = BuildEditFrame(out int inputElIndex);
        var el = frame.Items[0].Elements?[inputElIndex]
            ?? throw new InvalidOperationException("edit frame missing input element");
        float scale = Math.Max(0.5f, _scale);
        var fn = ExtWindowLayout.FunctionRect(_state.Width, _state.Height, _metrics);
        var inputRect = new RectangleF(fn.X + el.X * scale, fn.Y + el.Y * scale,
            Math.Max(1f, el.W * scale), Math.Max(1f, el.H * scale));
        DrawWidgetFrame(frame, 4, 1, ms =>
        {
            // 内容元素悬停高光：渲染器只对声明了命令的元素点亮（输入框 / 浏览按钮）。
            ms.HoverIndex = 0;
            // 自绘输入框：文本 / 选区 / 光标与窗口编辑态同源；光标闪烁由窗口定时器驱动。
            ms.InlineEdit = new WidgetInlineEdit
            {
                ItemIndex = 0,
                ElIndex = inputElIndex,
                CommandId = EditCommand,
                Text = _editText,
                Caret = Math.Clamp(_editCaret, 0, _editText.Length),
                CaretVisible = _editFocused && _caretVisible,
                SelectionStart = _editSelectionStart,
                MaxChars = 32767,
                Rect = inputRect,
            };
            // 区 5（右下外延）：保存按钮（与托盘同源的槽位按钮，点击回传、悬停反馈由渲染器统一输出）。
            ms.PluginSlots[TrayButton.BottomRight] = new WidgetSceneSlot
            {
                Icon = SaveIcon,
                CommandId = SaveCommand,
            };
            if (_state.PressedButton == TrayButton.BottomRight)
            {
                ms.PressedButton = TrayButton.BottomRight;
                ms.HoverButton = TrayButton.BottomRight;
            }
            else if (!_closeHover && _state.HoverButton == TrayButton.BottomRight)
            {
                ms.HoverButton = TrayButton.BottomRight;
            }
        });
    }

    /// <summary>
    /// 文本输入类对话框的内置内容帧：单个覆盖功能区的条目 + 元素层（标签 / 输入框 / 占位 / 浏览按钮 / 提示或错误）。
    /// 坐标与旧专用布局同源（逻辑像素，随 chrome scale 缩放并相对功能区原点定位）。
    /// </summary>
    private WidgetFrame BuildEditFrame(out int inputElIndex)
    {
        float s = Math.Max(0.5f, _scale);
        var fn = ExtWindowLayout.FunctionRect(_state.Width, _state.Height, _metrics);
        float fw = Math.Max(1f, fn.Width / s);
        const float mx = 18f;
        float contentW = Math.Max(1f, fw - mx * 2f);
        const float labelY = 10f, labelH = 18f;
        const float editH = 36f;
        float editY = labelY + labelH + 6f;
        bool showBrowse = _state.ShowBrowse;
        const float browseW = 36f, browseGap = 10f;
        float editW = Math.Max(1f, contentW - (showBrowse ? browseW + browseGap : 0f));
        float hintY = editY + editH + 8f;

        string titleIcon = _mode == DialogMode.ProviderInput ? "edit" : "folder";
        var frame = new WidgetFrame
        {
            Title = _state.Title,
            Icon = titleIcon,
            ShowSettingsButton = false,
        };
        var els = new List<WidgetFrameElement>();

        // 标签
        if (_state.Label.Length > 0)
        {
            els.Add(new WidgetFrameElement
            {
                Control = "label", Text = _state.Label, CellAnchor = "centerLeft",
                X = mx, Y = labelY, W = contentW, H = labelH,
            });
        }

        // 输入框（自绘：文本 / 选区 / 光标由渲染器按 InlineEdit 态绘制）
        inputElIndex = els.Count;
        els.Add(new WidgetFrameElement
        {
            Control = "input", Text = _editText, CommandId = EditCommand, CellAnchor = "centerLeft",
            X = mx, Y = editY, W = editW, H = editH,
        });

        // 空态占位（画在输入框底纹之上；无命令，不参与命中）
        if (_editText.Length == 0 && _state.Placeholder.Length > 0)
        {
            els.Add(new WidgetFrameElement
            {
                Control = "status", Tone = "muted", Text = _state.Placeholder, Value = -1, CellAnchor = "centerLeft",
                X = mx + 5f, Y = editY, W = Math.Max(1f, editW - 10f), H = editH,
            });
        }

        // 浏览按钮（图标按钮：文件夹字形）
        if (showBrowse)
        {
            els.Add(new WidgetFrameElement
            {
                Control = "button", Icon = "browse", CommandId = BrowseCommand,
                X = mx + editW + browseGap, Y = editY, W = browseW, H = editH,
            });
        }

        // 提示 / 错误行（错误覆盖提示）
        if (_state.Error.Length > 0)
        {
            els.Add(new WidgetFrameElement
            {
                Control = "status", Tone = "error", Text = _state.Error, Value = -1, CellAnchor = "centerLeft",
                X = mx + 2f, Y = hintY, W = Math.Max(1f, contentW - 4f), H = labelH,
            });
        }
        else if (_state.Hint.Length > 0)
        {
            els.Add(new WidgetFrameElement
            {
                Control = "status", Text = _state.Hint, Value = -1, CellAnchor = "centerLeft",
                X = mx + 2f, Y = hintY, W = Math.Max(1f, contentW - 4f), H = labelH,
            });
        }

        frame.Items.Add(new WidgetFrameItem
        {
            SpanCols = 4, SpanRows = 1, GridCol = 0, GridRow = 0,
            Elements = els,
        });
        return frame;
    }

    /// <summary>命中编辑类对话框内容元素上的命令（输入框 / 浏览按钮）；无命中返回 null。</summary>
    private string? HitEditCommand(float x, float y)
    {
        if (_widgetRenderer == null) return null;
        if (_mode is not (DialogMode.CreateTray or DialogMode.ChangePath or DialogMode.ProviderInput)) return null;
        var disp = _widgetRenderer.Display;
        if (disp.Entries.Count == 0) DrawEditUnified();
        return _widgetRenderer.HitElementCommand(0, x, y);
    }
}
