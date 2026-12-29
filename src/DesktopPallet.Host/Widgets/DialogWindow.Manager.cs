using System.Diagnostics;
using System.Runtime.InteropServices;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Interop;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Rendering;
using DesktopPallet.Host.Services;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;

namespace DesktopPallet.Host.Widgets;

/// <summary>DialogWindow 的组件管理分部：组件/实例列表刷新、统一渲染入口、命中测试、滚动与操作。</summary>
internal sealed partial class DialogWindow
{
    private void ReloadManager(int selectIndex)
    {
        _managerItems.Clear();
        if (_manager != null)
        {
            try { _managerItems.AddRange(_manager.LoadItems()); } catch { }
        }
        if (_managerItems.Count == 0)
        {
            _managerSelected = -1;
            _managerScroll = 0;
            _managerHover = -1;
        }
        else
        {
            _managerSelected = selectIndex < 0 ? 0 : Math.Min(selectIndex, _managerItems.Count - 1);
            EnsureManagerSelectionVisible();
        }
        _managerInstanceHover = -1;
        _managerHoverControl = WidgetManagerScene.ControlNone;
        _managerHoverControlIndex = -1;
        _managerHoverDetail = -1;
        LoadManagerInstances();
        Invalidate();
    }

    /// <summary>右侧「正在运行的实例」清单：汇总全部组件中正在运行（Running）的实例。</summary>
    private void LoadManagerInstances()
    {
        _managerInstances.Clear();
        if (_manager != null)
        {
            foreach (var it in _managerItems)
            {
                try
                {
                    foreach (var inst in _manager.LoadInstances(it.Id))
                        if (inst.Running) _managerInstances.Add(inst);
                }
                catch { /* 单个组件读取失败不影响其它行 */ }
            }
        }
        ClampInstanceScroll();
    }

    /// <summary>定时/窗口激活刷新：同步组件启用状态与实例运行状态/占用资源，保持当前组件选择。</summary>
    private void RefreshManagerLive()
    {
        if (_manager == null || _mode != DialogMode.WidgetManager) return;
        try
        {
            var items = _manager.LoadItems();
            _managerItems.Clear();
            _managerItems.AddRange(items);
            _managerSelected = Math.Clamp(_managerSelected, -1, _managerItems.Count - 1);
            ClampManagerScroll();
            LoadManagerInstances();
        }
        catch
        {
            // 刷新失败保持上一帧
        }
        Invalidate();
    }

    /// <summary>
    /// 组件管理的统一渲染入口：内置声明式组件（WidgetManagerComponent）产出内容帧 →
    /// WidgetSceneBuilder 映射为场景 → 托盘渲染器（WidgetRenderer）整帧绘制与登记命中。
    /// 面板、外延 chrome、网格内容、滚动条与提示全部由这一条管线输出。
    /// </summary>
    private void DrawManagerUnified()
    {
        if (_managerRenderer == null || _managerComponent == null)
            throw new InvalidOperationException("widget-manager renderer not initialized");
        _managerComponent.ComponentBarActive = _managerScrollDragId == DisplayIds.ManagerScrollbarBase
            || (_managerHoverBarId == DisplayIds.ManagerScrollbarBase && _managerScrollDragId == 0);
        _managerComponent.InstanceBarActive = _managerScrollDragId == DisplayIds.ManagerScrollbarBase + 1
            || (_managerHoverBarId == DisplayIds.ManagerScrollbarBase + 1 && _managerScrollDragId == 0);
        _managerComponent.ComponentScroll = _managerScroll;
        _managerComponent.InstanceScroll = _managerInstanceScroll;
        _managerComponent.VisibleComponentRows = Math.Max(1, _managerScene.Layout.VisibleComponentRows);
        _managerComponent.VisibleInstanceRows = Math.Max(1, _managerScene.Layout.VisibleInstanceRows);
        var frame = _managerComponent.GetFrame();
        var prevPhases = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var a in _managerWidgetScene.Animations)
            if (!string.IsNullOrEmpty(a.Key)) prevPhases[a.Key] = a.Phase;
        var animations = new List<AnimState>(frame.Items.Count);
        var items = WidgetSceneBuilder.FromFrameItems(frame.Items, null, prevPhases, animations);

