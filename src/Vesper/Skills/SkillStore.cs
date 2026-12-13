using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vesper.Localization;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Skills;

[JsonSourceGenerationOptions(RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(SkillDescriptor[]), TypeInfoPropertyName = "Index")]
internal sealed partial class SkillJsonContext : JsonSerializerContext { }

internal sealed record SkillPreferences(Guid[] Selected, bool AutoMatch, Guid[] Excluded);

internal sealed record SkillIndex(SkillDescriptor[] Items, byte[]? Revision);

/// <summary>新版本先写入独立目录。仅在索引替换成功后发布，新旧回合各自读取固定版本。</summary>
internal sealed class SkillStore(string root)
{
    private readonly string _index = Path.Combine(root, "index.json");

    internal SkillIndex Load()
    {
        var bytes = ReadIndex();
        if (bytes is null)
        {
            return new SkillIndex([], null);
        }
        var items = JsonSerializer.Deserialize(bytes, SkillJsonContext.Default.Index) ?? throw Invalid();
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item is null || item.Id == Guid.Empty || item.Revision == Guid.Empty || !ids.Add(item.Id) || !names.Add(item.Name))
            {
                throw Invalid();
            }
            if (!SkillManifest.ValidName(item.Name) || item.Description.IsBlank() || item.Tools.Any(tool => tool.IsBlank()) || item.Documents.Length is 0 or > SkillPackage.MaxFiles)
            {
                throw Invalid();
            }
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var total = 0;
            foreach (var document in item.Documents)
            {
                if (document is null || document.Bytes is <= 0 or > SkillPackage.MaxFileBytes || document.Digest.Length != 64 || !paths.Add(document.Path))
                {
                    throw Invalid();
                }
                if (paths.Count == 1 ? document.Path != SkillPackage.Entry : !SkillPackage.IsReference(document.Path))
                {
                    throw Invalid();
                }
                total += document.Bytes;
            }
            if (total > SkillPackage.MaxTotalBytes)
            {
                throw Invalid();
            }
        }
        return new SkillIndex(items, SHA256.HashData(bytes));
    }

    internal SkillIndex Save(SkillIndex expected, SkillDescriptor[] items, SkillPackage? package)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(items, SkillJsonContext.Default.Index);
        Directory.CreateDirectory(root);
        SkillPackage.ValidateDirectory(new DirectoryInfo(root));
        using var writer = new FileStream(_index + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var current = ReadIndex();
        if (current is null ? expected.Revision is not null : !SHA256.HashData(current).AsSpan().SequenceEqual(expected.Revision))
        {
            throw new IOException(AppLangResources.Get(SkillIndexChanged));
        }

        var temporary = $"{_index}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (package is not null)
            {
                Write(package);
            }
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, _index, overwrite: current is not null);
        }
        catch
        {
            if (package is not null)
            {
                Retire(package.Skill);
            }
            throw;
        }
        finally
        {
            File.Delete(temporary);
        }
        return new SkillIndex(items, SHA256.HashData(bytes));
    }

    internal string Read(SkillDescriptor skill, SkillDocument file)
    {
        SkillPackage.ValidateDirectory(new DirectoryInfo(root));
        SkillPackage.ValidateDirectory(new DirectoryInfo(SkillDirectory(skill)));
        SkillPackage.ValidateDirectory(new DirectoryInfo(VersionDirectory(skill)));
        return SkillPackage.Load(Path.Combine(VersionDirectory(skill), skill.Name), file);
    }

    internal void Retire(SkillDescriptor item)
    {
        try
        {
            SkillPackage.ValidateDirectory(new DirectoryInfo(root));
            SkillPackage.ValidateDirectory(new DirectoryInfo(SkillDirectory(item)));
            var version = new DirectoryInfo(VersionDirectory(item));
            if (version.Exists)
            {
                SkillPackage.ValidateDirectory(version);
                version.Delete(recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // 成功发布的索引不能回滚。旧目录不再被加载，回收失败单独报告。
            System.Diagnostics.Trace.TraceWarning(AppLangResources.Get(SkillCleanupFailed));
        }
    }

    private static JsonException Invalid() => new(AppLangResources.Get(SkillInvalidIndex));

    private string SkillDirectory(SkillDescriptor item) => Path.Combine(root, item.Id.ToString("N"));

    private string VersionDirectory(SkillDescriptor item) => Path.Combine(SkillDirectory(item), item.Revision.ToString("N"));

    private byte[]? ReadIndex()
    {
        try
        {
            return File.ReadAllBytes(_index);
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

    private void Write(SkillPackage package)
    {
        var item = package.Skill;
        var identifier = Directory.CreateDirectory(SkillDirectory(item));
        SkillPackage.ValidateDirectory(identifier);
        var version = Directory.CreateDirectory(VersionDirectory(item));
        SkillPackage.ValidateDirectory(version);
        var directory = Directory.CreateDirectory(Path.Combine(version.FullName, item.Name));
        SkillPackage.ValidateDirectory(directory);
        for (var i = 0; i < package.Files.Length; i++)
        {
            var path = Path.Combine(directory.FullName, item.Documents[i].Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            output.Write(package.Files[i]);
        }
    }
}
