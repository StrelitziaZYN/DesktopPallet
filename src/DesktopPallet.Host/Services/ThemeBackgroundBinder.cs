using DesktopPallet.Host.Rendering;

namespace DesktopPallet.Host.Services;

/// <summary>
/// 把当前背景包绑定到场景并保证位图已注入渲染器（托盘与对话框共用）。
/// 背景为空 / 包缺失 / 解码失败时清空场景背景并移除旧位图，保持纯 Liquid Glass 面板。
/// </summary>
internal static class ThemeBackgroundBinder
{
    public static void Apply(WidgetScene scene, WidgetRenderer renderer, double dpiScale, bool isLight, ref string activeKey)
    {
        var pack = ThemePackageService.Shared.ActiveBackground;
        var bg = pack?.Manifest.Background;
        if (pack == null || bg == null)
        {
            if (activeKey.Length > 0)
            {
                renderer.RemoveIcon(activeKey);
                activeKey = "";
            }
            scene.Background = null;
            return;
        }
        // 背景包可按明暗切换变体：优先使用读取器解析出的 light/dark 变体资源，缺失回退 background.asset。
        string asset = isLight && !string.IsNullOrEmpty(bg.LightAsset)
            ? bg.LightAsset
            : (!isLight && !string.IsNullOrEmpty(bg.DarkAsset)
                ? bg.DarkAsset
                : bg.Asset);
        if (ThemeImageCache.TryGet(pack, asset, dpiScale, isLight, 0, 2048, out string key, out _, out var bmp)
            && bmp != null)
        {
            if (!renderer.HasBitmap(key)) renderer.SetIcon(key, bmp);
            if (activeKey.Length > 0 && !string.Equals(activeKey, key, StringComparison.Ordinal))
                renderer.RemoveIcon(activeKey);
            activeKey = key;
            scene.Background = new WidgetBackgroundSpec
            {
                Key = key,
                Fit = bg.Fit,
                Align = bg.Align,
                Opacity = (float)Math.Clamp(bg.Opacity, 0.0, 1.0),
                Dim = (float)Math.Clamp(bg.Dim, 0.0, 1.0),
            };
            return;
        }
        if (activeKey.Length > 0)
        {
            renderer.RemoveIcon(activeKey);
            activeKey = "";
        }
        scene.Background = null;
    }
}
