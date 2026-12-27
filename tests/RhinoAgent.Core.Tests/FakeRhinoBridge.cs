using RhinoAgent.Core.Bridge;

namespace RhinoAgent.Core.Tests;

internal sealed class FakeRhinoBridge : IRhinoBridge
{
    public List<(string Method, string Arg)> Calls { get; } = [];
    public byte[] SamplePng { get; } = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];

    public Task<string> GetSceneInfoAsync(CancellationToken ct = default)
    {
        Calls.Add((nameof(GetSceneInfoAsync), ""));
        return Task.FromResult("{\"success\":true,\"units\":\"Millimeters\",\"totalObjects\":2}");
    }

    public Task<string> ListObjectsAsync(string? layerFilter, string? typeFilter, string? nameFilter, int limit = 100, CancellationToken ct = default)
        => Task.FromResult("{\"success\":true,\"count\":0,\"objects\":[]}");

    public Task<string> GetSelectionAsync(CancellationToken ct = default)
        => Task.FromResult("{\"success\":true,\"count\":0,\"objects\":[]}");

    public Task<string> SelectObjectsAsync(string[]? objectIds, string? layerName, bool clearPrevious = true, CancellationToken ct = default)
        => Task.FromResult("{\"success\":true,\"selectedCount\":1}");

    public Task<string> ManageLayerAsync(string action, string name, string? colorHex = null, bool? visible = null, bool? locked = null, string? parentLayer = null, CancellationToken ct = default)
        => Task.FromResult($"{{\"success\":true,\"layer\":\"{name}\"}}");

    public Task<string> CreateCurveAsync(string curveType, string parametersJson, string? layer = null, string? name = null, CancellationToken ct = default)
        => Task.FromResult($"{{\"success\":true,\"id\":\"curve-1\",\"curveType\":\"{curveType}\"}}");

    public Task<string> CreateSolidAsync(string solidType, string parametersJson, string? layer = null, string? name = null, CancellationToken ct = default)
    {
        Calls.Add((nameof(CreateSolidAsync), $"{solidType}:{parametersJson}"));
        return Task.FromResult($"{{\"success\":true,\"solidType\":\"{solidType}\",\"objectIds\":[\"solid-1\"]}}");
    }

    public Task<string> CreateSurfaceAsync(string surfaceType, string parametersJson, string? layer = null, string? name = null, CancellationToken ct = default)
        => Task.FromResult($"{{\"success\":true,\"surfaceType\":\"{surfaceType}\",\"objectIds\":[\"srf-1\"]}}");

    public Task<string> BooleanOperationAsync(string operation, string[] targetIds, string[] toolIds, bool deleteInputs = true, double? tolerance = null, string? layer = null, CancellationToken ct = default)
        => Task.FromResult($"{{\"success\":true,\"operation\":\"{operation}\",\"objectIds\":[\"bool-1\"]}}");

    public Task<string> FilletEdgesAsync(string objectId, double radius, int[]? edgeIndices = null, bool chamfer = false, double? distance2 = null, CancellationToken ct = default)
        => Task.FromResult($"{{\"success\":true,\"radius\":{radius}}}");

    public Task<string> OffsetGeometryAsync(string objectId, double distance, string mode = "auto", bool solid = true, int[]? removeFaceIndices = null, string? layer = null, CancellationToken ct = default)
        => Task.FromResult($"{{\"success\":true,\"mode\":\"{mode}\",\"distance\":{distance}}}");

    public Task<string> TransformObjectsAsync(string[] objectIds, string transformType, string parametersJson, bool copy = false, CancellationToken ct = default)
        => Task.FromResult("{\"success\":true}");

    public Task<string> DeleteObjectsAsync(string[] objectIds, CancellationToken ct = default)
        => Task.FromResult($"{{\"success\":true,\"deletedCount\":{objectIds.Length}}}");

    public Task<string> AnalyzeGeometryAsync(string[] objectIds, CancellationToken ct = default)
        => Task.FromResult("{\"success\":true,\"reports\":[{\"isSolid\":true,\"volume\":12000,\"nakedEdgeCount\":0}]}");

    public Task<string> AnalyzeSurfaceCurvatureAsync(string objectId, int sampleGridU = 10, int sampleGridV = 10, double[]? draftDirection = null, CancellationToken ct = default)
    {
        Calls.Add((nameof(AnalyzeSurfaceCurvatureAsync), objectId));
        return Task.FromResult("{\"success\":true,\"minCurvatureRadius\":4.5,\"draftAnalysis\":{\"minDraftAngleDeg\":2.1,\"undercutPercent\":0}}");
    }

    public Task<string> CheckClearanceAndClashAsync(string[] groupAIds, string[] groupBIds, CancellationToken ct = default)
        => Task.FromResult("{\"success\":true,\"hasClash\":false,\"estimatedMinClearance\":1.25}");

    public Task<string> ExecutePythonScriptAsync(string code, string undoName = "Agent Python Script", CancellationToken ct = default)
        => Task.FromResult("{\"success\":true,\"output\":\"done\"}");

    public Task<string> RunRhinoCommandAsync(string commandScript, bool echo = false, CancellationToken ct = default)
        => Task.FromResult("{\"success\":true}");

    public Task<ViewportCaptureResult> CaptureViewportAsync(string? viewportName = null, string? displayMode = null, int width = 1024, int height = 768, bool zoomExtents = false, string[]? zoomObjectIds = null, CancellationToken ct = default)
    {
        Calls.Add((nameof(CaptureViewportAsync), viewportName ?? "Perspective"));
        return Task.FromResult(new ViewportCaptureResult(true, "Captured", SamplePng, width, height, viewportName ?? "Perspective", displayMode ?? "Shaded"));
    }

    public Task<string> GhGetStatusAsync(CancellationToken ct = default)
        => Task.FromResult("{\"success\":true,\"editorLoaded\":true,\"hasActiveDocument\":true}");

    public Task<string> GhOpenOrNewAsync(string action, string? filePath = null, bool showEditor = true, CancellationToken ct = default)
        => Task.FromResult("{\"success\":true}");

    public Task<string> GhSearchComponentsAsync(string query, int limit = 15, bool includeParams = true, CancellationToken ct = default)
    {
        Calls.Add((nameof(GhSearchComponentsAsync), query));
        return Task.FromResult($"{{\"success\":true,\"query\":\"{query}\",\"components\":[{{\"name\":\"{query}\",\"guid\":\"00000000-0000-0000-0000-000000000001\"}}]}}");
    }

    public Task<string> GhGetCanvasSummaryAsync(bool includeOutputPreview = false, CancellationToken ct = default)
        => Task.FromResult("{\"success\":true,\"objectCount\":1,\"nodes\":[]}");

    public Task<string> GhAddComponentAsync(string nameOrGuid, double x, double y, string? nickname = null, string? sliderInitJson = null, string? panelText = null, CancellationToken ct = default)
        => Task.FromResult($"{{\"success\":true,\"id\":\"gh-comp-1\",\"name\":\"{nameOrGuid}\"}}");

    public Task<string> GhAddScriptComponentAsync(string language, string code, double x, double y, string? nickname, GhScriptParamSpec[] inputs, GhScriptParamSpec[] outputs, CancellationToken ct = default)
        => Task.FromResult($"{{\"success\":true,\"id\":\"gh-script-1\",\"language\":\"{language}\"}}");

    public Task<string> GhConnectManyAsync(GhConnectionSpec[] connections, CancellationToken ct = default)
    {
        Calls.Add((nameof(GhConnectManyAsync), connections.Length.ToString()));
        return Task.FromResult($"{{\"success\":true,\"connected\":{connections.Length}}}");
    }

    public Task<string> GhModifyParamsAsync(string updatesJson, CancellationToken ct = default)
        => Task.FromResult("{\"success\":true,\"updatedCount\":1}");

    public Task<string> GhSolveAndInspectAsync(bool expireAll = false, string[]? inspectIds = null, CancellationToken ct = default)
        => Task.FromResult("{\"success\":true,\"errorCount\":0,\"warningCount\":0}");

    public Task<string> GhBakeAsync(string[] objectIds, string? targetLayer = null, bool groupResult = false, CancellationToken ct = default)
        => Task.FromResult("{\"success\":true,\"bakedCount\":1,\"rhinoObjectIds\":[\"baked-1\"]}");

    public Task<string> GhRemoveObjectsAsync(string[] objectIds, CancellationToken ct = default)
        => Task.FromResult($"{{\"success\":true,\"removedCount\":{objectIds.Length}}}");

    public Task<string> FocusObjectsAsync(string[] objectIds, CancellationToken ct = default)
        => Task.FromResult($"{{\"success\":true,\"selected\":{objectIds.Length},\"zoomed\":true}}");
}
