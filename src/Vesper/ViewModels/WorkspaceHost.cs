using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;

namespace Vesper.ViewModels;

public sealed record WorkspaceConnection(string Label, SshSessionService? Terminal, bool Selected);

/// <summary>每次打开菜单按主机配置和实际端点分组。终端标签只是该主机可显式选用的连接。</summary>
public sealed class WorkspaceHost
{
    private readonly SshSessionService[] _terminals;

    internal WorkspaceHost(HostTarget target, HostProfile? profile, ConversationTarget? binding, SshSessionService[] terminals)
    {
        Target = target;
        Profile = profile;
        Binding = binding;
        _terminals = terminals;
    }

    public ConversationTarget? Binding { get; }
    public string Name => Binding?.DisplayName ?? Profile?.Name ?? _terminals[0].HostName;
    public string Address => Binding?.Terminal.EndpointSummary ?? Profile?.EndpointSummary ?? _terminals[0].EndpointSummary;
    public string Label => $"{Name} · {Address}";
    public bool IsTerminal => Binding is { IsDedicated: false } || (Binding is null && Profile is null);
    public bool HasActions => Binding is not null || _terminals.Length > 0;
    public bool HasTerminals => _terminals.Length > 0;

    public WorkspaceConnection[] Connections
    {
        get
        {
            var connections = new List<WorkspaceConnection>();
            if (Profile is not null || Binding is { IsDedicated: true })
            {
                connections.Add(new WorkspaceConnection(AppLangResources.Get(AppLangResourceKind.WorkspaceDedicated), null, Binding is { IsDedicated: true, IsSelected: true }));
            }
            foreach (var terminal in _terminals)
            {
                var label = AppLangResources.Format(AppLangResourceKind.WorkspaceUseTerminal, terminal.DockTitle);
                connections.Add(new WorkspaceConnection(label, terminal, Binding is { IsSelected: true } && Binding.Terminal == terminal));
            }
            return [.. connections];
        }
    }

    internal HostTarget Target { get; }
    internal HostProfile? Profile { get; }

    internal bool Matches(string query)
    {
        return Name.ContainsIgnoreCase(query) || Address.ContainsIgnoreCase(query) || Profile?.Name.ContainsIgnoreCase(query) == true || _terminals.Any(terminal => terminal.DockTitle.ContainsIgnoreCase(query));
    }
}
