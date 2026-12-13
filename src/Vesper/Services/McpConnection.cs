using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Vesper.Localization;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

/// <summary>服务明确返回错误，有别于交付后断线导致的未知结果。</summary>
internal sealed class McpToolRejectedException() : InvalidOperationException(AppLangResources.Get(McpCallRejected));

/// <summary>只在用户确认后建立一个有明确所有者的传输。发现工具不会主动执行任何工具。</summary>
internal sealed class McpConnection(McpProfile profile, Action<McpConnection, bool> invalidated) : IAsyncDisposable
{
    private const string Version = "2025-11-25";
    private const int MaxResultLength = 16 * 1024;
    private readonly CancellationTokenSource _ending = new();
    private readonly McpContentFilter _filter = new(profile);
    private HttpClientTransport? _http;
    private Process? _process;
    private McpClient? _client;
    private IAsyncDisposable? _notifications;
    private Task? _drain;
    private long _version;
    private long _listed = -1;
    private int _disposed;

    // 后台通知先提升版本使旧工具失效。只有完整加载同一版清单后才能重新开放调用。
    internal bool Active => !_ending.IsCancellationRequested && Volatile.Read(ref _version) == Volatile.Read(ref _listed);
    internal bool SkippedSchemas { get; private set; }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        // 先取消调用，再退订通知并关闭协议客户端，最后释放底层传输或子进程。
        Revoke();
        try
        {
            if (_notifications is not null)
            {
                await _notifications.DisposeAsync().ConfigureAwait(false);
            }
            if (_client is not null)
            {
                await _client.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (_http is not null)
            {
                await _http.DisposeAsync().ConfigureAwait(false);
            }
            if (_process is { } process)
            {
                await StopProcessAsync(process).ConfigureAwait(false);
            }
            _ending.Dispose();
        }
    }

    internal void Revoke()
    {
        if (!_ending.IsCancellationRequested)
        {
            _ = _ending.CancelAsync();
        }
    }

