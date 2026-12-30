using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using RhinoAgent.Core.Bridge;
using RhinoAgent.Core.Config;
using RhinoAgent.Core.Llm;
using RhinoAgent.Core.Mcp;

namespace RhinoAgent.Core.Agent;

/// <summary>
/// Orchestrates RhinoAgent using Microsoft Agent Framework (Microsoft.Agents.AI + Workflows):
/// - MultiAgentHandoff: Coordinator -> IndustrialDesigner / ParametricGhEngineer / StructuralAnalyst
/// - DesignAndVerifyPipeline: Sequential Design -> Quality & Structural Verification
/// - SingleAgent: Direct ChatClientAgent with all MCP tools
/// Supports serialized AgentSession persistence and human-in-the-loop destructive tool approval.
/// </summary>
public sealed class MafAgentOrchestrator
{
    private readonly SessionStore _sessionStore;
    private readonly ToolExecutionBroker _broker;
    private readonly object _sessionGate = new();

    private AgentSessionData _activeSessionData = new();
    private AgentSession? _activeMafSession;
    private AgentExecutionMode? _activeSessionMode;

    public string ActiveSessionId => _activeSessionData.Id;
    public ToolExecutionBroker Broker => _broker;

    public MafAgentOrchestrator(SessionStore sessionStore, ToolExecutionBroker? broker = null)
    {
        _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        _broker = broker ?? new ToolExecutionBroker();
    }

    public IReadOnlyList<AgentSessionSummary> ListSessions() => _sessionStore.List();

    public AgentSessionData CreateNewSession(
        AgentExecutionMode mode,
        string? projectFolder = null,
        string? projectName = null,
        bool persistEmpty = false)
    {
        AgentSessionData result;
        lock (_sessionGate)
        {
            var folder = string.IsNullOrWhiteSpace(projectFolder) ? null : projectFolder.Trim();
            var name = string.IsNullOrWhiteSpace(projectName) ? SessionStore.DeriveProjectName(folder) : projectName;

            // 1) 当前活动会话已经是本项目的空对话 → 直接复用，不再创建第二个空对话。
            if (IsEmptySession(_activeSessionData) && SameProject(_activeSessionData.ProjectFolder, _activeSessionData.ProjectName, folder, name))
            {
                // 当前只是尚未落盘的新空对话，而历史里已有本项目的空对话时，优先沿用历史里那一个。
                if (_sessionStore.Load(_activeSessionData.Id) == null)
                {
                    var persisted = FindEmptySession(folder, name);
                    if (persisted != null)
                    {
                        persisted.ExecutionMode = mode;
                        _activeSessionData = persisted;
                        _activeMafSession = null;
                        _activeSessionMode = mode;
                        DeleteDuplicateEmptySessions(folder, name, persisted.Id);
                        result = persisted;
                        goto PersistIfRequested;
                    }
                }
                _activeSessionData.ExecutionMode = mode;
                _activeSessionData.ProjectFolder = folder;
                _activeSessionData.ProjectName = name;
                _activeMafSession = null;
                _activeSessionMode = mode;
                DeleteDuplicateEmptySessions(folder, name, _activeSessionData.Id);
                result = _activeSessionData;
                goto PersistIfRequested;
            }

            // 2) 本项目在历史记录中已有一个空对话 → 复用该空对话。
            var existing = FindEmptySession(folder, name);
            if (existing != null)
            {
                existing.ExecutionMode = mode;
                existing.ProjectFolder ??= folder;
                existing.ProjectName ??= name;
                _activeSessionData = existing;
                _activeMafSession = null;
                _activeSessionMode = mode;
                DeleteDuplicateEmptySessions(folder, name, existing.Id);
                result = _activeSessionData;
                goto PersistIfRequested;
            }

            // 3) 真正新建空对话；同时清理同项目遗留的多余空对话。
            DeleteDuplicateEmptySessions(folder, name, null);
            _activeSessionData = new AgentSessionData
            {
                ExecutionMode = mode,
                Title = "新建模会话",
                ProjectFolder = folder,
                ProjectName = name
            };
            _activeMafSession = null;
            _activeSessionMode = mode;
            result = _activeSessionData;
        }

    PersistIfRequested:
        // 点击「确定并新建项目」时立即落盘，让项目历史马上出现该项目与空对话，
        // 而不必等到第一轮对话完成；复用空对话保证每个项目仍最多只有一条空记录。
        if (persistEmpty)
        {
            lock (_sessionGate)
            {
                if (ReferenceEquals(_activeSessionData, result))
                    _sessionStore.Save(result);
            }
        }
        return result;
    }

