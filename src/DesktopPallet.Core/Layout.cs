namespace DesktopPallet.Core;

/// <summary>桌面文件夹里的一个条目（只读快照）。</summary>
public sealed record FolderEntry(
    string Name,
    string FullPath,
    bool IsDirectory,
    uint Attributes,
    long Length,
    DateTime LastWriteUtc);

/// <summary>桌面 Shell 图标度量（物理像素，已按显示器 DPI 适配）。</summary>
/// <param name="SnapToGrid">系统是否开启“将图标与网格对齐/自动排列图标”。</param>
/// <param name="GridOriginX">桌面图标网格原点（屏幕坐标，物理像素，主显示器左上角）。</param>
/// <param name="GridOriginY">桌面图标网格原点（屏幕坐标，物理像素，主显示器左上角）。</param>
public readonly record struct DesktopMetrics(
    int IconSize,
    int SpacingX,
    int SpacingY,
    string Source,
    bool SnapToGrid = false,
    int GridOriginX = 0,
    int GridOriginY = 0)
{
    public int CellWidth => SpacingX > 0 ? SpacingX : IconSize + 16;
    public int CellHeight => SpacingY > 0 ? SpacingY : IconSize + 24;

    /// <summary>Windows 默认“中等图标”的逻辑尺寸（96 DPI 基准，与桌面 Shell Bag 的 IconSize 单位一致）。</summary>
    public const int ReferenceIconLogical = 48;

    /// <summary>按整格计算的网格内尺寸。</summary>
    public int GridWidth(int columns) => Math.Max(1, columns) * CellWidth;
    public int GridHeight(int rows) => Math.Max(1, rows) * CellHeight;

    /// <summary>桌面图标在本机实际显示的物理像素尺寸 = 逻辑尺寸（注册表 IconSize）× 显示器 DPI 缩放。</summary>
    public int DisplayIconSize(double dpiScale)
    {
        double s = Math.Max(0.5, dpiScale);
        int logical = IconSize > 0 ? IconSize : ReferenceIconLogical;
        return Math.Max(1, (int)Math.Round(logical * s, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// 托盘 UI 的统一缩放系数：以 DPI 缩放为基础，再乘桌面图标逻辑尺寸相对 48 的比例，
    /// 使外延按钮、标题字号、圆角与图标间距随桌面图标大小同步缩放，在不同图标尺寸与分辨率下保持视觉比例一致。
    /// </summary>
    public double ChromeScale(double dpiScale)
    {
        double s = Math.Max(0.5, dpiScale);
        int logical = IconSize > 0 ? IconSize : ReferenceIconLogical;
        double iconRatio = Math.Clamp(logical / (double)ReferenceIconLogical, 0.5, 2.5);
        return Math.Clamp(s * iconRatio, 0.6, 4.0);
    }

    /// <summary>位置吸附到桌面图标网格；系统未开启对齐设置时原样返回。</summary>
    public (int X, int Y) SnapPoint(int x, int y)
    {
        if (!SnapToGrid) return (x, y);
        int cw = Math.Max(1, CellWidth);
        int ch = Math.Max(1, CellHeight);
        int col = (int)Math.Round((x - GridOriginX) / (double)cw, MidpointRounding.AwayFromZero);
        int row = (int)Math.Round((y - GridOriginY) / (double)ch, MidpointRounding.AwayFromZero);
        return (GridOriginX + col * cw, GridOriginY + row * ch);
    }
}

/// <summary>目录枚举（只读，不解析快捷方式目标，不触发云端占位文件下载）。</summary>
public static class FolderReader
{
    public static IReadOnlyList<FolderEntry> Read(string folderPath, CancellationToken ct = default)
    {
        var list = new List<FolderEntry>();
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return list;
        }

        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = 0,
            MatchType = MatchType.Simple,
        };

        IEnumerable<FileSystemInfo> entries;
        try
        {
            entries = new DirectoryInfo(folderPath).EnumerateFileSystemInfos("*", enumeration);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return list;
        }

        foreach (var info in entries)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var attrs = (uint)info.Attributes;
                var isDir = (info.Attributes & FileAttributes.Directory) != 0;
                var length = isDir ? 0 : (info as FileInfo)?.Length ?? 0;
                list.Add(new FolderEntry(info.Name, info.FullName, isDir, attrs, length, info.LastWriteTimeUtc));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 条目在枚举期间消失或不可访问：跳过，下一次刷新会对齐。
            }
        }

        // 与资源管理器默认一致：文件夹优先，然后按名称自然升序。
        list.Sort(static (a, b) =>
        {
            var byKind = b.IsDirectory.CompareTo(a.IsDirectory);
            return byKind != 0 ? byKind : NaturalCompare(a.Name, b.Name);
        });
        return list;
    }

    public static int NaturalCompare(string? a, string? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a is null) return -1;
        if (b is null) return 1;
        return StrCmpLogicalW(a, b);
    }

    [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int StrCmpLogicalW(string psz1, string psz2);
}

