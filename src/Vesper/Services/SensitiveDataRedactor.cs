using System.Text.RegularExpressions;

namespace Vesper.Services;

/// <summary>
/// 发送给外部大模型前对终端输出与远程配置进行敏感信息脱敏。
/// </summary>
public static partial class SensitiveDataRedactor
{
    private const string SecretName = "(?:PASSWORD|PASSWD|SECRET|TOKEN|API_KEY|ACCESS_KEY)";

    public static string Redact(string input)
    {
        if (input.IsEmpty())
        {
            return string.Empty;
        }

        var result = PrivateKeyBlockRegex().Replace(input, "[REDACTED_PRIVATE_KEY]");
        result = BearerTokenRegex().Replace(result, "$1[REDACTED_TOKEN]");
        result = JwtRegex().Replace(result, "[REDACTED_JWT]");
        if (result.AsSpan().ContainsAny(':', '='))
        {
            result = SecretAssignRegex().Replace(result, "$1$2[REDACTED_SECRET]");
        }
        result = OpenAiKeyRegex().Replace(result, "[REDACTED_API_KEY]");
        return result;
    }

    // 结构化结果按字段名结尾判断，保留 token_count 等度量值的类型及数值。
    internal static bool IsSecretField(string name) => SecretFieldRegex().IsMatch(name);

    internal static string RedactTerminalTail(string raw, int start, int end)
    {
        // 按行截取可能恰好切掉私钥的 BEGIN 行。先检查截取点是否落在密钥块中，
        // 保留结束标记之后的可见正文，不把截取点前的其他历史带入模型请求。
        var hidden = string.Empty;
        if (raw.AsSpan(0, start).Contains("-----BEGIN ", StringComparison.Ordinal))
        {
            foreach (var match in PrivateKeyBlockRegex().EnumerateMatches(raw.AsSpan(0, end)))
            {
                if (match.Index >= start)
                {
                    break;
                }
                if (match.Index + match.Length > start)
                {
                    start = match.Index + match.Length;
                    hidden = "[REDACTED_PRIVATE_KEY]";
                    break;
                }
            }
        }
        var text = raw.AsSpan(0, end);
        var valueEnd = Math.Max(QuotedValueEnd(text, start, '"'), QuotedValueEnd(text, start, '\''));
        if (valueEnd > start)
        {
            start = valueEnd;
            hidden = "[REDACTED_SECRET]";
        }
        return hidden + Redact(raw[start..end].Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    // 网关异常可能回显原请求的凭据，未带字段名的密钥必须先按本次请求的原值遮盖。
    internal static string RedactModelError(Exception error, string apiKey)
    {
        var message = apiKey.Length == 0 ? error.Message : error.Message.Replace(apiKey, "***", StringComparison.Ordinal);
        return Redact(message);
    }

    // 跨过截取点的引号值，其开引号必为截取点前最后一个未转义的同类引号。
    // 从该引号前的字段所在行复用现有匹配规则，避免在整份回滚历史上运行赋值正则。
    private static int QuotedValueEnd(ReadOnlySpan<char> text, int start, char quote)
    {
        var prefix = text[..start];
        while (!prefix.IsEmpty)
        {
            var index = prefix.LastIndexOf(quote);
            if (index < 0)
            {
                break;
            }
            prefix = prefix[..index];
            if ((index - prefix.TrimEnd('\\').Length) % 2 != 0)
            {
                continue;
            }
            var separator = prefix.TrimEnd();
            if (separator.IsEmpty || separator[^1] is not ('=' or ':'))
            {
                break;
            }
            var line = separator[..^1].TrimEnd().LastIndexOf('\n') + 1;
            foreach (var match in SecretAssignRegex().EnumerateMatches(text[line..]))
            {
                if (line + match.Index >= index)
                {
                    break;
                }
                if (line + match.Index + match.Length > start)
                {
                    return line + match.Index + match.Length;
                }
            }
            break;
        }
        return start;
    }

    // 远端文本按字节限读，截断时也必须遮盖没有结束标志的私钥和引号内的值。
    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|\z)", RegexOptions.Compiled)]
    private static partial Regex PrivateKeyBlockRegex();

    [GeneratedRegex(@"(?i)(Bearer\s+)[A-Za-z0-9\-._~+/]+=*", RegexOptions.Compiled)]
    private static partial Regex BearerTokenRegex();

    // 限读可能在 JWT 的头部、负载或签名中结束。只有到达输入末尾时才接受残缺的段。
    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{10,}(?:\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}(?![A-Za-z0-9_-])|(?:\.[A-Za-z0-9_-]*){0,2}\z)", RegexOptions.Compiled)]
    private static partial Regex JwtRegex();

    // 先在字段名内确认关键词，再一次匹配完整字段。值缺失时不再回溯尝试字段里每个 TOKEN。
    [GeneratedRegex($"""(?i)\b(?=[A-Z0-9_]*{SecretName})([A-Z0-9_]+)(['"]?\s*[:=]\s*)([^\s'"`]+|'(?:\\[\s\S]|[^'\\])*(?:'|\\?\z)|"(?:\\[\s\S]|[^"\\])*(?:"|\\?\z))""", RegexOptions.Compiled)]
    private static partial Regex SecretAssignRegex();

    [GeneratedRegex($"(?i)(?:{SecretName}|APIKEY|ACCESSKEY|CREDENTIAL)$", RegexOptions.Compiled)]
    private static partial Regex SecretFieldRegex();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9_-]{20,}\b", RegexOptions.Compiled)]
    private static partial Regex OpenAiKeyRegex();
}
