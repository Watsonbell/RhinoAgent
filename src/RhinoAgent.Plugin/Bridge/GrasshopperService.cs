using System.Drawing;
using System.Reflection;
using System.Text.Json;
using Grasshopper;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Special;
using Grasshopper.Plugin;
using Rhino;
using Rhino.DocObjects;
using RhinoAgent.Core.Bridge;

namespace RhinoAgent.Plugin.Bridge;

internal sealed class GrasshopperService
{
    private static readonly Guid GrasshopperPluginGuid = new("b45a29b1-4343-4035-989e-044e8580d9cf");

    private static GH_RhinoScriptInterface EnsureGrasshopperLoaded(bool showEditor = false)
    {
        var pluginObj = RhinoApp.GetPlugInObject(GrasshopperPluginGuid) as GH_RhinoScriptInterface
            ?? throw new InvalidOperationException("Grasshopper plugin could not be loaded in Rhino 8.");

        if (!pluginObj.IsEditorLoaded())
        {
            pluginObj.DisableBanner();
            pluginObj.LoadEditor();
        }
        if (showEditor && !pluginObj.IsEditorVisible())
        {
            pluginObj.ShowEditor();
        }
        return pluginObj;
    }

    private static GH_Document EnsureActiveDocument(bool showEditor = false)
    {
        EnsureGrasshopperLoaded(showEditor);
        var doc = Instances.ActiveCanvas?.Document;
        if (doc == null && Instances.DocumentServer.DocumentCount > 0)
        {
            doc = Instances.DocumentServer[0];
        }
        if (doc == null)
        {
            doc = new GH_Document();
            Instances.DocumentServer.AddDocument(doc);
            if (Instances.ActiveCanvas != null)
            {
                Instances.ActiveCanvas.Document = doc;
            }
        }
        return doc;
    }

    public Task<string> GetStatusAsync(CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(_ =>
        {
            var pluginObj = RhinoApp.GetPlugInObject(GrasshopperPluginGuid) as GH_RhinoScriptInterface;
            var isLoaded = pluginObj != null && pluginObj.IsEditorLoaded();
            var doc = isLoaded ? Instances.ActiveCanvas?.Document : null;

            if (doc == null)
            {
                return RhinoUiDispatcher.ToJson(new
                {
                    success = true,
                    editorLoaded = isLoaded,
                    editorVisible = pluginObj?.IsEditorVisible() ?? false,
                    hasActiveDocument = false,
                    loadedComponentProxies = Instances.IsComponentServer ? Instances.ComponentServer.ObjectProxies.Count : 0
                });
            }

            var diagnostics = CollectDiagnostics(doc);
            return RhinoUiDispatcher.ToJson(new
            {
                success = true,
                editorLoaded = isLoaded,
                editorVisible = pluginObj?.IsEditorVisible() ?? false,
                hasActiveDocument = true,
                documentFilePath = doc.FilePath ?? string.Empty,
                objectCount = doc.ObjectCount,
                enabled = doc.Enabled,
                errorCount = diagnostics.Errors.Count,
                warningCount = diagnostics.Warnings.Count,
                errors = diagnostics.Errors,
                warnings = diagnostics.Warnings
            });
        }, ct);
    }

    public Task<string> OpenOrNewAsync(string action, string? filePath, bool showEditor, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(_ =>
        {
            var gh = EnsureGrasshopperLoaded(showEditor);
            var act = action.Trim().ToLowerInvariant();
            if (act == "open")
            {
                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                    return RhinoUiDispatcher.ErrorJson($"Grasshopper file not found: '{filePath}'.");
                var ok = gh.OpenDocument(filePath);
                return RhinoUiDispatcher.ToJson(new
                {
                    success = ok,
                    action = "open",
                    filePath,
                    objectCount = Instances.ActiveCanvas?.Document?.ObjectCount ?? 0
                });
            }

            var doc = new GH_Document();
            Instances.DocumentServer.AddDocument(doc);
            if (Instances.ActiveCanvas != null)
            {
                Instances.ActiveCanvas.Document = doc;
            }
            if (showEditor) gh.ShowEditor();

            return RhinoUiDispatcher.ToJson(new
            {
                success = true,
                action = "new",
                documentId = doc.DocumentID.ToString()
            });
        }, ct);
    }

