using System.Diagnostics;
using System.Text;
using System.Numerics;
using DesktopPallet.Core;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Rendering;

namespace DesktopPallet.Host.Widgets;

/// <summary>WidgetWindow 的输入与拖放分部：鼠标按压/移动/双击/右键/滚轮、拖动条目标记与资源管理器拖入。</summary>
internal sealed partial class WidgetWindow
{
    private void SetDropHighlight(bool on)
    {
        if (_disposed) return;
        if (_scene.DropHighlight == on) return;
        _scene.DropHighlight = on;
        RenderNow("drop-highlight");
    }

    private void SetDropTarget(WidgetWindow? target)
    {
        if (ReferenceEquals(_dropTarget, target)) return;
        _dropTarget?.SetDropHighlight(false);
        _dropTarget = target;
        _dropTarget?.SetDropHighlight(true);
    }

    private WidgetWindow? ResolveDropTargetAtCursor()
    {
        Win32.GetCursorPos(out var pt);
        foreach (var kv in Instances)
        {
            var w = kv.Value;
            if (w._disposed || !Win32.IsWindowVisible(w._hwnd)) continue;
            if (string.IsNullOrWhiteSpace(w._folderPath)) continue; // 非文件夹类组件不接受文件拖入
            // 局部窗口：落点判定用托盘矩形（屏坐标，不含 TrayPad 留白），与渲染/命中同源。
            if (pt.X >= w._curX && pt.X < w._curX + w._curW && pt.Y >= w._curY && pt.Y < w._curY + w._curH)
            {
                return w;
            }
        }
        return null;
    }

    private void FinishItemDrag()
    {
        var source = _dragSourcePath;
        var target = ResolveDropTargetAtCursor();
        SetDropTarget(null);
        _dragSourcePath = "";
        if (string.IsNullOrEmpty(source)) return;
        if (target == this)
        {
            Log("drag-cancel-self");
            return;
        }
        string destFolder = target != null ? target._folderPath : DesktopCatalog.DesktopDirectory;
        if (string.IsNullOrWhiteSpace(destFolder))
        {
            Log("drag-cancel: no-folder");
            return;
        }
        bool moved = FileMover.MoveInto(source, destFolder, out var dest, out var err);
        if (moved)
        {
            Log($"move-file: {Path.GetFileName(source)} -> {dest}");
            RefreshNow();
            target?.RefreshNow();
        }
        else if (err.Length > 0)
        {
            Log($"move-fail: {err}");
        }
        else
        {
            Log("move-skip: same-folder");
        }
    }

    private void OnDropFiles(IntPtr hDrop)
    {
        // 外部组件仅当声明 FileOps 且配置了文件夹作用域时才接受拖入（移入作用域根目录）
        if (_external != null && !(ExternalFileOps && !string.IsNullOrWhiteSpace(_folderPath)))
        {
            try { Win32.DragFinish(hDrop); } catch { }
            Log("drop-ignored: external widget");
            return;
        }
        try
        {
            uint count = Win32.DragQueryFileW(hDrop, 0xFFFFFFFF, null, 0);
            int moved = 0;
            for (uint i = 0; i < count && i < 128; i++)
            {
                uint len = Win32.DragQueryFileW(hDrop, i, null, 0);
                if (len == 0 || len > 32767) continue;
                var sb = new StringBuilder((int)len + 1);
                Win32.DragQueryFileW(hDrop, i, sb, (uint)sb.Capacity);
                var src = sb.ToString();
                if (FileMover.MoveInto(src, _folderPath, out var dest, out var err))
                {
                    moved++;
                    Log($"drop-move: {Path.GetFileName(src)} -> {dest}");
                }
                else if (err.Length > 0)
                {
                    Log($"drop-skip: {err}");
                }
            }
            Win32.DragFinish(hDrop);
            if (moved > 0) RefreshNow();
        }
        catch (Exception ex)
        {
            Log("drop-fail: " + ex.Message);
        }
    }

