using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper.Services;

/// <summary>工具输入只接受受限的 JSON Schema。既不解析外部引用，也不加载第三方类型或脚本。</summary>
internal static class McpInputSchema
{
    private const int MaxArgumentLength = 64 * 1024;

    internal static bool Supports(JsonElement schema)
    {
        return schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("object") && IsSchema(schema, 0);
    }

    internal static bool Accepts(JsonElement schema, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object || arguments.GetRawText().Length > MaxArgumentLength)
        {
            return false;
        }

        return Validate(schema, arguments, 0);
    }

    private static bool IsSchema(JsonElement node, int depth)
    {
        if (depth > 12 || node.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        foreach (var keyword in node.EnumerateObject())
        {
            var value = keyword.Value;
            var valid = keyword.Name switch
            {
                "$schema" or "title" or "description" or "format" or "$comment" => value.ValueKind == JsonValueKind.String,
                "default" or "examples" or "deprecated" or "readOnly" or "writeOnly" or "const" => true,
                "enum" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() != 0,
                "type" => IsType(value) || (value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(IsType)),
                "properties" => value.ValueKind == JsonValueKind.Object && value.EnumerateObject().All(field => IsSchema(field.Value, depth + 1)),
                "required" => value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(field => field.ValueKind == JsonValueKind.String),
                "additionalProperties" => value.ValueKind is JsonValueKind.True or JsonValueKind.False || IsSchema(value, depth + 1),
                "items" => IsSchema(value, depth + 1),
                "anyOf" or "oneOf" or "allOf" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() != 0 && value.EnumerateArray().All(item => IsSchema(item, depth + 1)),
                "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum" => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out _),
                "minLength" or "maxLength" or "minItems" or "maxItems" or "minProperties" or "maxProperties" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0,
                "pattern" => value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= 512,
                _ => false,
            };
            if (!valid)
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsType(JsonElement value)
    {
        return value.ValueKind == JsonValueKind.String && value.GetString() is "null" or "integer" or "number" or "boolean" or "string" or "object" or "array";
    }

    private static bool Matches(JsonElement type, JsonElement value)
    {
        return type.GetString() switch
        {
            "string" => value.ValueKind == JsonValueKind.String,
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => false,
        };
    }

    private static bool Validate(JsonElement schema, JsonElement value, int depth)
    {
        if (depth > 16)
        {
            return false;
        }
        foreach (var keyword in schema.EnumerateObject())
        {
            var limit = keyword.Value;
            var valid = keyword.Name switch
            {
                "type" => limit.ValueKind == JsonValueKind.Array ? limit.EnumerateArray().Any(t => Matches(t, value)) : Matches(limit, value),
                "enum" => limit.EnumerateArray().Any(item => JsonElement.DeepEquals(item, value)),
                "const" => JsonElement.DeepEquals(limit, value),
                "required" when value.ValueKind == JsonValueKind.Object => limit.EnumerateArray().All(x => value.TryGetProperty(x.GetString()!, out _)),
                "items" when value.ValueKind == JsonValueKind.Array => value.EnumerateArray().All(x => Validate(limit, x, depth + 1)),
                "anyOf" => limit.EnumerateArray().Any(x => Validate(x, value, depth + 1)),
                "allOf" => limit.EnumerateArray().All(x => Validate(x, value, depth + 1)),
                "oneOf" => limit.EnumerateArray().Count(x => Validate(x, value, depth + 1)) == 1,
                "minimum" when value.ValueKind == JsonValueKind.Number => value.TryGetDecimal(out var number) && number >= limit.GetDecimal(),
                "maximum" when value.ValueKind == JsonValueKind.Number => value.TryGetDecimal(out var number) && number <= limit.GetDecimal(),
                "exclusiveMinimum" when value.ValueKind == JsonValueKind.Number => value.TryGetDecimal(out var number) && number > limit.GetDecimal(),
                "exclusiveMaximum" when value.ValueKind == JsonValueKind.Number => value.TryGetDecimal(out var number) && number < limit.GetDecimal(),
                "minLength" when value.ValueKind == JsonValueKind.String => value.GetString()!.EnumerateRunes().Count() >= limit.GetInt32(),
                "maxLength" when value.ValueKind == JsonValueKind.String => value.GetString()!.EnumerateRunes().Count() <= limit.GetInt32(),
                "minItems" when value.ValueKind == JsonValueKind.Array => value.GetArrayLength() >= limit.GetInt32(),
                "maxItems" when value.ValueKind == JsonValueKind.Array => value.GetArrayLength() <= limit.GetInt32(),
                "minProperties" when value.ValueKind == JsonValueKind.Object => value.GetPropertyCount() >= limit.GetInt32(),
                "maxProperties" when value.ValueKind == JsonValueKind.Object => value.GetPropertyCount() <= limit.GetInt32(),
                "pattern" when value.ValueKind == JsonValueKind.String => MatchesPattern(value.GetString()!, limit.GetString()!),
                _ => true,
            };
            if (!valid)
            {
                return false;
            }
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            schema.TryGetProperty("properties", out var fields);
            schema.TryGetProperty("additionalProperties", out var extra);
            foreach (var field in value.EnumerateObject())
            {
                if (fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty(field.Name, out var child))
                {
                    if (!Validate(child, field.Value, depth + 1))
                    {
                        return false;
                    }
                }
                else if (extra.ValueKind == JsonValueKind.False || (extra.ValueKind == JsonValueKind.Object && !Validate(extra, field.Value, depth + 1)))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool MatchesPattern(string value, string pattern)
    {
        try
        {
            return Regex.IsMatch(value, pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
