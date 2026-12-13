using System.Buffers;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace Vesper.Services;

/// <summary>连接建立时固定机密集合。工具声明和执行结果都可能含服务回显的凭据。</summary>
internal sealed class McpContentFilter
{
    private readonly string[] _secrets;

    internal McpContentFilter(McpProfile profile)
    {
        // 先处理较长值，避免有共同前缀的凭据留下未掩盖的尾部。
        _secrets = [.. profile.Variables.Where(pair => !profile.PublicVariables.Contains(pair.Key))
            .Select(pair => pair.Value).Append(profile.Token).Where(value => value.HasValue())
            .Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length)];
    }

    internal bool CanPublish(Tool tool) => Redact(tool.Name) == tool.Name && !ContainsSecret(tool.InputSchema);

    internal string Redact(string text)
    {
        foreach (var secret in _secrets)
        {
            text = text.Replace(secret, "***", StringComparison.Ordinal);
        }
        return SensitiveDataRedactor.Redact(text);
    }

    internal string Redact(JsonElement result)
    {
        // 按节点处理已解码的字符串，防止转义绕过遮盖或把 JSON 数值改成非法标记。
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        Write(writer, result);
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private bool ContainsSecret(JsonElement node)
    {
        // 参数定义中的枚举、默认值等有执行含义。不能改写带密钥的契约后再当作原工具发布。
        switch (node.ValueKind)
        {
            case JsonValueKind.Array:
                return node.EnumerateArray().Any(ContainsSecret);
            case JsonValueKind.Object:
                foreach (var field in node.EnumerateObject())
                {
                    if (Redact(field.Name) != field.Name || ContainsSecret(field.Value))
                    {
                        return true;
                    }
                }
                return false;
            case JsonValueKind.String:
                var value = node.GetString()!;
                return Redact(value) != value;
            default:
                return false;
        }
    }

    private void Write(Utf8JsonWriter writer, JsonElement node)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in node.EnumerateArray())
                {
                    Write(writer, item);
                }
                writer.WriteEndArray();
                break;
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var field in node.EnumerateObject())
                {
                    writer.WritePropertyName(Redact(field.Name));
                    if (SensitiveDataRedactor.IsSecretField(field.Name))
                    {
                        writer.WriteStringValue("***");
                    }
                    else
                    {
                        Write(writer, field.Value);
                    }
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(Redact(node.GetString()!));
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }
}
