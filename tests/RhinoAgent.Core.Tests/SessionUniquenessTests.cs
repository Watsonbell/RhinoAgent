using RhinoAgent.Core.Agent;
using RhinoAgent.Core.Bridge;
using RhinoAgent.Core.Config;
using Xunit;

namespace RhinoAgent.Core.Tests;

[Collection("WorkspaceGuard")]
public sealed class SessionUniquenessTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "RhinoAgentSessionTests_" + Guid.NewGuid().ToString("N")[..8]);

    public SessionUniquenessTests()
    {
        Directory.CreateDirectory(_tempDir);
        WorkspaceGuard.SetProjectFolder(null);
    }

    [Fact]
    public void CreateNewSession_ReusesExistingEmptyConversationInSameProject()
    {
        var store = new SessionStore(_tempDir);
        var orch = new MafAgentOrchestrator(store);
        var dirA = Path.Combine(_tempDir, "projA");
        var dirB = Path.Combine(_tempDir, "projB");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        var first = orch.CreateNewSession(AgentExecutionMode.SingleAgent, dirA, "projA");
        var again = orch.CreateNewSession(AgentExecutionMode.MultiAgentHandoff, dirA, "projA");

        Assert.Equal(first.Id, again.Id);
        Assert.Equal(AgentExecutionMode.MultiAgentHandoff, again.ExecutionMode);

        var other = orch.CreateNewSession(AgentExecutionMode.SingleAgent, dirB, "projB");
        Assert.NotEqual(first.Id, other.Id);
    }

    [Fact]
    public void CreateNewSession_WithPersistEmpty_AppearsInHistoryImmediately()
    {
        var store = new SessionStore(_tempDir);
        store.Configure([], null);
        var orch = new MafAgentOrchestrator(store);

        var created = orch.CreateNewSession(AgentExecutionMode.MultiAgentHandoff, null, "新项目", persistEmpty: true);
        Assert.Single(store.List());
        Assert.Equal(created.Id, store.List()[0].Id);

        // Repeated confirmation for the same project still yields a single empty conversation
        var again = orch.CreateNewSession(AgentExecutionMode.SingleAgent, null, "新项目", persistEmpty: true);
        Assert.Equal(created.Id, again.Id);
        Assert.Single(store.List());
    }

    [Fact]
    public void PersistedEmptySessions_AreDeduplicatedAndReused()
    {
        var store = new SessionStore(_tempDir);
        var dirA = Path.Combine(_tempDir, "projA");
        Directory.CreateDirectory(dirA);

        store.Save(new AgentSessionData { ProjectName = "projA", ProjectFolder = dirA });
        store.Save(new AgentSessionData { ProjectName = "projA", ProjectFolder = dirA });
        Assert.Equal(2, store.List().Count);

        var removed = store.RemoveDuplicateEmptySessions();
        Assert.Equal(1, removed);
        var kept = Assert.Single(store.List());

        var orch = new MafAgentOrchestrator(store);
        var reused = orch.CreateNewSession(AgentExecutionMode.SingleAgent, dirA, "projA");
        Assert.Equal(kept.Id, reused.Id);
    }

    [Fact]
    public void CreateNewSession_ReusesPersistedEmptyConversationFromHistory()
    {
        var store = new SessionStore(_tempDir);
        var dirA = Path.Combine(_tempDir, "projA");
        Directory.CreateDirectory(dirA);

        var existing = new AgentSessionData { ProjectName = "projA", ProjectFolder = dirA };
        store.Save(existing);

        var orch = new MafAgentOrchestrator(store);
        var reused = orch.CreateNewSession(AgentExecutionMode.SingleAgent, dirA, "projA");

        Assert.Equal(existing.Id, reused.Id);
        Assert.Single(store.List());
    }

    [Fact]
    public void SetProjectContext_DoesNotPersistEmptyConversation()
    {
        var store = new SessionStore(_tempDir);
        var orch = new MafAgentOrchestrator(store);
        var dirA = Path.Combine(_tempDir, "projA");
        Directory.CreateDirectory(dirA);

        orch.CreateNewSession(AgentExecutionMode.SingleAgent, null, null);
        orch.SetProjectContext(dirA, "projA");

        Assert.Empty(store.List());
    }

    [Fact]
    public void RemoveEmptySessions_CleansLegacyEmptyPlaceholders()
    {
        var store = new SessionStore(_tempDir);
        var dirA = Path.Combine(_tempDir, "projA");
        Directory.CreateDirectory(dirA);
        store.Save(new AgentSessionData { ProjectName = "projA", ProjectFolder = dirA });
        var real = new AgentSessionData { Title = "real", ProjectName = "projA", ProjectFolder = dirA };
        real.Transcript.Add(new AgentTranscriptItem { Role = "user", Content = "hi" });
        store.Save(real);

        var removed = store.RemoveEmptySessions();

        Assert.Equal(1, removed);
        var only = Assert.Single(store.List());
        Assert.Equal("real", only.Title);
    }

    [Fact]
    public async Task DeleteProjectAsync_RemovesOnlyThatProjectsHistory()
    {
        var sessionsDir = Path.Combine(_tempDir, "sessions");
        var store = new SessionStore(sessionsDir);
        var dirA = Path.Combine(_tempDir, "projA");
        var dirB = Path.Combine(_tempDir, "projB");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        var sessionA = new AgentSessionData { Title = "A1", ProjectName = "projA", ProjectFolder = dirA };
        sessionA.Transcript.Add(new AgentTranscriptItem { Role = "user", Content = "hello A" });
        var sessionB = new AgentSessionData { Title = "B1", ProjectName = "projB", ProjectFolder = dirB };
        sessionB.Transcript.Add(new AgentTranscriptItem { Role = "user", Content = "hello B" });
        store.Save(sessionA);
        store.Save(sessionB);

        var configPath = Path.Combine(_tempDir, "config", "config.json");
        var runtime = new AgentRuntimeImpl(configPath, sessionsDir);
        try
        {
            // 两个项目都先被选择过，各自的 RhinoAgent\sessions 目录才会进入历史扫描范围。
            var setB = await runtime.SetProjectFolderAsync(dirB);
            Assert.True(setB.Success);
            var set = await runtime.SetProjectFolderAsync(dirA);
            Assert.True(set.Success);

            var (deleted, currentFolder) = await runtime.DeleteProjectAsync(dirA, "projA");

            Assert.Equal(1, deleted);
            Assert.Equal(string.Empty, currentFolder);
            Assert.Equal(string.Empty, runtime.CurrentConfig.ProjectFolder);
            var remaining = Assert.Single(runtime.ListSessions());
            Assert.Equal("B1", remaining.Title);
            Assert.Equal("projB", remaining.ProjectName);
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    public void Dispose()
    {
        WorkspaceGuard.SetProjectFolder(null);
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }
}
