using DesktopPallet.Host.Interop;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 媒体源选择的状态机（规范 v2.1 dialogs["mediaSource"] 的宿主数据面）：
/// 只保存源列表 / 选中 / 悬停 / 滚动 / 按下等交互状态，不绘制任何像素；
/// 画面全部由 <see cref="Rendering.DialogRenderer.DrawSpec"/>（DialogControlPainter + DisplayList）绘制，
/// 窗口壳与消息由 <see cref="DialogWindow"/> 的 MediaSource 模式统一承担。
/// </summary>
internal sealed class MediaSourceDialogHost
{
    private readonly List<(string AppId, string Label)> _sources = new();

    /// <summary>宿主回调：选中确认（appId）。</summary>
    public Action<string> OnSelected { get; set; } = _ => { };
    /// <summary>无媒体源时「确定」作为重新检测入口。</summary>
    public Action? OnRetry { get; set; }
    public Action<string>? Log { get; set; }

    public IReadOnlyList<(string AppId, string Label)> Sources => _sources;
    public int SelectedIndex { get; set; } = -1;
    public int HoverIndex { get; set; } = -1;
    public int ScrollRow { get; set; }
    /// <summary>当前悬停/按下的按钮 Action（"ok" / "cancel" / 空串）。</summary>
    public string HoveredAction { get; set; } = "";
    public string PressedAction { get; set; } = "";

    public void ApplySources(IReadOnlyList<(string AppId, string Label)> sources, string current)
    {
        string previous = SelectedIndex >= 0 && SelectedIndex < _sources.Count ? _sources[SelectedIndex].AppId : "";
        _sources.Clear();
        for (int i = 0; i < sources.Count; i++) _sources.Add(sources[i]);
        int selected = -1;
        if (previous.Length > 0)
        {
            for (int i = 0; i < _sources.Count; i++)
                if (string.Equals(_sources[i].AppId, previous, StringComparison.OrdinalIgnoreCase)) { selected = i; break; }
        }
        if (selected < 0 && current.Length > 0)
        {
            for (int i = 0; i < _sources.Count; i++)
                if (string.Equals(_sources[i].AppId, current, StringComparison.OrdinalIgnoreCase)) { selected = i; break; }
        }
        SelectedIndex = selected >= 0 ? selected : (_sources.Count > 0 ? 0 : -1);
        ScrollRow = 0;
        HoverIndex = -1;
    }

    public void ClampScroll(int visibleRows, int rowHeight)
    {
        int maxTop = Math.Max(0, _sources.Count - Math.Max(1, visibleRows));
        ScrollRow = Math.Clamp(ScrollRow, 0, maxTop);
    }

    public void EnsureRowVisible(int index, int visibleRows)
    {
        int visible = Math.Max(1, visibleRows);
        if (index < ScrollRow) ScrollRow = index;
        else if (index >= ScrollRow + visible) ScrollRow = index - visible + 1;
        int maxTop = Math.Max(0, _sources.Count - visible);
        ScrollRow = Math.Clamp(ScrollRow, 0, maxTop);
    }

    public void MoveSelection(int delta, int visibleRows)
    {
        if (_sources.Count == 0) return;
        int next = SelectedIndex + delta;
        if (next < 0) next = 0;
        if (next > _sources.Count - 1) next = _sources.Count - 1;
        SelectedIndex = next;
        EnsureRowVisible(next, visibleRows);
    }

    /// <summary>源列表供给（当前选中 appId → 最新 (AppId, Label) 列表）；会话变化时据此刷新已打开弹窗。</summary>
    public Func<string, IReadOnlyList<(string AppId, string Label)>>? SourceFeed { get; set; }

    /// <summary>重新从供给拉取列表并保持当前选中（不在新列表时回退首个）。</summary>
    public void Refresh()
    {
        var feed = SourceFeed;
        if (feed == null) return;
        string current = SelectedIndex >= 0 && SelectedIndex < _sources.Count ? _sources[SelectedIndex].AppId : "";
        ApplySources(feed(current), current);
    }

    public void Commit(out bool retry)
    {
        retry = false;
        if (_sources.Count == 0)
        {
            retry = true;
            return;
        }
        if (SelectedIndex < 0 || SelectedIndex >= _sources.Count) return;
        OnSelected(_sources[SelectedIndex].AppId);
    }
}
