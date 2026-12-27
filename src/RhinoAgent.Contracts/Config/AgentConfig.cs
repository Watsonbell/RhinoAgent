using System.Text.Json.Serialization;

namespace RhinoAgent.Core.Config;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LlmProviderType
{
    OpenAICompatible,
    Anthropic,
    Gemini
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentExecutionMode
{
    MultiAgentHandoff,
    DesignAndVerifyPipeline,
    SingleAgent
}

public sealed class AgentSkill
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "新技能";
    public string Description { get; set; } = string.Empty;
    public string Instructions { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public bool IsBuiltIn { get; set; } = false;
    public string SourcePath { get; set; } = string.Empty;
}

public sealed class LlmProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Default OpenAI-Compatible";
    public LlmProviderType Provider { get; set; } = LlmProviderType.OpenAICompatible;
    public string BaseUrl { get; set; } = "https://api.deepseek.com/v1";
    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = "deepseek-chat";
    public double Temperature { get; set; } = 0.2;
    public int MaxTokens { get; set; } = 32768;
    public bool SupportsVision { get; set; } = false;
    public int TimeoutSeconds { get; set; } = 120;
    public Dictionary<string, string> ExtraHeaders { get; set; } = new();
    /// <summary>Optional USD price per 1M input/output tokens; 0 uses built-in estimates when known.</summary>
    public double InputPricePerMillionUsd { get; set; } = 0;
    public double OutputPricePerMillionUsd { get; set; } = 0;
}

public sealed class AgentConfig
{
    public string ActiveProfileId { get; set; } = "deepseek";
    public List<LlmProfile> Profiles { get; set; } = [];
    public AgentExecutionMode ExecutionMode { get; set; } = AgentExecutionMode.MultiAgentHandoff;
    /// <summary>
    /// When true, every high-impact operation requires manual approval.
    /// When false, only operations touching files outside the project folder require approval.
    /// </summary>
    public bool ApproveAllOperations { get; set; } = false;
    public int MaxAgentSteps { get; set; } = 20;
    public bool AutoAttachViewportOnInspect { get; set; } = true;
    /// <summary>Optional loopback-only MCP HTTP endpoint so other local agents can operate Rhino through this plugin.</summary>
    public bool EnableLocalMcpHttpServer { get; set; } = false;
    public int LocalMcpHttpPort { get; set; } = 19999;
    public string CustomSystemPrompt { get; set; } = string.Empty;
    public string ProjectFolder { get; set; } = string.Empty;
    /// <summary>
    /// Project folders that have been selected before; used to scan each project folder's
    /// own RhinoAgent\sessions history so cross-project history stays available.
    /// </summary>
    public List<string> KnownProjectFolders { get; set; } = [];
    /// <summary>UI appearance theme: "light" (default, gray-white) or "dark".</summary>
    public string Theme { get; set; } = "light";
    /// <summary>UI font size: "small" | "medium" (default) | "large".</summary>
    public string FontSize { get; set; } = "medium";
    /// <summary>UI language: "auto" (follow Rhino, default) | "zh" | "en". Non zh/en Rhino language falls back to English.</summary>
    public string Language { get; set; } = "auto";
    /// <summary>Global Skills are always injected when enabled individually; no global on/off switch.</summary>
    public List<AgentSkill> Skills { get; set; } = [];

    // ---- Extended agent capabilities ----
    /// <summary>Project memory file &lt;project&gt;\RhinoAgent\memory.md is loaded every turn.</summary>
    public bool EnableProjectMemory { get; set; } = true;
    /// <summary>Built-in always-on: attach current Rhino selection and a small viewport image.</summary>
    public bool EnableAutoContext { get; set; } = true;
    public int AutoContextMaxChars { get; set; } = 2400;
    /// <summary>Built-in always-on: track estimated context usage and compact long sessions.</summary>
    public bool EnableContextBudget { get; set; } = true;
    public int ContextBudgetTokens { get; set; } = 24000;
    /// <summary>Load project-level Skills from &lt;project&gt;\RhinoAgent\skills\.</summary>
    public bool EnableProjectSkills { get; set; } = true;