        var ms = _managerWidgetScene;
        ms.Animations = animations;
        ms.Width = _scene.Width;
        ms.Height = _scene.Height;
        ms.Scale = _scale;
        ms.IsLight = _scene.IsLight;
        ms.AccentR = _scene.AccentR;
        ms.AccentG = _scene.AccentG;
        ms.AccentB = _scene.AccentB;
        ms.Title = frame.Title;
        ms.TitleIcon = frame.Icon;
        ms.Status = frame.Status;
        ms.IsExternal = true;
        // 保留对话框白色面板背景（Liquid Glass 不透明基底），清单仅在面板内排版，不额外绘制行卡片。
        ms.NoPanel = false;
        ms.SettingsButtonVisible = false;
        ms.Metrics = _metrics;
        ms.ExtX = WidgetGeometry.ExtX(_metrics);
        ms.ExtY = WidgetGeometry.ExtY(_metrics);
        ms.Columns = 8;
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
        // 左右两栏的纵向滚动条：内容帧声明的几何直接落入场景，绘制/命中由渲染器统一登记。
        WidgetSceneBuilder.ApplyScrollbars(ms, frame, 0f, 0f);
        ms.PointerX = _scene.PointerX;
        ms.PointerY = _scene.PointerY;
        // 组件管理不再有「详情」图标，不显示条目级 tooltip。
        ms.HoverIndex = -1;
        // 外延 chrome 的悬停/按下反馈走与托盘同源的 TrayButton 常量（区 3 关闭按钮）。
        ms.HoverButton = _closeHover ? TrayButton.Close : TrayButton.None;
        ms.PressedButton = _closePressed ? TrayButton.Close : TrayButton.None;
        _managerRenderer.Draw(ms);
    }

    /// <summary>
    /// 组件管理命中：统一渲染管线的 DisplayList 元素级命令（mgr:*）单一来源。
    /// 帧结构：条目 0 = 左栏合并区域（组件清单），条目 1 = 右栏合并区域（正在运行的实例清单）。
    /// 返回 (组件行/-1, 实例行/-1, 控件类型, 控件所属行)。
    /// </summary>
    private (int component, int instance, int control, int controlIndex) HitManagerControl(int x, int y)
    {
        if (_managerRenderer == null || _managerComponent == null)
            return (-1, -1, WidgetManagerScene.ControlNone, -1);
        var disp = _managerRenderer.Display;
        if (disp.Entries.Count == 0) DrawManagerUnified();
        int entryId = disp.Hit(x, y, DisplayEntryKind.TrayItem);
        if (entryId < 0) return (-1, -1, WidgetManagerScene.ControlNone, -1);
        if (!disp.TryGet(entryId, out var e)) return (-1, -1, WidgetManagerScene.ControlNone, -1);
        int itemIdx = e.Index;

        string? cmd = _managerRenderer.HitElementCommand(itemIdx, x, y);
        if (string.IsNullOrEmpty(cmd))
        {
            // 行空白处：按 y 回落映射到所在行（用于光标手型/悬停），无命令。
            int area = itemIdx == 0 ? 0 : 1;
            var rect = disp.RectOf(entryId);
            int row = (int)((y - (rect.Y + WidgetManagerComponent.HeaderH)) / WidgetManagerComponent.RowH);
            return (area == 0 ? ManagerRowComponentIndex(row) : -1,
                    area == 1 ? ManagerRowInstanceIndex(row) : -1,
                    WidgetManagerScene.ControlNone, -1);
        }
        if (cmd.StartsWith("mgr:clear:", StringComparison.Ordinal))
        {
            int instIdx = _managerInstances.FindIndex(i => string.Equals("mgr:clear:" + i.Id, cmd, StringComparison.Ordinal));
            if (instIdx < 0) return (-1, -1, WidgetManagerScene.ControlNone, -1);
            return (-1, instIdx, WidgetManagerScene.ControlInstanceClear, instIdx);
        }
        if (cmd.StartsWith("mgr:inst:", StringComparison.Ordinal))
        {
            int instIdx = _managerInstances.FindIndex(i => string.Equals("mgr:inst:" + i.Id, cmd, StringComparison.Ordinal));
            if (instIdx < 0) return (-1, -1, WidgetManagerScene.ControlNone, -1);
            return (-1, instIdx, WidgetManagerScene.ControlInstanceAction, instIdx);
        }
        if (cmd.StartsWith("mgr:switch:", StringComparison.Ordinal))
        {
            int i = FindManagerItem(cmd, "mgr:switch:");
            return (i, -1, WidgetManagerScene.ControlSwitch, i);
        }
        if (cmd.StartsWith("mgr:add:", StringComparison.Ordinal))
        {
            int i = FindManagerItem(cmd, "mgr:add:");
            return (i, -1, WidgetManagerScene.ControlAdd, i);
        }
        return (-1, -1, WidgetManagerScene.ControlNone, -1);
    }

    /// <summary>左栏可视行 r → 组件数据索引（越界返回 -1）。</summary>
    private int ManagerRowComponentIndex(int row)
    {
        int visible = Math.Max(1, _managerScene.Layout.VisibleComponentRows);
        int first = Math.Clamp(_managerScroll, 0, Math.Max(0, _managerItems.Count - visible));
        int idx = first + row;
        return row >= 0 && idx >= 0 && idx < _managerItems.Count ? idx : -1;
    }

    /// <summary>右栏可视行 r → 运行实例数据索引（越界返回 -1）。</summary>
    private int ManagerRowInstanceIndex(int row)
    {
        int visible = Math.Max(1, _managerScene.Layout.VisibleInstanceRows);
        int first = Math.Clamp(_managerInstanceScroll, 0, Math.Max(0, _managerInstances.Count - visible));
        int idx = first + row;
        return row >= 0 && idx >= 0 && idx < _managerInstances.Count ? idx : -1;
    }

    private int FindManagerItem(string cmd, string prefix)
    {
        string id = cmd.Substring(prefix.Length);
        for (int i = 0; i < _managerItems.Count; i++)
            if (string.Equals(_managerItems[i].Id, id, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>
    /// 纵向滚动条命中（左栏 / 右栏）：直接以渲染器本帧 DisplayList 的滚动条条目为准，
    /// 与绘制同源；指针落在滚动条轨道（含左右容差）内返回其条目 Id，否则返回 0。
    /// </summary>
    private int HitManagerScrollbar(int x, int y)
    {
        if (_managerRenderer == null || _managerScrollDragId != 0) return _managerScrollDragId;
        var disp = _managerRenderer.Display;
        if (disp.Entries.Count == 0) DrawManagerUnified();
        int id = disp.Hit(x, y, DisplayEntryKind.Scrollbar,
            DisplayIds.ManagerScrollbarBase, DisplayIds.ManagerScrollbarBase + 1);
        return id >= 0 ? id : 0;
    }

    /// <summary>按命中 Id 取当前帧的滚动条规格（几何与绘制同源）。</summary>
    private WidgetScrollbarSpec? FindManagerBar(int id)
    {
        foreach (var sb in _managerWidgetScene.Scrollbars)
            if (sb.Id == id) return sb;
        return null;
    }

    /// <summary>拖动滚动条：滑块比例 → 该栏首行索引（整行滚动）→ 写入窗口滚动状态。</summary>
    private void UpdateManagerScrollDrag(int y)
    {
        if (_managerScrollDragId == 0 || _managerComponent == null) return;
        var bar = FindManagerBar(_managerScrollDragId);
        if (bar == null) return;
        float trackH = Math.Max(1f, bar.TrackH);
        float thumbH = Math.Clamp(bar.ThumbH <= 0f ? trackH : bar.ThumbH, 22f * _scale, trackH);
        float travel = Math.Max(1f, trackH - thumbH);
        float frac = Math.Clamp((y - bar.TrackY - _managerBarGrabOffset) / travel, 0f, 1f);
        if (_managerScrollDragId == DisplayIds.ManagerScrollbarBase)
        {
            _managerScroll = (int)Math.Round(frac * _managerComponent.ComponentMaxFirst);
            ClampManagerScroll();
        }
        else if (_managerScrollDragId == DisplayIds.ManagerScrollbarBase + 1)
        {
            _managerInstanceScroll = (int)Math.Round(frac * _managerComponent.InstanceMaxFirst);
            ClampInstanceScroll();
        }
        Invalidate();
    }

    private void SyncManagerHover(int x, int y)
    {
        // 滚动条区域优先：悬停滚动条时不再联动行/控件悬停。
        if (HitManagerScrollbar(x, y) != 0)
        {
            if (_managerHover != -1 || _managerInstanceHover != -1
                || _managerHoverControl != WidgetManagerScene.ControlNone)
            {
                _managerHover = -1;
                _managerInstanceHover = -1;
                _managerHoverControl = WidgetManagerScene.ControlNone;
                _managerHoverControlIndex = -1;
                Invalidate();
            }
            return;
        }
        var (comp, inst, ctrl, ctrlIdx) = HitManagerControl(x, y);
        // 详情图标已移除：不再有详情悬浮态。
        if (_managerHover != comp || _managerInstanceHover != inst
            || _managerHoverControl != ctrl || _managerHoverControlIndex != ctrlIdx)
        {
            _managerHover = comp;
            _managerInstanceHover = inst;
            _managerHoverControl = ctrl;
            _managerHoverControlIndex = ctrlIdx;
            Invalidate();
        }
    }

    private void ToggleManagerItem(int index)
    {
        if (_manager == null || index < 0 || index >= _managerItems.Count) return;
        try
        {
            _manager.Toggle(_managerItems[index]);
        }
        catch
        {
            // 切换失败保持原状态
        }
        ReloadManager(index);
    }

    /// <summary>「增加托盘」：为组件新增一个实例并立即启动；folder-tray 先选择文件夹，其余组件直接新建。</summary>
    private void AddManagerInstance(int index)
    {
        if (_manager == null || index < 0 || index >= _managerItems.Count) return;
        var item = _managerItems[index];
        string? folder = null;
        if (string.Equals(item.Kind, WidgetFolderScope.Kind, StringComparison.OrdinalIgnoreCase))
        {
            folder = PickFolderPath(_hwnd, FolderText("folder.picker.add", "Select a folder to add as a tray"));
            if (string.IsNullOrEmpty(folder)) return;
        }
        try
        {
            _manager.AddInstance(item, folder);
        }
        catch
        {
            // 新增失败保持当前界面
        }
        ReloadManager(index);
        // 新实例追加在末尾：滚动到可见
        int visible = Math.Max(1, _managerScene.Layout.VisibleInstanceRows);
        _managerInstanceScroll = Math.Max(0, _managerInstances.Count - visible);
        Invalidate();
    }

    /// <summary>实例快速关闭 / 重新启动（关闭 = 挂起：保留实例记录与本地设置）。</summary>
    private void ToggleManagerInstance(int index, bool running)
    {
        if (_manager == null || index < 0 || index >= _managerInstances.Count) return;
        try
        {
            string id = _managerInstances[index].Id;
            if (running) _manager.CloseInstance(id);
            else _manager.StartInstance(id);
        }
        catch
        {
            // 失败保持当前界面
        }
        RefreshManagerLive();
    }

    /// <summary>清除缓存：删除该实例的记录并清除实例本地设置（实例文件、数据、缓存）。</summary>
    private void ClearManagerInstance(int index)
    {
        if (_manager == null || index < 0 || index >= _managerInstances.Count) return;
        try
        {
            string id = _managerInstances[index].Id;
            _manager.ClearInstance(id);
        }
        catch
        {
            // 失败保持当前界面
        }
        RefreshManagerLive();
    }

    private void OnManagerKeyDown(int vk)
    {
        switch (vk)
        {
            case Win32.VK_ESCAPE:
                Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                break;
            case Win32.VK_UP:
                _managerScroll = Math.Max(0, _managerScroll - 1);
                ClampManagerScroll();
                Invalidate();
                break;
            case Win32.VK_DOWN:
                _managerScroll++;
                ClampManagerScroll();
                Invalidate();
                break;
            case Win32.VK_PRIOR: // Page Up：上一页（组件清单）
                _managerScroll = Math.Max(0, _managerScroll - VisibleManagerRows());
                ClampManagerScroll();
                Invalidate();
                break;
            case Win32.VK_NEXT: // Page Down：下一页（组件清单）
                _managerScroll += VisibleManagerRows();
                ClampManagerScroll();
                Invalidate();
                break;
            case Win32.VK_SPACE:
            case Win32.VK_RETURN:
                if (_managerSelected >= 0 && _managerSelected < _managerItems.Count)
                    ToggleManagerItem(_managerSelected);
                break;
        }
    }

    private void EnsureManagerSelectionVisible()
    {
        int visible = Math.Max(1, _managerScene.Layout.VisibleComponentRows);
        if (_managerSelected < 0) return;
        if (_managerSelected < _managerScroll) _managerScroll = _managerSelected;
        else if (_managerSelected >= _managerScroll + visible) _managerScroll = _managerSelected - visible + 1;
        ClampManagerScroll();
    }

    private void ClampManagerScroll()
    {
        int visible = Math.Max(1, _managerScene.Layout.VisibleComponentRows);
        int max = Math.Max(0, _managerItems.Count - visible);
        _managerScroll = Math.Clamp(_managerScroll, 0, max);
    }

    private void ClampInstanceScroll()
    {
        int visible = Math.Max(1, _managerScene.Layout.VisibleInstanceRows);
        int max = Math.Max(0, _managerInstances.Count - visible);
        _managerInstanceScroll = Math.Clamp(_managerInstanceScroll, 0, max);
    }
}
