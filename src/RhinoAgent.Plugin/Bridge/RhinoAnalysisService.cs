using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace RhinoAgent.Plugin.Bridge;

internal sealed class RhinoAnalysisService
{
    public Task<string> AnalyzeGeometryAsync(string[] objectIds, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(doc =>
        {
            var targets = new List<RhinoObject>();
            if (objectIds.Length > 0)
            {
                foreach (var id in objectIds)
                {
                    var o = RhinoUiDispatcher.FindObject(doc, id);
                    if (o != null) targets.Add(o);
                }
            }
            else
            {
                targets.AddRange(doc.Objects.GetSelectedObjects(false, false));
            }

            if (targets.Count == 0)
                return RhinoUiDispatcher.ErrorJson("No target or selected objects to analyze.");

            var reports = new List<object>();
            foreach (var obj in targets)
            {
                var geom = obj.Geometry;
                var bb = geom.GetBoundingBox(true);
                var brep = RhinoUiDispatcher.TryAsBrep(geom);

                double? volume = null;
                double? area = null;
                double[]? centroid = null;
                double[]? inertiaCentroid = null;
                bool? isSolid = null;
                bool? isManifold = null;
                int? faceCount = null;
                int? edgeCount = null;
                int? nakedEdgeCount = null;
                int? nonManifoldEdgeCount = null;

                if (brep != null)
                {
                    isSolid = brep.IsSolid;
                    isManifold = brep.IsManifold;
                    faceCount = brep.Faces.Count;
                    edgeCount = brep.Edges.Count;
                    nakedEdgeCount = brep.Edges.Count(e => e.Valence == EdgeAdjacency.Naked);
                    nonManifoldEdgeCount = brep.Edges.Count(e => e.Valence == EdgeAdjacency.NonManifold);

                    var amp = AreaMassProperties.Compute(brep);
                    if (amp != null)
                    {
                        area = Math.Round(amp.Area, 6);
                        centroid = [Math.Round(amp.Centroid.X, 4), Math.Round(amp.Centroid.Y, 4), Math.Round(amp.Centroid.Z, 4)];
                    }

                    if (brep.IsSolid)
                    {
                        var vmp = VolumeMassProperties.Compute(brep, true, true, true, true);
                        if (vmp != null)
                        {
                            volume = Math.Round(vmp.Volume, 6);
                            centroid = [Math.Round(vmp.Centroid.X, 4), Math.Round(vmp.Centroid.Y, 4), Math.Round(vmp.Centroid.Z, 4)];
                            var moi = vmp.CentroidCoordinatesMomentsOfInertia;
                            inertiaCentroid = [Math.Round(moi.X, 4), Math.Round(moi.Y, 4), Math.Round(moi.Z, 4)];
                        }
                    }
                }
                else if (geom is Mesh mesh)
                {
                    isSolid = mesh.IsClosed;
                    isManifold = mesh.IsManifold(true, out _, out _);
                    faceCount = mesh.Faces.Count;
                    var amp = AreaMassProperties.Compute(mesh);
                    if (amp != null) area = Math.Round(amp.Area, 6);
                    if (mesh.IsClosed)
                    {
                        var vmp = VolumeMassProperties.Compute(mesh, true, true, true, true);
                        if (vmp != null)
                        {
                            volume = Math.Round(vmp.Volume, 6);
                            centroid = [Math.Round(vmp.Centroid.X, 4), Math.Round(vmp.Centroid.Y, 4), Math.Round(vmp.Centroid.Z, 4)];
                            var moi = vmp.CentroidCoordinatesMomentsOfInertia;
                            inertiaCentroid = [Math.Round(moi.X, 4), Math.Round(moi.Y, 4), Math.Round(moi.Z, 4)];
                        }
                    }
                }
                else if (geom is Curve crv)
                {
                    var len = Math.Round(crv.GetLength(), 6);
                    reports.Add(new
                    {
                        id = obj.Id.ToString(),
                        name = obj.Attributes.Name ?? string.Empty,
                        type = obj.ObjectType.ToString(),
                        length = len,
                        isClosed = crv.IsClosed,
                        isPlanar = crv.IsPlanar(),
                        degree = crv.Degree,
                        boundingBox = RhinoUiDispatcher.SummarizeBoundingBox(bb)
                    });
                    continue;
                }

                reports.Add(new
                {
                    id = obj.Id.ToString(),
                    name = obj.Attributes.Name ?? string.Empty,
                    type = obj.ObjectType.ToString(),
                    units = doc.ModelUnitSystem.ToString(),
                    isSolid,
                    isManifold,
                    faceCount,
                    edgeCount,
                    nakedEdgeCount,
                    nonManifoldEdgeCount,
                    area,
                    volume,
                    centroid,
                    centroidMomentsOfInertia = inertiaCentroid,
                    boundingBox = RhinoUiDispatcher.SummarizeBoundingBox(bb)
                });
            }

            return RhinoUiDispatcher.ToJson(new { success = true, reports });
        }, ct);
    }

