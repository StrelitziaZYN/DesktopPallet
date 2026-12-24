using DesktopPallet.Core;
using DesktopPallet.Host.Interop;

namespace DesktopPallet.Host.Services;

/// <summary>
/// 主题状态的唯一来源：Resolve(themeMode) 统一解析系统深浅色与强调色，
/// Current 为最近一次快照，Changed 在偏好变化时广播（UI 线程事件驱动，不引入新线程模型）。
/// 窗口不直读注册表的深浅色/强调色，一律经此服务取快照。
/// </summary>
internal sealed class ThemeService
{
    public readonly record struct ThemeState(bool IsLight, uint Accent)
    {
        public byte AccentR => (byte)(Accent & 0xFF);
        public byte AccentG => (byte)((Accent >> 8) & 0xFF);
        public byte AccentB => (byte)((Accent >> 16) & 0xFF);
    }

    public static ThemeService Shared { get; } = new();

    private string _mode = ThemeModes.System;

    private ThemeService()
    {
        Current = Resolve(ThemeModes.System);
    }

    /// <summary>最近一次解析出的主题快照。</summary>
    public ThemeState Current { get; private set; }

    /// <summary>偏好或系统主题变化后广播；已打开的窗口订阅后同步变色。</summary>
    public event Action<ThemeState>? Changed;

    /// <summary>按主题偏好（深色 / 浅色 / 跟随系统）解析并更新 Current。</summary>
    public ThemeState Resolve(string themeMode)
    {
        _mode = ThemeModes.Normalize(themeMode);
        bool systemLight = MetricsResolver.ReadAppsUseLightTheme();
        bool isLight = _mode switch
        {
            ThemeModes.Light => true,
            ThemeModes.Dark => false,
            _ => systemLight,
        };
        Current = new ThemeState(isLight, MetricsResolver.ReadAccentColor());
        return Current;
    }

    /// <summary>偏好变化入口：重新解析并广播（OnThemeRequested 调用）。</summary>
    public ThemeState SetMode(string themeMode)
    {
        var state = Resolve(themeMode);
        Changed?.Invoke(state);
        return state;
    }
}
