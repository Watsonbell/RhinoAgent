using System.Text.Json;

namespace RhinoAgent.Core.Llm;

public enum LlmRole
{
    System,
    User,
    Assistant,
    Tool
}

public sealed record LlmImageAttachment(
    byte[] Bytes,
    string MimeType = "image/png",
    string? Label = null);

public sealed record LlmToolCall(
    string Id,
    string Name,
    string ArgumentsJson);

public sealed record LlmToolDefinition(
    string Name,
    string Description,
    JsonElement ParametersSchema);

public sealed class LlmMessage
{
    public LlmRole Role { get; init; }
    public string Content { get; init; } = string.Empty;
    public string? ReasoningContent { get; init; }
    public List<LlmToolCall> ToolCalls { get; init; } = [];
    public string? ToolCallId { get; init; }
    public string? ToolName { get; init; }
    public List<LlmImageAttachment> Images { get; init; } = [];
}

public sealed class LlmChatRequest
{
    public List<LlmMessage> Messages { get; init; } = [];
    public List<LlmToolDefinition> Tools { get; init; } = [];
    public double Temperature { get; init; } = 0.2;
    public int MaxTokens { get; init; } = 32768;
}

public sealed class LlmTokenUsage
{
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long TotalTokens => (InputTokens > 0 || OutputTokens > 0)
        ? (InputTokens + OutputTokens)
        : 0;

    public void Add(LlmTokenUsage? other)
    {
        if (other == null) return;
        InputTokens += other.InputTokens;
        OutputTokens += other.OutputTokens;
    }
}

public sealed class LlmChatResponse
{
    public string Text { get; init; } = string.Empty;
    public string? ReasoningText { get; init; }
    public List<LlmToolCall> ToolCalls { get; init; } = [];
    public string? FinishReason { get; init; }
    public LlmTokenUsage? Usage { get; set; }
}

public enum LlmStreamEventType
{
    ReasoningDelta,
    TextDelta,
    ToolCallsReady,
    Completed
}

public sealed record LlmStreamEvent(
    LlmStreamEventType Type,
    string? Delta = null,
    LlmChatResponse? Response = null);
