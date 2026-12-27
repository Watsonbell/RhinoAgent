using System.Text;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RhinoAgent.Core.Config;
using RhinoAgent.Core.Llm;

namespace RhinoAgent.Core.Agent;

/// <summary>
/// Builds automatic per-turn context from the live Rhino document (selected objects +
/// a small viewport image when the active model supports vision), bounded by a char budget.
/// </summary>
public static class AutoContext
{
    public static async Task<List<AIContent>> BuildAsync(
        McpClient client,
        AgentConfig config,
        LlmProfile profile,
        Action<AgentUiEvent>? onStatus = null,
        CancellationToken ct = default)
    {
        var contents = new List<AIContent>();
        if (!config.EnableAutoContext) return contents;

        var maxChars = Math.Clamp(config.AutoContextMaxChars, 300, 12000);
        var notes = new List<string>();

        try
        {
            var sel = await client.CallToolAsync("rhino_get_selection",
                new Dictionary<string, object?>(), cancellationToken: ct).ConfigureAwait(false);
            var text = ExtractText(sel);
            if (text.Length > 0)
            {
                notes.Add("当前选区：\n" + Truncate(text, maxChars));
            }
        }
        catch
        {
            // Selection context is best-effort; never block the conversation.
        }

        if (profile.SupportsVision)
        {
            try
            {
                var cap = await client.CallToolAsync("rhino_capture_viewport",
                    new Dictionary<string, object?>
                    {
                        ["width"] = 480,
                        ["height"] = 360,
                        ["zoomExtents"] = false
                    }, cancellationToken: ct).ConfigureAwait(false);
                var img = cap.Content.OfType<ImageContentBlock>().FirstOrDefault();
                if (img != null && !img.DecodedData.IsEmpty)
                {
                    contents.Add(new DataContent(img.DecodedData.ToArray(), img.MimeType));
                    notes.Add("已自动附带当前 Rhino 视口缩略图（480x360）。");
                }
            }
            catch
            {
                // Viewport capture is best-effort.
            }
        }

        if (notes.Count == 0) return contents;
        var header = "[自动上下文 · 由 RhinoAgent 实时采集，优先于推测]\n" + string.Join("\n", notes) + "\n";
        contents.Insert(0, new TextContent(header));
        onStatus?.Invoke(new AgentUiEvent(AgentEventKind.Status,
            profile.SupportsVision ? "已附带当前选区与视口上下文" : "已附带当前选区上下文"));
        return contents;
    }

    private static string ExtractText(CallToolResult? result)
    {
        if (result == null) return string.Empty;
        var sb = new StringBuilder();
        foreach (var block in result.Content)
        {
            if (block is TextContentBlock t && !string.IsNullOrWhiteSpace(t.Text))
                sb.Append(t.Text.Trim()).Append('\n');
        }
        return sb.ToString().Trim();
    }

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text[..max] + "…";
}
