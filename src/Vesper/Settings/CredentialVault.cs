using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Utilities;

namespace Vesper.Settings;

/// <summary>
/// 本地敏感凭据（AI API Key、主机 SSH 密码与私钥口令）的 AES-256-GCM 加密读写器，将凭据与明文配置文件隔离存放。
/// </summary>
/// <remarks>
/// <para>
/// <b>落盘格式</b>：每个修订文件（<c>credentials-{revision:N}.bin</c>）按连续字节流存放
/// <c>[12B Nonce][16B GCM Tag][Ciphertext]</c>，其中明文为 <see cref="VaultPayload"/> 的 UTF-8 JSON（走源生成
/// <see cref="VaultJsonContext"/> 以满足 Native AOT）。
/// </para>
/// <para>
/// <b>主密钥与权限</b>：32 字节主密钥独立存放在 <c>.vault.key</c>，所有修订版本共用同一主密钥但每次写入重新生成随机
/// Nonce；在非 Windows 平台上创建密钥文件时通过 <c>UnixCreateMode</c> 直接以 <c>0600</c> 落盘，消除“先宽权限创建再
/// chmod”的暴露窗口。
/// </para>
/// <para>
/// <b>修订轮换与旧文件清理</b>：由 <see cref="FileSettingsStore.SaveConfiguration"/> 驱动两阶段提交——先以
/// <see cref="FileMode.CreateNew"/> 写出新 <see cref="AppSettings.CredentialRevision"/> 对应的密文并强制刷盘，再在锁文件保护下
/// 原子切换主配置中的修订号；仅当主配置提交成功后才尽力删除旧修订文件（清理失败仅记告警，不回滚已提交的配置），
/// 确保任意时机中断都不会出现主配置与凭据密文版本错配或半写入文件。
/// </para>
/// </remarks>
public static partial class CredentialVault
{
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    internal static void PopulateSecrets(AppSettings settings, string path, string keyPath, AiSettings? legacy)
    {
        var encrypted = File.ReadAllBytes(path);
        if (encrypted.Length <= NonceSize + TagSize)
        {
            throw new InvalidDataException(AppLangResources.Get(AppLangResourceKind.IncompleteCredentialVault));
        }

        // 文件依次存放 nonce、认证标签和密文；先校验认证标签，再解析明文。
        var plainBytes = new byte[encrypted.Length - NonceSize - TagSize];
        using var aes = new AesGcm(ReadMasterKey(keyPath), TagSize);
        aes.Decrypt(encrypted.AsSpan(0, NonceSize), encrypted.AsSpan(NonceSize + TagSize), encrypted.AsSpan(NonceSize, TagSize), plainBytes);
        var payload = JsonSerializer.Deserialize(plainBytes, VaultJsonContext.Default.VaultPayload) ?? throw new InvalidDataException(AppLangResources.Get(AppLangResourceKind.EmptyCredentialVault));
        if (legacy is not null)
        {
            if (payload.AiApiKeys is not null)
            {
                throw new InvalidDataException(AppLangResources.Get(AppLangResourceKind.IncompleteCredentialVault));
            }
            legacy.ApiKey = payload.AiApiKey ?? string.Empty;
        }
        else
        {
            ApplyServiceKeys(settings.Ai, payload.AiApiKeys);
        }
        foreach (var host in settings.Hosts)
        {
            if (payload.HostPasswords.TryGetValue(host.Id, out var password))
            {
                // 旧版只有一个凭据槽。配置了私钥的主机必须由用户确认用途，不能把口令发给远端。
                if (payload.HostPrivateKeyPassphrases is null && host.PrivateKeyPath.HasValue())
                {
                    host.LegacyCredential = password;
                }
                else
                {
                    host.Password = password;
                }
            }
            if (payload.HostPrivateKeyPassphrases is { } passphrases && passphrases.TryGetValue(host.Id, out var passphrase))
            {
                host.PrivateKeyPassphrase = passphrase;
            }
            if (payload.LegacyHostCredentials.TryGetValue(host.Id, out var pending))
            {
                host.LegacyCredential = pending;
            }
        }
    }