    /// <summary>
    /// Last-used UTC ticks per profile id / provider / execution mode, used to keep
    /// recently used options at the top of settings dropdowns.
    /// </summary>
    public Dictionary<string, long> ProfileLastUsedUtcTicks { get; set; } = new();
    public Dictionary<string, long> ProviderLastUsedUtcTicks { get; set; } = new();
    public Dictionary<string, long> ModeLastUsedUtcTicks { get; set; } = new();

    /// <summary>
    /// Last automatic/manual model connection check result, shown by the header status light.
    /// </summary>
    public bool LastConnectionOk { get; set; } = false;
    public string LastConnectionMessage { get; set; } = string.Empty;
    public string LastConnectionProfileId { get; set; } = string.Empty;

    /// <summary>
    /// Removes built-in skills that belonged to removed features (e.g. rollback).
    /// </summary>
    public void PurgeObsoleteBuiltInSkills()
    {
        Skills ??= [];
        Skills.RemoveAll(s => s != null && s.IsBuiltIn &&
            (s.Id == "skill-iteration-rollback" ||
             s.Name.Contains("回撤", StringComparison.OrdinalIgnoreCase) ||
             s.Name.Contains("撤销", StringComparison.OrdinalIgnoreCase)));
    }

    public void TouchUsage(string? profileId, LlmProviderType? provider = null, AgentExecutionMode? mode = null)
    {
        var now = DateTimeOffset.UtcNow.UtcTicks;
        if (!string.IsNullOrWhiteSpace(profileId))
            ProfileLastUsedUtcTicks[profileId] = now;
        if (provider.HasValue)
            ProviderLastUsedUtcTicks[provider.Value.ToString()] = now;
        if (mode.HasValue)
            ModeLastUsedUtcTicks[mode.Value.ToString()] = now;
    }

    public AgentConfig ShallowClone() => (AgentConfig)MemberwiseClone();

    public LlmProfile GetActiveProfile()
    {
        var active = Profiles.FirstOrDefault(p => p.Id == ActiveProfileId);
        if (active != null) return active;
        if (Profiles.Count > 0) return Profiles[0];
        var fallback = CreateDefaultProfiles()[0];
        Profiles.Add(fallback);
        ActiveProfileId = fallback.Id;
        return fallback;
    }

    public static AgentConfig CreateDefault()
    {
        var profiles = CreateDefaultProfiles();
        return new AgentConfig
        {
            ActiveProfileId = profiles[0].Id,
            Profiles = profiles,
            ExecutionMode = AgentExecutionMode.MultiAgentHandoff,
            ApproveAllOperations = false,
            MaxAgentSteps = 20,
            AutoAttachViewportOnInspect = true,
            EnableLocalMcpHttpServer = false,
            LocalMcpHttpPort = 19999,
            Theme = "light",
            FontSize = "medium",
            Language = "auto",
            Skills = CreateDefaultSkills(),
            EnableProjectMemory = true,
            EnableAutoContext = true,
            AutoContextMaxChars = 2400,
            EnableContextBudget = true,
            ContextBudgetTokens = 24000,
            EnableProjectSkills = true
        };
    }

    /// <summary>
    /// Normalizes legacy config files: auto context and context budget are now always-on built-in capabilities.
    /// </summary>
    public void Normalize()
    {
        EnableAutoContext = true;
        EnableContextBudget = true;
        if (AutoContextMaxChars < 300 || AutoContextMaxChars > 12000) AutoContextMaxChars = 2400;
        if (ContextBudgetTokens < 4000 || ContextBudgetTokens > 120000) ContextBudgetTokens = 24000;
        if (LocalMcpHttpPort < 1024 || LocalMcpHttpPort > 65535) LocalMcpHttpPort = 19999;
    }

