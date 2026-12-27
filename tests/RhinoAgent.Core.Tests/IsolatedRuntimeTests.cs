using System.Reflection;
using System.Runtime.Loader;
using RhinoAgent.Core.Agent;
using Xunit;

namespace RhinoAgent.Core.Tests;

[Collection("WorkspaceGuard")]
public sealed class IsolatedRuntimeTests
{
    private sealed class TestIsolatedCoreAlc : AssemblyLoadContext
    {
        private readonly string _coreDir;
        private readonly AssemblyDependencyResolver _resolver;

        public TestIsolatedCoreAlc(string coreDir) : base("TestIsolatedCore", isCollectible: true)
        {
            _coreDir = coreDir;
            _resolver = new AssemblyDependencyResolver(Path.Combine(coreDir, "RhinoAgent.Core.dll"));
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.Equals(assemblyName.Name, "RhinoAgent.Contracts", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var resolved = _resolver.ResolveAssemblyToPath(assemblyName);
            if (!string.IsNullOrEmpty(resolved) && File.Exists(resolved))
            {
                return LoadFromAssemblyPath(resolved);
            }

            var direct = Path.Combine(_coreDir, assemblyName.Name + ".dll");
            if (File.Exists(direct))
            {
                return LoadFromAssemblyPath(direct);
            }

            return null;
        }
    }

    [Fact]
    public async Task AgentRuntimeImpl_LoadsInIsolatedAlc_AndStartsMcpCleanly()
    {
        var coreDir = Path.GetDirectoryName(typeof(AgentRuntimeImpl).Assembly.Location)!;
        var alc = new TestIsolatedCoreAlc(coreDir);
        try
        {
            var isolatedAsm = alc.LoadFromAssemblyName(new AssemblyName("RhinoAgent.Core"));
            var implType = isolatedAsm.GetType("RhinoAgent.Core.Agent.AgentRuntimeImpl")!;
            var tempCfg = Path.Combine(Path.GetTempPath(), $"ra_alc_{Guid.NewGuid():N}.json");

            var runtime = (IAgentRuntime)Activator.CreateInstance(implType, tempCfg)!;
            try
            {
                await runtime.EnsureStartedAsync(new FakeRhinoBridge());
                Assert.True(runtime.IsMcpRunning);
                Assert.Equal(tempCfg, runtime.ConfigPath);
            }
            finally
            {
                await runtime.DisposeAsync();
                try { if (File.Exists(tempCfg)) File.Delete(tempCfg); } catch { }
            }
        }
        finally
        {
            alc.Unload();
        }
    }
}
