using System.Text;
using Vesper.Localization;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Vesper.Skills;

/// <summary>只消费 YAML 映射与字符串事件，拒绝别名、锚点、标签和重复字段，不构造任意 CLR 类型。</summary>
internal sealed record SkillManifest(string Name, string Description, string Version, string[] Tools, string Instructions)
{
    internal static SkillManifest Parse(string content, string directory)
    {
        using var reader = new StringReader(content);
        if (reader.ReadLine() != "---")
        {
            throw Invalid();
        }

        var front = new StringBuilder();
        while (true)
        {
            var line = reader.ReadLine() ?? throw Invalid();
            if (line == "---")
            {
                break;
            }
            front.AppendLine(line);
        }

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var source = new StringReader(front.ToString());
            var parser = new Parser(source);
            parser.Consume<StreamStart>();
            parser.Consume<DocumentStart>();
            ReadFields(parser, fields, metadata);
            parser.Consume<DocumentEnd>();
            parser.Consume<StreamEnd>();
        }
        catch (YamlException ex)
        {
            throw Invalid(ex);
        }

        var name = fields.GetValueOrDefault("name");
        var description = fields.GetValueOrDefault("description");
        var instructions = reader.ReadToEnd().Trim();
        if (name != directory || !ValidName(directory) || description is not { Length: > 0 and <= 1024 } || instructions.IsBlank() || fields.GetValueOrDefault("compatibility") is { Length: 0 or > 500 })
        {
            throw Invalid();
        }

        var tools = fields.GetValueOrDefault("allowed-tools")?.Split((char[]?)null, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        return new SkillManifest(directory, description, metadata.GetValueOrDefault("version") ?? string.Empty, tools, instructions);
    }

    internal static bool ValidName(string name)
    {
        if (name is not { Length: >= 1 and <= 64 } || name.StartsWith('-') || name.EndsWith('-') || name.Contains("--", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var rune in name.EnumerateRunes())
        {
            if (rune.Value != '-' && (!Rune.IsLetterOrDigit(rune) || Rune.ToLowerInvariant(rune) != rune))
            {
                return false;
            }
        }
        return true;
    }

    private static void ReadFields(IParser parser, Dictionary<string, string> fields, Dictionary<string, string>? metadata)
    {
        Validate(parser.Consume<MappingStart>());
        while (!parser.TryConsume<MappingEnd>(out _))
        {
            var key = ReadScalar(parser);
            if (key.Length == 0 || fields.ContainsKey(key))
            {
                throw Invalid();
            }
            if (key == "metadata" && metadata is not null)
            {
                fields.Add(key, string.Empty);
                ReadFields(parser, metadata, null);
            }
            else
            {
                fields.Add(key, ReadScalar(parser));
            }
        }
    }

    private static string ReadScalar(IParser parser)
    {
        var node = parser.Consume<Scalar>();
        Validate(node);
        return node.Value.Trim();
    }

    private static void Validate(NodeEvent node)
    {
        if (!node.Tag.IsEmpty || !node.Anchor.IsEmpty)
        {
            throw Invalid();
        }
    }

    private static InvalidDataException Invalid(Exception? inner = null) => new(AppLangResources.Get(AppLangResourceKind.SkillInvalidManifest), inner);
}
