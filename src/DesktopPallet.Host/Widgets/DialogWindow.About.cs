using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Rendering;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// DialogWindow 的关于分部：与组件管理同样由宿主内置声明式内容帧经 WidgetRenderer 统一绘制，
/// 八区外延布局、仅右上关闭，不新增任何对话框模式扩展或通用模型字段。
/// </summary>
internal sealed partial class DialogWindow
{
    private void DrawAboutUnified()
    {
        if (_managerRenderer == null)
            throw new InvalidOperationException("about renderer not initialized");
        var animations = new List<AnimState>();
        var items = WidgetSceneBuilder.FromFrameItems(BuildAboutFrame().Items, null,
            new Dictionary<string, float>(), animations);
        var ms = _managerWidgetScene;
        ms.Animations = animations;
        ms.Width = _scene.Width;
        ms.Height = _scene.Height;
        ms.Scale = _scale;
        ms.IsLight = _scene.IsLight;
        ms.AccentR = _scene.AccentR;
        ms.AccentG = _scene.AccentG;
        ms.AccentB = _scene.AccentB;
        ms.Title = "关于";
        ms.TitleIcon = "service";
        ms.Status = "";
        ms.IsExternal = true;
        ms.NoPanel = false;
        ms.SettingsButtonVisible = false;
        ms.Metrics = _metrics;
        ms.ExtX = WidgetGeometry.ExtX(_metrics);
        ms.ExtY = WidgetGeometry.ExtY(_metrics);
        ms.Columns = 5;
        ms.Rows = 3;
        ms.FrameLeft = 0f;
        ms.FrameTop = 0f;
        ms.PackLeft = -1f;
        ms.PackTop = -1f;
        ms.IconSize = _metrics.DisplayIconSize(_dpi / 96.0);
        ms.GridWidth = Math.Max(1, ms.Width - ms.ExtX * 2);
        ms.GridHeight = Math.Max(1, ms.Height - ms.ExtY * 2);
        ms.Items = items;
        WidgetSceneBuilder.ApplyGrid(ms, items);
        ms.PointerX = _scene.PointerX;
        ms.PointerY = _scene.PointerY;
        ms.HoverIndex = -1;
        ms.HoverButton = _closeHover ? TrayButton.Close : TrayButton.None;
        ms.PressedButton = _closePressed ? TrayButton.Close : TrayButton.None;
        _managerRenderer.Draw(ms);
    }

    private static WidgetFrame BuildAboutFrame()
    {
        static WidgetFrameElement Label(float x, float y, float w, float h,
            string text, double fontScale, string anchor, bool accent = false) => new()
        {
            Units = "cell", X = x, Y = y, W = w, H = h,
            Control = accent ? "status" : "label",
            Value = accent ? 1 : -1,
            Text = text, FontScale = fontScale, CellAnchor = anchor,
        };

        return new WidgetFrame
        {
            Title = "关于",
            Icon = "service",
            ShowSettingsButton = false,
            Items =
            {
                new WidgetFrameItem
                {
                    SpanCols = 5, SpanRows = 3, GridCol = 0, GridRow = 0,
                    Elements = new List<WidgetFrameElement>
                    {
                        new WidgetFrameElement
                        {
                            Units = "cell", X = 0.42f, Y = 0.07f, W = 0.16f, H = 0.18f,
                            IconOnly = true, Icon = "service", CellAnchor = "center",
                        },
                        Label(0.06f, 0.28f, 0.88f, 0.14f, "DesktopPallet", 1.9, "center"),
                        Label(0.06f, 0.42f, 0.88f, 0.07f, "V0.6.0", 0.85, "center", accent: true),
                        Label(0.06f, 0.49f, 0.88f, 0.075f, "桌面托盘与效率插件平台", 0.95, "center"),
                        new WidgetFrameElement
                        {
                            Units = "cell", X = 0.18f, Y = 0.58f, W = 0.64f, H = 0.012f,
                            Control = "status", Block = "rule",
                        },
                        Label(0.16f, 0.62f, 0.18f, 0.075f, "作者", 0.9, "right"),
                        Label(0.36f, 0.62f, 0.48f, 0.075f, "StrelitziaZYN", 1.05, "left"),
                        Label(0.16f, 0.705f, 0.18f, 0.075f, "项目地址", 0.9, "right"),
                        Label(0.36f, 0.705f, 0.48f, 0.075f, "github.com/StrelitziaZYN/DesktopPallet", 0.92, "left", accent: true),
                        Label(0.16f, 0.79f, 0.18f, 0.075f, "开源协议", 0.9, "right"),
                        Label(0.36f, 0.79f, 0.48f, 0.075f, "MIT License", 1.05, "left"),
                    },
                },
            },
        };
    }
}