    public Task<string> AnalyzeSurfaceCurvatureAsync(string objectId, int sampleGridU, int sampleGridV, double[]? draftDirection, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(doc =>
        {
            var brep = RhinoUiDispatcher.TryAsBrep(RhinoUiDispatcher.FindObject(doc, objectId)?.Geometry);
            if (brep == null)
                return RhinoUiDispatcher.ErrorJson($"Object '{objectId}' is not a Surface, Brep, or Extrusion.");

            var nu = Math.Clamp(sampleGridU, 2, 40);
            var nv = Math.Clamp(sampleGridV, 2, 40);

            Vector3d pull = Vector3d.Unset;
            if (draftDirection is { Length: >= 3 })
            {
                pull = new Vector3d(draftDirection[0], draftDirection[1], draftDirection[2]);
                if (!pull.Unitize()) pull = Vector3d.Unset;
            }

            double minGaussian = double.PositiveInfinity, maxGaussian = double.NegativeInfinity;
            double minMean = double.PositiveInfinity, maxMean = double.NegativeInfinity;
            double minRadius = double.PositiveInfinity;
            double minDraftDeg = double.PositiveInfinity, maxDraftDeg = double.NegativeInfinity;
            int totalSamples = 0, undercutSamples = 0;

            foreach (var face in brep.Faces)
            {
                var du = face.Domain(0);
                var dv = face.Domain(1);
                for (var iu = 0; iu <= nu; iu++)
                {
                    var u = du.ParameterAt((double)iu / nu);
                    for (var iv = 0; iv <= nv; iv++)
                    {
                        var v = dv.ParameterAt((double)iv / nv);
                        if (!face.IsPointOnFace(u, v).Equals(PointFaceRelation.Exterior))
                        {
                            var curv = face.CurvatureAt(u, v);
                            if (curv == null) continue;
                            totalSamples++;
                            minGaussian = Math.Min(minGaussian, curv.Gaussian);
                            maxGaussian = Math.Max(maxGaussian, curv.Gaussian);
                            minMean = Math.Min(minMean, curv.Mean);
                            maxMean = Math.Max(maxMean, curv.Mean);

                            var maxKappa = Math.Max(Math.Abs(curv.Kappa(0)), Math.Abs(curv.Kappa(1)));
                            if (maxKappa > 1e-9)
                            {
                                minRadius = Math.Min(minRadius, 1.0 / maxKappa);
                            }

                            if (pull.IsValid)
                            {
                                var n = curv.Normal;
                                if (face.OrientationIsReversed) n.Reverse();
                                var dot = Math.Clamp(Vector3d.Multiply(n, pull), -1.0, 1.0);
                                var draftDeg = 90.0 - RhinoMath.ToDegrees(Math.Acos(dot));
                                minDraftDeg = Math.Min(minDraftDeg, draftDeg);
                                maxDraftDeg = Math.Max(maxDraftDeg, draftDeg);
                                if (draftDeg < -0.05) undercutSamples++;
                            }
                        }
                    }
                }
            }

            if (totalSamples == 0)
                return RhinoUiDispatcher.ErrorJson("No interior surface samples evaluated.");

            return RhinoUiDispatcher.ToJson(new
            {
                success = true,
                objectId,
                faceCount = brep.Faces.Count,
                sampleCount = totalSamples,
                minGaussianCurvature = Math.Round(minGaussian, 6),
                maxGaussianCurvature = Math.Round(maxGaussian, 6),
                minMeanCurvature = Math.Round(minMean, 6),
                maxMeanCurvature = Math.Round(maxMean, 6),
                minCurvatureRadius = double.IsInfinity(minRadius) ? (double?)null : Math.Round(minRadius, 4),
                draftAnalysis = pull.IsValid ? new
                {
                    pullDirection = new[] { Math.Round(pull.X, 4), Math.Round(pull.Y, 4), Math.Round(pull.Z, 4) },
                    minDraftAngleDeg = Math.Round(minDraftDeg, 3),
                    maxDraftAngleDeg = Math.Round(maxDraftDeg, 3),
                    undercutSampleCount = undercutSamples,
                    undercutPercent = Math.Round(100.0 * undercutSamples / totalSamples, 2)
                } : null
            });
        }, ct);
    }

