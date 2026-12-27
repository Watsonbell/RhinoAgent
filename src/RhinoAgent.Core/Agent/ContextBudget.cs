using System.Globalization;
using System.Text;
using RhinoAgent.Core.Config;
using RhinoAgent.Core.Llm;

namespace RhinoAgent.Core.Agent;

/// <summary>
/// Lightweight offline token/cost estimator and long-session compactor.
/// All numbers are estimates (no external tokenizer dependency) used for UI budgeting only.
/// </summary>
public static class ContextBudget
{
    public static long EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var cjk = 0;
        var other = 0;
        foreach (var c in text)
        {
            if (c > 0x2E80) cjk++;
            else other++;
        }
        // CJK ~1.4 tokens/char, ASCII/code ~0.28 tokens/char
        return (long)Math.Ceiling(cjk * 1.4 + other * 0.28);
    }

    public static long EstimateSessionTokens(AgentSessionData session, string? extraInstructions = null)
    {
        long total = EstimateTokens(extraInstructions);
        total += EstimateTokens(session.CompactedSummary);
        foreach (var item in session.Transcript)
        {
            total += EstimateTokens(item.Content);
            if (!string.IsNullOrWhiteSpace(item.ToolArgsJson)) total += EstimateTokens(item.ToolArgsJson);
            if (!string.IsNullOrWhiteSpace(item.ToolResult)) total += EstimateTokens(item.ToolResult);
        }
        return total;
    }

    public static double EstimateCostUsd(LlmProfile? profile, long inputTokens, long outputTokens)
    {
        if (profile == null || (inputTokens <= 0 && outputTokens <= 0)) return 0;
        var (inPrice, outPrice) = LlmPricing.GetPricePerMillion(profile);
        return (inputTokens / 1_000_000.0) * inPrice + (outputTokens / 1_000_000.0) * outPrice;
    }

    /// <summary>
    /// Compacts older transcript entries into a single summary when the session exceeds budget.
    /// Keeps the most recent 6 items untouched, drops bulky tool payloads and old image base64.
    /// </summary>
    public static bool CompactIfNeeded(AgentSessionData session, int budgetTokens, string? extraInstructions = null)
    {
        if (budgetTokens <= 2000) return false;
        var estimated = EstimateSessionTokens(session, extraInstructions);
        if (estimated <= budgetTokens) return false;

        var items = session.Transcript;
        if (items.Count <= 8) return false;

        var keepFrom = Math.Max(1, items.Count - 6);
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(session.CompactedSummary))
        {
            sb.Append(session.CompactedSummary.Trim()).Append('\n');
        }
        sb.Append("## Earlier turns (compacted)\n");
        for (var i = 0; i < keepFrom; i++)
        {
            var item = items[i];
            if (item.Role == "metrics") continue;
            if (item.Role == "image")
            {
                sb.Append("- [viewport image omitted]\n");
                continue;
            }
            if (item.Role == "tool")
            {
                var summary = (item.ToolResult ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (summary.Length > 160) summary = summary[..160] + "…";
                sb.Append("- Tool ").Append(item.ToolName).Append(": ")
                  .Append(item.IsError ? "error" : "ok").Append(' ')
                  .Append(summary).Append('\n');
                continue;
            }
            var content = (item.Content ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (content.Length > 420) content = content[..420] + "…";
            sb.Append(item.Role == "user" ? "- User: " : "- Assistant: ").Append(content).Append('\n');
        }

        var summaryText = sb.ToString();
        if (summaryText.Length > 8000) summaryText = summaryText[..8000] + "\n…(truncated)";
        session.CompactedSummary = summaryText;
        session.Transcript = items.Skip(keepFrom).ToList();
        // Reset the MAF serialized session so the compacted summary is injected as fresh context.
        session.SerializedMafSessionJson = null;
        return true;
    }

    public static string BuildCompactedSection(AgentSessionData session)
        => string.IsNullOrWhiteSpace(session.CompactedSummary)
            ? string.Empty
            : "\n\n## Compacted Earlier Context\n" + session.CompactedSummary;

    public static string FormatUsd(double usd)
        => usd <= 0 ? "-" : "$" + usd.ToString(usd < 0.01 ? "0.0000" : "0.00", CultureInfo.InvariantCulture);
}
