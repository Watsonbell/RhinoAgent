using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Rhino;
using Rhino.PlugIns;
using Rhino.UI;
using RhinoAgent.Core.Agent;
using RhinoAgent.Core.Config;
using RhinoAgent.Plugin.Bridge;
using RhinoAgent.Plugin.Runtime;
using RhinoAgent.Plugin.UI;

[assembly: Guid("7c9b3e1a-4d28-4f6c-9b81-2a5e8f1c3d90")]
[assembly: PlugInDescription(DescriptionType.Organization, "RhinoAgent")]
[assembly: PlugInDescription(DescriptionType.Email, "offline@local")]
[assembly: PlugInDescription(DescriptionType.WebSite, "https://localhost")]

namespace RhinoAgent.Plugin;

/// <summary>
/// Rhino 8 Plugin entry point hosting the isolated MCP/Agent runtime and Eto.Forms/WebView2 dockable panel.
/// Loads at Rhino startup so the panel automatically appears in the right container.
/// </summary>
public sealed class RhinoAgentPlugin : PlugIn
{
    public static RhinoAgentPlugin? Instance { get; private set; }

    /// <summary>Assembly informational version (e.g. 2.6.0), shown in the panel to verify the running build.</summary>
    public static string PluginVersion { get; } = ReadVersion();

    /// <summary>Directory of the loaded RhinoAgent.rhp; core\ and ui\ are resolved relative to it.</summary>
    public static string PayloadDirectory { get; } =
        Path.GetDirectoryName(typeof(RhinoAgentPlugin).Assembly.Location) ?? AppContext.BaseDirectory;

