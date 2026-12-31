using System.Globalization;
using System.Text;
using System.Text.Json;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderProtocol;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.Providers.Notes;

/// <summary>
/// 便签插件自带 provider：每条便签是一个本地 Markdown 文件（widget-data/&lt;instanceId&gt;/notes/&lt;id&gt;.md），
/// 顺序与当前便签存实例存储；宿主只渲染通用文本条目与外延区按钮。
/// 左下设置按钮进入「所有便签」列表（纯文本行，无列表框），点击行切换便签，左上返回。
/// </summary>
internal sealed class NotesProvider : DeclarativeFrameEngine, IWidgetProvider, IProviderEvents
{
    private const string KeyOrder = "notes.order";
    private const string KeyActive = "notes.active";
    private const string KeyFontScale = "notes.fontScale";
    private const double DefaultFontScale = 1.15;
    private const double FontScaleMin = 0.8;
    private const double FontScaleMax = 1.8;
    private const int MaxLines = 200;
    private const int MaxLineChars = 200;

    private readonly string _notesDir;
    private readonly object _gate = new();
    private readonly List<string> _order = new();
    private string _activeId = "";
    private string _content = "";
    private string _contentStamp = "";
    private bool _listMode;
    // 预览字号倍率：持久化在实例级 store（每实例隔离），随帧下发给宿主作为浮动条初值。
    private double _fontScale = DefaultFontScale;

    public override string Kind => "native";

    public NotesProvider(ProviderRequest init)
        : base(ParseManifest(init), ParseInstance(init), null)
    {
        string scope = InstanceId.Length > 0
            ? ConfigPaths.SafeDirName(InstanceId)
            : ConfigPaths.SafeDirName(Descriptor.Id);
        _notesDir = Path.Combine(ConfigPaths.WidgetDataDirectory, scope, "notes");
        _fontScale = ReadFontScale();
        EmitLog($"provider started: {Descriptor.Id} instance={InstanceId} dir={_notesDir}");
        EnsureLoaded();
    }

    private static WidgetPackageManifest ParseManifest(ProviderRequest init)
        => JsonSerializer.Deserialize(init.Manifest, PackageJsonContext.Default.WidgetPackageManifest)
           ?? throw new InvalidOperationException("invalid manifest");

    private static WidgetInstanceConfig? ParseInstance(ProviderRequest init)
        => string.IsNullOrWhiteSpace(init.Instance)
            ? null : JsonSerializer.Deserialize(init.Instance, SdkJsonContext.Default.WidgetInstanceConfig);

    private string NotePath(string id) => Path.Combine(_notesDir, ConfigPaths.SafeDirName(id) + ".md");

    /// <summary>从实例级 store 读取持久化的预览字号倍率；缺省/非法时回落到默认基准。</summary>
    private double ReadFontScale()
    {
        string raw = _store.GetString(KeyFontScale, "");
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
            ? Math.Clamp(v, FontScaleMin, FontScaleMax)
            : DefaultFontScale;
    }

