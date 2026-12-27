using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RhinoAgent.Core.Config;
using RhinoAgent.Core.Llm;

namespace RhinoAgent.Core.Agent;

/// <summary>
/// ReAct Tool-Calling orchestrator connecting an ILlmClient with an MCP McpClient.
/// </summary>
public sealed class AgentOrchestrator
{
    private readonly List<LlmMessage> _history = [];
    private readonly object _historyLock = new();

    public IReadOnlyList<LlmMessage> History
    {
        get
        {
            lock (_historyLock) return _history.ToList();
        }
    }

    public void ClearHistory()
    {
        lock (_historyLock) _history.Clear();
    }

    public async Task<string> RunTurnAsync(
        string userMessage,
        AgentConfig config,
        McpClient mcpClient,
        Action<AgentUiEvent> onEvent,
        ILlmClient? overrideLlmClient = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userMessage);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(mcpClient);
        ArgumentNullException.ThrowIfNull(onEvent);

        var profile = config.GetActiveProfile();
        var llm = overrideLlmClient ?? LlmClientFactory.Create(profile);

        onEvent(new AgentUiEvent(AgentEventKind.Status, "正在同步 MCP 工具列表..."));
        var mcpTools = await mcpClient.ListToolsAsync(cancellationToken: ct).ConfigureAwait(false);
        var toolDefs = mcpTools.Select(t => new LlmToolDefinition(
            t.Name,
            t.Description ?? string.Empty,
            t.JsonSchema)).ToList();

        var systemPrompt = string.IsNullOrWhiteSpace(config.CustomSystemPrompt)
            ? SystemPrompts.DefaultIndustrialAndStructuralPrompt
            : config.CustomSystemPrompt;

        List<LlmMessage> workingMessages;
        lock (_historyLock)
        {
            _history.Add(new LlmMessage { Role = LlmRole.User, Content = userMessage });
            workingMessages =
            [
                new LlmMessage { Role = LlmRole.System, Content = systemPrompt },
                .. _history
            ];
        }

        var maxSteps = Math.Clamp(config.MaxAgentSteps, 1, 50);
        string finalAssistantText = string.Empty;

        for (var step = 1; step <= maxSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            onEvent(new AgentUiEvent(AgentEventKind.Status, $"思考中 (第 {step}/{maxSteps} 步 · {profile.Model})..."));

            var req = new LlmChatRequest
            {
                Messages = workingMessages,
                Tools = toolDefs,
                Temperature = profile.Temperature,
                MaxTokens = profile.MaxTokens
            };

            var response = await llm.StreamChatAsync(req, ev =>
            {
                switch (ev.Type)
                {
                    case LlmStreamEventType.ReasoningDelta when !string.IsNullOrEmpty(ev.Delta):
                        onEvent(new AgentUiEvent(AgentEventKind.ReasoningDelta, ev.Delta));
                        break;
                    case LlmStreamEventType.TextDelta when !string.IsNullOrEmpty(ev.Delta):
                        onEvent(new AgentUiEvent(AgentEventKind.TextDelta, ev.Delta));
                        break;
                }
            }, ct).ConfigureAwait(false);

            var assistantMsg = new LlmMessage
            {
                Role = LlmRole.Assistant,
                Content = response.Text,
                ToolCalls = response.ToolCalls
            };
            workingMessages.Add(assistantMsg);
            AppendToHistory(assistantMsg);

            if (response.ToolCalls.Count == 0)
            {
                finalAssistantText = response.Text;
                break;
            }

            var pendingVisionImages = new List<LlmImageAttachment>();

            foreach (var tc in response.ToolCalls)
            {
                ct.ThrowIfCancellationRequested();
                onEvent(new AgentUiEvent(
                    AgentEventKind.ToolStarted,
                    ToolName: tc.Name,
                    ToolCallId: tc.Id,
                    ToolArgsJson: tc.ArgumentsJson));

                var sw = Stopwatch.StartNew();
                string toolOutputText;
                bool toolIsError = false;

                try
                {
                    var argsDict = ParseArguments(tc.ArgumentsJson);
                    var callResult = await mcpClient.CallToolAsync(tc.Name, argsDict, cancellationToken: ct)
                        .ConfigureAwait(false);
                    toolIsError = callResult.IsError == true;

                    var textParts = new List<string>();
                    foreach (var block in callResult.Content)
                    {
                        if (block is TextContentBlock tb && !string.IsNullOrEmpty(tb.Text))
                        {
                            textParts.Add(tb.Text);
                        }
                        else if (block is ImageContentBlock ib && !ib.DecodedData.IsEmpty)
                        {
                            var bytes = ib.DecodedData.ToArray();
                            onEvent(new AgentUiEvent(
                                AgentEventKind.ImageCaptured,
                                Text: tc.Name,
                                ToolName: tc.Name,
                                ToolCallId: tc.Id,
                                ImagePngBytes: bytes));

                            if (profile.SupportsVision)
                            {
                                pendingVisionImages.Add(new LlmImageAttachment(bytes, ib.MimeType ?? "image/png", tc.Name));
                            }
                        }
                    }

                    toolOutputText = textParts.Count > 0
                        ? string.Join("\n", textParts)
                        : (toolIsError ? "Tool returned an error without text." : "OK");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    toolIsError = true;
                    toolOutputText = $"Tool invocation failed: {ex.Message}";
                }

                sw.Stop();
                onEvent(new AgentUiEvent(
                    AgentEventKind.ToolFinished,
                    ToolName: tc.Name,
                    ToolCallId: tc.Id,
                    ToolResult: toolOutputText,
                    IsError: toolIsError,
                    DurationMs: sw.ElapsedMilliseconds));

                var toolMsg = new LlmMessage
                {
                    Role = LlmRole.Tool,
                    ToolCallId = tc.Id,
                    ToolName = tc.Name,
                    Content = toolOutputText
                };
                workingMessages.Add(toolMsg);
                AppendToHistory(toolMsg);
            }

            // Attach viewport images as a follow-up user multimodal message so all Vision APIs accept it reliably
            if (pendingVisionImages.Count > 0 && profile.SupportsVision)
            {
                var visionMsg = new LlmMessage
                {
                    Role = LlmRole.User,
                    Content = "Attached viewport capture(s) from the tool call above for visual geometry inspection. Continue evaluating or completing the task.",
                    Images = pendingVisionImages
                };
                workingMessages.Add(visionMsg);
                AppendToHistory(visionMsg);
            }

            if (step == maxSteps)
            {
                finalAssistantText = string.IsNullOrWhiteSpace(response.Text)
                    ? $"已达到最大推理步数 ({maxSteps})，请检查当前结果或继续指令。"
                    : response.Text;
            }
        }

        onEvent(new AgentUiEvent(AgentEventKind.Completed, Text: finalAssistantText));
        return finalAssistantText;
    }

    private void AppendToHistory(LlmMessage msg)
    {
        lock (_historyLock)
        {
            _history.Add(msg);
            if (_history.Count > 120)
            {
                _history.RemoveRange(0, _history.Count - 120);
            }
        }
    }

    internal static Dictionary<string, object?> ParseArguments(string argumentsJson)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(argumentsJson)) return dict;

        using var doc = JsonDocument.Parse(argumentsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return dict;

        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            dict[prop.Name] = prop.Value.Clone();
        }
        return dict;
    }
}
