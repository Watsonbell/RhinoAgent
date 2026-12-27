using Rhino;
using Rhino.Commands;

namespace RhinoAgent.Plugin.Commands;

public sealed class RhinoAgentCommand : Command
{
    public override string EnglishName => "RhinoAgent";

    protected override Result RunCommand(RhinoDoc doc, RunMode mode)
    {
        var plugin = RhinoAgentPlugin.Instance;
        if (plugin != null)
        {
            _ = Task.Run(() => plugin.EnsureMcpStartedAsync());
        }

        RhinoAgentPlugin.OpenPanelInRightContainer();
        RhinoApp.WriteLine("[RhinoAgent] Agent panel opened. 配置文件路径: " + (plugin?.Runtime.ConfigPath ?? ""));
        return Result.Success;
    }
}
