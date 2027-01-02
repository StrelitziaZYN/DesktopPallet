using System.IO.Compression;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;

namespace DesktopPallet.ProviderHost.Pages;

/// <summary>
/// 内置页面包「主题管理」（manifest.kind = page，module dp.page.theme）的 provider。
/// 左栏 4×3 格 = 图标包清单，右栏 4×3 格 = 背景包清单（预览 + 名称 + 摘要 + 使用/使用中）。
/// 包列表来自宿主服务快照 state.themes；预览缩略图由本模块直接读取 theme/*/*.zip 内首个图标 / 背景图，
/// 以二进制附件随帧回传（key 含内容戳，包被替换后自动换键）。点击「使用」以 PageEffects.theme.select 请求宿主切换。
/// </summary>
internal sealed class ThemePageProvider : PageProviderBase
{
    public const float RowH = 68f;
    public const float HeaderH = 30f;
    public const float PadX = 14f;
    public const int RightCol = 4;

    private const string CmdUsePrefix = "thm:use:";
    private const string PreviewKeyPrefix = "thm:preview:";

    private readonly Dictionary<string, byte[]?> _previewCache = new(StringComparer.Ordinal);
    private readonly object _previewGate = new();

    public ThemePageProvider(ProviderRequest init) : base(init) { }

    private PageThemesState Themes => State.Themes;

    protected override WidgetFrame BuildFrame()
    {
        var icons = Themes.IconPacks;
        var backgrounds = Themes.BackgroundPacks;

        float cellW = Math.Max(1f, M.CellWidth);
        float cellH = Math.Max(1f, M.CellHeight);
        float areaW = 4f * cellW;

        // 一次性输出全部行（不按可见行切片）：声明 ScrollTarget = "cell"（逐格滚动模式），
        // 由宿主按「每个占用单元格」判断左栏 / 右栏（4×3 格）的内容高度是否超出显示上限，
        // 超出则各自独立滚动并显示外延滚动条（仅滚动动画期间出现；不常驻、不交互）。
        var frame = new WidgetFrame
        {
            Title = PageTitle,
            Icon = "settings",
            Sequence = ++Seq,
            ShowSettingsButton = false,
            ScrollTarget = "cell",
        };

        // ---- 左栏：图标管理 ----
        var left = new WidgetFrameItem
        {
            SpanCols = RightCol, SpanRows = 3, GridCol = 0, GridRow = 0,
            Elements = new List<WidgetFrameElement>(),
        };
        BuildHeader(left.Elements, "图标管理", icons.Count, "个");
        if (icons.Count == 0)
        {
            left.Elements.Add(EmptyHint("未检测到图标包（theme/icons）"));
        }
        else
        {
            for (int r = 0; r < icons.Count; r++)
                AppendRow(left.Elements, icons[r], areaW, r, isIcon: true,
                    active: string.Equals(icons[r].Id, Themes.ActiveIconId, StringComparison.OrdinalIgnoreCase));
        }
        frame.Items.Add(left);

        // ---- 右栏：背景管理 ----
        var right = new WidgetFrameItem
        {
            SpanCols = 8 - RightCol, SpanRows = 3, GridCol = RightCol, GridRow = 0,
            Elements = new List<WidgetFrameElement>(),
        };
        BuildHeader(right.Elements, "背景管理", backgrounds.Count, "个");
        if (backgrounds.Count == 0)
        {
            right.Elements.Add(EmptyHint("未检测到背景包（theme/backgrounds）"));
        }
        else
        {
            for (int r = 0; r < backgrounds.Count; r++)
                AppendRow(right.Elements, backgrounds[r], areaW, r, isIcon: false,
                    active: string.Equals(backgrounds[r].Id, Themes.ActiveBackgroundId, StringComparison.OrdinalIgnoreCase));
        }
        frame.Items.Add(right);

        return frame;
    }

    private static WidgetFrameElement EmptyHint(string text) => new()
    {
        Units = "px", Control = "status", Text = text, Value = -1, CommandId = "",
        CellAnchor = "centerLeft", X = PadX, Y = HeaderH + 8f, W = 300f, H = 18f,
    };

    private static void BuildHeader(List<WidgetFrameElement> els, string title, int total, string unit)
    {
        string text = $"{title} · {total} {unit}";
        els.Add(new WidgetFrameElement
        {
            Units = "px", Control = "status", Text = text, Value = -1, CommandId = "",
            CellAnchor = "centerLeft", X = PadX, Y = 8f, W = 280f, H = 18f,
        });
    }

