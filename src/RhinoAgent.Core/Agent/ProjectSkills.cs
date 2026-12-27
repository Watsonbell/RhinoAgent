using System.Text;
using RhinoAgent.Core.Config;

namespace RhinoAgent.Core.Agent;

/// <summary>
/// Project-local Skills stored as &lt;project&gt;\RhinoAgent\skills\*.md (or .txt).
/// These travel with the project folder and need no import into global config.
/// </summary>
public static class ProjectSkills
{
    public const int MaxSkillBytes = 262144;

    public static string SkillsDirectory(string? projectFolder)
    {
        var data = SessionStore.ProjectDataDirectory(projectFolder);
        return data.Length == 0 ? string.Empty : Path.Combine(data, "skills");
    }

    public static List<AgentSkill> Load(string? projectFolder)
    {
        var dir = SkillsDirectory(projectFolder);
        if (dir.Length == 0 || !Directory.Exists(dir)) return [];
        var result = new List<AgentSkill>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir)
                         .Where(f => f.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
                                     f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var skill = ReadSkillFile(file);
                if (skill != null) result.Add(skill);
            }
        }
        catch
        {
            // Ignore unreadable files.
        }
        return result;
    }

    /// <summary>
    /// Creates or updates a project skill file inside &lt;project&gt;\RhinoAgent\skills\.
    /// When <paramref name="originalName"/> is provided and differs from the new name,
    /// the previous file is removed (rename).
    /// </summary>
    public static (bool Success, string Message, AgentSkill? Skill) Save(
        string? projectFolder,
        string? name,
        string? content,
        string? originalName = null)
    {
        var root = (projectFolder ?? string.Empty).Trim();
        if (root.Length == 0) return (false, "请先设置项目文件夹。", null);
        if (!Directory.Exists(root)) return (false, $"项目文件夹不存在：{root}", null);

        var dir = SkillsDirectory(root);
        if (dir.Length == 0) return (false, "请先设置项目文件夹。", null);

        var safeName = SanitizeName(name);
        if (safeName.Length == 0)
            return (false, "技能名称无效：不能为空，且不能包含 \\ / : * ? \" < > | 等字符。", null);

        var text = (content ?? string.Empty).Trim();
        if (text.Length == 0) return (false, "技能内容不能为空。", null);
        if (text.Length > MaxSkillBytes) return (false, "技能内容过长（上限 256KB）。", null);

        try
        {
            Directory.CreateDirectory(dir);
            var full = Path.Combine(dir, safeName + ".md");
            File.WriteAllText(full, text, new UTF8Encoding(false));

            var oldSafeName = SanitizeName(originalName);
            if (oldSafeName.Length > 0 && !string.Equals(oldSafeName, safeName, StringComparison.OrdinalIgnoreCase))
            {
                var oldFile = ResolveSkillFile(dir, oldSafeName);
                if (oldFile != null && !string.Equals(oldFile, full, StringComparison.OrdinalIgnoreCase))
                    File.Delete(oldFile);
            }

            var skill = ReadSkillFile(full);
            return (true, $"项目 Skill 已保存到：{full}", skill);
        }
        catch (Exception ex)
        {
            return (false, "保存项目 Skill 失败：" + ex.Message, null);
        }
    }

    public static (bool Success, string Message) Delete(string? projectFolder, string? name)
    {
        var root = (projectFolder ?? string.Empty).Trim();
        if (root.Length == 0) return (false, "请先设置项目文件夹。");
        var dir = SkillsDirectory(root);
        if (dir.Length == 0 || !Directory.Exists(dir)) return (false, "该项目尚未创建任何 Skill。");

        var safeName = SanitizeName(name);
        if (safeName.Length == 0) return (false, "技能名称无效。");

        var full = ResolveSkillFile(dir, safeName);
        if (full == null) return (false, $"未找到项目 Skill：{safeName}");
        try
        {
            File.Delete(full);
            return (true, $"已删除项目 Skill：{safeName}");
        }
        catch (Exception ex)
        {
            return (false, "删除项目 Skill 失败：" + ex.Message);
        }
    }

    private static string? ResolveSkillFile(string dir, string safeName)
    {
        foreach (var ext in new[] { ".md", ".txt" })
        {
            var candidate = Path.Combine(dir, safeName + ext);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static AgentSkill? ReadSkillFile(string file)
    {
        try
        {
            var text = File.ReadAllText(file);
            if (text.Length > MaxSkillBytes) text = text[..MaxSkillBytes];
            var name = Path.GetFileNameWithoutExtension(file);
            var firstLine = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .FirstOrDefault(l => !l.StartsWith('#') && !l.StartsWith('`')) ?? string.Empty;
            if (firstLine.Length > 120) firstLine = firstLine[..120] + "…";
            return new AgentSkill
            {
                Id = "project_skill_" + name,
                Name = name,
                Description = firstLine,
                Instructions = text.Trim(),
                Enabled = true,
                IsBuiltIn = false,
                SourcePath = file
            };
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeName(string? name)
    {
        var raw = (name ?? string.Empty).Trim();
        if (raw.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) raw = raw[..^3];
        else if (raw.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) raw = raw[..^4];
        foreach (var c in Path.GetInvalidFileNameChars())
            if (raw.IndexOf(c) >= 0) return string.Empty;
        raw = raw.Trim().Trim('.');
        if (raw.Length > 60) raw = raw[..60].Trim();
        return raw;
    }
}
