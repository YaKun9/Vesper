using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vesper.Localization;

namespace Vesper.Settings;

public static partial class CredentialVault
{
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    internal static void PopulateSecrets(AppSettings settings, string path, string keyPath)
    {
        var encrypted = File.ReadAllBytes(path);
        if (encrypted.Length <= NonceSize + TagSize)
        {
            throw new InvalidDataException(AppLangResources.Get(AppLangResourceKind.IncompleteCredentialVault));
        }

        var plainBytes = new byte[encrypted.Length - NonceSize - TagSize];
        using var aes = new AesGcm(ReadMasterKey(keyPath), TagSize);
        aes.Decrypt(encrypted.AsSpan(0, NonceSize), encrypted.AsSpan(NonceSize + TagSize),
            encrypted.AsSpan(NonceSize, TagSize), plainBytes);
        var payload = JsonSerializer.Deserialize(plainBytes, VaultJsonContext.Default.VaultPayload)
            ?? throw new InvalidDataException(AppLangResources.Get(AppLangResourceKind.EmptyCredentialVault));
        settings.Ai.ApiKey = payload.AiApiKey ?? string.Empty;
        foreach (var host in settings.Hosts)
        {
            if (payload.HostPasswords.TryGetValue(host.Id, out var pwd))
            {
                host.Password = pwd;
            }
        }
    }

    internal static void SaveSecrets(AppSettings settings, string path, string keyPath)
    {
        var payload = new VaultPayload
        {
            AiApiKey = settings.Ai.ApiKey,
            HostPasswords = settings
                .Hosts.Where(h => !string.IsNullOrEmpty(h.Password))
                .ToDictionary(h => h.Id, h => h.Password),
        };

        var json = JsonSerializer.Serialize(payload, VaultJsonContext.Default.VaultPayload);
        var plainBytes = Encoding.UTF8.GetBytes(json);
        var key = settings.CredentialRevision.HasValue ? ReadMasterKey(keyPath) : GetOrCreateMasterKey(keyPath);

        var output = new byte[NonceSize + TagSize + plainBytes.Length];
        var nonce = output.AsSpan(0, NonceSize);
        var tag = output.AsSpan(NonceSize, TagSize);
        var cipher = output.AsSpan(NonceSize + TagSize);

        RandomNumberGenerator.Fill(nonce);
        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plainBytes, cipher, tag);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(output);
        file.Flush(flushToDisk: true);
    }

    private static byte[] ReadMasterKey(string path)
    {
        var key = File.ReadAllBytes(path);
        return key.Length == KeySize
            ? key
            : throw new InvalidDataException(AppLangResources.Get(AppLangResourceKind.InvalidCredentialKeyLength));
    }

    private static byte[] GetOrCreateMasterKey(string path)
    {
        if (File.Exists(path))
        {
            return ReadMasterKey(path);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var key = RandomNumberGenerator.GetBytes(KeySize);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var file = new FileStream(path, options);
        file.Write(key);
        file.Flush(flushToDisk: true);
        return key;
    }

    internal sealed class VaultPayload
    {
        public string? AiApiKey { get; set; }
        public Dictionary<string, string> HostPasswords { get; set; } = [];
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(VaultPayload))]
    internal sealed partial class VaultJsonContext : JsonSerializerContext { }
}
