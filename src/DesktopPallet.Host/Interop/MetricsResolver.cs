using DesktopPallet.Core;
using DesktopPallet.Host.Native;
using Microsoft.Win32;

namespace DesktopPallet.Host.Interop;

internal sealed record RegistryMetricsProbe(int IconSize, uint FFlags, string RawValues);
internal sealed record SpiProbe(int Horizontal, int Vertical, string RawValues);

internal static class MetricsResolver
{
    private const string DesktopBagKey = @"Software\Microsoft\Windows\Shell\Bags\1\Desktop";
    private const string ShellBagsRoot = @"Software\Microsoft\Windows\Shell\Bags";
    private const string WindowMetricsKey = @"Control Panel\Desktop\WindowMetrics";

    public static bool ReadAppsUseLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return Convert.ToInt32(key?.GetValue("AppsUseLightTheme") ?? 1) != 0;
        }
        catch
        {
            return true;
        }
    }

    public static bool ReadSystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return Convert.ToInt32(key?.GetValue("SystemUsesLightTheme") ?? 1) != 0;
        }
        catch
        {
            return true;
        }
    }

    public static bool ReadIconsOnly()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            return Convert.ToInt32(key?.GetValue("IconsOnly") ?? 0) != 0;
        }
        catch
        {
            return false;
        }
    }

    public static uint ReadAccentColor()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            return unchecked((uint)Convert.ToInt64(key?.GetValue("AccentColor") ?? 0xFFC06700L));
        }
        catch
        {
            return 0xFFC06700;
        }
    }

    /// <summary>
    /// 从注册表读取桌面图标尺寸。
    /// 首选桌面视图自己的 Shell Bag（HKCU\...\Shell\Bags\1\Desktop\IconSize）：它就是桌面图标“逻辑尺寸”
    /// （96 DPI 基准，默认中等图标 48、小图标 32、大图标 96 等；Ctrl+滚轮/右键调整图标大小时由 Explorer 更新），
    /// 显示时再乘显示器 DPI 缩放得到物理像素。
    /// 若桌面 Bag 不是编号 1，则遍历 Bags 下的其它子键寻找 Desktop\IconSize；
    /// 最后回退到 Control Panel\Desktop\WindowMetrics\Shell Icon Size（通用 Shell 图标尺寸）。
    /// </summary>
    public static RegistryMetricsProbe ReadRegistryMetrics()
    {
        try
        {
            using (var desktop = Registry.CurrentUser.OpenSubKey(DesktopBagKey))
            {
                var probe = ReadBag(desktop, DesktopBagKey, requireIconSize: false);
                if (probe != null) return probe;
            }

            using (var bags = Registry.CurrentUser.OpenSubKey(ShellBagsRoot))
            {
                if (bags != null)
                {
                    foreach (var name in bags.GetSubKeyNames())
                    {
                        if (name == "1") continue;
                        string path = ShellBagsRoot + "\\" + name + "\\Desktop";
                        using var dk = Registry.CurrentUser.OpenSubKey(path);
                        var probe = ReadBag(dk, path, requireIconSize: true);
                        if (probe != null) return probe;
                    }
                }
            }

            using (var wm = Registry.CurrentUser.OpenSubKey(WindowMetricsKey))
            {
                if (wm?.GetValue("Shell Icon Size") is { } shellVal
                    && int.TryParse(shellVal.ToString(), out var shellSize) && shellSize > 0)
                {
                    return new RegistryMetricsProbe(shellSize, 0,
                        $"{WindowMetricsKey}\\Shell Icon Size={shellSize}");
                }
            }

            return new RegistryMetricsProbe(-1, 0, "desktop icon size not found in registry");
        }
        catch (Exception ex)
        {
            return new RegistryMetricsProbe(-1, 0, "error: " + ex.Message);
        }
    }

    private static RegistryMetricsProbe? ReadBag(RegistryKey? key, string path, bool requireIconSize)
    {
        if (key == null) return null;
        var iconSize = -1;
        var fflags = 0u;
        var parts = new List<string>();
        foreach (var name in key.GetValueNames())
        {
            var value = key.GetValue(name);
            parts.Add($"{name}={value}");
            if (string.Equals(name, "IconSize", StringComparison.OrdinalIgnoreCase) && value != null)
            {
                int.TryParse(value.ToString(), out iconSize);
            }
            else if (string.Equals(name, "FFlags", StringComparison.OrdinalIgnoreCase) && value != null)
            {
                uint.TryParse(value.ToString(), out fflags);
            }
        }
        if (requireIconSize && iconSize <= 0) return null;
        return new RegistryMetricsProbe(iconSize, fflags, $"{path}: {string.Join("; ", parts)}");
    }

    /// <summary>
    /// 轻量桌面度量签名（供运行期轮询）：优先取实时桌面 Shell 视图（IFolderView2）的图标尺寸/间距/视图标志，
    /// 因为右键“视图 → 大/中/小图标”或 Ctrl+滚轮改尺寸时，Explorer 只把这些值保留在内存中，
    /// 注册表 Shell Bag（Bags\1\Desktop\IconSize）要到注销/重启后才写回，不能用来实时检测。
    /// 仅当实时视图查询失败时回退到注册表签名。
    /// </summary>
    public static string ReadDesktopIconSignature()
    {
        bool comInitialized = false;
        try
        {
            // 轮询运行在线程池 MTA 线程上；已初始化的 STA 线程会返回 RPC_E_CHANGED_MODE，忽略即可
            comInitialized = Win32.CoInitializeEx(IntPtr.Zero, 0x0) >= 0;
            var live = ShellBridge.QueryDesktopViewMetrics(IntPtr.Zero);
            if (live.Success && live.IconSize > 0)
            {
                return $"live:{live.IconSize}|{live.SpacingX}|{live.SpacingY}|{live.ViewMode}|{live.FolderFlags}";
            }
        }
        catch
        {
            // 实时查询失败时回退注册表
        }
        finally
        {
            if (comInitialized) Win32.CoUninitialize();
        }

        try
        {
            var reg = ReadRegistryMetrics();
            return $"reg:{reg.IconSize}|{reg.FFlags}";
        }
        catch
        {
            return "";
        }
    }

    public static SpiProbe ReadSpi()
    {
        int h = -1, v = -1;
        string raw = "";
        try
        {
            // 首选 SPI_GETICONMETRICS（同时给出水平/垂直间距）
            var im = new Win32.ICONMETRICS { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Win32.ICONMETRICS>() };
            if (Win32.SystemParametersInfoIconMetrics(0x002D /*SPI_GETICONMETRICS*/, im.cbSize, ref im, 0))
            {
                h = im.iHorzSpacing;
                v = im.iVertSpacing;
                raw += $"iconmetrics={{h={h},v={v},wrap={im.iTitleWrap}}}; ";
            }
            else
            {
                raw += $"iconmetrics-failed(err={Win32.GetLastError()}); ";
            }

            if (h <= 0 && Win32.SystemParametersInfoW(Win32.SPI_ICONHORIZONTALSPACING, 0, out var h2, 0))
            {
                h = h2; raw += $"spi-h={h}; ";
            }
            if (v <= 0 && Win32.SystemParametersInfoW(Win32.SPI_ICONVERTICALSPACING, 0, out var v2, 0))
            {
                v = v2; raw += $"spi-v={v}; ";
            }
            if (v <= 0) raw += $"spi-v-missing(err={Win32.GetLastError()}); ";
        }
        catch (Exception ex)
        {
            raw = "error: " + ex.Message;
        }
        return new SpiProbe(h, v, raw);
    }

    /// <summary>
    /// 解析桌面度量：
    /// 图标逻辑尺寸以 Shell 实时桌面视图（IFolderView2.GetViewModeAndIconSize）为准，
    /// 这才是用户右键“视图 → 大/中/小图标”或 Ctrl+滚轮后立即生效的值；
    /// 注册表 Shell Bag 的 IconSize 只在实时查询失败时兜底（Explorer 通常要注销后才写回，可能滞后）。
    /// 实际显示像素 = 逻辑尺寸 × DPI 缩放。
    /// 网格间距/对齐同样以 Shell 实时视图为准，失败时回退 SPI 间距与注册表 FFlags 推算。
    /// </summary>
    public static DesktopMetrics Resolve(uint dpi, LiveMetricsResult live, RegistryMetricsProbe reg, SpiProbe spi,
        int gridOriginX = 0, int gridOriginY = 0)
    {
        double scale = Math.Max(1.0, dpi / 96.0);
        int iconLogical;
        string source;
        if (live.Success && live.IconSize > 0)
        {
            iconLogical = live.IconSize;
            source = reg.IconSize > 0 && reg.IconSize != live.IconSize
                ? $"shell-live({live.IconSize})+registry-stale({reg.IconSize})"
                : $"shell-live({live.IconSize})";
        }
        else if (reg.IconSize > 0)
        {
            iconLogical = reg.IconSize;
            source = $"registry-icon({reg.IconSize})";
        }
        else
        {
            iconLogical = DesktopMetrics.ReferenceIconLogical;
            source = "default-icon";
        }

        if (live.Success)
        {
            bool snap = (live.FolderFlags & 0x5u) != 0; // FWF_AUTOARRANGE(0x1) | FWF_SNAPTOGRID(0x4)
            int spacingX = live.SpacingX > 0 ? live.SpacingX : (int)Math.Round((iconLogical + 27) * scale);
            int spacingY = live.SpacingY > 0 ? live.SpacingY : (int)Math.Round((iconLogical + 50) * scale);
            return new DesktopMetrics(iconLogical, spacingX, spacingY, source, snap, gridOriginX, gridOriginY);
        }

        int fallbackSpacingX = spi.Horizontal > 0 ? spi.Horizontal : (int)Math.Round((iconLogical + 27) * scale);
        int fallbackSpacingY = spi.Vertical > 0 ? spi.Vertical : (int)Math.Round((iconLogical + 50) * scale);
        bool snapFallback = (reg.FFlags & 0x5u) != 0;
        return new DesktopMetrics(iconLogical, fallbackSpacingX, fallbackSpacingY, "fallback-registry-spi", snapFallback, gridOriginX, gridOriginY);
    }
}
