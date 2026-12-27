using RhinoAgent.Core.Config;

namespace RhinoAgent.Core.Agent;

public sealed record SlashCommandResult(
    bool Handled,
    string? Reply = null,
    string? PromptRewrite = null,
    string? BuiltInTool = null,
    IReadOnlyDictionary<string, object?>? ToolArgs = null);

/// <summary>
/// Slash command parser: /帮助, /记住, /记忆, /质检,
/// plus custom skill aliases (global or &lt;project&gt;\RhinoAgent\skills\*.md).
/// </summary>
public static class SlashCommands
{
    public static SlashCommandResult Parse(
        string userMessage,
        AgentConfig config,
        string? projectFolder)
    {
        var text = (userMessage ?? string.Empty).Trim();
        if (!text.StartsWith('/')) return new SlashCommandResult(false);

        var split = text.IndexOfAny([' ', '\t', '\r', '\n']);
        var cmd = (split < 0 ? text[1..] : text[1..split]).Trim().ToLowerInvariant();
        var arg = split < 0 ? string.Empty : text[(split + 1)..].Trim();

        switch (cmd)
        {
            case "帮助":
            case "help":
                return new SlashCommandResult(true, Reply:
                    "/帮助 显示命令列表\n" +
                    "/记住 <约定> 写入项目记忆（<项目>\\RhinoAgent\\memory.md）\n" +
                    "/记忆 查看当前项目记忆\n" +
                    "/质检 对当前模型执行几何/曲率/干涉质检并生成报告\n" +
                    "/<技能名> 调用已导入或项目级 Skills");

            case "记住":
            case "remember":
                if (arg.Length == 0) return new SlashCommandResult(true, Reply: "请提供要记住的项目约定。");
                var added = ProjectMemory.AppendFact(projectFolder, arg);
                return new SlashCommandResult(true, Reply: added
                    ? "已写入项目记忆：" + arg
                    : "该约定已在项目记忆中，无需重复添加。");

            case "记忆":
            case "memory":
            {
                var mem = ProjectMemory.Read(projectFolder);
                return new SlashCommandResult(true, Reply: mem.Length > 0 ? mem : "当前项目还没有记忆内容，可用 /记住 <约定> 添加。");
            }

            case "质检":
            case "qa":
                return new SlashCommandResult(true, PromptRewrite:
                    "请对当前 Rhino 场景执行完整质检：先 rhino_get_scene_info 与 rhino_analyze_geometry 检查实体性与裸边，再检查曲率/拔模与装配干涉，" +
                    "汇总问题对象 GUID 与可执行改进建议，并通过项目文件写入质检报告。\n" + arg);

        }

        // Custom skill aliases: global Skills are always on (individual skills can be disabled),
        // project Skills follow the project-level toggle.
        var candidates = new List<(string Name, string Instructions)>();
        if (config.Skills != null)
        {
            foreach (var s in config.Skills.Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Instructions)))
                candidates.Add((s.Name, s.Instructions));
        }
        if (config.EnableProjectSkills)
        {
            foreach (var s in ProjectSkills.Load(projectFolder).Where(s => s.Enabled))
                candidates.Add((s.Name, s.Instructions));
        }

        if (candidates.Count > 0)
        {
            var alias = cmd.Replace("-", "", StringComparison.Ordinal);
            var match = candidates.FirstOrDefault(c =>
                string.Equals(c.Name.Replace(" ", "", StringComparison.OrdinalIgnoreCase), alias, StringComparison.OrdinalIgnoreCase));
            if (match.Instructions != null)
            {
                return new SlashCommandResult(true,
                    PromptRewrite: "[" + match.Name + "]\n" + match.Instructions + "\n\n任务：" + arg);
            }
        }

        return new SlashCommandResult(true, Reply: "未知命令 /" + cmd + "。输入 /帮助 查看可用命令。");
    }
}
