using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vesper.Services;

namespace Vesper.ViewModels;

public sealed partial class HostKeyConfirmation : ObservableObject
{
    [ObservableProperty]
    public partial HostKeyRequest? Request { get; private set; }

    internal async Task<HostKeyDecision> DecideAsync(HostKeyPrompt prompt, CancellationToken ct)
    {
        var request = new HostKeyRequest(prompt);
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ct.ThrowIfCancellationRequested();
                Request = request;
            }, DispatcherPriority.Normal, ct);
            return await request.Decision.WaitAsync(ct);
        }
        finally
        {
            // 退出时 UI 消息循环可能已停止。清除展示不应阻止握手完成，旧代通知也不能清除新请求。
            Dispatcher.UIThread.InvokeOrPost(() =>
            {
                if (Request?.ConnectionId == prompt.ConnectionId)
                {
                    Request = null;
                }
            });
        }
    }
}

public sealed partial class HostKeyRequest
{
    private readonly TaskCompletionSource<HostKeyDecision> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal HostKeyRequest(HostKeyPrompt prompt)
    {
        ConnectionId = prompt.ConnectionId;
        Endpoint = prompt.Expected.Endpoint;
        Algorithm = prompt.Algorithm;
        Fingerprint = prompt.Fingerprint;
        PreviousFingerprint = prompt.Expected.FingerprintSha256;
    }

    public string Endpoint { get; }
    public string Algorithm { get; }
    public string Fingerprint { get; }
    public string? PreviousFingerprint { get; }
    public bool IsReplacement => PreviousFingerprint is not null;
    internal long ConnectionId { get; }
    internal Task<HostKeyDecision> Decision => _decision.Task;

    [RelayCommand]
    private void Trust() => _decision.TrySetResult(HostKeyDecision.Trust);

    [RelayCommand]
    private void Cancel() => _decision.TrySetResult(HostKeyDecision.Cancel);
}