    private static bool IsEmptySession(AgentSessionData s)
        => s.Transcript.Count == 0 && string.IsNullOrWhiteSpace(s.SerializedMafSessionJson);

    private static bool SameProject(string? folderA, string? nameA, string? folderB, string? nameB)
        => string.Equals(SessionStore.ProjectKey(folderA, nameA), SessionStore.ProjectKey(folderB, nameB), StringComparison.OrdinalIgnoreCase);

    private AgentSessionData? FindEmptySession(string? folder, string? name)
    {
        var key = SessionStore.ProjectKey(folder, name);
        foreach (var summary in _sessionStore.List())
        {
            if (summary.MessageCount != 0) continue;
            if (!string.Equals(SessionStore.ProjectKey(summary.ProjectFolder, summary.ProjectName), key, StringComparison.OrdinalIgnoreCase))
                continue;
            var loaded = _sessionStore.Load(summary.Id);
            if (loaded == null || !IsEmptySession(loaded)) continue;
            return loaded;
        }
        return null;
    }

    private void DeleteDuplicateEmptySessions(string? folder, string? name, string? keepId)
    {
        var key = SessionStore.ProjectKey(folder, name);
        foreach (var summary in _sessionStore.List())
        {
            if (summary.Id == keepId || summary.MessageCount != 0) continue;
            if (!string.Equals(SessionStore.ProjectKey(summary.ProjectFolder, summary.ProjectName), key, StringComparison.OrdinalIgnoreCase))
                continue;
            _sessionStore.Delete(summary.Id);
        }
    }

    public void SetProjectContext(string? folder, string? name)
    {
        lock (_sessionGate)
        {
            var normalizedFolder = string.IsNullOrWhiteSpace(folder) ? null : folder.Trim();
            if (_activeSessionData.Transcript.Count == 0)
            {
                // 未落盘的空对话可以直接改归属；已保存到历史的空对话保留在原项目，
                // 避免切换项目时把它从原项目历史里“偷走”。
                if (_sessionStore.Load(_activeSessionData.Id) == null)
                {
                    _activeSessionData.ProjectFolder = normalizedFolder;
                    _activeSessionData.ProjectName = name;
                }
                // 空对话不落盘：避免每次切换项目都在历史里留下多个空会话文件。
            }
            else
            {
                _activeSessionData.ProjectFolder ??= normalizedFolder;
                _activeSessionData.ProjectName ??= name;
            }
        }
    }

    public AgentSessionData? LoadSession(string sessionId)
    {
        var loaded = _sessionStore.Load(sessionId);
        if (loaded == null) return null;
        lock (_sessionGate)
        {
            _activeSessionData = loaded;
            _activeMafSession = null;
            _activeSessionMode = loaded.ExecutionMode;
            return loaded;
        }
    }

    public void DeleteSession(string sessionId)
    {
        _sessionStore.Delete(sessionId);
        lock (_sessionGate)
        {
            if (_activeSessionData.Id == sessionId)
            {
                var folder = _activeSessionData.ProjectFolder;
                var name = _activeSessionData.ProjectName;
                _activeSessionData = new AgentSessionData
                {
                    ExecutionMode = _activeSessionData.ExecutionMode,
                    ProjectFolder = folder,
                    ProjectName = name
                };
                _activeMafSession = null;
                // 保持每个项目最多一个空对话
                DeleteDuplicateEmptySessions(folder, name, _activeSessionData.Id);
            }
        }
    }