    public Task<string> SearchComponentsAsync(string query, int limit, bool includeParams, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(_ =>
        {
            EnsureGrasshopperLoaded(false);
            var server = Instances.ComponentServer;
            var q = (query ?? string.Empty).Trim();
            var cap = Math.Clamp(limit, 1, 50);

            var scored = new List<(int Score, IGH_ObjectProxy Proxy)>();
            foreach (var proxy in server.ObjectProxies)
            {
                if (proxy.Obsolete) continue;
                var name = proxy.Desc.Name ?? string.Empty;
                var nick = proxy.Desc.NickName ?? string.Empty;
                var cat = proxy.Desc.Category ?? string.Empty;
                var sub = proxy.Desc.SubCategory ?? string.Empty;
                var desc = proxy.Desc.Description ?? string.Empty;

                var score = 0;
                if (string.IsNullOrEmpty(q))
                {
                    score = 1;
                }
                else if (name.Equals(q, StringComparison.OrdinalIgnoreCase) || nick.Equals(q, StringComparison.OrdinalIgnoreCase))
                {
                    score = 100;
                }
                else if (name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                {
                    score = 80;
                }
                else if (name.Contains(q, StringComparison.OrdinalIgnoreCase) || nick.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    score = 60;
                }
                else if (cat.Contains(q, StringComparison.OrdinalIgnoreCase) || sub.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    score = 35;
                }
                else if (desc.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    score = 20;
                }

                if (score <= 0) continue;
                if (proxy.Exposure == GH_Exposure.hidden) score -= 15;
                if (score > 0) scored.Add((score, proxy));
            }

            var top = scored
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Proxy.Desc.Name)
                .Take(cap)
                .ToList();

            var results = new List<object>();
            foreach (var item in top)
            {
                var p = item.Proxy;
                object? inputs = null;
                object? outputs = null;

                if (includeParams)
                {
                    try
                    {
                        var inst = p.CreateInstance();
                        if (inst is IGH_Component comp)
                        {
                            inputs = comp.Params.Input.Select((ip, idx) => new
                            {
                                index = idx,
                                name = ip.Name,
                                nickName = ip.NickName,
                                type = ip.TypeName,
                                access = ip.Access.ToString(),
                                optional = ip.Optional
                            }).ToList();
                            outputs = comp.Params.Output.Select((op, idx) => new
                            {
                                index = idx,
                                name = op.Name,
                                nickName = op.NickName,
                                type = op.TypeName
                            }).ToList();
                        }
                    }
                    catch { }
                }

                results.Add(new
                {
                    guid = p.Guid.ToString(),
                    name = p.Desc.Name,
                    nickName = p.Desc.NickName,
                    category = p.Desc.Category,
                    subCategory = p.Desc.SubCategory,
                    description = p.Desc.Description,
                    isComponent = p.Kind == GH_ObjectType.CompiledObject,
                    inputs,
                    outputs
                });
            }

            return RhinoUiDispatcher.ToJson(new { success = true, query, count = results.Count, components = results });
        }, ct);
    }

