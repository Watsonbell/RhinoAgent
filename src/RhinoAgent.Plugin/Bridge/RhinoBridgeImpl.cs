using System.Text.Json;
using RhinoAgent.Core.Bridge;

namespace RhinoAgent.Plugin.Bridge;

/// <summary>
/// Unified IRhinoBridge implementation delegating to Rhino modeling, geometric/structural analysis,
/// and Grasshopper parametric services.
/// </summary>
public sealed class RhinoBridgeImpl : IRhinoBridge
{
    private readonly RhinoModelingService _modeling = new();
    private readonly RhinoAnalysisService _analysis = new();
    private readonly GrasshopperService _grasshopper = new();

    public Task<string> GetSceneInfoAsync(CancellationToken ct = default)
        => _modeling.GetSceneInfoAsync(ct);

    public Task<string> ListObjectsAsync(string? layerFilter, string? typeFilter, string? nameFilter, int limit = 100, CancellationToken ct = default)
        => _modeling.ListObjectsAsync(layerFilter, typeFilter, nameFilter, limit, ct);

    public Task<string> GetSelectionAsync(CancellationToken ct = default)
        => _modeling.GetSelectionAsync(ct);

    public Task<string> SelectObjectsAsync(string[]? objectIds, string? layerName, bool clearPrevious = true, CancellationToken ct = default)
        => _modeling.SelectObjectsAsync(objectIds, layerName, clearPrevious, ct);

    public Task<string> ManageLayerAsync(string action, string name, string? colorHex = null, bool? visible = null, bool? locked = null, string? parentLayer = null, CancellationToken ct = default)
        => _modeling.ManageLayerAsync(action, name, colorHex, visible, locked, parentLayer, ct);

    public Task<string> CreateCurveAsync(string curveType, string parametersJson, string? layer = null, string? name = null, CancellationToken ct = default)
        => _modeling.CreateCurveAsync(curveType, parametersJson, layer, name, ct);

    public Task<string> CreateSolidAsync(string solidType, string parametersJson, string? layer = null, string? name = null, CancellationToken ct = default)
        => _modeling.CreateSolidAsync(solidType, parametersJson, layer, name, ct);

    public Task<string> CreateSurfaceAsync(string surfaceType, string parametersJson, string? layer = null, string? name = null, CancellationToken ct = default)
        => _modeling.CreateSurfaceAsync(surfaceType, parametersJson, layer, name, ct);

    public Task<string> BooleanOperationAsync(string operation, string[] targetIds, string[] toolIds, bool deleteInputs = true, double? tolerance = null, string? layer = null, CancellationToken ct = default)
        => _modeling.BooleanOperationAsync(operation, targetIds, toolIds, deleteInputs, tolerance, layer, ct);

    public Task<string> FilletEdgesAsync(string objectId, double radius, int[]? edgeIndices = null, bool chamfer = false, double? distance2 = null, CancellationToken ct = default)
        => _modeling.FilletEdgesAsync(objectId, radius, edgeIndices, chamfer, distance2, ct);

    public Task<string> OffsetGeometryAsync(string objectId, double distance, string mode = "auto", bool solid = true, int[]? removeFaceIndices = null, string? layer = null, CancellationToken ct = default)
        => _modeling.OffsetGeometryAsync(objectId, distance, mode, solid, removeFaceIndices, layer, ct);

    public Task<string> TransformObjectsAsync(string[] objectIds, string transformType, string parametersJson, bool copy = false, CancellationToken ct = default)
        => _modeling.TransformObjectsAsync(objectIds, transformType, parametersJson, copy, ct);

    public Task<string> DeleteObjectsAsync(string[] objectIds, CancellationToken ct = default)
        => _modeling.DeleteObjectsAsync(objectIds, ct);

    public Task<string> AnalyzeGeometryAsync(string[] objectIds, CancellationToken ct = default)
        => _analysis.AnalyzeGeometryAsync(objectIds, ct);

    public Task<string> AnalyzeSurfaceCurvatureAsync(string objectId, int sampleGridU = 10, int sampleGridV = 10, double[]? draftDirection = null, CancellationToken ct = default)
        => _analysis.AnalyzeSurfaceCurvatureAsync(objectId, sampleGridU, sampleGridV, draftDirection, ct);

