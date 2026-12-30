using RhinoAgent.Core.Agent;
using RhinoAgent.Core.Config;
using RhinoAgent.Core.Llm;
using RhinoAgent.Core.Mcp;
using Xunit;

namespace RhinoAgent.Core.Tests;

public sealed class MafAgentOrchestratorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "RhinoAgentMafTests_" + Guid.NewGuid().ToString("N")[..8]);

    private sealed class FuncLlmClient(Func<LlmChatRequest, int, LlmChatResponse> responder) : ILlmClient
    {
        private int _callCount;
        public List<LlmChatRequest> CapturedRequests { get; } = [];

        public Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken ct = default)
            => Task.FromResult((true, "OK"));

        public Task<LlmChatResponse> StreamChatAsync(LlmChatRequest request, Action<LlmStreamEvent>? onEvent = null, CancellationToken ct = default)
        {
            var idx = Interlocked.Increment(ref _callCount);
            lock (CapturedRequests) CapturedRequests.Add(request);

            var resp = responder(request, idx);
            if (!string.IsNullOrEmpty(resp.Text))
                onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.TextDelta, resp.Text));
            if (resp.ToolCalls.Count > 0)
                onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.ToolCallsReady, Response: resp));
            onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.Completed, Response: resp));
            return Task.FromResult(resp);
        }
    }

    [Fact]
    public async Task SingleAgent_RunsMcpTools_PersistsSession_AndHoistsVisionImages()
    {
        var bridge = new FakeRhinoBridge();
        await using var host = new McpBridgeHost(bridge);
        await host.StartAsync();

        var store = new SessionStore(_tempDir);
        var orch = new MafAgentOrchestrator(store);
        var cfg = AgentConfig.CreateDefault();
        cfg.ExecutionMode = AgentExecutionMode.SingleAgent;
        cfg.ApproveAllOperations = false;
        cfg.GetActiveProfile().SupportsVision = true;

        var llm = new FuncLlmClient((_, turn) => turn switch
        {
            1 => new LlmChatResponse { ToolCalls = [new LlmToolCall("c1", "rhino_get_scene_info", "{}")] },
            2 => new LlmChatResponse { ToolCalls = [new LlmToolCall("c2", "rhino_capture_viewport", "{\"zoomExtents\":true}")] },
            _ => new LlmChatResponse { Text = "单智能体建模与视觉检查完成。" }
        });

        var events = new List<AgentUiEvent>();
        var reply = await orch.RunTurnAsync("检查场景并截图", cfg, host.Client!, ev => events.Add(ev), overrideLlmClient: llm);

        Assert.Contains("完成", reply);
        Assert.Contains(events, e => e.Kind == AgentEventKind.ToolStarted && e.ToolName == "rhino_get_scene_info");
        Assert.Contains(events, e => e.Kind == AgentEventKind.ImageCaptured && e.ImagePngBytes?.Length == bridge.SamplePng.Length);

        // Turn 3 must receive the hoisted viewport image on a user turn (compatible with all providers)
        Assert.Contains(llm.CapturedRequests[2].Messages, m => m.Role == LlmRole.User && m.Images.Count == 1);

        // Verify local session persistence
        var list = store.List();
        Assert.Single(list);
        var loaded = store.Load(list[0].Id);
        Assert.NotNull(loaded);
        Assert.NotEmpty(loaded!.Transcript);
        Assert.False(string.IsNullOrWhiteSpace(loaded.SerializedMafSessionJson));
    }

    [Fact]
    public async Task DestructiveToolApproval_DeniesExecutionWhenUserRejects()
    {
        var bridge = new FakeRhinoBridge();
        await using var host = new McpBridgeHost(bridge);
        await host.StartAsync();

        var store = new SessionStore(_tempDir);
        var orch = new MafAgentOrchestrator(store);
        var cfg = AgentConfig.CreateDefault();
        cfg.ExecutionMode = AgentExecutionMode.SingleAgent;
        cfg.ApproveAllOperations = true;

        var approvalSeen = false;
        var llm = new FuncLlmClient((_, turn) => turn switch
        {
            1 => new LlmChatResponse
            {
                ToolCalls = [new LlmToolCall("del1", "rhino_delete_objects", "{\"objectIds\":[\"obj-1\"]}")]
            },
            _ => new LlmChatResponse { Text = "已根据你的决定取消删除。" }
        });

        var reply = await orch.RunTurnAsync("删除物体", cfg, host.Client!, ev =>
        {
            if (ev.Kind == AgentEventKind.ApprovalRequested && ev.ApprovalRequestId != null)
            {
                approvalSeen = true;
                orch.Broker.ResolveApproval(ev.ApprovalRequestId, approved: false, reason: "保留基准体");
            }
        }, overrideLlmClient: llm);

        Assert.True(approvalSeen);
        Assert.Contains("取消删除", reply);
        Assert.Contains(llm.CapturedRequests[1].Messages, m => m.Role == LlmRole.Tool && m.Content.Contains("declined"));
    }

    [Fact]
    public async Task SequentialPipeline_RunsBuilderThenAnalyst()
    {
        var bridge = new FakeRhinoBridge();
        await using var host = new McpBridgeHost(bridge);
        await host.StartAsync();

        var store = new SessionStore(_tempDir);
        var orch = new MafAgentOrchestrator(store);
        var cfg = AgentConfig.CreateDefault();
        cfg.ExecutionMode = AgentExecutionMode.DesignAndVerifyPipeline;
        cfg.ApproveAllOperations = false;

        var llm = new FuncLlmClient((req, _) =>
        {
            var sys = req.Messages.FirstOrDefault(m => m.Role == LlmRole.System)?.Content ?? "";
            return sys.Contains("结构/几何质检")
                ? new LlmChatResponse { Text = "质检通过：实体闭合无裸边。" }
                : new LlmChatResponse { Text = "已完成外壳实体构建。" };
        });

        var authors = new HashSet<string>();
        await orch.RunTurnAsync("创建外壳并质检", cfg, host.Client!, ev =>
        {
            if (ev.Kind == AgentEventKind.TextDelta && !string.IsNullOrEmpty(ev.AgentAuthor))
                authors.Add(ev.AgentAuthor);
        }, overrideLlmClient: llm);

        Assert.Contains("建模与参数化", authors);
        Assert.Contains("结构/几何质检", authors);
        // 质检员提示词要求输出 [选项] 块，供界面渲染为可点击选择框
        Assert.Contains(llm.CapturedRequests, r => r.Messages.Any(m =>
            m.Role == LlmRole.System && m.Content.Contains("[选项]")));
    }

    [Fact]
    public async Task MultiAgentHandoff_RoutesBetweenCoordinatorAndSpecialists()
    {
        var bridge = new FakeRhinoBridge();
        await using var host = new McpBridgeHost(bridge);
        await host.StartAsync();

        var store = new SessionStore(_tempDir);
        var orch = new MafAgentOrchestrator(store);
        var cfg = AgentConfig.CreateDefault();
        cfg.ExecutionMode = AgentExecutionMode.MultiAgentHandoff;
        cfg.ApproveAllOperations = false;

        var sawHandoffTool = false;
        var llm = new FuncLlmClient((req, _) =>
        {
            var handoffTool = req.Tools.FirstOrDefault(t =>
                t.Name.StartsWith("handoff_to_", StringComparison.OrdinalIgnoreCase) &&
                t.Description.Contains("Grasshopper", StringComparison.OrdinalIgnoreCase));
            if (handoffTool != null) sawHandoffTool = true;

            var alreadyHandedOff = req.Messages.Any(m => m.Role == LlmRole.Tool);
            if (handoffTool != null && !alreadyHandedOff)
            {
                return new LlmChatResponse
                {
                    ToolCalls = [new LlmToolCall("ho1", handoffTool.Name, "{}")]
                };
            }

            return new LlmChatResponse { Text = "已完成多智能体协作任务。" };
        });

        var events = new List<AgentUiEvent>();
        var reply = await orch.RunTurnAsync("搭一个 GH 参数化桁架", cfg, host.Client!, ev => events.Add(ev), overrideLlmClient: llm);

        Assert.True(sawHandoffTool, "MAF handoff_to_* tools must be exposed to the model");
        Assert.Contains("完成", reply);
        Assert.Contains(events, e => e.Kind == AgentEventKind.TextDelta);
        Assert.Contains(llm.CapturedRequests, r => r.Messages.Any(m =>
            m.Role == LlmRole.System && m.Content.Contains("GH参数化 (Grasshopper Parametric Engineer)")));
    }

    [Fact]
    public async Task SwitchingExecutionMode_KeepsPreviousModeConversationContext()
    {
        var bridge = new FakeRhinoBridge();
        await using var host = new McpBridgeHost(bridge);
        await host.StartAsync();

        var store = new SessionStore(_tempDir);
        var orch = new MafAgentOrchestrator(store);
        var cfg = AgentConfig.CreateDefault();
        cfg.ExecutionMode = AgentExecutionMode.MultiAgentHandoff;

        var llm = new FuncLlmClient((req, _) => new LlmChatResponse
        {
            Text = req.Messages.Any(m => m.Content.Contains("第二轮")) ? "第二轮答复" : "第一轮总控答复"
        });

        await orch.RunTurnAsync("第一轮总控请求", cfg, host.Client!, _ => { }, overrideLlmClient: llm);

        cfg.ExecutionMode = AgentExecutionMode.SingleAgent;
        await orch.RunTurnAsync("第二轮改用单智能体", cfg, host.Client!, _ => { }, overrideLlmClient: llm);

        var last = llm.CapturedRequests[^1];
        Assert.Contains(last.Messages, m => m.Content.Contains("第一轮总控请求"));
        Assert.Contains(last.Messages, m => m.Content.Contains("第一轮总控答复"));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }
}
