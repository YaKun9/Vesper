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
    private const string FilePrefix = "vesper-";
    private const string FileExtension = ".log";

    private readonly Lock _writeLock = new();
    private readonly string _directory;
    private StreamWriter? _writer;
    private DateOnly _currentDate;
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
        var safeException = exception is null ? null : SensitiveDataRedactor.Redact(exception.ToString());

        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                EnsureWriter(DateOnly.FromDateTime(now));
                if (_writer is null)
                {
                    return;
                }

                _writer.WriteLine($"[{timestamp}] [{levelTag}] [{safeSource}] {safeMessage}");
                if (safeException is not null)
                {
                    _writer.WriteLine(safeException);
                }
            }
            catch (Exception)
            {
                // 日志落盘失败（如磁盘满或目录只读）不得反向中断主流程或崩溃异常处理。
                CloseWriterCore();
            }
        }
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CloseWriterCore();
        }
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

    private void EnsureWriter(DateOnly date)
    {
        var needRoll = _writer is null || date != _currentDate || _writer.BaseStream.Length >= MaxFileBytes;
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
        // 启用 AutoFlush 确保崩溃兜底写入的最后一条异常栈在进程退出前立即落盘。
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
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
        _writer?.Dispose();
        _writer = null;
    }
}
