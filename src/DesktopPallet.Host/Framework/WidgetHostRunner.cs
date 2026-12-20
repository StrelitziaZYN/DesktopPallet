using System.IO.Pipes;
using System.Runtime.InteropServices;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 沙箱组件子进程入口（DesktopPallet.exe --widget-host &lt;dll&gt; --pipe &lt;name&gt;）。
/// 只做一件事：加载原生 widget DLL，把 dpw_* ABI 映射为命名管道上的 JSON 请求/响应。
/// 该进程不创建窗口、不接触桌面；由父进程用 Job Object 限制资源并在父退出时回收。
/// </summary>
internal static class WidgetHostRunner
{
    // AppContainer 子进程无权写宿主目录：诊断日志缓冲后随每条回复回传父进程
    private static readonly List<string> PendingLogs = new();
    private static string _logPath = "";

    private static void Log(string message)
    {
        lock (PendingLogs)
        {
            if (PendingLogs.Count < 200) PendingLogs.Add(message);
        }
        // 兜底：管道未连通（启动期失败）时父进程读不到回传日志，
        // 因此再写一份到宿主授予的每组件日志目录（--log <path>）。
        if (_logPath.Length == 0) return;
        try
        {
            File.AppendAllText(_logPath,
                $"{DateTime.Now:HH:mm:ss.fff} [pid={Environment.ProcessId}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    private static void Send(NamedPipeClientStream pipe, WidgetIpcMessage message)
    {
        lock (PendingLogs)
        {
            if (PendingLogs.Count > 0)
            {
                message.Log = string.Join("\n", PendingLogs);
                PendingLogs.Clear();
            }
        }
        WidgetIpcChannel.WriteMessage(pipe, message);
    }

    public static int Run(string[] args)
    {
        string dllPath = "";
        string pipeName = "";
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--widget-host") dllPath = args[i + 1];
            else if (args[i] == "--pipe") pipeName = args[i + 1];
            else if (args[i] == "--log") _logPath = args[i + 1];
        }
        if (dllPath.Length == 0 || pipeName.Length == 0)
        {
            Log("missing args: " + string.Join(" | ", args));
            return 2;
        }

        Log($"start dll={dllPath} pipe={pipeName}");
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None);
        try
        {
            pipe.Connect(10_000);
            Log("connected");
        }
        catch (Exception ex)
        {
            Log("connect failed: " + ex.Message);
            return 3;
        }

        var init = WidgetIpcChannel.ReadMessage(pipe);
        if (init == null || init.Op != "init") return 4;
        var ctx = WidgetJson.Deserialize(init.Payload, WidgetJsonContext.Default.WidgetHostContext)
                  ?? new WidgetHostContext();

        nint lib = 0;
        NativeWidgetComponent? comp = null;
        try
        {
            lib = NativeLibrary.Load(dllPath);
            comp = NativeWidgetComponent.TryCreate(lib, ctx, _ => { });
            if (comp == null)
            {
                if (lib != 0)
                {
                    try { NativeLibrary.Free(lib); } catch { }
                }
                Send(pipe, new WidgetIpcMessage { Op = "init", Ok = false, Error = "widget init/bind failed" });
                return 5;
            }
            lib = 0; // 所有权已转移给组件

            string descJson = WidgetJson.Serialize(comp.Descriptor, WidgetJsonContext.Default.WidgetDescriptor);
            Send(pipe, new WidgetIpcMessage { Op = "init", Ok = true, Payload = descJson });

            while (true)
            {
                var msg = WidgetIpcChannel.ReadMessage(pipe);
                if (msg == null) break;
                switch (msg.Op)
                {
                    case "frame":
                    {
                        var frame = comp.GetFrame();
                        string payload = WidgetJson.Serialize(frame, WidgetJsonContext.Default.WidgetFrame);
                        Send(pipe, new WidgetIpcMessage { Op = "frame", Ok = true, Payload = payload });
                        break;
                    }
                    case "invoke":
                    {
                        var cmd = WidgetJson.Deserialize(msg.Payload, WidgetJsonContext.Default.WidgetCommand) ?? new WidgetCommand();
                        var result = comp.Invoke(cmd);
                        string payload = WidgetJson.Serialize(result, WidgetJsonContext.Default.WidgetResult);
                        Send(pipe, new WidgetIpcMessage { Op = "invoke", Ok = true, Payload = payload });
                        break;
                    }
                    case "config":
                    {
                        bool ok = comp.UpdateConfig(msg.Payload);
                        Send(pipe, new WidgetIpcMessage { Op = "config", Ok = ok, Error = ok ? "" : "config rejected" });
                        break;
                    }
                    case "canvas":
                    {
                        var req = WidgetJson.Deserialize(msg.Payload, WidgetJsonContext.Default.WidgetCanvasRequest);
                        if (req == null)
                        {
                            Send(pipe, new WidgetIpcMessage { Op = "canvas", Ok = false, Error = "invalid canvas request" });
                            break;
                        }
                        var canvasReply = comp.InvokeCanvasRaw(req);
                        if (canvasReply == null)
                        {
                            Send(pipe, new WidgetIpcMessage { Op = "canvas", Ok = false, Error = "canvas unsupported" });
                            break;
                        }
                        string canvasPayload = WidgetJson.Serialize(canvasReply, WidgetJsonContext.Default.WidgetCanvasReply);
                        Send(pipe, new WidgetIpcMessage { Op = "canvas", Ok = true, Payload = canvasPayload });
                        break;
                    }
                    case "shutdown":
                        Send(pipe, new WidgetIpcMessage { Op = "shutdown", Ok = true });
                        return 0;
                    default:
                        Send(pipe, new WidgetIpcMessage { Op = msg.Op, Ok = false, Error = "unknown op" });
                        break;
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            Log("fatal: " + ex);
            try { Send(pipe, new WidgetIpcMessage { Op = "init", Ok = false, Error = ex.Message }); } catch { }
            return 6;
        }
        finally
        {
            try { comp?.Dispose(); } catch { }
            if (lib != 0)
            {
                try { NativeLibrary.Free(lib); } catch { }
            }
        }
    }

}
