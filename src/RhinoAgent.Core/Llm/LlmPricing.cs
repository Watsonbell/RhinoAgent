using RhinoAgent.Core.Config;

namespace RhinoAgent.Core.Llm;

/// <summary>Offline model pricing table (USD per 1M tokens) with per-profile override.</summary>
public static class LlmPricing
{
    public static (double Input, double Output) GetPricePerMillion(LlmProfile profile)
    {
        if (profile.InputPricePerMillionUsd > 0 || profile.OutputPricePerMillionUsd > 0)
            return (profile.InputPricePerMillionUsd, profile.OutputPricePerMillionUsd);

        var model = (profile.Model ?? string.Empty).ToLowerInvariant();
        if (model.Contains("deepseek-reasoner")) return (0.55, 2.19);
        if (model.Contains("deepseek")) return (0.27, 1.10);
        if (model.Contains("claude-opus")) return (15.0, 75.0);
        if (model.Contains("claude-sonnet")) return (3.0, 15.0);
        if (model.Contains("claude-haiku")) return (0.8, 4.0);
        if (model.Contains("gpt-4o-mini")) return (0.15, 0.60);
        if (model.Contains("gpt-4o") || model.Contains("gpt-4.1")) return (2.50, 10.0);
        if (model.Contains("o3-mini")) return (1.10, 4.40);
        if (model.Contains("qwen-max")) return (1.60, 6.40);
        if (model.Contains("qwen-plus")) return (0.40, 1.20);
        if (model.Contains("gemini-2.5-pro")) return (1.25, 10.0);
        if (model.Contains("gemini-2.5-flash")) return (0.30, 2.50);
        if (profile.BaseUrl.Contains("127.0.0.1") || profile.BaseUrl.Contains("localhost"))
            return (0, 0); // local/offline inference has no API cost
        return (0, 0); // unknown pricing: leave cost blank rather than guessing
    }
}
