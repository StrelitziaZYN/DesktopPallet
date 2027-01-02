using System.Drawing;

namespace DesktopPallet.Host.Rendering;

/// <summary>
/// 外延区 8 区模型（模型 A：宿主保留标准槽位，2/5/8 开放给插件）。
/// 区号与产品规范一致，作为命中、绘制与 widget 槽位声明的统一编号。
/// </summary>
internal static class TrayZone
{
    public const int None = -1;
    public const int Back = 1;          // 左上角：宿主返回按钮（从设置页返回）
    public const int Top = 2;           // 上边：插件开放
    public const int Close = 3;         // 右上角：宿主关闭托盘按钮
    public const int Scroll = 4;        // 右边：宿主滚动条
    public const int BottomRight = 5;   // 右下角：插件开放（原透明度按钮位置，已取消）
    public const int Title = 6;         // 下边：宿主显示插件名 / 文件夹名
    public const int Settings = 7;      // 左下角：宿主插件实例设置按钮
    public const int Left = 8;          // 左边：插件开放
    public const int RightMiddle = 9;   // 右外延中部：与区 8 水平镜像的插件开放按钮盒（位于区 4 右外延带中段）

    /// <summary>宿主保留区：1 / 3 / 4 / 6 / 7。</summary>
    public static bool IsHostZone(int zone) =>
        zone is Back or Close or Scroll or Title or Settings;

    /// <summary>插件开放区：2 / 5 / 8 / 9（9 = 右外延中部按钮盒）。</summary>
    public static bool IsPluginZone(int zone) =>
        zone is Top or BottomRight or Left or RightMiddle;
}

/// <summary>
/// 外延区可交互按钮编号（值 = 8 区区号）。仅宿主保留区参与命中与绘制；
/// 2/5/8 为插件开放区，宿主当前不放置标准槽位。
/// </summary>
internal static class TrayButton
{
    public const int None = TrayZone.None;
    public const int Title = TrayZone.Title;
    public const int Close = TrayZone.Close;
    public const int Path = TrayZone.Settings;
    public const int TopLeft = TrayZone.Back;
    // 插件开放区（2/5/8）：仅当 widget 通过 frame.Slots 声明对应槽位时显示/命中/回传命令
    public const int Top = TrayZone.Top;
    public const int BottomRight = TrayZone.BottomRight;
    public const int Left = TrayZone.Left;
    public const int Right = TrayZone.RightMiddle;
    /// <summary>上外延区按钮组：TopGroupBase + 组内序号（与 8 区编号错开）。</summary>
    public const int TopGroupBase = 100;
    public const int TopGroupMax = 5;
    /// <summary>底部外延标题区标签组（设置对话框）：HubTabBase + 标签序号。</summary>
    public const int HubTabBase = 600;
    public const int HubTabMax = 8;
    /// <summary>宿主通用字号入口（区 5，由 frame.FontScale 声明启用）：点击展开字号浮动条，非插件槽位。</summary>
    public const int FontScale = 300;
    /// <summary>左外延按行按钮列（由 frame.ExtensionButtons 声明）：ExtButtonBase + 行序号。</summary>
    public const int ExtButtonBase = 400;
    public const int ExtButtonMax = 48;
    /// <summary>下拉控件浮层候选项：DropdownBase + 选项序号。</summary>
    public const int DropdownBase = 500;
    public const int DropdownMax = 12;
}

internal readonly record struct ChromeLayout(
    RectangleF Title,
    RectangleF Close,
    RectangleF Path,
    RectangleF ScrollTrack,
    RectangleF TopLeft,
    RectangleF Top,
    RectangleF BottomRight,
    RectangleF Left,
    RectangleF Right)
{
    /// <summary>上外延区按钮组内每个按钮的矩形（按声明顺序水平居中固定）。</summary>
    public RectangleF[] TopButtonRects { get; init; } = Array.Empty<RectangleF>();

    /// <summary>按 8 区区号取对应槽位矩形（无此区返回空矩形）。</summary>
    public RectangleF RectForZone(int zone) => zone switch
    {
        TrayZone.Back => TopLeft,
        TrayZone.Top => Top,
        TrayZone.Close => Close,
        TrayZone.Scroll => ScrollTrack,
        TrayZone.BottomRight => BottomRight,
        TrayZone.Title => Title,
        TrayZone.Settings => Path,
        TrayZone.Left => Left,
        TrayZone.RightMiddle => Right,
        _ => RectangleF.Empty,
    };
}

