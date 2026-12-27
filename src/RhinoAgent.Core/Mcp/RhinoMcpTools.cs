using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RhinoAgent.Core.Agent;
using RhinoAgent.Core.Bridge;

namespace RhinoAgent.Core.Mcp;

/// <summary>
/// MCP Tool and Resource definitions exposing Rhino 8 industrial design modeling,
/// structural/geometric analysis, viewport vision, and Grasshopper parametric design.
/// </summary>
[McpServerToolType]
[McpServerResourceType]
public sealed class RhinoMcpTools
{
    private readonly IRhinoBridge _bridge;
    private readonly RhinoApiDocIndex _apiDocs;

    public RhinoMcpTools(IRhinoBridge bridge, RhinoApiDocIndex? apiDocs = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _apiDocs = apiDocs ?? RhinoApiDocIndex.Instance;
    }

    // ==================== MCP Resources ====================

    [McpServerResource(UriTemplate = "rhino://scene/summary", Name = "rhino_scene_summary", MimeType = "application/json")]
    [Description("Current Rhino 8 document units, tolerances, layers, and object counts.")]
    public Task<string> ReadSceneSummaryResource(CancellationToken ct)
        => _bridge.GetSceneInfoAsync(ct);

    [McpServerResource(UriTemplate = "rhino://grasshopper/canvas", Name = "gh_canvas_summary", MimeType = "application/json")]
    [Description("Summary of the active Grasshopper document components, connections, and runtime diagnostics.")]
    public Task<string> ReadGrasshopperCanvasResource(CancellationToken ct)
        => _bridge.GhGetCanvasSummaryAsync(includeOutputPreview: false, ct);

    // ==================== Scene & Layer Tools ====================

    [McpServerTool(Name = "rhino_get_scene_info", ReadOnly = true)]
    [Description("Get active Rhino 8 document metadata: file path, units, absolute/angle tolerances, layers, object type counts, and viewports.")]
    public Task<string> GetSceneInfo(CancellationToken ct)
        => _bridge.GetSceneInfoAsync(ct);

    [McpServerTool(Name = "rhino_list_objects", ReadOnly = true)]
    [Description("List Rhino scene objects with optional layer, geometry type (Brep/Curve/Extrusion/Mesh/SubD/Point), or name filters.")]
    public Task<string> ListObjects(
        [Description("Optional exact or partial layer name filter.")] string? layerFilter = null,
        [Description("Optional geometry type filter: Brep, Curve, Extrusion, Mesh, SubD, Point, Surface.")] string? typeFilter = null,
        [Description("Optional object name substring filter.")] string? nameFilter = null,
        [Description("Max number of objects to return (default 100).")] int limit = 100,
        CancellationToken ct = default)
        => _bridge.ListObjectsAsync(layerFilter, typeFilter, nameFilter, limit, ct);

    [McpServerTool(Name = "rhino_get_selection", ReadOnly = true)]
    [Description("Get detailed info (ID, name, layer, type, bounding box) of currently selected objects in Rhino.")]
    public Task<string> GetSelection(CancellationToken ct)
        => _bridge.GetSelectionAsync(ct);

    [McpServerTool(Name = "rhino_select_objects")]
    [Description("Select objects in Rhino by GUID array or layer name.")]
    public Task<string> SelectObjects(
        [Description("Array of object GUID strings to select.")] string[]? objectIds = null,
        [Description("Optional layer name to select all objects on that layer.")] string? layerName = null,
        [Description("Clear previous selection before selecting (default true).")] bool clearPrevious = true,
        CancellationToken ct = default)
        => _bridge.SelectObjectsAsync(objectIds, layerName, clearPrevious, ct);

    [McpServerTool(Name = "rhino_manage_layer")]
    [Description("Create, update, delete, or set active Rhino layer. action: create|set_current|update|delete.")]
    public Task<string> ManageLayer(
        [Description("Action: create, set_current, update, delete.")] string action,
        [Description("Layer name or full path (e.g. 'Shell::Outer').")] string name,
        [Description("Optional hex color such as '#FF5500'.")] string? colorHex = null,
        [Description("Optional visibility flag.")] bool? visible = null,
        [Description("Optional lock flag.")] bool? locked = null,
        [Description("Optional parent layer name when creating nested layers.")] string? parentLayer = null,
        CancellationToken ct = default)
        => _bridge.ManageLayerAsync(action, name, colorHex, visible, locked, parentLayer, ct);

