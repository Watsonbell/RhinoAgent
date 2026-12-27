using System.Text.Json;
using Xunit;
using RhinoAgent.Core.Agent;
using RhinoAgent.Core.Config;
using RhinoAgent.Core.Llm;
using RhinoAgent.Core.Mcp;

namespace RhinoAgent.Core.Tests;

public sealed class TurnMetricsAndUsageTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "ra_metrics_" + Guid.NewGuid().ToString("N")[..8]);

    public TurnMetricsAndUsageTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); }
        catch { }
    }

    private sealed class UsageLlmClient(LlmTokenUsage usage) : ILlmClient
    {
        public Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken ct = default)
            => Task.FromResult((true, "OK"));

        public Task<LlmChatResponse> StreamChatAsync(
            LlmChatRequest request,
            Action<LlmStreamEvent>? onEvent = null,
            CancellationToken ct = default)
        {
            var resp = new LlmChatResponse { Text = "已完成建模", Usage = usage };
            onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.TextDelta, resp.Text));
            onEvent?.Invoke(new LlmStreamEvent(LlmStreamEventType.Completed, Response: resp));
            return Task.FromResult(resp);
        }
    }

    [Fact]
    public async Task Turn_EmitsDurationAndTokenMetrics_AndPersistsThem()
    {
        var bridge = new FakeRhinoBridge();
        await using var host = new McpBridgeHost(bridge);
        await host.StartAsync();

        var store = new SessionStore(_tempDir);
        var orch = new MafAgentOrchestrator(store);
        var cfg = AgentConfig.CreateDefault();
        cfg.ExecutionMode = AgentExecutionMode.SingleAgent;
        cfg.ApproveAllOperations = false;

        var llm = new UsageLlmClient(new LlmTokenUsage { InputTokens = 1234, OutputTokens = 56 });
        AgentUiEvent? metrics = null;
        await orch.RunTurnAsync("建一个圆", cfg, host.Client!, ev =>
        {
            if (ev.Kind == AgentEventKind.TurnMetrics) metrics = ev;
        }, overrideLlmClient: llm);

        Assert.NotNull(metrics);
        Assert.Equal(1234, metrics!.InputTokens);
        Assert.Equal(56, metrics.OutputTokens);
        Assert.Equal(1290, metrics.TotalTokens);
        Assert.True(metrics.DurationMs >= 0);

        var session = store.Load(orch.ActiveSessionId);
        Assert.NotNull(session);
        var saved = session!.Transcript.SingleOrDefault(t => t.Role == "metrics");
        Assert.NotNull(saved);
        Assert.Equal(1234, saved!.InputTokens);
        Assert.Equal(56, saved.OutputTokens);
        Assert.Equal(1290, saved.TotalTokens);
    }

    [Fact]
    public void UsageParsers_ReadProviderFormats_AndDiagnoseQuotaFailures()
    {
        using var openAi = JsonDocument.Parse("""{"usage":{"prompt_tokens":900,"completion_tokens":42}}""");
        var oai = LlmDiagnostics.ParseOpenAiUsage(openAi.RootElement);
        Assert.NotNull(oai);
        Assert.Equal(900, oai!.InputTokens);
        Assert.Equal(42, oai.OutputTokens);
        Assert.Equal(942, oai.TotalTokens);

        using var anthropic = JsonDocument.Parse("""{"usage":{"input_tokens":310,"output_tokens":18}}""");
        var ant = LlmDiagnostics.ParseAnthropicUsage(anthropic.RootElement);
        Assert.NotNull(ant);
        Assert.Equal(310, ant!.InputTokens);
        Assert.Equal(18, ant.OutputTokens);

        using var gemini = JsonDocument.Parse("""{"usageMetadata":{"promptTokenCount":512,"candidatesTokenCount":64}}""");
        var gem = LlmDiagnostics.ParseGeminiUsage(gemini.RootElement);
        Assert.NotNull(gem);
        Assert.Equal(512, gem!.InputTokens);
        Assert.Equal(64, gem.OutputTokens);

        var quota = LlmDiagnostics.FormatConnectionFailure(402, "{\"error\":{\"message\":\"insufficient_quota\"}}");
        Assert.Contains("没有 token 额度", quota);
        var auth = LlmDiagnostics.FormatConnectionFailure(401, "invalid api key");
        Assert.Contains("未连接成功", auth);
        Assert.Contains("API Key", auth);
    }

    [Fact]
    public void ConfigStore_PurgesObsoleteRollbackSkill_AndTouchUsageTracksRecency()
    {
        var path = Path.Combine(_tempDir, "config.json");
        var json = """
        {
          "ActiveProfileId": "deepseek",
          "Profiles": [
            {"Id":"deepseek","Name":"DeepSeek","Provider":"OpenAICompatible","BaseUrl":"https://api.deepseek.com/v1","Model":"deepseek-chat"}
          ],
          "Skills": [
            {"Id":"skill-industrial-surfacing","Name":"工业造型曲面与圆角","Instructions":"x","Enabled":true,"IsBuiltIn":true},
            {"Id":"skill-iteration-rollback","Name":"方案迭代与回撤","Instructions":"x","Enabled":true,"IsBuiltIn":true}
          ]
        }
        """;
        File.WriteAllText(path, json);

        var store = new ConfigStore(path);
        var cfg = store.Load();
        Assert.DoesNotContain(cfg.Skills, s => s.Id == "skill-iteration-rollback");
        Assert.Contains(cfg.Skills, s => s.Id == "skill-industrial-surfacing");

        cfg.TouchUsage("deepseek", LlmProviderType.OpenAICompatible, AgentExecutionMode.SingleAgent);
        Assert.True(cfg.ProfileLastUsedUtcTicks["deepseek"] > 0);
        Assert.True(cfg.ProviderLastUsedUtcTicks["OpenAICompatible"] > 0);
        Assert.True(cfg.ModeLastUsedUtcTicks["SingleAgent"] > 0);
        store.Save(cfg);

        var reloaded = store.Load();
        Assert.True(reloaded.ProfileLastUsedUtcTicks["deepseek"] > 0);
        Assert.DoesNotContain(reloaded.Skills, s => s.Name.Contains("回撤"));
    }
}
