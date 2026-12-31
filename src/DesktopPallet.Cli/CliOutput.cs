using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using DesktopPallet.Core.Widgets;

namespace DesktopPallet.Cli;

/// <summary>
/// CLI 统一 JSON 输出信封（--json）：机器可读输出走 stdout，人类可读文本走 stderr。
/// 信封：{ schemaVersion, ok, command, subject, issues[], data{} }。
/// </summary>
internal static class CliOutput
{
    public const int EnvelopeSchemaVersion = 1;

    public static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static void WriteEnvelope(Stream stdout, string command, string subject, bool ok,
        IReadOnlyList<LintIssue>? issues = null, Action<Utf8JsonWriter>? writeData = null)
    {
        using var writer = new Utf8JsonWriter(stdout, WriterOptions);
        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", EnvelopeSchemaVersion);
        writer.WriteBoolean("ok", ok);
        writer.WriteString("command", command);
        writer.WriteString("subject", subject ?? "");
        writer.WritePropertyName("issues");
        writer.WriteStartArray();
        if (issues != null)
        {
            foreach (var i in issues)
            {
                writer.WriteStartObject();
                writer.WriteString("code", i.Code);
                writer.WriteString("severity", i.Severity);
                writer.WriteString("path", i.Path);
                writer.WriteString("message", i.Message);
                writer.WriteString("hint", i.Hint);
                writer.WriteEndObject();
            }
        }
        writer.WriteEndArray();
        writer.WritePropertyName("data");
        if (writeData != null)
        {
            writer.WriteStartObject();
            writeData(writer);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNullValue();
        }
        writer.WriteEndObject();
        writer.Flush();
        stdout.WriteByte((byte)'\n');
        stdout.Flush();
    }

    public static void HumanIssue(TextWriter w, LintIssue i)
    {
        var sb = new StringBuilder();
        sb.Append("  - [").Append(i.Code).Append("] ");
        if (i.Path.Length > 0) sb.Append(i.Path).Append(": ");
        sb.Append(i.Message);
        if (i.Hint.Length > 0) sb.Append("（修复：").Append(i.Hint).Append('）');
        w.WriteLine(sb.ToString());
    }
}