    private static string StampOf(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
        }
        catch { return ""; }
    }

    private void EnsureLoaded()
    {
        try { Directory.CreateDirectory(_notesDir); } catch (Exception ex) { EmitLog("notes-dir-fail: " + ex.Message); }
        _order.Clear();
        foreach (var id in _store.GetStringList(KeyOrder))
            if (id.Length > 0 && File.Exists(NotePath(id)) && !_order.Contains(id)) _order.Add(id);
        if (_order.Count == 0 && Directory.Exists(_notesDir))
        {
            foreach (var f in Directory.EnumerateFiles(_notesDir, "*.md"))
            {
                string id = Path.GetFileNameWithoutExtension(f);
                if (id.Length > 0 && !_order.Contains(id)) _order.Add(id);
            }
            _order.Sort(StringComparer.Ordinal);
        }
        if (_order.Count == 0) CreateNote("默认便签", false);
        _activeId = _store.GetString(KeyActive, "");
        if (!_order.Contains(_activeId)) _activeId = _order[0];
        SaveState();
        LoadActiveContent(force: true);
    }

    private void SaveState()
    {
        _store.SetStringList(KeyOrder, _order);
        _store.SetString(KeyActive, _activeId);
    }

    private void LoadActiveContent(bool force)
    {
        string path = NotePath(_activeId);
        string stamp = StampOf(path);
        if (!force && stamp == _contentStamp) return;
        _contentStamp = stamp;
        try { _content = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : ""; }
        catch (Exception ex) { _content = ""; EmitLog("notes-read-fail: " + ex.Message); }
    }

    private string CreateNote(string initialText, bool save = true)
    {
        string id = "n" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString("x", System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            Directory.CreateDirectory(_notesDir);
            File.WriteAllText(NotePath(id), initialText, new UTF8Encoding(false));
        }
        catch (Exception ex) { EmitLog("notes-create-fail: " + ex.Message); }
        _order.Add(id);
        _activeId = id;
        if (save) SaveState();
        return id;
    }

    private static string TitleOf(string markdown)
    {
        foreach (var raw in markdown.Split('\n'))
        {
            string line = raw.Trim().TrimStart('#').Trim();
            if (line.Length > 0) return line.Length > 32 ? line[..32] + "…" : line;
        }
        return "未命名便签";
    }

    private static string SummaryOf(string markdown)
    {
        bool skippedTitle = false;
        foreach (var raw in markdown.Split('\n'))
        {
            string line = raw.Trim().TrimStart('#').Trim();
            if (line.Length == 0) continue;
            if (!skippedTitle) { skippedTitle = true; continue; }
            return line.Length > 60 ? line[..60] + "…" : line;
        }
        return "";
    }

    public override void OnTick()
    {
        lock (_gate)
        {
            EnsureLoaded();
        }
    }

    public override WidgetFrame GetFrame()
    {
        lock (_gate)
        {
            return _listMode ? BuildListFrame() : base.GetFrame();
        }
    }

    protected override WidgetFrame BuildFrame()
    {
        EnsureLoaded();
        LoadActiveContent(force: false);
        var frame = base.BuildFrame();
        // 左右切便签槽位仅在多便签时下发（静态槽位声明在 manifest.ui.slots）。
        if (_order.Count <= 1) frame.Slots.RemoveAll(s => s.Slot is "left" or "right");
        int cols = Math.Max(1, _liveCols > 0 ? _liveCols : (_instance?.Columns ?? Descriptor.Columns));
        int rows = Math.Max(1, _liveRows > 0 ? _liveRows : (_instance?.Rows ?? Descriptor.Rows));
        string title = TitleOf(_content);
        frame.Title = title;
        frame.Status = $"{_order.IndexOf(_activeId) + 1}/{_order.Count} · 只读预览";
        frame.Items.Clear();
        // 整个合并单元格 = 单一只读预览区：标准解析由 ProviderSdk 共享组件完成，
        // 本组件只把解析结果映射为框架中立的通用显示原语（Block/Level/TextStyles），
        // 宿主按原语做通用绘制、不认识 Markdown 语义，也不创建任何原生编辑控件。
        // 预览内容不参与交互、不画悬停反馈、不触发进入编辑器；仅标题栏 titleCommand 是唯一打开路径。
        // 字号倍率：本组件持久化到实例级 store，随帧下发给宿主作为浮动条初值；宿主拖动后回传命令落盘。
        frame.FontScale = new WidgetFontScaleSpec
        {
            Value = _fontScale,
            Default = DefaultFontScale,
            Min = FontScaleMin,
            Max = FontScaleMax,
            CommandId = "notes.fontScale",
            Icon = "Aa",
            Tooltip = Manifest.Text("notes.fontSize", "字号"),
            Label = Manifest.Text("notes.fontSize", "字号"),
        };
        string text = _content.Replace("\r\n", "\n").Replace('\r', '\n');
        // 单个整区 item 承载全部 md 块：内容在功能区内按自身排版定位与滚动，
        // 宿主把外延滚动条映射到同一内容偏移。
        var item = new WidgetFrameItem
        {
            Text = title,
            SpanCols = cols,
            SpanRows = rows,
            CellAnchor = "topLeft",
            Elements = new List<WidgetFrameElement>(),
        };
        var blocks = MarkdownParser.Parse(text);
        double contentHeight = 0;
        foreach (var block in blocks)
        {
            var el = new WidgetFrameElement
            {
                Text = block.Text,
                Block = block.Kind,
                Level = block.Level,
                FontScale = block.FontScale,
                ListRowHeight = block.RowHeight,
                CellAnchor = "centerLeft",
            };
            if (block.Spans.Count > 0)
            {
                el.TextStyles = new List<WidgetTextStyle>(block.Spans.Count);
                foreach (var sp in block.Spans)
                    el.TextStyles.Add(new WidgetTextStyle
                    {
                        Start = sp.Start,
                        Length = sp.Length,
                        FontScale = sp.FontScale,
                        Bold = sp.Bold,
                        Italic = sp.Italic,
                        Code = sp.Code,
                        Strike = sp.Strike,
                    });
            }
            item.Elements.Add(el);
            // 预估内容总高（逻辑像素基准：行高倍数 × 12），宿主用 ContentHeight 映射滚动范围
            contentHeight += block.RowHeight * 12.0;
        }
        frame.Items.Add(item);
        frame.ScrollMode = "content";
        frame.ContentHeight = contentHeight;
        frame.EmptyText = "";
        return frame;
    }

    /// <summary>左下设置按钮进入的「所有便签」列表：纯文本行 + 左上返回，无列表框。</summary>
    private WidgetFrame BuildListFrame()
    {
        EnsureLoaded();
        int cols = Math.Max(1, _liveCols > 0 ? _liveCols : (_instance?.Columns ?? Descriptor.Columns));
        int rows = Math.Max(1, _liveRows > 0 ? _liveRows : (_instance?.Rows ?? Descriptor.Rows));
        var frame = new WidgetFrame
        {
            Title = Manifest.Text("notes.allTitle", "所有便签"),
            Icon = "folder",
            Status = Manifest.Text("notes.listStatus", "{count} 条便签 · 点击切换",
                ("count", _order.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))),
            ShowSettingsButton = true,
        };
        frame.Slots.Add(new WidgetFrameSlot
        {
            Slot = "topLeft", Icon = "back", CommandId = "back",
            Tooltip = Manifest.Text("settings.back", "返回"),
        });
        // 清单控件：本组件只声明占用整个工作区的单元格（SpanCols=cols、SpanRows=rows），
        // 每条便签声明固定高度 ListRowHeight=2（即 2×字号 X，X = 12 × FontScale 1.45 = 17.4 逻辑像素），
        // 宿主按声明顺序从工作区顶部起紧挨自动排列，文本在 2X 行内垂直居中，不依赖宿主格坐标。
        int maxRows = Math.Min(MaxLines, Math.Max(1, rows * 4));
        var item = new WidgetFrameItem
        {
            Text = frame.Title,
            SpanCols = cols,
            SpanRows = rows,
            CellAnchor = "topLeft",
            Elements = new List<WidgetFrameElement>(),
        };
        for (int i = 0; i < _order.Count && i < maxRows; i++)
        {
            string id = _order[i];
            string md;
            try { md = File.Exists(NotePath(id)) ? File.ReadAllText(NotePath(id), Encoding.UTF8) : ""; }
            catch { md = ""; }
            string title = TitleOf(md);
            string summary = SummaryOf(md);
            string line = (i + 1) + ". " + title + (summary.Length > 0 ? "  " + summary : "");
            if (line.Length > MaxLineChars) line = line[..MaxLineChars] + "…";
            item.Elements.Add(new WidgetFrameElement
            {
                Text = line,
                CommandId = "notes.open:" + id,
                FontScale = 1.45,
                ListRowHeight = 2.0,
                CellAnchor = "centerLeft",
            });
        }
        frame.Items.Add(item);
        return frame;
    }

    public override WidgetResult Invoke(WidgetCommand command)
    {
        string id = command?.Id ?? "";
        lock (_gate)
        {
            EnsureLoaded();
            if (id == "settings") { _listMode = true; return new WidgetResult { Handled = true }; }
            if (id == "back") { _listMode = false; return new WidgetResult { Handled = true }; }
            if (id == "notes.add")
            {
                string n = (_order.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                CreateNote($"# 便签 {n}\n\n", true);
                _listMode = false;
                EmitLog($"notes-add: active={_activeId} total={_order.Count}");
                return new WidgetResult { Handled = true };
            }
            if (id == "notes.delete")
            {
                int idx = _order.IndexOf(_activeId);
                if (idx >= 0)
                {
                    try { if (File.Exists(NotePath(_activeId))) File.Delete(NotePath(_activeId)); }
                    catch (Exception ex) { EmitLog("notes-delete-fail: " + ex.Message); }
                    _order.RemoveAt(idx);
                }
                if (_order.Count == 0) CreateNote("# 便签 1\n\n", false);
                _activeId = _order[Math.Clamp(idx, 0, _order.Count - 1)];
                SaveState();
                LoadActiveContent(force: true);
                EmitLog($"notes-delete: active={_activeId} total={_order.Count}");
                return new WidgetResult { Handled = true };
            }
            if (id == "notes.prev" || id == "notes.next")
            {
                int idx = _order.IndexOf(_activeId);
                int delta = id == "notes.prev" ? -1 : 1;
                _activeId = _order[(idx + delta + _order.Count) % _order.Count];
                SaveState();
                LoadActiveContent(force: true);
                return new WidgetResult { Handled = true };
            }
            if (id == "notes.fontScale")
            {
                // 宿主浮动条拖动稳定后回传新倍率：持久化到实例级 store，下一帧据此更新预览。
                string raw = command?.Args ?? "";
                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                {
                    _fontScale = Math.Clamp(v, FontScaleMin, FontScaleMax);
                    _store.SetString(KeyFontScale, _fontScale.ToString("0.###", CultureInfo.InvariantCulture));
                    EmitLog($"notes-font-scale: {_fontScale:0.###}");
                }
                return new WidgetResult { Handled = true };
            }
            if (id == "notes.openExternal")
            {
                // 只预览 + 外部编辑器：由 Windows 系统默认关联决定打开 .md 的程序，不指定编辑器。
                // 仅标题栏 ui.titleCommand 触发此命令；正文只读预览不参与交互。
                string path = NotePath(_activeId);
                try
                {
                    if (!File.Exists(path)) File.WriteAllText(path, "", new UTF8Encoding(false));
                }
                catch (Exception ex) { EmitLog("notes-ensure-fail: " + ex.Message); }
                EmitEffect(new ProviderEffect { Type = "shell.open", Ref = path });
                return new WidgetResult { Handled = true };
            }
            if (id.StartsWith("notes.open:", StringComparison.Ordinal))
            {
                string target = id.Substring("notes.open:".Length).Trim();
                if (_order.Contains(target))
                {
                    _activeId = target;
                    SaveState();
                    LoadActiveContent(force: true);
                }
                _listMode = false;
                return new WidgetResult { Handled = true };
            }
        }
        return base.Invoke(command ?? new WidgetCommand());
    }
}