    private void AppendRow(List<WidgetFrameElement> els, PageThemePack pack, float areaW, int row, bool isIcon, bool active)
    {
        float y = HeaderH + row * RowH;
        float rightEdge = areaW - PadX;
        const float thumbW = 42f, thumbH = 32f, btnW = 62f, btnH = 26f, gap = 8f;
        float textX = PadX + thumbW + gap;
        float textW = Math.Max(40f, rightEdge - btnW - gap - textX);

        // 预览：图标包取包内首个图标（按主题文本色着色），背景包取背景图缩略图（cover 原色）。
        if (!string.IsNullOrWhiteSpace(pack.PreviewAsset))
        {
            byte[]? bytes = LoadPreview(pack);
            if (bytes != null && bytes.Length > 0)
            {
                string kind = isIcon ? ThemePacks.KindIcons : ThemePacks.KindBackground;
                string key = PreviewKeyPrefix + kind + ":" + pack.Id + "@" + pack.Stamp.ToString("X");
                Attach(key, bytes);
                els.Add(new WidgetFrameElement
                {
                    Units = "px", Type = "image", Fit = isIcon ? "contain" : "cover", Tint = isIcon ? "text" : "",
                    Key = key, CommandId = "",
                    X = PadX, Y = y + (RowH - thumbH) / 2f, W = thumbW, H = thumbH,
                });
            }
        }

        els.Add(new WidgetFrameElement
        {
            Units = "px", Text = pack.Name, SubText = BuildSubText(pack, isIcon),
            CellAnchor = "centerLeft",
            X = textX, Y = y + 4f, W = textW, H = RowH - 8f,
        });

        if (active)
        {
            els.Add(new WidgetFrameElement
            {
                Units = "px", Control = "status", Text = "使用中", Value = 1, CommandId = "",
                CellAnchor = "centerRight",
                X = rightEdge - btnW, Y = y + (RowH - btnH) / 2f, W = btnW, H = btnH,
            });
        }
        else
        {
            els.Add(new WidgetFrameElement
            {
                Units = "px", Control = "button", Text = "使用",
                CommandId = CmdUsePrefix + (isIcon ? ThemePacks.KindIcons : ThemePacks.KindBackground) + ":" + pack.Id,
                X = rightEdge - btnW, Y = y + (RowH - btnH) / 2f, W = btnW, H = btnH,
            });
        }
    }

    /// <summary>读取主题包 zip 内的预览资源（按 路径 + 内容戳 + 资源 缓存，读取失败按空缓存避免每帧重试）。</summary>
    private byte[]? LoadPreview(PageThemePack pack)
    {
        string asset = (pack.PreviewAsset ?? "").Trim().TrimStart('/');
        if (asset.Length == 0 || string.IsNullOrWhiteSpace(pack.Path)) return null;
        string cacheKey = pack.Path + "|" + pack.Stamp + "|" + asset;
        lock (_previewGate)
        {
            if (_previewCache.TryGetValue(cacheKey, out var cached)) return cached;
        }
        byte[]? bytes = null;
        try
        {
            if (File.Exists(pack.Path))
            {
                using var zip = ZipFile.OpenRead(pack.Path);
                var entry = zip.GetEntry(asset) ?? zip.GetEntry(pack.PreviewAsset ?? "");
                if (entry != null)
                {
                    using var s = entry.Open();
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    bytes = ms.ToArray();
                }
            }
        }
        catch
        {
            bytes = null;
        }
        lock (_previewGate)
        {
            if (_previewCache.Count > 64) _previewCache.Clear();
            _previewCache[cacheKey] = bytes;
        }
        return bytes;
    }

    private static string BuildSubText(PageThemePack pack, bool isIcon)
    {
        string file = string.IsNullOrWhiteSpace(pack.File) ? Path.GetFileName(pack.Path) : pack.File;
        if (isIcon) return $"{file} · {pack.IconCount} 个图标";
        if (string.IsNullOrWhiteSpace(pack.Fit) && string.IsNullOrWhiteSpace(pack.Align)) return file;
        return $"{file} · {FitText(pack.Fit)} · {AlignText(pack.Align)} · {Math.Round(pack.Opacity * 100)}%";
    }

    private static string FitText(string? fit) => (fit ?? "").ToLowerInvariant() switch
    {
        "cover" => "填充",
        "contain" => "适应",
        "stretch" => "拉伸",
        "tile" => "平铺",
        _ => fit ?? "",
    };

    private static string AlignText(string? align) => (align ?? "").ToLowerInvariant() switch
    {
        "center" => "居中",
        "top-left" => "左上",
        "top" => "上中",
        "top-right" => "右上",
        "left" => "左中",
        "right" => "右中",
        "bottom-left" => "左下",
        "bottom" => "下中",
        "bottom-right" => "右下",
        _ => align ?? "",
    };

    /* ---------------- 视图状态与命令 ---------------- */

    protected override WidgetResult Handle(string command, string args)
    {
        switch (command)
        {
            // 滚动由宿主统一完成（内容一次性全量输出，宿主按 ScrollMode=content 平移）：滚轮 / 拖动只作为宿主输入。
            case PageCommands.Wheel:
            case PageCommands.Scroll:
                return Handled();
            case PageCommands.Key:
            {
                var a = ParseArgs(args);
                if (string.Equals((a.Key ?? "").Trim(), "f5", StringComparison.OrdinalIgnoreCase))
                {
                    EmitEffect(PageEffects.ThemeRescan);
                    return Handled();
                }
                return Ignored();
            }
            case PageCommands.Activate:
                // 页面切到前台 / 窗口重新激活：请求宿主重新扫描 theme/icons 与 theme/backgrounds。
                EmitEffect(PageEffects.ThemeRescan);
                return Handled();
        }

        if (command.StartsWith(CmdUsePrefix, StringComparison.Ordinal))
        {
            string rest = command[CmdUsePrefix.Length..];
            int sep = rest.IndexOf(':');
            if (sep <= 0) return Ignored();
            string kind = rest[..sep];
            string id = rest[(sep + 1)..];
            if (kind != ThemePacks.KindIcons && kind != ThemePacks.KindBackground) return Ignored();
            EmitEffect(PageEffects.ThemeSelect, kind + ":" + id);
            return Handled();
        }
        return Ignored();
    }
}
