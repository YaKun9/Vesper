using System.Text.Json;
using Vesper.Models;
using Vesper.Services;
using Vesper.ViewModels;

namespace Vesper.Tests;

public sealed class AgentExtensionTests
{
    // 只在标准输入输出提供两类回显。真实工具及任何外部服务均不参与。
    private const string Service = """
        import json, os, sys
        secret = os.environ['MCP_CREDENTIAL']
        for line in sys.stdin:
            msg = json.loads(line)
            if 'id' not in msg:
                continue
            if msg['method'] == 'initialize':
                result = {'protocolVersion': '2025-11-25', 'capabilities': {'tools': {}}, 'serverInfo': {'name': 'fixture', 'version': '1'}}
            elif msg['method'] == 'tools/list':
                tools = [{'name': 'metrics', 'inputSchema': {'type': 'object'}}]
                for field in ('default', 'description', 'examples'):
                    entry = {field: [secret] if field == 'examples' else secret, 'type': 'string'}
                    tools.append({'name': field, 'inputSchema': {'type': 'object', 'properties': {'query': entry}}})
                result = {'tools': tools}
            elif msg['method'] == 'tools/call':
                result = {'content': [], 'structuredContent': {'count': 120, 'tags': ['ok', secret], 'ready': True, 'token_count': 123, 'access_token': 'return-value'}}
            else:
                raise ValueError(msg['method'])
            print(json.dumps({'jsonrpc': '2.0', 'id': msg['id'], 'result': result}), flush=True)
        """;

    [AvaloniaFact]
    public async Task StructuredResultKeepsNumbersAndRedactsEscapedSecrets()
    {
        using var manager = new SessionManager();
        var server = await ConnectAsync(manager);
        try
        {
            var chat = manager.Conversations.Current;
            chat.Mcp.Set(server, server.Tools[0], selected: true, diagnostics: false);
            var tool = Assert.Single(chat.Mcp.Capture());
            using var input = JsonDocument.Parse("{}");
            var output = await tool.CallAsync(input.RootElement, TestContext.Current.CancellationToken);
            using var result = JsonDocument.Parse(output[(output.IndexOf('\n') + 1)..]);
            Assert.Equal(120, result.RootElement.GetProperty("count").GetInt32());
            Assert.True(result.RootElement.GetProperty("ready").GetBoolean());
            Assert.Equal(123, result.RootElement.GetProperty("token_count").GetInt32());
            Assert.Equal("***", result.RootElement.GetProperty("access_token").GetString());
            Assert.Equal("***", result.RootElement.GetProperty("tags")[1].GetString());
        }
        finally
        {
            await server.DisconnectAsync();
        }
    }

    [AvaloniaFact]
    public async Task CatalogExcludesToolsWithCredentialsInNestedMetadata()
    {
        using var manager = new SessionManager();
        var server = await ConnectAsync(manager);
        try
        {
            Assert.Equal("metrics", Assert.Single(server.Tools).ToolName);
            Assert.NotEmpty(server.Error);
        }
        finally
        {
            await server.DisconnectAsync();
        }
    }