    public void ClearHistory()
    {
        lock (_sessionGate)
        {
            _activeSessionData = new AgentSessionData
            {
                ExecutionMode = _activeSessionData.ExecutionMode,
                ProjectFolder = _activeSessionData.ProjectFolder,
                ProjectName = _activeSessionData.ProjectName
            };
            _activeMafSession = null;
        }
    }

    /// <summary>Persists a local (non-LLM) exchange such as a slash command reply.</summary>
    public void AppendLocalExchange(string userMessage, string reply)
    {
        lock (_sessionGate)
        {
            if (_activeSessionData.Transcript.Count == 0 && _activeSessionData.Title == "新建模会话")
                _activeSessionData.Title = TruncateTitle(userMessage);
            _activeSessionData.Transcript.Add(new AgentTranscriptItem { Role = "user", Content = userMessage });
            _activeSessionData.Transcript.Add(new AgentTranscriptItem
            {
                Role = "assistant",
                Author = "RhinoAgent",
                Content = reply
            });
            _sessionStore.Save(_activeSessionData);
        }
    }

    public Task<string> RunTurnAsync(
        string userMessage,
        AgentConfig config,
        McpClient mcpClient,
        Action<AgentUiEvent> onEvent,
        ILlmClient? overrideLlmClient = null,
        CancellationToken ct = default)
        => RunTurnAsync(userMessage, [], config, mcpClient, onEvent, overrideLlmClient, ct);

