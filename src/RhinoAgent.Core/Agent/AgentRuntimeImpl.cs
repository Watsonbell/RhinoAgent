using System.Text;
using ModelContextProtocol.Protocol;
using RhinoAgent.Core.Bridge;
using RhinoAgent.Core.Config;
using RhinoAgent.Core.Llm;
using RhinoAgent.Core.Mcp;

namespace RhinoAgent.Core.Agent;

/// <summary>
/// Concrete IAgentRuntime instantiated inside the isolated AssemblyLoadContext,
/// powered by Microsoft Agent Framework (Microsoft.Agents.AI + Workflows) and MCP.
/// </summary>
public sealed class AgentRuntimeImpl : IAgentRuntime
{
    private readonly ConfigStore _configStore;
    private readonly SessionStore _sessionStore;
    private readonly MafAgentOrchestrator _orchestrator;
    private readonly SemaphoreSlim _startGate = new(1, 1);

    private AgentConfig _currentConfig;
    private McpBridgeHost? _mcpHost;

    public AgentRuntimeImpl() : this(null, null)
    {
    }

    public AgentRuntimeImpl(string? customConfigPath) : this(customConfigPath, null)
    {
    }

    public AgentRuntimeImpl(string? customConfigPath, string? customSessionsDir)
    {
        _configStore = new ConfigStore(customConfigPath);
        _currentConfig = _configStore.Load();
        _currentConfig.Normalize();

        var sessionsDir = customSessionsDir;
        if (string.IsNullOrWhiteSpace(sessionsDir) && !string.IsNullOrWhiteSpace(customConfigPath))
        {
            var cfgParent = Path.GetDirectoryName(customConfigPath);
            if (!string.IsNullOrWhiteSpace(cfgParent))
                sessionsDir = Path.Combine(cfgParent, "sessions");
        }

        _sessionStore = new SessionStore(sessionsDir);
        _sessionStore.Configure(_currentConfig.KnownProjectFolders, _currentConfig.ProjectFolder);
        _sessionStore.RemoveEmptySessions();
        _orchestrator = new MafAgentOrchestrator(_sessionStore);
        WorkspaceGuard.SetProjectFolder(_currentConfig.ProjectFolder);
        _orchestrator.CreateNewSession(
            _currentConfig.ExecutionMode,
            _currentConfig.ProjectFolder,
            SessionStore.DeriveProjectName(_currentConfig.ProjectFolder));
    }

    public string ConfigPath => _configStore.ConfigPath;
    public string ActiveSessionId => _orchestrator.ActiveSessionId;
    public AgentConfig CurrentConfig => _currentConfig;
    public bool IsMcpRunning => _mcpHost?.IsRunning == true;
    public bool IsHttpServerRunning => _mcpHost?.IsHttpServerRunning == true;
    public string HttpEndpointUrl => _mcpHost?.HttpEndpointUrl ?? string.Empty;
    public string HttpServerError => _mcpHost?.HttpServerError ?? string.Empty;

