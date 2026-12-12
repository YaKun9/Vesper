using System.Globalization;
using System.Text;
using Vesper.Models;
using Vesper.Utilities;

namespace Vesper.Services;

/// <summary>
/// 轻量脱敏滚动文件日志器：按本地日期写入 <c>%AppData%/Vesper/logs/vesper-yyyy-MM-dd.log</c>，
/// 单文件超过 10 MiB 自动编号切分，并自动清理超过 14 天的历史日志。
/// 所有内容在落盘前均强制经过 <see cref="SensitiveDataRedactor.Redact"/> 脱敏，避免泄漏凭据。
/// </summary>
public sealed class AppLogFile : IDisposable
{
    private const long MaxFileBytes = 10 * 1024 * 1024;
    private const int RetentionDays = 14;
    private const int MaxPendingLines = 256;
    private const string FilePrefix = "vesper-";
    private const string FileExtension = ".log";

    private readonly Lock _queueLock = new();
    private readonly Lock _writeLock = new();
    private readonly string _directory;
    private List<(DateOnly Date, string Text)> _pending = [];
    private List<(DateOnly Date, string Text)> _batch = [];
    private StreamWriter? _writer;
    private long _length;
    private DateOnly _currentDate;
    private bool _scheduled;
    private bool _disposed;

    public AppLogFile(string? directory = null)
    {
        _directory = directory ?? DefaultDirectory;
    }

    public static string DefaultDirectory { get; } = AppPaths.LogsDirectory;

    public static AppLogFile Current { get; } = new();

    public void Write(string source, string message, LogLevel level = LogLevel.Info, Exception? exception = null)
    {
        var now = DateTime.Now;
        var timestamp = now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        var levelTag = FormatLevel(level);
        var safeSource = SensitiveDataRedactor.Redact(source);
        var safeMessage = SensitiveDataRedactor.Redact(message);
        var line = $"[{timestamp}] [{levelTag}] [{safeSource}] {safeMessage}";
        if (exception is not null)
        {
            line += Environment.NewLine + SensitiveDataRedactor.Redact(exception.ToString());
        }

        lock (_queueLock)
        {
            if (_disposed)
            {
                return;
            }

            _pending.Add((DateOnly.FromDateTime(now), line));
            if (level is not (LogLevel.Warning or LogLevel.Error) && _pending.Count < MaxPendingLines)
            {
                if (!_scheduled)
                {
                    _scheduled = true;
                    _ = Task.Run(() => Drain(scheduled: true));
                }
                return;
            }
        }

        // 崩溃和指纹告警返回前必须落盘。积压达到上限时由生产者协助排空，不丢弃旧记录。
        Drain(scheduled: false);
    }

    public void Dispose()
    {
        lock (_queueLock)
        {
            _disposed = true;
        }
        Drain(scheduled: false, close: true);
    }

    private static string FormatLevel(LogLevel level)
    {
        return level switch
        {
            LogLevel.Info => "INFO",
            LogLevel.Success => "OK",
            LogLevel.Warning => "WARN",
            LogLevel.Error => "ERROR",
            LogLevel.Agent => "AGENT",
            _ => "INFO",
        };
    }

    private void Drain(bool scheduled, bool close = false)
    {
        // 先取文件写锁再出队，普通日志、告警和退出收尾按入队顺序提交。
        lock (_writeLock)
        {
            lock (_queueLock)
            {
                if (scheduled)
                {
                    _scheduled = false;
                }
                (_batch, _pending) = (_pending, _batch);
            }

            if (_batch.Count > 0)
            {
                try
                {
                    // 批首核对共享文件实际长度。批内按 UTF-8 和换行字节计数，跨卷前关闭旧流。
                    _length = _writer?.BaseStream.Length ?? 0;
                    foreach (var (date, text) in _batch)
                    {
                        EnsureWriter(date);
                        _writer!.WriteLine(text);
                        _length += Encoding.UTF8.GetByteCount(text) + Environment.NewLine.Length;
                    }
                    _writer!.Flush();
                }
                catch (Exception)
                {
                    // 日志落盘失败不得反向中断主流程或崩溃异常处理。
                    CloseWriterCore();
                }
                _batch.Clear();
            }

            if (close)
            {
                CloseWriterCore();
            }
        }
    }

    private void EnsureWriter(DateOnly date)
    {
        var needRoll = _writer is null || date != _currentDate || _length >= MaxFileBytes;
        if (!needRoll)
        {
            return;
        }

        var dateChanged = _writer is null || date != _currentDate;
        CloseWriterCore();
        Directory.CreateDirectory(_directory);
        if (dateChanged)
        {
            PruneExpiredLogs(date);
        }

        _currentDate = date;
        var path = ResolveWritablePath(date);
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _length = stream.Length;
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private string ResolveWritablePath(DateOnly date)
    {
        var stamp = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var basePath = Path.Combine(_directory, $"{FilePrefix}{stamp}{FileExtension}");
        if (!File.Exists(basePath) || new FileInfo(basePath).Length < MaxFileBytes)
        {
            return basePath;
        }

        for (var index = 1; ; index++)
        {
            var candidate = Path.Combine(_directory, $"{FilePrefix}{stamp}.{index}{FileExtension}");
            if (!File.Exists(candidate) || new FileInfo(candidate).Length < MaxFileBytes)
            {
                return candidate;
            }
        }
    }

    private void PruneExpiredLogs(DateOnly today)
    {
        var cutoff = today.AddDays(-RetentionDays);
        foreach (var path in Directory.EnumerateFiles(_directory, $"{FilePrefix}*{FileExtension}"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (name.Length < FilePrefix.Length + 10)
            {
                continue;
            }

            // 生成器只写 .1、.2 等十进制序号，带前导零的同名前缀备份不属于分卷。
            var suffix = name.AsSpan(FilePrefix.Length + 10);
            if (!suffix.IsEmpty && (suffix is not ['.', >= '1' and <= '9', ..] || !int.TryParse(suffix[1..], NumberStyles.None, CultureInfo.InvariantCulture, out _)))
            {
                continue;
            }

            var datePart = name.AsSpan(FilePrefix.Length, 10);
            if (DateOnly.TryParseExact(datePart, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate) && fileDate < cutoff)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception)
                {
                    // 历史日志被外部工具占用时跳过，待下次启动再清理。
                }
            }
        }
    }

    private void CloseWriterCore()
    {
        var writer = _writer;
        _writer = null;
        try
        {
            writer?.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 设备写满时，关闭日志流本身也可能再次刷新失败。
        }
    }
}
