using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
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
        DrawWidgetFrame(BuildAboutFrame(), 5, 3);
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
                            IconOnly = true, Icon = IconRegistry.AppIconAlias, CellAnchor = "center",
                        },
                        Label(0.06f, 0.28f, 0.88f, 0.14f, "DesktopPallet", 1.9, "center"),
                        Label(0.06f, 0.42f, 0.88f, 0.07f, "V0.6.1", 0.85, "center", accent: true),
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
                        Label(0.36f, 0.79f, 0.48f, 0.075f, "GPL-3.0", 1.05, "left"),
                    },
                },
            },
        };
    }
}
