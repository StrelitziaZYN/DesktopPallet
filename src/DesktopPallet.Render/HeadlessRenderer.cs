using System.Text;
using System.Text.Json;
using DesktopPallet.Core;
using DesktopPallet.Core.Widgets;
using DesktopPallet.Host.Framework;
using DesktopPallet.ProviderSdk;

namespace DesktopPallet.Render;

/// <summary>无头渲染请求（dp render 的参数投影）。</summary>
public sealed class RenderRequest
{
    /// <summary>manifest.json 路径、组件目录或 .zip 包。</summary>
    public string SourcePath { get; set; } = "";
    /// <summary>视口列数（缺省取 manifest.columns）。</summary>
    public int? Columns { get; set; }
    /// <summary>视口行数（缺省取 manifest.rows）。</summary>
    public int? Rows { get; set; }
    /// <summary>主题：light | dark（同时作为 provider 的 Theme 上下文）。</summary>
    public string Theme { get; set; } = "light";
    /// <summary>缩放系数（1 = 96 DPI 基准）。</summary>
    public double Scale { get; set; } = 1.0;
    /// <summary>离线夹具 JSON 文件；空 = offline（空夹具）。</summary>
    public string? FixturePath { get; set; }
    /// <summary>live 模式：不设夹具，读取真实系统数据（不保证可复现）；与 FixturePath 互斥。</summary>
    public bool Live { get; set; }
    /// <summary>实例配置 JSON（WidgetInstanceConfig 形状，camelCase）。</summary>
    public string? InstanceConfigJson { get; set; }
    /// <summary>显式指定 provider-host.exe（缺省按部署目录 / 仓库构建产物自动探测）。</summary>
    public string? ProviderHostPath { get; set; }
    /// <summary>固定时钟（ISO 8601）：空 = offline 模式下取 DefaultNowIso，live 模式下用真实时间。</summary>
    public string? Now { get; set; }
    /// <summary>指定配置 home（缺省使用临时隔离 home 并在结束后清理）。</summary>
    public string? HomeDirectory { get; set; }
    /// <summary>诊断日志回调（provider 日志、解析信息）。</summary>
    public Action<string>? Log { get; set; }
}

/// <summary>参数级错误（对应 CLI002 / 退出码 2）。</summary>
public sealed class RenderArgumentException : Exception
{
    public RenderArgumentException(string message) : base(message) { }
}

/// <summary>manifest 校验失败（携带结构化 LintIssue，对应退出码 1）。</summary>
public sealed class RenderValidationException : Exception
{
    public IReadOnlyList<LintIssue> Issues { get; }

    public RenderValidationException(IReadOnlyList<LintIssue> issues)
        : base(issues.Count > 0 ? $"{issues[0].Code}: {issues[0].Message}" : "manifest validation failed")
    {
        Issues = issues;
    }
}

/// <summary>渲染/载体环境错误（Code = CLI004 环境错误 / CLI005 无头渲染失败）。</summary>
public sealed class HeadlessRenderException : Exception
{
    public string Code { get; }

    public HeadlessRenderException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }
}

/// <summary>
/// 无头取帧核心（D1-04）：manifest → 载体（declarative 进程内 / module 经 provider-host / native 自带 provider.exe）
/// → WidgetFrame → HeadlessLayout → RenderDisplayList → RenderDocument。
/// 不创建宿主窗口、不接触桌面；不改变宿主行为。
/// 确定性：临时隔离 home + 离线夹具（默认空夹具）+ 固定度量/主题/实例 id；输出文档不含时间戳、本机路径。
/// </summary>
public static class HeadlessRenderer
{
    public const string DefaultInstanceId = "preview";
    /// <summary>无头渲染的默认固定时钟（周五 12:00 +08:00；仅影响接入 PreviewClock 的 provider 的日期/时间文案）。</summary>
    public const string DefaultNowIso = "2026-01-02T12:00:00+08:00";
    public const double MinScale = 0.5;
    public const double MaxScale = 4.0;

    // 与宿主 MetricsResolver 的 96 DPI 中等图标基线同源：iconLogical=48、spacingX=48+27、spacingY=48+50。
    private const int BaseIconLogical = 48;
    private const int BaseSpacingX = 75;
    private const int BaseSpacingY = 98;

