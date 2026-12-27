using System.Drawing;
using System.Globalization;
using System.Text.Json;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace RhinoAgent.Plugin.Bridge;

internal static class RhinoUiDispatcher
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static Task<T> RunOnUiAsync<T>(Func<RhinoDoc, T> action, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        RhinoApp.InvokeOnUiThread(() =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }
            try
            {
                var doc = RhinoDoc.ActiveDoc
                    ?? throw new InvalidOperationException("No active Rhino document.");
                tcs.TrySetResult(action(doc));
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        return tcs.Task;
    }

    public static Task<T> RunWithUndoAsync<T>(string undoName, Func<RhinoDoc, T> action, CancellationToken ct = default)
    {
        return RunOnUiAsync(doc =>
        {
            var undoSerial = doc.BeginUndoRecord(undoName);
            try
            {
                var result = action(doc);
                doc.Views.Redraw();
                return result;
            }
            finally
            {
                if (undoSerial > 0)
                {
                    doc.EndUndoRecord(undoSerial);
                }
            }
        }, ct);
    }

    public static string ToJson(object payload) => JsonSerializer.Serialize(payload, JsonOptions);

    public static string ErrorJson(string error) => ToJson(new { success = false, error });

    public static ObjectAttributes BuildAttributes(RhinoDoc doc, string? layerName, string? objName)
    {
        var attrs = doc.CreateDefaultAttributes();
        if (!string.IsNullOrWhiteSpace(layerName))
        {
            var idx = EnsureLayer(doc, layerName.Trim());
            if (idx >= 0) attrs.LayerIndex = idx;
        }
        if (!string.IsNullOrWhiteSpace(objName))
        {
            attrs.Name = objName.Trim();
        }
        return attrs;
    }

    public static int EnsureLayer(RhinoDoc doc, string layerPath)
    {
        var existing = doc.Layers.FindByFullPath(layerPath, -1);
        if (existing >= 0) return existing;

        var parts = layerPath.Split("::", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var parentId = Guid.Empty;
        var currentIndex = -1;

        foreach (var part in parts)
        {
            var found = doc.Layers.FirstOrDefault(l =>
                !l.IsDeleted &&
                l.ParentLayerId == parentId &&
                string.Equals(l.Name, part, StringComparison.OrdinalIgnoreCase));

            if (found != null)
            {
                currentIndex = found.Index;
                parentId = found.Id;
                continue;
            }

            var newLayer = new Layer { Name = part };
            if (parentId != Guid.Empty) newLayer.ParentLayerId = parentId;
            currentIndex = doc.Layers.Add(newLayer);
            if (currentIndex < 0) return -1;
            parentId = doc.Layers[currentIndex].Id;
        }

        return currentIndex;
    }

    public static RhinoObject? FindObject(RhinoDoc doc, string idStr)
    {
        return Guid.TryParse(idStr, out var id) ? doc.Objects.FindId(id) : null;
    }

    public static Brep? TryAsBrep(GeometryBase? geom)
    {
        return geom switch
        {
            Brep b => b.DuplicateBrep(),
            Extrusion ext => ext.ToBrep(),
            Surface srf => srf.ToBrep(),
            _ => null
        };
    }

    public static Point3d ReadPoint3d(JsonElement root, string propName, Point3d fallback)
    {
        if (!TryGetProp(root, propName, out var el) || el.ValueKind != JsonValueKind.Array || el.GetArrayLength() < 2)
            return fallback;
        var x = el[0].GetDouble();
        var y = el[1].GetDouble();
        var z = el.GetArrayLength() >= 3 ? el[2].GetDouble() : 0.0;
        return new Point3d(x, y, z);
    }

    public static Vector3d ReadVector3d(JsonElement root, string propName, Vector3d fallback)
    {
        if (!TryGetProp(root, propName, out var el) || el.ValueKind != JsonValueKind.Array || el.GetArrayLength() < 2)
            return fallback;
        var x = el[0].GetDouble();
        var y = el[1].GetDouble();
        var z = el.GetArrayLength() >= 3 ? el[2].GetDouble() : 0.0;
        return new Vector3d(x, y, z);
    }

    public static List<Point3d> ReadPointList(JsonElement root, string propName)
    {
        var list = new List<Point3d>();
        if (!TryGetProp(root, propName, out var el) || el.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() >= 2)
            {
                list.Add(new Point3d(
                    item[0].GetDouble(),
                    item[1].GetDouble(),
                    item.GetArrayLength() >= 3 ? item[2].GetDouble() : 0.0));
            }
        }
        return list;
    }

    public static double ReadDouble(JsonElement root, string propName, double fallback)
        => TryGetProp(root, propName, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetDouble() : fallback;

    public static int ReadInt(JsonElement root, string propName, int fallback)
        => TryGetProp(root, propName, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetInt32() : fallback;

    public static bool ReadBool(JsonElement root, string propName, bool fallback)
    {
        if (!TryGetProp(root, propName, out var el)) return fallback;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback
        };
    }

    public static string? ReadString(JsonElement root, string propName, string? fallback = null)
        => TryGetProp(root, propName, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : fallback;

    public static List<string> ReadStringArray(JsonElement root, string propName)
    {
        var list = new List<string>();
        if (!TryGetProp(root, propName, out var el) || el.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                list.Add(s);
        }
        return list;
    }

    public static bool TryGetProp(JsonElement root, string name, out JsonElement value)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in root.EnumerateObject())
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = p.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    public static Color ParseHexColor(string hex)
    {
        var clean = hex.Trim().TrimStart('#');
        if (clean.Length == 6 && int.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
        {
            return Color.FromArgb((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
        }
        throw new ArgumentException($"Invalid hex color '{hex}'. Expected format '#RRGGBB'.");
    }

    public static object SummarizeBoundingBox(BoundingBox bb)
    {
        if (!bb.IsValid) return new { valid = false };
        return new
        {
            valid = true,
            min = new[] { Math.Round(bb.Min.X, 4), Math.Round(bb.Min.Y, 4), Math.Round(bb.Min.Z, 4) },
            max = new[] { Math.Round(bb.Max.X, 4), Math.Round(bb.Max.Y, 4), Math.Round(bb.Max.Z, 4) },
            size = new[]
            {
                Math.Round(bb.Max.X - bb.Min.X, 4),
                Math.Round(bb.Max.Y - bb.Min.Y, 4),
                Math.Round(bb.Max.Z - bb.Min.Z, 4)
            }
        };
    }
}
