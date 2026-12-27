using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using RhinoAgent.Core.Agent;
using RhinoAgent.Core.Bridge;

namespace RhinoAgent.Core.Mcp;

/// <summary>
/// Coordinates human-in-the-loop tool execution approvals and live UI telemetry
/// across Microsoft Agent Framework tool invocations.
/// </summary>
public sealed class ToolExecutionBroker
{
    private static readonly HashSet<string> DestructiveToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "rhino_delete_objects",
        "rhino_boolean_operation",
        "gh_remove_objects",
        "rhino_execute_python"
    };

    private readonly ConcurrentDictionary<string, TaskCompletionSource<(bool Approved, string? Reason)>> _pendingApprovals = new();

    public Action<AgentUiEvent>? EventSink { get; set; }

    /// <summary>
    /// "全部审批" switch. When false, only out-of-project operations ask for approval;
    /// in-project operations (including destructive ones) execute automatically.
    /// </summary>
    public bool ApproveAllOperations { get; set; } = false;

    public bool RequiresApproval(string toolName)
        => ApproveAllOperations && DestructiveToolNames.Contains(toolName);

    public static bool IsHighImpact(string toolName)
        => DestructiveToolNames.Contains(toolName);

    /// <summary>
    /// Only operations referencing paths outside the configured project folder require approval.
    /// </summary>
    public string? CheckWorkspaceApprovalReason(string toolName, string argsJson)
    {
        var projectFolder = WorkspaceGuard.ProjectFolder;
        if (string.IsNullOrEmpty(projectFolder)) return null;

        var outsidePaths = WorkspaceGuard.FindOutsidePaths(toolName, argsJson);
        return outsidePaths.Count > 0
            ? $"项目边界审批：{toolName} 尝试访问项目文件夹以外的文件（{string.Join(", ", outsidePaths)}）。项目文件夹：{projectFolder}"
            : null;
    }

    public Task<(bool Approved, string? Reason)> RequestApprovalAsync(
        string approvalId,
        string agentAuthor,
        string toolName,
        string argsJson,
        CancellationToken ct,
        string? approvalReason = null)
    {
        var tcs = new TaskCompletionSource<(bool Approved, string? Reason)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingApprovals[approvalId] = tcs;

        ct.Register(() =>
        {
            if (_pendingApprovals.TryRemove(approvalId, out var removed))
            {
                removed.TrySetCanceled(ct);
            }
        });

        EventSink?.Invoke(new AgentUiEvent(
            AgentEventKind.ApprovalRequested,
            Text: approvalReason ?? $"高影响操作确认：{toolName}",
            ToolName: toolName,
            ToolCallId: approvalId,
            ToolArgsJson: argsJson,
            AgentAuthor: agentAuthor,
            ApprovalRequestId: approvalId,
            ApprovalReason: approvalReason));

        return tcs.Task;
    }

    public void ResolveApproval(string approvalId, bool approved, string? reason = null)
    {
        if (_pendingApprovals.TryRemove(approvalId, out var tcs))
        {
            tcs.TrySetResult((approved, reason));
        }
    }

    public void CancelAllPending()
    {
        foreach (var kv in _pendingApprovals)
        {
            if (_pendingApprovals.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetCanceled();
            }
        }
    }
}

/// <summary>
/// Wraps an MCP McpClientTool as a Microsoft.Extensions.AI DelegatingAIFunction
/// adding human-in-the-loop confirmation, live duration metrics, and viewport image telemetry.
/// </summary>
public sealed class MonitoredMcpTool : DelegatingAIFunction
{
    private readonly ToolExecutionBroker _broker;
    private readonly string _agentAuthor;

    public MonitoredMcpTool(McpClientTool inner, ToolExecutionBroker broker, string agentAuthor)
        : base(inner)
    {
        _broker = broker;
        _agentAuthor = agentAuthor;
    }

    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var callId = Guid.NewGuid().ToString("N")[..10];
        var argsJson = arguments.Count > 0 ? JsonSerializer.Serialize(arguments) : "{}";

        var workspaceReason = _broker.CheckWorkspaceApprovalReason(Name, argsJson);
        var needsDestructiveApproval = _broker.RequiresApproval(Name);
        if (needsDestructiveApproval || workspaceReason != null)
        {
            var reasonText = workspaceReason ??
                (needsDestructiveApproval ? BuildHighImpactReason(Name, argsJson) : null);
            var (approved, reason) = await _broker
                .RequestApprovalAsync(callId, _agentAuthor, Name, argsJson, cancellationToken, reasonText)
                .ConfigureAwait(false);

            if (approved && workspaceReason != null)
            {
                WorkspaceGuard.GrantNextOutsideAccess(Name);
            }

            if (!approved)
            {
                var deniedText = string.IsNullOrWhiteSpace(reason)
                    ? $"User declined execution of '{Name}'. Adjust your plan or ask the user."
                    : $"User declined execution of '{Name}': {reason}";
                _broker.EventSink?.Invoke(new AgentUiEvent(
                    AgentEventKind.ToolFinished,
                    ToolName: Name,
                    ToolCallId: callId,
                    ToolArgsJson: argsJson,
                    ToolResult: deniedText,
                    IsError: true,
                    DurationMs: 0,
                    AgentAuthor: _agentAuthor));
                return new AIContent[] { new TextContent(deniedText) };
            }
        }

        _broker.EventSink?.Invoke(new AgentUiEvent(
            AgentEventKind.ToolStarted,
            ToolName: Name,
            ToolCallId: callId,
            ToolArgsJson: argsJson,
            AgentAuthor: _agentAuthor));