    public static RenderDocument Render(RenderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.SourcePath))
            throw new RenderArgumentException("缺少 manifest 路径");
        if (request.Live && !string.IsNullOrWhiteSpace(request.FixturePath))
            throw new RenderArgumentException("--live 与 --fixture 不能同时使用");
        if (double.IsNaN(request.Scale) || double.IsInfinity(request.Scale)
            || request.Scale < MinScale || request.Scale > MaxScale)
            throw new RenderArgumentException($"--scale 超出范围 [{MinScale}, {MaxScale}]");
        string theme = NormalizeTheme(request.Theme);

        // 1) 规范校验（与 dp lint 同一入口，错误码一致）
        string source = request.SourcePath;
        var lintIssues = WidgetSpecLinter.LintPathIssues(source, out _);
        if (lintIssues.Count > 0) throw new RenderValidationException(lintIssues);

        var (manifest, packageDir) = LoadManifest(source);
        if (manifest.Name.Length == 0) manifest.Name = manifest.Id;

        // 2) 载体解析
        string providerKind = NormalizeProviderKind(manifest.Provider);
        if (providerKind == "script")
            throw new HeadlessRenderException("CLI005", $"provider 'script' 未启用（{manifest.Id}）");
        if (providerKind != "declarative" && providerKind != "module" && providerKind != "native")
            throw new HeadlessRenderException("CLI005", $"未知 provider 载体 '{manifest.Provider?.Kind}'");
        string carrier = providerKind;

        // 3) 视口与实例配置
        int columns = request.Columns ?? manifest.Columns;
        int rows = request.Rows ?? manifest.Rows;
        if (columns < 1 || columns > 12) throw new RenderArgumentException($"columns 超出 [1, 12]：{columns}");
        if (rows < 1 || rows > 16) throw new RenderArgumentException($"rows 超出 [1, 16]：{rows}");
        var viewport = ComputeViewport(columns, rows, theme, request.Scale);
        var instance = BuildInstance(request.InstanceConfigJson, manifest, columns, rows);

        // 4) 夹具与隔离 home
        string fixtureMode;
        string? fixtureFile = null;
        if (request.Live)
        {
            fixtureMode = "live";
        }
        else if (!string.IsNullOrWhiteSpace(request.FixturePath))
        {
            fixtureMode = "fixture";
            fixtureFile = Path.GetFullPath(request.FixturePath);
            if (!File.Exists(fixtureFile))
                throw new HeadlessRenderException("CLI004", "夹具文件不存在：" + request.FixturePath);
            ValidateFixtureJson(fixtureFile);
        }
        else
        {
            fixtureMode = "offline";
        }

        bool ownHome = string.IsNullOrWhiteSpace(request.HomeDirectory);
        string home = ownHome
            ? Path.Combine(Path.GetTempPath(), "dp-render-" + Guid.NewGuid().ToString("N"))
            : Path.GetFullPath(request.HomeDirectory!);
        // 固定时钟（D1-05）：offline / fixture 缺省取 DefaultNowIso；--live 未显式 --now 时用真实时间。
        string? clockEnv = !string.IsNullOrWhiteSpace(request.Now)
            ? NormalizeNow(request.Now)
            : request.Live ? null : DefaultNowIso;
        string? previousClock = null;
        string? previousOverride = null;
        try
        {
            previousClock = Environment.GetEnvironmentVariable(PreviewClock.EnvVar);
            Environment.SetEnvironmentVariable(PreviewClock.EnvVar, clockEnv ?? "");
            PreviewClock.Reset();
            Directory.CreateDirectory(Path.Combine(home, "widget", "providers"));
            Directory.CreateDirectory(Path.Combine(home, "config", "widgets"));
            Directory.CreateDirectory(Path.Combine(home, "config", "widget-data"));
            Directory.CreateDirectory(Path.Combine(home, "config", "widget-cache"));

            string fixtureEnv;
            if (fixtureMode == "live")
            {
                fixtureEnv = "";
            }
            else if (fixtureMode == "fixture")
            {
                fixtureEnv = fixtureFile!;
            }
            else
            {
                string offline = Path.Combine(home, "fixture-offline.json");
                File.WriteAllText(offline, "{}", new UTF8Encoding(false));
                fixtureEnv = offline;
            }

            ConfigPaths.OverrideRootDirectory(home);
            previousOverride = "";
            request.Log?.Invoke($"render source={manifest.Id} carrier={carrier} grid={columns}x{rows} theme={theme} scale={viewport.Scale} mode={fixtureMode} now={(clockEnv ?? "live")}");

            // 5) 取帧
            WidgetFrame frame = carrier switch
            {
                "declarative" => RenderDeclarative(manifest, instance, columns, rows, theme, viewport, request.Log),
                "module" => RenderExternal(manifest, instance, columns, rows, theme, viewport, packageDir, request, home, fixtureEnv, clockEnv, request.Log),
                _ => RenderExternal(manifest, instance, columns, rows, theme, viewport, packageDir, request, home, fixtureEnv, clockEnv, request.Log),
            };

            // 6) 布局投影 + 文档装配
            var dl = HeadlessLayout.Build(frame, viewport);
            var doc = new RenderDocument
            {
                Generator = "dp render",
                Manifest = new RenderManifestInfo
                {
                    Id = manifest.Id,
                    Name = manifest.Name,
                    Version = manifest.Version,
                    Kind = manifest.Kind,
                    Carrier = carrier,
                    ProviderKind = providerKind,
                    ProviderFile = manifest.Provider?.File ?? "",
                },
                Viewport = viewport,
                FixtureMode = fixtureMode,
                Frame = frame,
                DisplayList = dl,
            };
            return doc;
        }
        finally
        {
            ConfigPaths.OverrideRootDirectory(previousOverride);
            if (previousClock != null || clockEnv != null)
            {
                Environment.SetEnvironmentVariable(PreviewClock.EnvVar, previousClock);
                PreviewClock.Reset();
            }
            if (ownHome)
            {
                try { if (Directory.Exists(home)) Directory.Delete(home, recursive: true); }
                catch (Exception ex)
                {
                    // 临时目录清理失败不影响结果（例如 provider 子进程尚未完全退出仍持有句柄），--verbose 可见原因
                    request.Log?.Invoke($"cleanup temp home failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
    }

    /// <summary>按 96 DPI 基准与缩放系数计算固定视口（与宿主 DesktopMetrics / WidgetGeometry 同源）。</summary>
    public static RenderViewport ComputeViewport(int columns, int rows, string theme, double scale)
    {
        double s = Math.Max(MinScale, Math.Min(MaxScale, scale));
        int cellW = (int)Math.Round(BaseSpacingX * s, MidpointRounding.AwayFromZero);
        int cellH = (int)Math.Round(BaseSpacingY * s, MidpointRounding.AwayFromZero);
        int iconSize = (int)Math.Round(BaseIconLogical * s, MidpointRounding.AwayFromZero);
        var metrics = new DesktopMetrics(BaseIconLogical, cellW, cellH, "headless");
        return new RenderViewport
        {
            Columns = columns,
            Rows = rows,
            Theme = theme,
            Scale = scale,
            DpiScale = scale,
            CellWidth = cellW,
            CellHeight = cellH,
            IconSize = iconSize,
            ExtX = WidgetGeometry.ExtX(metrics),
            ExtY = WidgetGeometry.ExtY(metrics),
            Width = WidgetGeometry.PanelWidth(metrics, columns),
            Height = WidgetGeometry.PanelHeight(metrics, rows),
        };
    }

    /// <summary>
    /// 定位共享底座 provider-host.exe（module 载体）：显式指定 → DESKTOPPALLET_HOME → 程序目录部署布局 →
    /// 仓库构建产物（<c>src/DesktopPallet.ProviderHost/bin/**/provider-host.exe</c>）。找不到时抛 CLI004。
    /// </summary>
    public static string ResolveProviderHost(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            string full = Path.GetFullPath(explicitPath);
            if (!File.Exists(full))
                throw new HeadlessRenderException("CLI004", "指定的 provider-host.exe 不存在：" + explicitPath);
            return full;
        }

        string cliDir = AppContext.BaseDirectory;
        var candidates = new List<string>();
        string? envHome = Environment.GetEnvironmentVariable(ConfigPaths.HomeEnvVar);
        if (!string.IsNullOrWhiteSpace(envHome))
            candidates.Add(Path.Combine(envHome, "widget", "providers", "provider-host.exe"));
        candidates.Add(Path.Combine(cliDir, "widget", "providers", "provider-host.exe"));
        candidates.Add(Path.Combine(cliDir, "provider-host.exe"));
        foreach (var c in candidates)
            if (File.Exists(c)) return Path.GetFullPath(c);

        try
        {
            var dir = new DirectoryInfo(cliDir);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "DesktopPallet.sln")))
                {
                    string hostBin = Path.Combine(dir.FullName, "src", "DesktopPallet.ProviderHost", "bin");
                    if (Directory.Exists(hostBin))
                    {
                        var found = Directory.EnumerateFiles(hostBin, "provider-host.exe", SearchOption.AllDirectories)
                            .Where(p => !p.Replace('\\', '/').Contains("/obj/", StringComparison.OrdinalIgnoreCase))
                            .OrderByDescending(File.GetLastWriteTimeUtc)
                            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        foreach (var f in found)
                            if (File.Exists(f)) return Path.GetFullPath(f);
                    }
                    break;
                }
                dir = dir.Parent;
            }
        }
        catch
        {
            // 探测失败时落到统一错误提示
        }

        throw new HeadlessRenderException("CLI004",
            "未找到 provider-host.exe：请先构建/部署共享底座，或用 --provider-host <path> 指定");
    }

    // ---------------- 内部实现 ----------------

    private static string NormalizeTheme(string? theme)
    {
        string t = (theme ?? "").Trim().ToLowerInvariant();
        if (t.Length == 0) return "light";
        if (t == "light" || t == "dark") return t;
        throw new RenderArgumentException($"未知主题 '{theme}'（允许：light / dark）");
    }

    /// <summary>解析 --now（ISO 8601，如 2026-01-02T12:00:00+08:00 或 2026-01-02）为规范化的环境变量值。</summary>
    public static string NormalizeNow(string now)
    {
        if (string.IsNullOrWhiteSpace(now))
            throw new RenderArgumentException("--now 不能为空");
        if (!DateTimeOffset.TryParse(now.Trim(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeLocal, out var value))
            throw new RenderArgumentException($"--now 不是合法的 ISO 8601 时间：{now}");
        return value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string NormalizeProviderKind(WidgetProviderSpec? spec)
    {
        string kind = (spec?.Kind ?? "").Trim().ToLowerInvariant();
        return kind.Length == 0 ? "declarative" : kind;
    }

    private static (WidgetPackageManifest Manifest, string? PackageDir) LoadManifest(string source)
    {
        string full = Path.GetFullPath(source);
        try
        {
            if (Directory.Exists(full))
            {
                string manifestPath = Path.Combine(full, "manifest.json");
                var m = JsonSerializer.Deserialize(File.ReadAllText(manifestPath, Encoding.UTF8),
                    PackageJsonContext.Default.WidgetPackageManifest)
                    ?? throw new HeadlessRenderException("CLI005", "manifest.json 无法解析：" + manifestPath);
                return (m, full);
            }
            if (string.Equals(Path.GetExtension(full), ".zip", StringComparison.OrdinalIgnoreCase))
            {
                var contents = WidgetPackageReader.Read(full);
                var m = contents.Manifest;
                if (string.IsNullOrWhiteSpace(m.Id)) m.Id = Path.GetFileNameWithoutExtension(full);
                if (string.IsNullOrWhiteSpace(m.Name)) m.Name = m.Id;
                return (m, null);
            }
            else
            {
                var m = JsonSerializer.Deserialize(File.ReadAllText(full, Encoding.UTF8),
                    PackageJsonContext.Default.WidgetPackageManifest)
                    ?? throw new HeadlessRenderException("CLI005", "manifest.json 无法解析：" + full);
                return (m, Path.GetDirectoryName(full) ?? "");
            }
        }
        catch (HeadlessRenderException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            throw new HeadlessRenderException("CLI005", "读取 manifest 失败：" + ex.Message, ex);
        }
    }

    private static void ValidateFixtureJson(string path)
    {
        try
        {
            using var _ = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new HeadlessRenderException("CLI004", "夹具文件无法解析：" + ex.Message, ex);
        }
    }

    private static WidgetInstanceConfig BuildInstance(string? instanceJson, WidgetPackageManifest manifest,
        int columns, int rows)
    {
        WidgetInstanceConfig instance;
        if (string.IsNullOrWhiteSpace(instanceJson))
        {
            instance = new WidgetInstanceConfig();
        }
        else
        {
            try
            {
                instance = JsonSerializer.Deserialize(instanceJson, SdkJsonContext.Default.WidgetInstanceConfig)
                    ?? throw new RenderArgumentException("--instance-config 不能为空对象");
            }
            catch (JsonException ex)
            {
                throw new RenderArgumentException("--instance-config 不是合法的实例配置 JSON：" + ex.Message);
            }
        }
        if (string.IsNullOrWhiteSpace(instance.InstanceId)) instance.InstanceId = DefaultInstanceId;
        if (string.IsNullOrWhiteSpace(instance.DisplayName)) instance.DisplayName = manifest.Name;
        instance.Columns = columns;
        instance.Rows = rows;
        return instance;
    }

    private static WidgetFrame RenderDeclarative(WidgetPackageManifest manifest, WidgetInstanceConfig instance,
        int columns, int rows, string theme, RenderViewport viewport, Action<string>? log)
    {
        using var engine = new DeclarativeFrameEngine(manifest, instance, log);
        engine.SetGridSize(columns, rows);
        return engine.GetFrame(new ProviderContext
        {
            InstanceId = instance.InstanceId,
            Columns = columns,
            Rows = rows,
            DpiScale = viewport.DpiScale,
            Theme = theme,
            ConfigJson = "",
        });
    }

    private static WidgetFrame RenderExternal(WidgetPackageManifest manifest, WidgetInstanceConfig instance,
        int columns, int rows, string theme, RenderViewport viewport, string? packageDir,
        RenderRequest request, string home, string fixtureEnv, string? clockEnv, Action<string>? log)
    {
        string providerKind = NormalizeProviderKind(manifest.Provider);
        string exePath;
        string moduleId;
        string tier;
        if (providerKind == "module")
        {
            exePath = ResolveProviderHost(request.ProviderHostPath);
            moduleId = manifest.Id;
            tier = "module-provider";
        }
        else
        {
            if (packageDir == null)
                throw new HeadlessRenderException("CLI005", "native 载体暂不支持 .zip 源，请传入解压后的组件目录");
            string rel = (manifest.Provider?.File ?? "").Replace('\\', '/').TrimStart('/');
            if (rel.Length == 0 || rel.Contains("..", StringComparison.Ordinal))
                throw new HeadlessRenderException("CLI005", "manifest.provider.file 非法：" + (manifest.Provider?.File ?? ""));
            exePath = Path.GetFullPath(Path.Combine(packageDir, rel.Replace('/', Path.DirectorySeparatorChar)));
            string root = Path.GetFullPath(packageDir) + Path.DirectorySeparatorChar;
            if (!exePath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new HeadlessRenderException("CLI005", "manifest.provider.file 越出组件目录：" + rel);
            if (!File.Exists(exePath))
                throw new HeadlessRenderException("CLI004", "native provider 可执行文件不存在：" + rel + "（请先构建/打包插件）");
            moduleId = "";
            tier = "native-provider";
        }

        string manifestJson = JsonSerializer.Serialize(manifest, PackageJsonContext.Default.WidgetPackageManifest);
        string instanceJson = JsonSerializer.Serialize(instance, SdkJsonContext.Default.WidgetInstanceConfig);
        var options = new ProviderLaunchOptions
        {
            ExePath = exePath,
            ModuleId = moduleId,
            Version = manifest.Version,
            IsolationTier = tier,
            DpiScale = viewport.DpiScale,
            Theme = theme,
            Environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [ConfigPaths.HomeEnvVar] = home,
                [PreviewFixture.EnvVar] = fixtureEnv,
                [PreviewClock.EnvVar] = clockEnv ?? "",
                // 源码构建的 provider-host 为框架依赖产物（net8.0-windows），在更高版本运行时上需前滚。
                ["DOTNET_ROLL_FORWARD"] = "Major",
            },
        };
        using var client = ProviderProcessClient.Start(options, manifestJson, instanceJson, log);
        return client.GetFrame(new ProviderContext
        {
            InstanceId = instance.InstanceId,
            Columns = columns,
            Rows = rows,
            DpiScale = viewport.DpiScale,
            Theme = theme,
            ConfigJson = "",
        });
    }
}
