using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;

namespace Vesper.Tests;

public sealed class ConversationHistoryTests
{
    [Fact]
    public async Task SingleHostIndexUpgradesWithoutRestoringAConnection()
    {
        var folder = Directory.CreateTempSubdirectory("vesper-history-");
        try
        {
            var store = new ConversationHistoryStore(folder.FullName);
            var id = Guid.NewGuid();
            var summary = new HistorySummary(id, "legacy", DateTimeOffset.UtcNow, false, false, null, null, null, HistoryState.Completed) { HostId = "original" };
            await store.Create(id).SaveAsync(summary);
            var upgraded = Assert.Single(await store.OpenAsync());
            Assert.Null(upgraded.Snapshot!.HostId);
            Assert.Equal("original", Assert.Single(upgraded.Snapshot.Targets!).HostId);
            await upgraded.SaveAsync(upgraded.Snapshot);
            var restored = Assert.Single(await new ConversationHistoryStore(folder.FullName).OpenAsync());
            Assert.Null(restored.Snapshot!.HostId);
            Assert.Equal("original", Assert.Single(restored.Snapshot.Targets!).HostId);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnconfirmedOperationSurvivesAQuestionAndTwoReopens(bool interrupted)
    {
        using var sessions = new SessionManager();
        var folder = Directory.CreateTempSubdirectory("vesper-history-");
        try
        {
            var store = new ConversationHistoryStore(folder.FullName);
            var history = store.Create(Guid.NewGuid());
            using (var original = new AgentConversation(sessions.Conversations, null, history))
            {
                original.Records.Begin(AgentChatMessage.CreateStatic(AgentMessageRole.User, "repair"));
                await original.Records.BeforeExecutionAsync();
                if (!interrupted)
                {
                    await original.Records.ExecutionFinishedAsync("unknown", submitted: true, completed: false);
                }
            }

            using (var reopened = await ReopenAsync())
            {
                reopened.Records.Begin(AgentChatMessage.CreateStatic(AgentMessageRole.User, "question"));
                reopened.Records.Finish(AgentChatMessage.CreateStatic(AgentMessageRole.Assistant, "answer"), HistoryState.Completed);
                await reopened.Records.FlushAsync();
            }

            using var restored = await ReopenAsync();
            restored.ResetChat();
            await restored.Records.FlushAsync();
            var cleared = Assert.Single(await store.OpenAsync());
            Assert.Equal(HistoryState.Idle, cleared.Snapshot!.State);
            Assert.Equal(0, cleared.Count);

            async Task<AgentConversation> ReopenAsync()
            {
                var saved = Assert.Single(await store.OpenAsync());
                Assert.Equal(HistoryState.Prepared, saved.Snapshot!.State);
                var item = new AgentConversation(sessions.Conversations, null, saved);
                await item.Records.LoadEarlierAsync();
                Assert.Equal(AppLangResources.Get(AppLangResourceKind.CommandResultUnknown), item.ChatMessages[^1].Text);
                Assert.Null(item.AgentSession);
                Assert.Null(item.PendingApproval);
                return item;
            }
        }
        finally
        {
            folder.Delete(true);
        }
    }
}