    public async Task EnsureStartedAsync(IRhinoBridge bridge, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _mcpHost ??= new McpBridgeHost(bridge);
            await _mcpHost.StartAsync(
                _currentConfig.EnableLocalMcpHttpServer,
                _currentConfig.LocalMcpHttpPort,
                ct).ConfigureAwait(false);
        }
        finally
        {
            _startGate.Release();
        }
    }

    public async Task UpdateConfigAsync(AgentConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Normalize();
        // The UI holds a snapshot of config; keep the project-folder registry authoritative.
        config.KnownProjectFolders = (_currentConfig.KnownProjectFolders ?? [])
            .Concat(config.KnownProjectFolders ?? [])
            .ToList();
        _currentConfig = config;
        _configStore.Save(_currentConfig);
        _sessionStore.Configure(_currentConfig.KnownProjectFolders, _currentConfig.ProjectFolder);
        WorkspaceGuard.SetProjectFolder(_currentConfig.ProjectFolder);
        _orchestrator.SetProjectContext(
            _currentConfig.ProjectFolder,
            SessionStore.DeriveProjectName(_currentConfig.ProjectFolder));
        if (_mcpHost is { IsRunning: true })
        {
            await _mcpHost.ConfigureHttpEndpointAsync(
                _currentConfig.EnableLocalMcpHttpServer,
                _currentConfig.LocalMcpHttpPort,
                ct).ConfigureAwait(false);
        }
    }

    public Task RecordActiveUsageAsync(AgentExecutionMode? mode = null, CancellationToken ct = default)
    {
        var active = _currentConfig.GetActiveProfile();
        _currentConfig.TouchUsage(active.Id, active.Provider, mode ?? _currentConfig.ExecutionMode);
        _configStore.Save(_currentConfig);
        return Task.CompletedTask;
    }

    public Task<(bool Success, string Message)> TestConnectionAsync(LlmProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return LlmClientFactory.Create(profile).TestConnectionAsync(ct);
    }

    public Task<string> RunTurnAsync(string userMessage, Action<AgentUiEvent> onEvent, CancellationToken ct = default)
        => RunTurnAsync(userMessage, [], onEvent, ct);

    public async Task<string> RunTurnAsync(
        string userMessage,
        IReadOnlyList<UserImageAttachment> images,
        Action<AgentUiEvent> onEvent,
        CancellationToken ct = default)
    {
        var client = _mcpHost?.Client
            ?? throw new InvalidOperationException("MCP Client is not started yet.");

        var originalMessage = userMessage;

        // 1) Slash commands (including /记住, /质检 and custom Skills)
        var slash = SlashCommands.Parse(userMessage, _currentConfig, _currentConfig.ProjectFolder);
        if (slash.Handled)
        {
            if (slash.Reply != null)
            {
                onEvent(new AgentUiEvent(AgentEventKind.Status, "执行本地命令"));
                onEvent(new AgentUiEvent(AgentEventKind.TextDelta, slash.Reply, AgentAuthor: "RhinoAgent"));
                onEvent(new AgentUiEvent(AgentEventKind.Completed, Text: slash.Reply, AgentAuthor: "RhinoAgent"));
                _orchestrator.AppendLocalExchange(originalMessage, slash.Reply);
                return slash.Reply;
            }
            if (slash.BuiltInTool != null)
            {
                onEvent(new AgentUiEvent(AgentEventKind.Status, $"执行命令：{slash.BuiltInTool}"));
                var res = await client.CallToolAsync(slash.BuiltInTool,
                    slash.ToolArgs ?? new Dictionary<string, object?>(), cancellationToken: ct).ConfigureAwait(false);
                var reply = ExtractToolResultText(res);
                onEvent(new AgentUiEvent(AgentEventKind.TextDelta, reply, AgentAuthor: "RhinoAgent"));
                onEvent(new AgentUiEvent(AgentEventKind.Completed, Text: reply, AgentAuthor: "RhinoAgent"));
                _orchestrator.AppendLocalExchange(originalMessage, reply);
                return reply;
            }
            if (slash.PromptRewrite != null)
            {
                userMessage = slash.PromptRewrite;
            }
        }

        // 2) Automatic project memory convention capture
        if (_currentConfig.EnableProjectMemory && !string.IsNullOrWhiteSpace(_currentConfig.ProjectFolder))
        {
            var convention = ProjectMemory.ExtractConvention(originalMessage);
            if (convention != null) ProjectMemory.AppendFact(_currentConfig.ProjectFolder, convention);
        }

        // 3) Usage tracking for the active profile
        var profile = _currentConfig.GetActiveProfile();
        _currentConfig.TouchUsage(profile.Id, profile.Provider, _currentConfig.ExecutionMode);
        _configStore.Save(_currentConfig);

        return await _orchestrator.RunTurnAsync(
            userMessage, images, _currentConfig, client, onEvent, ct: ct).ConfigureAwait(false);
    }

    private static string ExtractToolResultText(CallToolResult result)
    {
        var sb = new StringBuilder();
        foreach (var c in result.Content)
        {
            if (c is TextContentBlock t && !string.IsNullOrWhiteSpace(t.Text))
                sb.Append(t.Text.Trim()).Append('\n');
        }
        var text = sb.ToString().Trim();
        return text.Length == 0 ? "OK" : text;
    }

    public Task<(bool Success, string Message)> SetProjectFolderAsync(string folder, CancellationToken ct = default)
    {
        var trimmed = folder?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
            return Task.FromResult((false, "项目文件夹不能为空。"));
        if (!Directory.Exists(trimmed))
            return Task.FromResult((false, $"项目文件夹不存在：{trimmed}"));
        try { trimmed = Path.GetFullPath(trimmed); }
        catch (Exception ex) { return Task.FromResult((false, $"项目文件夹路径无效：{ex.Message}")); }

        _currentConfig.ProjectFolder = trimmed;
        _currentConfig.KnownProjectFolders ??= [];
        if (!_currentConfig.KnownProjectFolders.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            _currentConfig.KnownProjectFolders.Add(trimmed);
        _configStore.Save(_currentConfig);
        _sessionStore.Configure(_currentConfig.KnownProjectFolders, trimmed);
        WorkspaceGuard.SetProjectFolder(trimmed);
        _orchestrator.SetProjectContext(trimmed, SessionStore.DeriveProjectName(trimmed));
        return Task.FromResult((true, $"项目文件夹已设置为：{trimmed}"));
    }

    public void ClearHistory() => _orchestrator.ClearHistory();

    public IReadOnlyList<AgentSessionSummary> ListSessions() => _orchestrator.ListSessions();

    public Task<AgentSessionData?> LoadSessionAsync(string sessionId, CancellationToken ct = default)
        => Task.FromResult(_orchestrator.LoadSession(sessionId));

    public Task<AgentSessionData> CreateNewSessionAsync(bool persistEmpty = false, CancellationToken ct = default)
        => Task.FromResult(_orchestrator.CreateNewSession(
            _currentConfig.ExecutionMode,
            _currentConfig.ProjectFolder,
            SessionStore.DeriveProjectName(_currentConfig.ProjectFolder),
            persistEmpty));

    public Task DeleteSessionAsync(string sessionId, CancellationToken ct = default)
    {
        _orchestrator.DeleteSession(sessionId);
        return Task.CompletedTask;
    }

    public Task<(int DeletedCount, string CurrentProjectFolder)> DeleteProjectAsync(string? folder, string? projectName, CancellationToken ct = default)
    {
        var targetFolder = (folder ?? string.Empty).Trim();
        var targetName = string.IsNullOrWhiteSpace(projectName) ? "未指定项目" : projectName.Trim();
        var targetKey = SessionStore.ProjectKey(targetFolder, targetName);

        var deleted = 0;
        foreach (var summary in _sessionStore.List())
        {
            var summaryKey = SessionStore.ProjectKey(summary.ProjectFolder, summary.ProjectName);
            if (!string.Equals(summaryKey, targetKey, StringComparison.OrdinalIgnoreCase)) continue;
            _orchestrator.DeleteSession(summary.Id);
            deleted++;
        }

        _currentConfig.KnownProjectFolders = (_currentConfig.KnownProjectFolders ?? [])
            .Where(f => !string.Equals(SessionStore.ProjectKey(f, null), targetKey, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var currentFolder = (_currentConfig.ProjectFolder ?? string.Empty).Trim();
        var currentName = SessionStore.DeriveProjectName(currentFolder);
        var deletingCurrent = string.Equals(SessionStore.ProjectKey(currentFolder, currentName), targetKey, StringComparison.OrdinalIgnoreCase);
        if (deletingCurrent)
        {
            _currentConfig.ProjectFolder = string.Empty;
        }
        _sessionStore.Configure(_currentConfig.KnownProjectFolders, _currentConfig.ProjectFolder);
        if (deletingCurrent)
        {
            _configStore.Save(_currentConfig);
            WorkspaceGuard.SetProjectFolder(string.Empty);
            _orchestrator.SetProjectContext(null, "未指定项目");
            _orchestrator.CreateNewSession(_currentConfig.ExecutionMode, null, "未指定项目");
        }
        else
        {
            _configStore.Save(_currentConfig);
        }

        return Task.FromResult((deleted, _currentConfig.ProjectFolder ?? string.Empty));
    }

    public void ResolveToolApproval(string approvalId, bool approved, string? reason = null)
        => _orchestrator.Broker.ResolveApproval(approvalId, approved, reason);

    public IReadOnlyList<DesignRecipe> GetBuiltInRecipes() => DesignRecipes.BuiltIn;

    public async Task<string> InvokeRhinoToolAsync(
        string toolName, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
    {
        var client = _mcpHost?.Client
            ?? throw new InvalidOperationException("MCP Client is not started yet.");
        var result = await client.CallToolAsync(toolName,
            new Dictionary<string, object?>(args), cancellationToken: ct).ConfigureAwait(false);
        return ExtractToolResultText(result);
    }

    public Task<string> ReadProjectMemoryAsync(CancellationToken ct = default)
        => Task.FromResult(ProjectMemory.Read(_currentConfig.ProjectFolder));

    public Task<bool> SaveProjectMemoryAsync(string content, CancellationToken ct = default)
        => Task.FromResult(ProjectMemory.Write(_currentConfig.ProjectFolder, content));

    private string ResolveProjectFolder(string? projectFolder)
        => string.IsNullOrWhiteSpace(projectFolder) ? (_currentConfig.ProjectFolder ?? string.Empty) : projectFolder.Trim();

    public Task<IReadOnlyList<AgentSkill>> ListProjectSkillsAsync(string? projectFolder = null, CancellationToken ct = default)
    {
        IReadOnlyList<AgentSkill> skills = ProjectSkills.Load(ResolveProjectFolder(projectFolder));
        return Task.FromResult(skills);
    }

    public Task<(bool Success, string Message, AgentSkill? Skill)> SaveProjectSkillAsync(
        string? projectFolder, string name, string content, string? originalName = null, CancellationToken ct = default)
        => Task.FromResult(ProjectSkills.Save(ResolveProjectFolder(projectFolder), name, content, originalName));

    public Task<(bool Success, string Message)> DeleteProjectSkillAsync(
        string? projectFolder, string name, CancellationToken ct = default)
        => Task.FromResult(ProjectSkills.Delete(ResolveProjectFolder(projectFolder), name));

    public Task<string> SaveProjectFileAsync(string relativePath, string content, CancellationToken ct = default)
    {
        var project = _currentConfig.ProjectFolder;
        var dataDir = SessionStore.ProjectDataDirectory(project);
        if (dataDir.Length == 0) return Task.FromResult("请先设置项目文件夹。");
        var safeRel = (relativePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
        if (safeRel.Length == 0 || safeRel.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(safeRel))
            return Task.FromResult("文件路径无效：仅允许写入项目 RhinoAgent 目录内的相对路径。");
        try
        {
            var root = Path.GetFullPath(dataDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(dataDir, safeRel));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult("文件路径超出项目数据目录。");
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content ?? string.Empty, new System.Text.UTF8Encoding(false));
            return Task.FromResult(full);
        }
        catch (Exception ex)
        {
            return Task.FromResult("写入失败：" + ex.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _orchestrator.Broker.CancelAllPending();
        if (_mcpHost != null)
        {
            await _mcpHost.DisposeAsync().ConfigureAwait(false);
            _mcpHost = null;
        }
        _startGate.Dispose();
    }
}
