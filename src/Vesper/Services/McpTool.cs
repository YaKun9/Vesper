using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Protocol;
using Vesper.Localization;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

/// <summary>历史只保留选择引用。重新连接或工具清单变化后仍须由用户确认本次可用范围。</summary>
internal sealed record McpToolRef(Guid ServiceId, string ToolName, string Fingerprint, bool AllowInDiagnostics = false);

internal sealed class McpDefinition
{
    internal McpDefinition(McpProfile profile, Tool tool, McpContentFilter filter)
    {
        ToolName = tool.Name;
        ServiceName = filter.Redact(profile.Name);
        Description = filter.Redact(tool.Description ?? string.Empty);
        Schema = tool.InputSchema.Clone();
        var descriptor = $"{profile.Revision:N}\n{ToolName}\n{Description}\n{Schema.GetRawText()}\n{tool.OutputSchema?.GetRawText()}";
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(descriptor)));
        Reference = new McpToolRef(profile.Id, ToolName, fingerprint);
        // 原名称可能包含不同供应商不接受的字符。稳定别名与显示名、远端调用名分开。
        Name = $"mcp_{profile.Id:N}_{fingerprint[..20]}";
    }

    internal string Name { get; }
    internal string ToolName { get; }
    internal string ServiceName { get; }
    internal string Description { get; }
    internal JsonElement Schema { get; }
    internal McpToolRef Reference { get; }
}

/// <summary>当前对话已允许的一次目录快照。实际发出调用仍由编排层逐条审批。</summary>
internal sealed class McpTool(McpDefinition definition, McpConnection connection, McpSelection selection, bool allowInDiagnostics)
{
    private static readonly McpJsonContext _json = new(new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = 16,
    });

    internal string Name => definition.Name;
    internal string ToolName => definition.ToolName;
    internal string ServiceName => definition.ServiceName;
    internal string Description => $"{ServiceName} · {ToolName}. {definition.Description}";
    internal JsonElement Schema => definition.Schema;
    internal McpToolRef Reference { get; } = definition.Reference with { AllowInDiagnostics = allowInDiagnostics };
    internal bool AllowInDiagnostics => Reference.AllowInDiagnostics;
    internal bool IsCurrent => connection.Active && selection.Contains(this);

    internal static JsonElement Arguments(IDictionary<string, object?>? args)
    {
        var values = args is null ? [] : new Dictionary<string, object?>(args, StringComparer.Ordinal);
        return JsonSerializer.SerializeToElement(values, _json.Arguments);
    }

    internal AIFunction CreateFunction(Func<JsonElement, CancellationToken, Task<string>> invoke) => new Function(this, invoke);

    internal void Validate(JsonElement arguments)
    {
        if (!IsCurrent)
        {
            throw new InvalidOperationException(AppLangResources.Get(McpStaleTool));
        }
        if (!McpInputSchema.Accepts(Schema, arguments))
        {
            throw new InvalidOperationException(AppLangResources.Get(McpInvalidArguments));
        }
    }

    // 参数结构已在生成审批卡时校验。续接时核对原参数和授权，交付前由连接复核目录版本。
    internal Task<string> CallAsync(JsonElement arguments, CancellationToken ct) => connection.CallAsync(this, arguments, ct);

    private sealed class Function(McpTool tool, Func<JsonElement, CancellationToken, Task<string>> invoke) : AIFunction
    {
        public override string Name => tool.Name;
        public override string Description => tool.Description;
        public override JsonElement JsonSchema => tool.Schema;

        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            return await invoke(Arguments(arguments), cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>会话独占授权，连接生命周期和配置由注册表管理。</summary>
internal sealed class McpSelection : IDisposable
{
    private volatile McpTool[] _tools = [];

    internal McpSelection(AgentConversation owner, McpToolRef[]? saved = null)
    {
        Owner = owner;
        References = saved ?? [];
        Owner.Manager.Mcp.Revoked += OnRevoked;
    }

    internal event Action<bool>? Changed;

    internal AgentConversation Owner { get; }

    internal McpToolRef[] References { get; private set; }
    internal int Count => _tools.Length;

    public void Dispose()
    {
        Owner.Manager.Mcp.Revoked -= OnRevoked;
        _tools = [];
    }

    internal bool Contains(McpTool tool) => Array.IndexOf(_tools, tool) >= 0;

    internal McpTool[] Capture() => [.. _tools.Where(t => t.IsCurrent)];

    internal bool Set(McpServer server, McpDefinition definition, bool selected, bool diagnostics)
    {
        if (server.Connection is not { Active: true } connection || !server.Tools.Contains(definition))
        {
            return false;
        }

        var key = definition.Reference;
        var current = Array.Find(_tools, item => item.Reference.ServiceId == key.ServiceId && item.ToolName == key.ToolName);
        if (selected ? current?.AllowInDiagnostics == diagnostics : current is null)
        {
            return true;
        }

        // 不能在回合中扩大可调用范围。撤销和缩小诊断权限仍要立刻生效。
        var revoked = !selected || current?.AllowInDiagnostics == true;
        if (!revoked && !Owner.CanChangeModel)
        {
            return false;
        }
        var others = _tools.Where(item => item.Reference.ServiceId != key.ServiceId || item.ToolName != key.ToolName);
        var remembered = References.Where(item => item.ServiceId != key.ServiceId || item.ToolName != key.ToolName);
        var replacement = new McpTool(definition, connection, this, diagnostics);
        _tools = selected ? [.. others, replacement] : [.. others];
        References = selected ? [.. remembered, replacement.Reference] : [.. remembered];
        Changed?.Invoke(revoked);
        return true;
    }

    private void OnRevoked(Guid serviceId, bool forget)
    {
        if (References.Length == 0)
        {
            return;
        }
        var enabled = _tools;
        _tools = [.. enabled.Where(item => item.Reference.ServiceId != serviceId)];
        var previous = References.Length;
        if (forget)
        {
            References = [.. References.Where(item => item.ServiceId != serviceId)];
        }
        if (_tools.Length != enabled.Length || previous != References.Length)
        {
            Changed?.Invoke(_tools.Length != enabled.Length);
        }
    }
}
