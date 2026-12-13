using System.Security.Cryptography;
using System.Text;
using Vesper.Localization;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Skills;

public sealed record SkillDocument(string Path, string Digest, int Bytes);

/// <summary>索引只存描述、来源及文档摘要。来源仅用于用户核对和显式更新，运行时只读已导入的版本。</summary>
public sealed record SkillDescriptor(Guid Id, Guid Revision, string Name, string Description, string Version, string Source, string[] Tools, SkillDocument[] Documents, bool Enabled)
{
    public string VersionLabel => Version.HasValue() ? Version : Revision.ToString("N")[..8];
    public string ToolsLabel => Tools.Length == 0 ? AppLangResources.Get(SkillNoTools) : string.Join(", ", Tools);
    public string References => string.Join('\n', Documents.Skip(1).Select(file => file.Path));
}

internal sealed record SkillPackage(SkillDescriptor Skill, byte[][] Files)
{
    internal const string Entry = "SKILL.md";
    internal const int MaxFileBytes = 64 * 1024;
    internal const int MaxTotalBytes = 512 * 1024;
    internal const int MaxFiles = 64;
    private static readonly UTF8Encoding _utf8 = new(false, true);

    internal static SkillPackage Inspect(string path, SkillDescriptor? previous)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWithOrdinal(@"\\") || path.StartsWithOrdinal("//"))
        {
            throw Invalid();
        }
        var root = new DirectoryInfo(path);
        ValidateDirectory(root);
        var entry = new FileInfo(Path.Combine(root.FullName, Entry));
        var bytes = Read(entry);
        var manifest = SkillManifest.Parse(Decode(bytes), root.Name);
        if (previous is not null && previous.Name != manifest.Name)
        {
            throw new InvalidDataException(AppLangResources.Get(SkillDifferentName));
        }

        var documents = new List<SkillDocument> { Describe(Entry, bytes) };
        var files = new List<byte[]> { bytes };
        var total = bytes.Length;
        var references = new DirectoryInfo(Path.Combine(root.FullName, "references"));
        if (references.Exists)
        {
            Append(references, 1);
        }

        var skill = new SkillDescriptor(previous?.Id ?? Guid.NewGuid(), Guid.NewGuid(), manifest.Name, manifest.Description, manifest.Version, root.FullName, manifest.Tools, [.. documents], previous?.Enabled ?? true);
        return new SkillPackage(skill, [.. files]);

        void Append(DirectoryInfo directory, int depth)
        {
            ValidateDirectory(directory);
            if (depth > 6)
            {
                throw Invalid();
            }
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                if (item is DirectoryInfo folder)
                {
                    Append(folder, depth + 1);
                    continue;
                }
                if (!IsText(item.Name))
                {
                    continue;
                }
                var relative = Path.GetRelativePath(root.FullName, item.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (!IsReference(relative) || documents.Exists(file => file.Path.EqualsIgnoreCase(relative)))
                {
                    throw Invalid();
                }
                var data = Read((FileInfo)item);
                total += data.Length;
                if (total > MaxTotalBytes || files.Count >= MaxFiles)
                {
                    throw TooLarge();
                }
                _ = Decode(data);
                documents.Add(Describe(relative, data));
                files.Add(data);
            }
        }
    }

    internal static bool IsReference(string path)
    {
        if (!path.StartsWithOrdinal("references/") || path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl))
        {
            return false;
        }
        return path.Split('/').All(segment => segment is not ("" or "." or "..")) && IsText(path);
    }

    internal static string Load(string directory, SkillDocument document)
    {
        var path = directory;
        // 不接受来自模型的任意路径。索引已校验每个相对段，读取时再次拒绝被替换的目录和文件链接。
        foreach (var segment in document.Path.Split('/'))
        {
            ValidateDirectory(new DirectoryInfo(path));
            path = Path.Combine(path, segment);
        }
        var bytes = Read(new FileInfo(path));
        if (Describe(document.Path, bytes) != document)
        {
            throw new InvalidDataException(AppLangResources.Get(SkillChanged));
        }
        return Decode(bytes);
    }

    internal static void ValidateDirectory(DirectoryInfo directory)
    {
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0 || directory.LinkTarget is not null)
        {
            throw Invalid();
        }
    }

    private static bool IsText(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.EqualsIgnoreCase(".md") || extension.EqualsIgnoreCase(".txt");
    }

    private static SkillDocument Describe(string path, byte[] bytes) => new(path, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length);

    private static byte[] Read(FileInfo file)
    {
        if (!file.Exists || file.LinkTarget is not null || (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) != 0 || file.Length <= 0)
        {
            throw Invalid();
        }
        if (file.Length > MaxFileBytes)
        {
            throw TooLarge();
        }
        var bytes = new byte[file.Length];
        using var stream = file.OpenRead();
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
        {
            throw Invalid();
        }
        return bytes;
    }

    private static string Decode(byte[] bytes)
    {
        try
        {
            var text = _utf8.GetString(bytes).TrimStart('\uFEFF');
            if (text.Contains('\0'))
            {
                throw Invalid();
            }
            return text;
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException(AppLangResources.Get(SkillInvalidFile), ex);
        }
    }

    private static InvalidDataException Invalid() => new(AppLangResources.Get(SkillInvalidFile));

    private static InvalidDataException TooLarge() => new(AppLangResources.Get(SkillTooLarge));
}
