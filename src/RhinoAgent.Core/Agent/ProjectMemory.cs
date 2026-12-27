using System.Text;
using RhinoAgent.Core.Bridge;

namespace RhinoAgent.Core.Agent;

/// <summary>
/// Project-level persistent memory stored at &lt;project&gt;\RhinoAgent\memory.md.
/// Loaded into the system instructions on every turn and updated explicitly via
/// /记住 or automatically from short preference/convention statements.
/// </summary>
public static class ProjectMemory
{
    public const string FileName = "memory.md";
    private const int MaxChars = 16000;

    public static string MemoryPath(string? projectFolder)
    {
        var data = SessionStore.ProjectDataDirectory(projectFolder);
        return data.Length == 0 ? string.Empty : Path.Combine(data, FileName);
    }

    public static string Read(string? projectFolder)
    {
        var path = MemoryPath(projectFolder);
        if (path.Length == 0 || !File.Exists(path)) return string.Empty;
        try
        {
            var text = File.ReadAllText(path).Trim();
            return text.Length > MaxChars ? text[..MaxChars] : text;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static bool Write(string? projectFolder, string content)
    {
        var path = MemoryPath(projectFolder);
        if (path.Length == 0) return false;
        var trimmed = (content ?? string.Empty).Trim();
        if (trimmed.Length > MaxChars) trimmed = trimmed[..MaxChars];
        try
        {
            if (trimmed.Length == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return true;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, trimmed, new UTF8Encoding(false));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Appends a deduplicated bullet to the memory file. Returns true when added.</summary>
    public static bool AppendFact(string? projectFolder, string fact)
    {
        var clean = (fact ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.Length < 2) return false;
        if (clean.Length > 400) clean = clean[..400] + "…";

        var existing = Read(projectFolder);
        if (existing.Contains(clean, StringComparison.OrdinalIgnoreCase)) return false;

        var updated = existing.Length == 0
            ? "# 项目约定 / Project Memory\n\n- " + clean + "\n"
            : existing.TrimEnd() + "\n- " + clean + "\n";
        return Write(projectFolder, updated);
    }

    /// <summary>Extracts concise user conventions worth remembering, without polluting memory with noise.</summary>
    public static string? ExtractConvention(string userMessage)
    {
        var text = (userMessage ?? string.Empty).Trim();
        if (text.Length < 6 || text.Length > 300 || text.StartsWith('/')) return null;
        if (!text.Contains("记住") && !text.Contains("以后") && !text.Contains("约定") &&
            !text.Contains("默认") && !text.Contains("规范") && !text.Contains("remember", StringComparison.OrdinalIgnoreCase))
            return null;
        if (text.Contains('?') || text.Contains('？')) return null;
        return text;
    }

    /// <summary>System-prompt section; truncated to keep token cost bounded.</summary>
    public static string BuildSection(string? projectFolder)
    {
        var memory = Read(projectFolder);
        if (memory.Length == 0) return string.Empty;
        const int limit = 4000;
        if (memory.Length > limit) memory = memory[..limit] + "\n…(truncated)";
        return "\n\n## Project Memory (persistent conventions, follow unless the user overrides)\n" + memory + "\n";
    }

    public static string AutoMemoryPath => MemoryPath(WorkspaceGuard.ProjectFolder);
}