    public async Task<string> RunTurnAsync(
        string userMessage,
        IReadOnlyList<UserImageAttachment> images,
        AgentConfig config,
        McpClient mcpClient,
        Action<AgentUiEvent> onEvent,
        ILlmClient? overrideLlmClient = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(userMessage);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(mcpClient);
        ArgumentNullException.ThrowIfNull(onEvent);
        if (string.IsNullOrWhiteSpace(userMessage) && images.Count == 0)
            throw new ArgumentException("需要提供文字或至少一张图片。", nameof(userMessage));

        var turnStopwatch = Stopwatch.StartNew();
        var turnUsage = new LlmTokenUsage();
        var profile = config.GetActiveProfile();
        _broker.ApproveAllOperations = config.ApproveAllOperations;

        var activeTranscriptBuffer = new StringBuilder();
        string? lastAuthor = null;

        void EmitAndRecord(AgentUiEvent ev)
        {
            onEvent(ev);
            lock (_sessionGate)
            {
                switch (ev.Kind)
                {
                    case AgentEventKind.TextDelta when !string.IsNullOrEmpty(ev.Text):
                        if (lastAuthor != null && ev.AgentAuthor != null && lastAuthor != ev.AgentAuthor && activeTranscriptBuffer.Length > 0)
                        {
                            _activeSessionData.Transcript.Add(new AgentTranscriptItem
                            {
                                Role = "assistant",
                                Author = lastAuthor,
                                Content = activeTranscriptBuffer.ToString()
                            });
                            activeTranscriptBuffer.Clear();
                        }
                        lastAuthor = ev.AgentAuthor ?? lastAuthor;
                        activeTranscriptBuffer.Append(ev.Text);
                        break;

                    case AgentEventKind.ToolFinished:
                        FlushBufferedAssistantText();
                        _activeSessionData.Transcript.Add(new AgentTranscriptItem
                        {
                            Role = "tool",
                            Author = ev.AgentAuthor,
                            ToolName = ev.ToolName,
                            ToolArgsJson = ev.ToolArgsJson,
                            ToolResult = ev.ToolResult,
                            IsError = ev.IsError,
                            DurationMs = ev.DurationMs
                        });
                        break;

                    case AgentEventKind.ImageCaptured when ev.ImagePngBytes is { Length: > 0 }:
                        FlushBufferedAssistantText();
                        _activeSessionData.Transcript.Add(new AgentTranscriptItem
                        {
                            Role = "image",
                            Author = ev.AgentAuthor,
                            Content = ev.ToolName ?? "Viewport",
                            ImageBase64 = Convert.ToBase64String(ev.ImagePngBytes)
                        });
                        break;
                }
            }
        }

        void FlushBufferedAssistantText()
        {
            if (activeTranscriptBuffer.Length == 0) return;
            _activeSessionData.Transcript.Add(new AgentTranscriptItem
            {
                Role = "assistant",
                Author = lastAuthor ?? "RhinoAgent",
                Content = activeTranscriptBuffer.ToString()
            });
            activeTranscriptBuffer.Clear();
        }

        _broker.EventSink = EmitAndRecord;

        try
        {
            EmitAndRecord(new AgentUiEvent(AgentEventKind.Status, $"正在同步 MCP 工具与启动 MAF 引擎 ({config.ExecutionMode})..."));

            var mcpTools = await mcpClient.ListToolsAsync(cancellationToken: ct).ConfigureAwait(false);
            var chatClient = new MeaiChatClientAdapter(profile, overrideLlmClient)
            {
                UsageAccumulated = u => { lock (turnUsage) turnUsage.Add(u); }
            };

            var projectFolder = WorkspaceGuard.ProjectFolder ?? config.ProjectFolder;
            string compactedSummary;
            lock (_sessionGate) { compactedSummary = _activeSessionData.CompactedSummary ?? string.Empty; }
            var extraInstructions = BuildExtraInstructions(config, projectFolder, compactedSummary);
            if (config.EnableContextBudget)
            {
                bool compacted;
                long estimated;
                lock (_sessionGate)
                {
                    compacted = ContextBudget.CompactIfNeeded(_activeSessionData, config.ContextBudgetTokens, extraInstructions);
                    if (compacted) _activeMafSession = null;
                    estimated = ContextBudget.EstimateSessionTokens(_activeSessionData, extraInstructions);
                }
                if (compacted)
                {
                    EmitAndRecord(new AgentUiEvent(AgentEventKind.Status, "长对话已自动压缩，已保留早期要点"));
                }
                EmitAndRecord(new AgentUiEvent(
                    AgentEventKind.ContextBudget,
                    InputTokens: estimated,
                    TotalTokens: config.ContextBudgetTokens));
            }

            var agent = BuildAgent(config, profile, chatClient, mcpTools, extraInstructions);

            AgentSession session;
            List<AgentTranscriptItem> priorTranscript;
            bool modeChanged;
            lock (_sessionGate)
            {
                priorTranscript = _activeSessionData.Transcript.ToList();
                if (_activeSessionData.Transcript.Count == 0 && _activeSessionData.Title == "新建模会话")
                {
                    _activeSessionData.Title = string.IsNullOrWhiteSpace(userMessage)
                        ? $"图片对话 ({images.Count} 张)"
                        : TruncateTitle(userMessage);
                }
                _activeSessionData.ExecutionMode = config.ExecutionMode;
                _activeSessionData.Transcript.Add(new AgentTranscriptItem
                {
                    Role = "user",
                    Content = userMessage,
                    AttachedImagesBase64 = images.Select(i => i.Base64).ToList()
                });

                modeChanged = _activeSessionMode != config.ExecutionMode;
                if (modeChanged)
                {
                    // 不同执行模式对应不同的 MAF 工作流，不能复用旧会话；下方以文字记录重建上下文。
                    _activeMafSession = null;
                    _activeSessionMode = config.ExecutionMode;
                }
            }

            bool freshMafSession = false;
            if (modeChanged)
            {
                freshMafSession = true;
                session = await agent.CreateSessionAsync(ct).ConfigureAwait(false);
            }
            else if (_activeMafSession != null)
            {
                session = _activeMafSession;
            }
            else if (!string.IsNullOrWhiteSpace(_activeSessionData.SerializedMafSessionJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(_activeSessionData.SerializedMafSessionJson);
                    session = await agent.DeserializeSessionAsync(doc.RootElement.Clone(), cancellationToken: ct)
                        .ConfigureAwait(false);
                }
                catch
                {
                    freshMafSession = true;
                    session = await agent.CreateSessionAsync(ct).ConfigureAwait(false);
                }
            }
            else
            {
                freshMafSession = true;
                session = await agent.CreateSessionAsync(ct).ConfigureAwait(false);
            }

            _activeMafSession = session;

            EmitAndRecord(new AgentUiEvent(AgentEventKind.Status, $"思考中 ({config.ExecutionMode} · {profile.Model})..."));

            var userContents = new List<AIContent> { new TextContent(userMessage) };
            userContents.AddRange(await AutoContext.BuildAsync(mcpClient, config, profile, EmitAndRecord, ct).ConfigureAwait(false));
            foreach (var image in images)
            {
                if (string.IsNullOrWhiteSpace(image.Base64)) continue;
                try
                {
                    userContents.Add(new DataContent(Convert.FromBase64String(image.Base64), image.MimeType));
                }
                catch (FormatException)
                {
                    EmitAndRecord(new AgentUiEvent(AgentEventKind.Status, "已忽略一张格式无效的图片附件。"));
                }
            }
            var userChatMessage = new ChatMessage(ChatRole.User, userContents);

            // 切换执行模式后，不同工作流的 MAF 会话无法直接反序列化；此时用已持久化的
            // 对话记录重建上下文，确保新模式的 Agent 仍能读取上一个模式的记录。
            var runMessages = new List<ChatMessage>();
            if (freshMafSession && priorTranscript.Count > 0)
                runMessages.AddRange(BuildPriorTranscriptMessages(priorTranscript));
            runMessages.Add(userChatMessage);

            var fullText = new StringBuilder();
            await foreach (var update in agent.RunStreamingAsync(runMessages, session, cancellationToken: ct).ConfigureAwait(false))
            {
                var author = string.IsNullOrWhiteSpace(update.AuthorName) ? agent.Name : update.AuthorName;
                if (!string.IsNullOrEmpty(author) && author != lastAuthor)
                {
                    EmitAndRecord(new AgentUiEvent(AgentEventKind.Status, $"[{author}] 执行中...", AgentAuthor: author));
                }

                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case TextReasoningContent trc when !string.IsNullOrEmpty(trc.Text):
                            EmitAndRecord(new AgentUiEvent(AgentEventKind.ReasoningDelta, trc.Text, AgentAuthor: author));
                            break;

                        case TextContent tc when !string.IsNullOrEmpty(tc.Text):
                            fullText.Append(tc.Text);
                            EmitAndRecord(new AgentUiEvent(AgentEventKind.TextDelta, tc.Text, AgentAuthor: author));
                            break;

                        case ErrorContent ec when !string.IsNullOrEmpty(ec.Message):
                            EmitAndRecord(new AgentUiEvent(AgentEventKind.Error, ec.Message, IsError: true, AgentAuthor: author));
                            break;
                    }
                }
            }

