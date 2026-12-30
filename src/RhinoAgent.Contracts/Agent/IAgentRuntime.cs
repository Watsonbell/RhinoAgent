using RhinoAgent.Core.Bridge;
using RhinoAgent.Core.Config;

namespace RhinoAgent.Core.Agent;

public enum AgentEventKind
{
    Status,
    ReasoningDelta,
    TextDelta,
    ToolStarted,
    ToolFinished,
    ImageCaptured,
    ApprovalRequested,
    Completed,
    TurnMetrics,
    ContextBudget,
    Error
}

public sealed record AgentUiEvent(
    AgentEventKind Kind,
    string? Text = null,
    string? ToolName = null,
    string? ToolCallId = null,
    string? ToolArgsJson = null,
    string? ToolResult = null,
    bool IsError = false,
    long DurationMs = 0,
    byte[]? ImagePngBytes = null,
    string? AgentAuthor = null,
    string? ApprovalRequestId = null,
    string? ApprovalReason = null,
    long InputTokens = 0,
    long OutputTokens = 0,
    long TotalTokens = 0,
    double EstimatedCostUsd = 0);

public sealed record AgentSessionSummary(
    string Id,
    string Title,
    DateTimeOffset UpdatedAt,
    AgentExecutionMode Mode,
    int MessageCount,
    string? ProjectName = null,
    string? ProjectFolder = null);

/// <summary>
/// Image pasted/attached by the user in the chat composer.
/// </summary>
public sealed record UserImageAttachment(
    string Base64,
    string MimeType = "image/png");

public sealed class AgentTranscriptItem
{
    public string Role { get; set; } = "assistant";
    public string? Author { get; set; }
    public string Content { get; set; } = string.Empty;
    public string? ToolName { get; set; }
    public string? ToolArgsJson { get; set; }
    public string? ToolResult { get; set; }
    public bool IsError { get; set; }
    public long DurationMs { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long TotalTokens { get; set; }
    public double EstimatedCostUsd { get; set; }
    public string? ImageBase64 { get; set; }
    public List<string> AttachedImagesBase64 { get; set; } = [];
}

public sealed class AgentSessionData
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Title { get; set; } = "新建模会话";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public AgentExecutionMode ExecutionMode { get; set; } = AgentExecutionMode.MultiAgentHandoff;
    public string? ProjectName { get; set; }
    public string? ProjectFolder { get; set; }
    public string? SerializedMafSessionJson { get; set; }
    /// <summary>Compact summary of earlier turns when long conversation auto-compaction ran.</summary>
    public string? CompactedSummary { get; set; }
    public List<AgentTranscriptItem> Transcript { get; set; } = [];
}

public sealed record DesignRecipe(
    string Id,
    string Category,
    string Title,
    string Description,
    string Prompt,
    AgentExecutionMode RecommendedMode);

/// <summary>
/// Cross-AssemblyLoadContext runtime contract implemented by RhinoAgent.Core
/// using Microsoft Agent Framework (Microsoft.Agents.AI + Workflows) and MCP.
/// </summary>
public interface IAgentRuntime : IAsyncDisposable
{
    string ConfigPath { get; }
    string ActiveSessionId { get; }
    AgentConfig CurrentConfig { get; }
    bool IsMcpRunning { get; }
    /// <summary>Optional loopback HTTP MCP interface (for other local agents) running state / URL / last start error.</summary>
    bool IsHttpServerRunning { get; }
    string HttpEndpointUrl { get; }
    string HttpServerError { get; }

    Task EnsureStartedAsync(IRhinoBridge bridge, CancellationToken ct = default);
    Task UpdateConfigAsync(AgentConfig config, CancellationToken ct = default);
    Task RecordActiveUsageAsync(AgentExecutionMode? mode = null, CancellationToken ct = default);
    Task<(bool Success, string Message)> TestConnectionAsync(LlmProfile profile, CancellationToken ct = default);
    Task<string> RunTurnAsync(string userMessage, Action<AgentUiEvent> onEvent, CancellationToken ct = default);
    Task<string> RunTurnAsync(string userMessage, IReadOnlyList<UserImageAttachment> images, Action<AgentUiEvent> onEvent, CancellationToken ct = default);
    Task<(bool Success, string Message)> SetProjectFolderAsync(string folder, CancellationToken ct = default);
    void ClearHistory();

    IReadOnlyList<AgentSessionSummary> ListSessions();
    Task<AgentSessionData?> LoadSessionAsync(string sessionId, CancellationToken ct = default);
    Task<AgentSessionData> CreateNewSessionAsync(bool persistEmpty = false, CancellationToken ct = default);
    Task DeleteSessionAsync(string sessionId, CancellationToken ct = default);
    /// <summary>
    /// Deletes all history records that belong to the project (folder match; falls back to
    /// project name when folder is empty). Does NOT delete files in the project folder.
    /// Returns the number of removed conversations and the current project folder (may be
    /// cleared when the deleted project was the active one).
    /// </summary>
    Task<(int DeletedCount, string CurrentProjectFolder)> DeleteProjectAsync(string? folder, string? projectName, CancellationToken ct = default);
    void ResolveToolApproval(string approvalId, bool approved, string? reason = null);
    IReadOnlyList<DesignRecipe> GetBuiltInRecipes();

    /// <summary>Directly invokes one built-in Rhino MCP tool (used by UI quick actions such as locate/export).</summary>
    Task<string> InvokeRhinoToolAsync(string toolName, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default);
    Task<string> ReadProjectMemoryAsync(CancellationToken ct = default);
    Task<bool> SaveProjectMemoryAsync(string content, CancellationToken ct = default);
    /// <summary>Lists project-local Skills in &lt;project&gt;\RhinoAgent\skills (defaults to the active project).</summary>
    Task<IReadOnlyList<AgentSkill>> ListProjectSkillsAsync(string? projectFolder = null, CancellationToken ct = default);
    /// <summary>Creates/updates a project Skill markdown file under &lt;project&gt;\RhinoAgent\skills.</summary>
    Task<(bool Success, string Message, AgentSkill? Skill)> SaveProjectSkillAsync(
        string? projectFolder, string name, string content, string? originalName = null, CancellationToken ct = default);
    /// <summary>Deletes one project Skill file by skill name.</summary>
    Task<(bool Success, string Message)> DeleteProjectSkillAsync(string? projectFolder, string name, CancellationToken ct = default);
    /// <summary>Writes a text file inside the active project's RhinoAgent folder (path traversal blocked).</summary>
    Task<string> SaveProjectFileAsync(string relativePath, string content, CancellationToken ct = default);
}