    private void OnLButtonDown(IntPtr lParam)
    {
        var (cx, cy) = ClientXY(lParam);       // 窗口客户区坐标（= 屏幕 − 窗口原点）
        var (sx, sy) = ClientToSurface(cx, cy); // 局部交换链坐标（与渲染/DisplayList/FontPopover 同源）
        var (x, y) = CanvasToElem(cx, cy);     // 命中用元素内坐标（与绘制相对同一原点）

        // 原位编辑中点击编辑框之外：先提交当前输入，再按常规点击链路处理。
        if (_scene.InlineEdit != null)
        {
            var (ecx, ecy) = ElemToCanvas(x, y);
            if (!_scene.InlineEdit.Rect.Contains(ecx, ecy)) CommitInlineEdit();
        }

        // 字号浮动条优先命中：面板/轨道/复位均在局部交换链坐标，与 _renderer.FontPopover 同源。
        // 放在 resize 边缘与 chrome 命中之前，避免贴右下的面板被边缘缩放或插件槽位抢走。
        var pop = _renderer?.FontPopover ?? FontPopoverLayout.Empty;
        if (pop.Visible && _scene.FontPopoverVisible)
        {
            if (pop.Track.Contains(sx, sy))
            {
                _pressMode = PressMode.FontSlider;
                _dragMoved = false;
                Win32.GetCursorPos(out _pressCursor);
                Win32.SetCapture(_hwnd);
                ApplyFontScaleFromTrack(sx);
                return;
            }
            if (pop.Reset.Contains(sx, sy))
            {
                ResetFontScale();
                return;
            }
            if (pop.Panel.Contains(sx, sy)) return;   // 面板内空白：保持展开，消费本次点击
            // 点击外部：双触发收起之一，收起后本次点击不再向下传递（light dismiss）。
            CloseFontPopover("click-outside");
            return;
        }

        int edges = HitResizeEdges(x, y);
        if (edges != 0)
        {
            BeginResize(edges);
            return;
        }

        int btn = HitChromeButton(x, y);
        if (btn != TrayButton.None)
        {
            _pressedButton = btn;
            _scene.PressedButton = btn;
            _pressMode = PressMode.ButtonPress;
            _dragMoved = false;
            Win32.GetCursorPos(out _pressCursor);
            Win32.SetCapture(_hwnd);
            RenderNow("btn-press");
            return;
        }

        if (HitScrollbar(x, y))
        {
            _pressMode = PressMode.Scrollbar;
            _dragMoved = false;
            Win32.GetCursorPos(out _pressCursor);
            Win32.SetCapture(_hwnd);
            var track = _chrome.ScrollTrack;
            // 元素内坐标 → 画布坐标（_chrome 为画布坐标），再换算滚动比例
            int canvasY = (int)Math.Round(_scene.ElementTop) + y;
            SetScrollFromTrack(Math.Clamp((canvasY - track.Y) / Math.Max(1f, track.Height), 0f, 1f));
            return;
        }

        var (hx, hy) = ElemToCanvas(x, y);
        int index = HitTestItem(hx, hy);
        if (index >= 0)
        {
            if (_external != null)
            {
                var extItem = _scene.Items[index];
                if (extItem.HasTarget)
                {
                    // 带合法 target 的条目：复用文件夹选中/拖放管线（拖出 = FileOps 真实移动；双击由 Action 决定）
                    _selectedPath = extItem.Path;
                    _scene.SelectedIndex = index;
                    _pressedIndex = index;
                    _dragSourcePath = ExternalFileOps ? extItem.Path : "";
                    _pressMode = PressMode.DragItem;
                    _dragMoved = false;
                    Win32.GetCursorPos(out _pressCursor);
                    Win32.SetCapture(_hwnd);
                    Log($"select-target: {extItem.Name}");
                    RenderNow("select");
                    return;
                }
                // 普通展示项：单击选中，松手未拖动时回传 CommandId（拖出排序）
                _selectedPath = extItem.Path;
                _scene.SelectedIndex = index;
                _pressedIndex = index;
                _pressMode = PressMode.WidgetItem;
                _dragMoved = false;
                Win32.GetCursorPos(out _pressCursor);
                Win32.SetCapture(_hwnd);
                Log($"widget-select: {extItem.Name}");
                RenderNow("widget-select");
                return;
            }
            _selectedPath = _scene.Items[index].Path;
            _scene.SelectedIndex = index;
            _pressedIndex = index;
            _dragSourcePath = _scene.Items[index].Path;
            _pressMode = PressMode.DragItem;
            _dragMoved = false;
            Win32.GetCursorPos(out _pressCursor);
            Win32.SetCapture(_hwnd);
            Log($"select: {_scene.Items[index].Name}");
            RenderNow("select");
            return;
        }

        // 显示区空白或外延空白区：拖动移动托盘（拖动中自由跟随，松手吸附网格并平滑过渡）
        if (_scene.SelectedIndex != -1)
        {
            _selectedPath = "";
            _scene.SelectedIndex = -1;
            RenderNow("deselect");
        }
        FinishAnimationNow();
        _pressMode = PressMode.MoveTray;
        _dragMoved = false;
        Win32.GetCursorPos(out _pressCursor);
        // 元素化：窗口全屏固定，移动快照取元素当前矩形（屏坐标）。
        _pressStartRect = new Win32.RECT { Left = _curX, Top = _curY, Right = _curX + _curW, Bottom = _curY + _curH };
        Win32.SetCapture(_hwnd);
    }