    internal async Task<McpDefinition[]> OpenAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        profile.Validate(checkFiles: true);
        IClientTransport transport = profile.Transport == McpTransportKind.Stdio ? StartProcess() : OpenHttp();
        // 锁定带 initialize 和清单变更通知的会话协议，不自动降级到其他协议或旧 SSE 端点。
        var options = new McpClientOptions
        {
            ProtocolVersion = Version,
            ClientInfo = new Implementation { Name = "Vesper", Version = "1.0" },
            InitializationTimeout = TimeSpan.FromSeconds(12),
        };
        _client = await McpClient.CreateAsync(transport, options, cancellationToken: ct).ConfigureAwait(false);
        if (_client.NegotiatedProtocolVersion != Version || _client.ServerCapabilities.Tools is null)
        {
            throw new InvalidDataException(AppLangResources.Get(McpProtocolError));
        }
        _notifications = _client.RegisterNotificationHandler("notifications/tools/list_changed", (_, _) =>
        {
            Interlocked.Increment(ref _version);
            invalidated(this, true);
            return ValueTask.CompletedTask;
        });
        _ = WatchAsync(_client);
        return await ListAsync(ct).ConfigureAwait(false);
    }

    internal async Task<McpDefinition[]> ListAsync(CancellationToken ct)
    {
        var version = Interlocked.Increment(ref _version);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var definitions = new List<McpDefinition>();
        var bytes = 0;
        string? cursor = null;
        do
        {
            var page = await _client!.ListToolsAsync(new ListToolsRequestParams { Cursor = cursor }, ct).ConfigureAwait(false);
            foreach (var tool in page.Tools)
            {
                bytes += Encoding.UTF8.GetByteCount(tool.InputSchema.GetRawText());
                var overLimit = names.Count >= 512 || bytes > 1024 * 1024;
                if (overLimit || tool.Name.IsBlank() || tool.Name.Length > 128 || tool.Name.Any(char.IsControl) || !names.Add(tool.Name) || tool.Description?.Length > 4096)
                {
                    throw new InvalidDataException(AppLangResources.Get(McpInvalidCatalog));
                }
                if (McpInputSchema.Supports(tool.InputSchema) && _filter.CanPublish(tool))
                {
                    definitions.Add(new McpDefinition(profile, tool, _filter));
                }
            }
            cursor = page.NextCursor;
            if (cursor is not null && (cursors.Count >= 128 || !cursors.Add(cursor)))
            {
                throw new InvalidDataException(AppLangResources.Get(McpInvalidCatalog));
            }
        }
        while (cursor is not null);

        SkippedSchemas = definitions.Count != names.Count;
        ct.ThrowIfCancellationRequested();
        Volatile.Write(ref _listed, version);
        if (!Active)
        {
            throw new InvalidDataException(AppLangResources.Get(McpInvalidCatalog));
        }
        return [.. definitions];
    }

    internal async Task<string> CallAsync(McpTool tool, JsonElement arguments, CancellationToken ct)
    {
        var request = new CallToolRequestParams
        {
            Name = tool.ToolName,
            Arguments = arguments.EnumerateObject().ToDictionary(field => field.Name, field => field.Value.Clone(), StringComparer.Ordinal),
        };
        ct.ThrowIfCancellationRequested();
        if (!tool.IsCurrent)
        {
            throw new InvalidOperationException(AppLangResources.Get(McpStaleTool));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _ending.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        CallToolResult result;
        try
        {
            result = await _client!.CallToolAsync(request, timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (McpProtocolException)
        {
            throw new McpToolRejectedException();
        }
        catch (Exception)
        {
            // 请求可能已交付。废弃连接且不重发，也不把网络错误中可能回显的令牌发给模型。
            Revoke();
            invalidated(this, false);
            throw new InvalidOperationException(AppLangResources.Get(McpUncertain));
        }

        if (!tool.IsCurrent)
        {
            throw new InvalidOperationException(AppLangResources.Get(McpUncertain));
        }
        if (result.IsError == true)
        {
            throw new McpToolRejectedException();
        }

        return FormatResult(result, tool.ToolName);
    }

    private async Task WatchAsync(McpClient client)
    {
        try
        {
            await client.Completion.ConfigureAwait(false);
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0 && !_ending.IsCancellationRequested)
            {
                Revoke();
                invalidated(this, false);
            }
        }
    }

    private HttpClientTransport OpenHttp()
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        if (profile.Token.HasValue())
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", profile.Token);
        }
        _http = new HttpClientTransport(new HttpClientTransportOptions
        {
            Name = profile.Name,
            Endpoint = new Uri(profile.Endpoint),
            TransportMode = HttpTransportMode.StreamableHttp,
            MaxReconnectionAttempts = 0,
        }, http, ownsHttpClient: true);
        return _http;
    }

    private StreamClientTransport StartProcess()
    {
        // SDK 2.4.1 的 StdioClientTransport 在 Windows 包装 cmd /c。这里直接传参数并使用 SDK 的流传输。
        var start = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            FileName = profile.Program,
            WorkingDirectory = profile.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        // 子进程只接收用户明确配置的变量，不能继承 Vesper 进程环境中的凭据。
        start.Environment.Clear();
        foreach (var (name, value) in profile.Variables)
        {
            start.Environment[name] = value;
        }
        foreach (var argument in profile.Arguments)
        {
            start.ArgumentList.Add(argument);
        }

        _process = Process.Start(start) ?? throw new InvalidOperationException(AppLangResources.Get(McpConnectFailed));
        _drain = _process.StandardError.BaseStream.CopyToAsync(Stream.Null, _ending.Token);
        return new StreamClientTransport(_process.StandardInput.BaseStream, _process.StandardOutput.BaseStream);
    }

    private async Task StopProcessAsync(Process process)
    {
        using (process)
        {
            process.StandardInput.Close();
            using var grace = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
            try
            {
                await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (grace.IsCancellationRequested)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            if (_drain is not null)
            {
                await _drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private string FormatResult(CallToolResult result, string tool)
    {
        // 不加载图片、资源或链接。仅返回本次调用的脱敏文字或结构化 JSON。
        var output = new StringBuilder();
        foreach (var item in result.Content.OfType<TextContentBlock>())
        {
            if (output.Length > MaxResultLength)
            {
                break;
            }
            output.AppendLine(_filter.Redact(item.Text));
        }
        if (output.Length == 0 && result.StructuredContent is { } structured)
        {
            output.Append(_filter.Redact(structured));
        }
        if (output.Length > MaxResultLength)
        {
            output.Length = MaxResultLength;
            output.AppendLine().Append(AppLangResources.Get(McpTruncated));
        }
        return $"{AppLangResources.Format(McpResult, _filter.Redact(profile.Name), tool)}\n{(output.Length == 0 ? AppLangResources.Get(McpNoText) : output.ToString())}";
    }
}
