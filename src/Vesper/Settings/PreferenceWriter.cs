using Avalonia.Threading;

namespace Vesper.Settings;

/// <summary>仅合并可替代的界面偏好。计时器和配置对象留在 UI 线程，后台只接收序列化好的不可变快照。</summary>
internal sealed class PreferenceWriter
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly AppSettings _settings;
    private readonly ISettingsStore _store;
    private Task _writing = Task.CompletedTask;

    internal PreferenceWriter(AppSettings settings, ISettingsStore store)
    {
        _settings = settings;
        _store = store;
        _timer.Tick += OnTick;
    }

    internal void Schedule()
    {
        _timer.Stop();
        _timer.Start();
    }

    internal void Commit(bool includeCredentials, AppSettings? candidate = null)
    {
        // 只有显式保存必须等在途替换完成。后台任务不回调 UI，提交失败仍保留未写出的偏好。
        _writing.GetAwaiter().GetResult();
        var settings = candidate ?? _settings;
        if (includeCredentials)
        {
            _store.SaveConfiguration(settings);
        }
        else
        {
            _store.Write(settings.ToJson());
        }
        _timer.Stop();
    }

    internal Task FlushAsync()
    {
        if (_timer.IsEnabled)
        {
            _timer.Stop();
            var previous = _writing;
            var json = _settings.ToJson();
            _writing = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                try
                {
                    _store.Write(json);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // 只读目录或修订冲突不能阻断窗口操作。显式保存的失败仍由调用方报告。
                    System.Diagnostics.Trace.TraceWarning(e.Message);
                }
            });
        }
        return _writing;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        // 慢磁盘只有一份在写，下一次只取最新状态。
        if (_writing.IsCompleted)
        {
            _ = FlushAsync();
        }
    }
}
