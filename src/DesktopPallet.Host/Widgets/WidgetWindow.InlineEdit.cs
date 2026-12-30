using System.Drawing;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Rendering;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 通用 input 控件的原位编辑态（框架中立）：宿主直接接收键盘/IME 字符并绘制光标，
/// 提交时以控件 CommandId 回传文本，不打开独立输入对话框。
/// </summary>
internal sealed partial class WidgetWindow
{
    private long _inlineEditStartMs;

    private void StartInlineEdit(int itemIndex, int elIndex, string commandId, string initial, RectangleF rect)
    {
        if (_external == null || string.IsNullOrWhiteSpace(commandId)) return;
        _inlineEditStartMs = Environment.TickCount64;
        _scene.InlineEdit = new WidgetInlineEdit
        {
            ItemIndex = itemIndex,
            ElIndex = elIndex,
            CommandId = commandId,
            Text = initial ?? "",
            Caret = initial?.Length ?? 0,
            CaretVisible = true,
            MaxChars = 64,
            Rect = rect,
        };
        SyncInlineEditScene();
        Win32.SetForegroundWindow(_hwnd);
        Win32.SetFocus(_hwnd);
        Win32.SetTimer(_hwnd, (UIntPtr)TIMER_INLINE_CARET, 530, IntPtr.Zero);
        RenderNow("inline-start");
    }

    private void SyncInlineEditScene()
    {
        var edit = _scene.InlineEdit;
        if (edit == null) return;
        if (edit.ItemIndex < 0 || edit.ItemIndex >= _scene.Items.Count) return;
        var els = _scene.Items[edit.ItemIndex].Elements;
        if (els == null || edit.ElIndex < 0 || edit.ElIndex >= els.Count) return;
        els[edit.ElIndex].Text = edit.Text;
        _sigDirty = true;
    }

    private void CommitInlineEdit()
    {
        var edit = _scene.InlineEdit;
        if (edit == null) return;
        _scene.InlineEdit = null;
        Win32.KillTimer(_hwnd, (UIntPtr)TIMER_INLINE_CARET);
        InvokeWidgetCommand(edit.CommandId, edit.Text);
    }

    private void CancelInlineEdit()
    {
        if (_scene.InlineEdit == null) return;
        _scene.InlineEdit = null;
        Win32.KillTimer(_hwnd, (UIntPtr)TIMER_INLINE_CARET);
        if (_external != null) RefreshExternal();
        _sigDirty = true;
        RenderNow("inline-cancel");
    }

    private void OnInlineEditKeyDown(int vk)
    {
        var edit = _scene.InlineEdit;
        if (edit == null) return;
        bool shift = (Win32.GetKeyState(Win32.VK_SHIFT) & 0x8000) != 0;
        switch (vk)
        {
            case Win32.VK_RETURN:
                CommitInlineEdit();
                return;
            case Win32.VK_ESCAPE:
                CancelInlineEdit();
                return;
            case Win32.VK_BACK:
                if (edit.Caret > 0)
                {
                    edit.Text = edit.Text.Remove(edit.Caret - 1, 1);
                    edit.Caret--;
                    edit.CaretVisible = true;
                    SyncInlineEditScene();
                    RenderNow("inline-back");
                }
                return;
            case Win32.VK_DELETE:
                if (edit.Caret < edit.Text.Length)
                {
                    edit.Text = edit.Text.Remove(edit.Caret, 1);
                    edit.CaretVisible = true;
                    SyncInlineEditScene();
                    RenderNow("inline-del");
                }
                return;
            case Win32.VK_LEFT:
                edit.Caret = Math.Max(0, edit.Caret - 1);
                edit.CaretVisible = true;
                _sigDirty = true;
                RenderNow("inline-caret");
                return;
            case Win32.VK_RIGHT:
                edit.Caret = Math.Min(edit.Text.Length, edit.Caret + 1);
                edit.CaretVisible = true;
                _sigDirty = true;
                RenderNow("inline-caret");
                return;
            case Win32.VK_HOME:
                edit.Caret = 0;
                edit.CaretVisible = true;
                _sigDirty = true;
                RenderNow("inline-caret");
                return;
            case Win32.VK_END:
                edit.Caret = edit.Text.Length;
                edit.CaretVisible = true;
                _sigDirty = true;
                RenderNow("inline-caret");
                return;
        }
    }

    private void OnInlineEditChar(int code)
    {
        var edit = _scene.InlineEdit;
        if (edit == null || code < 32 || code == 127) return;
        string s = ((char)code).ToString();
        if (edit.Text.Length + s.Length > edit.MaxChars) return;
        edit.Text = edit.Text.Insert(edit.Caret, s);
        edit.Caret += s.Length;
        edit.CaretVisible = true;
        SyncInlineEditScene();
        RenderNow("inline-char");
    }
}
