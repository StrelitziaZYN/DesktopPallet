using System.Drawing;
using System.Runtime.InteropServices;
using DesktopPallet.Host.Native;
using DesktopPallet.Host.Rendering;

namespace DesktopPallet.Host.Widgets;

/// <summary>
/// 三窗口（托盘 / 组件管理·创建托盘对话框 / 媒体源弹窗）共用的外延窗口壳：
/// 一份无标题栏 8 区 NC 处理、指针跟踪、Liquid Glass chrome 命中与内容区几何。
/// 各窗口保留自己的实例表、StaticWndProc 与业务消息处理，只把壳消息委托给本类，
/// 并通过钩子（OnClick/OnHover/OnKey/OnCommand/OnPointerLeave）承接差异行为。
/// 托盘窗口保留 WS_THICKFRAME 系统边框命中，故重写 UsesShellChrome=false。
/// </summary>
internal abstract class ShellWindow
{
    private bool _trackingLeave;

    /// <summary>功能区矩形（整数格内容区），与托盘同源。</summary>
    protected abstract RectangleF ContentRect { get; }

    /// <summary>区 3 关闭按钮矩形（NC 判定与点击命中共用一份几何）。</summary>
    protected abstract RectangleF CloseButtonRect { get; }

    /// <summary>顶部外延带高度（拖动区，无标题栏）。</summary>
    protected abstract float CaptionHeight { get; }

    /// <summary>当前 chrome 布局（命中查表用）。</summary>
    protected abstract ChromeLayout CurrentChrome { get; }

    /// <summary>是否接管 NC 消息；托盘窗口依赖系统边框调整大小，返回 false。</summary>
    protected virtual bool UsesShellChrome => true;

    /// <summary>外延 chrome 唯一命中入口（TrayChrome.HitButton），子类可过滤无效槽位。
    /// virtual：元素化后托盘窗口的 chrome 是画布坐标，命中坐标需换算后再查表。</summary>
    protected virtual int HitChromeButton(int x, int y) => FilterChromeButton(TrayChrome.HitButton(CurrentChrome, x, y));

    /// <summary>外延带内可交互控件区域（按钮等）：命中测试返回 HTCLIENT 而不是 HTCAPTION。</summary>
    protected virtual bool IsClientChromeAt(int x, int y) => false;

    /// <summary>子类按插件槽位声明过滤命中结果。</summary>
    protected virtual int FilterChromeButton(int button) => button;

    /// <summary>共用壳消息处理；handled=true 表示消息已消费，调用方直接返回其结果。</summary>
    protected IntPtr HandleShellMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, out bool handled)
    {
        handled = false;
        if (msg == Win32.WM_MOUSELEAVE)
        {
            handled = true;
            _trackingLeave = false;
            OnPointerLeave();
            return IntPtr.Zero;
        }
        if (!UsesShellChrome) return IntPtr.Zero;

        switch (msg)
        {
            case Win32.WM_NCCALCSIZE:
                handled = true;
                // wParam==TRUE：lParam 指向 NCCALCSIZE_PARAMS，返回 0 表示整个窗口矩形即客户区。
                return wParam != IntPtr.Zero ? IntPtr.Zero : Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
            case Win32.WM_NCHITTEST:
            {
                handled = true;
                var pt = new Win32.POINT
                {
                    X = (short)(lParam.ToInt64() & 0xFFFF),
                    Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF),
                };
                Win32.ScreenToClient(hWnd, ref pt);
                if (CloseButtonRect.Contains(pt.X, pt.Y)) return new IntPtr(Win32.HTCLIENT);
                if (IsClientChromeAt(pt.X, pt.Y)) return new IntPtr(Win32.HTCLIENT);
                if (pt.Y >= 0 && pt.Y < CaptionHeight) return new IntPtr(Win32.HTCAPTION);
                return new IntPtr(Win32.HTCLIENT);
            }
            case Win32.WM_NCACTIVATE:
                handled = true;
                return new IntPtr(1);
            case Win32.WM_ERASEBKGND:
                handled = true;
                return new IntPtr(1);
            default:
                return IntPtr.Zero;
        }
    }

    protected void EnsureMouseLeaveTracking(IntPtr hWnd)
    {
        if (_trackingLeave) return;
        var tme = new Win32.TRACKMOUSEEVENT
        {
            cbSize = (uint)Marshal.SizeOf<Win32.TRACKMOUSEEVENT>(),
            dwFlags = Win32.TME_LEAVE,
            hwndTrack = hWnd,
            dwHoverTime = 0,
        };
        Win32.TrackMouseEvent(ref tme);
        _trackingLeave = true;
    }

    // ---- 差异化钩子（子类按需重写）----
    protected virtual void OnPointerLeave() { }
}
