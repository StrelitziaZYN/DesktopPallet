using System.Drawing;
using DeskWidgets.Core;

namespace DeskWidgets.Host.Rendering;

internal sealed class WidgetSceneItem
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public bool IsDirectory { get; init; }
}

/// <summary>一帧托盘绘制所需的全部状态（物理像素坐标）。</summary>
internal sealed class WidgetScene
{
    public int Width { get; set; }
    public int Height { get; set; }
    public float Scale { get; set; } = 1f;
    /// <summary>托盘背景不透明度（0.2–1.0）；只影响底板 alpha，不影响文字与图标。</summary>
    public float BackgroundOpacity { get; set; } = (float)WidgetLimits.DefaultBackgroundOpacity;
    public bool IsLight { get; set; } = true;
    public byte AccentR { get; set; } = 0;
    public byte AccentG { get; set; } = 0x67;
    public byte AccentB { get; set; } = 0xC0;

    public string Title { get; set; } = "";
    public DesktopMetrics Metrics { get; set; } = new(48, 112, 147, "default");
    public int Columns { get; set; } = 3;
    public int Rows { get; set; } = 4;

    /// <summary>显示区（文件夹内容网格）在窗口内的左上角 = 四边 2/5 格外延。</summary>
    public int ExtX { get; set; }
    public int ExtY { get; set; }

    /// <summary>显示区网格矩形（物理像素）：从 (ExtX, ExtY) 起，尺寸 = 列×格宽 × 行×格高。</summary>
    public RectangleF DisplayRect => new(ExtX, ExtY, GridWidth, GridHeight);

    public int GridWidth { get; set; }
    public int GridHeight { get; set; }
    public int IconSize { get; set; } = 48; // 物理像素

    public float ScrollOffset { get; set; }
    public float MaxScroll { get; set; }
    public int HoverIndex { get; set; } = -1;
    public int SelectedIndex { get; set; } = -1;

    /// <summary>外延工具区交互状态：TrayButton 常量。</summary>
    public int HoverButton { get; set; } = TrayButton.None;
    public int PressedButton { get; set; } = TrayButton.None;
    public bool OpacityPopoverOpen { get; set; }
    public bool OpacitySliderActive { get; set; }

    /// <summary>拖拽文件经过本托盘时的落点高亮。</summary>
    public bool DropHighlight { get; set; }

    public bool IsEmpty { get; set; }
    public string EmptyText { get; set; } = "此文件夹为空";

    public List<WidgetSceneItem> Items { get; set; } = new();
}