public static class WidgetGeometry
{
    /// <summary>托盘边框四边各相对桌面图标网格外延 2/5 格（供放 8 区模型中的宿主区：标题、关闭、设置、滚动条）。</summary>
    public const int ExtensionNumerator = 2;
    public const int ExtensionDenominator = 5;

    /// <summary>相邻两个托盘之间留 1/5 格空隙：2/5 外延 + 1/5 间隙 + 2/5 外延 = 1 整格。</summary>
    public const int GapNumerator = 1;
    public const int GapDenominator = 5;

    public static int ExtX(DesktopMetrics metrics) =>
        (int)Math.Round(metrics.CellWidth * (double)ExtensionNumerator / ExtensionDenominator, MidpointRounding.AwayFromZero);

    public static int ExtY(DesktopMetrics metrics) =>
        (int)Math.Round(metrics.CellHeight * (double)ExtensionNumerator / ExtensionDenominator, MidpointRounding.AwayFromZero);

    /// <summary>托盘窗口宽 = 显示区（列×整格）+ 左右各 2/5 格外延。</summary>
    public static int PanelWidth(DesktopMetrics metrics, int columns) =>
        Math.Max(1, columns) * Math.Max(1, metrics.CellWidth) + 2 * ExtX(metrics);

    /// <summary>托盘窗口高 = 显示区（行×整格）+ 上下各 2/5 格外延。</summary>
    public static int PanelHeight(DesktopMetrics metrics, int rows) =>
        Math.Max(1, rows) * Math.Max(1, metrics.CellHeight) + 2 * ExtY(metrics);

    /// <summary>显示区（文件夹内容网格）在窗口内的左上角。</summary>
    public static (int X, int Y) DisplayOrigin(DesktopMetrics metrics) => (ExtX(metrics), ExtY(metrics));

    /// <summary>
    /// 把托盘窗口位置吸附到桌面网格：要求“显示区”的左上角落在桌面图标网格上，
    /// 窗口本身相对显示区向左上偏移 2/5 格外延。始终按网格吸附（无论系统是否开启自动排列）。
    /// </summary>
    /// <summary>
    /// 缩放拖动的线性尺寸反解：给定期望列数（含小数），返回对应窗口宽——按整格网格线而不是
    /// 取整后的整格宽度计算。这样在列数临界点附近拖动时，窗口边缘可以连续跟手移动，
    /// 而不是被「取整后的整格宽」阶跃跳变。
    /// 例：2/5 外延×2 + 4.3 格 → 期望宽 = extX*2 + 4.3 * cw。
    /// </summary>
    public static int LinearPanelWidth(DesktopMetrics metrics, double wantColsExact) =>
        Math.Max(1, (int)Math.Round(2 * ExtX(metrics) + wantColsExact * Math.Max(1, metrics.CellWidth), MidpointRounding.AwayFromZero));

    public static int LinearPanelHeight(DesktopMetrics metrics, double wantRowsExact) =>
        Math.Max(1, (int)Math.Round(2 * ExtY(metrics) + wantRowsExact * Math.Max(1, metrics.CellHeight), MidpointRounding.AwayFromZero));

    public static (int X, int Y) SnapWindow(DesktopMetrics metrics, int windowX, int windowY)
    {
        int cw = Math.Max(1, metrics.CellWidth);
        int ch = Math.Max(1, metrics.CellHeight);
        int ex = ExtX(metrics);
        int ey = ExtY(metrics);
        int displayX = windowX + ex;
        int displayY = windowY + ey;
        int col = (int)Math.Round((displayX - metrics.GridOriginX) / (double)cw, MidpointRounding.AwayFromZero);
        int row = (int)Math.Round((displayY - metrics.GridOriginY) / (double)ch, MidpointRounding.AwayFromZero);
        return (metrics.GridOriginX + col * cw - ex, metrics.GridOriginY + row * ch - ey);
    }
}
