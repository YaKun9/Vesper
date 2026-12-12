using Vesper.Localization;
using Vesper.Models;
using Vesper.Utilities;

namespace Vesper.Settings;

/// <summary>Where <see cref="AppSettings"/> keeps its JSON text.</summary>
public interface ISettingsStore
{
    /// <summary>The stored text, or null when nothing is stored yet.</summary>
    string? Read();

    /// <summary>Stores <paramref name="json"/> atomically; throws on IO/permission failure so explicit saves can report errors.</summary>
    void Write(string json);
    void PopulateSecrets(AppSettings settings, AiSettings? legacy);
    void SaveConfiguration(AppSettings settings);
}

/// <summary>Keeps the settings in a file (the desktop default).</summary>
public sealed class FileSettingsStore(string path, string? keyPath = null) : ISettingsStore
{
    private readonly string _keyPath = keyPath ?? AppPaths.VaultKeyFile;

    /// <summary>The file.</summary>
    public string Path { get; } = path;

    public string? Read()
    {
        try
        {
            return File.ReadAllText(Path);
        }
        catch (FileNotFoundException)
        {
            return null;
        } // 尚未保存过配置。
        catch (DirectoryNotFoundException)
        {
            return null;
        } // 首次启动。
    }

    public void PopulateSecrets(AppSettings settings, AiSettings? legacy)
    {
        if (settings.CredentialRevision is { } revision)
        {
            CredentialVault.PopulateSecrets(settings, VaultPath(revision), _keyPath, legacy);
        }
        else if (settings.Ai.Services.Count != 0)
        {
            throw new InvalidDataException(AppLangResources.Get(AppLangResourceKind.IncompleteCredentialVault));
        }
    }

    public void SaveConfiguration(AppSettings settings)
    {
        var previous = settings.CredentialRevision;
        var next = Guid.NewGuid();
        var nextPath = VaultPath(next);
        try
        {
            // 新密文先持久化，配置文件再切换到新版本，避免读到尚未写完的凭据。
            CredentialVault.SaveSecrets(settings, nextPath, _keyPath);
            settings.CredentialRevision = next;
            WriteRevision(settings.ToJson(), previous); // 唯一提交点：此前旧配置和旧凭据始终配对可读。
        }
        catch
        {
            settings.CredentialRevision = previous;
            if (File.Exists(nextPath))
            {
                File.Delete(nextPath);
            }
            throw;
        }

        // 保存已提交。回收旧密文失败不能把已成功的保存伪装成失败。
        if (previous is not { } obsolete)
        {
            return;
        }
        try { File.Delete(VaultPath(obsolete)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning(AppLangResources.Format(AppLangResourceKind.PreviousCredentialRevisionCleanupFailed, e.Message));
        }
    }

    public void Write(string json) => WriteRevision(json, ReadRevision(json));

    private static Guid? ReadRevision(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty(nameof(AppSettings.CredentialRevision), out var id) && id.ValueKind != System.Text.Json.JsonValueKind.Null)
        {
            return id.GetGuid();
        }

        return null;
    }

    private string VaultPath(Guid revision)
    {
        var directory = System.IO.Path.GetDirectoryName(Path)!;
        return System.IO.Path.Combine(directory, $"credentials-{revision:N}.bin");
    }

    private void WriteRevision(string json, Guid? expected)
    {
        AppPaths.EnsureParentDirectory(Path);
        // 用独立锁文件保护版本检查和替换；拒绝旧偏好把配置指回已回收的密文。
        using var writer = new FileStream(Path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var current = Read();
        if ((current is null ? null : ReadRevision(current)) != expected)
        {
            throw new IOException(AppLangResources.Get(AppLangResourceKind.ConfigurationConflict));
        }

        var temporary = $"{Path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporary, json);
        File.Move(temporary, Path, overwrite: true);
    }
}

/// <summary>Keeps the settings in memory only, for tests and previews.</summary>
public sealed class MemorySettingsStore : ISettingsStore
{
    private Dictionary<Guid, string> _apiKeys = [];

    private Dictionary<string, (string Password, string Passphrase, string LegacyCredential)> _credentials = [];

    /// <summary>The last text written, or null.</summary>
    public string? Json { get; set; }

    public void PopulateSecrets(AppSettings settings, AiSettings? legacy)
    {
        CredentialVault.ApplyServiceKeys(settings.Ai, _apiKeys);
        foreach (var host in settings.Hosts)
        {
            if (_credentials.TryGetValue(host.Id, out var credential))
            {
                host.Password = credential.Password;
                host.PrivateKeyPassphrase = credential.Passphrase;
                host.LegacyCredential = credential.LegacyCredential;
            }
        }
    }

    public void SaveConfiguration(AppSettings settings)
    {
        var json = settings.ToJson();
        var keys = settings.Ai.Services.ToDictionary(service => service.ServiceId, service => service.ApiKey);
        _credentials = settings.Hosts.ToDictionary(h => h.Id, h => (h.Password, h.PrivateKeyPassphrase, h.LegacyCredential));
        _apiKeys = keys;
        Write(json);
    }

    public string? Read() => Json;

    public void Write(string json) => Json = json;
}
