using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;

namespace DesktopPallet.ProviderSdk;

/// <summary>provider 实现可选择性实现该接口，向宿主回传舞台级效果与日志。</summary>
public interface IProviderEvents
{
    event Action<ProviderEffect>? EffectRequested;
    event Action<string>? Log;
}

/// <summary>
/// 进程外 provider 的管道服务端：只负责协议帧与生命周期，不认识任何具体业务能力。
/// provider 实现由包内 Program 构造并注入工厂。
/// </summary>
public static class ProviderRunner
{
    /// <summary>
    /// 官方 provider 进程的统一入口：解析 --pipe、构造 provider 并运行管道循环；
    /// 异常写到 stderr 并以退出码 1 结束（各插件 Program.cs 只需一行调用）。
    /// </summary>
    public static int Run<T>(string[] args, Func<ProviderRequest, T> factory) where T : IWidgetProvider
    {
        try
        {
            RunCore(args, init => factory(init));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static void StartHostWatchdog(int hostPid)
    {
        var t = new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(2000);
                try
                {
                    using var p = System.Diagnostics.Process.GetProcessById(hostPid);
                    if (p.HasExited) break;
                }
                catch
                {
                    break; // 宿主进程不存在
                }
            }
            try { Environment.Exit(0); } catch { }
        }) { IsBackground = true, Name = "provider-host-watchdog" };
        t.Start();
    }

    public static void Run(string[] args, Func<ProviderRequest, IWidgetProvider> factory) => RunCore(args, factory);

    private static void RunCore(string[] args, Func<ProviderRequest, IWidgetProvider> factory)
    {
        string? pipeName = null;
        int hostPid = 0;
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == "--pipe") pipeName = args[i + 1];
            else if (args[i] == "--host-pid") int.TryParse(args[i + 1], out hostPid);
        }
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new InvalidOperationException("provider requires --pipe <name>");

        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        server.WaitForConnection();

        // 宿主存活看门狗：宿主被强杀/崩溃时管道不会发 shutdown，provider 每 2s 检查宿主进程仍在，
        // 不在则立即退出，避免 provider.exe 成为孤儿占用安装目录。
        if (hostPid > 0) StartHostWatchdog(hostPid);

        IWidgetProvider? provider = null;
        using var cts = new CancellationTokenSource();
        while (true)
        {
            var req = ProviderPipe.ReadRequestAsync(server, cts.Token).GetAwaiter().GetResult();
            if (req == null) break;
            var resp = new ProviderResponse { Ok = true };
            var effects = new List<ProviderEffect>();
            var logs = new List<string>();
            if (provider is IProviderEvents ev)
            {
                ev.EffectRequested += effects.Add;
                ev.Log += logs.Add;
            }
            try
            {
                switch (req.Op)
                {
                    case "init":
                        provider = factory(req);
                        break;
                    case "frame":
                        if (provider == null) throw new InvalidOperationException("provider not initialized");
                        var ctx = JsonSerializer.Deserialize(req.Context,
                            SdkJsonContext.Default.ProviderContext) ?? new ProviderContext();
                        var frame = provider.GetFrame(ctx);
                        // 方案 A §4 项 6：紧凑帧字段直嵌 WidgetFrame 对象（一次序列化）；
                        // 旧 Frame 文本字段继续保留（只增不改，旧宿主仍可读取）。
                        resp.FrameData = frame;
                        resp.Frame = JsonSerializer.Serialize(frame, WidgetJsonContext.Default.WidgetFrame);
                        // 通用二进制附件（如内存封面字节）随帧回传宿主。
                        if (provider is DeclarativeFrameEngine engine)
                        {
                            var attachments = new List<ProviderAttachment>();
                            engine.CollectAttachments(attachments);
                            if (attachments.Count > 0) resp.Attachments = attachments;
                        }
                        break;
                    case "invoke":
                        if (provider == null) throw new InvalidOperationException("provider not initialized");
                        var cmd = new WidgetCommand { Id = req.Command ?? "", Args = req.CommandArgs ?? "" };
                        resp.Result = JsonSerializer.Serialize(
                            provider is IWidgetCommandProvider cp ? cp.Invoke(cmd) : provider.Invoke(cmd.Id),
                            WidgetJsonContext.Default.WidgetResult);
                        break;
                    case "tick":
                        provider?.OnTick();
                        break;
                    case "config":
                        resp.Config = provider?.GetConfig() ?? "";
                        break;
                    case "updateConfig":
                        if (provider is null) throw new InvalidOperationException("provider not initialized");
                        resp.Ok = provider is DeclarativeFrameEngine eng
                            ? eng.UpdateConfig(req.Config)
                            : true;
                        break;
                    case "shutdown":
                        // 先写回包再释放：provider.Dispose 可能较慢（如媒体探测在等 WinRT），
                        // 不能阻塞宿主退出。回包发出后宿主可立即 WaitForExit，进程随之退出；
                        // Dispose 仍执行以释放句柄，但后续不再等待其耗时。
                        ProviderPipe.WriteResponseAsync(server, resp, cts.Token).GetAwaiter().GetResult();
                        // 释放放到后台执行：宿主只等进程退出，不让慢 Dispose 拖住退出；
                        // 释放完成后主线程 return（管道关闭），运行时会等待前台线程结束。
                        var toDispose = provider as IDisposable;
                        if (toDispose != null)
                        {
                            var t = new Thread(() => { try { toDispose.Dispose(); } catch { } })
                            { IsBackground = false, Name = "provider-shutdown-dispose" };
                            t.Start();
                        }
                        return;
                    default:
                        throw new InvalidOperationException($"unknown provider op '{req.Op}'");
                }
            }
            catch (Exception ex)
            {
                resp.Ok = false;
                resp.Error = ex.Message;
            }
            finally
            {
                if (provider is IProviderEvents ev2)
                {
                    ev2.EffectRequested -= effects.Add;
                    ev2.Log -= logs.Add;
                }
            }
            resp.Effects = effects;
            resp.Logs = logs;
            ProviderPipe.WriteResponseAsync(server, resp, cts.Token).GetAwaiter().GetResult();
        }
        (provider as IDisposable)?.Dispose();
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ProviderContext))]
[JsonSerializable(typeof(WidgetInstanceConfig))]
public partial class SdkJsonContext : JsonSerializerContext
{
}
