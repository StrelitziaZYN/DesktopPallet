using Vortice.Direct2D1;
using Vortice.Mathematics;
using RectangleF = System.Drawing.RectangleF;

namespace DesktopPallet.Host.Rendering;

/// <summary>一帧内容层的条目类型；画面输出只允许通过 DisplayList 登记条目。</summary>
internal enum DisplayEntryKind
{
    Panel,
    Text,
    Icon,
    Image,
    Progress,
    Input,
    Toggle,
    Button,
    ListRow,
    /// <summary>托盘内容条目（画布坐标，与 WidgetWindow.HitTestItem 同源）。</summary>
    TrayItem,
    /// <summary>托盘右侧滚动条命中带（含横向容差）。ScrollbarVisual 仅为纯视觉效果、不参与命中。</summary>
    Scrollbar,
    /// <summary>纯视觉滚动条（如设置页按单元格滚动时外延淡入淡出的非交互滚动条），只绘制不登记命中。</summary>
    ScrollbarVisual,
    /// <summary>纯视觉特效条目（格级透镜等），只承载悬浮动画身份，不参与命中。</summary>
    Overlay,
}

/// <summary>单帧条目状态（悬停 / 按下 / 可用性），命中与绘制共用同一份。</summary>
internal readonly record struct DisplayEntryState(bool Hovered, bool Pressed, bool Enabled)
{
    public static DisplayEntryState Default => new(false, false, true);
}

/// <summary>
/// 一帧内容层条目：Id / Kind / Rect / 状态 / 关联数据索引 / 命令标识。
/// Id 是命中与悬停的唯一查表键；Key 仅供悬浮动画状态机做跨帧身份用。
/// </summary>
internal readonly record struct DisplayEntry(
    int Id,
    DisplayEntryKind Kind,
    RectangleF Rect,
    string Key,
    DisplayEntryState State,
    int Index,
    string? CommandId)
{
    public bool Contains(float x, float y) => Rect.Contains(x, y);
}

/// <summary>Id 分段，避免托盘按钮（TrayButton）与对话框按钮 / 列表行相互串号。</summary>
internal static class DisplayIds
{
    /// <summary>托盘与外延 chrome 按钮：直接使用 TrayButton 数值。</summary>
    public const int ButtonBase = 0;
    /// <summary>组件管理左侧组件行的基准 Id（+ 组件索引）。</summary>
    public const int ManagerComponentBase = 100000;
    /// <summary>组件行启用开关的基准 Id（+ 组件索引）。</summary>
    public const int ManagerSwitchBase = 140000;
    /// <summary>组件行「增加托盘」的基准 Id（+ 组件索引）。</summary>
    public const int ManagerAddBase = 160000;
    /// <summary>组件行「详情」图标（能力提示）的基准 Id（+ 组件索引）。</summary>
    public const int ManagerDetailBase = 180000;
    /// <summary>组件管理右侧实例行的基准 Id（+ 实例索引）。</summary>
    public const int ManagerInstanceBase = 200000;
    /// <summary>实例行「关闭/启动」的基准 Id（+ 实例索引）。</summary>
    public const int ManagerActionBase = 240000;
    /// <summary>托盘内容条目的基准 Id（+ 条目索引），与 WidgetWindow.HitTestItem 同源。</summary>
    public const int TrayItemBase = 600000;
    /// <summary>托盘右侧滚动条命中带 Id（独立于按钮/内容条目段）。</summary>
    public const int TrayScrollbar = 700000;
    /// <summary>组件管理左/右两栏纵向滚动条命中带 Id（+ 栏索引）。</summary>
    public const int ManagerScrollbarBase = 710000;
    /// <summary>设置对话框页面内容滚动条命中带 Id（宿主按内容总高统一映射）。</summary>
    public const int SettingsPageScrollbar = 720000;
    /// <summary>设置对话框按栏滚动条命中带基准 Id（+ 栏序号：0 左栏 / 1 右栏）。</summary>
    public const int SettingsColumnScrollbarBase = 730000;
    /// <summary>字符串键（跨格透镜等）自动分配的起始 Id。</summary>
    public const int SyntheticBase = 1000000;
}

