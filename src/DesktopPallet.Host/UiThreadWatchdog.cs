using DesktopPallet.Core;
using DesktopPallet.Host.Native;

namespace DesktopPallet.Host;

/// <summary>
/// 主线程消息循环看门狗（常驻，仅日志开启时输出）：
/// 记录慢消息与 DispatchMessageW 超长时间不返回时的「最后进入消息」，
/// 覆盖 TrackPopupMenuEx 嵌套模态循环内派发的消息；即使最终强杀也能从 host.log 定位阻塞点。
/// 日志关闭时仅做两次 Interlocked / TickCount64 与一次布尔读，不产生任何 I/O 或字符串分配。
/// </summary>
internal static class UiThreadWatchdog
{
    private const long SlowMessageMs = 200;
    private const long StallThresholdMs = 2000;
    private const long StallRepeatMs = 5000;

    private static int _depth;
    private static long _heartbeat = Environment.TickCount64;
    private static string _lastMessage = "idle";
    private static long _stallStart;

    public static void Start()
    {
        var thread = new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(1000);
                if (!ConfigPaths.HostLogEnabled)
                {
                    Interlocked.Exchange(ref _stallStart, 0);
                    continue;
                }
                long now = Environment.TickCount64;
                long idle = now - Volatile.Read(ref _heartbeat);
                int depth = Volatile.Read(ref _depth);
                if (depth > 0 && idle > StallThresholdMs)
                {
                    long start = Volatile.Read(ref _stallStart);
                    if (start == 0)
                    {
                        Volatile.Write(ref _stallStart, now - idle);
                        Program.AppendHostLog($"ui-stall: entered -{idle}ms depth={depth} last={Volatile.Read(ref _lastMessage)}");
                    }
                    else if (now - start >= StallRepeatMs)
                    {
                        Program.AppendHostLog($"ui-stall-still: {now - start}ms depth={depth} last={Volatile.Read(ref _lastMessage)}");
                        Volatile.Write(ref _stallStart, now - StallRepeatMs);
                    }
                }
                else if (Interlocked.Exchange(ref _stallStart, 0) != 0)
                {
                    Program.AppendHostLog("ui-stall-end: message loop resumed");
                }
            }
        })
        {
            IsBackground = true,
            Name = "DesktopPallet.UiThreadWatchdog",
        };
        thread.Start();
    }

    /// <summary>开启日志时重置心跳与阻塞基准，避免把关闭期间的时间误判为 UI 阻塞。</summary>
    public static void Reset()
    {
        Interlocked.Exchange(ref _stallStart, 0);
        Volatile.Write(ref _heartbeat, Environment.TickCount64);
        Volatile.Write(ref _lastMessage, "idle");
        Program.AppendHostLog("watchdog: armed");
    }

    public static void BeginMessage(uint msg, IntPtr hwnd, IntPtr wParam)
    {
        Interlocked.Increment(ref _depth);
        Volatile.Write(ref _heartbeat, Environment.TickCount64);
        if (!ConfigPaths.HostLogEnabled) return;
        Volatile.Write(ref _lastMessage,
            $"msg=0x{msg:X4}({Describe(msg)}) hwnd=0x{hwnd.ToInt64():X} wp=0x{wParam.ToInt64():X} cls={Win32.GetClassName(hwnd)}");
    }

    public static void EndMessage(uint msg, IntPtr hwnd, IntPtr wParam, long startTick)
    {
        long elapsed = Environment.TickCount64 - startTick;
        Interlocked.Decrement(ref _depth);
        Volatile.Write(ref _heartbeat, Environment.TickCount64);
        if (elapsed >= SlowMessageMs && ConfigPaths.HostLogEnabled)
        {
            Program.AppendHostLog(
                $"ui-slow-msg: {elapsed}ms msg=0x{msg:X4}({Describe(msg)}) hwnd=0x{hwnd.ToInt64():X} wp=0x{wParam.ToInt64():X} cls={Win32.GetClassName(hwnd)}");
        }
    }

    private static string Describe(uint msg) => msg switch
    {
        Win32.WM_DESTROY => "WM_DESTROY",
        Win32.WM_PAINT => "WM_PAINT",
        Win32.WM_QUERYENDSESSION => "WM_QUERYENDSESSION",
        Win32.WM_QUIT => "WM_QUIT",
        Win32.WM_TIMER => "WM_TIMER",
        Win32.WM_MOUSEMOVE => "WM_MOUSEMOVE",
        Win32.WM_LBUTTONDOWN => "WM_LBUTTONDOWN",
        Win32.WM_LBUTTONUP => "WM_LBUTTONUP",
        Win32.WM_RBUTTONUP => "WM_RBUTTONUP",
        Win32.WM_APP + 20 => "WM_TRAY",
        Win32.WM_APP + 30 => "WM_APP_CONFIG",
        Win32.WM_APP_SUBMIT => "WM_APP_SUBMIT",
        Win32.WM_APP_EDIT_CHANGED => "WM_APP_EDIT_CHANGED",
        Win32.WM_APP_SHELLNOTIFY => "WM_APP_SHELLNOTIFY",
        _ => "0x" + msg.ToString("X4"),
    };
}
