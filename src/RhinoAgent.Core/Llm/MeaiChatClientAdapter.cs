using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using RhinoAgent.Core.Config;

namespace RhinoAgent.Core.Llm;

/// <summary>
/// Adapts RhinoAgent's multi-provider ILlmClient (OpenAI-compatible, Anthropic, Gemini)
/// to Microsoft.Extensions.AI.IChatClient so Microsoft Agent Framework workflows run seamlessly
/// across cloud and offline intranet/local endpoints.
/// </summary>
public sealed class MeaiChatClientAdapter : IChatClient
{
    private readonly LlmProfile _profile;
    private readonly ILlmClient _inner;

    /// <summary>Invoked once per model call with reported token usage.</summary>
    public Action<LlmTokenUsage>? UsageAccumulated { get; set; }

    public MeaiChatClientAdapter(LlmProfile profile, ILlmClient? overrideClient = null)
    {
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _inner = overrideClient ?? LlmClientFactory.Create(profile);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var req = BuildRequest(messages, options);
        var resp = await _inner.StreamChatAsync(req, ct: cancellationToken).ConfigureAwait(false);
        if (resp.Usage != null) UsageAccumulated?.Invoke(resp.Usage);
        return ToChatResponse(resp);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var req = BuildRequest(messages, options);
        var channel = Channel.CreateUnbounded<ChatResponseUpdate>();

        var streamTask = Task.Run(async () =>
        {
            try
            {
                await _inner.StreamChatAsync(req, ev =>
                {
                    switch (ev.Type)
                    {
                        case LlmStreamEventType.ReasoningDelta when !string.IsNullOrEmpty(ev.Delta):
                            channel.Writer.TryWrite(new ChatResponseUpdate(
                                ChatRole.Assistant,
                                [new TextReasoningContent(ev.Delta)]));
                            break;

                        case LlmStreamEventType.TextDelta when !string.IsNullOrEmpty(ev.Delta):
                            channel.Writer.TryWrite(new ChatResponseUpdate(ChatRole.Assistant, ev.Delta));
                            break;

                        case LlmStreamEventType.Completed:
                            if (ev.Response?.Usage is { } usage && (usage.InputTokens > 0 || usage.OutputTokens > 0))
                            {
                                UsageAccumulated?.Invoke(usage);
                            }
                            if (ev.Response is { FinishReason: "length", ToolCalls.Count: 0 })
                            {
                                channel.Writer.TryWrite(new ChatResponseUpdate(
                                    ChatRole.Assistant,
                                    "\n\n⚠ **输出达到 Max Tokens 上限被截断**（思考/推理内容耗尽了配额，未能发出完整的工具调用）。请在右上角「设置」中把 **Max Tokens** 调大（如 `32768`）后重试。"));
                            }
                            break;

                        case LlmStreamEventType.ToolCallsReady when ev.Response is { ToolCalls.Count: > 0 }:
                            var contents = ev.Response.ToolCalls
                                .Select(tc => (AIContent)new FunctionCallContent(
                                    tc.Id,
                                    tc.Name,
                                    ParseArgsDict(tc.ArgumentsJson)))
                                .ToList();
                            channel.Writer.TryWrite(new ChatResponseUpdate(ChatRole.Assistant, contents));
                            break;
                    }
                }, cancellationToken).ConfigureAwait(false);

                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
        }, cancellationToken);

        await foreach (var update in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }

        await streamTask.ConfigureAwait(false);
    }

    private LlmChatRequest BuildRequest(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var llmMessages = new List<LlmMessage>();
        var callIdToName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(options?.Instructions))
        {
            llmMessages.Add(new LlmMessage
            {
                Role = LlmRole.System,
                Content = options.Instructions
            });
        }

        var pendingVisionImages = new List<LlmImageAttachment>();

        foreach (var msg in messages)
        {
            if (msg.Role == ChatRole.System)
            {
                var txt = msg.Text;
                if (!string.IsNullOrWhiteSpace(txt))
                    llmMessages.Add(new LlmMessage { Role = LlmRole.System, Content = txt });
                continue;
            }

            if (msg.Role == ChatRole.Tool)
            {
                foreach (var item in msg.Contents)
                {
                    if (item is FunctionResultContent frc)
                    {
                        var text = ExtractToolResultText(frc.Result, pendingVisionImages);
                        callIdToName.TryGetValue(frc.CallId, out var toolName);
                        llmMessages.Add(new LlmMessage
                        {
                            Role = LlmRole.Tool,
                            ToolCallId = frc.CallId,
                            ToolName = toolName,
                            Content = text
                        });
                    }
                }
                continue;
            }

            if (msg.Role == ChatRole.Assistant)
            {
                FlushVisionImagesIfAny(llmMessages, pendingVisionImages);
                var calls = new List<LlmToolCall>();
                foreach (var fc in msg.Contents.OfType<FunctionCallContent>())
                {
                    callIdToName[fc.CallId] = fc.Name;
                    var argsJson = fc.Arguments != null ? JsonSerializer.Serialize(fc.Arguments) : "{}";
                    calls.Add(new LlmToolCall(fc.CallId, fc.Name, argsJson));
                }

                var reasoning = string.Concat(msg.Contents.OfType<TextReasoningContent>().Select(r => r.Text));
                llmMessages.Add(new LlmMessage
                {
                    Role = LlmRole.Assistant,
                    Content = msg.Text ?? string.Empty,
                    ReasoningContent = string.IsNullOrEmpty(reasoning) ? null : reasoning,
                    ToolCalls = calls
                });
                continue;
            }

            FlushVisionImagesIfAny(llmMessages, pendingVisionImages);
            var userImages = msg.Contents
                .OfType<DataContent>()
                .Where(dc => !dc.Data.IsEmpty)
                .Select(dc => new LlmImageAttachment(dc.Data.ToArray(), dc.MediaType ?? "image/png", "user-attachment"))
                .ToList();

            llmMessages.Add(new LlmMessage
            {
                Role = LlmRole.User,
                Content = msg.Text ?? string.Empty,
                Images = userImages
            });
        }

        FlushVisionImagesIfAny(llmMessages, pendingVisionImages);

        var toolDefs = new List<LlmToolDefinition>();
        if (options?.Tools != null)
        {
            foreach (var tool in options.Tools)
            {
                // MAF handoff tools are AIFunctionDeclaration instances (not invocable AIFunction),
                // so match the declaration base to keep handoff_to_* tools visible to the model.
                if (tool is AIFunctionDeclaration fn)
                {
                    toolDefs.Add(new LlmToolDefinition(
                        fn.Name,
                        fn.Description ?? string.Empty,
                        fn.JsonSchema));
                }
            }
        }

        return new LlmChatRequest
        {
            Messages = llmMessages,
            Tools = toolDefs,
            Temperature = options?.Temperature ?? _profile.Temperature,
            MaxTokens = options?.MaxOutputTokens ?? _profile.MaxTokens
        };
    }

