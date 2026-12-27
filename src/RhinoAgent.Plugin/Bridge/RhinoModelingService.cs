using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using System.Text.Json;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Runtime;
using RhinoAgent.Core.Bridge;

namespace RhinoAgent.Plugin.Bridge;

internal sealed class RhinoModelingService
{
    public Task<string> GetSceneInfoAsync(CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(doc =>
        {
            var typeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var totalObjects = 0;
            foreach (var obj in doc.Objects)
            {
                if (obj.IsDeleted) continue;
                totalObjects++;
                var t = obj.ObjectType.ToString();
                typeCounts[t] = typeCounts.TryGetValue(t, out var cnt) ? cnt + 1 : 1;
            }

            var layers = doc.Layers
                .Where(l => !l.IsDeleted)
                .Select(l => new
                {
                    index = l.Index,
                    name = l.FullPath,
                    isCurrent = l.Index == doc.Layers.CurrentLayerIndex,
                    visible = l.IsVisible,
                    locked = l.IsLocked,
                    color = $"#{l.Color.R:X2}{l.Color.G:X2}{l.Color.B:X2}"
                })
                .ToList();

            var viewports = doc.Views.GetViewList(ViewTypeFilter.Model)
                .Select(v => new
                {
                    name = v.ActiveViewport.Name,
                    displayMode = v.ActiveViewport.DisplayMode?.EnglishName ?? "Unknown",
                    isActive = ReferenceEquals(v, doc.Views.ActiveView)
                })
                .ToList();

            return RhinoUiDispatcher.ToJson(new
            {
                success = true,
                documentName = string.IsNullOrEmpty(doc.Name) ? "Untitled.3dm" : doc.Name,
                documentPath = doc.Path ?? string.Empty,
                units = doc.ModelUnitSystem.ToString(),
                absoluteTolerance = doc.ModelAbsoluteTolerance,
                angleToleranceDegrees = doc.ModelAngleToleranceDegrees,
                totalObjects,
                selectedCount = doc.Objects.GetSelectedObjects(false, false).Count(),
                objectTypeCounts = typeCounts,
                layers,
                viewports
            });
        }, ct);
    }

