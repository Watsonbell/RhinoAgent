using System.Text.Json;

namespace RhinoAgent.Core.Agent;

/// <summary>
/// Thread-safe offline JSON session store.
/// Conversations are persisted inside the active project folder under
/// <c>&lt;project&gt;\RhinoAgent\sessions\</c>, so copying/moving/reselecting a project folder
/// keeps its history. The legacy %APPDATA%\RhinoAgent\sessions folder is still scanned for
/// backward compatibility.
/// </summary>
public sealed class SessionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _gate = new();
    private readonly string _legacyDirectory;
    private List<string> _scanDirectories;
    private string _activeDirectory;

    /// <summary>Directory where new sessions of the current project are written.</summary>
    public string SessionsDirectory => _activeDirectory;

    public string LegacyDirectory => _legacyDirectory;

    public SessionStore(string? customDirectory = null)
    {
        _legacyDirectory = string.IsNullOrWhiteSpace(customDirectory)
            ? DefaultLegacyDirectory()
            : customDirectory;
        _activeDirectory = _legacyDirectory;
        _scanDirectories = [_legacyDirectory];
    }

    private static string DefaultLegacyDirectory()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "RhinoAgent", "sessions");
    }

    /// <summary>Project data folder: <c>&lt;project&gt;\RhinoAgent</c>.</summary>
    public static string ProjectDataDirectory(string? projectFolder)
    {
        if (string.IsNullOrWhiteSpace(projectFolder)) return string.Empty;
        return Path.Combine(projectFolder.Trim(), "RhinoAgent");
    }

    /// <summary>Project session folder: <c>&lt;project&gt;\RhinoAgent\sessions</c>.</summary>
    public static string ProjectSessionsDirectory(string? projectFolder)
    {
        var data = ProjectDataDirectory(projectFolder);
        return data.Length == 0 ? string.Empty : Path.Combine(data, "sessions");
    }

    /// <summary>
    /// Reconfigures which folders are scanned. The current project's session folder becomes the
    /// save target for new conversations; every known project folder plus the legacy AppData
    /// folder stays readable so project history remains visible across projects.
    /// </summary>
    public void Configure(IEnumerable<string>? knownProjectFolders, string? currentProjectFolder)
    {
        lock (_gate)
        {
            var dirs = new List<string>();
            string? active = null;

            if (TryExistingProjectFolder(currentProjectFolder, out var current))
            {
                active = ProjectSessionsDirectory(current);
                AddDistinct(dirs, active);
            }

            if (knownProjectFolders != null)
            {
                foreach (var folder in knownProjectFolders)
                {
                    if (!TryExistingProjectFolder(folder, out var known)) continue;
                    AddDistinct(dirs, ProjectSessionsDirectory(known));
                }
            }

            AddDistinct(dirs, _legacyDirectory);
            _scanDirectories = dirs;
            _activeDirectory = active ?? _legacyDirectory;
        }
    }

    private static bool TryExistingProjectFolder(string? folder, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(folder)) return false;
        try
        {
            var full = Path.GetFullPath(folder.Trim());
            if (!Directory.Exists(full)) return false;
            normalized = full;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void AddDistinct(List<string> list, string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        string full;
        try { full = Path.GetFullPath(dir); }
        catch { full = dir; }
        if (!list.Contains(full, StringComparer.OrdinalIgnoreCase)) list.Add(full);
    }

    public IReadOnlyList<AgentSessionSummary> List()
    {
        lock (_gate)
        {
            var list = new List<AgentSessionSummary>();
            foreach (var data in ReadAllUnsafe())
            {
                list.Add(new AgentSessionSummary(
                    data.Id,
                    string.IsNullOrWhiteSpace(data.Title) ? "未命名会话" : data.Title,
                    data.UpdatedAt,
                    data.ExecutionMode,
                    data.Transcript.Count,
                    DeriveProjectName(data.ProjectFolder, data.ProjectName),
                    data.ProjectFolder));
            }
            return list.OrderByDescending(s => s.UpdatedAt).ToList();
        }
    }

    public AgentSessionData? Load(string sessionId)
    {
        lock (_gate)
        {
            var fileName = SessionFileName(sessionId);
            foreach (var dir in _scanDirectories)
            {
                var path = Path.Combine(dir, fileName);
                if (!File.Exists(path)) continue;
                try
                {
                    var data = DeserializeFile(path, dir);
                    if (data != null) return data;
                }
                catch { }
            }
            return null;
        }
    }

    public void Save(AgentSessionData session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            var dir = ResolveDirectoryForSave(session);
            Directory.CreateDirectory(dir);
            AddDistinct(_scanDirectories, dir);
            session.UpdatedAt = DateTimeOffset.UtcNow;
            var path = Path.Combine(dir, SessionFileName(session.Id));
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(session, JsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
    }

    public void Delete(string sessionId)
    {
        lock (_gate)
        {
            DeleteUnsafe(sessionId);
        }
    }

    /// <summary>
    /// Removes persisted empty conversations (no transcript). Empty "new conversation"
    /// placeholders live only in memory now; old versions left junk "新建模会话" files
    /// in the history folder. Cleans them on startup.
    /// </summary>
    public int RemoveEmptySessions()
    {
        lock (_gate)
        {
            var removed = 0;
            foreach (var stale in ReadAllUnsafe().Where(d => d.Transcript.Count == 0))
            {
                DeleteUnsafe(stale.Id);
                removed++;
            }
            return removed;
        }
    }

    /// <summary>
    /// Ensures at most one empty conversation (no transcript) exists per project.
    /// Keeps the newest empty session of each project and deletes stale duplicates.
    /// </summary>
    public int RemoveDuplicateEmptySessions()
    {
        lock (_gate)
        {
            var removed = 0;
            foreach (var group in ReadAllUnsafe()
                         .Where(d => d.Transcript.Count == 0)
                         .GroupBy(d => ProjectKey(d.ProjectFolder, d.ProjectName), StringComparer.OrdinalIgnoreCase))
            {
                foreach (var stale in group.OrderByDescending(d => d.UpdatedAt).Skip(1))
                {
                    DeleteUnsafe(stale.Id);
                    removed++;
                }
            }
            return removed;
        }
    }

    public static string ProjectKey(string? folder, string? name)
    {
        var normalized = NormalizeFolder(folder);
        if (normalized.Length > 0) return "f:" + normalized;
        var projectName = string.IsNullOrWhiteSpace(name) ? "未指定项目" : name.Trim();
        return "n:" + projectName;
    }

    public static string NormalizeFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return string.Empty;
        var trimmed = folder.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        try { return Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant(); }
        catch { return trimmed.ToLowerInvariant(); }
    }

    private string ResolveDirectoryForSave(AgentSessionData session)
    {
        // Sessions stay inside their own project folder so moving/copying the project carries history.
        if (TryExistingProjectFolder(session.ProjectFolder, out var folder))
        {
            return ProjectSessionsDirectory(folder);
        }
        return _activeDirectory;
    }

    private List<AgentSessionData> ReadAllUnsafe()
    {
        var list = new List<AgentSessionData>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in _scanDirectories)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
            {
                try
                {
                    var data = DeserializeFile(file, dir);
                    if (data == null || !seen.Add(data.Id)) continue;
                    list.Add(data);
                }
                catch { }
            }
        }
        return list;
    }

    private AgentSessionData? DeserializeFile(string path, string directory)
    {
        var data = JsonSerializer.Deserialize<AgentSessionData>(File.ReadAllText(path), JsonOptions);
        if (data == null) return null;

        // Older files stored in a project folder may lack ProjectFolder; infer from the folder
        // so copied projects show up under the right project in history.
        if (string.IsNullOrWhiteSpace(data.ProjectFolder))
        {
            var folder = ProjectFolderFromDirectory(directory);
            if (!string.IsNullOrWhiteSpace(folder))
            {
                data.ProjectFolder = folder;
                if (string.IsNullOrWhiteSpace(data.ProjectName))
                    data.ProjectName = DeriveProjectName(folder);
            }
        }
        else if (string.IsNullOrWhiteSpace(data.ProjectName))
        {
            data.ProjectName = DeriveProjectName(data.ProjectFolder);
        }
        return data;
    }

    private string? ProjectFolderFromDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        try
        {
            var full = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(full, Path.GetFullPath(_legacyDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                return null;
            var rhinoAgentDir = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(rhinoAgentDir)) return null;
            if (!string.Equals(Path.GetFileName(rhinoAgentDir), "RhinoAgent", StringComparison.OrdinalIgnoreCase)) return null;
            return Path.GetDirectoryName(rhinoAgentDir);
        }
        catch
        {
            return null;
        }
    }

    private void DeleteUnsafe(string sessionId)
    {
        var fileName = SessionFileName(sessionId);
        foreach (var dir in _scanDirectories)
        {
            try
            {
                var path = Path.Combine(dir, fileName);
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
        try
        {
            var activePath = Path.Combine(_activeDirectory, fileName);
            if (File.Exists(activePath)) File.Delete(activePath);
        }
        catch { }
    }

    public static string DeriveProjectName(string? folder, string? explicitName = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitName)) return explicitName;
        if (string.IsNullOrWhiteSpace(folder)) return "未指定项目";
        try
        {
            var trimmed = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var name = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(name) ? trimmed : name;
        }
        catch
        {
            return folder;
        }
    }

    private static string SessionFileName(string sessionId)
    {
        var safe = new string((sessionId ?? string.Empty).Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        if (string.IsNullOrEmpty(safe)) safe = "default";
        return $"{safe}.json";
    }
}