    private void OnMouseMove(IntPtr lParam)
    {
        // 合成下沉：cx/cy 为窗口客户区坐标；x/y 为元素内坐标（命中/chrome/排序用），
        // sx/sy 为局部交换链坐标（指针光晕、tooltip、浮层、滚动条与渲染器同一坐标系）。
        var (cx, cy) = ClientXY(lParam);
        var (sx, sy) = ClientToSurface(cx, cy);
        var (x, y) = CanvasToElem(cx, cy);

        if (_pressMode != PressMode.None)
        {
            // 左键已松开（例如丢失 WM_LBUTTONUP）：结束本次按压
            if ((Win32.GetAsyncKeyState(0x01) & 0x8000) == 0)
            {
                // 左键已松开（例如丢失 WM_LBUTTONUP）：结束本次按压。
                // 此时捕获仍在本窗口（是我们自己 SetCapture 得到的），必须主动释放；
                // 若传 skipReleaseCapture: true 会泄漏捕获 → 下次按下 SetCapture 重复触发
                // WM_CAPTURECHANGED(lParam=自己) → 把有效按压误判为“被抢走”而取消（无响应）。
                FinalizePress(skipReleaseCapture: false);
                return;
            }

            Win32.GetCursorPos(out var cur);
            int dx = cur.X - _pressCursor.X;
            int dy = cur.Y - _pressCursor.Y;
            int threshold = Math.Max(3, (int)Math.Round(4 * _dpiScale));

            switch (_pressMode)
            {
                case PressMode.MoveTray:
                    if (!_dragMoved && (Math.Abs(dx) > threshold || Math.Abs(dy) > threshold))
                    {
                        _dragMoved = true;
                        Log("drag-start");
                    }
                    if (_dragMoved)
                    {
                        // 互斥 + 桌面工作区边界：实时阻止进入其它托盘区域或越出桌面
                        int targetX = _pressStartRect.Left + dx;
                        int targetY = _pressStartRect.Top + dy;
                        var (mx, my) = TrayLayoutGuard.ClampMove(
                            _metrics, targetX, targetY, _pressStartRect.Width, _pressStartRect.Height,
                            _curX, _curY, _hwnd);
                        if (mx != _curX || my != _curY)
                        {
                            _curX = mx;
                            _curY = my;
                            _animTargetX = mx; _animTargetY = my;
                            _animTargetW = _pressStartRect.Width; _animTargetH = _pressStartRect.Height;
                            // 局部窗口：移动 = 一次 SetWindowPos(SWP_NOSIZE)，静态区域随窗口原子平移，
                            // 零 D2D 重绘 / 零 Present / 零 SetWindowRgn。
                            SyncWindowPosition();
                        }
                        Win32.SetCursor(CursorArrow);
                    }
                    return;

                case PressMode.ResizeTray:
                    if (!_dragMoved && Math.Abs(dx) < 2 && Math.Abs(dy) < 2) return;
                    _dragMoved = true;
                    Win32.SetCursor(CursorForEdges(_resizeEdges));
                    ApplyFreeResizeFromDrag(dx, dy);
                    return;

                case PressMode.DragItem:
                    if (string.IsNullOrEmpty(_dragSourcePath)) return; // 未授予 FileOps 的 target 条目只选中不拖动
                    if (!_dragMoved && (Math.Abs(dx) > Math.Max(4, threshold) || Math.Abs(dy) > Math.Max(4, threshold)))
                    {
                        _dragMoved = true;
                        Log($"drag-item-start: {Path.GetFileName(_dragSourcePath)}");
                    }
                    if (_dragMoved)
                    {
                        var target = ResolveDropTargetAtCursor();
                        if (target == this) target = null;
                        SetDropTarget(target);
                    }
                    return;

                case PressMode.WidgetItem:
                    // 外部组件条目拖动排序：Core 只做命中检测，顺序状态交给 widget
                    if (!_dragMoved)
                    {
                        if (Math.Abs(dx) > threshold || Math.Abs(dy) > threshold)
                        {
                            _dragMoved = true;
                            _scene.DragFromIndex = _pressedIndex;
                            Log($"widget-reorder-start: {_pressedIndex}");
                        }
                    }
                    if (_dragMoved)
                    {
                        var (tx, ty) = ElemToCanvas(x, y);
                        int to = HitTestItem(tx, ty);
                        if (to != _widgetDragToIndex)
                        {
                            _widgetDragToIndex = to;
                            _scene.DragToIndex = to;
                            RenderNow("widget-reorder-hover");
                        }
                    }
                    return;

                case PressMode.Scrollbar:
                    var track = _chrome.ScrollTrack;
                    SetScrollFromTrack(Math.Clamp((sx - track.X) / Math.Max(1f, track.Height), 0f, 1f));
                    return;

                case PressMode.FontSlider:
                    // 局部交换链坐标直入：轨道矩形与登记/绘制同源，实时重绘预览字号。
                    ApplyFontScaleFromTrack(sx);
                    return;
            }
        }

        // 普通悬停
        int hb = HitChromeButton(x, y);
        var (hvx, hvy) = ElemToCanvas(x, y);
        int hi = HitTestItem(hvx, hvy);
        bool hoverChanged = hb != _scene.HoverButton || hi != _scene.HoverIndex;
        bool pointerMoved = _scene.PointerX != sx || _scene.PointerY != sy;
        if (hoverChanged)
        {
            _scene.HoverButton = hb;
            _scene.HoverIndex = hi;
        }
        // 指针/tooltip 用局部交换链坐标（渲染器 O(1) 直接使用）；命中坐标是元素内坐标。
        _scene.PointerX = sx;
        _scene.PointerY = sy;
        // 鼠标光晕以光标为中心，需随每次移动重绘；tooltip 同样锚定光标。
        // 交互状态已进入 BuildExternalSignature，必须置 _sigDirty 才能越过空闲降载的快速 skip
        // （否则静止的外部组件托盘要等下一次 provider tick 才出高光，表现为悬停启动延迟）。
        if (hoverChanged || pointerMoved)
        {
            _sigDirty = true;
            RenderNow("hover");
        }

        EnsureMouseLeaveTracking(_hwnd);
        Win32.SetCursor(CursorForClient(x, y));
    }

