namespace RhinoAgent.Core.Bridge;

/// <summary>
/// Viewport capture binary output returned by Rhino.
/// </summary>
public sealed record ViewportCaptureResult(
    bool Success,
    string Message,
    byte[] PngBytes,
    int Width,
    int Height,
    string ViewportName,
    string DisplayMode);

/// <summary>
/// Describes a single parameter port on a Grasshopper component or script node.
/// </summary>
public sealed record GhScriptParamSpec(
    string Name,
    string? TypeHint = null,
    string Access = "item");

/// <summary>
/// Describes one connection edge between Grasshopper parameters.
/// </summary>
public sealed record GhConnectionSpec(
    string SourceId,
    string SourceParam,
    string TargetId,
    string TargetParam,
    bool ClearExisting = false);

/// <summary>
/// Abstraction of all Rhino 8 and Grasshopper operations invoked by MCP tools.
/// Shared in Default ALC across RhinoAgent.Plugin and isolated RhinoAgent.Core ALC.
/// </summary>
public interface IRhinoBridge
{
    Task<string> GetSceneInfoAsync(CancellationToken ct = default);
    Task<string> ListObjectsAsync(string? layerFilter, string? typeFilter, string? nameFilter, int limit = 100, CancellationToken ct = default);
    Task<string> GetSelectionAsync(CancellationToken ct = default);
    Task<string> SelectObjectsAsync(string[]? objectIds, string? layerName, bool clearPrevious = true, CancellationToken ct = default);
    Task<string> ManageLayerAsync(string action, string name, string? colorHex = null, bool? visible = null, bool? locked = null, string? parentLayer = null, CancellationToken ct = default);
    Task<string> CreateCurveAsync(string curveType, string parametersJson, string? layer = null, string? name = null, CancellationToken ct = default);
    Task<string> CreateSolidAsync(string solidType, string parametersJson, string? layer = null, string? name = null, CancellationToken ct = default);
    Task<string> CreateSurfaceAsync(string surfaceType, string parametersJson, string? layer = null, string? name = null, CancellationToken ct = default);
    Task<string> BooleanOperationAsync(string operation, string[] targetIds, string[] toolIds, bool deleteInputs = true, double? tolerance = null, string? layer = null, CancellationToken ct = default);
    Task<string> FilletEdgesAsync(string objectId, double radius, int[]? edgeIndices = null, bool chamfer = false, double? distance2 = null, CancellationToken ct = default);
    Task<string> OffsetGeometryAsync(string objectId, double distance, string mode = "auto", bool solid = true, int[]? removeFaceIndices = null, string? layer = null, CancellationToken ct = default);
    Task<string> TransformObjectsAsync(string[] objectIds, string transformType, string parametersJson, bool copy = false, CancellationToken ct = default);
    Task<string> DeleteObjectsAsync(string[] objectIds, CancellationToken ct = default);

    Task<string> AnalyzeGeometryAsync(string[] objectIds, CancellationToken ct = default);
    Task<string> AnalyzeSurfaceCurvatureAsync(string objectId, int sampleGridU = 10, int sampleGridV = 10, double[]? draftDirection = null, CancellationToken ct = default);
    Task<string> CheckClearanceAndClashAsync(string[] groupAIds, string[] groupBIds, CancellationToken ct = default);

    Task<string> ExecutePythonScriptAsync(string code, string undoName = "Agent Python Script", CancellationToken ct = default);
    Task<string> RunRhinoCommandAsync(string commandScript, bool echo = false, CancellationToken ct = default);
    Task<ViewportCaptureResult> CaptureViewportAsync(string? viewportName = null, string? displayMode = null, int width = 1024, int height = 768, bool zoomExtents = false, string[]? zoomObjectIds = null, CancellationToken ct = default);

    Task<string> GhGetStatusAsync(CancellationToken ct = default);
    Task<string> GhOpenOrNewAsync(string action, string? filePath = null, bool showEditor = true, CancellationToken ct = default);
    Task<string> GhSearchComponentsAsync(string query, int limit = 15, bool includeParams = true, CancellationToken ct = default);
    Task<string> GhGetCanvasSummaryAsync(bool includeOutputPreview = false, CancellationToken ct = default);
    Task<string> GhAddComponentAsync(string nameOrGuid, double x, double y, string? nickname = null, string? sliderInitJson = null, string? panelText = null, CancellationToken ct = default);
    Task<string> GhAddScriptComponentAsync(string language, string code, double x, double y, string? nickname, GhScriptParamSpec[] inputs, GhScriptParamSpec[] outputs, CancellationToken ct = default);
    Task<string> GhConnectManyAsync(GhConnectionSpec[] connections, CancellationToken ct = default);
    Task<string> GhModifyParamsAsync(string updatesJson, CancellationToken ct = default);
    Task<string> GhSolveAndInspectAsync(bool expireAll = false, string[]? inspectIds = null, CancellationToken ct = default);
    Task<string> GhBakeAsync(string[] objectIds, string? targetLayer = null, bool groupResult = false, CancellationToken ct = default);
    Task<string> GhRemoveObjectsAsync(string[] objectIds, CancellationToken ct = default);

    Task<string> FocusObjectsAsync(string[] objectIds, CancellationToken ct = default);
}