    private void FlushVisionImagesIfAny(List<LlmMessage> llmMessages, List<LlmImageAttachment> pending)
    {
        if (pending.Count == 0) return;
        if (_profile.SupportsVision)
        {
            llmMessages.Add(new LlmMessage
            {
                Role = LlmRole.User,
                Content = "Attached viewport capture(s) returned by the tool call above for visual geometry inspection.",
                Images = [.. pending]
            });
        }
        pending.Clear();
    }

    private static string ExtractToolResultText(object? result, List<LlmImageAttachment> imagesOut)
    {
        if (result == null) return "OK";
        if (result is string s) return s;

        if (result is IEnumerable<AIContent> contents)
        {
            var texts = new List<string>();
            foreach (var c in contents)
            {
                if (c is TextContent tc && !string.IsNullOrEmpty(tc.Text))
                {
                    texts.Add(tc.Text);
                }
                else if (c is DataContent dc && !dc.Data.IsEmpty)
                {
                    imagesOut.Add(new LlmImageAttachment(dc.Data.ToArray(), dc.MediaType ?? "image/png"));
                }
                else if (c is ErrorContent ec && !string.IsNullOrEmpty(ec.Message))
                {
                    texts.Add($"Error: {ec.Message}");
                }
            }
            return texts.Count > 0 ? string.Join("\n", texts) : "OK";
        }

        if (result is JsonElement je) return je.GetRawText();
        return JsonSerializer.Serialize(result);
    }

    private static ChatResponse ToChatResponse(LlmChatResponse resp)
    {
        var contents = new List<AIContent>();
        if (!string.IsNullOrEmpty(resp.ReasoningText))
            contents.Add(new TextReasoningContent(resp.ReasoningText));
        if (!string.IsNullOrEmpty(resp.Text))
            contents.Add(new TextContent(resp.Text));
        foreach (var tc in resp.ToolCalls)
            contents.Add(new FunctionCallContent(tc.Id, tc.Name, ParseArgsDict(tc.ArgumentsJson)));

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            Usage = resp.Usage is { } usage
                ? new UsageDetails
                {
                    InputTokenCount = usage.InputTokens,
                    OutputTokenCount = usage.OutputTokens,
                    TotalTokenCount = usage.TotalTokens
                }
                : null
        };
    }

    private static IDictionary<string, object?> ParseArgsDict(string json)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return dict;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return dict;
            foreach (var prop in doc.RootElement.EnumerateObject())
                dict[prop.Name] = prop.Value.Clone();
        }
        catch { }
        return dict;
    }
}
