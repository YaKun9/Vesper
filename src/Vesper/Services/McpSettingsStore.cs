using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vesper.Localization;
using Vesper.Utilities;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

public enum McpTransportKind
{
    StreamableHttp,
    Stdio,
}

internal sealed record McpProfile
{
    public required Guid Id { get; init; }
    public required Guid Revision { get; init; }
    public required string Name { get; init; }
    public required McpTransportKind Transport { get; init; }
    public bool Enabled { get; init; }
    public string Endpoint { get; init; } = string.Empty;
    public string Token { get; init; } = string.Empty;
    public string Program { get; init; } = string.Empty;
    public string WorkingDirectory { get; init; } = string.Empty;
    public string[] Arguments { get; init; } = [];
    public Dictionary<string, string> Variables { get; init; } = [];

    // 只记录用户主动取消机密标记的变量。已有配置和新变量默认保密，保存时整体加密。
    public HashSet<string> PublicVariables { get; init; } = [];

    // 不让 record 自动将凭据、参数及环境变量写入异常或日志。
    public override string ToString() => Name;

    internal void Validate(bool checkFiles)
    {
        if (Id == Guid.Empty || Revision == Guid.Empty || Name.IsBlank() || Name.Any(char.IsControl))
        {
            throw new InvalidDataException(AppLangResources.Get(McpInvalidName));
        }
        switch (Transport)
        {
            case McpTransportKind.StreamableHttp:
                if (!AiModelService.TryGetEndpoint(Endpoint, out _) || Token.Any(char.IsControl))
                {
                    throw new InvalidDataException(AppLangResources.Get(McpInvalidUrl));
                }
                break;
            case McpTransportKind.Stdio:
                var invalidPath = !Path.IsPathFullyQualified(Program) || !Path.IsPathFullyQualified(WorkingDirectory);
                if (invalidPath || (checkFiles && (!File.Exists(Program) || !Directory.Exists(WorkingDirectory))) || Arguments.Any(a => a is null || a.Contains('\0')))
                {
                    throw new InvalidDataException(AppLangResources.Get(McpInvalidProgram));
                }
                if (PublicVariables.Any(name => name is null || !Variables.ContainsKey(name)))
                {
                    throw new InvalidDataException(AppLangResources.Get(McpInvalidEnvironment));
                }
                var names = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                foreach (var (name, value) in Variables)
                {
                    if (name.IsBlank() || name.Contains('=') || name.Any(char.IsControl) || !names.Add(name) || value is null || value.Contains('\0'))
                    {
                        throw new InvalidDataException(AppLangResources.Get(McpInvalidEnvironment));
                    }
                }
                break;
            default:
                throw new InvalidDataException(AppLangResources.Get(McpInvalidStorage));
        }
    }
}

internal sealed record McpConfiguration(Guid Revision, McpProfile[] Servers);

[JsonSourceGenerationOptions(RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(McpConfiguration))]
[JsonSerializable(typeof(Dictionary<string, object?>), TypeInfoPropertyName = "Arguments")]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(List<object>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(decimal))]
internal sealed partial class McpJsonContext : JsonSerializerContext { }

/// <summary>服务和凭据共同加密、按修订原子替换，独立于聊天历史和模型密钥。</summary>
internal sealed class McpSettingsStore
{
    private readonly string _directory;
    private readonly string _key;
    private readonly string _file;

    internal McpSettingsStore(string? directory)
    {
        _directory = directory ?? Path.Combine(AppPaths.LocalDataDirectory, "mcp");
        _key = Path.Join(_directory, ".mcp.key");
        _file = Path.Join(_directory, "servers.bin");
    }

    internal McpConfiguration Read()
    {
        try
        {
            File.GetAttributes(_file);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new McpConfiguration(Guid.Empty, []);
        }
        try
        {
            using var cipher = new HistoryCipher(_key);
            var data = cipher.Read(_file, Guid.Empty, McpJsonContext.Default.McpConfiguration);
            var invalid = data.Revision == Guid.Empty || data.Servers.Any(s => s is null);
            if (invalid || data.Servers.DistinctBy(s => s.Id).Count() != data.Servers.Length || data.Servers.DistinctBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Count() != data.Servers.Length)
            {
                throw new InvalidDataException(AppLangResources.Get(McpInvalidStorage));
            }
            foreach (var server in data.Servers)
            {
                server.Validate(checkFiles: false);
            }
            return data;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException or JsonException)
        {
            throw new InvalidDataException(AppLangResources.Get(McpInvalidStorage), ex);
        }
    }

    internal void Commit(Guid expected, McpConfiguration next)
    {
        Directory.CreateDirectory(_directory);
        using var writer = new FileStream(_file + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (Read().Revision != expected)
        {
            throw new InvalidDataException(AppLangResources.Get(McpConfigChanged));
        }

        using var cipher = new HistoryCipher(_key, create: !File.Exists(_key));
        var temporary = Path.Combine(_directory, $"{next.Revision:N}.tmp");
        try
        {
            cipher.Write(temporary, Guid.Empty, next, McpJsonContext.Default.McpConfiguration);
            File.Move(temporary, _file, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