    public Task<string> ListObjectsAsync(string? layerFilter, string? typeFilter, string? nameFilter, int limit, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(doc =>
        {
            var items = new List<object>();
            var cap = Math.Clamp(limit, 1, 500);

            foreach (var obj in doc.Objects)
            {
                if (obj.IsDeleted) continue;
                var layer = doc.Layers[obj.Attributes.LayerIndex]?.FullPath ?? string.Empty;
                var type = obj.ObjectType.ToString();
                var name = obj.Attributes.Name ?? string.Empty;

                if (!string.IsNullOrWhiteSpace(layerFilter) &&
                    !layer.Contains(layerFilter, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrWhiteSpace(typeFilter) &&
                    !type.Equals(typeFilter, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrWhiteSpace(nameFilter) &&
                    !name.Contains(nameFilter, StringComparison.OrdinalIgnoreCase)) continue;

                items.Add(new
                {
                    id = obj.Id.ToString(),
                    name,
                    type,
                    layer,
                    selected = obj.IsSelected(false) > 0,
                    boundingBox = RhinoUiDispatcher.SummarizeBoundingBox(obj.Geometry.GetBoundingBox(true))
                });

                if (items.Count >= cap) break;
            }

            return RhinoUiDispatcher.ToJson(new { success = true, count = items.Count, objects = items });
        }, ct);
    }

    public Task<string> GetSelectionAsync(CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(doc =>
        {
            var selected = doc.Objects.GetSelectedObjects(false, false)
                .Select(obj => new
                {
                    id = obj.Id.ToString(),
                    name = obj.Attributes.Name ?? string.Empty,
                    type = obj.ObjectType.ToString(),
                    layer = doc.Layers[obj.Attributes.LayerIndex]?.FullPath ?? string.Empty,
                    boundingBox = RhinoUiDispatcher.SummarizeBoundingBox(obj.Geometry.GetBoundingBox(true))
                })
                .ToList();

            return RhinoUiDispatcher.ToJson(new { success = true, count = selected.Count, objects = selected });
        }, ct);
    }

    public Task<string> SelectObjectsAsync(string[]? objectIds, string? layerName, bool clearPrevious, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(doc =>
        {
            if (clearPrevious) doc.Objects.UnselectAll();

            var count = 0;
            if (objectIds != null)
            {
                foreach (var idStr in objectIds)
                {
                    var obj = RhinoUiDispatcher.FindObject(doc, idStr);
                    if (obj != null && obj.Select(true) > 0) count++;
                }
            }

            if (!string.IsNullOrWhiteSpace(layerName))
            {
                var idx = doc.Layers.FindByFullPath(layerName.Trim(), -1);
                if (idx >= 0)
                {
                    foreach (var obj in doc.Objects.FindByLayer(doc.Layers[idx]))
                    {
                        if (obj.Select(true) > 0) count++;
                    }
                }
            }

            doc.Views.Redraw();
            return RhinoUiDispatcher.ToJson(new { success = true, selectedCount = count });
        }, ct);
    }

    public Task<string> ManageLayerAsync(string action, string name, string? colorHex, bool? visible, bool? locked, string? parentLayer, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunWithUndoAsync($"Agent Layer: {action}", doc =>
        {
            var fullPath = string.IsNullOrWhiteSpace(parentLayer) ? name.Trim() : $"{parentLayer.Trim()}::{name.Trim()}";
            var act = action.Trim().ToLowerInvariant();

            switch (act)
            {
                case "create":
                {
                    var idx = RhinoUiDispatcher.EnsureLayer(doc, fullPath);
                    if (idx < 0) return RhinoUiDispatcher.ErrorJson($"Failed to create layer '{fullPath}'.");
                    var layer = doc.Layers[idx];
                    if (!string.IsNullOrWhiteSpace(colorHex)) layer.Color = RhinoUiDispatcher.ParseHexColor(colorHex);
                    if (visible.HasValue) layer.IsVisible = visible.Value;
                    if (locked.HasValue) layer.IsLocked = locked.Value;
                    return RhinoUiDispatcher.ToJson(new { success = true, index = idx, layer = layer.FullPath });
                }
                case "set_current":
                {
                    var idx = RhinoUiDispatcher.EnsureLayer(doc, fullPath);
                    if (idx < 0) return RhinoUiDispatcher.ErrorJson($"Layer '{fullPath}' not found.");
                    doc.Layers.SetCurrentLayerIndex(idx, true);
                    return RhinoUiDispatcher.ToJson(new { success = true, currentLayer = doc.Layers[idx].FullPath });
                }
                case "update":
                {
                    var idx = doc.Layers.FindByFullPath(fullPath, -1);
                    if (idx < 0) return RhinoUiDispatcher.ErrorJson($"Layer '{fullPath}' not found.");
                    var layer = doc.Layers[idx];
                    if (!string.IsNullOrWhiteSpace(colorHex)) layer.Color = RhinoUiDispatcher.ParseHexColor(colorHex);
                    if (visible.HasValue) layer.IsVisible = visible.Value;
                    if (locked.HasValue) layer.IsLocked = locked.Value;
                    return RhinoUiDispatcher.ToJson(new { success = true, layer = layer.FullPath });
                }
                case "delete":
                {
                    var idx = doc.Layers.FindByFullPath(fullPath, -1);
                    if (idx < 0) return RhinoUiDispatcher.ErrorJson($"Layer '{fullPath}' not found.");
                    var ok = doc.Layers.Delete(idx, true);
                    return RhinoUiDispatcher.ToJson(new { success = ok, deleted = fullPath });
                }
                default:
                    return RhinoUiDispatcher.ErrorJson($"Unsupported layer action '{action}'. Use create|set_current|update|delete.");
            }
        }, ct);
    }

    public Task<string> CreateCurveAsync(string curveType, string parametersJson, string? layer, string? name, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunWithUndoAsync($"Agent Curve: {curveType}", doc =>
        {
            using var pDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(parametersJson) ? "{}" : parametersJson);
            var p = pDoc.RootElement;
            var attrs = RhinoUiDispatcher.BuildAttributes(doc, layer, name);

            Curve? curve = curveType.Trim().ToLowerInvariant() switch
            {
                "line" => new LineCurve(
                    RhinoUiDispatcher.ReadPoint3d(p, "start", Point3d.Origin),
                    RhinoUiDispatcher.ReadPoint3d(p, "end", new Point3d(10, 0, 0))),

                "polyline" => BuildPolylineCurve(
                    RhinoUiDispatcher.ReadPointList(p, "points"),
                    RhinoUiDispatcher.ReadBool(p, "closed", false)),

                "circle" => new ArcCurve(new Circle(
                    new Plane(
                        RhinoUiDispatcher.ReadPoint3d(p, "center", Point3d.Origin),
                        RhinoUiDispatcher.ReadVector3d(p, "normal", Vector3d.ZAxis)),
                    RhinoUiDispatcher.ReadDouble(p, "radius", 10))),

                "arc" => new ArcCurve(new Arc(
                    new Circle(
                        new Plane(
                            RhinoUiDispatcher.ReadPoint3d(p, "center", Point3d.Origin),
                            RhinoUiDispatcher.ReadVector3d(p, "normal", Vector3d.ZAxis)),
                        RhinoUiDispatcher.ReadDouble(p, "radius", 10)),
                    RhinoMath.ToRadians(RhinoUiDispatcher.ReadDouble(p, "angleDeg", 90)))),

                "rectangle" => BuildRectangleCurve(p),

                "ellipse" => new Ellipse(
                    new Plane(
                        RhinoUiDispatcher.ReadPoint3d(p, "center", Point3d.Origin),
                        RhinoUiDispatcher.ReadVector3d(p, "normal", Vector3d.ZAxis)),
                    RhinoUiDispatcher.ReadDouble(p, "radiusX", 20),
                    RhinoUiDispatcher.ReadDouble(p, "radiusY", 10)).ToNurbsCurve(),

                "interpcurve" => Curve.CreateInterpolatedCurve(
                    RhinoUiDispatcher.ReadPointList(p, "points"),
                    Math.Clamp(RhinoUiDispatcher.ReadInt(p, "degree", 3), 1, 7),
                    RhinoUiDispatcher.ReadBool(p, "closed", false) ? CurveKnotStyle.ChordPeriodic : CurveKnotStyle.Chord),

                "controlpointcurve" => Curve.CreateControlPointCurve(
                    RhinoUiDispatcher.ReadPointList(p, "points"),
                    Math.Clamp(RhinoUiDispatcher.ReadInt(p, "degree", 3), 1, 7)),

                "helix" => BuildHelix(p),

                _ => null
            };

            if (curve == null || !curve.IsValid)
                return RhinoUiDispatcher.ErrorJson($"Failed to create valid curve of type '{curveType}'. Check points/parameters.");

            var id = doc.Objects.AddCurve(curve, attrs);
            return RhinoUiDispatcher.ToJson(new
            {
                success = id != Guid.Empty,
                id = id.ToString(),
                curveType,
                length = Math.Round(curve.GetLength(), 4),
                closed = curve.IsClosed
            });
        }, ct);
    }

    public Task<string> CreateSolidAsync(string solidType, string parametersJson, string? layer, string? name, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunWithUndoAsync($"Agent Solid: {solidType}", doc =>
        {
            using var pDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(parametersJson) ? "{}" : parametersJson);
            var p = pDoc.RootElement;
            var attrs = RhinoUiDispatcher.BuildAttributes(doc, layer, name);
            var addedIds = new List<string>();

            switch (solidType.Trim().ToLowerInvariant())
            {
                case "box":
                {
                    var origin = RhinoUiDispatcher.ReadPoint3d(p, "origin", Point3d.Origin);
                    var sx = RhinoUiDispatcher.ReadDouble(p, "xSize", 20);
                    var sy = RhinoUiDispatcher.ReadDouble(p, "ySize", 20);
                    var sz = RhinoUiDispatcher.ReadDouble(p, "zSize", 20);
                    var centered = RhinoUiDispatcher.ReadBool(p, "centered", false);
                    var xInt = centered ? new Interval(-sx / 2, sx / 2) : new Interval(0, sx);
                    var yInt = centered ? new Interval(-sy / 2, sy / 2) : new Interval(0, sy);
                    var zInt = centered ? new Interval(-sz / 2, sz / 2) : new Interval(0, sz);
                    var box = new Box(new Plane(origin, Vector3d.ZAxis), xInt, yInt, zInt);
                    var brep = Brep.CreateFromBox(box);
                    if (brep != null) addedIds.Add(doc.Objects.AddBrep(brep, attrs).ToString());
                    break;
                }
                case "cylinder":
                {
                    var basePt = RhinoUiDispatcher.ReadPoint3d(p, "base", Point3d.Origin);
                    var axis = RhinoUiDispatcher.ReadVector3d(p, "axis", Vector3d.ZAxis);
                    var radius = RhinoUiDispatcher.ReadDouble(p, "radius", 10);
                    var height = RhinoUiDispatcher.ReadDouble(p, "height", 30);
                    var cap = RhinoUiDispatcher.ReadBool(p, "cap", true);
                    var cyl = new Cylinder(new Circle(new Plane(basePt, axis), radius), height);
                    var brep = cyl.ToBrep(cap, cap);
                    if (brep != null) addedIds.Add(doc.Objects.AddBrep(brep, attrs).ToString());
                    break;
                }
                case "cone":
                {
                    var basePt = RhinoUiDispatcher.ReadPoint3d(p, "base", Point3d.Origin);
                    var axis = RhinoUiDispatcher.ReadVector3d(p, "axis", Vector3d.ZAxis);
                    var radius = RhinoUiDispatcher.ReadDouble(p, "radius", 10);
                    var height = RhinoUiDispatcher.ReadDouble(p, "height", 30);
                    var cap = RhinoUiDispatcher.ReadBool(p, "cap", true);
                    var cone = new Cone(new Plane(basePt, axis), height, radius);
                    var brep = cone.ToBrep(cap);
                    if (brep != null) addedIds.Add(doc.Objects.AddBrep(brep, attrs).ToString());
                    break;
                }
                case "sphere":
                {
                    var center = RhinoUiDispatcher.ReadPoint3d(p, "center", Point3d.Origin);
                    var radius = RhinoUiDispatcher.ReadDouble(p, "radius", 15);
                    var brep = Brep.CreateFromSphere(new Sphere(center, radius));
                    if (brep != null) addedIds.Add(doc.Objects.AddBrep(brep, attrs).ToString());
                    break;
                }
                case "torus":
                {
                    var center = RhinoUiDispatcher.ReadPoint3d(p, "center", Point3d.Origin);
                    var axis = RhinoUiDispatcher.ReadVector3d(p, "axis", Vector3d.ZAxis);
                    var majorR = RhinoUiDispatcher.ReadDouble(p, "majorRadius", 25);
                    var minorR = RhinoUiDispatcher.ReadDouble(p, "minorRadius", 6);
                    var torus = new Torus(new Plane(center, axis), majorR, minorR);
                    var srf = torus.ToRevSurface();
                    var brep = srf?.ToBrep();
                    if (brep != null) addedIds.Add(doc.Objects.AddBrep(brep, attrs).ToString());
                    break;
                }
                case "extrudecurve":
                {
                    var curveId = RhinoUiDispatcher.ReadString(p, "curveId") ?? string.Empty;
                    var crvObj = RhinoUiDispatcher.FindObject(doc, curveId);
                    if (crvObj?.Geometry is not Curve crv)
                        return RhinoUiDispatcher.ErrorJson($"Curve '{curveId}' not found.");
                    var dir = RhinoUiDispatcher.ReadVector3d(p, "direction", Vector3d.ZAxis);
                    if (!dir.Unitize()) dir = Vector3d.ZAxis;
                    var height = RhinoUiDispatcher.ReadDouble(p, "height", 20);
                    var cap = RhinoUiDispatcher.ReadBool(p, "cap", true);
                    var srf = Surface.CreateExtrusion(crv, dir * height);
                    var brep = srf?.ToBrep();
                    if (brep != null && cap) brep = brep.CapPlanarHoles(doc.ModelAbsoluteTolerance) ?? brep;
                    if (brep != null) addedIds.Add(doc.Objects.AddBrep(brep, attrs).ToString());
                    break;
                }
                case "pipe":
                {
                    var curveId = RhinoUiDispatcher.ReadString(p, "curveId") ?? string.Empty;
                    var crvObj = RhinoUiDispatcher.FindObject(doc, curveId);
                    if (crvObj?.Geometry is not Curve crv)
                        return RhinoUiDispatcher.ErrorJson($"Curve '{curveId}' not found.");
                    var radius = RhinoUiDispatcher.ReadDouble(p, "radius", 3);
                    var capMode = RhinoUiDispatcher.ReadBool(p, "cap", true) ? PipeCapMode.Flat : PipeCapMode.None;
                    var pipes = Brep.CreatePipe(crv, radius, false, capMode, true, doc.ModelAbsoluteTolerance, doc.ModelAngleToleranceRadians);
                    if (pipes != null)
                    {
                        foreach (var b in pipes) addedIds.Add(doc.Objects.AddBrep(b, attrs).ToString());
                    }
                    break;
                }
                default:
                    return RhinoUiDispatcher.ErrorJson($"Unsupported solidType '{solidType}'.");
            }

            if (addedIds.Count == 0)
                return RhinoUiDispatcher.ErrorJson($"Failed to generate solid '{solidType}'.");

            return RhinoUiDispatcher.ToJson(new { success = true, solidType, objectIds = addedIds });
        }, ct);
    }