    /// <summary>
    /// 拖动期自由缩放：被拖边连续跟手、锚定边固定，窗口矩形直接取连续值（仅改变窗口几何与
    /// 场景的裁剪尺寸）。**不调用 UpdateLayout**：避免组件用拖动态行列回写布局导致状态错乱；
    /// 行列计数由连续尺寸取整后写入 _resizeFreeCols/_resizeFreeRows，仅用于本帧渲染。
    /// 拖左/上只改 L/T（锚定 R/B），拖右/下只改 R/B（锚定 L/T）；松手后由
    /// BuildSnapTargetFromRect 求整格目标并启动整格吸附动画。
    /// </summary>
    private void ApplyFreeResizeFromDrag(int dx, int dy)
    {
        // 四角模型：四条边各有一个屏幕坐标，本次只改被拖的边；锚定边取自按下时的快照，恒不变。
        // 外框矩形由四条边直接给出，宽高只是派生量，不再用 w/h 反推 x/y。
        int cw = Math.Max(1, _metrics.CellWidth);
        int ch = Math.Max(1, _metrics.CellHeight);
        int extX2 = 2 * WidgetGeometry.ExtX(_metrics);
        int extY2 = 2 * WidgetGeometry.ExtY(_metrics);
        int minW = WidgetLimits.MinColumns * cw + extX2;
        int maxW = WidgetLimits.MaxColumns * cw + extX2;
        int minH = WidgetLimits.MinRows * ch + extY2;
        int maxH = WidgetLimits.MaxRows * ch + extY2;

        int L = _resizeAnchorL, T = _resizeAnchorT, R = _resizeAnchorR, B = _resizeAnchorB;
        if ((_resizeEdges & EdgeLeft) != 0)
        {
            // 拖左：只改 L。宽度 = 锚定右边 R − 新的 L，钳制到最小/最大列宽后由 R 反算 L。
            int rawW = R - (L + dx);
            int w = Math.Clamp(rawW, minW, maxW);
            L = R - w;
        }
        else if ((_resizeEdges & EdgeRight) != 0)
        {
            // 拖右：只改 R，锚定左边 L 不动。
            int rawW = (R + dx) - L;
            int w = Math.Clamp(rawW, minW, maxW);
            R = L + w;
        }
        if ((_resizeEdges & EdgeTop) != 0)
        {
            // 拖上：只改 T。高度 = 锚定下边 B − 新的 T，钳制后由 B 反算 T。
            int rawH = B - (T + dy);
            int h = Math.Clamp(rawH, minH, maxH);
            T = B - h;
        }
        else if ((_resizeEdges & EdgeBottom) != 0)
        {
            // 拖下：只改 B，锚定上边 T 不动。
            int rawH = (B + dy) - T;
            int h = Math.Clamp(rawH, minH, maxH);
            B = T + h;
        }

        // 窗口外框 = 显示区 + 四边外延，锚定边不动（拖左锚定右边 R，拖上锚定下边 B）。
        // 外框矩形由四条边直接给出；显示区原点恒为外延（窗口内）。
        int x = L, y = T, ww = Math.Max(1, R - L), hh = Math.Max(1, B - T);
        // 拖动期不做整托盘互斥/越界“收紧”校验：托盘间重叠只在松手整格吸附时处理。
        if (x == _curX && y == _curY && ww == _curW && hh == _curH) return;
        _curX = x; _curY = y; _curW = ww; _curH = hh;
        _resizeFreeCols = Math.Clamp((int)Math.Round((ww - extX2) / (double)cw, MidpointRounding.AwayFromZero),
            WidgetLimits.MinColumns, WidgetLimits.MaxColumns);
        _resizeFreeRows = Math.Clamp((int)Math.Round((hh - extY2) / (double)ch, MidpointRounding.AwayFromZero),
            WidgetLimits.MinRows, WidgetLimits.MaxRows);

        // 元素化：窗口是全屏固定画布，拖动只改「托盘元素」在画布内的矩形并重绘同一张画布。
        // 不再有窗口矩形（SetWindowPos）与画布内容两条通道的批次错位——物理上不可能再发生。
        // 拖动期只重绘本元素，画布其余区域由背景(透明)自然覆盖（每帧整画布清屏后重绘本元素，见 RenderNow）。
        ApplyFreeGeometry();
        RenderNow("free-resize");
        Log($"free-resize: edges={_resizeEdges} dx={dx} dy={dy} edges(L,T,R,B)={L},{T},{R},{B} rect={_curX},{_curY} {_curW}x{_curH} cols={_resizeFreeCols} rows={_resizeFreeRows}");
    }