    // ==================== Industrial Design Modeling Tools ====================

    [McpServerTool(Name = "rhino_create_curve")]
    [Description("Create precision curves in Rhino. curveType: Line|Polyline|Circle|Arc|Rectangle|Ellipse|InterpCurve|ControlPointCurve|Helix. parametersJson examples: Line {\"start\":[0,0,0],\"end\":[50,0,0]}; Circle {\"center\":[0,0,0],\"normal\":[0,0,1],\"radius\":20}; Arc {\"center\":[0,0,0],\"radius\":20,\"angleDeg\":90}; Rectangle {\"origin\":[0,0,0],\"width\":100,\"height\":60,\"cornerRadius\":8}; InterpCurve {\"points\":[[0,0,0],[20,15,0],[50,10,0]],\"closed\":false,\"degree\":3}; Helix {\"axisStart\":[0,0,0],\"axisEnd\":[0,0,50],\"radius\":15,\"turns\":3}.")]
    public Task<string> CreateCurve(
        [Description("Curve type: Line, Polyline, Circle, Arc, Rectangle, Ellipse, InterpCurve, ControlPointCurve, Helix.")] string curveType,
        [Description("JSON object with curve parameters in current document units.")] string parametersJson,
        [Description("Optional target layer name.")] string? layer = null,
        [Description("Optional object name.")] string? name = null,
        CancellationToken ct = default)
        => _bridge.CreateCurveAsync(curveType, parametersJson, layer, name, ct);

    [McpServerTool(Name = "rhino_create_solid")]
    [Description("Create 3D solids/extrusions/pipes. solidType: Box|Cylinder|Cone|Sphere|Torus|ExtrudeCurve|Pipe. parametersJson examples: Box {\"origin\":[0,0,0],\"xSize\":80,\"ySize\":50,\"zSize\":30,\"centered\":true}; Cylinder {\"base\":[0,0,0],\"axis\":[0,0,1],\"radius\":15,\"height\":40}; Sphere {\"center\":[0,0,0],\"radius\":25}; Torus {\"center\":[0,0,0],\"majorRadius\":30,\"minorRadius\":6}; ExtrudeCurve {\"curveId\":\"<guid>\",\"height\":25,\"cap\":true,\"direction\":[0,0,1]}; Pipe {\"curveId\":\"<guid>\",\"radius\":3,\"cap\":true}.")]
    public Task<string> CreateSolid(
        [Description("Solid type: Box, Cylinder, Cone, Sphere, Torus, ExtrudeCurve, Pipe.")] string solidType,
        [Description("JSON object with solid parameters.")] string parametersJson,
        [Description("Optional target layer name.")] string? layer = null,
        [Description("Optional object name.")] string? name = null,
        CancellationToken ct = default)
        => _bridge.CreateSolidAsync(solidType, parametersJson, layer, name, ct);

    [McpServerTool(Name = "rhino_create_surface")]
    [Description("Create industrial NURBS surfaces/breps. surfaceType: Loft|Sweep1|Sweep2|Revolve|PlanarSrf|CapPlanarHoles. parametersJson examples: Loft {\"curveIds\":[\"g1\",\"g2\"],\"loftType\":\"Normal\",\"closed\":false}; Sweep1 {\"railId\":\"g1\",\"shapeIds\":[\"g2\"],\"closed\":false}; Sweep2 {\"rail1Id\":\"g1\",\"rail2Id\":\"g2\",\"shapeIds\":[\"g3\"]}; Revolve {\"profileId\":\"g1\",\"axisStart\":[0,0,0],\"axisEnd\":[0,0,1],\"angleDeg\":360,\"cap\":true}; PlanarSrf {\"curveIds\":[\"g1\"]}; CapPlanarHoles {\"objectId\":\"g1\"}.")]
    public Task<string> CreateSurface(
        [Description("Surface operation: Loft, Sweep1, Sweep2, Revolve, PlanarSrf, CapPlanarHoles.")] string surfaceType,
        [Description("JSON parameters referencing existing curve/brep GUIDs.")] string parametersJson,
        [Description("Optional target layer name.")] string? layer = null,
        [Description("Optional object name.")] string? name = null,
        CancellationToken ct = default)
        => _bridge.CreateSurfaceAsync(surfaceType, parametersJson, layer, name, ct);