    public Task<string> GetCanvasSummaryAsync(bool includeOutputPreview, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(_ =>
        {
            var doc = EnsureActiveDocument(false);
            var nodes = new List<object>();

            foreach (var obj in doc.Objects)
            {
                var pos = obj.Attributes?.Pivot ?? PointF.Empty;
                if (obj is GH_NumberSlider slider)
                {
                    nodes.Add(new
                    {
                        id = obj.InstanceGuid.ToString(),
                        kind = "NumberSlider",
                        name = obj.Name,
                        nickName = obj.NickName,
                        x = Math.Round(pos.X, 1),
                        y = Math.Round(pos.Y, 1),
                        value = slider.CurrentValue,
                        min = slider.Slider.Minimum,
                        max = slider.Slider.Maximum,
                        decimals = slider.Slider.DecimalPlaces,
                        targets = slider.Recipients.Select(r => new { componentId = r.Attributes?.GetTopLevel?.DocObject?.InstanceGuid.ToString(), param = r.Name }).ToList()
                    });
                }
                else if (obj is GH_Panel panel)
                {
                    nodes.Add(new
                    {
                        id = obj.InstanceGuid.ToString(),
                        kind = "Panel",
                        name = obj.Name,
                        nickName = obj.NickName,
                        x = Math.Round(pos.X, 1),
                        y = Math.Round(pos.Y, 1),
                        text = panel.UserText,
                        sources = panel.Sources.Select(s => new { componentId = s.Attributes?.GetTopLevel?.DocObject?.InstanceGuid.ToString(), param = s.Name }).ToList()
                    });
                }
                else if (obj is IGH_Component comp)
                {
                    nodes.Add(new
                    {
                        id = comp.InstanceGuid.ToString(),
                        kind = "Component",
                        componentGuid = comp.ComponentGuid.ToString(),
                        name = comp.Name,
                        nickName = comp.NickName,
                        x = Math.Round(pos.X, 1),
                        y = Math.Round(pos.Y, 1),
                        runtimeLevel = comp.RuntimeMessageLevel.ToString(),
                        errors = comp.RuntimeMessages(GH_RuntimeMessageLevel.Error),
                        warnings = comp.RuntimeMessages(GH_RuntimeMessageLevel.Warning),
                        inputs = comp.Params.Input.Select((ip, idx) => new
                        {
                            index = idx,
                            name = ip.Name,
                            nickName = ip.NickName,
                            sources = ip.Sources.Select(s => new
                            {
                                sourceId = (s.Attributes?.GetTopLevel?.DocObject?.InstanceGuid ?? s.InstanceGuid).ToString(),
                                sourceParam = s.Name
                            }).ToList()
                        }).ToList(),
                        outputs = comp.Params.Output.Select((op, idx) => new
                        {
                            index = idx,
                            name = op.Name,
                            nickName = op.NickName,
                            dataCount = op.VolatileDataCount,
                            preview = includeOutputPreview ? SummarizeVolatileData(op) : null
                        }).ToList()
                    });
                }
                else if (obj is IGH_Param param)
                {
                    nodes.Add(new
                    {
                        id = param.InstanceGuid.ToString(),
                        kind = "Param",
                        name = param.Name,
                        nickName = param.NickName,
                        x = Math.Round(pos.X, 1),
                        y = Math.Round(pos.Y, 1),
                        dataCount = param.VolatileDataCount,
                        sources = param.Sources.Select(s => new
                        {
                            sourceId = (s.Attributes?.GetTopLevel?.DocObject?.InstanceGuid ?? s.InstanceGuid).ToString(),
                            sourceParam = s.Name
                        }).ToList()
                    });
                }
            }

            return RhinoUiDispatcher.ToJson(new
            {
                success = true,
                objectCount = nodes.Count,
                nodes
            });
        }, ct);
    }

