using System.Text.Json.Serialization;

namespace DesktopPallet.Core;

/// <summary>已转换文件夹的承载形态：桌面小组件，或收进托盘的入口。</summary>
public enum WidgetForm
{
    DesktopWidget = 0,
    TrayEntry = 1,
}

/// <summary>一个被转换的桌面文件夹。配置只保存引用（路径），不移动、不修改源文件夹。</summary>
public sealed class WidgetConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>组件类型："folder" = 内置文件夹托盘；其它值 = 外部组件 descriptor.Kind。</summary>
    public string Kind { get; set; } = "folder";

    /// <summary>外部组件 Id（descriptor.Id）；folder 托盘为空。由 widgets/ 下已加载组件解析。</summary>
    public string WidgetId { get; set; } = "";

    public string FolderPath { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public WidgetForm Form { get; set; } = WidgetForm.DesktopWidget;

    /// <summary>列数（整格步进）。</summary>
    public int Columns { get; set; } = WidgetLimits.DefaultColumns;

    /// <summary>行数（整格步进，仅桌面小组件使用）。</summary>
    public int Rows { get; set; } = WidgetLimits.DefaultRows;

    /// <summary>小组件左上角位置（物理像素，按主显示器坐标记录；后续按显示器工作区归一化）。</summary>
    public int X { get; set; } = 80;
    public int Y { get; set; } = 80;

    /// <summary>桌面小组件是否在桌面层显示；收进托盘入口时为 false。</summary>
    public bool Visible { get; set; } = true;

    /// <summary>托盘背景不透明度（0.2–1.0，默认 0.80）；数值越小越透明。</summary>
    public double BackgroundOpacity { get; set; } = WidgetLimits.DefaultBackgroundOpacity;

    public bool IsTray => Form == WidgetForm.TrayEntry;

    /// <summary>是否内置文件夹托盘（老配置缺省 Kind 时视为 folder，保持兼容）。</summary>
    public bool IsFolder => string.IsNullOrEmpty(Kind) || string.Equals(Kind, "folder", StringComparison.OrdinalIgnoreCase);

    public WidgetConfig Normalize()
    {
        if (string.IsNullOrWhiteSpace(Kind)) Kind = "folder";
        WidgetId ??= "";
        Columns = Math.Clamp(Columns, WidgetLimits.MinColumns, WidgetLimits.MaxColumns);
        Rows = Math.Clamp(Rows, WidgetLimits.MinRows, WidgetLimits.MaxRows);
        BackgroundOpacity = double.IsFinite(BackgroundOpacity)
            ? Math.Clamp(BackgroundOpacity, WidgetLimits.MinBackgroundOpacity, WidgetLimits.MaxBackgroundOpacity)
            : WidgetLimits.DefaultBackgroundOpacity;
        if (string.IsNullOrWhiteSpace(DisplayName))
        {
            DisplayName = string.IsNullOrEmpty(FolderPath)
                ? ""
                : Path.GetFileName(FolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }
        return this;
    }
}

public static class WidgetLimits
{
    public const int MinColumns = 1;
    public const int MaxColumns = 12;
    public const int MinRows = 1;
    public const int MaxRows = 16;
    public const int DefaultColumns = 3;
    public const int DefaultRows = 4;

    public const double MinBackgroundOpacity = 0.2;
    public const double MaxBackgroundOpacity = 1.0;
    public const double DefaultBackgroundOpacity = 0.80;
}

public static class ThemeModes
{
    public const string System = "system";
    public const string Dark = "dark";
    public const string Light = "light";

    public static string Normalize(string? mode)
    {
        if (string.Equals(mode, Dark, StringComparison.OrdinalIgnoreCase)) return Dark;
        if (string.Equals(mode, Light, StringComparison.OrdinalIgnoreCase)) return Light;
        return System;
    }
}

public sealed class AppConfig
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = 1;
    public bool StartWithWindows { get; set; }
    public bool HasCreatedWidget { get; set; }
    /// <summary>界面主题：system（跟随系统）/ dark / light。</summary>
    public string ThemeMode { get; set; } = ThemeModes.System;
    public List<WidgetConfig> Widgets { get; set; } = new();

    public AppConfig Normalize()
    {
        Widgets ??= new();
        foreach (var w in Widgets)
        {
            w.Normalize();
        }
        ThemeMode = ThemeModes.Normalize(ThemeMode);
        // schema 1 → 2：旧配置没有 Kind/WidgetId 字段，默认值已使其成为 folder 托盘；
        // 这里只负责把版本号推进到当前值，随下一次保存落盘。
        if (SchemaVersion < CurrentSchemaVersion) SchemaVersion = CurrentSchemaVersion;
        return this;
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(WidgetConfig))]
internal partial class CoreJsonContext : JsonSerializerContext
{
}
