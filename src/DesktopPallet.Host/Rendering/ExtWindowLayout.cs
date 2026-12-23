using System.Drawing;
using DesktopPallet.Core;

namespace DesktopPallet.Host.Rendering;

/// <summary>
/// 外延窗口（组件管理 / 创建托盘 / 选择媒体源）与托盘共用的 8 区外延几何。
/// 规则与托盘完全同源：Cell=112×147 标准格，四边各 2/5 格外延（45 / 59），
/// 窗口 = 整数格功能区 + 2×Ext；区 6 标题胶囊与区 3 关闭按钮直接由 TrayChrome.Compute 给出。
/// 本类只提供几何，不改变 WidgetGeometry / WidgetGrid / 桌面网格对齐的任何既有规则。
/// </summary>
internal static class ExtWindowLayout
{
    /// <summary>标准格逻辑宽（与 DesktopMetrics 本机度量一致）。</summary>
    public const float CellW = 112f;
    /// <summary>标准格逻辑高。</summary>
    public const float CellH = 147f;
    /// <summary>水平外延 = round(0.4 × 112)。</summary>
    public const float ExtX = 45f;
    /// <summary>垂直外延 = round(0.4 × 147)。</summary>
    public const float ExtY = 59f;

    public static float S(float scale) => Math.Max(0.5f, scale);

    public static int FrameWidth(int cols, float scale) => (int)Math.Round((cols * CellW + 2f * ExtX) * S(scale));
    public static int FrameHeight(int rows, float scale) => (int)Math.Round((rows * CellH + 2f * ExtY) * S(scale));

    /// <summary>功能区矩形（整数个标准格），窗口内坐标从 (ExtX, ExtY) 起。</summary>
    public static RectangleF FunctionRect(int width, int height, float scale)
    {
        float s = S(scale);
        float ex = ExtX * s, ey = ExtY * s;
        return new RectangleF(ex, ey, Math.Max(1f, width - ex * 2f), Math.Max(1f, height - ey * 2f));
    }

    /// <summary>
    /// 与托盘同一套外延工具区布局：返回区 6 标题胶囊（Title）与区 3 关闭按钮（Close）。
    /// titleTextWidth 为标题文字的实测物理宽度；其余宿主槽位在对话框中不启用。
    /// </summary>
    public static ChromeLayout Chrome(int width, int height, float scale, float titleTextWidth)
    {
        float s = S(scale);
        return TrayChrome.Compute(width, height, s, ExtX * s, ExtY * s,
            Math.Max(1f, FunctionRect(width, height, s).Height), titleTextWidth, 0);
    }

    /// <summary>三窗口格数（功能区列×行）。</summary>
    public static (int Cols, int Rows) ManagerCells => (7, 2);
    public static (int Cols, int Rows) CreateTrayCells => (4, 1);
    public static (int Cols, int Rows) MediaSourceCells => (3, 2);
}
