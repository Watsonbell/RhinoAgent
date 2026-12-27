using RhinoAgent.Core.Agent;
using RhinoAgent.Core.Config;
using RhinoAgent.Core.Llm;
using RhinoAgent.Core.Mcp;
using Xunit;

namespace RhinoAgent.Core.Tests;

public sealed class AgentOrchestratorTests
{
    private sealed class ScriptedLlmClient : ILlmClient
    {
        private int _turn;
        public List<LlmChatRequest> Requests { get; } = [];

        public Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken ct = default)
            => Task.FromResult((true, "OK"));

        public Task<LlmChatResponse> StreamChatAsync(LlmChatRequest request, Action<LlmStreamEvent>? onEvent = null, CancellationToken ct = default)
        {
            Requests.Add(new LlmChatRequest
            {
                Messages = request.Messages.ToList(),
                Tools = request.Tools.ToList()
            });

            _turn++;
            LlmChatResponse resp = _turn switch
            {
                1 => new LlmChatResponse
                {
                    ToolCalls = [new LlmToolCall("tc_1", "rhino_get_scene_info", "{}")]
                },
                2 => new LlmChatResponse
                {
                    ToolCalls = [new LlmToolCall("tc_2", "rhino_capture_viewport", "{\"zoomExtents\":true}")]
                },
                _ => new LlmChatResponse
                {
                    Text = "建模与视口检查已完成。"
                }
            };

            if (!string.IsNullOrEmpty(resp.Text))
                onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.TextDelta, resp.Text));
            onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.Completed, Response: resp));
            return Task.FromResult(resp);
        }
    }

    [Fact]
    public async Task RunTurnAsync_ExecutesMcpToolsAndAttachesVisionCaptureForNextTurn()
    {
        var bridge = new FakeRhinoBridge();
        await using var host = new McpBridgeHost(bridge);
        await host.StartAsync();

        var cfg = AgentConfig.CreateDefault();
        var profile = cfg.GetActiveProfile();
        profile.SupportsVision = true;

        var llm = new ScriptedLlmClient();
        var orchestrator = new AgentOrchestrator();
        var events = new List<AgentUiEvent>();

        var reply = await orchestrator.RunTurnAsync(
            "检查场景并截图",
            cfg,
            host.Client!,
            ev => events.Add(ev),
            overrideLlmClient: llm);

        Assert.Equal("建模与视口检查已完成。", reply);
        Assert.Equal(3, llm.Requests.Count);
        Assert.Contains(events, e => e.Kind == AgentEventKind.ToolStarted && e.ToolName == "rhino_get_scene_info");
        Assert.Contains(events, e => e.Kind == AgentEventKind.ImageCaptured && e.ImagePngBytes?.Length == bridge.SamplePng.Length);

        // Verify turn 3 received the attached viewport image on a user message (safe across all LLM providers)
        var turn3Messages = llm.Requests[2].Messages;
        Assert.Contains(turn3Messages, m => m.Role == LlmRole.User && m.Images.Count == 1);
    }
}