    public Task<string> CheckClearanceAndClashAsync(string[] groupAIds, string[] groupBIds, CancellationToken ct = default)
        => _analysis.CheckClearanceAndClashAsync(groupAIds, groupBIds, ct);

    public Task<string> ExecutePythonScriptAsync(string code, string undoName = "Agent Python Script", CancellationToken ct = default)
    {
        WorkspaceGuard.CheckAndThrow("rhino_execute_python", JsonSerializer.Serialize(new { code }));
        return _modeling.ExecutePythonScriptAsync(code, undoName, ct);
    }

    public Task<string> RunRhinoCommandAsync(string commandScript, bool echo = false, CancellationToken ct = default)
    {
        WorkspaceGuard.CheckAndThrow("rhino_run_command", JsonSerializer.Serialize(new { commandScript }));
        return _modeling.RunRhinoCommandAsync(commandScript, echo, ct);
    }

    public Task<ViewportCaptureResult> CaptureViewportAsync(string? viewportName = null, string? displayMode = null, int width = 1024, int height = 768, bool zoomExtents = false, string[]? zoomObjectIds = null, CancellationToken ct = default)
        => _modeling.CaptureViewportAsync(viewportName, displayMode, width, height, zoomExtents, zoomObjectIds, ct);

    public Task<string> GhGetStatusAsync(CancellationToken ct = default)
        => _grasshopper.GetStatusAsync(ct);

    public Task<string> GhOpenOrNewAsync(string action, string? filePath = null, bool showEditor = true, CancellationToken ct = default)
    {
        WorkspaceGuard.CheckAndThrow("gh_open_or_new", JsonSerializer.Serialize(new { action, filePath }));
        return _grasshopper.OpenOrNewAsync(action, filePath, showEditor, ct);
    }

    public Task<string> GhSearchComponentsAsync(string query, int limit = 15, bool includeParams = true, CancellationToken ct = default)
        => _grasshopper.SearchComponentsAsync(query, limit, includeParams, ct);

    public Task<string> GhGetCanvasSummaryAsync(bool includeOutputPreview = false, CancellationToken ct = default)
        => _grasshopper.GetCanvasSummaryAsync(includeOutputPreview, ct);

    public Task<string> GhAddComponentAsync(string nameOrGuid, double x, double y, string? nickname = null, string? sliderInitJson = null, string? panelText = null, CancellationToken ct = default)
        => _grasshopper.AddComponentAsync(nameOrGuid, x, y, nickname, sliderInitJson, panelText, ct);

    public Task<string> GhAddScriptComponentAsync(string language, string code, double x, double y, string? nickname, GhScriptParamSpec[] inputs, GhScriptParamSpec[] outputs, CancellationToken ct = default)
        => _grasshopper.AddScriptComponentAsync(language, code, x, y, nickname, inputs, outputs, ct);

    public Task<string> GhConnectManyAsync(GhConnectionSpec[] connections, CancellationToken ct = default)
        => _grasshopper.ConnectManyAsync(connections, ct);

    public Task<string> GhModifyParamsAsync(string updatesJson, CancellationToken ct = default)
        => _grasshopper.ModifyParamsAsync(updatesJson, ct);

    public Task<string> GhSolveAndInspectAsync(bool expireAll = false, string[]? inspectIds = null, CancellationToken ct = default)
        => _grasshopper.SolveAndInspectAsync(expireAll, inspectIds, ct);

    public Task<string> GhBakeAsync(string[] objectIds, string? targetLayer = null, bool groupResult = false, CancellationToken ct = default)
        => _grasshopper.BakeAsync(objectIds, targetLayer, groupResult, ct);

    public Task<string> GhRemoveObjectsAsync(string[] objectIds, CancellationToken ct = default)
        => _grasshopper.RemoveObjectsAsync(objectIds, ct);

    public Task<string> FocusObjectsAsync(string[] objectIds, CancellationToken ct = default)
        => _modeling.FocusObjectsAsync(objectIds, ct);
}