    /// <summary>结束当前按压/拖动（鼠标抬起、丢失捕获、丢失按键状态共用）。</summary>
    private void FinalizePress(bool skipReleaseCapture)
    {
        var mode = _pressMode;
        if (mode == PressMode.None)
        {
            // 已无按压状态，但捕获可能仍在本窗口（例如上一次 skipReleaseCapture: true 漏了释放）。
            // 不释放会让捕获泄漏 → 下次按下 SetCapture 重复触发 WM_CAPTURECHANGED(lParam=自己)
            // → 有效按压被误判为“被抢走”而取消（按键无响应）。这里兜底释放，保证捕获不残留。
            if (!skipReleaseCapture && Win32.GetCapture() == _hwnd) Win32.ReleaseCapture();
            return;
        }
        _pressMode = PressMode.None;

        Win32.GetCursorPos(out var cur);
        Win32.ScreenToClient(_hwnd, ref cur);
        // 客户区坐标 = 画布坐标；px/py 统一为元素内坐标（与 OnLButtonDown / HitChromeButton 同坐标系）。
        var (epx, epy) = CanvasToElem(cur.X, cur.Y);
        int px = epx, py = epy;

        if (!skipReleaseCapture) Win32.ReleaseCapture();

        switch (mode)
        {
            case PressMode.ButtonPress:
            {
                int pressed = _pressedButton;
                _pressedButton = TrayButton.None;
                _scene.PressedButton = TrayButton.None;
                int hit = HitChromeButton(px, py);
                if (hit == pressed)
                {
                    PerformButton(pressed);
                }
                else
                {
                    RenderNow("btn-cancel");
                }
                break;
            }
            case PressMode.MoveTray:
                if (_dragMoved)
                {
                    CommitPosition("drag-end");
                }
                else
                {
                    RenderNow("press-clear");
                }
                break;
            case PressMode.ResizeTray:
                if (_dragMoved)
                {
                    _resizeDragging = false;
                    BuildSnapTargetFromRect();
                    CommitGeometry("resize-end");
                }
                else
                {
                    _resizeDragging = false;
                    RenderNow("resize-cancel");
                }
                break;
            case PressMode.DragItem:
                if (_dragMoved) FinishItemDrag();
                break;
            case PressMode.Scrollbar:
                RenderNow("scroll-end");
                break;
            case PressMode.FontSlider:
                // 松手后值稳定：回传组件命令持久化（每实例隔离）；浮动条仍保持展开，
                // 由「点击外部 / 失焦」双触发收起。
                CommitFontScale();
                break;
            case PressMode.WidgetItem:
                if (_dragMoved)
                {
                    int from = _pressedIndex, to = _widgetDragToIndex;
                    if (from >= 0 && to >= 0 && from != to && from < _scene.Items.Count && to < _scene.Items.Count)
                    {
                        // 通用命令：源索引与目标索引交给 widget，由 widget 决定如何重排自己的数据
                        Log($"widget-reorder-drop: {from}->{to}");
                        InvokeWidgetCommand($"reorder:{from}:{to}");
                    }
                    else
                    {
                        RenderNow("widget-reorder-cancel");
                    }
                }
                else
                {
                    int widx = _pressedIndex;
                    var (wpx, wpy) = ElemToCanvas(px, py);
                    if (widx >= 0 && widx < _scene.Items.Count && HitTestItem(wpx, wpy) == widx)
                    {
                        InvokeWidgetItem(widx, wpx, wpy);
                    }
                    else
                    {
                        RenderNow("widget-press-cancel");
                    }
                }
                break;
        }

        _dragMoved = false;
        _pressedIndex = -1;
        _widgetDragToIndex = -1;
        _scene.DragFromIndex = -1;
        _scene.DragToIndex = -1;
        _pressedButton = TrayButton.None;
        _scene.PressedButton = TrayButton.None;
        _resizeEdges = 0;
    }

