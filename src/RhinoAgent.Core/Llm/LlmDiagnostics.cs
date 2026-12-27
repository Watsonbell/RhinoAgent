using System.Text.Json;

namespace RhinoAgent.Core.Llm;

/// <summary>
/// Shared token-usage extraction and human-readable connection failure diagnostics
/// across OpenAI-compatible, Anthropic and Gemini endpoints.
/// </summary>
public static class LlmDiagnostics
{
    public static LlmTokenUsage? ParseOpenAiUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            return null;

        return new LlmTokenUsage
        {
            InputTokens = ReadLong(usage, "prompt_tokens", "input_tokens", "promptTokens"),
            OutputTokens = ReadLong(usage, "completion_tokens", "output_tokens", "completionTokens"),
        };
    }

    public static LlmTokenUsage? ParseAnthropicUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            return null;

        var input = ReadLong(usage, "input_tokens", "prompt_tokens");
        var output = ReadLong(usage, "output_tokens", "completion_tokens");
        return input > 0 || output > 0 ? new LlmTokenUsage { InputTokens = input, OutputTokens = output } : null;
    }

    public static LlmTokenUsage? ParseGeminiUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usageMetadata", out var usage) || usage.ValueKind != JsonValueKind.Object)
            return null;

        var input = ReadLong(usage, "promptTokenCount", "prompt_tokens");
        var output = ReadLong(usage, "candidatesTokenCount", "completion_tokens");
        return input > 0 || output > 0 ? new LlmTokenUsage { InputTokens = input, OutputTokens = output } : null;
    }

    public static string FormatConnectionFailure(int? statusCode, string body, Exception? ex = null)
    {
        var detail = Truncate((body ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim(), 180);

        if (ex != null && statusCode == null)
            return $"未连接成功：连接异常（{ex.Message}）";

        if (statusCode == 401 || statusCode == 403)
            return "未连接成功：API Key 无效或没有访问权限" + (detail.Length > 0 ? $"（HTTP {statusCode}：{detail}）" : "");

        if (statusCode == 402 ||
            (statusCode == 429 && ContainsQuota(detail)) ||
            ContainsQuota(detail))
            return "未连接成功：没有 token 额度 / 余额不足或配额已耗尽" + (statusCode.HasValue ? $"（HTTP {statusCode}）" : "");

        if (statusCode == 429)
            return "未连接成功：请求频率超限，请稍后再试" + (detail.Length > 0 ? $"（{detail}）" : "");

        if (statusCode.HasValue)
            return $"未连接成功（HTTP {statusCode}）" + (detail.Length > 0 ? $"：{detail}" : "");

        return "未连接成功" + (detail.Length > 0 ? $"：{detail}" : "");
    }

    private static bool ContainsQuota(string text)
        => text.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase)
           || text.Contains("quota", StringComparison.OrdinalIgnoreCase)
           || text.Contains("credit", StringComparison.OrdinalIgnoreCase)
           || text.Contains("balance", StringComparison.OrdinalIgnoreCase)
           || text.Contains("额度", StringComparison.Ordinal)
           || text.Contains("余额", StringComparison.Ordinal);

    private static long ReadLong(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var val) &&
                val.ValueKind == JsonValueKind.Number &&
                val.TryGetInt64(out var n))
            {
                return n;
            }
        }
        return 0;
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";
}