    private static string ReadVersion()
    {
        var asm = typeof(RhinoAgentPlugin).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    public RhinoBridgeImpl Bridge { get; }
    public IAgentRuntime Runtime { get; }

    /// <summary>Resolved UI language for the current config: "zh" or "en".</summary>
    public static string CurrentLanguage => ResolveLanguage(Instance?.Runtime?.CurrentConfig?.Language);

    /// <summary>
    /// Resolves configured UI language. "auto" follows Rhino's UI language; if Rhino's
    /// language is neither Chinese nor English, English is used.
    /// </summary>
    public static string ResolveLanguage(string? configuredLanguage)
    {
        if (string.Equals(configuredLanguage, "zh", StringComparison.OrdinalIgnoreCase)) return "zh";
        if (string.Equals(configuredLanguage, "en", StringComparison.OrdinalIgnoreCase)) return "en";
        return DetectRhinoLanguage() == "zh" ? "zh" : "en";
    }

    public static string DetectRhinoLanguage()
    {
        try
        {
            var lcid = Convert.ToInt32(Rhino.UI.Localization.CurrentLanguageId);
            if (lcid != 0)
            {
                // Primary language id (lower 10 bits): 0x04 = Chinese (Simplified/Traditional).
                return (lcid & 0x3FF) == 0x04 ? "zh" : "other";
            }
        }
        catch
        {
            // Fall back to the process UI culture below.
        }

        try
        {
            var ui = System.Globalization.CultureInfo.CurrentUICulture;
            var name = ui.TwoLetterISOLanguageName;
            if (string.Equals(name, "zh", StringComparison.OrdinalIgnoreCase)) return "zh";
            if (string.Equals(name, "en", StringComparison.OrdinalIgnoreCase)) return "en";
            return "other";
        }
        catch
        {
            return "other";
        }
    }

    private bool _autoPanelRequested;

    public RhinoAgentPlugin()
    {
        Instance = this;
        // Share Rhino's System folder with the isolated Core ALC for offline RhinoCommon.xml API docs.
        try
        {
            var sysDir = Path.GetDirectoryName(typeof(RhinoApp).Assembly.Location);
            if (!string.IsNullOrWhiteSpace(sysDir))
                Environment.SetEnvironmentVariable("RHINOAGENT_RHINO_SYSTEM_DIR", sysDir);
        }
        catch { }
        Bridge = new RhinoBridgeImpl();
        var loader = new IsolatedAgentRuntimeLoader(Path.Combine(PayloadDirectory, "core"));
        Runtime = loader.CreateRuntime();
    }

    public override PlugInLoadTime LoadTime => PlugInLoadTime.AtStartup;

    protected override LoadReturnCode OnLoad(ref string errorMessage)
    {
        try
        {
            Panels.RegisterPanel(
                this,
                typeof(RhinoAgentPanel),
                $"Rhino Agent v{PluginVersion}",
                CreatePluginIcon(),
                PanelType.System);

            // Rhino's docking containers are not ready while OnLoad runs; show once the UI is idle.
            RhinoApp.Idle += OnRhinoIdleOnce;

            _ = Task.Run(async () =>
            {
                try { await EnsureMcpStartedAsync(); }
                catch (Exception ex)
                {
                    RhinoApp.InvokeOnUiThread(() =>
                        RhinoApp.WriteLine($"[RhinoAgent] MCP initialization warning: {ex}"));
                }
            });

            return LoadReturnCode.Success;
        }
        catch (Exception ex)
        {
            errorMessage = ex.ToString();
            return LoadReturnCode.ErrorShowDialog;
        }
    }

    private void OnRhinoIdleOnce(object? sender, EventArgs e)
    {
        if (_autoPanelRequested) return;
        _autoPanelRequested = true;
        RhinoApp.Idle -= OnRhinoIdleOnce;
        try
        {
            OpenPanelInRightContainer();
        }
        catch (Exception ex)
        {
            RhinoApp.WriteLine($"[RhinoAgent] Auto-show panel failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Opens the agent panel docked in Rhino 8's Right Container ("右侧容器").
    /// Falls back to the default panel location if the container cannot be detected.
    /// </summary>
    public static void OpenPanelInRightContainer()
    {
        var panelType = typeof(RhinoAgentPanel);
        var rightDockBar = FindRightContainerDockBarId();
        if (rightDockBar != Guid.Empty && Panels.PanelDockBar(panelType) != rightDockBar)
        {
            Panels.OpenPanel(rightDockBar, panelType, true);
        }
        else
        {
            Panels.OpenPanel(panelType, true);
        }
    }

    private static Guid FindRightContainerDockBarId()
    {
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var containers = Path.Combine(appData, "McNeel", "Rhinoceros", "8.0",
                "settings", "Scheme__Default", "containers.xml");
            if (!File.Exists(containers)) return Guid.Empty;

            var xml = File.ReadAllText(containers);
            foreach (Match m in Regex.Matches(xml, @"<dock_bar\s+guid=""([^""]+)""[\s\S]*?</dock_bar>"))
            {
                var block = m.Value;
                if (block.Contains("Right Container", StringComparison.OrdinalIgnoreCase) ||
                    block.Contains("右侧容器", StringComparison.Ordinal) ||
                    block.Contains("右側容器", StringComparison.Ordinal))
                {
                    if (Guid.TryParse(m.Groups[1].Value, out var id)) return id;
                }
            }
        }
        catch
        {
            // Ignore settings read issues and use Rhino's default panel location.
        }
        return Guid.Empty;
    }

    public Task EnsureMcpStartedAsync(CancellationToken ct = default)
        => Runtime.EnsureStartedAsync(Bridge, ct);

    public Task UpdateConfigAsync(AgentConfig newConfig, CancellationToken ct = default)
        => Runtime.UpdateConfigAsync(newConfig, ct);

    protected override void OnShutdown()
    {
        RhinoApp.Idle -= OnRhinoIdleOnce;
        try
        {
            Runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch { }
        base.OnShutdown();
    }

    /// <summary>
    /// Loads the embedded multi-size ICO (16–256 px) generated from the cloud/bolt artwork in icon/.
    /// </summary>
    private static System.Drawing.Icon CreatePluginIcon()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream("RhinoAgent.Plugin.icon.RhinoAgent.ico");
            if (stream != null)
            {
                return new System.Drawing.Icon(stream);
            }
        }
        catch
        {
            // Fall through to the programmatic fallback icon.
        }

        using var bmp = new System.Drawing.Bitmap(32, 32);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.Clear(System.Drawing.Color.FromArgb(24, 30, 38));
            using var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(56, 189, 248), 2.5f);
            g.DrawRectangle(pen, 4, 4, 24, 24);
            using var font = new System.Drawing.Font("Segoe UI", 11f, System.Drawing.FontStyle.Bold);
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(248, 250, 252));
            g.DrawString("AI", font, brush, 5, 6);
        }
        return System.Drawing.Icon.FromHandle(bmp.GetHicon());
    }
}