/// <summary>
/// 唯一的帧表：所有窗口每帧把可交互条目与结构化绘制命令登记到这里，命中与悬停一律按 Id 查表，
/// 悬浮高光动画状态机（HoverHighlightGroup）也只由本类持有。
/// 绘制后端由 <see cref="DisplayPainter.DrawFrame"/> 按层执行本表命令，
/// WidgetFrame ABI 与场景数据结构不变；托盘的 lens / 拖拽落点 / 位图缓存 / 网格对齐仍在
/// 帧表之外叠加，不被本类吞并。
/// </summary>
internal sealed class DisplayList
{
    private readonly List<DisplayEntry> _entries = new();
    private readonly List<DisplayPaint> _paints = new();
    private readonly Dictionary<int, int> _byId = new();
    private readonly Dictionary<string, int> _keyToId = new(StringComparer.Ordinal);
    private readonly HoverHighlightGroup _hover = new();
    private int _nextSyntheticId = DisplayIds.SyntheticBase;

    /// <summary>本帧条目（按登记顺序，后登记者在上层）。</summary>
    public IReadOnlyList<DisplayEntry> Entries => _entries;

    /// <summary>本帧结构化绘制命令（按层与登记顺序由 DisplayPainter.DrawFrame 执行）。</summary>
    public IReadOnlyList<DisplayPaint> Paints => _paints;

    /// <summary>是否仍有未完成的悬浮聚焦收敛动画。</summary>
    public bool HoverAnimating => _hover.Active;

    public void BeginFrame(long? nowTicks = null)
    {
        _hover.BeginFrame(nowTicks);
        ClearPaints();
        ClearEntries();
    }

    /// <summary>清空本帧绘制命令（仅 BeginFrame / Reset 调用，避免命中层重建条目时误删 chrome 命令）。</summary>
    public void ClearPaints() => _paints.Clear();

    /// <summary>只重建条目表（布局变化时供命中路径调用），不重置绘制命令与悬浮动画状态。</summary>
    public void ClearEntries()
    {
        _entries.Clear();
        _byId.Clear();
    }

    public void EndFrame() => _hover.EndFrame();

    public void Reset()
    {
        ClearPaints();
        ClearEntries();
        _keyToId.Clear();
        _hover.Reset();
        _nextSyntheticId = DisplayIds.SyntheticBase;
    }

    /// <summary>登记一条目；同帧重复 Id 覆盖（后登记者在上层）。</summary>
    public DisplayEntry Add(int id, DisplayEntryKind kind, RectangleF rect, string? key = null,
        DisplayEntryState? state = null, int index = -1, string? commandId = null)
    {
        var entry = new DisplayEntry(id, kind, rect, key ?? $"id:{id}", state ?? DisplayEntryState.Default, index, commandId);
        if (_byId.TryGetValue(id, out int existing))
        {
            _entries[existing] = entry;
        }
        else
        {
            _byId[id] = _entries.Count;
            _entries.Add(entry);
        }
        return entry;
    }

    /// <summary>登记一条结构化绘制命令（与条目表同帧生成，几何同源）。</summary>
    public void AddPaint(DisplayPaint paint) => _paints.Add(paint);

    /// <summary>按 Id 查表（命中结果 → 条目）。</summary>
    public bool TryGet(int id, out DisplayEntry entry)
    {
        if (_byId.TryGetValue(id, out int idx)) { entry = _entries[idx]; return true; }
        entry = default;
        return false;
    }

    public RectangleF RectOf(int id) => TryGet(id, out var e) ? e.Rect : RectangleF.Empty;

