using System.Text.Json;
using System.Text.RegularExpressions;

namespace RhinoAgent.Core.Bridge;

/// <summary>
/// Shared (Default ALC) workspace boundary guard.
/// Both the isolated Core orchestrator and the Rhino plugin reference this contract assembly,
/// so approvals granted by the Agent UI are visible to the plugin-side bridge execution.
/// </summary>
public static partial class WorkspaceGuard
{
    private static readonly object Gate = new();
    private static string? _normalizedProjectFolder;
    private static readonly Dictionary<string, int> _pendingGrants = new(StringComparer.OrdinalIgnoreCase);

    public static string? ProjectFolder
    {
        get { lock (Gate) return _normalizedProjectFolder; }
    }

    public static void SetProjectFolder(string? folder)
    {
        lock (Gate)
        {
            _normalizedProjectFolder = NormalizeFolder(folder);
            _pendingGrants.Clear();
        }
    }

    /// <summary>
    /// Called by the Core tool broker only when the user explicitly approves an out-of-project operation.
    /// Scoped to the approved tool name so an unused grant cannot authorize a different tool later.
    /// </summary>
    public static void GrantNextOutsideAccess(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return;
        lock (Gate)
        {
            _pendingGrants[toolName] = _pendingGrants.GetValueOrDefault(toolName) + 1;
        }
    }

    public static bool IsOutsideProject(string path)
    {
        var folder = ProjectFolder;
        if (string.IsNullOrEmpty(folder)) return false;
        var full = NormalizePath(path);
        if (string.IsNullOrEmpty(full)) return false;
        return !full.StartsWith(folder, PathComparison);
    }

    /// <summary>
    /// Extracts absolute Windows / UNC file paths embedded in tool arguments or script text.
    /// </summary>
    public static IReadOnlyList<string> ExtractAbsolutePaths(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var found = new List<string>();
        foreach (Match m in WindowsPathRegex().Matches(text))
        {
            var p = m.Value.TrimEnd('.', ',', ';', ')', ']', '}', '"', '\'');
            if (!found.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase)))
                found.Add(p);
        }
        foreach (Match m in UncPathRegex().Matches(text))
        {
            var p = m.Value.TrimEnd('.', ',', ';', ')', ']', '}', '"', '\'');
            if (!found.Any(x => string.Equals(x, p, StringComparison.OrdinalIgnoreCase)))
                found.Add(p);
        }
        return found;
    }

    /// <summary>
    /// Returns out-of-project paths contained in a tool call's arguments.
    /// </summary>
    public static IReadOnlyList<string> FindOutsidePaths(string toolName, string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson) || string.IsNullOrEmpty(ProjectFolder)) return [];
        var candidates = new List<string>();

        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var str = prop.Value.GetString();
                        if (string.IsNullOrWhiteSpace(str)) continue;
                        if (prop.Name.Equals("filePath", StringComparison.OrdinalIgnoreCase) ||
                            prop.Name.Equals("path", StringComparison.OrdinalIgnoreCase))
                        {
                            candidates.Add(str);
                        }
                        else
                        {
                            candidates.AddRange(ExtractAbsolutePaths(str));
                        }
                    }
                    else if (prop.Value.ValueKind != JsonValueKind.Array)
                    {
                        candidates.AddRange(ExtractAbsolutePaths(prop.Value.GetRawText()));
                    }
                }
            }
        }
        catch
        {
            candidates.AddRange(ExtractAbsolutePaths(argsJson));
        }

        return candidates
            .Where(IsOutsideProject)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Enforces the boundary right before a potentially file-touching bridge operation runs.
    /// All tool calls (agent or UI quick actions) go through this check.
    /// </summary>
    public static void CheckAndThrow(string toolName, string? argsJson)
    {
        var outside = FindOutsidePaths(toolName, argsJson);
        if (outside.Count == 0) return;

        lock (Gate)
        {
            if (_pendingGrants.TryGetValue(toolName, out var remaining) && remaining > 0)
            {
                if (remaining == 1) _pendingGrants.Remove(toolName);
                else _pendingGrants[toolName] = remaining - 1;
                return;
            }
        }

        throw new UnauthorizedAccessException(
            $"项目目录外文件访问被拦截（项目文件夹: {ProjectFolder}，越界路径: {string.Join(", ", outside)}）。" +
            "请在主对话中批准该操作，或将所需文件移入项目文件夹。");
    }

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string? NormalizeFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            var full = Path.GetFullPath(folder.Trim());
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        }
        catch { return null; }
    }

    private static string? NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(path.Trim()); }
        catch { return null; }
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9_])[A-Za-z]:[\\/][^\s""'<>|?*\r\n]+")]
    private static partial Regex WindowsPathRegex();

    [GeneratedRegex(@"\\\\[^\s""'<>|?*\r\n]+")]
    private static partial Regex UncPathRegex();
}
