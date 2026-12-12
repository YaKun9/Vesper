using System.Globalization;
using System.Text;

namespace Vesper.Services;

internal enum RemoteFileFailure
{
    Disconnected,
    AlreadyExists,
    NotText,
    TooLarge,
    Changed,
    InvalidPermissions,
    UnsupportedType,
    InvalidPath,
    TransferFailed,
}

public sealed record RemoteEntry(string Name, string Path, string Permissions, long Size, DateTime ModifiedUtc, bool IsDirectory, bool IsFile, bool IsLink)
{
    internal int Owner { get; init; }
    internal int Group { get; init; }
}

internal sealed class RemoteFileException(RemoteFileFailure failure, Exception? inner = null) : IOException(failure.ToString(), inner)
{
    internal RemoteFileFailure Failure { get; } = failure;
}

// 编辑快照随文件窗口绑定原连接。避免 record.ToString() 将文件内容写入诊断日志。
internal sealed class RemoteText(SftpWorkspace workspace, RemoteEntry entry, string text, bool hasBom)
{
    internal SftpWorkspace Workspace { get; } = workspace;
    internal RemoteEntry Entry { get; } = entry;
    internal string Path => Entry.Path;
    internal string Text { get; } = text;
    internal bool HasBom { get; } = hasBom;
}

