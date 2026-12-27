using RhinoAgent.Core.Config;

namespace RhinoAgent.Core.Llm;

public interface ILlmClient
{
    Task<LlmChatResponse> StreamChatAsync(
        LlmChatRequest request,
        Action<LlmStreamEvent>? onEvent = null,
        CancellationToken ct = default);

    Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken ct = default);
}

public static class LlmClientFactory
{
    public static ILlmClient Create(LlmProfile profile, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.Provider switch
        {
            LlmProviderType.OpenAICompatible => new OpenAiCompatibleClient(profile, httpClient),
            LlmProviderType.Anthropic => new AnthropicClient(profile, httpClient),
            LlmProviderType.Gemini => new GeminiClient(profile, httpClient),
            _ => throw new NotSupportedException($"Unsupported provider: {profile.Provider}")
        };
    }
}
