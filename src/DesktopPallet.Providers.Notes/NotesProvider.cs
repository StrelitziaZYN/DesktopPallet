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
    private const int MaxLines = 200;
    private const int MaxLineChars = 200;

    private readonly string _notesDir;
    private readonly object _gate = new();
    private readonly List<string> _order = new();
    private string _activeId = "";
    private string _content = "";
    private string _contentStamp = "";
    private bool _listMode;

    public override string Kind => "native";

    public NotesProvider(ProviderRequest init)
        : base(ParseManifest(init), ParseInstance(init), null)
    {
        string scope = InstanceId.Length > 0
            ? ConfigPaths.SafeDirName(InstanceId)
            : ConfigPaths.SafeDirName(Descriptor.Id);
        _notesDir = Path.Combine(ConfigPaths.RootDirectory, "widget-data", scope, "notes");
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

    protected override bool HasMultiSource() => _order.Count > 1;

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
        int cols = Math.Max(1, _liveCols > 0 ? _liveCols : (_instance?.Columns ?? Descriptor.Columns));
        int rows = Math.Max(1, _liveRows > 0 ? _liveRows : (_instance?.Rows ?? Descriptor.Rows));
        string title = TitleOf(_content);
        frame.Title = title;
        frame.Status = $"{_order.IndexOf(_activeId) + 1}/{_order.Count} · Markdown 直接编辑";
        frame.Items.Clear();
        // 整个合并单元格 = 一个单一可编辑输入区：宿主只提供自绘文字与光标，
        // Markdown 格式与显示方式全部由本组件按通用格式段声明（标题放大加粗、行内粗体等），
        // 宿主不认识 Markdown 语义，也不拆分逐行元素。
        string text = _content.Replace("\r\n", "\n").Replace('\r', '\n');
        var item = new WidgetFrameItem
        {
            Text = title,
            SpanCols = cols,
            SpanRows = rows,
            CellAnchor = "topLeft",
            Elements = new List<WidgetFrameElement>
            {
                new WidgetFrameElement
                {
                    Text = text,
                    CommandId = "notes.edit",
                    Editable = true,
                    FontScale = 1.45,
                    LineHeightScale = 1.45,
                    Units = "cell",
                    X = 0f, Y = 0f, W = 1f, H = 1f,
                    CellAnchor = "topLeft",
                    EditableStyles = BuildEditableStyles(text),
                }
            },
        };
        frame.Items.Add(item);
        frame.EmptyText = "";
        return frame;
    }

    /// <summary>
    /// 由 Markdown 组件解析正文并生成宿主通用的格式段（字号比例/粗体）：
    /// # / ## / ### 标题行放大加粗、行内 **粗体** 加粗；保留原文以便无损直接编辑。
    /// </summary>
    private static List<WidgetEditableStyle>? BuildEditableStyles(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var styles = new List<WidgetEditableStyle>();
        int pos = 0;
        while (pos < text.Length)
        {
            int lineEnd = text.IndexOf('\n', pos);
            if (lineEnd < 0) lineEnd = text.Length;
            int lineLen = lineEnd - pos;
            int hashes = 0;
            while (hashes < lineLen && hashes < 3 && text[pos + hashes] == '#') hashes++;
            if (hashes > 0 && hashes < lineLen && text[pos + hashes] == ' ')
            {
                styles.Add(new WidgetEditableStyle
                {
                    Start = pos, Length = lineLen,
                    FontScale = 1.42 - hashes * 0.12, Bold = true,
                });
            }
            else
            {
                int scan = pos;
                while (scan < lineEnd - 1)
                {
                    if (text[scan] == '*' && text[scan + 1] == '*')
                    {
                        int close = text.IndexOf("**", scan + 2, StringComparison.Ordinal);
                        if (close > scan + 2 && close + 2 <= lineEnd)
                        {
                            styles.Add(new WidgetEditableStyle
                            {
                                Start = scan, Length = close + 2 - scan, Bold = true,
                            });
                            scan = close + 2;
                            continue;
                        }
                    }
                    scan++;
                }
            }
            pos = lineEnd + 1;
        }
        return styles.Count > 0 ? styles : null;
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
            if (id == "notes.edit")
            {
                // 宿主单一可编辑输入区回传完整 Markdown 原文：直接写入本地 .md 文件
                // 空文本同样要落盘：用户把便签删空时也必须持久化，否则失焦后旧内容会恢复
                string args = command?.Args ?? "";
                string text = args.Replace("\r\n", "\n").Replace('\r', '\n');
                if (text.Length > 40000) text = text[..40000];
                string path = NotePath(_activeId);
                try
                {
                    File.WriteAllText(path, text, new UTF8Encoding(false));
                    _content = text;
                    _contentStamp = StampOf(path);
                }
                catch (Exception ex) { EmitLog("notes-write-fail: " + ex.Message); }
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
