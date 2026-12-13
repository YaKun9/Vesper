using Avalonia.Threading;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Tests;

public sealed class AgentWorkPlanTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RehearsalOnlyUsesCurrentConnections(bool manual)
    {
        await using var oldHost = await LoopbackHost.StartAsync();
        await using var newHost = await LoopbackHost.StartAsync();
        using var sessions = new SessionManager();
        var chat = sessions.Conversations.New(null);
        var source = sessions.CreateAiSession(oldHost.Profile);
        var destination = sessions.CreateAiSession(newHost.Profile);
        chat.Targets.Add(source);
        chat.Targets.Add(destination);
        await oldHost.ConnectAsync(source);
        await newHost.ConnectAsync(destination);
        var oldSite = chat.Targets.Items[0];
        var newSite = chat.Targets.Items[1];
        chat.Plan.SetStage(WorkStage.Migration);
        var rehearsal = chat.Plan.Migration;
        rehearsal.Source = oldSite;
        rehearsal.Destination = newSite;
        rehearsal.Scope = "site";
        Record(oldSite, "disk_usage");
        Record(newSite, "system_overview");
        Assert.True(rehearsal.HasInventory);
        rehearsal.BackupChecked = true;
        rehearsal.IncrementChecked = true;
        Assert.Equal(AppLangResources.Get(WorkspaceMigrationSwitch), rehearsal.Status);
        if (manual)
        {
            sessions.Conversations.SetManual(destination, true);
            sessions.Conversations.SetManual(destination, false);
            Assert.True(chat.Plan.Resume());
        }
        else
        {
            destination.Disconnect();
            await newHost.ConnectAsync(destination);
        }
        Dispatcher.UIThread.RunJobs();

        Assert.False(rehearsal.HasInventory);
        Assert.False(rehearsal.BackupChecked);
        Assert.False(rehearsal.IncrementChecked);
        Assert.Equal(AppLangResources.Get(WorkspaceMigrationInventory), rehearsal.Status);
        Assert.DoesNotContain(AppLangResources.Get(WorkspaceMigrationSwitch), rehearsal.Instructions);
        Assert.Equal(2, chat.Plan.Evidence.Count);
        Record(newSite, "system_overview");
        Assert.Equal(AppLangResources.Get(WorkspaceMigrationBackup), rehearsal.Status);
    }

    [AvaloniaFact]
    public void LatestResultWinsForEachCheckAndTarget()
    {
        using var sessions = new SessionManager();
        var chat = sessions.Conversations.New(null);
        chat.Targets.Add(sessions.CreateAiSession(new HostProfile { Name = "A" }));
        chat.Targets.Add(sessions.CreateAiSession(new HostProfile { Name = "B" }));
        var a = chat.Targets.Items[0];
        var b = chat.Targets.Items[1];
        var plan = chat.Plan;
        plan.SetStage(WorkStage.Diagnosis);
        Record(a, "memory_usage");
        Record(a, "disk_usage");
        Record(b, "memory_usage");
        plan.SetStage(WorkStage.Verify);
        Record(a, "memory_usage", success: false);
        Record(b, "memory_usage");
        Assert.Contains(AppLangResources.Get(WorkspaceMissingCheck), plan.Note);
        Record(a, "memory_usage");
        Assert.Contains(AppLangResources.Get(WorkspaceMissingCheck), plan.Note);
        Record(a, "disk_usage");
        Assert.Equal(AppLangResources.Get(WorkspaceDone), plan.Summary);
        Record(b, "memory_usage", success: false);
        Assert.Contains(AppLangResources.Get(WorkspaceMissingCheck), plan.Note);
        Record(b, "memory_usage");
        Assert.Equal(AppLangResources.Get(WorkspaceDone), plan.Summary);
        Assert.Equal(9, plan.Evidence.Count);
    }

    [AvaloniaFact]
    public void ReadingDuringRepairDoesNotClaimExecution()
    {
        using var sessions = new SessionManager();
        var session = sessions.CreateSession(new HostProfile());
        var chat = sessions.Conversations.For(session);
        var target = Assert.Single(chat.Targets.Items);
        chat.Plan.SetStage(WorkStage.Repair);
        Record(target, "disk_usage");
        Assert.DoesNotContain(AppLangResources.Get(WorkspaceVerifyNeeded), chat.Plan.Note);
        Record(target, "printf test", policy: WorkspaceApproval);
        Assert.Contains(AppLangResources.Get(WorkspaceVerifyNeeded), chat.Plan.Note);
    }

    [AvaloniaFact]
    public async Task PausingAQueuedChangeReleasesTheEndpointUntilResumed()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var sessions = new SessionManager();
        var agent = new OpsAgentService(sessions);
        var session = sessions.CreateSession(host.Profile);
        var chat = sessions.Conversations.For(session);
        await host.ConnectAsync(session);
        var original = AppSettings.Current.Ai;
        var ct = TestContext.Current.CancellationToken;
        try
        {
            AppSettings.Current.Ai = AiCatalog.FromSettings(host.Ai);
            Assert.True(sessions.TryGrantFullAccess(Assert.IsType<FullAccessRequest>(sessions.CaptureFullAccess())));
            var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = AgentChatMessage.CreateStreamingAssistant();
            answer.ToolCalls.CollectionChanged += (_, _) => queued.TrySetResult();
            Task turn;
            using (await AgentCommandQueue.AcquireAsync(session.Target, ct))
            {
                turn = agent.AskAsync(chat, host.Ai, "request", answer, ct);
                await queued.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                chat.Plan.Pause();
            }

            // 另一个会话通过主机别名访问同一端点，无需等待前一个对话恢复。
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using (await AgentCommandQueue.AcquireAsync(session.Target with { Id = "alias" }, timeout.Token))
            {
                Assert.Empty(host.Commands);
                Assert.False(turn.IsCompleted);
            }
            Assert.True(chat.Plan.Resume());
            await turn.WaitAsync(TimeSpan.FromSeconds(5), ct);
            answer.Complete();
            Assert.Equal("printf vesper-test\n", host.Commands);
        }
        finally
        {
            chat.CancelAgentTurn();
            AppSettings.Current.Ai = original;
        }
    }

    private static void Record(ConversationTarget target, string action, bool success = true, AppLangResourceKind policy = WorkspaceRead)
    {
        var plan = target.Owner.Plan;
        plan.BeginTurn(continuation: false);
        WorkCheck? check = policy == WorkspaceRead ? new WorkCheck("run_readonly_probe", action) : null;
        var item = plan.Start(Guid.NewGuid(), "call", TargetIdentity.Capture(target), target.Summary, action, policy, check);
        plan.Report(item, success, "fixture");
        plan.FinishTurn(HistoryState.Completed);
    }
}