            turnStopwatch.Stop();
            long inputTokens, outputTokens, totalTokens;
            lock (turnUsage)
            {
                inputTokens = turnUsage.InputTokens;
                outputTokens = turnUsage.OutputTokens;
                totalTokens = turnUsage.TotalTokens;
            }
            var turnCost = ContextBudget.EstimateCostUsd(profile, inputTokens, outputTokens);

            lock (_sessionGate)
            {
                FlushBufferedAssistantText();
                _activeSessionData.Transcript.Add(new AgentTranscriptItem
                {
                    Role = "metrics",
                    Author = lastAuthor,
                    DurationMs = turnStopwatch.ElapsedMilliseconds,
                    InputTokens = inputTokens,
                    OutputTokens = outputTokens,
                    TotalTokens = totalTokens,
                    EstimatedCostUsd = turnCost
                });
            }

            try
            {
                var serialized = await agent.SerializeSessionAsync(session, cancellationToken: ct).ConfigureAwait(false);
                lock (_sessionGate)
                {
                    _activeSessionData.SerializedMafSessionJson = serialized.GetRawText();
                    _sessionStore.Save(_activeSessionData);
                }
            }
            catch
            {
                lock (_sessionGate) { _sessionStore.Save(_activeSessionData); }
            }

            // Emit context budget before turn metrics so the UI can show context usage
            // right after "Token in / out" at the end of the conversation.
            if (config.EnableContextBudget)
            {
                long cumulativeIn = 0, cumulativeOut = 0;
                double cumulativeCost = 0;
                lock (_sessionGate)
                {
                    foreach (var m in _activeSessionData.Transcript.Where(x => x.Role == "metrics"))
                    {
                        cumulativeIn += m.InputTokens;
                        cumulativeOut += m.OutputTokens;
                        cumulativeCost += m.EstimatedCostUsd;
                    }
                }
                EmitAndRecord(new AgentUiEvent(
                    AgentEventKind.ContextBudget,
                    InputTokens: cumulativeIn + cumulativeOut,
                    OutputTokens: cumulativeOut,
                    EstimatedCostUsd: cumulativeCost,
                    Text: ContextBudget.FormatUsd(cumulativeCost)));
            }

