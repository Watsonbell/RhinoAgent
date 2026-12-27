using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RhinoAgent.Core.Config;

namespace RhinoAgent.Core.Llm;

/// <summary>
/// Client for Google Gemini Generative Language REST API (generateContent / streamGenerateContent?alt=sse).
/// </summary>
public sealed class GeminiClient : ILlmClient
{
    private readonly LlmProfile _profile;
    private readonly HttpClient _http;

    public GeminiClient(LlmProfile profile, HttpClient? httpClient = null)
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
            var payload = BuildPayload(req);
            using var httpReq = CreateHttpRequest(payload, stream: false);
            using var resp = await _http.SendAsync(httpReq, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, LlmDiagnostics.FormatConnectionFailure((int)resp.StatusCode, body));

            var parsed = ParseChunk(body);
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
        var payload = BuildPayload(request);
        using var httpReq = CreateHttpRequest(payload, stream: true);
        using var resp = await _http.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException($"Gemini API returned {(int)resp.StatusCode}: {Truncate(errBody, 600)}");
        }

        var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (!mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var single = ParseChunk(body);
            if (!string.IsNullOrEmpty(single.Text))
                onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.TextDelta, single.Text));
            if (single.ToolCalls.Count > 0)
                onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.ToolCallsReady, Response: single));
            onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.Completed, Response: single));
            return single;
        }

        var textBuilder = new StringBuilder();
        var toolCalls = new List<LlmToolCall>();
        LlmTokenUsage? latestUsage = null;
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

            var chunk = ParseChunk(data);
            if (chunk.Usage != null) latestUsage = chunk.Usage;
            if (!string.IsNullOrEmpty(chunk.Text))
            {
                textBuilder.Append(chunk.Text);
                onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.TextDelta, chunk.Text));
            }
            if (chunk.ToolCalls.Count > 0)
            {
                toolCalls.AddRange(chunk.ToolCalls);
            }
            if (!string.IsNullOrEmpty(chunk.FinishReason))
            {
                finishReason = chunk.FinishReason;
            }
        }

        var finalResp = new LlmChatResponse
        {
            Text = textBuilder.ToString(),
            ToolCalls = toolCalls,
            FinishReason = finishReason,
            Usage = latestUsage
        };
        if (toolCalls.Count > 0)
            onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.ToolCallsReady, Response: finalResp));
        onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.Completed, Response: finalResp));
        return finalResp;
    }

    private HttpRequestMessage CreateHttpRequest(JsonObject payload, bool stream)
    {
        var baseUrl = _profile.BaseUrl.TrimEnd('/');
        var method = stream ? "streamGenerateContent?alt=sse" : "generateContent";
        var url = $"{baseUrl}/v1beta/models/{_profile.Model}:{method}";

        var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(_profile.ApiKey))
            req.Headers.TryAddWithoutValidation("x-goog-api-key", _profile.ApiKey.Trim());
        foreach (var kv in _profile.ExtraHeaders)
            req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        return req;
    }

    private JsonObject BuildPayload(LlmChatRequest request)
    {
        var sysParts = new JsonArray();
        var contents = new JsonArray();

        for (var i = 0; i < request.Messages.Count; i++)
        {
            var m = request.Messages[i];
            if (m.Role == LlmRole.System)
            {
                if (!string.IsNullOrWhiteSpace(m.Content))
                    sysParts.Add(new JsonObject { ["text"] = m.Content });
                continue;
            }

            if (m.Role == LlmRole.Tool)
            {
                var parts = new JsonArray();
                while (i < request.Messages.Count && request.Messages[i].Role == LlmRole.Tool)
                {
                    var tm = request.Messages[i];
                    parts.Add(new JsonObject
                    {
                        ["functionResponse"] = new JsonObject
                        {
                            ["name"] = tm.ToolName ?? "tool",
                            ["response"] = new JsonObject { ["result"] = tm.Content }
                        }
                    });
                    i++;
                }
                i--;
                contents.Add(new JsonObject { ["role"] = "user", ["parts"] = parts });
                continue;
            }

            var role = m.Role == LlmRole.Assistant ? "model" : "user";
            var msgParts = new JsonArray();
            if (!string.IsNullOrEmpty(m.Content))
                msgParts.Add(new JsonObject { ["text"] = m.Content });

            foreach (var tc in m.ToolCalls)
            {
                JsonNode argsNode;
                try { argsNode = JsonNode.Parse(tc.ArgumentsJson) ?? new JsonObject(); }
                catch { argsNode = new JsonObject(); }
                msgParts.Add(new JsonObject
                {
                    ["functionCall"] = new JsonObject
                    {
                        ["name"] = tc.Name,
                        ["args"] = argsNode
                    }
                });
            }

            if (_profile.SupportsVision || m.Images.Any(i => i.Label == "user-attachment"))
            {
                foreach (var img in m.Images)
                {
                    msgParts.Add(new JsonObject
                    {
                        ["inlineData"] = new JsonObject
                        {
                            ["mimeType"] = img.MimeType,
                            ["data"] = Convert.ToBase64String(img.Bytes)
                        }
                    });
                }
            }

            contents.Add(new JsonObject { ["role"] = role, ["parts"] = msgParts });
        }

        var root = new JsonObject
        {
            ["contents"] = contents,
            ["generationConfig"] = new JsonObject
            {
                ["temperature"] = request.Temperature,
                ["maxOutputTokens"] = request.MaxTokens
            }
        };

        if (sysParts.Count > 0)
        {
            root["systemInstruction"] = new JsonObject { ["parts"] = sysParts };
        }

        if (request.Tools.Count > 0)
        {
            var decls = new JsonArray();
            foreach (var t in request.Tools)
            {
                var schemaNode = SanitizeSchemaForGemini(JsonNode.Parse(t.ParametersSchema.GetRawText()) as JsonObject);
                decls.Add(new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = schemaNode
                });
            }
            root["tools"] = new JsonArray { new JsonObject { ["functionDeclarations"] = decls } };
        }

        return root;
    }

    private static JsonObject SanitizeSchemaForGemini(JsonObject? node)
    {
        if (node == null) return new JsonObject { ["type"] = "object" };
        node.Remove("$schema");
        node.Remove("additionalProperties");
        if (node["type"] is JsonArray typeArr)
        {
            var primary = typeArr.FirstOrDefault(x => x?.GetValue<string>() != "null")?.GetValue<string>() ?? "string";
            node["type"] = primary;
        }
        if (node["properties"] is JsonObject props)
        {
            foreach (var kv in props.ToList())
            {
                if (kv.Value is JsonObject child)
                    SanitizeSchemaForGemini(child);
            }
        }
        if (node["items"] is JsonObject itemsObj)
        {
            SanitizeSchemaForGemini(itemsObj);
        }
        return node;
    }

    internal static LlmChatResponse ParseChunk(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
            return new LlmChatResponse();

        var cand = candidates[0];
        var finish = cand.TryGetProperty("finishReason", out var fr) && fr.ValueKind == JsonValueKind.String
            ? fr.GetString()
            : null;

        var sb = new StringBuilder();
        var calls = new List<LlmToolCall>();
        if (cand.TryGetProperty("content", out var content) &&
            content.TryGetProperty("parts", out var parts) &&
            parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                    sb.Append(txt.GetString());
                else if (part.TryGetProperty("functionCall", out var fc))
                {
                    var name = fc.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                    var args = fc.TryGetProperty("args", out var aEl) ? aEl.GetRawText() : "{}";
                    if (!string.IsNullOrWhiteSpace(name))
                        calls.Add(new LlmToolCall("gem_" + Guid.NewGuid().ToString("N")[..8], name, args));
                }
            }
        }

        return new LlmChatResponse
        {
            Text = sb.ToString(),
            ToolCalls = calls,
            FinishReason = finish,
            Usage = LlmDiagnostics.ParseGeminiUsage(root)
        };
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max] + "...";
}