    public Task<string> AddComponentAsync(string nameOrGuid, double x, double y, string? nickname, string? sliderInitJson, string? panelText, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(_ =>
        {
            var doc = EnsureActiveDocument(true);
            var key = nameOrGuid.Trim();

            IGH_DocumentObject? created = null;
            if (key.Equals("Number Slider", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Slider", StringComparison.OrdinalIgnoreCase))
            {
                var slider = new GH_NumberSlider();
                slider.CreateAttributes();
                if (!string.IsNullOrWhiteSpace(sliderInitJson))
                {
                    using var sDoc = JsonDocument.Parse(sliderInitJson);
                    var s = sDoc.RootElement;
                    var min = (decimal)RhinoUiDispatcher.ReadDouble(s, "min", 0);
                    var max = (decimal)RhinoUiDispatcher.ReadDouble(s, "max", 100);
                    var val = (decimal)RhinoUiDispatcher.ReadDouble(s, "value", (double)(min + max) / 2.0);
                    var decimals = RhinoUiDispatcher.ReadInt(s, "decimals", 1);

                    slider.Slider.DecimalPlaces = Math.Clamp(decimals, 0, 6);
                    slider.Slider.Type = decimals == 0
                        ? Grasshopper.GUI.Base.GH_SliderAccuracy.Integer
                        : Grasshopper.GUI.Base.GH_SliderAccuracy.Float;
                    slider.Slider.Minimum = min;
                    slider.Slider.Maximum = Math.Max(max, min + 1);
                    slider.SetSliderValue(Math.Clamp(val, slider.Slider.Minimum, slider.Slider.Maximum));
                }
                created = slider;
            }
            else if (key.Equals("Panel", StringComparison.OrdinalIgnoreCase))
            {
                var panel = new GH_Panel();
                panel.CreateAttributes();
                if (panelText != null) panel.SetUserText(panelText);
                created = panel;
            }
            else
            {
                var proxy = ResolveProxy(key);
                if (proxy == null)
                    return RhinoUiDispatcher.ErrorJson($"Grasshopper component '{nameOrGuid}' not found. Call gh_search_components first.");
                created = proxy.CreateInstance();
                created.CreateAttributes();
            }

            if (!string.IsNullOrWhiteSpace(nickname)) created.NickName = nickname.Trim();
            created.Attributes.Pivot = new PointF((float)x, (float)y);
            doc.AddObject(created, false);
            doc.NewSolution(false);
            Instances.RedrawCanvas();

            var inputs = (created as IGH_Component)?.Params.Input.Select((p, i) => new { index = i, name = p.Name, nickName = p.NickName }).ToList();
            var outputs = (created as IGH_Component)?.Params.Output.Select((p, i) => new { index = i, name = p.Name, nickName = p.NickName }).ToList();

            return RhinoUiDispatcher.ToJson(new
            {
                success = true,
                id = created.InstanceGuid.ToString(),
                name = created.Name,
                nickName = created.NickName,
                inputs,
                outputs
            });
        }, ct);
    }

    public Task<string> AddScriptComponentAsync(
        string language,
        string code,
        double x,
        double y,
        string? nickname,
        GhScriptParamSpec[] inputs,
        GhScriptParamSpec[] outputs,
        CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(_ =>
        {
            var doc = EnsureActiveDocument(true);
            var lang = language.Trim().ToLowerInvariant();
            var proxy = FindScriptProxy(lang);
            if (proxy == null)
                return RhinoUiDispatcher.ErrorJson($"Script component for '{language}' not found in ComponentServer.");

            var obj = proxy.CreateInstance();
            if (obj is not IGH_Component comp)
                return RhinoUiDispatcher.ErrorJson("Instantiated script object is not an IGH_Component.");

            comp.CreateAttributes();
            comp.Attributes.Pivot = new PointF((float)x, (float)y);
            if (!string.IsNullOrWhiteSpace(nickname)) comp.NickName = nickname.Trim();

            var compType = comp.GetType();
            var varComp = comp as IGH_VariableParameterComponent;

            if (varComp != null)
            {
                while (comp.Params.Input.Count > 0)
                    comp.Params.UnregisterInputParameter(comp.Params.Input[^1], true);

                for (var i = 0; i < inputs.Length; i++)
                {
                    var spec = inputs[i];
                    var param = varComp.CreateParameter(GH_ParameterSide.Input, i);
                    ConfigureScriptParam(param, spec, isInput: true);
                    comp.Params.RegisterInputParam(param, i);
                }

                // Preserve standard 'out' output if present, or rebuild outputs cleanly
                while (comp.Params.Output.Count > 0)
                    comp.Params.UnregisterOutputParameter(comp.Params.Output[^1], true);

                for (var i = 0; i < outputs.Length; i++)
                {
                    var spec = outputs[i];
                    var param = varComp.CreateParameter(GH_ParameterSide.Output, i);
                    ConfigureScriptParam(param, spec, isInput: false);
                    comp.Params.RegisterOutputParam(param, i);
                }

                varComp.VariableParameterMaintenance();
            }

            // Set script source on Rhino 8 BaseScriptComponent<,> (SetSource) or legacy GhPython/C# (Code / ScriptSource)
            var setSource = compType.GetMethod("SetSource", BindingFlags.Public | BindingFlags.Instance, [typeof(string)]);
            if (setSource != null)
            {
                setSource.Invoke(comp, [code]);
            }
            else
            {
                var codeProp = compType.GetProperty("Code", BindingFlags.Public | BindingFlags.Instance);
                if (codeProp != null && codeProp.CanWrite)
                {
                    codeProp.SetValue(comp, code);
                }
                else
                {
                    var scriptSrcProp = compType.GetProperty("ScriptSource", BindingFlags.Public | BindingFlags.Instance);
                    var srcObj = scriptSrcProp?.GetValue(comp);
                    srcObj?.GetType().GetProperty("ScriptCode")?.SetValue(srcObj, code);
                }
            }

            doc.AddObject(comp, false);
            doc.NewSolution(false);
            Instances.RedrawCanvas();

            var diagnostics = CollectDiagnosticsForObject(comp);
            return RhinoUiDispatcher.ToJson(new
            {
                success = true,
                id = comp.InstanceGuid.ToString(),
                name = comp.Name,
                nickName = comp.NickName,
                inputs = comp.Params.Input.Select((p, i) => new { index = i, name = p.Name, nickName = p.NickName }).ToList(),
                outputs = comp.Params.Output.Select((p, i) => new { index = i, name = p.Name, nickName = p.NickName }).ToList(),
                errors = diagnostics.Errors,
                warnings = diagnostics.Warnings
            });
        }, ct);
    }

    public Task<string> ConnectManyAsync(GhConnectionSpec[] connections, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(_ =>
        {
            var doc = EnsureActiveDocument(false);
            var results = new List<object>();

            foreach (var edge in connections)
            {
                if (!Guid.TryParse(edge.SourceId, out var srcGuid) || !Guid.TryParse(edge.TargetId, out var dstGuid))
                {
                    results.Add(new { ok = false, edge, error = "Invalid GUID format." });
                    continue;
                }

                var srcObj = doc.FindObject(srcGuid, true);
                var dstObj = doc.FindObject(dstGuid, true);
                if (srcObj == null || dstObj == null)
                {
                    results.Add(new { ok = false, edge, error = "Source or target object not found on canvas." });
                    continue;
                }

                var srcParam = ResolveParam(srcObj, edge.SourceParam, isOutput: true);
                var dstParam = ResolveParam(dstObj, edge.TargetParam, isOutput: false);
                if (srcParam == null || dstParam == null)
                {
                    results.Add(new { ok = false, edge, error = $"Could not resolve port '{edge.SourceParam}' -> '{edge.TargetParam}'." });
                    continue;
                }

                if (edge.ClearExisting) dstParam.RemoveAllSources();
                dstParam.AddSource(srcParam);
                results.Add(new { ok = true, source = $"{srcObj.NickName}.{srcParam.Name}", target = $"{dstObj.NickName}.{dstParam.Name}" });
            }

            doc.NewSolution(false);
            Instances.RedrawCanvas();
            var diag = CollectDiagnostics(doc);

            return RhinoUiDispatcher.ToJson(new
            {
                success = true,
                connections = results,
                errorCount = diag.Errors.Count,
                errors = diag.Errors,
                warnings = diag.Warnings
            });
        }, ct);
    }

    public Task<string> ModifyParamsAsync(string updatesJson, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(_ =>
        {
            var doc = EnsureActiveDocument(false);
            using var uDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(updatesJson) ? "[]" : updatesJson);
            if (uDoc.RootElement.ValueKind != JsonValueKind.Array)
                return RhinoUiDispatcher.ErrorJson("updatesJson must be a JSON array.");

            var updated = 0;
            foreach (var item in uDoc.RootElement.EnumerateArray())
            {
                var idStr = RhinoUiDispatcher.ReadString(item, "id") ?? string.Empty;
                if (!Guid.TryParse(idStr, out var id)) continue;
                var obj = doc.FindObject(id, true);
                if (obj is GH_NumberSlider slider)
                {
                    if (RhinoUiDispatcher.TryGetProp(item, "min", out var minEl) && minEl.ValueKind == JsonValueKind.Number)
                        slider.Slider.Minimum = (decimal)minEl.GetDouble();
                    if (RhinoUiDispatcher.TryGetProp(item, "max", out var maxEl) && maxEl.ValueKind == JsonValueKind.Number)
                        slider.Slider.Maximum = (decimal)maxEl.GetDouble();
                    if (RhinoUiDispatcher.TryGetProp(item, "value", out var valEl) && valEl.ValueKind == JsonValueKind.Number)
                    {
                        var v = (decimal)valEl.GetDouble();
                        slider.SetSliderValue(Math.Clamp(v, slider.Slider.Minimum, slider.Slider.Maximum));
                    }
                    updated++;
                }
                else if (obj is GH_Panel panel)
                {
                    var text = RhinoUiDispatcher.ReadString(item, "text");
                    if (text != null)
                    {
                        panel.SetUserText(text);
                        updated++;
                    }
                }
            }

            doc.NewSolution(false);
            Instances.RedrawCanvas();
            return RhinoUiDispatcher.ToJson(new { success = true, updatedCount = updated });
        }, ct);
    }

    public Task<string> SolveAndInspectAsync(bool expireAll, string[]? inspectIds, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(_ =>
        {
            var doc = EnsureActiveDocument(false);
            doc.NewSolution(expireAll);
            Instances.RedrawCanvas();

            var diag = CollectDiagnostics(doc);
            var previews = new List<object>();

            IEnumerable<IGH_DocumentObject> targets = (inspectIds is { Length: > 0 })
                ? inspectIds.Where(s => Guid.TryParse(s, out var _parsed))
                    .Select(s => doc.FindObject(Guid.Parse(s), true))
                    .Where(o => o != null)!
                : doc.Objects.OfType<IGH_Component>();

            foreach (var obj in targets)
            {
                if (obj is IGH_Component comp)
                {
                    previews.Add(new
                    {
                        id = comp.InstanceGuid.ToString(),
                        name = comp.Name,
                        nickName = comp.NickName,
                        outputs = comp.Params.Output.Select(op => new
                        {
                            name = op.Name,
                            count = op.VolatileDataCount,
                            branches = op.VolatileData.PathCount,
                            sample = SummarizeVolatileData(op)
                        }).ToList()
                    });
                }
                else if (obj is IGH_Param param)
                {
                    previews.Add(new
                    {
                        id = param.InstanceGuid.ToString(),
                        name = param.Name,
                        count = param.VolatileDataCount,
                        sample = SummarizeVolatileData(param)
                    });
                }
            }

            return RhinoUiDispatcher.ToJson(new
            {
                success = diag.Errors.Count == 0,
                errorCount = diag.Errors.Count,
                warningCount = diag.Warnings.Count,
                errors = diag.Errors,
                warnings = diag.Warnings,
                inspected = previews
            });
        }, ct);
    }

    public Task<string> BakeAsync(string[] objectIds, string? targetLayer, bool groupResult, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunWithUndoAsync("Agent GH Bake", rhinoDoc =>
        {
            var ghDoc = EnsureActiveDocument(false);
            var attrs = RhinoUiDispatcher.BuildAttributes(rhinoDoc, targetLayer, null);
            var allBakedIds = new List<Guid>();

            foreach (var idStr in objectIds)
            {
                if (!Guid.TryParse(idStr, out var ghId)) continue;
                var obj = ghDoc.FindObject(ghId, true);
                if (obj == null) continue;

                var tempIds = new List<Guid>();
                if (obj is IGH_BakeAwareObject bakeAware)
                {
                    bakeAware.BakeGeometry(rhinoDoc, attrs, tempIds);
                }
                else if (obj is IGH_Component comp)
                {
                    foreach (var op in comp.Params.Output)
                    {
                        if (op is IGH_BakeAwareObject opBake)
                        {
                            opBake.BakeGeometry(rhinoDoc, attrs, tempIds);
                        }
                    }
                }
                allBakedIds.AddRange(tempIds);
            }

            if (groupResult && allBakedIds.Count > 1)
            {
                rhinoDoc.Groups.Add(allBakedIds);
            }

            return RhinoUiDispatcher.ToJson(new
            {
                success = allBakedIds.Count > 0,
                bakedCount = allBakedIds.Count,
                layer = rhinoDoc.Layers[attrs.LayerIndex]?.FullPath ?? "Default",
                rhinoObjectIds = allBakedIds.Select(g => g.ToString()).ToList()
            });
        }, ct);
    }

    public Task<string> RemoveObjectsAsync(string[] objectIds, CancellationToken ct)
    {
        return RhinoUiDispatcher.RunOnUiAsync(_ =>
        {
            var doc = EnsureActiveDocument(false);
            var toRemove = new List<IGH_DocumentObject>();
            foreach (var s in objectIds)
            {
                if (Guid.TryParse(s, out var id))
                {
                    var o = doc.FindObject(id, true);
                    if (o != null) toRemove.Add(o);
                }
            }
            var removed = doc.RemoveObjects(toRemove, true);
            doc.NewSolution(false);
            Instances.RedrawCanvas();
            return RhinoUiDispatcher.ToJson(new { success = true, removedCount = removed });
        }, ct);
    }

    private static IGH_ObjectProxy? ResolveProxy(string nameOrGuid)
    {
        var server = Instances.ComponentServer;
        if (Guid.TryParse(nameOrGuid, out var guid))
        {
            var byGuid = server.EmitObjectProxy(guid);
            if (byGuid != null) return byGuid;
        }

        var exact = server.FindObjectByName(nameOrGuid, ignoreWhiteSpace: true, ignoreCapitalisation: true);
        if (exact != null && !exact.Obsolete) return exact;

        return server.ObjectProxies
            .Where(p => !p.Obsolete &&
                        (string.Equals(p.Desc.Name, nameOrGuid, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(p.Desc.NickName, nameOrGuid, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(p => p.Exposure == GH_Exposure.hidden ? 1 : 0)
            .FirstOrDefault();
    }

    private static IGH_ObjectProxy? FindScriptProxy(string lang)
    {
        var proxies = Instances.ComponentServer.ObjectProxies.Where(p => !p.Obsolete).ToList();
        if (lang is "csharp" or "c#" or "cs")
        {
            return proxies.FirstOrDefault(p => p.Type?.FullName == "RhinoCodePluginGH.Components.CSharpComponent")
                ?? proxies.FirstOrDefault(p => p.Desc.Name.Equals("C# Script", StringComparison.OrdinalIgnoreCase))
                ?? proxies.FirstOrDefault(p => p.Desc.Name.Contains("C# Script", StringComparison.OrdinalIgnoreCase));
        }

        return proxies.FirstOrDefault(p => p.Type?.FullName == "RhinoCodePluginGH.Components.Python3Component")
            ?? proxies.FirstOrDefault(p => p.Desc.Name.Equals("Python 3 Script", StringComparison.OrdinalIgnoreCase))
            ?? proxies.FirstOrDefault(p => p.Desc.Name.Contains("Python", StringComparison.OrdinalIgnoreCase));
    }

    private static void ConfigureScriptParam(IGH_Param param, GhScriptParamSpec spec, bool isInput)
    {
        param.Name = spec.Name;
        param.NickName = spec.Name;

        var pt = param.GetType();
        var varNameProp = pt.GetProperty("VariableName", BindingFlags.Public | BindingFlags.Instance);
        varNameProp?.SetValue(param, spec.Name);

        var prettyProp = pt.GetProperty("PrettyName", BindingFlags.Public | BindingFlags.Instance);
        prettyProp?.SetValue(param, spec.Name);

        if (isInput)
        {
            param.Access = spec.Access.Trim().ToLowerInvariant() switch
            {
                "list" => GH_ParamAccess.list,
                "tree" => GH_ParamAccess.tree,
                _ => GH_ParamAccess.item
            };

            if (!string.IsNullOrWhiteSpace(spec.TypeHint))
            {
                // Apply RhinoCodePluginGH TypeHints if present
                var hintsProp = pt.GetProperty("TypeHints", BindingFlags.Public | BindingFlags.Instance);
                var hints = hintsProp?.GetValue(param);
                var selectMethod = hints?.GetType().GetMethod("Select", [typeof(string)]);
                selectMethod?.Invoke(hints, [spec.TypeHint]);
            }
        }
    }

    private static IGH_Param? ResolveParam(IGH_DocumentObject obj, string selector, bool isOutput)
    {
        if (obj is IGH_Param directParam) return directParam;
        if (obj is not IGH_Component comp) return null;

        var list = isOutput ? comp.Params.Output : comp.Params.Input;
        if (list.Count == 0) return null;

        if (int.TryParse(selector, out var idx) && idx >= 0 && idx < list.Count)
            return list[idx];

        return list.FirstOrDefault(p => p.Name.Equals(selector, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(p => p.NickName.Equals(selector, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(p => p.Name.Contains(selector, StringComparison.OrdinalIgnoreCase));
    }

    private static (List<object> Errors, List<object> Warnings) CollectDiagnostics(GH_Document doc)
    {
        var errors = new List<object>();
        var warnings = new List<object>();
        foreach (var obj in doc.Objects.OfType<IGH_ActiveObject>())
        {
            foreach (var msg in obj.RuntimeMessages(GH_RuntimeMessageLevel.Error))
                errors.Add(new { id = obj.InstanceGuid.ToString(), name = obj.NickName, message = msg });
            foreach (var msg in obj.RuntimeMessages(GH_RuntimeMessageLevel.Warning))
                warnings.Add(new { id = obj.InstanceGuid.ToString(), name = obj.NickName, message = msg });
        }
        return (errors, warnings);
    }

    private static (List<string> Errors, List<string> Warnings) CollectDiagnosticsForObject(IGH_ActiveObject obj)
    {
        return (
            obj.RuntimeMessages(GH_RuntimeMessageLevel.Error).ToList(),
            obj.RuntimeMessages(GH_RuntimeMessageLevel.Warning).ToList());
    }

    private static List<string> SummarizeVolatileData(IGH_Param param)
    {
        var items = new List<string>();
        foreach (var data in param.VolatileData.AllData(true))
        {
            items.Add(data?.ToString() ?? "null");
            if (items.Count >= 10) break;
        }
        return items;
    }
}