    internal static void ApplyServiceKeys(AiCatalog catalog, Dictionary<Guid, string>? keys)
    {
        if (keys is null || keys.Count != catalog.Services.Count)
        {
            throw new InvalidDataException(AppLangResources.Get(AppLangResourceKind.IncompleteCredentialVault));
        }
        foreach (var service in catalog.Services)
        {
            if (!keys.TryGetValue(service.ServiceId, out var key) || key is null)
            {
                throw new InvalidDataException(AppLangResources.Get(AppLangResourceKind.IncompleteCredentialVault));
            }
            service.ApiKey = key;
        }
    }

    internal static void SaveSecrets(AppSettings settings, string path, string keyPath)
    {
        var payload = new VaultPayload
        {
            AiApiKeys = settings.Ai.Services.ToDictionary(service => service.ServiceId, service => service.ApiKey),
            HostPasswords = settings.Hosts.Where(h => h.Password.IsNotEmpty()).ToDictionary(h => h.Id, h => h.Password),
            HostPrivateKeyPassphrases = settings.Hosts.Where(h => h.PrivateKeyPassphrase.IsNotEmpty()).ToDictionary(h => h.Id, h => h.PrivateKeyPassphrase),
            LegacyHostCredentials = settings.Hosts.Where(h => h.LegacyCredential.IsNotEmpty()).ToDictionary(h => h.Id, h => h.LegacyCredential),
        };

        var plainBytes = JsonSerializer.SerializeToUtf8Bytes(payload, VaultJsonContext.Default.VaultPayload);
        // 已有凭据版本时必须使用原密钥；缺失不能用新密钥掩盖。
        var key = settings.CredentialRevision.HasValue ? ReadMasterKey(keyPath) : GetOrCreateMasterKey(keyPath);

        var output = new byte[NonceSize + TagSize + plainBytes.Length];
        var nonce = output.AsSpan(0, NonceSize);
        var tag = output.AsSpan(NonceSize, TagSize);
        var cipher = output.AsSpan(NonceSize + TagSize);

        // 多个版本共用主密钥；每次加密都重新生成 nonce，不能复用旧版本的值。
        RandomNumberGenerator.Fill(nonce);
        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plainBytes, cipher, tag);
        }

        AppPaths.EnsureParentDirectory(path);
        // 使用 CreateNew 禁止覆盖既有修订文件，并在切换主配置指针前强制刷盘。
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(output);
        file.Flush(flushToDisk: true);
    }

    private static byte[] ReadMasterKey(string path)
    {
        var key = File.ReadAllBytes(path);
        if (key.Length != KeySize)
        {
            throw new InvalidDataException(AppLangResources.Get(AppLangResourceKind.InvalidCredentialKeyLength));
        }

        return key;
    }

    private static byte[] GetOrCreateMasterKey(string path)
    {
        if (File.Exists(path))
        {
            return ReadMasterKey(path);
        }

        AppPaths.EnsureParentDirectory(path);
        var key = RandomNumberGenerator.GetBytes(KeySize);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            // 创建时就限制为当前用户可读写，避免密钥先以更宽的权限落盘。
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var file = new FileStream(path, options);
        file.Write(key);
        file.Flush(flushToDisk: true);
        return key;
    }

    internal sealed class VaultPayload
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AiApiKey { get; set; }
        public Dictionary<Guid, string>? AiApiKeys { get; set; }
        public Dictionary<string, string> HostPasswords { get; set; } = [];
        public Dictionary<string, string>? HostPrivateKeyPassphrases { get; set; }
        public Dictionary<string, string> LegacyHostCredentials { get; set; } = [];
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(VaultPayload))]
    internal sealed partial class VaultJsonContext : JsonSerializerContext { }
}
