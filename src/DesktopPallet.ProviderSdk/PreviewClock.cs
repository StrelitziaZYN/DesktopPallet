using System.Globalization;

namespace DesktopPallet.ProviderSdk;

/// <summary>
/// 无头渲染的固定时钟（D1-05）：环境变量 <c>DESKTOPPALLET_NOW</c> 设置为 ISO 8601 时间（如
/// <c>2026-01-02T12:00:00+08:00</c>）时，provider 与声明式引擎的「当前时间」统一取自该值，
/// 保证跨天/跨运行出帧与 PNG 可复现；未设置或值非法时回落到真实系统时间（宿主运行态不受影响）。
/// </summary>
public static class PreviewClock
{
    public const string EnvVar = "DESKTOPPALLET_NOW";

    private static readonly object Gate = new();
    private static bool _parsed;
    private static DateTimeOffset? _fixed;

    /// <summary>是否处于固定时钟模式（环境变量有效）。</summary>
    public static bool Active => Fixed().HasValue;

    /// <summary>当前 UTC 时间（固定时钟模式下为固定值的 UTC 表示）。</summary>
    public static DateTimeOffset UtcNow => Fixed()?.ToUniversalTime() ?? DateTimeOffset.UtcNow;

    /// <summary>当前时间（固定时钟模式下保留原偏移；否则为本地时间）。</summary>
    public static DateTimeOffset Now => Fixed() ?? DateTimeOffset.Now;

    /// <summary>当前本地日期（固定时钟模式下取固定值的日期部分）。</summary>
    public static DateTime Today => Now.Date;

    /// <summary>清除环境变量缓存（进程内切换 DESKTOPPALLET_NOW 后调用）。</summary>
    public static void Reset()
    {
        lock (Gate) { _parsed = false; _fixed = null; }
    }

    private static DateTimeOffset? Fixed()
    {
        lock (Gate)
        {
            if (!_parsed)
            {
                _fixed = Parse(Environment.GetEnvironmentVariable(EnvVar));
                _parsed = true;
            }
            return _fixed;
        }
    }

    private static DateTimeOffset? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTimeOffset.TryParse(raw.Trim(), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal, out var value) ? value : null;
    }
}