    private void OnLButtonDblClk(IntPtr lParam)
    {
        var (cx, cy) = ClientXY(lParam);
        var (x, y) = ClientToSurface(cx, cy); // 局部交换链坐标（与 DisplayList / FontPopover 同源）
        // 浮动条展开时优先消费双击（CS_DBLCLKS 会把第二击变成 DBLCLK 而非 DOWN/UP），
        // 否则快速点击轨道会漏掉一次倍率提交。
        if (_scene.FontPopoverVisible)
        {
            var fpop = _renderer?.FontPopover ?? FontPopoverLayout.Empty;
            if (fpop.Visible)
            {
                if (fpop.Reset.Contains(x, y)) { ResetFontScale(); return; }
                if (fpop.Track.Contains(x, y)) { ApplyFontScaleFromTrack(x); CommitFontScale(); return; }
                if (fpop.Panel.Contains(x, y)) return;
                CloseFontPopover("click-outside");
                return;
            }
        }
        if (_external != null)
        {
            // 外部组件：窗口类带 CS_DBLCLKS 时，系统把第二击变成 WM_LBUTTONDBLCLK 而不再发 WM_LBUTTONDOWN/UP，
            // 若不处理，widget 收不到第二击（表现为双击/切换需要点很多次）。这里把第二击同样作为条目命令回传。
            int idx = HitTestItem(x, y);
            if (idx >= 0)
            {
                var item = _scene.Items[idx];
                if (item.HasTarget && string.Equals(item.Action, "open", StringComparison.OrdinalIgnoreCase))
                {
                    Log($"open-target: {item.Name}");
                    ShellOpen(item.Path);
                    return;
                }
                Log($"widget-dblclick: {idx}");
                InvokeWidgetItem(idx, x, y);
            }
            return;
        }
        int index = HitTestItem(x, y);
        if (index >= 0)
        {
            var item = _scene.Items[index];
            Log($"open-item: {item.Name}");
            ShellOpen(item.Path);
        }
    }

