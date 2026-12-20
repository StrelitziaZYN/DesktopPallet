using System.IO.Pipes;
using System.Text.Json;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// v3 Host 子进程入口（--host &lt;pipeName&gt;）：全局单例，托管所有第三方 widget 的 QuickJS runtime。
/// 通过命名管道接收 Core 的请求（load/unload/tick/command/shutdown），逐调用执行脚本。
/// 脚本只拿到宿主注入的 dp 上下文快照，无任何系统句柄；权限门控在 Core 侧完成。
/// </summary>
internal static class ScriptHostRunner
{
    private static readonly Dictionary<string, ScriptRuntime> Runtimes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> PendingLogs = new();

    internal static int Run(string[] args)
    {
        // 用法：DesktopPallet.exe --host <pipeName>
        string pipeName = args.Length >= 2 ? args[1] : "";
        if (pipeName.Length == 0) return 9;

        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None);
            client.Connect(TimeSpan.FromSeconds(10));
            while (true)
            {
                var msg = WidgetIpcChannel.ReadMessage(client);
                if (msg == null) break;
                var reply = Dispatch(msg);
                WidgetIpcChannel.WriteMessage(client, reply);
                if (msg.Op == "shutdown") break;
            }
            return 0;
        }
        catch (Exception ex)
        {
            try { Console.Error.WriteLine("script-host: " + ex.Message); } catch { }
            return 8;
        }
        finally
        {
            foreach (var rt in Runtimes.Values) { try { rt.Dispose(); } catch { } }
            Runtimes.Clear();
        }
    }

    private static WidgetIpcMessage Dispatch(WidgetIpcMessage msg)
    {
        var reply = new WidgetIpcMessage { Op = msg.Op + ":reply", Ok = true };
        try
        {
            switch (msg.Op)
            {
                case "load":
                {
                    if (string.IsNullOrWhiteSpace(msg.Id)) throw new ArgumentException("missing id");
                    if (Runtimes.ContainsKey(msg.Id)) { try { Runtimes[msg.Id].Dispose(); } catch { } Runtimes.Remove(msg.Id); }
                    var rt = new ScriptRuntime(msg.Script, msg.Context,
                        msg.MemoryLimit > 0 ? msg.MemoryLimit : 16 * 1024 * 1024,
                        msg.BudgetMs > 0 ? msg.BudgetMs : 30);
                    Runtimes[msg.Id] = rt;
                    var initResult = rt.Init();
                    if (initResult != null && initResult.Length > 0) reply.Payload = initResult;
                    break;
                }
                case "unload":
                {
                    if (Runtimes.TryGetValue(msg.Id, out var rt))
                    {
                        rt.Dispose();
                        Runtimes.Remove(msg.Id);
                    }
                    break;
                }
                case "tick":
                {
                    if (!Runtimes.TryGetValue(msg.Id, out var rt))
                        throw new InvalidOperationException("widget not loaded: " + msg.Id);
                    if (!string.IsNullOrEmpty(msg.Context)) rt.UpdateContext(msg.Context);
                    reply.Payload = rt.Tick();
                    break;
                }
                case "command":
                {
                    if (!Runtimes.TryGetValue(msg.Id, out var rt))
                        throw new InvalidOperationException("widget not loaded: " + msg.Id);
                    if (!string.IsNullOrEmpty(msg.Context)) rt.UpdateContext(msg.Context);
                    reply.Payload = rt.Command(msg.CommandId) ?? "";
                    break;
                }
                case "ping":
                    break;
                case "shutdown":
                    foreach (var rt in Runtimes.Values) { try { rt.Dispose(); } catch { } }
                    Runtimes.Clear();
                    break;
                default:
                    reply.Ok = false;
                    reply.Error = "unknown op: " + msg.Op;
                    break;
            }
        }
        catch (Exception ex)
        {
            reply.Ok = false;
            reply.Error = ex.Message;
        }
        if (PendingLogs.Count > 0)
        {
            reply.Log = string.Join("\n", PendingLogs);
            PendingLogs.Clear();
        }
        return reply;
    }
}
