using Vesper.Localization;

namespace Vesper.Settings;

/// <summary>Where <see cref="AppSettings"/> keeps its JSON text.</summary>
public interface ISettingsStore
{
    /// <summary>The stored text, or null when nothing is stored yet.</summary>
    string? Read();

    /// <summary>Stores <paramref name="json"/> atomically; throws on IO/permission failure so explicit saves can report errors.</summary>
    void Write(string json);
    void PopulateSecrets(AppSettings settings);
    void SaveConfiguration(AppSettings settings);
}

/// <summary>Keeps the settings in a file (the desktop default).</summary>
public sealed class FileSettingsStore(string path, string? keyPath = null) : ISettingsStore
{
    /// <summary>The file.</summary>
    public string Path { get; } = path;

    private readonly string _keyPath = keyPath ?? System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vesper", ".vault.key");

    private string VaultPath(Guid revision) => System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(Path)!, $"credentials-{revision:N}.bin");

    public string? Read()
    {
        try { return File.ReadAllText(Path); }
        catch (FileNotFoundException) { return null; } // 尚未保存过配置。
        catch (DirectoryNotFoundException) { return null; } // 首次启动。
    }

    public void PopulateSecrets(AppSettings settings)
    {
        if (settings.CredentialRevision is { } revision)
        {
            CredentialVault.PopulateSecrets(settings, VaultPath(revision), _keyPath);
            return;
        }

        // 仅迁移旧格式；已有修订的配置绝不尝试其他密文。
        var legacy = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, "credentials.bin");
        if (File.Exists(legacy))
        {
            CredentialVault.PopulateSecrets(settings, legacy, _keyPath);
            SaveConfiguration(settings);
            File.Delete(legacy);
        }
    }

    public void SaveConfiguration(AppSettings settings)
    {
        var previous = settings.CredentialRevision;
        var next = Guid.NewGuid();
        var nextPath = VaultPath(next);
        try
        {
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
            System.Diagnostics.Trace.TraceWarning(
                AppLangResources.Format(AppLangResourceKind.LegacyCredentialCleanupFailed, e.Message));
        }
    }

    public void Write(string json) => WriteRevision(json, ReadRevision(json));

    private static Guid? ReadRevision(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty(nameof(AppSettings.CredentialRevision), out var id) &&
            id.ValueKind != System.Text.Json.JsonValueKind.Null ? id.GetGuid() : null;
    }

    private void WriteRevision(string json, Guid? expected)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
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
    /// <summary>The last text written, or null.</summary>
    public string? Json { get; set; }

    private string _apiKey = string.Empty;
    private Dictionary<string, string> _passwords = [];

    public void PopulateSecrets(AppSettings settings)
    {
        settings.Ai.ApiKey = _apiKey;
        foreach (var host in settings.Hosts)
        {
            if (_passwords.TryGetValue(host.Id, out var password))
            {
                host.Password = password;
            }
        }
    }

    public void SaveConfiguration(AppSettings settings)
    {
        _passwords = settings.Hosts.ToDictionary(h => h.Id, h => h.Password);
        _apiKey = settings.Ai.ApiKey;
        Write(settings.ToJson());
    }

    public string? Read() => Json;

    public void Write(string json) => Json = json;
}
