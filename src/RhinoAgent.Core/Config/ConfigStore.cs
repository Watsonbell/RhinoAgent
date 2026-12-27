using System.Text.Json;

namespace RhinoAgent.Core.Config;

/// <summary>
/// Thread-safe local JSON configuration store (no network requests).
/// </summary>
public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _gate = new();

    public string ConfigPath { get; }

    public ConfigStore(string? customPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            ConfigPath = customPath;
        }
        else
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            ConfigPath = Path.Combine(appData, "RhinoAgent", "config.json");
        }
    }

    public AgentConfig Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(ConfigPath))
                {
                    var defaults = AgentConfig.CreateDefault();
                    SaveInternal(defaults);
                    return defaults;
                }

                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AgentConfig>(json, JsonOptions);
                if (cfg == null)
                {
                    var defaults = AgentConfig.CreateDefault();
                    SaveInternal(defaults);
                    return defaults;
                }

                if (cfg.Profiles.Count == 0)
                {
                    cfg.Profiles = AgentConfig.CreateDefaultProfiles();
                }

                if (string.IsNullOrWhiteSpace(cfg.ActiveProfileId) ||
                    cfg.Profiles.All(p => p.Id != cfg.ActiveProfileId))
                {
                    cfg.ActiveProfileId = cfg.Profiles[0].Id;
                }

                cfg.ProfileLastUsedUtcTicks ??= new();
                cfg.ProviderLastUsedUtcTicks ??= new();
                cfg.ModeLastUsedUtcTicks ??= new();
                if (string.IsNullOrWhiteSpace(cfg.Theme)) cfg.Theme = "light";
                if (string.IsNullOrWhiteSpace(cfg.FontSize)) cfg.FontSize = "medium";
                if (string.IsNullOrWhiteSpace(cfg.Language)) cfg.Language = "auto";
                cfg.KnownProjectFolders = NormalizeProjectFolders(cfg.KnownProjectFolders, cfg.ProjectFolder);

                cfg.PurgeObsoleteBuiltInSkills();
                if (cfg.Skills == null || cfg.Skills.Count == 0)
                {
                    cfg.Skills = AgentConfig.CreateDefaultSkills();
                }

                return cfg;
            }
            catch
            {
                return AgentConfig.CreateDefault();
            }
        }
    }

    public void Save(AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_gate)
        {
            config.PurgeObsoleteBuiltInSkills();
            config.ProfileLastUsedUtcTicks ??= new();
            config.ProviderLastUsedUtcTicks ??= new();
            config.ModeLastUsedUtcTicks ??= new();
            if (string.IsNullOrWhiteSpace(config.Theme)) config.Theme = "light";
            if (string.IsNullOrWhiteSpace(config.FontSize)) config.FontSize = "medium";
            if (string.IsNullOrWhiteSpace(config.Language)) config.Language = "auto";
            config.KnownProjectFolders = NormalizeProjectFolders(config.KnownProjectFolders, config.ProjectFolder);
            SaveInternal(config);
        }
    }

    private static List<string> NormalizeProjectFolders(IEnumerable<string>? folders, string? currentFolder)
    {
        var list = new List<string>();
        void Add(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return;
            string full;
            try { full = Path.GetFullPath(folder.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch { full = folder.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            if (full.Length == 0) return;
            if (!list.Contains(full, StringComparer.OrdinalIgnoreCase)) list.Add(full);
        }
        if (folders != null)
        {
            foreach (var f in folders) Add(f);
        }
        Add(currentFolder);
        return list;
    }

    private void SaveInternal(AgentConfig config)
    {
        var dir = Path.GetDirectoryName(ConfigPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(config, JsonOptions);
        var tempPath = ConfigPath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, ConfigPath, overwrite: true);
    }
}