    public static List<AgentSkill> CreateDefaultSkills() =>
    [
        new AgentSkill
        {
            Id = "skill-industrial-surfacing",
            Name = "工业造型曲面与圆角",
            Description = "NURBS 放样/扫掠/旋转、可控圆角与抽壳，注重外观连续性与可制造性。",
            Instructions = "进行外观曲面建模时，优先用 InterpCurve/ControlPointCurve 建立主特征线，再 Loft/Sweep1/Sweep2/Revolve 成面；倒角前先检查曲率半径与最小圆角可行性；抽壳时优先指定开放面并复核壁厚与封闭性。",
            Enabled = true,
            IsBuiltIn = true
        },
        new AgentSkill
        {
            Id = "skill-gh-parametric",
            Name = "Grasshopper 防幻觉建图",
            Description = "先离线检索真实电池再建图连线，滑块驱动并用求解诊断自检。",
            Instructions = "任何 gh_add_component 前必须先 gh_search_components 获取本机实际组件名/GUID 及端口名；使用 Number Slider 暴露关键参数；建图后调用 gh_solve_and_inspect 检查报错，确认无误再 gh_bake。",
            Enabled = true,
            IsBuiltIn = true
        },
        new AgentSkill
        {
            Id = "skill-design-verification",
            Name = "几何与结构质检",
            Description = "对成品做实体性、裸边、曲率、拔模角与干涉/间隙校核。",
            Instructions = "每完成一版关键几何，调用 rhino_analyze_geometry 检查封闭性与体积/质心，必要时用 rhino_analyze_curvature 检查最小曲率半径与拔模角，并用 rhino_check_clearance_and_clash 核对装配干涉；最后用 rhino_capture_viewport 视觉复核。",
            Enabled = true,
            IsBuiltIn = true
        },
        new AgentSkill
        {
            Id = "skill-workspace-boundary",
            Name = "项目目录边界安全",
            Description = "只读写当前项目文件夹内的文件；访问外部文件先请求人工批准。",
            Instructions = "所有文件读取、打开 .gh/.3dm 或脚本内文件 IO 必须限制在当前项目文件夹内；需要访问项目目录以外的文件时，先说明路径与原因并等待人工批准；不得静默联网下载依赖或资源。",
            Enabled = true,
            IsBuiltIn = true
        }
    ];

    public static List<LlmProfile> CreateDefaultProfiles() =>
    [
        new LlmProfile
        {
            Id = "deepseek",
            Name = "DeepSeek (OpenAI兼容)",
            Provider = LlmProviderType.OpenAICompatible,
            BaseUrl = "https://api.deepseek.com/v1",
            Model = "deepseek-chat",
            SupportsVision = false,
            Temperature = 0.2
        },
        new LlmProfile
        {
            Id = "openai",
            Name = "OpenAI / 兼容网关",
            Provider = LlmProviderType.OpenAICompatible,
            BaseUrl = "https://api.openai.com/v1",
            Model = "gpt-4o",
            SupportsVision = true,
            Temperature = 0.2
        },
        new LlmProfile
        {
            Id = "qwen",
            Name = "通义千问 DashScope",
            Provider = LlmProviderType.OpenAICompatible,
            BaseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1",
            Model = "qwen-max",
            SupportsVision = false,
            Temperature = 0.2
        },
        new LlmProfile
        {
            Id = "ollama-local",
            Name = "本地/内网 Ollama (纯离线)",
            Provider = LlmProviderType.OpenAICompatible,
            BaseUrl = "http://127.0.0.1:11434/v1",
            ApiKey = "ollama",
            Model = "qwen2.5-coder:14b",
            SupportsVision = false,
            Temperature = 0.2
        },
        new LlmProfile
        {
            Id = "anthropic",
            Name = "Anthropic Claude",
            Provider = LlmProviderType.Anthropic,
            BaseUrl = "https://api.anthropic.com",
            Model = "claude-sonnet-4-20250514",
            SupportsVision = true,
            Temperature = 0.2
        },
        new LlmProfile
        {
            Id = "gemini",
            Name = "Google Gemini",
            Provider = LlmProviderType.Gemini,
            BaseUrl = "https://generativelanguage.googleapis.com",
            Model = "gemini-2.5-pro",
            SupportsVision = true,
            Temperature = 0.2
        }
    ];
}