    public Task<string> CreateSurfaceAsync(string surfaceType, string parametersJson, string? layer, string? name, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunWithUndoAsync($"Agent Surface: {surfaceType}", doc =>
        {
            using var pDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(parametersJson) ? "{}" : parametersJson);
            var p = pDoc.RootElement;
            var attrs = RhinoUiDispatcher.BuildAttributes(doc, layer, name);
            var tol = doc.ModelAbsoluteTolerance;
            var addedIds = new List<string>();

            switch (surfaceType.Trim().ToLowerInvariant())
            {
                case "loft":
                {
                    var curves = LoadCurves(doc, RhinoUiDispatcher.ReadStringArray(p, "curveIds"));
                    if (curves.Count < 2) return RhinoUiDispatcher.ErrorJson("Loft requires at least 2 valid curveIds.");
                    var loftStr = RhinoUiDispatcher.ReadString(p, "loftType", "Normal")!;
                    var loftType = Enum.TryParse<LoftType>(loftStr, true, out var lt) ? lt : LoftType.Normal;
                    var closed = RhinoUiDispatcher.ReadBool(p, "closed", false);
                    var breps = Brep.CreateFromLoft(curves, Point3d.Unset, Point3d.Unset, loftType, closed);
                    if (breps != null)
                    {
                        foreach (var b in breps) addedIds.Add(doc.Objects.AddBrep(b, attrs).ToString());
                    }
                    break;
                }
                case "sweep1":
                {
                    var railId = RhinoUiDispatcher.ReadString(p, "railId") ?? string.Empty;
                    if (RhinoUiDispatcher.FindObject(doc, railId)?.Geometry is not Curve rail)
                        return RhinoUiDispatcher.ErrorJson($"Rail curve '{railId}' not found.");
                    var shapes = LoadCurves(doc, RhinoUiDispatcher.ReadStringArray(p, "shapeIds"));
                    if (shapes.Count == 0) return RhinoUiDispatcher.ErrorJson("Sweep1 requires at least 1 shapeId.");
                    var closed = RhinoUiDispatcher.ReadBool(p, "closed", false);
                    var breps = Brep.CreateFromSweep(rail, shapes, closed, tol);
                    if (breps != null)
                    {
                        foreach (var b in breps) addedIds.Add(doc.Objects.AddBrep(b, attrs).ToString());
                    }
                    break;
                }
                case "sweep2":
                {
                    var r1Id = RhinoUiDispatcher.ReadString(p, "rail1Id") ?? string.Empty;
                    var r2Id = RhinoUiDispatcher.ReadString(p, "rail2Id") ?? string.Empty;
                    if (RhinoUiDispatcher.FindObject(doc, r1Id)?.Geometry is not Curve r1 ||
                        RhinoUiDispatcher.FindObject(doc, r2Id)?.Geometry is not Curve r2)
                        return RhinoUiDispatcher.ErrorJson("Sweep2 requires valid rail1Id and rail2Id.");
                    var shapes = LoadCurves(doc, RhinoUiDispatcher.ReadStringArray(p, "shapeIds"));
                    if (shapes.Count == 0) return RhinoUiDispatcher.ErrorJson("Sweep2 requires at least 1 shapeId.");
                    var closed = RhinoUiDispatcher.ReadBool(p, "closed", false);
                    var breps = Brep.CreateFromSweep(r1, r2, shapes, closed, tol);
                    if (breps != null)
                    {
                        foreach (var b in breps) addedIds.Add(doc.Objects.AddBrep(b, attrs).ToString());
                    }
                    break;
                }
                case "revolve":
                {
                    var profId = RhinoUiDispatcher.ReadString(p, "profileId") ?? string.Empty;
                    if (RhinoUiDispatcher.FindObject(doc, profId)?.Geometry is not Curve profile)
                        return RhinoUiDispatcher.ErrorJson($"Profile curve '{profId}' not found.");
                    var a0 = RhinoUiDispatcher.ReadPoint3d(p, "axisStart", Point3d.Origin);
                    var a1 = RhinoUiDispatcher.ReadPoint3d(p, "axisEnd", new Point3d(0, 0, 1));
                    var angleRad = RhinoMath.ToRadians(RhinoUiDispatcher.ReadDouble(p, "angleDeg", 360));
                    var rev = RevSurface.Create(profile, new Line(a0, a1), 0.0, angleRad);
                    var brep = rev?.ToBrep();
                    if (brep != null && RhinoUiDispatcher.ReadBool(p, "cap", true))
                        brep = brep.CapPlanarHoles(tol) ?? brep;
                    if (brep != null) addedIds.Add(doc.Objects.AddBrep(brep, attrs).ToString());
                    break;
                }
                case "planarsrf":
                {
                    var curves = LoadCurves(doc, RhinoUiDispatcher.ReadStringArray(p, "curveIds"));
                    if (curves.Count == 0) return RhinoUiDispatcher.ErrorJson("PlanarSrf requires valid closed planar curveIds.");
                    var breps = Brep.CreatePlanarBreps(curves, tol);
                    if (breps != null)
                    {
                        foreach (var b in breps) addedIds.Add(doc.Objects.AddBrep(b, attrs).ToString());
                    }
                    break;
                }
                case "capplanarholes":
                {
                    var objId = RhinoUiDispatcher.ReadString(p, "objectId") ?? string.Empty;
                    var brep = RhinoUiDispatcher.TryAsBrep(RhinoUiDispatcher.FindObject(doc, objId)?.Geometry);
                    if (brep == null) return RhinoUiDispatcher.ErrorJson($"Brep '{objId}' not found.");
                    var capped = brep.CapPlanarHoles(tol);
                    if (capped == null) return RhinoUiDispatcher.ErrorJson("CapPlanarHoles returned null (open holes may be non-planar).");
                    var newId = doc.Objects.AddBrep(capped, attrs);
                    addedIds.Add(newId.ToString());
                    break;
                }
                default:
                    return RhinoUiDispatcher.ErrorJson($"Unsupported surfaceType '{surfaceType}'.");
            }

            if (addedIds.Count == 0)
                return RhinoUiDispatcher.ErrorJson($"Surface operation '{surfaceType}' produced no geometry.");

            return RhinoUiDispatcher.ToJson(new { success = true, surfaceType, objectIds = addedIds });
        }, ct);
    }

    public Task<string> BooleanOperationAsync(string operation, string[] targetIds, string[] toolIds, bool deleteInputs, double? tolerance, string? layer, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunWithUndoAsync($"Agent Boolean: {operation}", doc =>
        {
            var tol = tolerance ?? doc.ModelAbsoluteTolerance;
            var targets = targetIds.Select(id => RhinoUiDispatcher.FindObject(doc, id))
                .Where(o => o != null)
                .ToList();
            var tools = toolIds.Select(id => RhinoUiDispatcher.FindObject(doc, id))
                .Where(o => o != null)
                .ToList();

            var targetBreps = targets.Select(o => RhinoUiDispatcher.TryAsBrep(o!.Geometry)).Where(b => b != null).Cast<Brep>().ToList();
            var toolBreps = tools.Select(o => RhinoUiDispatcher.TryAsBrep(o!.Geometry)).Where(b => b != null).Cast<Brep>().ToList();

            Brep[]? result = operation.Trim().ToLowerInvariant() switch
            {
                "union" => Brep.CreateBooleanUnion([.. targetBreps, .. toolBreps], tol),
                "difference" => Brep.CreateBooleanDifference(targetBreps, toolBreps, tol),
                "intersection" => Brep.CreateBooleanIntersection(targetBreps, toolBreps, tol),
                _ => null
            };

            if (result == null || result.Length == 0)
                return RhinoUiDispatcher.ErrorJson($"Boolean '{operation}' failed or produced empty geometry.");

            var attrs = RhinoUiDispatcher.BuildAttributes(doc, layer, null);
            var outIds = result.Select(b => doc.Objects.AddBrep(b, attrs).ToString()).ToList();

            if (deleteInputs)
            {
                foreach (var o in targets.Concat(tools))
                {
                    if (o != null) doc.Objects.Delete(o, true);
                }
            }

            return RhinoUiDispatcher.ToJson(new { success = true, operation, objectIds = outIds });
        }, ct);
    }

    public Task<string> FilletEdgesAsync(string objectId, double radius, int[]? edgeIndices, bool chamfer, double? distance2, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunWithUndoAsync(chamfer ? "Agent Chamfer Edges" : "Agent Fillet Edges", doc =>
        {
            var rhinoObj = RhinoUiDispatcher.FindObject(doc, objectId);
            var brep = RhinoUiDispatcher.TryAsBrep(rhinoObj?.Geometry);
            if (rhinoObj == null || brep == null)
                return RhinoUiDispatcher.ErrorJson($"Brep/Extrusion '{objectId}' not found.");

            var edges = (edgeIndices != null && edgeIndices.Length > 0)
                ? edgeIndices.Where(i => i >= 0 && i < brep.Edges.Count).ToArray()
                : Enumerable.Range(0, brep.Edges.Count).ToArray();

            if (edges.Length == 0)
                return RhinoUiDispatcher.ErrorJson("No valid edge indices found on Brep.");

            var rStart = Enumerable.Repeat(radius, edges.Length).ToArray();
            var rEnd = Enumerable.Repeat(distance2 ?? radius, edges.Length).ToArray();
            var blend = chamfer ? BlendType.Chamfer : BlendType.Fillet;

            var results = Brep.CreateFilletEdges(
                brep,
                edges,
                rStart,
                rEnd,
                blend,
                RailType.RollingBall,
                doc.ModelAbsoluteTolerance);

            if (results == null || results.Length == 0)
                return RhinoUiDispatcher.ErrorJson("Fillet/Chamfer failed (radius may be too large for local geometry).");

            var attrs = rhinoObj.Attributes.Duplicate();
            var newIds = results.Select(b => doc.Objects.AddBrep(b, attrs).ToString()).ToList();
            doc.Objects.Delete(rhinoObj, true);

            return RhinoUiDispatcher.ToJson(new
            {
                success = true,
                mode = chamfer ? "chamfer" : "fillet",
                radius,
                edgeCount = edges.Length,
                objectIds = newIds
            });
        }, ct);
    }

    public Task<string> OffsetGeometryAsync(string objectId, double distance, string mode, bool solid, int[]? removeFaceIndices, string? layer, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunWithUndoAsync($"Agent Offset ({mode})", doc =>
        {
            var rhinoObj = RhinoUiDispatcher.FindObject(doc, objectId);
            if (rhinoObj == null) return RhinoUiDispatcher.ErrorJson($"Object '{objectId}' not found.");

            var tol = doc.ModelAbsoluteTolerance;
            var attrs = RhinoUiDispatcher.BuildAttributes(doc, layer, null);
            var m = mode.Trim().ToLowerInvariant();
            if (m == "auto") m = rhinoObj.Geometry is Curve ? "curve" : "brep";

            var outIds = new List<string>();
            if (m == "curve" && rhinoObj.Geometry is Curve crv)
            {
                var plane = Plane.WorldXY;
                crv.TryGetPlane(out plane);
                var offsets = crv.Offset(plane, distance, tol, CurveOffsetCornerStyle.Sharp);
                if (offsets == null || offsets.Length == 0)
                    return RhinoUiDispatcher.ErrorJson("Curve offset failed.");
                foreach (var c in offsets) outIds.Add(doc.Objects.AddCurve(c, attrs).ToString());
            }
            else if (m == "shell")
            {
                var brep = RhinoUiDispatcher.TryAsBrep(rhinoObj.Geometry);
                if (brep == null) return RhinoUiDispatcher.ErrorJson("Shell requires a Brep/Extrusion.");
                var faces = removeFaceIndices ?? [];
                var shelled = Brep.CreateShell(brep, faces, distance, tol);
                if (shelled == null || shelled.Length == 0)
                    return RhinoUiDispatcher.ErrorJson("CreateShell failed. Check face indices and wall thickness.");
                foreach (var b in shelled) outIds.Add(doc.Objects.AddBrep(b, attrs).ToString());
            }
            else
            {
                var brep = RhinoUiDispatcher.TryAsBrep(rhinoObj.Geometry);
                if (brep == null) return RhinoUiDispatcher.ErrorJson("Offset requires a Curve, Surface, Brep, or Extrusion.");
                var offsetBreps = Brep.CreateOffsetBrep(brep, distance, solid, true, tol, out var blends, out var walls);
                if (offsetBreps == null || offsetBreps.Length == 0)
                    return RhinoUiDispatcher.ErrorJson("Brep.CreateOffsetBrep failed.");
                foreach (var b in offsetBreps) outIds.Add(doc.Objects.AddBrep(b, attrs).ToString());
            }

            return RhinoUiDispatcher.ToJson(new { success = true, mode = m, distance, objectIds = outIds });
        }, ct);
    }

    public Task<string> TransformObjectsAsync(string[] objectIds, string transformType, string parametersJson, bool copy, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunWithUndoAsync($"Agent Transform: {transformType}", doc =>
        {
            using var pDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(parametersJson) ? "{}" : parametersJson);
            var p = pDoc.RootElement;
            var objs = objectIds.Select(id => RhinoUiDispatcher.FindObject(doc, id))
                .Where(o => o != null)
                .Cast<RhinoObject>()
                .ToList();
            if (objs.Count == 0) return RhinoUiDispatcher.ErrorJson("No valid objectIds found.");

            var outIds = new List<string>();
            var tType = transformType.Trim().ToLowerInvariant();

            if (tType == "lineararray")
            {
                var step = RhinoUiDispatcher.ReadVector3d(p, "step", new Vector3d(10, 0, 0));
                var count = Math.Clamp(RhinoUiDispatcher.ReadInt(p, "count", 3), 1, 200);
                for (var i = 1; i < count; i++)
                {
                    var xf = Transform.Translation(step * i);
                    foreach (var obj in objs)
                        outIds.Add(doc.Objects.Transform(obj.Id, xf, false).ToString());
                }
            }
            else if (tType == "polararray")
            {
                var center = RhinoUiDispatcher.ReadPoint3d(p, "center", Point3d.Origin);
                var axis = RhinoUiDispatcher.ReadVector3d(p, "axis", Vector3d.ZAxis);
                var count = Math.Clamp(RhinoUiDispatcher.ReadInt(p, "count", 6), 2, 200);
                var totalDeg = RhinoUiDispatcher.ReadDouble(p, "totalAngleDeg", 360);
                var stepDeg = totalDeg / (Math.Abs(totalDeg - 360) < 1e-6 ? count : count - 1);
                for (var i = 1; i < count; i++)
                {
                    var xf = Transform.Rotation(RhinoMath.ToRadians(stepDeg * i), axis, center);
                    foreach (var obj in objs)
                        outIds.Add(doc.Objects.Transform(obj.Id, xf, false).ToString());
                }
            }
            else
            {
                var xf = tType switch
                {
                    "translate" => Transform.Translation(RhinoUiDispatcher.ReadVector3d(p, "delta", Vector3d.Zero)),
                    "rotate" => Transform.Rotation(
                        RhinoMath.ToRadians(RhinoUiDispatcher.ReadDouble(p, "angleDeg", 0)),
                        RhinoUiDispatcher.ReadVector3d(p, "axis", Vector3d.ZAxis),
                        RhinoUiDispatcher.ReadPoint3d(p, "origin", Point3d.Origin)),
                    "scale" => Transform.Scale(
                        new Plane(RhinoUiDispatcher.ReadPoint3d(p, "origin", Point3d.Origin), Vector3d.ZAxis),
                        RhinoUiDispatcher.ReadDouble(p, "factorX", RhinoUiDispatcher.ReadDouble(p, "factor", 1)),
                        RhinoUiDispatcher.ReadDouble(p, "factorY", RhinoUiDispatcher.ReadDouble(p, "factor", 1)),
                        RhinoUiDispatcher.ReadDouble(p, "factorZ", RhinoUiDispatcher.ReadDouble(p, "factor", 1))),
                    "mirror" => Transform.Mirror(new Plane(
                        RhinoUiDispatcher.ReadPoint3d(p, "point", Point3d.Origin),
                        RhinoUiDispatcher.ReadVector3d(p, "normal", Vector3d.XAxis))),
                    _ => Transform.Unset
                };

                if (!xf.IsValid) return RhinoUiDispatcher.ErrorJson($"Unsupported or invalid transform '{transformType}'.");
                foreach (var obj in objs)
                {
                    outIds.Add(doc.Objects.Transform(obj.Id, xf, !copy).ToString());
                }
            }

            return RhinoUiDispatcher.ToJson(new { success = true, transformType, objectIds = outIds });
        }, ct);
    }

    public Task<string> DeleteObjectsAsync(string[] objectIds, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunWithUndoAsync("Agent Delete Objects", doc =>
        {
            var deleted = 0;
            foreach (var idStr in objectIds)
            {
                var obj = RhinoUiDispatcher.FindObject(doc, idStr);
                if (obj != null && doc.Objects.Delete(obj, true)) deleted++;
            }
            return RhinoUiDispatcher.ToJson(new { success = true, deletedCount = deleted });
        }, ct);
    }

    public Task<string> ExecutePythonScriptAsync(string code, string undoName, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunWithUndoAsync(undoName, doc =>
        {
            var output = new StringBuilder();
            var py = PythonScript.Create();
            py.SetupScriptContext(doc);
            py.Output = s => output.Append(s);

            var ok = py.ExecuteScript(code);
            return RhinoUiDispatcher.ToJson(new
            {
                success = ok,
                output = output.ToString()
            });
        }, ct);
    }

    public Task<string> RunRhinoCommandAsync(string commandScript, bool echo, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(_ =>
        {
            var ok = RhinoApp.RunScript(commandScript, echo);
            return RhinoUiDispatcher.ToJson(new { success = ok, command = commandScript });
        }, ct);
    }

    public Task<ViewportCaptureResult> CaptureViewportAsync(
        string? viewportName,
        string? displayMode,
        int width,
        int height,
        bool zoomExtents,
        string[]? zoomObjectIds,
        CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(doc =>
            CaptureViewportCore(doc, viewportName, displayMode, width, height, zoomExtents, zoomObjectIds), ct);
    }

    private static ViewportCaptureResult CaptureViewportCore(
        RhinoDoc doc,
        string? viewportName,
        string? displayMode,
        int width,
        int height,
        bool zoomExtents,
        string[]? zoomObjectIds)
    {
        var views = doc.Views.GetViewList(ViewTypeFilter.Model);
        var view = !string.IsNullOrWhiteSpace(viewportName)
            ? views.FirstOrDefault(v => v.ActiveViewport.Name.Equals(viewportName.Trim(), StringComparison.OrdinalIgnoreCase))
            : doc.Views.ActiveView;

        view ??= views.FirstOrDefault();
        if (view == null)
        {
            return new ViewportCaptureResult(false, "No Rhino viewport found.", [], 0, 0, "", "");
        }

        if (zoomObjectIds is { Length: > 0 })
        {
            var bb = BoundingBox.Empty;
            foreach (var idStr in zoomObjectIds)
            {
                var obj = RhinoUiDispatcher.FindObject(doc, idStr);
                if (obj != null) bb.Union(obj.Geometry.GetBoundingBox(true));
            }
            if (bb.IsValid) view.ActiveViewport.ZoomBoundingBox(bb);
        }
        else if (zoomExtents)
        {
            view.ActiveViewport.ZoomExtents();
        }

        view.Redraw();

        var w = Math.Clamp(width, 256, 2048);
        var h = Math.Clamp(height, 256, 2048);
        var size = new Size(w, h);

        DisplayModeDescription? modeDesc = null;
        if (!string.IsNullOrWhiteSpace(displayMode))
        {
            modeDesc = DisplayModeDescription.FindByName(displayMode.Trim());
        }

        using var bmp = modeDesc != null
            ? view.CaptureToBitmap(size, modeDesc)
            : view.CaptureToBitmap(size);

        if (bmp == null)
        {
            return new ViewportCaptureResult(false, "CaptureToBitmap returned null.", [], 0, 0,
                view.ActiveViewport.Name, view.ActiveViewport.DisplayMode?.EnglishName ?? "");
        }

        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return new ViewportCaptureResult(
            true,
            "Viewport captured successfully.",
            ms.ToArray(),
            bmp.Width,
            bmp.Height,
            view.ActiveViewport.Name,
            modeDesc?.EnglishName ?? view.ActiveViewport.DisplayMode?.EnglishName ?? "Default");
    }

    /// <summary>Selects QA issue objects and zooms the active viewport to their bounding box.</summary>
    public Task<string> FocusObjectsAsync(string[] objectIds, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(doc =>
        {
            var ids = objectIds?.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
            if (ids.Length == 0) return RhinoUiDispatcher.ErrorJson("No object IDs provided.");

            doc.Objects.UnselectAll();
            var bb = BoundingBox.Empty;
            var found = 0;
            foreach (var id in ids)
            {
                var obj = RhinoUiDispatcher.FindObject(doc, id);
                if (obj == null) continue;
                obj.Select(true);
                bb.Union(obj.Geometry.GetBoundingBox(true));
                found++;
            }
            var view = doc.Views.ActiveView;
            if (view != null && bb.IsValid) view.ActiveViewport.ZoomBoundingBox(bb);
            view?.Redraw();

            return RhinoUiDispatcher.ToJson(new
            {
                success = found > 0,
                requested = ids.Length,
                selected = found,
                zoomed = view != null && bb.IsValid
            });
        }, ct);
    }

    private static Curve? BuildPolylineCurve(List<Point3d> pts, bool closed)
    {
        if (pts.Count < 2) return null;
        if (closed && pts[0].DistanceTo(pts[^1]) > RhinoMath.ZeroTolerance) pts.Add(pts[0]);
        return new PolylineCurve(pts);
    }

    private static Curve BuildRectangleCurve(JsonElement p)
    {
        var origin = RhinoUiDispatcher.ReadPoint3d(p, "origin", Point3d.Origin);
        var normal = RhinoUiDispatcher.ReadVector3d(p, "normal", Vector3d.ZAxis);
        var width = RhinoUiDispatcher.ReadDouble(p, "width", 50);
        var height = RhinoUiDispatcher.ReadDouble(p, "height", 30);
        var centered = RhinoUiDispatcher.ReadBool(p, "centered", false);
        var cornerR = RhinoUiDispatcher.ReadDouble(p, "cornerRadius", 0);

        var plane = new Plane(origin, normal);
        var rect = centered
            ? new Rectangle3d(plane, new Interval(-width / 2, width / 2), new Interval(-height / 2, height / 2))
            : new Rectangle3d(plane, width, height);

        var crv = rect.ToNurbsCurve();
        if (cornerR > 0)
        {
            var filleted = Curve.CreateFilletCornersCurve(crv, cornerR, 0.001, RhinoMath.ToRadians(1));
            if (filleted != null) return filleted;
        }
        return crv;
    }

    private static Curve? BuildHelix(JsonElement p)
    {
        var start = RhinoUiDispatcher.ReadPoint3d(p, "axisStart", Point3d.Origin);
        var end = RhinoUiDispatcher.ReadPoint3d(p, "axisEnd", new Point3d(0, 0, 40));
        var radius0 = RhinoUiDispatcher.ReadDouble(p, "radius", RhinoUiDispatcher.ReadDouble(p, "radius0", 15));
        var radius1 = RhinoUiDispatcher.ReadDouble(p, "radius1", radius0);
        var turns = RhinoUiDispatcher.ReadDouble(p, "turns", 3);
        var axis = end - start;
        var len = axis.Length;
        if (len <= RhinoMath.ZeroTolerance || turns <= 0) return null;
        var dir = axis / len;
        var perp = Vector3d.CrossProduct(dir, Math.Abs(dir.Z) < 0.9 ? Vector3d.ZAxis : Vector3d.XAxis);
        perp.Unitize();
        return NurbsCurve.CreateSpiral(start, dir, start + perp * radius0, len / turns, turns, radius0, radius1);
    }

    private static List<Curve> LoadCurves(RhinoDoc doc, IEnumerable<string> ids)
    {
        var list = new List<Curve>();
        foreach (var id in ids)
        {
            if (RhinoUiDispatcher.FindObject(doc, id)?.Geometry is Curve c) list.Add(c);
        }
        return list;
    }
}
