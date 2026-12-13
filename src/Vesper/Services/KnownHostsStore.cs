using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vesper.Utilities;

namespace Vesper.Services;

public sealed record KnownHostEntry(string Host, int Port, long TrustRevision, byte[]? PublicKeyBase64, string? Algorithm, string? FingerprintSha256, DateTimeOffset? FirstTrustedUtc, DateTimeOffset? LastSeenUtc)
{
    [JsonIgnore]
    public string Endpoint => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";

    internal static KnownHostEntry Empty(string host, int port) => new(host.Trim().ToLowerInvariant(), port, 0, null, null, null, null, null);

    internal bool Matches(byte[] key) => PublicKeyBase64 is not null && CryptographicOperations.FixedTimeEquals(PublicKeyBase64, key);

    internal bool SameTrust(KnownHostEntry other) => TrustRevision == other.TrustRevision && (other.PublicKeyBase64 is { } key ? Matches(key) : PublicKeyBase64 is null);
}

internal sealed record HostKeyPrompt(long ConnectionId, KnownHostEntry Expected, string Algorithm, byte[] Key)
{
    internal string Fingerprint => KnownHostsStore.Fingerprint(Key);
}

internal sealed class TrustConflictException : IOException;

internal sealed class KnownHostsStore(string path)
{
    private static readonly Lock _writerLock = new();

    internal event Action<KnownHostEntry>? TrustRemoved;

    internal static KnownHostsStore Current { get; } = new(AppPaths.KnownHostsFile);

    internal static string Fingerprint(byte[] key) => "SHA256:" + Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('=');

    internal KnownHostEntry Lookup(string host, int port)
    {
        var endpoint = KnownHostEntry.Empty(host, port);
        return Read().GetValueOrDefault((endpoint.Host, port), endpoint);
    }

    internal KnownHostEntry[] Trusted() => [.. Read().Values.Where(e => e.PublicKeyBase64 is not null).OrderBy(e => e.Host).ThenBy(e => e.Port)];

    internal KnownHostEntry Approve(HostKeyPrompt prompt, CancellationToken ct)
    {
        var approved = Update(prompt.Expected, current =>
        {
            var next = checked(prompt.Expected.TrustRevision + 1);
            if (current.TrustRevision == next && current.Matches(prompt.Key))
            {
                return current;
            }
            if (!current.SameTrust(prompt.Expected))
            {
                throw new TrustConflictException();
            }

            var now = DateTimeOffset.UtcNow;
            return current with { TrustRevision = next, Algorithm = prompt.Algorithm, PublicKeyBase64 = prompt.Key, FingerprintSha256 = prompt.Fingerprint, FirstTrustedUtc = now, LastSeenUtc = now };
        }, ct);
        if (prompt.Expected.PublicKeyBase64 is not null)
        {
            TrustRemoved?.Invoke(prompt.Expected);
        }
        return approved;
    }

    internal void Revoke(KnownHostEntry expected)
    {
        Update(expected, current =>
        {
            if (!current.SameTrust(expected) || current.PublicKeyBase64 is null)
            {
                return current;
            }
            return KnownHostEntry.Empty(current.Host, current.Port) with { TrustRevision = checked(current.TrustRevision + 1) };
        }, CancellationToken.None);
        TrustRemoved?.Invoke(expected);
    }

    internal void Seen(KnownHostEntry expected, CancellationToken ct) => Update(expected, current => current.SameTrust(expected) ? current with { LastSeenUtc = DateTimeOffset.UtcNow } : current, ct);

    private Dictionary<(string, int), KnownHostEntry> Read()
    {
        List<KnownHostEntry> entries;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            entries = JsonSerializer.Deserialize(stream, KnownHostsJsonContext.Default.ListKnownHostEntry) ?? throw new JsonException();
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }

        var result = new Dictionary<(string, int), KnownHostEntry>();
        foreach (var entry in entries)
        {
            if (entry is null || entry.Host.IsBlank() || !entry.Host.EqualsOrdinal(entry.Host.Trim().ToLowerInvariant()) || entry.Port is < 1 or > 65535 || entry.TrustRevision < 1)
            {
                throw new JsonException("Invalid known host endpoint or revision.");
            }
            bool valid;
            if (entry.PublicKeyBase64 is { } key)
            {
                valid = key.Length > 0 && entry.Algorithm.HasValue() && entry.FingerprintSha256 == Fingerprint(key) && entry.FirstTrustedUtc.HasValue && entry.LastSeenUtc.HasValue;
            }
            else
            {
                valid = entry.Algorithm is null && entry.FingerprintSha256 is null && entry.FirstTrustedUtc is null && entry.LastSeenUtc is null;
            }
            if (!valid || !result.TryAdd((entry.Host, entry.Port), entry))
            {
                throw new JsonException("Invalid or duplicate known host record.");
            }
        }
        return result;
    }

    private KnownHostEntry Update(KnownHostEntry expected, Func<KnownHostEntry, KnownHostEntry> change, CancellationToken ct)
    {
        // 另一实例持有文件锁时，本进程可能已有写者在排队；关页仍可取消后续等待者。
        while (!_writerLock.TryEnter(20))
        {
            ct.ThrowIfCancellationRequested();
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            AppPaths.EnsureParentDirectory(path);
            using var writer = AcquireWriter(ct);
            var entries = Read();
            var endpoint = (expected.Host, expected.Port);
            var current = entries.GetValueOrDefault(endpoint) ?? KnownHostEntry.Empty(expected.Host, expected.Port);
            var updated = change(current);
            if (ReferenceEquals(current, updated))
            {
                return current;
            }

            entries[endpoint] = updated;
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            try
            {
                using (var stream = new FileStream(temporary, options))
                {
                    JsonSerializer.Serialize(stream, [.. entries.Values], KnownHostsJsonContext.Default.ListKnownHostEntry);
                }
                ct.ThrowIfCancellationRequested();
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
            return updated;
        }
        finally
        {
            _writerLock.Exit();
        }
    }

    private FileStream AcquireWriter(CancellationToken ct)
    {
        // 多实例短事务共享一个稳定的锁文件；只重试操作系统明确报告的锁竞争。
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            }
            catch (IOException e) when ((e.HResult & 0xffff) is 11 or 32 or 35)
            {
                ct.WaitHandle.WaitOne(20);
            }
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(List<KnownHostEntry>))]
internal sealed partial class KnownHostsJsonContext : JsonSerializerContext { }

