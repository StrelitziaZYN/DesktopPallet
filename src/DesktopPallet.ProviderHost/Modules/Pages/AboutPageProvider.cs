using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;

namespace DesktopPallet.ProviderHost.Pages;

/// <summary>
/// 内置页面包「关于」（manifest.kind = page，module dp.page.about）的 provider：
/// 应用标识（图标别名 dp.app）、名称、版本（宿主服务快照 state.version）、简介与作者/项目地址/开源协议。
/// 文案可在 manifest.texts 覆写；整页内容全部来自本包，宿主不含关于页的文案与布局。
/// </summary>
internal sealed class AboutPageProvider : PageProviderBase
{
    public AboutPageProvider(ProviderRequest init) : base(init) { }

    protected override WidgetFrame BuildFrame()
    {
        static WidgetFrameElement Label(float x, float y, float w, float h,
            string text, double fontScale, string anchor, bool accent = false) => new()
        {
            Units = "cell", X = x, Y = y, W = w, H = h,
            Control = accent ? "status" : "label",
            Value = accent ? 1 : -1,
            Text = text, FontScale = fontScale, CellAnchor = anchor,
        };

        int cols = Math.Max(1, Manifest.Columns <= 0 ? 8 : Manifest.Columns);
        int rows = Math.Max(1, Manifest.Rows <= 0 ? 3 : Manifest.Rows);
        string version = string.IsNullOrWhiteSpace(State.Version) ? "" : "V" + State.Version.Trim();

        return new WidgetFrame
        {
            Title = PageTitle,
            Icon = "service",
            Sequence = ++Seq,
            ShowSettingsButton = false,
            Items =
            {
                new WidgetFrameItem
                {
                    SpanCols = cols, SpanRows = rows, GridCol = 0, GridRow = 0,
                    Elements = new List<WidgetFrameElement>
                    {
                        new()
                        {
                            Units = "cell", X = 0.42f, Y = 0.07f, W = 0.16f, H = 0.18f,
                            IconOnly = true, Icon = IconRegistryAppAlias, CellAnchor = "center",
                        },
                        Label(0.06f, 0.28f, 0.88f, 0.14f, "DesktopPallet", 1.9, "center"),
                        Label(0.06f, 0.42f, 0.88f, 0.07f, version, 0.85, "center", accent: true),
                        Label(0.06f, 0.49f, 0.88f, 0.075f, Text("about.tagline", "桌面托盘与效率插件平台"), 0.95, "center"),
                        new WidgetFrameElement
                        {
                            Units = "cell", X = 0.18f, Y = 0.58f, W = 0.64f, H = 0.012f,
                            Control = "status", Block = "rule",
                        },
                        Label(0.16f, 0.62f, 0.18f, 0.075f, Text("about.authorLabel", "作者"), 0.9, "right"),
                        Label(0.36f, 0.62f, 0.48f, 0.075f, Text("about.author", "StrelitziaZYN"), 1.05, "left"),
                        Label(0.16f, 0.705f, 0.18f, 0.075f, Text("about.repoLabel", "项目地址"), 0.9, "right"),
                        Label(0.36f, 0.705f, 0.48f, 0.075f, Text("about.repo", "github.com/StrelitziaZYN/DesktopPallet"), 0.92, "left", accent: true),
                        Label(0.16f, 0.79f, 0.18f, 0.075f, Text("about.licenseLabel", "开源协议"), 0.9, "right"),
                        Label(0.36f, 0.79f, 0.48f, 0.075f, Text("about.license", "GPL-3.0"), 1.05, "left"),
                    },
                },
            },
        };
    }

    /// <summary>内置图标包的应用标识别名（原色着色，与 app.ico / 任务栏图标同源）。</summary>
    private const string IconRegistryAppAlias = "dp.app";

    protected override WidgetResult Handle(string command, string args) => Ignored();
}