    private void OnRButtonUp(IntPtr lParam)
    {
        var (cx, cy) = ClientXY(lParam);
        var (x, y) = ClientToSurface(cx, cy); // 局部交换链坐标
        // 右键菜单属于「失焦/点击外部」，先收起浮动条再走 Shell 菜单路径。
        if (_scene.FontPopoverVisible) CloseFontPopover("context-menu");
        int index = HitTestItem(x, y);
        Win32.GetCursorPos(out var pt);

        // 优先使用 Windows Shell 原生右键菜单；失败时回退到内置精简菜单。
        // 内置与外部组件共用同一条路径：外部组件仅允许对带 target 的条目弹出文件菜单。
        bool hasFile = index >= 0 && (_external == null || _scene.Items[index].HasTarget);
        bool shown = false;
        if (hasFile)
        {
            Log($"context-menu-item: {_scene.Items[index].Name}");
            shown = ShellContextMenu.ShowForItem(_hwnd, _scene.Items[index].Path, pt.X, pt.Y)
                || ShellContextMenu.ShowForFolderBackground(_hwnd, _folderPath, pt.X, pt.Y);
        }
        else if (!string.IsNullOrWhiteSpace(_folderPath) && Directory.Exists(_folderPath))
        {
            Log("context-menu-background");
            shown = ShellContextMenu.ShowForFolderBackground(_hwnd, _folderPath, pt.X, pt.Y)
                || ShellContextMenu.ShowForItem(_hwnd, _folderPath, pt.X, pt.Y);
        }
        if (shown)
        {
            RequestVisibleIcons();
            RenderNow("menu-close");
            return;
        }

        Log("context-menu-fallback");
        ShowFallbackMenu(index, pt);
    }

