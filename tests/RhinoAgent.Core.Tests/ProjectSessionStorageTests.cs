using System.Text.Json;
using RhinoAgent.Core.Agent;
using RhinoAgent.Core.Bridge;
using Xunit;

namespace RhinoAgent.Core.Tests;

[Collection("WorkspaceGuard")]
public sealed class ProjectSessionStorageTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "RhinoAgentProjectSessionTests_" + Guid.NewGuid().ToString("N")[..8]);

    public ProjectSessionStorageTests()
    {
        Directory.CreateDirectory(_tempDir);
        WorkspaceGuard.SetProjectFolder(null);
    }

    [Fact]
    public void SessionStore_SavesIntoProjectRhinoAgentSessionsFolder()
    {
        var project = Path.Combine(_tempDir, "projectA");
        Directory.CreateDirectory(project);
        var legacy = Path.Combine(_tempDir, "legacy");
        var store = new SessionStore(legacy);
        store.Configure([project], project);

        var session = new AgentSessionData { Title = "P1", ProjectFolder = project, ProjectName = "projectA" };
        session.Transcript.Add(new AgentTranscriptItem { Role = "user", Content = "hello" });
        store.Save(session);

        var expected = Path.Combine(project, "RhinoAgent", "sessions", session.Id + ".json");
        Assert.True(File.Exists(expected));
        Assert.False(File.Exists(Path.Combine(legacy, session.Id + ".json")));
        Assert.Single(store.List());
    }

    [Fact]
    public void Configure_ReadsHistoryAlreadyPresentInProjectFolder()
    {
        var project = Path.Combine(_tempDir, "projectCopied");
        var sessionsDir = Path.Combine(project, "RhinoAgent", "sessions");
        Directory.CreateDirectory(sessionsDir);

        var data = new AgentSessionData { Title = "Copied History" };
        data.Transcript.Add(new AgentTranscriptItem { Role = "user", Content = "hi" });
        File.WriteAllText(Path.Combine(sessionsDir, data.Id + ".json"), JsonSerializer.Serialize(data));

        var store = new SessionStore(Path.Combine(_tempDir, "legacy"));
        store.Configure([project], project);

        var summary = Assert.Single(store.List());
        Assert.Equal("Copied History", summary.Title);
        Assert.Equal(Path.GetFullPath(project), summary.ProjectFolder);

        var loaded = store.Load(data.Id);
        Assert.NotNull(loaded);
        Assert.Equal(Path.GetFullPath(project), loaded!.ProjectFolder);
    }

    [Fact]
    public async Task SetProjectFolder_LoadsThatFoldersHistory()
    {
        var project = Path.Combine(_tempDir, "projectWithHistory");
        var sessionsDir = Path.Combine(project, "RhinoAgent", "sessions");
        Directory.CreateDirectory(sessionsDir);
        var data = new AgentSessionData { Title = "Existing Work" };
        data.Transcript.Add(new AgentTranscriptItem { Role = "user", Content = "hi" });
        File.WriteAllText(Path.Combine(sessionsDir, data.Id + ".json"), JsonSerializer.Serialize(data));

        var runtime = new AgentRuntimeImpl(Path.Combine(_tempDir, "config", "config.json"));
        try
        {
            var (ok, _) = await runtime.SetProjectFolderAsync(project);
            Assert.True(ok);

            var summary = Assert.Single(runtime.ListSessions());
            Assert.Equal("Existing Work", summary.Title);
            Assert.Equal(Path.GetFullPath(project), summary.ProjectFolder);
            Assert.Contains(Path.GetFullPath(project), runtime.CurrentConfig.KnownProjectFolders);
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