            var metricsEvent = new AgentUiEvent(
                AgentEventKind.TurnMetrics,
                DurationMs: turnStopwatch.ElapsedMilliseconds,
                InputTokens: inputTokens,
                OutputTokens: outputTokens,
                TotalTokens: totalTokens,
                EstimatedCostUsd: turnCost,
                AgentAuthor: lastAuthor);
            onEvent(metricsEvent);

            var finalResult = fullText.ToString();
            onEvent(new AgentUiEvent(AgentEventKind.Completed, Text: finalResult, AgentAuthor: lastAuthor));
            return finalResult;
        }
        finally
        {
            _broker.EventSink = null;
            _broker.CancelAllPending();
        }
    }

    private static string BuildExtraInstructions(
        AgentConfig config,
        string? projectFolder,
        string compactedSummary)
    {
        var customPromptSuffix = string.IsNullOrWhiteSpace(config.CustomSystemPrompt)
            ? string.Empty
            : "\n\n## User Custom Instructions\n" + config.CustomSystemPrompt;
        var sb = new StringBuilder(customPromptSuffix);
        sb.Append(BuildSkillsSection(config));
        if (config.EnableProjectSkills) sb.Append(BuildProjectSkillsSection(projectFolder));
        sb.Append(BuildWorkspaceSection(config));
        if (config.EnableProjectMemory) sb.Append(ProjectMemory.BuildSection(projectFolder));
        sb.Append(ContextBudget.BuildCompactedSection(new AgentSessionData { CompactedSummary = compactedSummary }));

        sb.Append("\n\n## Offline API Verification\n" +
                  "Before writing Python/C# RhinoCommon code, call rhino_search_api_docs to confirm exact class/method signatures. " +
                  "Before gh_add_component, call gh_search_components. " +
                  "After QA analysis with issue object GUIDs, call rhino_focus_objects so the user can see the problem objects.\n");
        sb.Append("Earlier conversation turns (including turns produced under a previous execution mode) are supplied in the " +
                  "input messages; read them as context and continue the user's task instead of starting over.\n");
        return sb.ToString();
    }

    /// <summary>
    /// Reconstructs prior user/assistant turns as ChatMessages when the MAF session had to be
    /// recreated (e.g. after switching execution modes), so no conversation context is lost.
    /// </summary>
    private static IEnumerable<ChatMessage> BuildPriorTranscriptMessages(IReadOnlyList<AgentTranscriptItem> transcript)
    {
        var items = transcript
            .Where(x => (x.Role == "user" || x.Role == "assistant") && !string.IsNullOrWhiteSpace(x.Content))
            .TakeLast(24)
            .ToList();
        if (items.Count == 0) yield break;

        var totalChars = items.Sum(x => x.Content?.Length ?? 0);
        const int maxChars = 16000;
        if (totalChars > maxChars)
        {
            var kept = new List<AgentTranscriptItem>();
            int chars = 0;
            for (int i = items.Count - 1; i >= 0; i--)
            {
                int len = items[i].Content?.Length ?? 0;
                if (kept.Count > 0 && chars + len > maxChars) break;
                kept.Add(items[i]);
                chars += len;
            }
            kept.Reverse();
            items = kept;
        }

        foreach (var item in items)
        {
            var role = item.Role == "user" ? ChatRole.User : ChatRole.Assistant;
            yield return new ChatMessage(role, item.Content ?? string.Empty);
        }
    }

    private AIAgent BuildAgent(
        AgentConfig config,
        LlmProfile profile,
        IChatClient chatClient,
        IList<McpClientTool> mcpTools,
        string extraInstructions)
    {
        ChatClientAgent MakeAgent(string id, string name, string description, string instructions, IList<AITool> tools)
        {
            return new ChatClientAgent(chatClient, new ChatClientAgentOptions
            {
                Id = id,
                Name = name,
                Description = description,
                ChatOptions = new ChatOptions
                {
                    Instructions = instructions + extraInstructions,
                    Tools = tools,
                    Temperature = (float)profile.Temperature,
                    MaxOutputTokens = profile.MaxTokens
                }
            });
        }

        switch (config.ExecutionMode)
        {
            case AgentExecutionMode.SingleAgent:
                return MakeAgent(
                    "rhino-single",
                    "RhinoAgent",
                    "All-in-one Rhino 8 and Grasshopper MCP specialist.",
                    SystemPrompts.DefaultIndustrialAndStructuralPrompt,
                    MafToolSets.WrapAll(mcpTools, _broker, "RhinoAgent"));

            case AgentExecutionMode.DesignAndVerifyPipeline:
            {
                var builder = MakeAgent(
                    "rhino-builder",
                    "建模与参数化",
                    "Builds Rhino 8 industrial geometry or Grasshopper parametric definitions.",
                    SystemPrompts.DefaultIndustrialAndStructuralPrompt,
                    MafToolSets.WrapAll(mcpTools, _broker, "建模与参数化"));

                var verifier = MakeAgent(
                    "rhino-verifier",
                    "结构/几何质检",
                    "Verifies geometry solidity, curvature, draft angle, clashes, and GH errors.",
                    SystemPrompts.StructuralAnalystPrompt,
                    MafToolSets.ForAnalyst(mcpTools, _broker));

                return AgentWorkflowBuilder
                    .BuildSequential("RhinoDesignAndVerify", [builder, verifier])
                    .AsAIAgent("rhino-pipeline", "设计-质检流水线");
            }

            case AgentExecutionMode.MultiAgentHandoff:
            default:
            {
                var coordinator = MakeAgent(
                    "coordinator",
                    "总控规划",
                    "Inspects scene context, plans engineering tasks, and routes work to specialists.",
                    SystemPrompts.CoordinatorPrompt,
                    MafToolSets.ForCoordinator(mcpTools, _broker));

                var designer = MakeAgent(
                    "designer",
                    "工业造型",
                    "Handles direct Rhino 8 NURBS curves, surfaces, lofts, sweeps, fillets, shells, booleans, and layers.",
                    SystemPrompts.IndustrialDesignerPrompt,
                    MafToolSets.ForDesigner(mcpTools, _broker));

                var ghEngineer = MakeAgent(
                    "gh-engineer",
                    "GH参数化",
                    "Handles Grasshopper component search, parametric sliders, batch wiring, Python3/C# script nodes, error self-repair, and baking.",
                    SystemPrompts.ParametricGhEngineerPrompt,
                    MafToolSets.ForGrasshopper(mcpTools, _broker));

                var analyst = MakeAgent(
                    "analyst",
                    "结构/几何质检",
                    "Read-only engineering checks: volume, inertia, naked edges, Gaussian curvature, draft angle, undercut, and clash/clearance.",
                    SystemPrompts.StructuralAnalystPrompt,
                    MafToolSets.ForAnalyst(mcpTools, _broker));

                var wf = AgentWorkflowBuilder
                    .CreateHandoffBuilderWith(coordinator)
                    .WithHandoffInstructions(
                        "You are one agent in a multi-agent system. To transfer the conversation to another specialist, call the " +
                        "`handoff_to_*` function whose description matches that specialist (e.g. GH参数化 / Grasshopper parametric). " +
                        "The handoff tool names are generated as handoff_to_1, handoff_to_2, ...; always read their descriptions before choosing. " +
                        "Handoffs happen seamlessly in the background; never mention or narrate them to the user. " +
                        "For any modeling, Grasshopper or QA task, call a handoff function instead of only replying with a plan.")
                    .WithHandoff(coordinator, designer, "转交「工业造型」专家：Rhino 8 NURBS 建模、放样/扫掠、布尔、圆角、抽壳、Python 几何建模。")
                    .WithHandoff(coordinator, ghEngineer, "转交「GH参数化」专家：Grasshopper 参数化建图、组件搜索、滑块、批量连线、Python3/C# 脚本节点、求解自检与 Bake。")
                    .WithHandoff(coordinator, analyst, "转交「结构/几何质检」专家：体积/惯性矩、曲率、拔模角、裸边、干涉/间隙分析。")
                    .WithHandoff(designer, analyst, "转交「结构/几何质检」专家：检查已完成 Rhino 几何的闭合性、曲率、拔模角或干涉。")
                    .WithHandoff(ghEngineer, analyst, "转交「结构/几何质检」专家：检查已完成 Grasshopper/Bake 模型的结构与几何质量。")
                    .WithHandoff(designer, coordinator, "返回「总控规划」：建模完成或需要其它专家接手。")
                    .WithHandoff(ghEngineer, coordinator, "返回「总控规划」：Grasshopper 流程完成或需要其它专家接手。")
                    .WithHandoff(analyst, coordinator, "返回「总控规划」：提交最终质检报告。")
                    .EmitAgentResponseUpdateEvents(true)
                    .WithName("RhinoAgentHandoff")
                    .Build();

                return wf.AsAIAgent("rhino-handoff", "多智能体协同");
            }
        }
    }

    private static string BuildSkillsSection(AgentConfig config)
    {
        if (config.Skills == null) return string.Empty;
        var enabled = config.Skills.Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Instructions)).ToList();
        if (enabled.Count == 0) return string.Empty;

        var sb = new StringBuilder("\n\n## Enabled Skills (local offline playbooks)\n");
        foreach (var skill in enabled)
        {
            sb.Append("### ").Append(skill.Name).Append('\n');
            if (!string.IsNullOrWhiteSpace(skill.Description))
                sb.Append(skill.Description.Trim()).Append('\n');
            sb.Append(skill.Instructions.Trim()).Append('\n');
        }
        return sb.ToString();
    }

    private static string BuildProjectSkillsSection(string? projectFolder)
    {
        var enabled = ProjectSkills.Load(projectFolder)
            .Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Instructions))
            .ToList();
        if (enabled.Count == 0) return string.Empty;

        var sb = new StringBuilder("\n\n## Enabled Project Skills (this project only)\n");
        foreach (var skill in enabled)
        {
            sb.Append("### ").Append(skill.Name).Append('\n');
            if (!string.IsNullOrWhiteSpace(skill.Description))
                sb.Append(skill.Description.Trim()).Append('\n');
            sb.Append(skill.Instructions.Trim()).Append('\n');
        }
        return sb.ToString();
    }

    private static string BuildWorkspaceSection(AgentConfig config)
    {
        var folder = WorkspaceGuard.ProjectFolder ?? config.ProjectFolder;
        if (string.IsNullOrWhiteSpace(folder)) return string.Empty;
        return $"\n\n## Active Project Folder\nCurrent project folder: {folder}\n" +
               $"Project data folder: {SessionStore.ProjectDataDirectory(folder)}\n" +
               "Read/write operations must stay inside this folder. Any access outside it requires explicit human approval.\n" +
               "Save any files generated for this project (reports, notes, etc.) inside the project data folder above.\n";
    }

    private static string TruncateTitle(string msg)
    {
        var oneLine = msg.Replace("\r", " ").Replace("\n", " ").Trim();
        return oneLine.Length <= 24 ? oneLine : oneLine[..24] + "…";
    }
}