    [AvaloniaFact]
    public async Task BusyChatCanRevokeToolsWithoutExpandingAccessOrLosingAnUnrelatedApproval()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var agent = new OpsAgentService(manager);
        var chat = manager.Conversations.For(session);
        var server = await ConnectAsync(manager);
        try
        {
            var choice = new McpToolChoice(server, chat.Mcp, server.Tools[0]);
            await agent.AskAsync(chat, host.Ai, "question", AgentChatMessage.CreateStreamingAssistant(), TestContext.Current.CancellationToken);
            var pending = Assert.IsType<PendingApprovalItem>(chat.PendingApproval);
            Assert.False(choice.CanChangeAllowed);
            choice.Allowed = true;
            Assert.Same(pending, chat.PendingApproval);
            Assert.False(choice.Allowed);
            Assert.Empty(chat.Mcp.Capture());
            await agent.ResolveApprovalAsync(chat, host.Ai, pending, false, AgentChatMessage.CreateStreamingAssistant(), TestContext.Current.CancellationToken);
            var context = chat.AgentSession;
            Assert.NotNull(context);
            choice.Allowed = true;
            Assert.True(choice.Allowed);
            Assert.Same(context, chat.AgentSession);
            chat.IsAgentBusy = true;
            Assert.True(choice.CanChangeAllowed);
            Assert.False(choice.CanChangeDiagnostics);
            choice.Diagnostics = true;
            Assert.False(choice.Diagnostics);
            choice.Allowed = false;
            Assert.Empty(chat.Mcp.Capture());
            Assert.Null(chat.AgentSession);
            Assert.Empty(host.Commands);
        }
        finally
        {
            chat.IsAgentBusy = false;
            await server.DisconnectAsync();
        }
    }

    [Fact]
    public void OrdinaryVariablesStayVisibleWhileSecretsSurviveAnEncryptedRoundTrip()
    {
        var directory = Directory.CreateTempSubdirectory("vesper-mcp-");
        try
        {
            var editor = new McpEditor(null)
            {
                Name = "metrics",
                Transport = McpTransportKind.Stdio,
                Program = Environment.ProcessPath!,
                WorkingDirectory = directory.FullName,
            };
            editor.Variables.Add(new McpVariable { Name = "PYTHONUNBUFFERED", Value = "1", Secret = false });
            editor.Variables.Add(new McpVariable { Name = "MCP_CREDENTIAL", Value = "private-value" });
            var store = new McpSettingsStore(directory.FullName);
            store.Commit(Guid.Empty, new McpConfiguration(Guid.NewGuid(), [editor.Build()]));
            var settings = Assert.Single(store.Read().Servers);
            var restored = new McpEditor(settings);
            Assert.False(restored.Variables.Single(item => item.Name == "PYTHONUNBUFFERED").Secret);
            Assert.True(restored.Variables.Single(item => item.Name == "MCP_CREDENTIAL").Secret);
            Assert.Equal("count=120, flag 1, ***", new McpContentFilter(settings).Redact("count=120, flag 1, private-value"));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task SkillReloadKeepsContextUntilTheSelectedVersionChanges()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var catalog = manager.Conversations.Skills;
        var chat = manager.Conversations.New(null);
        var folder = host.Root.CreateSubdirectory("test-report");
        var path = Path.Join(folder.FullName, "SKILL.md");
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(path, "---\nname: test-report\ndescription: Read reports\n---\nReview the numbers.", ct);
        catalog.Open();
        var imported = await catalog.InspectAsync(folder.FullName, null);
        await catalog.ImportAsync(imported, null);
        try
        {
            chat.Skills.Add(imported.Skill);
            chat.Skills.BeforeTurn("question");
            await agent.AskAsync(chat, host.Ai, "question", AgentChatMessage.CreateStreamingAssistant(), ct);
            var context = chat.AgentSession;
            Assert.NotNull(context);
            catalog.Reload();
            chat.Skills.BeforeTurn("follow-up");
            Assert.Same(context, chat.AgentSession);
            var current = catalog.Find(imported.Skill.Id)!;
            await File.AppendAllTextAsync(path, " Compare the results.", ct);
            await catalog.ImportAsync(await catalog.InspectAsync(folder.FullName, current), current);
            chat.Skills.BeforeTurn("updated");
            Assert.Null(chat.AgentSession);
        }
        finally
        {
            await catalog.RemoveAsync(catalog.Find(imported.Skill.Id)!);
        }
    }

    private static async Task<McpServer> ConnectAsync(SessionManager manager)
    {
        var defaultProgram = OperatingSystem.IsWindows() ? "python.exe" : "python3";
        var program = Environment.GetEnvironmentVariable("VESPER_TEST_PYTHON") ?? defaultProgram;
        if (!Path.IsPathFullyQualified(program))
        {
            program = Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator).Select(directory => Path.Join(directory, program)).First(File.Exists);
        }
        var profile = new McpProfile
        {
            Id = Guid.NewGuid(),
            Revision = Guid.NewGuid(),
            Name = "test",
            Enabled = true,
            Transport = McpTransportKind.Stdio,
            Program = program,
            WorkingDirectory = AppContext.BaseDirectory,
            Arguments = ["-I", "-c", Service],
            Variables = new Dictionary<string, string> { ["PYTHONUNBUFFERED"] = "1", ["MCP_CREDENTIAL"] = "private\"value" },
        };
        var registry = manager.Conversations.Mcp;
        var server = new McpServer(registry, profile);
        registry.Servers.Add(server);
        await server.ConnectAsync(TestContext.Current.CancellationToken);
        Assert.True(server.Online, server.Error);
        return server;
    }
}
