using System.Text.Json;
using RhinoAgent.Core.Agent;
using RhinoAgent.Core.Bridge;
using RhinoAgent.Core.Config;
using RhinoAgent.Core.Llm;
using RhinoAgent.Core.Mcp;
using Xunit;

namespace RhinoAgent.Core.Tests;

public sealed class ExtendedCapabilitiesTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "rhinoagent_caps_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string? _previousProjectFolder = WorkspaceGuard.ProjectFolder;

    public ExtendedCapabilitiesTests()
    {
        Directory.CreateDirectory(_tempDir);
        WorkspaceGuard.SetProjectFolder(_tempDir);
    }

    public void Dispose()
    {
        WorkspaceGuard.SetProjectFolder(_previousProjectFolder);
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void ProjectMemory_PersistsInsideProjectAndDeduplicatesFacts()
    {
        Assert.True(ProjectMemory.AppendFact(_tempDir, "单位统一使用毫米"));
        Assert.True(ProjectMemory.AppendFact(_tempDir, "外壳圆角 R3，抽壳壁厚 2.5mm"));
        Assert.False(ProjectMemory.AppendFact(_tempDir, "单位统一使用毫米"));

        var mem = ProjectMemory.Read(_tempDir);
        Assert.Contains("单位统一使用毫米", mem);
        Assert.Contains("外壳圆角 R3", mem);
        Assert.Contains("Project Memory", ProjectMemory.BuildSection(_tempDir));

        Assert.Equal("这个项目以后默认使用铝合金材质", ProjectMemory.ExtractConvention("这个项目以后默认使用铝合金材质"));
        Assert.Null(ProjectMemory.ExtractConvention("帮我建一个盒子"));
        Assert.True(ProjectMemory.Write(_tempDir, "# 自定义约定\n- 只用公制"));
        Assert.Contains("只用公制", ProjectMemory.Read(_tempDir));
    }

    [Fact]
    public void ContextBudget_CompactsOldTurnsAndEstimatesCost()
    {
        var session = new AgentSessionData
        {
            SerializedMafSessionJson = "{\"old\":true}"
        };
        for (var i = 0; i < 20; i++)
        {
            session.Transcript.Add(new AgentTranscriptItem
            {
                Role = i % 2 == 0 ? "user" : "assistant",
                Content = new string('A', 400) + " 中文内容 " + i,
                ToolName = "rhino_execute_python",
                ToolArgsJson = new string('B', 200),
                ToolResult = new string('C', 200)
            });
        }
        Assert.True(ContextBudget.EstimateSessionTokens(session) > 3000);
        Assert.True(ContextBudget.CompactIfNeeded(session, 2500));

        Assert.NotNull(session.CompactedSummary);
        Assert.Contains("Earlier turns", session.CompactedSummary);
        Assert.Null(session.SerializedMafSessionJson);
        Assert.Equal(6, session.Transcript.Count);
        Assert.Contains("Compacted Earlier Context", ContextBudget.BuildCompactedSection(session));

        var profile = new LlmProfile { Model = "deepseek-chat" };
        var cost = ContextBudget.EstimateCostUsd(profile, 1_000_000, 1_000_000);
        Assert.InRange(cost, 1.0, 1.5);
        var local = new LlmProfile { Model = "qwen2.5-coder:14b", BaseUrl = "http://127.0.0.1:11434/v1" };
        Assert.Equal(0, ContextBudget.EstimateCostUsd(local, 1_000_000, 1_000_000));
    }

    [Fact]
    public void AgentConfig_NormalizesBuiltInAlwaysOnCapabilities()
    {
        var config = new AgentConfig
        {
            EnableAutoContext = false,
            EnableContextBudget = false,
            AutoContextMaxChars = 10,
            ContextBudgetTokens = 100,
            LocalMcpHttpPort = 80
        };
        config.Normalize();
        Assert.True(config.EnableAutoContext);
        Assert.True(config.EnableContextBudget);
        Assert.Equal(2400, config.AutoContextMaxChars);
        Assert.Equal(24000, config.ContextBudgetTokens);
        Assert.Equal(19999, config.LocalMcpHttpPort);
        Assert.False(config.EnableLocalMcpHttpServer);
    }

    [Fact]
    public void SlashCommands_HandleBuiltInsAndProjectSkillAliases()
    {
        var config = AgentConfig.CreateDefault();
        var help = SlashCommands.Parse("/帮助", config, _tempDir);
        Assert.True(help.Handled);
        Assert.Contains("/记住", help.Reply!);
        Assert.DoesNotContain("/计划", help.Reply!);
        Assert.DoesNotContain("/导出", help.Reply!);
        Assert.DoesNotContain("/脚本", help.Reply!);

        var remember = SlashCommands.Parse("/记住 单位用毫米", config, _tempDir);
        Assert.True(remember.Handled);
        Assert.Contains("单位用毫米", ProjectMemory.Read(_tempDir));
        Assert.Contains("单位用毫米", SlashCommands.Parse("/记忆", config, _tempDir).Reply!);

        Assert.Contains("未知命令", SlashCommands.Parse("/导出 step", config, _tempDir).Reply!);
        Assert.Contains("未知命令", SlashCommands.Parse("/脚本", config, _tempDir).Reply!);

        var skillsDir = Path.Combine(_tempDir, "RhinoAgent", "skills");
        Directory.CreateDirectory(skillsDir);
        File.WriteAllText(Path.Combine(skillsDir, "MyWorkflow.md"), "# MyWorkflow\nAlways fillet R3");
        var skillCmd = SlashCommands.Parse("/MyWorkflow 做外壳", config, _tempDir);
        Assert.Contains("Always fillet R3", skillCmd.PromptRewrite!);
        Assert.Single(ProjectSkills.Load(_tempDir));
    }

    [Fact]
    public void ProjectSkills_SaveRenameDeleteAndRejectInvalidInput()
    {
        var project = Path.Combine(_tempDir, "proj");
        Directory.CreateDirectory(project);

        Assert.False(ProjectSkills.Save("", "x", "y").Success);
        Assert.False(ProjectSkills.Save(Path.Combine(_tempDir, "missing"), "x", "y").Success);

        var saved = ProjectSkills.Save(project, "外壳拔模", "# 外壳拔模\n拔模角 >= 3 度");
        Assert.True(saved.Success, saved.Message);
        Assert.NotNull(saved.Skill);
        var file = Path.Combine(project, "RhinoAgent", "skills", "外壳拔模.md");
        Assert.True(File.Exists(file));
        Assert.Contains("拔模角", ProjectSkills.Load(project).Single().Instructions);

        var renamed = ProjectSkills.Save(project, "新名称", "更新内容", originalName: "外壳拔模");
        Assert.True(renamed.Success);
        Assert.Single(Directory.GetFiles(Path.Combine(project, "RhinoAgent", "skills")));
        Assert.Equal("新名称", ProjectSkills.Load(project).Single().Name);

        Assert.False(ProjectSkills.Save(project, "a/b", "x").Success);
        Assert.False(ProjectSkills.Save(project, "   ", "x").Success);
        Assert.False(ProjectSkills.Save(project, "ok", "   ").Success);

        Assert.True(ProjectSkills.Delete(project, "新名称").Success);
        Assert.Empty(ProjectSkills.Load(project));
        Assert.False(ProjectSkills.Delete(project, "新名称").Success);
    }

    [Fact]
    public void ProjectSkills_AreIsolatedPerProjectFolder()
    {
        var p1 = Path.Combine(_tempDir, "p1");
        var p2 = Path.Combine(_tempDir, "p2");
        Directory.CreateDirectory(p1);
        Directory.CreateDirectory(p2);
        Assert.True(ProjectSkills.Save(p1, "OnlyP1", "# OnlyP1\nrule").Success);
        Assert.Single(ProjectSkills.Load(p1));
        Assert.Empty(ProjectSkills.Load(p2));
        Assert.True(File.Exists(Path.Combine(p1, "RhinoAgent", "skills", "OnlyP1.md")));
    }

    [Fact]
    public void RhinoApiDocIndex_IndexesOfflineRhinoCommonXml()
    {
        var index = new RhinoApiDocIndex();
        var xml = @"D:\Programs\Rhino 8\System\RhinoCommon.xml";
        if (!File.Exists(xml)) return;
        index.UsePath(xml);
        Assert.True(index.EntryCount > 10000);
        using var doc = JsonDocument.Parse(index.Search("NurbsCurve.CreateSpiral", 5));
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("matches").GetArrayLength() > 0);
        Assert.Contains("NurbsCurve", doc.RootElement.GetProperty("matches")[0].GetProperty("name").GetString());
    }

    [Fact]
    public void ToolExecutionBroker_ApproveAllRequiresConfirmationForHighImpactTools()
    {
        var broker = new ToolExecutionBroker();
        Assert.False(broker.RequiresApproval("rhino_delete_objects"));
        broker.ApproveAllOperations = true;
        Assert.True(broker.RequiresApproval("rhino_delete_objects"));
        Assert.True(broker.RequiresApproval("rhino_execute_python"));
        Assert.False(broker.RequiresApproval("rhino_get_selection"));
    }
}
