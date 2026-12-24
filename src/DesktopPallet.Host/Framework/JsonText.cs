using System.Text;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 手工 JSON 文本工具（AOT 友好）：全宿主唯一实现，避免各组件复制 AppendJsonString。
/// </summary>
internal static class JsonText
{
    public static void AppendString(StringBuilder sb, string value)
    {
        sb.Append('"');
        foreach (char c in value ?? "")
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    public static void AppendString(StringBuilder sb, string key, string value)
    {
        AppendString(sb, key);
        sb.Append(':');
        AppendString(sb, value);
    }

    public static string Quote(string value)
    {
        var sb = new StringBuilder((value ?? "").Length + 2);
        AppendString(sb, value ?? "");
        return sb.ToString();
    }

    public static string QuoteList(IReadOnlyList<string> values)
    {
        var sb = new StringBuilder(64);
        sb.Append('[');
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0) sb.Append(',');
            AppendString(sb, values[i]);
        }
        sb.Append(']');
        return sb.ToString();
    }
}