    [McpServerTool(Name = "rhino_boolean_operation")]
    [Description("Perform solid boolean Union, Difference, or Intersection on Breps/Extrusions.")]
    public Task<string> BooleanOperation(
        [Description("Operation: Union, Difference, or Intersection.")] string operation,
        [Description("Target solid GUID(s). For Union/Intersection all solids are combined; for Difference these are kept and cut by toolIds.")] string[] targetIds,
        [Description("Tool/cutter solid GUID(s) for Difference or secondary set for Union/Intersection.")] string[] toolIds,
        [Description("Delete original input objects if boolean succeeds (default true).")] bool deleteInputs = true,
        [Description("Optional tolerance override.")] double? tolerance = null,
        [Description("Optional output layer name.")] string? layer = null,
        CancellationToken ct = default)
        => _bridge.BooleanOperationAsync(operation, targetIds, toolIds, deleteInputs, tolerance, layer, ct);

    [McpServerTool(Name = "rhino_fillet_edges")]
    [Description("Fillet or chamfer edges of a Brep/Extrusion solid (essential for industrial design transitions).")]
    public Task<string> FilletEdges(
        [Description("Target Brep or Extrusion GUID.")] string objectId,
        [Description("Fillet radius or chamfer distance.")] double radius,
        [Description("Optional specific Brep edge indices; null fillets all edges.")] int[]? edgeIndices = null,
        [Description("True to chamfer instead of rolling-ball fillet (default false).")] bool chamfer = false,
        [Description("Optional second distance for asymmetric chamfer.")] double? distance2 = null,
        CancellationToken ct = default)
        => _bridge.FilletEdgesAsync(objectId, radius, edgeIndices, chamfer, distance2, ct);

    [McpServerTool(Name = "rhino_offset_geometry")]
    [Description("Offset a curve, offset a surface/brep, or hollow/shell a closed Brep with wall thickness.")]
    public Task<string> OffsetGeometry(
        [Description("Target curve, surface, or Brep GUID.")] string objectId,
        [Description("Signed offset distance (positive = outward/normal, negative = inward).")] double distance,
        [Description("Mode: auto, curve, brep, or shell.")] string mode = "auto",
        [Description("Create closed solid when offsetting surface/brep (default true).")] bool solid = true,
        [Description("Optional Brep face indices to remove when mode='shell' (open-top enclosure).")] int[]? removeFaceIndices = null,
        [Description("Optional output layer.")] string? layer = null,
        CancellationToken ct = default)
        => _bridge.OffsetGeometryAsync(objectId, distance, mode, solid, removeFaceIndices, layer, ct);

    [McpServerTool(Name = "rhino_transform_objects")]
    [Description("Transform objects (Translate, Rotate, Scale, Mirror, LinearArray, PolarArray). parametersJson examples: Translate {\"delta\":[10,0,0]}; Rotate {\"origin\":[0,0,0],\"axis\":[0,0,1],\"angleDeg\":45}; Scale {\"origin\":[0,0,0],\"factor\":1.5}; Mirror {\"point\":[0,0,0],\"normal\":[1,0,0]}; LinearArray {\"step\":[20,0,0],\"count\":5}; PolarArray {\"center\":[0,0,0],\"axis\":[0,0,1],\"count\":6,\"totalAngleDeg\":360}.")]
    public Task<string> TransformObjects(
        [Description("GUIDs of objects to transform.")] string[] objectIds,
        [Description("Transform type: Translate, Rotate, Scale, Mirror, LinearArray, PolarArray.")] string transformType,
        [Description("JSON transform parameters.")] string parametersJson,
        [Description("Copy objects instead of moving originals (default false).")] bool copy = false,
        CancellationToken ct = default)
        => _bridge.TransformObjectsAsync(objectIds, transformType, parametersJson, copy, ct);

    [McpServerTool(Name = "rhino_delete_objects", Destructive = true)]
    [Description("Delete objects from the Rhino document by GUID.")]
    public Task<string> DeleteObjects(
        [Description("GUIDs of objects to delete.")] string[] objectIds,
        CancellationToken ct = default)
        => _bridge.DeleteObjectsAsync(objectIds, ct);

