using System.Reflection;
using System.Runtime.Loader;
using RhinoAgent.Core.Agent;

namespace RhinoAgent.Plugin.Runtime;

/// <summary>
/// Loads RhinoAgent.Core and its NuGet dependencies (ModelContextProtocol.Core 2.4.1,
/// Microsoft.Extensions.AI.Abstractions, System.Text.Json 10.x) inside a dedicated
/// AssemblyLoadContext so they never collide with Rhino 8's host System.Text.Json.
/// </summary>
public sealed class IsolatedAgentRuntimeLoader
{
    private readonly CoreAssemblyLoadContext _alc;

    public IsolatedAgentRuntimeLoader(string? coreDirectory = null)
    {
        var pluginDir = Path.GetDirectoryName(typeof(IsolatedAgentRuntimeLoader).Assembly.Location)
            ?? AppContext.BaseDirectory;
        var resolvedCoreDir = coreDirectory ?? Path.Combine(pluginDir, "core");

        if (!Directory.Exists(resolvedCoreDir) || !File.Exists(Path.Combine(resolvedCoreDir, "RhinoAgent.Core.dll")))
        {
            throw new DirectoryNotFoundException(
                $"Isolated core runtime directory not found or incomplete: '{resolvedCoreDir}'.");
        }

        _alc = new CoreAssemblyLoadContext(resolvedCoreDir);
    }

    public IAgentRuntime CreateRuntime(string? customConfigPath = null)
    {
        var coreAsm = _alc.LoadFromAssemblyName(new AssemblyName("RhinoAgent.Core"));
        var implType = coreAsm.GetType("RhinoAgent.Core.Agent.AgentRuntimeImpl")
            ?? throw new InvalidOperationException("RhinoAgent.Core.Agent.AgentRuntimeImpl type not found.");

        object? instance = string.IsNullOrWhiteSpace(customConfigPath)
            ? Activator.CreateInstance(implType)
            : Activator.CreateInstance(implType, customConfigPath);

        return instance as IAgentRuntime
            ?? throw new InvalidOperationException("Failed to cast AgentRuntimeImpl to shared IAgentRuntime.");
    }

    private sealed class CoreAssemblyLoadContext : AssemblyLoadContext
    {
        private readonly string _coreDir;
        private readonly AssemblyDependencyResolver _resolver;

        public CoreAssemblyLoadContext(string coreDir) : base("RhinoAgentCore", isCollectible: false)
        {
            _coreDir = coreDir;
            _resolver = new AssemblyDependencyResolver(Path.Combine(coreDir, "RhinoAgent.Core.dll"));
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Keep contracts shared in the Default ALC so interfaces/DTOs cross the boundary cleanly
            if (string.Equals(assemblyName.Name, "RhinoAgent.Contracts", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var resolvedPath = _resolver.ResolveAssemblyToPath(assemblyName);
            if (!string.IsNullOrEmpty(resolvedPath) && File.Exists(resolvedPath))
            {
                return LoadFromAssemblyPath(resolvedPath);
            }

            var directPath = Path.Combine(_coreDir, assemblyName.Name + ".dll");
            if (File.Exists(directPath))
            {
                return LoadFromAssemblyPath(directPath);
            }

            return null;
        }
    }
}
