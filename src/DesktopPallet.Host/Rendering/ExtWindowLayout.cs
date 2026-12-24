using System.Drawing;
using DesktopPallet.Core;

namespace DesktopPallet.Host.Rendering;

/// <summary>
/// 外延窗口（组件管理 / 创建托盘 / 选择媒体源）与托盘共用的 8 区外延几何。
/// 规则与托盘完全同源：格 = DesktopMetrics.CellWidth × CellHeight（物理像素，已按 DPI 适配），
/// 四边各 2/5 格外延 = WidgetGeometry.ExtX / ExtY；窗口 = 整数格功能区 + 2×Ext。
/// 缩放只在 ChromeScale(metrics, dpiScale) 一处产生（用于 chrome 元素，不再作用于格与外延）。
/// 本类只提供几何，不改变 WidgetGeometry / WidgetGrid / 桌面网格对齐的任何既有规则。
/// </summary>
internal static class ExtWindowLayout
{
    /// <summary>chrome 元素缩放的唯一入口（与托盘 WidgetWindow._uiScale 同定义）。</summary>
    public static float ChromeScale(DesktopMetrics metrics, double dpiScale)
        => (float)Math.Max(0.5, metrics.ChromeScale(dpiScale));

    public static float S(float scale) => Math.Max(0.5f, scale);

    public static int FrameWidth(DesktopMetrics metrics, int cols)
        => Math.Max(1, cols) * Math.Max(1, metrics.CellWidth) + 2 * WidgetGeometry.ExtX(metrics);

    public static int FrameHeight(DesktopMetrics metrics, int rows)
        => Math.Max(1, rows) * Math.Max(1, metrics.CellHeight) + 2 * WidgetGeometry.ExtY(metrics);

    /// <summary>功能区矩形（整数个标准格），窗口内坐标从 (ExtX, ExtY) 起。</summary>
    public static RectangleF FunctionRect(int width, int height, DesktopMetrics metrics)
    {
        float ex = WidgetGeometry.ExtX(metrics), ey = WidgetGeometry.ExtY(metrics);
        return new RectangleF(ex, ey, Math.Max(1f, width - ex * 2f), Math.Max(1f, height - ey * 2f));
    }

    /// <summary>
    /// 与托盘同一套外延工具区布局：返回区 6 标题胶囊（Title）与区 3 关闭按钮（Close）。
    /// titleTextWidth 为标题文字的实测物理宽度；其余宿主槽位在对话框中不启用。
    /// </summary>
    public static ChromeLayout Chrome(int width, int height, float chromeScale, DesktopMetrics metrics, float titleTextWidth)
    {
        float s = S(chromeScale);
        return TrayChrome.Compute(width, height, s,
            WidgetGeometry.ExtX(metrics), WidgetGeometry.ExtY(metrics),
            Math.Max(1f, FunctionRect(width, height, metrics).Height), titleTextWidth, 0);
    }

    /// <summary>窗口格数（功能区列×行）：组件管理 3 行×7 列（左 3×3 + 右 3×4），
    /// 创建托盘 / 更改路径 1 行×4 列（保存动作移到区 5 外延右下后不再需要整行按钮）。
    /// 媒体源选择改用插件 manifest dialogs["mediaSource"] 的 columns×rows，由 DialogWindow 按 spec 计算窗口尺寸。</summary>
    public static (int Cols, int Rows) ManagerCells => (7, 3);
    public static (int Cols, int Rows) CreateTrayCells => (4, 1);

    /// <summary>未声明 dialogs["mediaSource"] 时的回退格数（与官方媒体控制 manifest 的 4×3 一致）。</summary>
    public static (int Cols, int Rows) MediaSourceFallbackCells => (4, 3);
}
