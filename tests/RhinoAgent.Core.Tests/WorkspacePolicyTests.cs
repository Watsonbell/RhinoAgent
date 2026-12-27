using RhinoAgent.Core.Agent;
using RhinoAgent.Core.Bridge;
using RhinoAgent.Core.Config;
using RhinoAgent.Core.Llm;
using RhinoAgent.Core.Mcp;
using Xunit;

namespace RhinoAgent.Core.Tests;

[Collection("WorkspaceGuard")]
public sealed class WorkspacePolicyTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "RhinoAgentWorkspaceTests_" + Guid.NewGuid().ToString("N")[..8]);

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

    public WorkspacePolicyTests()
    {
        Directory.CreateDirectory(_tempDir);
        WorkspaceGuard.SetProjectFolder(null);
    }

    [Fact]
    public async Task OutOfProjectFileAccess_TriggersBoundaryApproval()
    {
        WorkspaceGuard.SetProjectFolder(_tempDir);
        var outsidePath = Path.Combine(Path.GetTempPath(), "outside_project", "model.gh");
        var argsJson = $"{{\"action\":\"open\",\"filePath\":\"{outsidePath.Replace("\\", "\\\\")}\"}}";

        var bridge = new FakeRhinoBridge();
        await using var host = new McpBridgeHost(bridge);
        await host.StartAsync();

        var store = new SessionStore(_tempDir);
        var orch = new MafAgentOrchestrator(store);
        var cfg = AgentConfig.CreateDefault();
        cfg.ExecutionMode = AgentExecutionMode.SingleAgent;
        cfg.ApproveAllOperations = false;

        var llm = new FuncLlmClient((_, turn) => turn == 1
            ? new LlmChatResponse { ToolCalls = [new LlmToolCall("open1", "gh_open_or_new", argsJson)] }
            : new LlmChatResponse { Text = "已按决定处理" });

        string? seenReason = null;
        var reply = await orch.RunTurnAsync("打开外部 GH 文件", cfg, host.Client!, ev =>
        {
            if (ev.Kind == AgentEventKind.ApprovalRequested && ev.ApprovalRequestId != null)
            {
                seenReason = ev.ApprovalReason;
                orch.Broker.ResolveApproval(ev.ApprovalRequestId, approved: false);
            }
        }, overrideLlmClient: llm);

        Assert.Contains("项目边界审批", seenReason ?? "");
        Assert.Contains(outsidePath, seenReason ?? "");
        Assert.Contains(llm.CapturedRequests[1].Messages, m => m.Role == LlmRole.Tool && m.Content.Contains("declined"));

        // Approved calls grant a one-shot, tool-scoped pass to the plugin-side WorkspaceGuard.
        WorkspaceGuard.GrantNextOutsideAccess("gh_open_or_new");
        Assert.Throws<UnauthorizedAccessException>(() => WorkspaceGuard.CheckAndThrow("rhino_run_command", argsJson));
        var ex = Record.Exception(() => WorkspaceGuard.CheckAndThrow("gh_open_or_new", argsJson));
        Assert.Null(ex);
        Assert.Throws<UnauthorizedAccessException>(() => WorkspaceGuard.CheckAndThrow("gh_open_or_new", argsJson));
    }

    [Fact]
    public async Task ApprovalPolicy_OnlyOutOfProjectOperationsRequireApprovalByDefault()
    {
        WorkspaceGuard.SetProjectFolder(_tempDir);
        var bridge = new FakeRhinoBridge();
        await using var host = new McpBridgeHost(bridge);
        await host.StartAsync();

        var store = new SessionStore(_tempDir);
        var orch = new MafAgentOrchestrator(store);
        var cfg = AgentConfig.CreateDefault();
        cfg.ExecutionMode = AgentExecutionMode.SingleAgent;
        cfg.ApproveAllOperations = false;

        var approvals = 0;
        var approvalReasons = new List<string>();
        var inProjectArgs = $"{{\"filePath\":\"{Path.Combine(_tempDir, "local.3dm").Replace("\\", "\\\\")}\"}}";
        var outsidePath = Path.Combine(Path.GetTempPath(), "outside_project", "model.3dm");
        var outsideArgs = $"{{\"filePath\":\"{outsidePath.Replace("\\", "\\\\")}\"}}";

        static FuncLlmClient SingleToolLlm(string callId, string toolName, string argsJson)
            => new((_, turn) => turn == 1
                ? new LlmChatResponse { ToolCalls = [new LlmToolCall(callId, toolName, argsJson)] }
                : new LlmChatResponse { Text = "完成" });

        Action<AgentUiEvent> onEvent = ev =>
        {
            if (ev.Kind == AgentEventKind.ApprovalRequested)
            {
                approvals++;
                approvalReasons.Add($"{ev.ToolName}: {ev.ApprovalReason}");
                if (ev.ApprovalRequestId != null) orch.Broker.ResolveApproval(ev.ApprovalRequestId, true);
            }
        };

        await orch.RunTurnAsync("项目内删除", cfg, host.Client!, onEvent,
            overrideLlmClient: SingleToolLlm("del1", "rhino_delete_objects", inProjectArgs));
        await orch.RunTurnAsync("项目内命令", cfg, host.Client!, onEvent,
            overrideLlmClient: SingleToolLlm("cmd1", "rhino_run_command", inProjectArgs));

        // In-project destructive + script/command operations auto-execute without approval.
        Assert.True(approvals == 0, string.Join(" | ", approvalReasons));

        await orch.RunTurnAsync("项目外打开", cfg, host.Client!, onEvent,
            overrideLlmClient: SingleToolLlm("open1", "gh_open_or_new", outsideArgs));

        Assert.Equal(1, approvals);

        // Turning on "全部审批" brings in-project destructive operations back under human approval.
        cfg.ApproveAllOperations = true;
        var approvalsAll = 0;
        var llmAll = new FuncLlmClient((_, turn) => turn == 1
            ? new LlmChatResponse { ToolCalls = [new LlmToolCall("del2", "rhino_delete_objects", inProjectArgs)] }
            : new LlmChatResponse { Text = "完成" });
        await orch.RunTurnAsync("全部审批开启后的删除", cfg, host.Client!, ev =>
        {
            if (ev.Kind == AgentEventKind.ApprovalRequested)
            {
                approvalsAll++;
                if (ev.ApprovalRequestId != null) orch.Broker.ResolveApproval(ev.ApprovalRequestId, true);
            }
        }, overrideLlmClient: llmAll);
        Assert.Equal(1, approvalsAll);
    }

    [Fact]
    public async Task Skills_AreInjectedWhenEnabledAndSkippedWhenDisabled()
    {
        var bridge = new FakeRhinoBridge();
        await using var host = new McpBridgeHost(bridge);
        await host.StartAsync();

        var store = new SessionStore(_tempDir);
        var orch = new MafAgentOrchestrator(store);
        var cfg = AgentConfig.CreateDefault();
        cfg.ExecutionMode = AgentExecutionMode.SingleAgent;
        var skill = new AgentSkill
        {
            Id = "skill-test",
            Name = "专属测试技能",
            Instructions = "执行前必须输出自定义校验标记。",
            Enabled = true
        };
        cfg.Skills.Add(skill);

        var llm = new FuncLlmClient((_, _) => new LlmChatResponse { Text = "OK" });
        await orch.RunTurnAsync("测试技能注入", cfg, host.Client!, _ => { }, overrideLlmClient: llm);
        Assert.Contains(llm.CapturedRequests[0].Messages,
            m => m.Role == LlmRole.System && m.Content.Contains("专属测试技能") && m.Content.Contains("自定义校验标记"));

        // Global skills are always on; individual skills are controlled by each skill's Enabled flag.
        skill.Enabled = false;
        await orch.RunTurnAsync("再次测试", cfg, host.Client!, _ => { }, overrideLlmClient: llm);
        Assert.DoesNotContain(llm.CapturedRequests[1].Messages,
            m => m.Role == LlmRole.System && m.Content.Contains("专属测试技能"));
    }

    [Fact]
    public async Task UserAttachedImages_AreSentEvenWhenVisionProfileDisabled()
    {
        var bridge = new FakeRhinoBridge();
        await using var host = new McpBridgeHost(bridge);
        await host.StartAsync();

        var store = new SessionStore(_tempDir);
        var orch = new MafAgentOrchestrator(store);
        var cfg = AgentConfig.CreateDefault();
        cfg.ExecutionMode = AgentExecutionMode.SingleAgent;
        cfg.GetActiveProfile().SupportsVision = false;

        var llm = new FuncLlmClient((_, _) => new LlmChatResponse { Text = "已收到参考图" });
        var img = new UserImageAttachment(Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47]), "image/png");
        await orch.RunTurnAsync("参考这张图", [img], cfg, host.Client!, _ => { }, overrideLlmClient: llm);

        Assert.Contains(llm.CapturedRequests[0].Messages, m => m.Role == LlmRole.User && m.Images.Count == 1);
        var session = store.Load(orch.ActiveSessionId);
        Assert.Single(session!.Transcript[0].AttachedImagesBase64);
    }

    [Fact]
    public void SessionSummary_ExposesProjectGroupFields()
    {
        var store = new SessionStore(_tempDir);
        var orch = new MafAgentOrchestrator(store);
        var session = orch.CreateNewSession(AgentExecutionMode.SingleAgent, _tempDir, "外壳项目A");
        session.Transcript.Add(new AgentTranscriptItem { Role = "user", Content = "你好" });
        store.Save(session);

        var summary = Assert.Single(store.List());
        Assert.Equal("外壳项目A", summary.ProjectName);
        Assert.Equal(_tempDir, summary.ProjectFolder);
    }

    public void Dispose()
    {
        WorkspaceGuard.SetProjectFolder(null);
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }
}
