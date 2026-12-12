using System.Text.RegularExpressions;

namespace Vesper.Services;

/// <summary>
/// 发送给外部大模型前对终端输出与远程配置进行敏感信息脱敏。
/// </summary>
public static partial class SensitiveDataRedactor
{
    public static string Redact(string input)
    {
        if (input.IsEmpty())
        {
            return string.Empty;
        }

        var result = PrivateKeyBlockRegex().Replace(input, "[REDACTED_PRIVATE_KEY]");
        result = BearerTokenRegex().Replace(result, "$1[REDACTED_TOKEN]");
        result = JwtRegex().Replace(result, "[REDACTED_JWT]");
        result = SecretAssignRegex().Replace(result, "$1$2[REDACTED_SECRET]");
        result = OpenAiKeyRegex().Replace(result, "[REDACTED_API_KEY]");
        return result;
    }

    // 远端文本按字节限读，截断时也必须遮盖没有结束标志的私钥和引号内的值。
    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|\z)", RegexOptions.Compiled)]
    private static partial Regex PrivateKeyBlockRegex();

    [GeneratedRegex(@"(?i)(Bearer\s+)[A-Za-z0-9\-._~+/]+=*", RegexOptions.Compiled)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b", RegexOptions.Compiled)]
    private static partial Regex JwtRegex();

    [GeneratedRegex("""(?i)\b([A-Z0-9_]*(?:PASSWORD|PASSWD|SECRET|TOKEN|API_KEY|ACCESS_KEY)[A-Z0-9_]*)(['"]?\s*[:=]\s*)([^\s'"`]+|'(?:\\[\s\S]|[^'\\])*(?:'|\\?\z)|"(?:\\[\s\S]|[^"\\])*(?:"|\\?\z))""", RegexOptions.Compiled)]
    private static partial Regex SecretAssignRegex();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9_-]{20,}\b", RegexOptions.Compiled)]
    private static partial Regex OpenAiKeyRegex();
}