    public Task<string> CheckClearanceAndClashAsync(string[] groupAIds, string[] groupBIds, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(doc =>
        {
            var groupA = groupAIds.Select(id => RhinoUiDispatcher.FindObject(doc, id)).Where(o => o != null).Cast<RhinoObject>().ToList();
            var groupB = groupBIds.Select(id => RhinoUiDispatcher.FindObject(doc, id)).Where(o => o != null).Cast<RhinoObject>().ToList();
            if (groupA.Count == 0 || groupB.Count == 0)
                return RhinoUiDispatcher.ErrorJson("Both groupAIds and groupBIds must contain valid object IDs.");

            var tol = doc.ModelAbsoluteTolerance;
            var clashes = new List<object>();
            var minDist = double.PositiveInfinity;
            string? closestPair = null;

            foreach (var a in groupA)
            {
                var bbA = a.Geometry.GetBoundingBox(true);
                foreach (var b in groupB)
                {
                    if (a.Id == b.Id) continue;
                    var bbB = b.Geometry.GetBoundingBox(true);
                    var brepA = RhinoUiDispatcher.TryAsBrep(a.Geometry);
                    var brepB = RhinoUiDispatcher.TryAsBrep(b.Geometry);

                    if (brepA != null && brepB != null)
                    {
                        var inter = Brep.CreateBooleanIntersection(brepA, brepB, tol);
                        if (inter != null && inter.Length > 0)
                        {
                            var clashVol = inter.Sum(x => VolumeMassProperties.Compute(x)?.Volume ?? 0);
                            if (clashVol > tol * tol * tol)
                            {
                                clashes.Add(new
                                {
                                    objectA = a.Id.ToString(),
                                    objectB = b.Id.ToString(),
                                    clashVolume = Math.Round(clashVol, 6)
                                });
                                minDist = 0;
                                closestPair = $"{a.Id} <-> {b.Id}";
                                continue;
                            }
                        }
                    }

                    // Sample closest points on mesh/brep vertices to estimate minimum clearance
                    var dist = EstimateMinDistance(a.Geometry, b.Geometry, bbA, bbB);
                    if (dist < minDist)
                    {
                        minDist = dist;
                        closestPair = $"{a.Id} <-> {b.Id}";
                    }
                }
            }

            return RhinoUiDispatcher.ToJson(new
            {
                success = true,
                units = doc.ModelUnitSystem.ToString(),
                hasClash = clashes.Count > 0,
                clashCount = clashes.Count,
                clashes,
                estimatedMinClearance = double.IsInfinity(minDist) ? (double?)null : Math.Round(minDist, 4),
                closestPair
            });
        }, ct);
    }

    private static double EstimateMinDistance(GeometryBase a, GeometryBase b, BoundingBox bbA, BoundingBox bbB)
    {
        var ptsA = ExtractSamplePoints(a);
        var ptsB = ExtractSamplePoints(b);
        if (ptsA.Count == 0 || ptsB.Count == 0)
        {
            return bbA.Center.DistanceTo(bbB.Center);
        }

        double best = double.PositiveInfinity;
        var brepB = RhinoUiDispatcher.TryAsBrep(b);
        foreach (var pt in ptsA)
        {
            if (brepB != null)
            {
                var cp = brepB.ClosestPoint(pt);
                best = Math.Min(best, pt.DistanceTo(cp));
            }
            else if (b is Curve crvB)
            {
                if (crvB.ClosestPoint(pt, out var t))
                    best = Math.Min(best, pt.DistanceTo(crvB.PointAt(t)));
            }
            else
            {
                foreach (var pb in ptsB)
                    best = Math.Min(best, pt.DistanceTo(pb));
            }
        }
        return best;
    }

    private static List<Point3d> ExtractSamplePoints(GeometryBase g)
    {
        var pts = new List<Point3d>();
        switch (g)
        {
            case Brep brep:
                foreach (var v in brep.Vertices.Take(80)) pts.Add(v.Location);
                foreach (var f in brep.Faces.Take(20))
                {
                    pts.Add(f.PointAt(f.Domain(0).Mid, f.Domain(1).Mid));
                }
                break;
            case Extrusion ext:
                var b = ext.ToBrep();
                if (b != null) return ExtractSamplePoints(b);
                break;
            case Curve crv:
                for (var i = 0; i <= 20; i++)
                    pts.Add(crv.PointAtNormalizedLength(i / 20.0));
                break;
            case Mesh mesh:
                var step = Math.Max(1, mesh.Vertices.Count / 100);
                for (var i = 0; i < mesh.Vertices.Count; i += step)
                    pts.Add(mesh.Vertices[i]);
                break;
            case Rhino.Geometry.Point p:
                pts.Add(p.Location);
                break;
        }
        return pts;
    }
}