        var sw = Stopwatch.StartNew();
        try
        {
            var result = await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
            sw.Stop();

            var (summaryText, isError) = InspectResultAndEmitImages(result, callId);
            _broker.EventSink?.Invoke(new AgentUiEvent(
                AgentEventKind.ToolFinished,
                ToolName: Name,
                ToolCallId: callId,
                ToolResult: summaryText,
                IsError: isError,
                DurationMs: sw.ElapsedMilliseconds,
                AgentAuthor: _agentAuthor));

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            var errMsg = $"Tool error: {ex.Message}";
            _broker.EventSink?.Invoke(new AgentUiEvent(
                AgentEventKind.ToolFinished,
                ToolName: Name,
                ToolCallId: callId,
                ToolResult: errMsg,
                IsError: true,
                DurationMs: sw.ElapsedMilliseconds,
                AgentAuthor: _agentAuthor));
            return new AIContent[] { new ErrorContent(errMsg) };
        }
    }

    private static string BuildHighImpactReason(string toolName, string argsJson)
    {
        var preview = argsJson.Length > 600 ? argsJson[..600] + "…" : argsJson;
        return $"高影响操作确认：{toolName}\n影响：将修改 Rhino 模型或项目文件\n参数：{preview}";
    }

    private (string Summary, bool IsError) InspectResultAndEmitImages(object? result, string callId)
    {
        if (result == null) return ("OK", false);
        if (result is string s) return (s, false);

        if (result is IEnumerable<AIContent> contents)
        {
            var texts = new List<string>();
            var hasError = false;
            foreach (var c in contents)
            {
                if (c is TextContent tc && !string.IsNullOrEmpty(tc.Text))
                {
                    texts.Add(tc.Text);
                }
                else if (c is ErrorContent ec && !string.IsNullOrEmpty(ec.Message))
                {
                    hasError = true;
                    texts.Add(ec.Message);
                }
                else if (c is DataContent dc && !dc.Data.IsEmpty)
                {
                    _broker.EventSink?.Invoke(new AgentUiEvent(
                        AgentEventKind.ImageCaptured,
                        Text: Name,
                        ToolName: Name,
                        ToolCallId: callId,
                        ImagePngBytes: dc.Data.ToArray(),
                        AgentAuthor: _agentAuthor));
                }
            }
            return (texts.Count > 0 ? string.Join("\n", texts) : "OK", hasError);
        }

        return (JsonSerializer.Serialize(result), false);
    }
}

/// <summary>
/// Categorizes MCP tools into role-specific subsets for Microsoft Agent Framework specialists.
/// </summary>
public static class MafToolSets
{
    private static readonly HashSet<string> CoordinatorSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "rhino_get_scene_info",
        "rhino_list_objects",
        "rhino_get_selection",
        "gh_get_status",
        "gh_get_canvas_summary",
        "rhino_capture_viewport",
        "rhino_search_api_docs"
    };

    private static readonly HashSet<string> DesignerSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "rhino_get_scene_info",
        "rhino_list_objects",
        "rhino_get_selection",
        "rhino_select_objects",
        "rhino_manage_layer",
        "rhino_create_curve",
        "rhino_create_solid",
        "rhino_create_surface",
        "rhino_boolean_operation",
        "rhino_fillet_edges",
        "rhino_offset_geometry",
        "rhino_transform_objects",
        "rhino_delete_objects",
        "rhino_execute_python",
        "rhino_run_command",
        "rhino_capture_viewport",
        "rhino_search_api_docs",
        "rhino_focus_objects"
    };

    private static readonly HashSet<string> GrasshopperSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "rhino_get_scene_info",
        "rhino_manage_layer",
        "gh_get_status",
        "gh_open_or_new",
        "gh_search_components",
        "gh_get_canvas_summary",
        "gh_add_component",
        "gh_add_script_component",
        "gh_connect_many",
        "gh_modify_params",
        "gh_solve_and_inspect",
        "gh_bake",
        "gh_remove_objects",
        "rhino_capture_viewport",
        "rhino_search_api_docs"
    };

    private static readonly HashSet<string> AnalystSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "rhino_get_scene_info",
        "rhino_list_objects",
        "rhino_get_selection",
        "rhino_select_objects",
        "rhino_analyze_geometry",
        "rhino_analyze_curvature",
        "rhino_check_clearance_and_clash",
        "gh_get_canvas_summary",
        "gh_solve_and_inspect",
        "rhino_capture_viewport",
        "rhino_focus_objects"
    };

    public static IList<AITool> WrapAll(IList<McpClientTool> mcpTools, ToolExecutionBroker broker, string author)
        => mcpTools.Select(t => (AITool)new MonitoredMcpTool(t, broker, author)).ToList();

    public static IList<AITool> ForCoordinator(IList<McpClientTool> mcpTools, ToolExecutionBroker broker)
        => Filter(mcpTools, CoordinatorSet, broker, "总控规划");

    public static IList<AITool> ForDesigner(IList<McpClientTool> mcpTools, ToolExecutionBroker broker)
        => Filter(mcpTools, DesignerSet, broker, "工业造型");

    public static IList<AITool> ForGrasshopper(IList<McpClientTool> mcpTools, ToolExecutionBroker broker)
        => Filter(mcpTools, GrasshopperSet, broker, "GH参数化");

    public static IList<AITool> ForAnalyst(IList<McpClientTool> mcpTools, ToolExecutionBroker broker)
        => Filter(mcpTools, AnalystSet, broker, "结构/几何质检");

    private static IList<AITool> Filter(
        IList<McpClientTool> mcpTools, HashSet<string> allowed, ToolExecutionBroker broker, string author)
        => mcpTools
            .Where(t => allowed.Contains(t.Name))
            .Select(t => (AITool)new MonitoredMcpTool(t, broker, author))
            .ToList();
}
