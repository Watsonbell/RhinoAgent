using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RhinoAgent.Core.Config;

namespace RhinoAgent.Core.Llm;

/// <summary>
/// Client for Anthropic Messages API (/v1/messages) with streaming SSE, tool calling, and Vision.
/// </summary>
public sealed class AnthropicClient : ILlmClient
{
    private readonly LlmProfile _profile;
    private readonly HttpClient _http;

    public AnthropicClient(LlmProfile profile, HttpClient? httpClient = null)
    {
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _http = httpClient ?? new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(profile.TimeoutSeconds, 15, 600))
        };
    }

    public async Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken ct = default)
    {
        try
        {
            var req = new LlmChatRequest
            {
                Messages = [new LlmMessage { Role = LlmRole.User, Content = "Reply OK only." }],
                MaxTokens = 16,
                Temperature = 0
            };
            var payload = BuildPayload(req, stream: false);
            using var httpReq = CreateHttpRequest(payload);
            using var resp = await _http.SendAsync(httpReq, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, LlmDiagnostics.FormatConnectionFailure((int)resp.StatusCode, body));

            var parsed = ParseNonStreamingResponse(body);
            return (true, $"连接成功，模型响应: {Truncate(parsed.Text.Trim(), 80)}");
        }
        catch (Exception ex)
        {
            return (false, LlmDiagnostics.FormatConnectionFailure(null, string.Empty, ex));
        }
    }

    public async Task<LlmChatResponse> StreamChatAsync(
        LlmChatRequest request,
        Action<LlmStreamEvent>? onEvent = null,
        CancellationToken ct = default)
    {
        var payload = BuildPayload(request, stream: true);
        using var httpReq = CreateHttpRequest(payload);
        using var resp = await _http.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException($"Anthropic API returned {(int)resp.StatusCode}: {Truncate(errBody, 600)}");
        }

        var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (!mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = ParseNonStreamingResponse(body);
            if (!string.IsNullOrEmpty(parsed.Text))
                onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.TextDelta, parsed.Text));
            if (parsed.ToolCalls.Count > 0)
                onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.ToolCallsReady, Response: parsed));
            onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.Completed, Response: parsed));
            return parsed;
        }

        var textBuilder = new StringBuilder();
        var toolBlocks = new Dictionary<int, (string Id, string Name, StringBuilder Json)>();
        var usage = new LlmTokenUsage();
        string? finishReason = null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line == null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var data = line["data:".Length..].Trim();
            if (string.IsNullOrEmpty(data)) continue;

            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            var eventType = root.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;

            switch (eventType)
            {
                case "message_start":
                    if (root.TryGetProperty("message", out var startMsg))
                    {
                        var startUsage = LlmDiagnostics.ParseAnthropicUsage(startMsg);
                        if (startUsage != null) usage.InputTokens = Math.Max(usage.InputTokens, startUsage.InputTokens);
                    }
                    break;

                case "content_block_start":
                    if (root.TryGetProperty("index", out var idxEl) &&
                        root.TryGetProperty("content_block", out var cb) &&
                        cb.TryGetProperty("type", out var cbType) &&
                        cbType.GetString() == "tool_use")
                    {
                        var idx = idxEl.GetInt32();
                        var id = cb.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? $"tool_{idx}" : $"tool_{idx}";
                        var name = cb.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                        toolBlocks[idx] = (id, name, new StringBuilder());
                    }
                    break;

                case "content_block_delta":
                    if (root.TryGetProperty("delta", out var delta))
                    {
                        var dType = delta.TryGetProperty("type", out var dtEl) ? dtEl.GetString() : null;
                        if (dType == "text_delta" && delta.TryGetProperty("text", out var txtEl))
                        {
                            var chunk = txtEl.GetString();
                            if (!string.IsNullOrEmpty(chunk))
                            {
                                textBuilder.Append(chunk);
                                onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.TextDelta, chunk));
                            }
                        }
                        else if (dType == "input_json_delta" &&
                                 root.TryGetProperty("index", out var dIdx) &&
                                 toolBlocks.TryGetValue(dIdx.GetInt32(), out var tb) &&
                                 delta.TryGetProperty("partial_json", out var pj))
                        {
                            tb.Json.Append(pj.GetString());
                        }
                    }
                    break;

                case "message_delta":
                    if (root.TryGetProperty("delta", out var md) &&
                        md.TryGetProperty("stop_reason", out var sr) &&
                        sr.ValueKind == JsonValueKind.String)
                    {
                        finishReason = sr.GetString();
                    }
                    var deltaUsage = LlmDiagnostics.ParseAnthropicUsage(root);
                    if (deltaUsage != null)
                        usage.OutputTokens = Math.Max(usage.OutputTokens, deltaUsage.OutputTokens);
                    break;
            }
        }

        var toolCalls = toolBlocks.OrderBy(kv => kv.Key)
            .Select(kv => new LlmToolCall(
                kv.Value.Id,
                kv.Value.Name,
                kv.Value.Json.Length > 0 ? kv.Value.Json.ToString() : "{}"))
            .ToList();

        var finalResp = new LlmChatResponse
        {
            Text = textBuilder.ToString(),
            ToolCalls = toolCalls,
            FinishReason = finishReason,
            Usage = usage.InputTokens > 0 || usage.OutputTokens > 0 ? usage : null
        };

        if (toolCalls.Count > 0)
            onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.ToolCallsReady, Response: finalResp));
        onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.Completed, Response: finalResp));
        return finalResp;
    }

    private HttpRequestMessage CreateHttpRequest(JsonObject payload)
    {
        var baseUrl = _profile.BaseUrl.TrimEnd('/');
        var endpoint = baseUrl.EndsWith("/v1/messages", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : $"{baseUrl}/v1/messages";

        var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };

        req.Headers.TryAddWithoutValidation("x-api-key", _profile.ApiKey.Trim());
        req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        foreach (var kv in _profile.ExtraHeaders)
            req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        return req;
    }

    private JsonObject BuildPayload(LlmChatRequest request, bool stream)
    {
        var systemParts = new List<string>();
        var msgs = new JsonArray();

        for (var i = 0; i < request.Messages.Count; i++)
        {
            var m = request.Messages[i];
            if (m.Role == LlmRole.System)
            {
                if (!string.IsNullOrWhiteSpace(m.Content)) systemParts.Add(m.Content);
                continue;
            }

            if (m.Role == LlmRole.Tool)
            {
                // Merge consecutive tool messages into one Anthropic user turn
                var blocks = new JsonArray();
                while (i < request.Messages.Count && request.Messages[i].Role == LlmRole.Tool)
                {
                    var tm = request.Messages[i];
                    blocks.Add(new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = tm.ToolCallId ?? string.Empty,
                        ["content"] = tm.Content
                    });
                    i++;
                }
                i--;
                msgs.Add(new JsonObject { ["role"] = "user", ["content"] = blocks });
                continue;
            }

            if (m.Role == LlmRole.Assistant)
            {
                var blocks = new JsonArray();
                if (!string.IsNullOrEmpty(m.Content))
                    blocks.Add(new JsonObject { ["type"] = "text", ["text"] = m.Content });
                foreach (var tc in m.ToolCalls)
                {
                    JsonNode inputNode;
                    try { inputNode = JsonNode.Parse(tc.ArgumentsJson) ?? new JsonObject(); }
                    catch { inputNode = new JsonObject(); }

                    blocks.Add(new JsonObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = tc.Id,
                        ["name"] = tc.Name,
                        ["input"] = inputNode
                    });
                }
                msgs.Add(new JsonObject { ["role"] = "assistant", ["content"] = blocks });
                continue;
            }

            var userBlocks = new JsonArray();
            if (!string.IsNullOrEmpty(m.Content))
                userBlocks.Add(new JsonObject { ["type"] = "text", ["text"] = m.Content });
            if (_profile.SupportsVision || m.Images.Any(i => i.Label == "user-attachment"))
            {
                foreach (var img in m.Images)
                {
                    userBlocks.Add(new JsonObject
                    {
                        ["type"] = "image",
                        ["source"] = new JsonObject
                        {
                            ["type"] = "base64",
                            ["media_type"] = img.MimeType,
                            ["data"] = Convert.ToBase64String(img.Bytes)
                        }
                    });
                }
            }
            msgs.Add(new JsonObject { ["role"] = "user", ["content"] = userBlocks });
        }

        var root = new JsonObject
        {
            ["model"] = _profile.Model,
            ["max_tokens"] = request.MaxTokens,
            ["temperature"] = request.Temperature,
            ["messages"] = msgs,
            ["stream"] = stream
        };

        if (systemParts.Count > 0)
            root["system"] = string.Join("\n\n", systemParts);

        if (request.Tools.Count > 0)
        {
            var toolsArr = new JsonArray();
            foreach (var t in request.Tools)
            {
                var schemaNode = JsonNode.Parse(t.ParametersSchema.GetRawText()) ?? new JsonObject { ["type"] = "object" };
                toolsArr.Add(new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["input_schema"] = schemaNode
                });
            }
            root["tools"] = toolsArr;
        }

        return root;
    }

    internal static LlmChatResponse ParseNonStreamingResponse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var stopReason = root.TryGetProperty("stop_reason", out var sr) ? sr.GetString() : null;
        var sb = new StringBuilder();
        var calls = new List<LlmToolCall>();

        if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                var type = block.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
                if (type == "text" && block.TryGetProperty("text", out var txt))
                    sb.Append(txt.GetString());
                else if (type == "tool_use")
                {
                    var id = block.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                    var name = block.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                    var input = block.TryGetProperty("input", out var inEl) ? inEl.GetRawText() : "{}";
                    calls.Add(new LlmToolCall(id, name, input));
                }
            }
        }

        return new LlmChatResponse
        {
            Text = sb.ToString(),
            ToolCalls = calls,
            FinishReason = stopReason,
            Usage = LlmDiagnostics.ParseAnthropicUsage(root)
        };
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max] + "...";
}
