using System.Net;
using System.Text;
using System.Text.Json;
using RhinoAgent.Core.Config;
using RhinoAgent.Core.Llm;
using Xunit;

namespace RhinoAgent.Core.Tests;

public sealed class LlmClientTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }

    [Fact]
    public async Task OpenAiClient_StreamsTextAndAccumulatesChunkedToolCalls()
    {
        var sse = string.Join("\n",
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"think...\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"开始\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"建模\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_abc\",\"function\":{\"name\":\"rhino_get_scene_info\",\"arguments\":\"{\"}}]}}]}",
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"}\"}}]},\"finish_reason\":\"tool_calls\"}]}",
            "data: [DONE]");

        string? capturedBody = null;
        var handler = new StubHttpHandler(async req =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync();
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
            return resp;
        });

        var profile = new LlmProfile
        {
            Provider = LlmProviderType.OpenAICompatible,
            BaseUrl = "http://127.0.0.1:11434/v1",
            ApiKey = "test-key",
            Model = "qwen2.5-coder",
            SupportsVision = true
        };

        using var http = new HttpClient(handler);
        var client = LlmClientFactory.Create(profile, http);
        var events = new List<LlmStreamEvent>();

        var result = await client.StreamChatAsync(new LlmChatRequest
        {
            Messages =
            [
                new LlmMessage
                {
                    Role = LlmRole.User,
                    Content = "Inspect viewport",
                    Images = [new LlmImageAttachment([1, 2, 3], "image/png")]
                }
            ]
        }, ev => events.Add(ev));

        Assert.Equal("开始建模", result.Text);
        Assert.Equal("think...", result.ReasoningText);
        Assert.Single(result.ToolCalls);
        Assert.Equal("call_abc", result.ToolCalls[0].Id);
        Assert.Equal("rhino_get_scene_info", result.ToolCalls[0].Name);
        Assert.Equal("{}", result.ToolCalls[0].ArgumentsJson);
        Assert.Contains("image_url", capturedBody);
        Assert.Contains(events, e => e.Type == LlmStreamEventType.TextDelta);
    }

    [Fact]
    public async Task AnthropicClient_ParsesStreamingTextAndToolUse()
    {
        var sse = string.Join("\n",
            "event: content_block_delta",
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"OK \"}}",
            "event: content_block_start",
            "data: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"tool_use\",\"id\":\"tu_1\",\"name\":\"gh_get_status\"}}",
            "event: content_block_delta",
            "data: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{}\"}}",
            "event: message_delta",
            "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"}}");

        var handler = new StubHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        }));

        var profile = new LlmProfile
        {
            Provider = LlmProviderType.Anthropic,
            BaseUrl = "https://api.anthropic.com",
            ApiKey = "ant-key",
            Model = "claude-sonnet-4-20250514"
        };

        using var http = new HttpClient(handler);
        var client = LlmClientFactory.Create(profile, http);
        var result = await client.StreamChatAsync(new LlmChatRequest
        {
            Messages = [new LlmMessage { Role = LlmRole.User, Content = "Check GH" }]
        });

        Assert.Equal("OK ", result.Text);
        Assert.Single(result.ToolCalls);
        Assert.Equal("gh_get_status", result.ToolCalls[0].Name);
        Assert.Equal("tool_use", result.FinishReason);
    }

    [Fact]
    public async Task GeminiClient_SanitizesSchemaAndParsesFunctionCall()
    {
        var respJson = """
        {
          "candidates": [{
            "finishReason": "STOP",
            "content": {
              "parts": [
                { "text": "Creating box." },
                { "functionCall": { "name": "rhino_create_solid", "args": { "solidType": "Box" } } }
              ]
            }
          }]
        }
        """;

        string? sentJson = null;
        var handler = new StubHttpHandler(async req =>
        {
            sentJson = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respJson, Encoding.UTF8, "application/json")
            };
        });

        var profile = new LlmProfile
        {
            Provider = LlmProviderType.Gemini,
            BaseUrl = "https://generativelanguage.googleapis.com",
            ApiKey = "gem-key",
            Model = "gemini-2.5-pro"
        };

        using var doc = JsonDocument.Parse("{\"$schema\":\"http://json-schema.org/draft-07/schema#\",\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"x\":{\"type\":[\"number\",\"null\"]}}}");
        using var http = new HttpClient(handler);
        var client = LlmClientFactory.Create(profile, http);

        var res = await client.StreamChatAsync(new LlmChatRequest
        {
            Messages = [new LlmMessage { Role = LlmRole.User, Content = "Make box" }],
            Tools = [new LlmToolDefinition("rhino_create_solid", "Create solid", doc.RootElement)]
        });

        Assert.Equal("Creating box.", res.Text);
        Assert.Single(res.ToolCalls);
        Assert.Equal("rhino_create_solid", res.ToolCalls[0].Name);
        Assert.DoesNotContain("$schema", sentJson);
        Assert.DoesNotContain("additionalProperties", sentJson);
    }
}
