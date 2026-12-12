using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Vesper.Localization;

namespace Vesper.Services;

/// <summary>每次写入独立的随机 nonce。认证数据绑定分段 ID，索引固定用空 ID，不能互换。</summary>
internal sealed class HistoryCipher : IDisposable
{
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int Header = NonceSize + TagSize;
    private readonly AesGcm _aes;

    internal HistoryCipher(string keyPath, bool create = false)
    {
        var key = create ? CreateKey(keyPath) : ReadKey(keyPath);
        try
        {
            _aes = new AesGcm(key, TagSize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public void Dispose() => _aes.Dispose();

    internal static InvalidDataException InvalidHistory(Exception? error = null) => new(AppLangResources.Get(AppLangResourceKind.DamagedHistoryFile), error);

    internal T Read<T>(string path, Guid id, JsonTypeInfo<T> type) where T : class
    {
        var encrypted = File.ReadAllBytes(path);
        if (encrypted.Length <= Header)
        {
            throw InvalidHistory();
        }

        var plain = new byte[encrypted.Length - Header];
        try
        {
            _aes.Decrypt(encrypted.AsSpan(0, NonceSize), encrypted.AsSpan(Header), encrypted.AsSpan(NonceSize, TagSize), plain, id.ToByteArray());
            return JsonSerializer.Deserialize(plain, type) ?? throw InvalidHistory();
        }
        catch (Exception ex) when (ex is AuthenticationTagMismatchException or JsonException)
        {
            throw InvalidHistory(ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    internal void Write<T>(string path, Guid id, T value, JsonTypeInfo<T> type)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(value, type);
        var encrypted = new byte[Header + plain.Length];
        try
        {
            var nonce = encrypted.AsSpan(0, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            _aes.Encrypt(nonce, plain, encrypted.AsSpan(Header), encrypted.AsSpan(NonceSize, TagSize), id.ToByteArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        WriteNew(path, encrypted);
    }

    private static byte[] ReadKey(string path)
    {
        try
        {
            var key = File.ReadAllBytes(path);
            return key.Length == KeySize ? key : throw InvalidHistory();
        }
        catch (FileNotFoundException e)
        {
            throw new InvalidDataException(AppLangResources.Get(AppLangResourceKind.MissingHistoryKey), e);
        }
    }

    private static byte[] CreateKey(string path)
    {
        var key = RandomNumberGenerator.GetBytes(KeySize);
        WriteNew(path, key);
        return key;
    }

    private static void WriteNew(string path, ReadOnlySpan<byte> data)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using var file = new FileStream(path, options);
        file.Write(data);
        file.Flush(flushToDisk: true);
    }
}
