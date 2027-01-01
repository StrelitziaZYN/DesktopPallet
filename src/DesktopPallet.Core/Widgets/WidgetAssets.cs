namespace DesktopPallet.Core.Widgets;

/// <summary>
/// 组件包资源约束（R1）：资源统一放在包内 assets/ 目录，按包清单与运行期共用同一组上限。
/// lint、pack 与宿主加载使用同一常量，避免三处口径漂移。
/// </summary>
public static class WidgetAssetLimits
{
    /// <summary>单包资源文件数量上限。</summary>
    public const int MaxFiles = 128;
    /// <summary>单个资源文件字节上限（8 MB）。</summary>
    public const int MaxFileBytes = 8 * 1024 * 1024;
    /// <summary>单包资源总字节上限（32 MB）。</summary>
    public const int MaxTotalBytes = 32 * 1024 * 1024;
    /// <summary>资源相对路径长度上限。</summary>
    public const int MaxPathLength = 192;

    /// <summary>R1 允许的图片资源扩展名（WIC 解码白名单）；后续切片按需扩充。</summary>
    public static readonly string[] AllowedExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".webp" };
}

/// <summary>
/// 图标引用（R1b）的语法规则：图标一律是「别名」，由运行期图标注册表解析到内置图标包
/// （widget/builtin）或包自身 manifest.icons 声明的资源。核心不含任何图标内容表。
/// </summary>
public static class WidgetIconRef
{
    public const int MaxLength = 64;

    public static bool IsValid(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon)) return false;
        string s = icon.Trim();
        if (s.Length == 0 || s.Length > MaxLength) return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                || (i > 0 && (c == '.' || c == '_' || c == '-'));
            if (!ok) return false;
        }
        return true;
    }
}

/// <summary>
/// 包内资源引用（相对路径）的规范化与形式校验：
/// 必须以 assets/ 开头、使用正斜杠、不得包含空段 / "." / ".." / 盘符或查询串。
/// 只做形式校验；文件是否存在由包级校验（目录 / zip 清单）负责。
/// </summary>
public static class WidgetAssetRef
{
    public const string RootPrefix = "assets/";

    public static bool TryNormalize(string? raw, out string normalized, out string reason)
    {
        normalized = "";
        reason = "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            reason = "资源路径不能为空";
            return false;
        }
        string s = raw.Trim();
        if (s.Length > WidgetAssetLimits.MaxPathLength)
        {
            reason = $"资源路径超过 {WidgetAssetLimits.MaxPathLength} 字符";
            return false;
        }
        if (s.Contains('\\'))
        {
            reason = "资源路径必须使用正斜杠 '/'";
            return false;
        }
        if (s.StartsWith('/') || s.Contains(':'))
        {
            reason = "资源路径必须是包内相对路径（禁止绝对路径与盘符）";
            return false;
        }
        foreach (char c in s)
        {
            if (c < 0x20 || c == '?' || c == '#')
            {
                reason = "资源路径包含非法字符";
                return false;
            }
        }
        if (!s.StartsWith(RootPrefix, StringComparison.Ordinal))
        {
            reason = $"资源路径必须以 '{RootPrefix}' 开头";
            return false;
        }
        string[] parts = s.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            string seg = parts[i];
            if (seg.Length == 0 || seg == "." || seg == "..")
            {
                reason = "资源路径不得包含空段、'.' 或 '..'";
                return false;
            }
        }
        if (!HasAllowedExtension(s))
        {
            reason = $"不支持的资源类型（允许：{string.Join(" / ", WidgetAssetLimits.AllowedExtensions)}）";
            return false;
        }
        normalized = s;
        return true;
    }

    public static bool HasAllowedExtension(string path)
    {
        for (int i = 0; i < WidgetAssetLimits.AllowedExtensions.Length; i++)
            if (path.EndsWith(WidgetAssetLimits.AllowedExtensions[i], StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