    // ==================== Structural & Geometric Analysis Tools ====================

    [McpServerTool(Name = "rhino_analyze_geometry", ReadOnly = true)]
    [Description("Compute engineering & structural properties: volume, surface area, centroid, principal moments of inertia, bounding box dimensions, watertight/solid status, naked edges, and non-manifold edges.")]
    public Task<string> AnalyzeGeometry(
        [Description("Object GUIDs to analyze (if empty, analyzes current selection).")] string[] objectIds,
        CancellationToken ct = default)
        => _bridge.AnalyzeGeometryAsync(objectIds, ct);

    [McpServerTool(Name = "rhino_analyze_curvature", ReadOnly = true)]
    [Description("Sample surface/Brep UV grid for Gaussian curvature, mean curvature, minimum curvature radius (fillet/tooling feasibility), and optional mold draft angles against a pull vector.")]
    public Task<string> AnalyzeSurfaceCurvature(
        [Description("Target Surface, Brep, or Extrusion GUID.")] string objectId,
        [Description("U sample divisions per face (default 10).")] int sampleGridU = 10,
        [Description("V sample divisions per face (default 10).")] int sampleGridV = 10,
        [Description("Optional pull/demold direction vector [dx,dy,dz] (e.g. [0,0,1]) to compute draft angles and undercut ratio.")] double[]? draftDirection = null,
        CancellationToken ct = default)
        => _bridge.AnalyzeSurfaceCurvatureAsync(objectId, sampleGridU, sampleGridV, draftDirection, ct);

    [McpServerTool(Name = "rhino_check_clearance_and_clash", ReadOnly = true)]
    [Description("Check interference/clash and minimum clearance distance between two groups of objects.")]
    public Task<string> CheckClearanceAndClash(
        [Description("First group of object GUIDs.")] string[] groupAIds,
        [Description("Second group of object GUIDs.")] string[] groupBIds,
        CancellationToken ct = default)
        => _bridge.CheckClearanceAndClashAsync(groupAIds, groupBIds, ct);

    // ==================== Scripting & Multimodal Viewport Vision ====================

    [McpServerTool(Name = "rhino_execute_python")]
    [Description("Execute RhinoCommon / rhinoscriptsyntax Python code inside Rhino 8 (UI thread + Undo protected). Use for complex freeform surfacing, algorithmic assemblies, or batch geometry.")]
    public Task<string> ExecutePython(
        [Description("Python script source code. print() output is captured and returned.")] string code,
        [Description("Undo step label shown in Rhino.")] string undoName = "Agent Python Script",
        CancellationToken ct = default)
        => _bridge.ExecutePythonScriptAsync(code, undoName, ct);

    [McpServerTool(Name = "rhino_run_command")]
    [Description("Execute a native Rhino command macro string via RhinoApp.RunScript.")]
    public Task<string> RunCommand(
        [Description("Rhino command macro string (e.g. '_Zoom _Extents').")] string commandScript,
        [Description("Echo command prompts to Rhino command history (default false).")] bool echo = false,
        CancellationToken ct = default)
        => _bridge.RunRhinoCommandAsync(commandScript, echo, ct);

