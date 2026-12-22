using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace VisionStudio.Api.Diagnostics;

/// <summary>
/// 诊断包脱敏器：按字段名 + 文本正则两层处理。
///
/// 设计取舍：只按正则全局替换会误伤时间戳、版本号和配方编号；只按字段名替换又会漏掉
/// 自由文本（审计消息、异常堆栈、现象描述）里的路径与地址。这里字段名命中直接掩码，
/// 其他字符串再做保守正则，宁可多打码也不要把客户条码/ personnel 信息带出现场。
/// </summary>
public static partial class DiagnosticRedactor
{
    private static readonly HashSet<string> SensitiveKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwd", "secret", "token", "apikey", "apiKey", "connectionstring",
        "licensekey", "privatekey", "credential", "credentials",
        "username", "user", "operator", "appliedby", "importedby", "machine", "hostname",
        "serial", "serialnumber", "sn", "productsn", "barcode", "code128", "qrcode",
        "path", "contentroot", "dataroot", "originpath", "imagepath", "filepath",
        "ip", "ipaddress", "mac", "macaddress", "email", "phone"
    };

    public static JsonNode? Redact(JsonNode? node)
    {
        if (node is null) return null;
        switch (node)
        {
            case JsonObject obj:
                var result = new JsonObject();
                foreach (var pair in obj)
                {
                    // 占位符用方括号：System.Text.Json 默认编码器会把尖括号转义成 \u003C，
                    // 现场工程师在 JSON / Report.html 里看到的就不再是人能读懂的掩码。
                    result[pair.Key] = SensitiveKeys.Contains(pair.Key)
                        ? JsonValue.Create("[REDACTED]")
                        : Redact(pair.Value?.DeepClone());
                }
                return result;
            case JsonArray array:
                var target = new JsonArray();
                foreach (var item in array) target.Add(Redact(item?.DeepClone()));
                return target;
            case JsonValue value when value.TryGetValue<string>(out var text):
                return JsonValue.Create(RedactText(text));
            default:
                return node.DeepClone();
        }
    }

    /// <summary>自由文本中的路径、网络地址与人员信息。字段值已被字段名掩码时不会走到这里。</summary>
    public static string RedactText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var value = WindowsUserPath().Replace(text, "[REDACTED-USER]");
        value = WindowsPath().Replace(value, "[REDACTED-PATH]");
        value = UnixPath().Replace(value, "[REDACTED-PATH]");
        value = IpAddress().Replace(value, "[REDACTED-IP]");
        value = MacAddress().Replace(value, "[REDACTED-MAC]");
        return Email().Replace(value, "[REDACTED-EMAIL]");
    }

    [GeneratedRegex(@"(?i)[a-z]:\\[^\\\s""]*\\users\\[^\\\s""]+", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsUserPath();

    [GeneratedRegex(@"(?i)[a-z]:\\[^\s""\r\n,;]+", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsPath();

    [GeneratedRegex(@"(?<![\w])/(?:home|Users|var|tmp)/[^\s""\r\n,;]+", RegexOptions.CultureInvariant)]
    private static partial Regex UnixPath();

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.CultureInvariant)]
    private static partial Regex IpAddress();

    [GeneratedRegex(@"(?i)\b(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}\b", RegexOptions.CultureInvariant)]
    private static partial Regex MacAddress();

    [GeneratedRegex(@"(?i)\b[\w.+-]+@[\w-]+\.[\w.-]+\b", RegexOptions.CultureInvariant)]
    private static partial Regex Email();
}
