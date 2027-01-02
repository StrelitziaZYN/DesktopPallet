using System.Text.Json;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.ProviderHost.Pages;

/// <summary>
/// 内置页面包（kind=page）provider 公共基类：只做「宿主服务快照 → 页面帧」与「通用输入/命令 → 宿主服务效果」两件事。
/// 页面自身的数据、排版与文案全部在本模块内，宿主通用页面外壳不含任何页面语义：
///   frame   : 宿主在 ProviderContext.hostState 下发只读服务快照（PageHostState），本基类反序列化后交给 BuildFrame；
///   invoke  : 元素命令与通用输入命令（@wheel / @scroll / @key / @dblclick / @activate）由 Handle 处理，
///             需要宿主执行的动作以 ProviderEffect（PageEffects.*）回传，宿主 PageServices 统一分发；
///   attach  : 缩略图等二进制附件随帧回传（CollectAttachments），宿主按 key 存入实例附件表供图片元素引用。
/// </summary>
internal abstract class PageProviderBase : IWidgetProvider, IWidgetCommandProvider, IProviderEvents, IProviderAttachments
{
    private readonly List<ProviderAttachment> _attachments = new();

    protected WidgetPackageManifest Manifest { get; }
    protected PageHostState State { get; private set; } = new();
    protected PageMetricsInfo M => State.Metrics;
    /// <summary>chrome 缩放系数（≥0.5，与宿主外延/圆角缩放同源）。</summary>
    protected float S => Math.Max(0.5f, State.Metrics.ChromeScale);
    protected long Seq;

    public virtual string Kind => "module";

    public event Action<ProviderEffect>? EffectRequested;
    public event Action<string>? Log;

    protected PageProviderBase(ProviderRequest init)
    {
        Manifest = JsonSerializer.Deserialize(init.Manifest, PackageJsonContext.Default.WidgetPackageManifest)
                   ?? new WidgetPackageManifest();
    }

    /// <summary>manifest.texts 文案覆盖（缺省回退 provider 内文案）。</summary>
    protected string Text(string key, string fallback) => Manifest.Text(key, fallback);

    public WidgetFrame GetFrame(ProviderContext ctx)
    {
        if (!string.IsNullOrWhiteSpace(ctx.HostState))
        {
            try
            {
                var s = JsonSerializer.Deserialize(ctx.HostState, PageJsonContext.Default.PageHostState);
                if (s != null) State = s;
            }
            catch (Exception ex)
            {
                EmitLog("page-state-invalid: " + ex.Message);
            }
        }
        _attachments.Clear();
        return BuildFrame();
    }

    protected abstract WidgetFrame BuildFrame();

    public WidgetResult Invoke(string command) => Invoke(new WidgetCommand { Id = command ?? "" });

    public WidgetResult Invoke(WidgetCommand command)
    {
        try
        {
            return Handle(command?.Id ?? "", command?.Args ?? "");
        }
        catch (Exception ex)
        {
            EmitLog("page-invoke-fail: " + ex.Message);
            return new WidgetResult { Handled = false, Message = ex.Message };
        }
    }

    protected abstract WidgetResult Handle(string command, string args);

    protected static WidgetResult Handled() => new() { Handled = true };
    protected static WidgetResult Ignored() => new() { Handled = false };

    protected static PageCommandArgs ParseArgs(string? args)
    {
        if (string.IsNullOrWhiteSpace(args)) return new PageCommandArgs();
        try
        {
            return JsonSerializer.Deserialize(args, PageJsonContext.Default.PageCommandArgs) ?? new PageCommandArgs();
        }
        catch
        {
            return new PageCommandArgs();
        }
    }

    /// <summary>向宿主请求一个宿主服务动作（PageEffects.*）。</summary>
    protected void EmitEffect(string type, string reference = "")
        => EffectRequested?.Invoke(new ProviderEffect { Type = type, Ref = reference ?? "" });

    protected void EmitLog(string message) => Log?.Invoke(message);

    /// <summary>登记一个随帧回传的二进制附件（key 同时作为图片元素的 Key 引用）。</summary>
    protected void Attach(string key, byte[]? bytes)
    {
        if (string.IsNullOrEmpty(key) || bytes == null || bytes.Length == 0) return;
        _attachments.Add(new ProviderAttachment { Key = key, Bytes = bytes });
    }

    public void CollectAttachments(List<ProviderAttachment> outAttachments)
    {
        foreach (var a in _attachments) outAttachments.Add(a);
    }

    /// <summary>当前页面标题（manifest.name）。</summary>
    protected string PageTitle => string.IsNullOrWhiteSpace(Manifest.Name) ? Manifest.Id : Manifest.Name;

    // ---- 两栏管理页共用的布局常量与列表 helper（组件管理 / 主题管理同构：8×3 格，左右各 4 格、6 行滚动） ----
    public const float RowH = 68f;
    public const float HeaderH = 30f;
    public const float PadX = 14f;
    public const int RightCol = 4;

    /// <summary>两栏中一栏的侧栏标题（「标题 · 数量」，可选单位后缀如「个」）。</summary>
    protected static void BuildListHeader(List<WidgetFrameElement> els, string title, int total, float width = 260f, string unit = "")
    {
        string text = string.IsNullOrEmpty(unit) ? $"{title} · {total}" : $"{title} · {total} {unit}";
        els.Add(new WidgetFrameElement
        {
            Units = "px", Control = "status", Text = text, Value = -1, CommandId = "",
            CellAnchor = "centerLeft", X = PadX, Y = 8f, W = width, H = 18f,
        });
    }

    /// <summary>空列表提示（列表头下方一行左对齐文本）。</summary>
    protected static WidgetFrameElement EmptyHint(string text, float width = 220f) => new()
    {
        Units = "px", Control = "status", Text = text, Value = -1, CommandId = "",
        CellAnchor = "centerLeft", X = PadX, Y = HeaderH + 8f, W = width, H = 18f,
    };

    /// <summary>为一行内容生成基础元素（左栏名称 + 右栏操作区的共用骨架）。</summary>
    protected static float RowTop(int row) => HeaderH + row * RowH;
    protected static float RowRightEdge(float areaW) => areaW - PadX;
}
