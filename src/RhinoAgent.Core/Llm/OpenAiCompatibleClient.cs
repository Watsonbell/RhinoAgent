using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RhinoAgent.Core.Config;

namespace RhinoAgent.Core.Llm;

/// <summary>
/// Client for OpenAI Chat Completions and compatible endpoints (DeepSeek, Qwen, Ollama, vLLM, OneAPI).
/// Handles both SSE streaming and fallback non-streaming JSON responses.
/// </summary>
public sealed class OpenAiCompatibleClient : ILlmClient
{
    private readonly LlmProfile _profile;
    private readonly HttpClient _http;

    public OpenAiCompatibleClient(LlmProfile profile, HttpClient? httpClient = null)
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
                Messages = [new LlmMessage { Role = LlmRole.User, Content = "Reply with OK only." }],
                MaxTokens = 16,
                Temperature = 0
            };
            var payload = BuildPayload(req, stream: false);
            using var httpReq = CreateHttpRequest(payload);
            using var resp = await _http.SendAsync(httpReq, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, LlmDiagnostics.FormatConnectionFailure((int)resp.StatusCode, body));
            }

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
        var payload = BuildPayload(request, stream: true, includeUsage: true);
        using var httpReq = CreateHttpRequest(payload);
        using var resp = await _http.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode == 400)
        {
            // Some OpenAI-compatible gateways reject stream_options; retry once without it.
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            resp.Dispose();
            httpReq.Dispose();
            payload = BuildPayload(request, stream: true, includeUsage: false);
            using var retryReq = CreateHttpRequest(payload);
            var retryResp = await _http.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!retryResp.IsSuccessStatusCode)
            {
                var retryErr = await retryResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new HttpRequestException($"LLM API returned {(int)retryResp.StatusCode}: {Truncate(retryErr, 600)}");
            }
            return await ReadStreamAsync(retryResp, request, onEvent, ct).ConfigureAwait(false);
        }

        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException($"LLM API returned {(int)resp.StatusCode}: {Truncate(errBody, 600)}");
        }

        return await ReadStreamAsync(resp, request, onEvent, ct).ConfigureAwait(false);
    }

    private async Task<LlmChatResponse> ReadStreamAsync(
        HttpResponseMessage resp,
        LlmChatRequest request,
        Action<LlmStreamEvent>? onEvent,
        CancellationToken ct)
    {

        var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (!mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var single = ParseNonStreamingResponse(body);
            if (!string.IsNullOrEmpty(single.ReasoningText))
                onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.ReasoningDelta, single.ReasoningText));
            if (!string.IsNullOrEmpty(single.Text))
                onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.TextDelta, single.Text));
            if (single.ToolCalls.Count > 0)
                onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.ToolCallsReady, Response: single));
            onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.Completed, Response: single));
            return single;
        }

        var textBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();
        var toolAccums = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();
        LlmTokenUsage? usage = null;
        string? finishReason = null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line == null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var data = line["data:".Length..].Trim();
            if (data == "[DONE]") break;
            if (string.IsNullOrEmpty(data)) continue;

            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            var chunkUsage = LlmDiagnostics.ParseOpenAiUsage(root);
            if (chunkUsage != null)
            {
                // Providers that emit usage on multiple chunks report cumulative totals.
                usage = chunkUsage;
            }
            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                continue;

            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
            {
                finishReason = fr.GetString();
            }

            if (!choice.TryGetProperty("delta", out var delta)) continue;

            if (delta.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String)
            {
                var rText = rc.GetString();
                if (!string.IsNullOrEmpty(rText))
                {
                    reasoningBuilder.Append(rText);
                    onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.ReasoningDelta, rText));
                }
            }

            if (delta.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
            {
                var chunk = contentEl.GetString();
                if (!string.IsNullOrEmpty(chunk))
                {
                    textBuilder.Append(chunk);
                    onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.TextDelta, chunk));
                }
            }

            if (delta.TryGetProperty("tool_calls", out var tcArr) && tcArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var tc in tcArr.EnumerateArray())
                {
                    var idx = tc.TryGetProperty("index", out var idxEl) ? idxEl.GetInt32() : 0;
                    if (!toolAccums.TryGetValue(idx, out var acc))
                    {
                        acc = ($"call_{idx}", string.Empty, new StringBuilder());
                    }

                    if (tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                    {
                        var idStr = idEl.GetString();
                        if (!string.IsNullOrEmpty(idStr)) acc.Id = idStr;
                    }

                    if (tc.TryGetProperty("function", out var fn))
                    {
                        if (fn.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                        {
                            var nameStr = nameEl.GetString();
                            if (!string.IsNullOrEmpty(nameStr)) acc.Name += nameStr;
                        }
                        if (fn.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.String)
                        {
                            acc.Args.Append(argsEl.GetString());
                        }
                    }

                    toolAccums[idx] = acc;
                }
            }
        }

        var toolCalls = toolAccums.Values
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .Select(t => new LlmToolCall(t.Id, t.Name, t.Args.Length > 0 ? t.Args.ToString() : "{}"))
            .ToList();

        var finalResponse = new LlmChatResponse
        {
            Text = textBuilder.ToString(),
            ReasoningText = reasoningBuilder.Length > 0 ? reasoningBuilder.ToString() : null,
            ToolCalls = toolCalls,
            FinishReason = finishReason,
            Usage = usage
        };

        if (toolCalls.Count > 0)
            onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.ToolCallsReady, Response: finalResponse));
        onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.Completed, Response: finalResponse));
        return finalResponse;
    }

    private HttpRequestMessage CreateHttpRequest(JsonObject payload)
    {
        var baseUrl = _profile.BaseUrl.TrimEnd('/');
        var endpoint = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : $"{baseUrl}/chat/completions";

        var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(_profile.ApiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _profile.ApiKey.Trim());
        }

        foreach (var kv in _profile.ExtraHeaders)
        {
            req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }

        return req;
    }

    private JsonObject BuildPayload(LlmChatRequest request, bool stream, bool includeUsage = false)
    {
        var msgs = new JsonArray();
        foreach (var m in request.Messages)
        {
            var obj = new JsonObject
            {
                ["role"] = m.Role switch
                {
                    LlmRole.System => "system",
                    LlmRole.User => "user",
                    LlmRole.Assistant => "assistant",
                    LlmRole.Tool => "tool",
                    _ => "user"
                }
            };

            if (m.Role == LlmRole.Tool)
            {
                obj["tool_call_id"] = m.ToolCallId ?? string.Empty;
                obj["content"] = m.Content;
            }
            else if (m.Role == LlmRole.Assistant && m.ToolCalls.Count > 0)
            {
                obj["content"] = string.IsNullOrEmpty(m.Content) ? null : m.Content;
                if (!string.IsNullOrEmpty(m.ReasoningContent))
                {
                    obj["reasoning_content"] = m.ReasoningContent;
                }
                var tcArr = new JsonArray();
                foreach (var tc in m.ToolCalls)
                {
                    tcArr.Add(new JsonObject
                    {
                        ["id"] = tc.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = tc.Name,
                            ["arguments"] = tc.ArgumentsJson
                        }
                    });
                }
                obj["tool_calls"] = tcArr;
            }
            else if (m.Images.Count > 0 && (_profile.SupportsVision || m.Images.Any(i => i.Label == "user-attachment")))
            {
                var parts = new JsonArray();
                if (!string.IsNullOrWhiteSpace(m.Content))
                {
                    parts.Add(new JsonObject { ["type"] = "text", ["text"] = m.Content });
                }
                foreach (var img in m.Images)
                {
                    var b64 = Convert.ToBase64String(img.Bytes);
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject
                        {
                            ["url"] = $"data:{img.MimeType};base64,{b64}"
                        }
                    });
                }
                obj["content"] = parts;
            }
            else
            {
                obj["content"] = m.Content;
            }

            msgs.Add(obj);
        }

        var root = new JsonObject
        {
            ["model"] = _profile.Model,
            ["messages"] = msgs,
            ["temperature"] = request.Temperature,
            ["max_tokens"] = request.MaxTokens,
            ["stream"] = stream
        };

        if (stream && includeUsage)
        {
            root["stream_options"] = new JsonObject { ["include_usage"] = true };
        }

        if (request.Tools.Count > 0)
        {
            var toolsArr = new JsonArray();
            foreach (var tool in request.Tools)
            {
                var schemaNode = JsonNode.Parse(tool.ParametersSchema.GetRawText()) ?? new JsonObject { ["type"] = "object" };
                toolsArr.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = schemaNode
                    }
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
        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
        {
            return new LlmChatResponse();
        }

        var choice = choices[0];
        var finishReason = choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String
            ? fr.GetString()
            : null;
        if (!choice.TryGetProperty("message", out var msg))
        {
            return new LlmChatResponse { FinishReason = finishReason };
        }

        var text = msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
            ? c.GetString() ?? string.Empty
            : string.Empty;
        var reasoning = msg.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String
            ? rc.GetString()
            : null;

        var toolCalls = new List<LlmToolCall>();
        if (msg.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
        {
            foreach (var tc in tcs.EnumerateArray())
            {
                var id = tc.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                if (!tc.TryGetProperty("function", out var fn)) continue;
                var name = fn.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                var args = fn.TryGetProperty("arguments", out var aEl) ? aEl.GetString() ?? "{}" : "{}";
                if (!string.IsNullOrWhiteSpace(name))
                    toolCalls.Add(new LlmToolCall(id, name, args));
            }
        }

        return new LlmChatResponse
        {
            Text = text,
            ReasoningText = reasoning,
            ToolCalls = toolCalls,
            FinishReason = finishReason,
            Usage = LlmDiagnostics.ParseOpenAiUsage(root)
        };
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max] + "...";
}