    [McpServerTool(Name = "rhino_capture_viewport", ReadOnly = true)]
    [Description("Capture a Rhino viewport image (PNG) to visually inspect modeling results, form, intersections, or Grasshopper previews.")]
    public async Task<CallToolResult> CaptureViewport(
        [Description("Optional viewport name: Perspective, Top, Front, Right (defaults to active viewport).")] string? viewportName = null,
        [Description("Optional display mode: Shaded, Rendered, Ghosted, Wireframe, Technical.")] string? displayMode = null,
        [Description("Image width in pixels (default 1024).")] int width = 1024,
        [Description("Image height in pixels (default 768).")] int height = 768,
        [Description("Zoom extents before capture (default false).")] bool zoomExtents = false,
        [Description("Optional object GUIDs to zoom-fit before capture.")] string[]? zoomObjectIds = null,
        CancellationToken ct = default)
    {
        var capture = await _bridge.CaptureViewportAsync(viewportName, displayMode, width, height, zoomExtents, zoomObjectIds, ct);
        if (!capture.Success || capture.PngBytes.Length == 0)
        {
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = capture.Message }]
            };
        }

        return new CallToolResult
        {
            Content =
            [
                new TextContentBlock
                {
                    Text = $"{capture.Message} ({capture.ViewportName}, {capture.DisplayMode}, {capture.Width}x{capture.Height})"
                },
                ImageContentBlock.FromBytes(capture.PngBytes, "image/png")
            ]
        };
    }

    // ==================== Grasshopper Parametric Design Tools ====================

    [McpServerTool(Name = "gh_get_status", ReadOnly = true)]
    [Description("Check Grasshopper plugin status, active .gh document, component count, and solver errors/warnings.")]
    public Task<string> GhGetStatus(CancellationToken ct)
        => _bridge.GhGetStatusAsync(ct);

    [McpServerTool(Name = "gh_open_or_new")]
    [Description("Open Grasshopper editor and create a new document or open an existing .gh/.ghx file.")]
    public Task<string> GhOpenOrNew(
        [Description("Action: 'new' or 'open'.")] string action,
        [Description("Path to .gh or .ghx file when action='open'.")] string? filePath = null,
        [Description("Show Grasshopper editor window (default true).")] bool showEditor = true,
        CancellationToken ct = default)
        => _bridge.GhOpenOrNewAsync(action, filePath, showEditor, ct);

    [McpServerTool(Name = "gh_search_components", ReadOnly = true)]
    [Description("Search offline local Grasshopper component registry (native + installed plugins) to get exact component GUIDs, names, categories, and input/output port names. Always call this before gh_add_component to avoid guessing names.")]
    public Task<string> GhSearchComponents(
        [Description("Search keyword, e.g. 'Loft', 'Divide Curve', 'Voronoi', 'Box', 'Python', 'Series'.")] string query,
        [Description("Maximum matches to return (default 15).")] int limit = 15,
        [Description("Include exact input/output parameter names and descriptions (default true).")] bool includeParams = true,
        CancellationToken ct = default)
        => _bridge.GhSearchComponentsAsync(query, limit, includeParams, ct);

    [McpServerTool(Name = "gh_get_canvas_summary", ReadOnly = true)]
    [Description("Inspect all objects on the active Grasshopper canvas: IDs, names, positions, slider/panel values, wire connections, and any error/warning messages.")]
    public Task<string> GhGetCanvasSummary(
        [Description("Include brief text preview of output values (default false).")] bool includeOutputPreview = false,
        CancellationToken ct = default)
        => _bridge.GhGetCanvasSummaryAsync(includeOutputPreview, ct);

    [McpServerTool(Name = "gh_add_component")]
    [Description("Place a Grasshopper component, Number Slider, or Panel onto the active canvas. For Number Slider pass nameOrGuid='Number Slider' and sliderInitJson e.g. '{\"min\":0,\"max\":100,\"value\":25,\"decimals\":1}'. For Panel pass nameOrGuid='Panel' and panelText.")]
    public Task<string> GhAddComponent(
        [Description("Component GUID or exact component name found via gh_search_components (or 'Number Slider' / 'Panel').")] string nameOrGuid,
        [Description("Canvas X coordinate (left-to-right flow, e.g. 100, 300, 500).")] double x,
        [Description("Canvas Y coordinate (top-to-bottom spacing, e.g. 100, 200).")] double y,
        [Description("Optional nickname shown on the component.")] string? nickname = null,
        [Description("Optional JSON for Number Slider: {\"min\":0,\"max\":100,\"value\":20,\"decimals\":2}.")] string? sliderInitJson = null,
        [Description("Optional text content when placing a Panel.")] string? panelText = null,
        CancellationToken ct = default)
        => _bridge.GhAddComponentAsync(nameOrGuid, x, y, nickname, sliderInitJson, panelText, ct);

    [McpServerTool(Name = "gh_add_script_component")]
    [Description("Create a Rhino 8 Grasshopper Python 3 or C# Script component with custom code and typed input/output ports. Ideal for parametric trusses, lattices, complex loops, or structural analysis logic.")]
    public Task<string> GhAddScriptComponent(
        [Description("Script language: 'python3' or 'csharp'.")] string language,
        [Description("Complete script source code using the defined input variable names and assigning output variable names.")] string code,
        [Description("Canvas X coordinate.")] double x,
        [Description("Canvas Y coordinate.")] double y,
        [Description("Optional component nickname.")] string? nickname,
        [Description("Input parameter definitions: [{name, typeHint?, access?:'item'|'list'|'tree'}].")] GhScriptParamSpec[] inputs,
        [Description("Output parameter definitions: [{name}].")] GhScriptParamSpec[] outputs,
        CancellationToken ct = default)
        => _bridge.GhAddScriptComponentAsync(language, code, x, y, nickname, inputs, outputs, ct);

    [McpServerTool(Name = "gh_connect_many")]
    [Description("Batch-wire Grasshopper components in one call. Each edge specifies sourceId, sourceParam (name/nickname or 0-based index), targetId, targetParam, and optional clearExisting.")]
    public Task<string> GhConnectMany(
        [Description("Array of wire connections to establish.")] GhConnectionSpec[] connections,
        CancellationToken ct = default)
        => _bridge.GhConnectManyAsync(connections, ct);

    [McpServerTool(Name = "gh_modify_params")]
    [Description("Batch-update existing Grasshopper Number Sliders or Panels. updatesJson format: [{\"id\":\"<guid>\",\"value\":42.5,\"min\":0,\"max\":100}, {\"id\":\"<guid>\",\"text\":\"new panel text\"}].")]
    public Task<string> GhModifyParams(
        [Description("JSON array of slider/panel update entries.")] string updatesJson,
        CancellationToken ct = default)
        => _bridge.GhModifyParamsAsync(updatesJson, ct);

    [McpServerTool(Name = "gh_solve_and_inspect")]
    [Description("Run Grasshopper solver and return all component errors/warnings plus output data previews for requested component IDs.")]
    public Task<string> GhSolveAndInspect(
        [Description("Force expire and recompute all components (default false).")] bool expireAll = false,
        [Description("Optional specific component GUIDs whose output data trees should be summarized.")] string[]? inspectIds = null,
        CancellationToken ct = default)
        => _bridge.GhSolveAndInspectAsync(expireAll, inspectIds, ct);

    [McpServerTool(Name = "gh_bake")]
    [Description("Bake Grasshopper component geometry outputs into the active Rhino 8 document on an optional target layer (Undo protected).")]
    public Task<string> GhBake(
        [Description("GUID(s) of Grasshopper components to bake.")] string[] objectIds,
        [Description("Optional Rhino target layer name (created if missing).")] string? targetLayer = null,
        [Description("Group baked objects in Rhino (default false).")] bool groupResult = false,
        CancellationToken ct = default)
        => _bridge.GhBakeAsync(objectIds, targetLayer, groupResult, ct);

    [McpServerTool(Name = "gh_remove_objects", Destructive = true)]
    [Description("Remove specified components/sliders/panels from the active Grasshopper canvas.")]
    public Task<string> GhRemoveObjects(
        [Description("GUIDs of Grasshopper objects to remove.")] string[] objectIds,
        CancellationToken ct = default)
        => _bridge.GhRemoveObjectsAsync(objectIds, ct);

    // ==================== Offline API Docs & Focus ====================

    [McpServerTool(Name = "rhino_search_api_docs", ReadOnly = true)]
    [Description("Search the offline RhinoCommon.xml API documentation for exact class/method names, signatures and summaries. Call this before writing Python/C# RhinoCommon scripts to avoid hallucinated APIs.")]
    public Task<string> SearchApiDocs(
        [Description("Type or method keyword, e.g. 'Brep.Fillet', 'CreateLoft', 'NurbsCurve'.")] string query,
        [Description("Maximum matches (default 8, max 20).")] int limit = 8,
        CancellationToken ct = default)
        => Task.FromResult(_apiDocs.Search(query, limit));

    [McpServerTool(Name = "rhino_focus_objects")]
    [Description("Select specific Rhino objects by GUID and zoom the active viewport to fit them. Use after QA/analysis to make problem objects immediately visible.")]
    public Task<string> FocusObjects(
        [Description("Object GUIDs to select and zoom to.")] string[] objectIds,
        CancellationToken ct = default)
        => _bridge.FocusObjectsAsync(objectIds, ct);
}