/// <summary>
/// 单代 SFTP 工作区。远端始终用 POSIX 路径，所有 SSH.NET 对象都由 SshTransport 管理。
/// </summary>
internal sealed class SftpWorkspace(SshTransport.FileChannel channel, string home, string host, int port, CancellationToken lifetime)
{
    private const int MaxTextBytes = 1024 * 1024;
    private const int MaxLogBytes = 128 * 1024;
    private static readonly UTF8Encoding _strictUtf8 = new(false, true);
    // 多个标签可同时编辑同一远端文件。按端点和路径分片串行化提交，避免同进程内两个旧快照都通过检查。
    // 分片数量固定，防止长期运行时为访问过的每条路径永久保留锁。
    private static readonly SemaphoreSlim[] _mutations = [.. Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1))];

    internal string Home { get; } = home;
    internal bool IsCurrent => !lifetime.IsCancellationRequested && channel.IsCurrent;

    internal static string Join(string directory, string name)
    {
        ValidatePath(directory);
        if (!IsSafeName(name))
        {
            throw new RemoteFileException(RemoteFileFailure.InvalidPath);
        }
        return $"{directory.TrimEnd('/')}/{name}";
    }

    internal static string Parent(string directory)
    {
        ValidatePath(directory);
        var path = directory.TrimEnd('/');
        var index = path.LastIndexOf('/');
        return index <= 0 ? "/" : path[..index];
    }

    internal static bool IsSafeName(string name) => name is not ("" or "." or "..") && !name.Contains('/') && !name.Any(char.IsControl);

    internal bool BelongsTo(SshSessionService session) => IsCurrent && ReferenceEquals(this, session.OpenFiles());

    internal Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken ct)
    {
        var directory = path.Length > 1 ? path.TrimEnd('/') : path;
        return RunAsync(directory, async token =>
        {
            if (!(await channel.StatAsync(directory, token)).IsDirectory)
            {
                throw new RemoteFileException(RemoteFileFailure.UnsupportedType);
            }
            return await channel.ListAsync(directory, token);
        }, ct);
    }

    internal Task UploadAsync(Stream source, string path, CancellationToken ct)
    {
        return RunAsync(path, async token =>
        {
            var temporary = await StageAsync(source, path, replace: false, token);
            try
            {
                await channel.CommitUploadAsync(temporary, path, token);
            }
            catch
            {
                await channel.TryRemoveStageAsync(temporary);
                throw;
            }
            return true;
        }, ct, mutation: true);
    }

    internal Task DownloadAsync(string path, Stream target, CancellationToken ct)
    {
        return RunAsync(path, async token =>
        {
            var entry = await RequireFileAsync(path, token);
            await channel.DownloadAsync(entry, target, token);
            return true;
        }, ct);
    }

    internal Task<RemoteText> OpenTextAsync(string path, CancellationToken ct) => RunAsync(path, token => ReadTextAsync(path, token), ct);

    internal Task<string> ReadLogAsync(string path, CancellationToken ct)
    {
        return RunAsync(path, async token =>
        {
            var entry = await RequireFileAsync(path, token);
            var size = (int)Math.Min(entry.Size, MaxLogBytes);
            var bytes = await channel.ReadPrefixAsync(path, new byte[size], token);
            if (bytes.Length != size || await channel.StatAsync(path, token) != entry)
            {
                throw new RemoteFileException(RemoteFileFailure.Changed);
            }
            return Decode(bytes.Span, entry.Size > MaxLogBytes, out _);
        }, ct);
    }

    internal Task<RemoteText> SaveTextAsync(RemoteText original, string text, CancellationToken ct)
    {
        return RunAsync(original.Path, async token =>
        {
            if (!ReferenceEquals(this, original.Workspace))
            {
                throw new RemoteFileException(RemoteFileFailure.Changed);
            }
            if (original.Entry.Permissions.Length != 3)
            {
                // 不把特权位复制到新文件，也不静默丢弃它们。
                throw new RemoteFileException(RemoteFileFailure.UnsupportedType);
            }
            ValidateText(text);
            var preamble = original.HasBom ? Encoding.UTF8.Preamble : default;
            var length = _strictUtf8.GetByteCount(text);
            if (length > MaxTextBytes - preamble.Length)
            {
                throw new RemoteFileException(RemoteFileFailure.TooLarge);
            }
            // 上传和两次回读严格串行，复用同一缓冲区。只上传正文和 BOM，多留一字节检测回读时的增长。
            var size = preamble.Length + length;
            var buffer = new byte[Math.Max(size, (int)original.Entry.Size) + 1];
            preamble.CopyTo(buffer);
            _strictUtf8.GetBytes(text, buffer.AsSpan(preamble.Length));
            using var source = new MemoryStream(buffer, 0, size, writable: false);
            var temporary = await StageAsync(source, original.Path, replace: true, token);
            try
            {
                var saved = await PrepareReplacementAsync(temporary, original, text, buffer, token);
                token.ThrowIfCancellationRequested();
                channel.Replace(temporary, original.Path);
                return saved;
            }
            catch
            {
                await channel.TryRemoveStageAsync(temporary);
                throw;
            }
        }, ct, mutation: true);
    }

    internal Task SetPermissionsAsync(RemoteEntry entry, string permissions, CancellationToken ct)
    {
        return RunAsync(entry.Path, async token =>
        {
            if (permissions.Length != 3 || permissions.Any(c => c is < '0' or > '7'))
            {
                throw new RemoteFileException(RemoteFileFailure.InvalidPermissions);
            }
            // SSH.NET SetPermissions 接受 644 这样的十进制数字串，内部再按八进制拆位。
            await channel.SetPermissionsAsync(entry.Path, short.Parse(permissions, CultureInfo.InvariantCulture), entry, token);
            return true;
        }, ct, mutation: true);
    }

    private static void ValidatePath(string path)
    {
        if (!path.StartsWith('/') || path.Any(char.IsControl) || path.Split('/').Any(segment => segment is "." or ".."))
        {
            throw new RemoteFileException(RemoteFileFailure.InvalidPath);
        }
    }

    private static string Decode(ReadOnlySpan<byte> bytes, bool truncated, out bool hasBom, string? expected = null)
    {
        hasBom = bytes.StartsWith(Encoding.UTF8.Preamble);
        var content = hasBom ? bytes[Encoding.UTF8.Preamble.Length..] : bytes;
        if (expected is not null)
        {
            VerifyText(content, expected);
            return expected;
        }
        string text;
        if (truncated)
        {
            // 限读日志可能在 UTF-8 多字节字符中间结束，只忽略末尾未完成的字符。
            var count = _strictUtf8.GetDecoder().GetCharCount(content, flush: false);
            text = string.Create(count, content, static (chars, source) => _strictUtf8.GetDecoder().GetChars(source, chars, flush: false));
        }
        else
        {
            text = _strictUtf8.GetString(content);
        }
        ValidateText(text);
        return text;
    }

    // 保存时，临时文件与原件都有对应的字符串。分块核对，避免再生成两份完整的编辑快照。
    private static void VerifyText(ReadOnlySpan<byte> bytes, ReadOnlySpan<char> expected)
    {
        var decoder = _strictUtf8.GetDecoder();
        Span<char> buffer = stackalloc char[2048];
        var matches = true;
        while (!bytes.IsEmpty)
        {
            decoder.Convert(bytes, buffer, flush: true, out var consumed, out var written, out _);
            var chars = buffer[..written];
            ValidateText(chars);
            matches &= expected.StartsWith(chars);
            if (matches)
            {
                expected = expected[written..];
            }
            bytes = bytes[consumed..];
        }
        if (!matches || !expected.IsEmpty)
        {
            throw new RemoteFileException(RemoteFileFailure.Changed);
        }
    }

    private static void ValidateText(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            if (char.IsControl(c) && c is not ('\t' or '\r' or '\n'))
            {
                throw new RemoteFileException(RemoteFileFailure.NotText);
            }
        }
    }

    private async Task<RemoteEntry> RequireFileAsync(string path, CancellationToken ct)
    {
        var entry = await channel.StatAsync(path, ct);
        return entry.IsFile ? entry : throw new RemoteFileException(RemoteFileFailure.UnsupportedType);
    }

    private async Task<RemoteText> ReadTextAsync(string path, CancellationToken ct, (string Text, byte[] Buffer)? verify = null)
    {
        var entry = await RequireFileAsync(path, ct);
        if (entry.Size > MaxTextBytes)
        {
            throw new RemoteFileException(RemoteFileFailure.TooLarge);
        }
        // 只为刚核验的大小多读一个字节，检测打开期间的增长。
        var limit = (int)entry.Size + 1;
        var buffer = verify?.Buffer ?? new byte[limit];
        if (limit > buffer.Length)
        {
            throw new RemoteFileException(RemoteFileFailure.Changed);
        }
        var bytes = await channel.ReadPrefixAsync(path, buffer.AsMemory(0, limit), ct);
        if (bytes.Length > MaxTextBytes)
        {
            throw new RemoteFileException(RemoteFileFailure.TooLarge);
        }
        if (bytes.Length != entry.Size || await channel.StatAsync(path, ct) != entry)
        {
            throw new RemoteFileException(RemoteFileFailure.Changed);
        }
        var text = Decode(bytes.Span, false, out var hasBom, verify?.Text);
        return new RemoteText(this, entry, text, hasBom);
    }

    private async Task<string> StageAsync(Stream source, string path, bool replace, CancellationToken ct)
    {
        var parent = Parent(path);
        var isDirectory = replace ? (await channel.StatAsync(parent, ct)).IsDirectory : await channel.IsUploadDirectoryAsync(parent, path, ct);
        if (!isDirectory)
        {
            throw new RemoteFileException(RemoteFileFailure.UnsupportedType);
        }
        var temporary = Join(parent, $".vesper-{Guid.NewGuid():N}.tmp");
        await channel.StageAsync(source, temporary, ct);
        return temporary;
    }

    private async Task<RemoteText> PrepareReplacementAsync(string temporary, RemoteText original, string text, byte[] buffer, CancellationToken ct)
    {
        await channel.SetPermissionsAsync(temporary, short.Parse(original.Entry.Permissions, CultureInfo.InvariantCulture), original.Entry, ct);
        // POSIX 重命名保留临时文件的内容和属性。先回读核对，提交成功后只用替换路径的快照，不再发起可取消的读取。
        var saved = await ReadTextAsync(temporary, ct, (text, buffer));
        if (saved.HasBom != original.HasBom || saved.Entry.Permissions != original.Entry.Permissions
            || saved.Entry.Owner != original.Entry.Owner || saved.Entry.Group != original.Entry.Group)
        {
            throw new RemoteFileException(RemoteFileFailure.Changed);
        }
        // SFTP 没有跨客户端 CAS，原件的内容和元数据留到最后比对。
        var latest = await ReadTextAsync(original.Path, ct, (original.Text, buffer));
        if (latest.Entry != original.Entry || latest.HasBom != original.HasBom)
        {
            throw new RemoteFileException(RemoteFileFailure.Changed);
        }
        var entry = saved.Entry with { Name = original.Entry.Name, Path = original.Path };
        return new RemoteText(this, entry, saved.Text, saved.HasBom);
    }

    private async Task<T> RunAsync<T>(string path, Func<CancellationToken, Task<T>> operation, CancellationToken ct, bool mutation = false)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsCurrent)
        {
            throw new RemoteFileException(RemoteFileFailure.Disconnected);
        }
        ValidatePath(path);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime, ct);
        var token = cancellation.Token;
        var gate = _mutations[HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(host), port, path) & (_mutations.Length - 1)];
        try
        {
            if (mutation)
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
            }
            try
            {
                // SSH.NET 目前只为 chmod 和 POSIX rename 提供同步接口，禁止在 UI 线程上执行。
                var result = await Task.Run(() => operation(token), token).ConfigureAwait(false);
                // 写操作返回时服务器已确认提交。随后断线只能使窗口失效，不能撤销已完成的写入。
                return mutation || IsCurrent ? result : throw new RemoteFileException(RemoteFileFailure.Disconnected);
            }
            finally
            {
                if (mutation)
                {
                    gate.Release();
                }
            }
        }
        catch (RemoteFileException)
        {
            throw;
        }
        catch (Exception ex) when (!IsCurrent)
        {
            throw new RemoteFileException(RemoteFileFailure.Disconnected, ex);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DecoderFallbackException or EncoderFallbackException)
        {
            throw new RemoteFileException(RemoteFileFailure.NotText, ex);
        }
        catch (Exception ex)
        {
            throw new RemoteFileException(RemoteFileFailure.TransferFailed, ex);
        }
    }
}
