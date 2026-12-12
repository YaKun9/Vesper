using System.Security.Cryptography;
using System.Text.Json;
using Vesper.Localization;
using Vesper.Services;
using Vesper.Utilities;

namespace Vesper.Commands;

internal sealed record CommandIssue(int Position, AppLangResourceKind Reason)
{
    internal string Message => Position == 0 ? AppLangResources.Get(Reason) : AppLangResources.Format(AppLangResourceKind.SlashEntryError, Position, AppLangResources.Get(Reason));
}

internal sealed record CommandSnapshot(CommandTemplate?[] Templates, AgentSlashCommand[] Active, CommandIssue[] Issues, byte[]? Revision)
{
    internal bool CanEdit => Issues.All(issue => issue.Position != 0 && issue.Reason != AppLangResourceKind.SlashInvalidFields);
    internal string ErrorText => string.Join('\n', Issues.Select(Describe));

    private string Describe(CommandIssue issue)
    {
        // 设置列表按置顶顺序显示，同时给出文件位置和名称，便于定位需要改名的模板。
        if (issue.Position > 0 && Templates[issue.Position - 1] is { } item && CommandManifest.IsName(item.Name))
        {
            return $"/{item.Name} · {issue.Message}";
        }
        return issue.Message;
    }
}

/// <summary>
/// 独立读取模板，逐项隔离格式错误。无法无损编辑的文件必须先由用户修正，再显式重新加载。
/// </summary>
internal sealed class CommandStore(string path, HashSet<string> reserved)
{
    internal CommandSnapshot Load()
    {
        try
        {
            var bytes = Read();
            if (bytes is null)
            {
                return new CommandSnapshot([], [], [], null);
            }

            // 按项反序列化，单项非法字段或重复键不影响同文件中其余有效模板。
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() != 1 || !root.TryGetProperty("commands", out var entries) || entries.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException();
            }
            var templates = new CommandTemplate?[entries.GetArrayLength()];
            List<JsonElement>? rejected = null;
            var index = 0;
            foreach (var element in entries.EnumerateArray())
            {
                try
                {
                    templates[index] = element.Deserialize(CommandJsonContext.Default.CommandTemplate);
                }
                catch (JsonException)
                {
                    // 留下原始行号与身份，校验时拒绝同名或同 ID 的所有项。
                    (rejected ??= []).Add(element);
                }
                index++;
            }
            return Validate(templates, SHA256.HashData(bytes), rejected);
        }
        catch (JsonException)
        {
            return new CommandSnapshot([], [], [new CommandIssue(0, AppLangResourceKind.SlashCorruptFile)], null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new CommandSnapshot([], [], [new CommandIssue(0, AppLangResourceKind.SlashUnreadableFile)], null);
        }
    }

    internal CommandSnapshot Save(CommandSnapshot original, CommandTemplate[] templates)
    {
        if (!original.CanEdit)
        {
            throw new InvalidOperationException(original.ErrorText);
        }

        var next = Validate(templates, null, null);
        if (next.Issues.Length > 0)
        {
            throw new InvalidDataException(next.ErrorText);
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(new CommandFile(templates), CommandJsonContext.Default.CommandFile);
        AppPaths.EnsureParentDirectory(path);
        using var writer = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            var current = Read();
            if (current is null ? original.Revision is not null : !SHA256.HashData(current).AsSpan().SequenceEqual(original.Revision))
            {
                throw new IOException(AppLangResources.Get(AppLangResourceKind.SlashFileChanged));
            }
            File.Move(temporary, path, overwrite: current is not null);
        }
        finally
        {
            File.Delete(temporary);
        }
        return next with { Revision = SHA256.HashData(bytes) };
    }

    private byte[]? Read()
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private CommandSnapshot Validate(CommandTemplate?[] templates, byte[]? revision, List<JsonElement>? rejected)
    {
        // 先统计全部身份（包括停用项），再决定是否注册，重复项不按声明顺序选赢家。
        var ids = new Dictionary<Guid, int>();
        var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in templates)
        {
            if (item is not null)
            {
                ids[item.Id] = ids.GetValueOrDefault(item.Id) + 1;
                names[item.Name] = names.GetValueOrDefault(item.Name) + 1;
            }
        }

        if (rejected is not null)
        {
            foreach (var element in rejected)
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }
                    if (property.NameEquals("name"))
                    {
                        var name = property.Value.GetString()!;
                        names[name] = names.GetValueOrDefault(name) + 1;
                    }
                    else if (property.NameEquals("id") && property.Value.TryGetGuid(out var id))
                    {
                        ids[id] = ids.GetValueOrDefault(id) + 1;
                    }
                }
            }
        }

        var issues = new List<CommandIssue>();
        var active = new List<AgentSlashCommand>();
        for (var index = 0; index < templates.Length; index++)
        {
            var item = templates[index];
            if (item is null)
            {
                issues.Add(new CommandIssue(index + 1, AppLangResourceKind.SlashInvalidFields));
            }
            else if (item.Id == Guid.Empty || ids[item.Id] != 1 || reserved.Contains(item.Id.ToString()))
            {
                issues.Add(new CommandIssue(index + 1, AppLangResourceKind.SlashInvalidId));
            }
            else if (reserved.Contains(item.Name) || names[item.Name] != 1)
            {
                issues.Add(new CommandIssue(index + 1, AppLangResourceKind.SlashNameConflict));
            }
            else if (!CommandManifest.IsName(item.Name))
            {
                issues.Add(new CommandIssue(index + 1, AppLangResourceKind.SlashInvalidName));
            }
            else if (item.Prompt.IsBlank() || item.Description.IsBlank())
            {
                issues.Add(new CommandIssue(index + 1, AppLangResourceKind.SlashMissingContent));
            }
            else if (!CommandManifest.IsIcon(item.Icon, out var icon))
            {
                issues.Add(new CommandIssue(index + 1, AppLangResourceKind.SlashInvalidIcon));
            }
            else if (item.Enabled)
            {
                active.Add(new AgentSlashCommand(item, icon));
            }
        }
        return new CommandSnapshot(templates, [.. active], [.. issues], revision);
    }
}