/// <summary>
/// 四边 2/5 格宽的外延区布局（物理像素），按 8 区模型摆放：
/// 1 左上返回（widget 声明时显示）、3 右上关闭、4 右滚动条、6 下边标题、7 左下设置/路径；
/// 2 上边、5 右下、8 左边为插件开放区，宿主不绘制标准按钮。
/// 所有尺寸以 scale（= DPI 缩放 × 桌面图标逻辑尺寸 / 48）为基准，随桌面图标大小同步缩放。
/// </summary>
/// <summary>
/// 字号浮动条布局（画布坐标，物理像素）：由渲染器按右下外延区按钮盒锚定计算并暴露，
/// 命中与绘制严格同源。Panel 用于「点击外部收起」判定，Track 为拖拉命中带，Reset 为复位命中区。
/// </summary>
internal readonly record struct FontPopoverLayout(
    RectangleF Panel, RectangleF Track, RectangleF Reset)
{
    public static FontPopoverLayout Empty => new(RectangleF.Empty, RectangleF.Empty, RectangleF.Empty);
    public bool Visible => Panel.Width > 1f;
}

internal static class TrayChrome
{
    // 底部工具区图标（标题 / 设置）共用的图标盒与间距系数。
    // 布局计算与绘制必须引用同一组常量，否则可用文字宽会被多减/少减，导致文件名被截断。
    // 图标盒 = 按钮边长（btn = 32 × scale）的 80%：外延区图标统一占按钮区域的 80%，不占满按钮。
    public const float IconBoxFactor = 20f;
    /// <summary>外延区图标相对按钮边长（32 × scale）的比例（80%）。</summary>
    public const float ExtIconRatio = 0.8f;
    /// <summary>外延图标盒边长（物理像素）：按钮边长的 80%。</summary>
    public static float ExtIconBox(float btn) => btn * ExtIconRatio;
    public const float IconGapFactor = 6f;
    public const float TitlePadFactor = 7f;

