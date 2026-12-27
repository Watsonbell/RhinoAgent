using RhinoAgent.Core.Config;
using Xunit;

namespace RhinoAgent.Core.Tests;

public sealed class ConfigStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "RhinoAgentTests_" + Guid.NewGuid().ToString("N")[..8]);

    [Fact]
    public void Load_CreatesDefaultOfflineProfiles_WhenMissing()
    {
        var path = Path.Combine(_tempDir, "config.json");
        var store = new ConfigStore(path);

        var cfg = store.Load();

        Assert.True(File.Exists(path));
        Assert.NotEmpty(cfg.Profiles);
        Assert.Contains(cfg.Profiles, p => p.Id == "ollama-local");
        Assert.Equal("deepseek", cfg.ActiveProfileId);
        Assert.Equal("light", cfg.Theme);
        Assert.Equal("medium", cfg.FontSize);
        Assert.Equal("auto", cfg.Language);
    }

    [Fact]
    public void SaveAndReload_PreservesFontSizeAndLanguage()
    {
        var path = Path.Combine(_tempDir, "appearance.json");
        var store = new ConfigStore(path);
        var cfg = store.Load();
        cfg.FontSize = "large";
        cfg.Language = "en";

        store.Save(cfg);
        var reloaded = store.Load();

        Assert.Equal("large", reloaded.FontSize);
        Assert.Equal("en", reloaded.Language);
    }

    [Fact]
    public void SaveAndReload_PreservesTheme()
    {
        var path = Path.Combine(_tempDir, "theme.json");
        var store = new ConfigStore(path);
        var cfg = store.Load();
        cfg.Theme = "dark";

        store.Save(cfg);
        var reloaded = store.Load();

        Assert.Equal("dark", reloaded.Theme);
    }

    [Fact]
    public void SaveAndReload_PreservesCustomProfileAndLocalInterfaceSettings()
    {
        var path = Path.Combine(_tempDir, "nested", "config.json");
        var store = new ConfigStore(path);
        var cfg = store.Load();
        cfg.EnableLocalMcpHttpServer = true;
        cfg.LocalMcpHttpPort = 21005;
        cfg.Profiles.Add(new LlmProfile
        {
            Id = "intranet-vllm",
            Name = "Intranet vLLM",
            Provider = LlmProviderType.OpenAICompatible,
            BaseUrl = "http://192.168.10.50:8000/v1",
            Model = "Qwen2.5-72B",
            SupportsVision = true
        });
        cfg.ActiveProfileId = "intranet-vllm";

        store.Save(cfg);
        var reloaded = store.Load();

        Assert.True(reloaded.EnableLocalMcpHttpServer);
        Assert.Equal(21005, reloaded.LocalMcpHttpPort);
        Assert.Equal("intranet-vllm", reloaded.ActiveProfileId);
        Assert.True(reloaded.GetActiveProfile().SupportsVision);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }
}