    /// <summary>
    /// 命中：从最上层往下找第一个包含该点且可用的条目，返回其 Id；未命中返回 -1。
    /// 纯视觉特效条目（Overlay）恒不参与命中；可用 Id 区间过滤隔离不同窗口/条目段。
    /// </summary>
    public int Hit(float x, float y, DisplayEntryKind? kind = null,
        int minId = int.MinValue, int maxId = int.MaxValue)
    {
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            var e = _entries[i];
            if (e.Kind == DisplayEntryKind.Overlay || e.Kind == DisplayEntryKind.ScrollbarVisual) continue;
            if (!e.State.Enabled || !e.Contains(x, y)) continue;
            if (kind.HasValue && e.Kind != kind.Value) continue;
            if (e.Id < minId || e.Id > maxId) continue;
            return e.Id;
        }
        return -1;
    }

    /// <summary>命中并返回条目本身（Id 查表一步到位）。</summary>
    public bool TryHit(float x, float y, out DisplayEntry entry, DisplayEntryKind? kind = null,
        int minId = int.MinValue, int maxId = int.MaxValue)
    {
        entry = default;
        int id = Hit(x, y, kind, minId, maxId);
        return id >= 0 && TryGet(id, out entry);
    }

    private int ResolveId(string key)
    {
        if (_keyToId.TryGetValue(key, out int id)) return id;
        id = _nextSyntheticId++;
        _keyToId[key] = id;
        return id;
    }

    /// <summary>按已登记 Id 取悬浮动画状态。</summary>
    public HoverHighlightState HoverState(int id, float scale, bool strong = false, bool lens = false)
    {
        if (!TryGet(id, out var e)) return default;
        return lens
            ? _hover.UseLens(e.Key, e.Rect, scale, strong)
            : _hover.Use(e.Key, e.Rect, scale, strong);
    }

    /// <summary>
    /// 按字符串键（跨格透镜等复合身份）取悬浮动画状态，并自动把该目标登记进本帧条目表。
    /// 键 → Id 的映射跨帧稳定，保证动画状态机与条目表身份一致。
    /// </summary>
    public HoverHighlightState HoverState(string key, RectangleF rect, float scale,
        bool strong = false, bool lens = false, DisplayEntryKind kind = DisplayEntryKind.Overlay,
        float lensExpandY = 10f)
    {
        int id = ResolveId(key);
        if (_byId.TryGetValue(id, out int idx))
        {
            var old = _entries[idx];
            _entries[idx] = old with { Rect = rect };
        }
        else
        {
            Add(id, kind, rect, key);
        }
        return lens
            ? _hover.UseLens(key, rect, scale, strong, lensExpandY)
            : _hover.Use(key, rect, scale, strong);
    }
}

/// <summary>
/// 外延按钮悬浮/按下反馈的唯一绘制实现：供托盘（WidgetRenderer）与对话框共用，
/// 取代两处各自的 DrawButtonBg / DrawButtonHover 局部函数。
/// pressedFill=false 时按下态交给 DrawButtonBg 的填充处理（对话框按钮），不在此重复填充。
/// </summary>
internal static partial class DisplayPainter
{
    public static void DrawButtonFeedback(ID2D1RenderTarget rt, RectangleF rect, float radius,
        in DisplayEntryState state, bool light, byte accentR, byte accentG, byte accentB,
        float scale, float alphaScale, float cursorX, float cursorY,
        bool pressedFill, Color4 pressedColor)
    {
        if (state.Pressed)
        {
            if (pressedFill && rect.Width > 0f && rect.Height > 0f)
            {
                using var brush = rt.CreateSolidColorBrush(pressedColor);
                rt.FillRoundedRectangle(new RoundedRectangle(rect, radius, radius), brush);
            }
            return;
        }
        if (!state.Hovered) return;
        HoverHighlight.DrawGlassEdge(rt, rect, radius, light, accentR, accentG, accentB,
            scale, alphaScale, cursorX, cursorY);
    }
}