    /// <param name="centerX/centerY">外延 chrome 居中基准（画布内物理像素）：标题/上按钮组/左区的参照中心。
    /// 拖左/上时由宿主传入锚定框架中心，使这些居中元素屏幕位置恒定；&lt;0 表示按 (w/2, h/2) 常规居中。</param>
    /// <param name="originX/originY">托盘在局部交换链内的原点（FrameLeft/FrameTop = TrayPad）；
    /// chrome 各矩形一律输出为局部交换链坐标（= 元素内坐标 + 原点）。</param>
    public static ChromeLayout Compute(float w, float h, float scale, float extX, float extY, float gridHeight,
        float titleTextWidth = 0f, int topButtonCount = 0, float centerX = -1f, float centerY = -1f,
        float originX = 0f, float originY = 0f)
    {
        float s = Math.Max(0.5f, scale);
        float btn = 32f * s;
        float cx = centerX >= 0f ? centerX : w / 2f;
        float cy = centerY >= 0f ? centerY : h / 2f;

        // 区 3（右上角）关闭按钮：右边缘与区 7（左下）设置按钮严格对齐（同一右内边距）
        float topPad = Math.Max(2f * s, (extY - btn) / 2f);
        float closeX = w - 4f * s - btn;
        var closeRect = new RectangleF(closeX, topPad, btn, btn);

        // 区 1（左上角）返回槽位（widget 通过 frame.Slots 声明；左边缘与区 7 设置按钮严格对齐）
        var topLeftRect = new RectangleF(4f * s, topPad, btn, btn);

        // 区 7（左下角）设置 / 更改路径按钮
        float bottomPad = Math.Max(2f * s, (extY - btn) / 2f);
        float bottomY = h - bottomPad - btn;
        var pathRect = new RectangleF(4f * s, bottomY, btn, btn);

        // 区 6（下边）标题：位于底部按钮之间并水平居中。
        // 阴影框与触发区共用同一个 titleRect，宽度严格按内容自适应：
        //   图标盒 + 间距 + 实测文字宽 + 左右内边距，使完整文件名可见且框贴合内容。
        // 仅当托盘过窄（超出 maxTitleW）时才收窄，由绘制端以省略号截断。
        float iconBox = ExtIconBox(btn);
        float gap = IconGapFactor * s;
        float padX = TitlePadFactor * s;
        float sideReserve = 4f * s + btn + 6f * s;
        float maxTitleW = Math.Max(0f, w - sideReserve * 2f);
        float contentW = titleTextWidth > 0.5f
            ? iconBox + gap + titleTextWidth
            : iconBox + gap;
        float titleW = Math.Clamp(contentW + padX * 2f, 0f, maxTitleW);
        var titleRect = new RectangleF(cx - titleW / 2f, bottomY, titleW, btn);

        // 区 4（右边）滚动条：位于显示区右侧外延带内，纵向与显示区高度对齐并上下内缩
        float scrollW = 4f * s;
        float scrollX = w - 18f * s - scrollW;
        var scrollRect = new RectangleF(scrollX, extY + 10f * s, scrollW, Math.Max(1f, gridHeight - 20f * s));

        // ---- 插件开放区（8 区模型 2/5/8）：与宿主按钮同尺寸 btn×btn ----
        // 区 2（上边）：上外延带水平居中，夹在左上返回(1)与右上关闭(3)之间；过窄时收起为空矩形。
        // 声明按钮组时，组内按钮作为整体居中固定在上外延带顶部中央（播放控制）。
        float topBandY = Math.Max(0f, (extY - btn) / 2f);
        float topMinX = 4f * s + btn + 2f * s;
        float topMaxX = w - 4f * s - btn - 2f * s - btn;
        RectangleF topRect;
        RectangleF[] topButtonRects = Array.Empty<RectangleF>();
        if (topButtonCount > 0)
        {
            float groupGap = 2f * s;
            float groupW = topButtonCount * btn + (topButtonCount - 1) * groupGap;
            float groupX = cx - groupW / 2f;
            if (topMaxX - groupW >= topMinX)
            {
                groupX = Math.Clamp(groupX, topMinX, topMaxX - groupW);
                topButtonRects = new RectangleF[topButtonCount];
                for (int i = 0; i < topButtonCount; i++)
                    topButtonRects[i] = new RectangleF(groupX + i * (btn + groupGap), topBandY, btn, btn);
                topRect = new RectangleF(groupX, topBandY, groupW, btn);
            }
            else topRect = RectangleF.Empty;
        }
        else
        {
            float topX = cx - btn / 2f;
            topRect = topMaxX >= topMinX
                ? new RectangleF(Math.Clamp(topX, topMinX, topMaxX), topBandY, btn, btn)
                : RectangleF.Empty;
        }

        // 区 5（右下角）：与区 7（左下设置）水平镜像，同底边
        var bottomRightRect = new RectangleF(w - 4f * s - btn, bottomY, btn, btn);

        // 区 8（左边）：左外延带垂直居中，夹在左上返回(1)与左下设置(7)之间；过窄时收起
        float leftMinY = topPad + btn + 2f * s;
        float leftMaxY = bottomY - 2f * s - btn;
        float leftY = cy - btn / 2f;
        RectangleF leftRect;
        float middleY = Math.Clamp(leftY, leftMinY, leftMaxY);
        if (leftMaxY >= leftMinY) leftRect = new RectangleF(4f * s, middleY, btn, btn);
        else leftRect = RectangleF.Empty;
        // 右外延中部：与左外延中部（区 8）水平镜像，右内边距与区 3 / 区 5 一致
        RectangleF rightRect = leftRect.IsEmpty
            ? RectangleF.Empty
            : new RectangleF(w - 4f * s - btn, middleY, btn, btn);

        // 合成下沉：全部矩形加上托盘在局部交换链内的原点，统一输出为局部交换链坐标。
        RectangleF ToCanvas(RectangleF r) => r.IsEmpty ? r : new RectangleF(r.X + originX, r.Y + originY, r.Width, r.Height);

        return new ChromeLayout(ToCanvas(titleRect), ToCanvas(closeRect), ToCanvas(pathRect), ToCanvas(scrollRect),
            ToCanvas(topLeftRect), ToCanvas(topRect), ToCanvas(bottomRightRect), ToCanvas(leftRect), ToCanvas(rightRect))
        {
            TopButtonRects = Array.ConvertAll(topButtonRects, ToCanvas),
        };
    }

    public static int HitButton(in ChromeLayout layout, float x, float y)
    {
        // 上外延区按钮组优先于单槽位命中
        for (int i = 0; i < layout.TopButtonRects.Length; i++)
            if (layout.TopButtonRects[i].Contains(x, y)) return TrayButton.TopGroupBase + i;
        if (layout.Close.Contains(x, y)) return TrayButton.Close;
        if (layout.Right.Contains(x, y)) return TrayButton.Right;
        if (layout.Path.Contains(x, y)) return TrayButton.Path;
        if (layout.BottomRight.Contains(x, y)) return TrayButton.BottomRight;
        if (layout.Title.Contains(x, y)) return TrayButton.Title;
        if (layout.TopLeft.Contains(x, y)) return TrayButton.TopLeft;
        if (layout.Top.Contains(x, y)) return TrayButton.Top;
        if (layout.Left.Contains(x, y)) return TrayButton.Left;
        return TrayButton.None;
    }
}