    /// <summary>系统 Shell 菜单不可用时的内置精简菜单（打开 / 在资源管理器中显示 / 刷新 / 退出）。</summary>
    private void ShowFallbackMenu(int index, Win32.POINT pt)
    {
        var menu = Win32.CreatePopupMenu();
        const int cmdOpenItem = 1, cmdRevealItem = 2, cmdOpenFolder = 10, cmdRefresh = 11, cmdExit = 12;

        bool hasFile = index >= 0 && index < _scene.Items.Count
            && (_external == null || _scene.Items[index].HasTarget);
        if (hasFile)
        {
            Win32.AppendMenuW(menu, Win32.MF_STRING, (UIntPtr)cmdOpenItem, "打开");
            Win32.AppendMenuW(menu, Win32.MF_STRING, (UIntPtr)cmdRevealItem, "在资源管理器中显示");
            Win32.AppendMenuW(menu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
        }
        Win32.AppendMenuW(menu, Win32.MF_STRING, (UIntPtr)cmdOpenFolder, "打开文件夹");
        Win32.AppendMenuW(menu, Win32.MF_STRING, (UIntPtr)cmdRefresh, "刷新");
        Win32.AppendMenuW(menu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
        Win32.AppendMenuW(menu, Win32.MF_STRING, (UIntPtr)cmdExit, "退出");

        Win32.SetForegroundWindow(_hwnd);
        int cmd = Win32.TrackPopupMenuEx(menu, Win32.TPM_RETURNCMD | Win32.TPM_RIGHTBUTTON, pt.X, pt.Y, _hwnd, IntPtr.Zero);
        Win32.DestroyMenu(menu);
        Win32.PostMessageW(_hwnd, 0, IntPtr.Zero, IntPtr.Zero);

        switch (cmd)
        {
            case cmdOpenItem when hasFile:
                ShellOpen(_scene.Items[index].Path);
                break;
            case cmdRevealItem when hasFile:
                Win32.ShellExecuteW(IntPtr.Zero, "open", "explorer.exe", $"/select,\"{_scene.Items[index].Path}\"", null, Win32.SW_SHOWNORMAL);
                break;
            case cmdOpenFolder:
                if (!string.IsNullOrWhiteSpace(_folderPath)) OpenFolder();
                break;
            case cmdRefresh:
                RefreshNow();
                break;
            case cmdExit:
                Win32.PostQuitMessage(0);
                break;
        }
    }

    private void OnMouseWheel(IntPtr wParam)
    {
        long wp = wParam.ToInt64();
        int delta = (short)((wp >> 16) & 0xFFFF);
        if (delta == 0 || _scene.MaxScroll <= 0f) return;
        // 固定每次滚动一个单元格（整格）：从当前滚动目标继续累加，视觉上平滑滚动过去
        float step = Math.Max(1, _metrics.CellHeight);
        float basePos = _scrollAnimating ? _scrollTarget : _scene.ScrollOffset;
        float target = SnapScroll(basePos + (delta > 0 ? -step : step));
        if (Math.Abs(target - basePos) < 0.5f) return;
        // 滚动后原悬停条目位置已变：清空条目悬停，避免 tooltip/高亮停留在旧条目上（下次鼠标移动重新命中）
        if (_scene.HoverIndex >= 0)
        {
            _scene.HoverIndex = -1;
            RenderNow("scroll-clear-hover");
        }
        StartScrollTo(target);
    }
}
