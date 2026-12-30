using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Eto.Forms;
using Microsoft.Win32;
using RhinoAgent.Core.Agent;
using RhinoAgent.Core.Config;

namespace RhinoAgent.Plugin.UI;

/// <summary>
/// Dockable Rhino 8 Eto.Forms Panel hosting the 100% offline HTML/JS WebView2 workbench
/// powered by Microsoft Agent Framework (multi-agent workflows, sessions, tool approvals),
/// with automatic zero-network fallback to NativeFallbackControl if WebView2 is absent.
/// </summary>
[Guid("9d5a12f4-8e2b-4d4a-a910-63b21c44e701")]
public sealed class RhinoAgentPanel : Panel
{
    private static readonly JsonSerializerOptions UiJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private WebView? _webView;
    private CancellationTokenSource? _runCts;
    private string _uiSource = "embedded";

    public RhinoAgentPanel()
    {
        InitializeContent();
    }

    private void InitializeContent()
    {
        if (!IsWebView2RuntimeAvailable())
        {
            Content = new NativeFallbackControl("未检测到 Edge WebView2 运行时");
            return;
        }

        try
        {
            var webView = new WebView
            {
                BrowserContextMenuEnabled = true
            };
            webView.DocumentLoaded += async (_, _) => await PushInitStateAsync();
            webView.MessageReceived += async (_, e) => await HandleWebMessageAsync(e.Message);

            var html = LoadUiHtml(out _uiSource);
            webView.LoadHtml(html, null);
            _webView = webView;
            Content = webView;
        }
        catch (Exception ex)
        {
            Content = new NativeFallbackControl($"WebView 初始化失败: {ex.Message}");
        }
    }

    private static bool IsWebView2RuntimeAvailable()
    {
        if (!OperatingSystem.IsWindows()) return true;

        const string webView2ClientGuid = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        string[] paths =
        [
            $@"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{webView2ClientGuid}",
            $@"SOFTWARE\Microsoft\EdgeUpdate\Clients\{webView2ClientGuid}"
        ];

        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            foreach (var sub in paths)
            {
                try
                {
                    using var key = root.OpenSubKey(sub);
                    var pv = key?.GetValue("pv") as string;
                    if (!string.IsNullOrWhiteSpace(pv) && pv != "0.0.0.0")
                    {
                        return true;
                    }
                }
                catch { }
            }
        }
        return false;
    }

    /// <summary>
    /// Prefers the loose file &lt;plugin&gt;\ui\index.html so updating the frontend only
    /// (overwrite ui\index.html then reopen the panel) takes effect without reinstalling the plugin.
    /// Falls back to the copy embedded in RhinoAgent.rhp.
    /// </summary>
    private string LoadUiHtml(out string source)
    {
        try
        {
            var diskPath = Path.Combine(RhinoAgentPlugin.PayloadDirectory, "ui", "index.html");
            if (File.Exists(diskPath))
            {
                var html = File.ReadAllText(diskPath);
                if (!string.IsNullOrWhiteSpace(html))
                {
                    source = "disk";
                    return html;
                }
            }
        }
        catch
        {
            // Fall back to the embedded copy below.
        }

        source = "embedded";
        var asm = Assembly.GetExecutingAssembly();
        const string resName = "RhinoAgent.Plugin.UI.Web.index.html";
        using var stream = asm.GetManifestResourceStream(resName);
        if (stream == null)
        {
            var fallback = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("index.html", StringComparison.OrdinalIgnoreCase));
            if (fallback != null)
            {
                using var s2 = asm.GetManifestResourceStream(fallback)!;
                using var r2 = new StreamReader(s2);
                return r2.ReadToEnd();
            }
            return "<html><body><h3>RhinoAgent index.html resource missing.</h3></body></html>";
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private async Task PushInitStateAsync()
    {
        var plugin = RhinoAgentPlugin.Instance;
        if (plugin == null) return;

        await plugin.EnsureMcpStartedAsync();
        var cfg = plugin.Runtime.CurrentConfig;
        var folder = (cfg.ProjectFolder ?? string.Empty).Trim();
        var dataDir = folder.Length == 0 ? string.Empty : Path.Combine(folder, "RhinoAgent");
        var memory = await plugin.Runtime.ReadProjectMemoryAsync();
        await SendToWebAsync(new
        {
            type = "initState",
            config = cfg,
            mcpRunning = plugin.Runtime.IsMcpRunning,
            httpMcpRunning = plugin.Runtime.IsHttpServerRunning,
            httpEndpoint = plugin.Runtime.HttpEndpointUrl,
            httpError = plugin.Runtime.HttpServerError,
            configPath = plugin.Runtime.ConfigPath,
            activeSessionId = plugin.Runtime.ActiveSessionId,
            sessions = plugin.Runtime.ListSessions(),
            recipes = plugin.Runtime.GetBuiltInRecipes(),
            projectFolder = cfg.ProjectFolder,
            projectFolderExists = folder.Length == 0 || Directory.Exists(folder),
            projectDataDir = dataDir,
            projectMemory = memory,
            language = RhinoAgentPlugin.CurrentLanguage,
            pluginVersion = RhinoAgentPlugin.PluginVersion,
            uiSource = _uiSource
        });
    }

    private static string L(string zh, string en)
        => RhinoAgentPlugin.CurrentLanguage == "en" ? en : zh;

    private static string ModeDisplayName(AgentExecutionMode mode)
    {
        var en = RhinoAgentPlugin.CurrentLanguage == "en";
        return mode switch
        {
            AgentExecutionMode.DesignAndVerifyPipeline => en ? "Design → QA Pipeline" : "设计→质检流水线",
            AgentExecutionMode.SingleAgent => en ? "Single Agent Fast" : "单智能体极速",
            _ => en ? "Multi-Agent Collaboration" : "多智能体协同"
        };
    }

    private async Task PushSessionsAsync()
    {
        var plugin = RhinoAgentPlugin.Instance;
        if (plugin == null) return;
        await SendToWebAsync(new
        {
            type = "sessionsUpdated",
            activeSessionId = plugin.Runtime.ActiveSessionId,
            sessions = plugin.Runtime.ListSessions()
        });
    }

    private async Task HandleWebMessageAsync(string raw)
    {
        var plugin = RhinoAgentPlugin.Instance;
        if (plugin == null || string.IsNullOrWhiteSpace(raw)) return;

        try
        {
            using var outerDoc = JsonDocument.Parse(raw);
            JsonDocument? innerDoc = null;
            var root = outerDoc.RootElement;
            if (root.ValueKind == JsonValueKind.String && root.GetString() is { } innerJson)
            {
                innerDoc = JsonDocument.Parse(innerJson);
                root = innerDoc.RootElement;
            }
            using var _inner = innerDoc;

            var type = root.GetProperty("type").GetString() ?? string.Empty;
            root.TryGetProperty("payload", out var payload);

            switch (type)
            {
                case "ready":
                    await PushInitStateAsync();
                    break;

                case "sendPrompt":
                {
                    var prompt = payload.TryGetProperty("prompt", out var pEl) ? pEl.GetString() ?? "" : "";
                    var images = new List<UserImageAttachment>();
                    if (payload.TryGetProperty("images", out var imagesEl) && imagesEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in imagesEl.EnumerateArray())
                        {
                            var b64 = item.TryGetProperty("base64", out var bEl) ? bEl.GetString() : null;
                            var mime = item.TryGetProperty("mimeType", out var mEl) ? mEl.GetString() : "image/png";
                            if (!string.IsNullOrWhiteSpace(b64))
                                images.Add(new UserImageAttachment(b64, string.IsNullOrWhiteSpace(mime) ? "image/png" : mime));
                        }
                    }
                    _ = RunPromptAsync(prompt, images);
                    break;
                }

                case "stopRun":
                    _runCts?.Cancel();
                    break;

                case "resolveApproval":
                {
                    var approvalId = payload.TryGetProperty("approvalId", out var idEl) ? idEl.GetString() ?? "" : "";
                    var approved = payload.TryGetProperty("approved", out var appEl) && appEl.GetBoolean();
                    var reason = payload.TryGetProperty("reason", out var rEl) ? rEl.GetString() : null;
                    if (!string.IsNullOrEmpty(approvalId))
                    {
                        plugin.Runtime.ResolveToolApproval(approvalId, approved, reason);
                    }
                    break;
                }

                case "setApproveAll":
                {
                    var enabled = payload.TryGetProperty("enabled", out var aEl) && aEl.GetBoolean();
                    var cfg = plugin.Runtime.CurrentConfig;
                    cfg.ApproveAllOperations = enabled;
                    await plugin.UpdateConfigAsync(cfg);
                    await SendToWebAsync(new { type = "approveAllChanged", enabled });
                    break;
                }

                case "browseProjectFolder":
                {
                    var current = payload.TryGetProperty("current", out var cEl) ? cEl.GetString() : null;
                    var picked = await PickProjectFolderAsync(current);
                    if (!string.IsNullOrWhiteSpace(picked))
                    {
                        await SendToWebAsync(new { type = "projectFolderPicked", folder = picked });
                    }
                    break;
                }

                case "browseSkillFiles":
                {
                    var imported = await ImportSkillFilesAsync();
                    await SendToWebAsync(new { type = "skillsImported", skills = imported });
                    break;
                }

                case "listProjectSkills":
                {
                    var folder = payload.TryGetProperty("folder", out var lfEl) ? lfEl.GetString() ?? "" : "";
                    await PushProjectSkillsAsync(folder, "list");
                    break;
                }

                case "saveProjectSkill":
                {
                    var folder = payload.TryGetProperty("folder", out var sfEl) ? sfEl.GetString() ?? "" : "";
                    var name = payload.TryGetProperty("name", out var snEl) ? snEl.GetString() ?? "" : "";
                    var content = payload.TryGetProperty("content", out var scEl) ? scEl.GetString() ?? "" : "";
                    var originalName = payload.TryGetProperty("originalName", out var soEl) ? soEl.GetString() ?? "" : "";
                    var (ok, message, skill) = await plugin.Runtime.SaveProjectSkillAsync(folder, name, content, originalName);
                    await PushProjectSkillsAsync(folder, "save", ok, error: ok ? null : message, select: skill?.Name);
                    break;
                }

                case "deleteProjectSkill":
                {
                    var folder = payload.TryGetProperty("folder", out var dfEl) ? dfEl.GetString() ?? "" : "";
                    var name = payload.TryGetProperty("name", out var dnEl) ? dnEl.GetString() ?? "" : "";
                    var (ok, message) = await plugin.Runtime.DeleteProjectSkillAsync(folder, name);
                    await PushProjectSkillsAsync(folder, "delete", ok, error: ok ? null : message, deletedName: ok ? name : null);
                    break;
                }

                case "importProjectSkills":
                {
                    var folder = payload.TryGetProperty("folder", out var ifEl) ? ifEl.GetString() ?? "" : "";
                    var files = await PickSkillFilesAsync("导入项目 Skill 文件");
                    if (files.Count == 0)
                    {
                        await PushProjectSkillsAsync(folder, "import", true, importedCount: 0);
                        break;
                    }
                    var okCount = 0;
                    string? lastError = null;
                    string? lastName = null;
                    foreach (var file in files.Take(20))
                    {
                        var (ok, message, skill) = await plugin.Runtime.SaveProjectSkillAsync(folder, file.Name, file.Content);
                        if (ok)
                        {
                            okCount++;
                            lastName = skill?.Name;
                        }
                        else
                        {
                            lastError = message;
                        }
                    }
                    await PushProjectSkillsAsync(folder, "import", okCount > 0, error: okCount > 0 ? null : lastError,
                        select: lastName, importedCount: okCount);
                    break;
                }

                case "setProjectFolder":
                {
                    var folder = payload.TryGetProperty("folder", out var fEl) ? fEl.GetString() ?? "" : "";
                    var (success, message) = await plugin.Runtime.SetProjectFolderAsync(folder);
                    if (success)
                    {
                        await plugin.Runtime.CreateNewSessionAsync(persistEmpty: true);
                        await SendToWebAsync(new { type = "sessionLoaded", session = (object?)null });
                    }
                    var cfg = plugin.Runtime.CurrentConfig;
                    await SendToWebAsync(new
                    {
                        type = "projectFolderSet",
                        success,
                        message,
                        folder = cfg.ProjectFolder,
                        projectName = DeriveProjectName(cfg.ProjectFolder)
                    });
                    await PushSessionsAsync();
                    break;
                }

                case "clearChat":
                case "newSession":
                {
                    var cfg = plugin.Runtime.CurrentConfig;
                    var currentFolder = (cfg.ProjectFolder ?? string.Empty).Trim();
                    if (currentFolder.Length > 0 && !Directory.Exists(currentFolder))
                    {
                        await SendToWebAsync(new { type = "projectFolderMissing", folder = currentFolder });
                        break;
                    }
                    await plugin.Runtime.CreateNewSessionAsync();
                    await SendToWebAsync(new
                    {
                        type = "sessionLoaded",
                        session = (object?)null,
                        projectFolder = cfg.ProjectFolder
                    });
                    await PushSessionsAsync();
                    await SendToWebAsync(new
                    {
                        type = "toast",
                        text = L("已在当前项目中新建对话", "Started a new conversation in the current project")
                    });
                    break;
                }

                case "newSessionInProject":
                {
                    // 在指定项目（项目历史分组）下新建对话；项目文件夹不存在时跳回新建项目窗口
                    var folder = payload.TryGetProperty("folder", out var nfEl) ? nfEl.GetString() ?? "" : "";
                    if (!string.IsNullOrWhiteSpace(folder) && !Directory.Exists(folder))
                    {
                        await SendToWebAsync(new { type = "projectFolderMissing", folder });
                        break;
                    }
                    var cfg = plugin.Runtime.CurrentConfig;
                    if (!string.IsNullOrWhiteSpace(folder) &&
                        !string.Equals(cfg.ProjectFolder, folder, StringComparison.OrdinalIgnoreCase))
                    {
                        var (ok, msg) = await plugin.Runtime.SetProjectFolderAsync(folder);
                        if (!ok)
                        {
                            await SendToWebAsync(new { type = "toast", text = msg });
                            break;
                        }
                    }
                    await plugin.Runtime.CreateNewSessionAsync(persistEmpty: true);
                    var projectName = DeriveProjectName(plugin.Runtime.CurrentConfig.ProjectFolder);
                    await SendToWebAsync(new
                    {
                        type = "sessionLoaded",
                        session = (object?)null,
                        projectFolder = plugin.Runtime.CurrentConfig.ProjectFolder
                    });
                    await PushSessionsAsync();
                    await SendToWebAsync(new
                    {
                        type = "toast",
                        text = L($"已在项目「{projectName}」中新建对话", $"Started a new conversation in project \"{projectName}\"")
                    });
                    break;
                }

                case "deleteProject":
                {
                    var folder = payload.TryGetProperty("folder", out var dfEl) ? dfEl.GetString() ?? "" : "";
                    var projectName = payload.TryGetProperty("projectName", out var dnEl) ? dnEl.GetString() ?? "" : "";
                    var (deletedCount, currentFolder) = await plugin.Runtime.DeleteProjectAsync(folder, projectName);
                    await SendToWebAsync(new
                    {
                        type = "projectDeleted",
                        deletedCount,
                        projectFolder = currentFolder,
                        message = L($"已删除项目「{projectName}」的 {deletedCount} 条对话记录",
                                    $"Deleted {deletedCount} conversation(s) of project \"{projectName}\"")
                    });
                    await PushSessionsAsync();
                    break;
                }

                case "openProjectFolder":
                {
                    var folder = payload.TryGetProperty("folder", out var ofEl) ? ofEl.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                    {
                        await SendToWebAsync(new
                        {
                            type = "toast",
                            text = L("项目文件夹不存在，可能已被移动或删除", "Project folder no longer exists (moved or deleted)")
                        });
                        break;
                    }
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = "explorer.exe",
                            Arguments = $"\"{folder}\"",
                            UseShellExecute = true
                        });
                    }
                    catch (Exception ex)
                    {
                        await SendToWebAsync(new { type = "toast", text = ex.Message });
                    }
                    break;
                }

                case "loadSession":
                {
                    var sid = payload.TryGetProperty("sessionId", out var sidEl) ? sidEl.GetString() ?? "" : "";
                    var loaded = await plugin.Runtime.LoadSessionAsync(sid);
                    if (loaded != null && !string.IsNullOrWhiteSpace(loaded.ProjectFolder) &&
                        !string.Equals(loaded.ProjectFolder, plugin.Runtime.CurrentConfig.ProjectFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        await plugin.Runtime.SetProjectFolderAsync(loaded.ProjectFolder);
                    }
                    await SendToWebAsync(new
                    {
                        type = "sessionLoaded",
                        session = loaded,
                        projectFolder = plugin.Runtime.CurrentConfig.ProjectFolder
                    });
                    await PushSessionsAsync();
                    break;
                }

                case "deleteSession":
                {
                    var sid = payload.TryGetProperty("sessionId", out var sidEl) ? sidEl.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(sid))
                    {
                        await plugin.Runtime.DeleteSessionAsync(sid);
                        await PushSessionsAsync();
                    }
                    break;
                }

                case "setMode":
                {
                    var modeStr = payload.TryGetProperty("mode", out var mEl) ? mEl.GetString() : null;
                    if (Enum.TryParse<AgentExecutionMode>(modeStr, true, out var mode))
                    {
                        var cfg = plugin.Runtime.CurrentConfig;
                        cfg.ExecutionMode = mode;
                        await plugin.UpdateConfigAsync(cfg);
                        await plugin.Runtime.RecordActiveUsageAsync(mode);
                        await SendToWebAsync(new
                        {
                            type = "toast",
                            text = L($"已切换工作流模式: {ModeDisplayName(mode)}", $"Workflow mode: {ModeDisplayName(mode)}")
                        });
                    }
                    break;
                }

                case "saveConfig":
                case "saveConfigAndTest":
                {
                    var cfgJson = payload.GetProperty("config").GetRawText();
                    var newCfg = JsonSerializer.Deserialize<AgentConfig>(cfgJson, UiJsonOptions);
                    if (newCfg != null)
                    {
                        var active = newCfg.GetActiveProfile();
                        newCfg.TouchUsage(active.Id, active.Provider, newCfg.ExecutionMode);
                        await plugin.UpdateConfigAsync(newCfg);

                        if (type == "saveConfigAndTest")
                        {
                            var (ok, msg) = await plugin.Runtime.TestConnectionAsync(active);
                            newCfg.LastConnectionOk = ok;
                            newCfg.LastConnectionMessage = msg;
                            newCfg.LastConnectionProfileId = active.Id;
                            await plugin.UpdateConfigAsync(newCfg);
                            await SendToWebAsync(new
                            {
                                type = "connectionStatus",
                                success = ok,
                                message = msg,
                                testMessage = msg
                            });
                            await SendToWebAsync(new { type = "testResult", success = ok, message = msg });
                            await PushInitStateAsync();
                            await SendToWebAsync(new
                            {
                                type = "toast",
                                text = ok
                                    ? L("配置已保存，模型连接正常", "Configuration saved. Model connection OK.")
                                    : L($"配置已保存，但模型连接失败：{msg}", $"Configuration saved, but model connection failed: {msg}")
                            });
                        }
                        else
                        {
                            await PushInitStateAsync();
                            await SendToWebAsync(new { type = "toast", text = L("配置已保存到本机", "Configuration saved locally") });
                        }
                    }
                    break;
                }

                case "testConnection":
                {
                    var profJson = payload.GetProperty("profile").GetRawText();
                    var prof = JsonSerializer.Deserialize<LlmProfile>(profJson, UiJsonOptions);
                    if (prof != null)
                    {
                        var (ok, msg) = await plugin.Runtime.TestConnectionAsync(prof);
                        var cfg = plugin.Runtime.CurrentConfig;
                        cfg.LastConnectionOk = ok;
                        cfg.LastConnectionMessage = msg;
                        cfg.LastConnectionProfileId = prof.Id;
                        await plugin.UpdateConfigAsync(cfg);
                        await SendToWebAsync(new
                        {
                            type = "connectionStatus",
                            success = ok,
                            message = msg,
                            testMessage = msg
                        });
                        await SendToWebAsync(new { type = "testResult", success = ok, message = msg });
                    }
                    break;
                }

                case "getProjectMemory":
                {
                    var content = await plugin.Runtime.ReadProjectMemoryAsync();
                    await SendToWebAsync(new { type = "projectMemoryLoaded", content });
                    break;
                }

                case "saveProjectMemory":
                {
                    var content = payload.TryGetProperty("content", out var mEl) ? mEl.GetString() ?? "" : "";
                    var ok = await plugin.Runtime.SaveProjectMemoryAsync(content);
                    await SendToWebAsync(new { type = "projectMemorySaved", success = ok });
                    await PushInitStateAsync();
                    break;
                }

                case "saveProjectFile":
                {
                    var rel = payload.TryGetProperty("relativePath", out var rpEl) ? rpEl.GetString() ?? "" : "";
                    var content = payload.TryGetProperty("content", out var cEl) ? cEl.GetString() ?? "" : "";
                    var path = await plugin.Runtime.SaveProjectFileAsync(rel, content);
                    await SendToWebAsync(new
                    {
                        type = "toast",
                        text = path.StartsWith("项目", StringComparison.Ordinal) || path.Contains("失败") || path.Contains("无效") || path.Contains("超出")
                            ? path
                            : L("已保存到项目文件：" + Path.GetFileName(path), "Saved project file: " + Path.GetFileName(path))
                    });
                    break;
                }

                case "locateObjects":
                {
                    var ids = new List<string>();
                    if (payload.TryGetProperty("objectIds", out var idsEl) && idsEl.ValueKind == JsonValueKind.Array)
                        foreach (var it in idsEl.EnumerateArray())
                            if (it.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(it.GetString()))
                                ids.Add(it.GetString()!);
                    if (ids.Count == 0) break;
                    var result = await plugin.Runtime.InvokeRhinoToolAsync("rhino_focus_objects",
                        new Dictionary<string, object?> { ["objectIds"] = ids.ToArray() });
                    await SendToWebAsync(new
                    {
                        type = "toast",
                        text = L($"已定位 {ids.Count} 个问题对象", $"Located {ids.Count} object(s)") + " · " + result
                    });
                    break;
                }

            }
        }
        catch (Exception ex)
        {
            await SendToWebAsync(new { type = "toast", text = $"UI消息处理异常: {ex.Message}" });
        }
    }

    private async Task RunPromptAsync(string prompt, IReadOnlyList<UserImageAttachment> images)
    {
        var plugin = RhinoAgentPlugin.Instance;
        if (plugin == null || (string.IsNullOrWhiteSpace(prompt) && images.Count == 0)) return;

        _runCts?.Cancel();
        _runCts = new CancellationTokenSource();

        try
        {
            await plugin.EnsureMcpStartedAsync(_runCts.Token);
            await plugin.Runtime.RunTurnAsync(
                prompt,
                images,
                ev => _ = SendAgentEventAsync(ev),
                ct: _runCts.Token);
        }
        catch (OperationCanceledException)
        {
            await SendToWebAsync(new { type = "toast", text = L("已停止当前执行", "Stopped current run") });
        }
        catch (Exception ex)
        {
            await SendToWebAsync(new { type = "runError", message = ex.Message });
        }
        finally
        {
            await PushSessionsAsync();
            await SendToWebAsync(new { type = "runFinished" });
        }
    }

    private Task SendAgentEventAsync(AgentUiEvent ev)
    {
        var dto = new
        {
            Kind = ev.Kind.ToString(),
            ev.Text,
            ev.ToolName,
            ev.ToolCallId,
            ev.ToolArgsJson,
            ev.ToolResult,
            ev.IsError,
            ev.DurationMs,
            ev.AgentAuthor,
            ev.ApprovalRequestId,
            ev.ApprovalReason,
            ev.InputTokens,
            ev.OutputTokens,
            ev.TotalTokens,
            ev.EstimatedCostUsd,
            ImageBase64 = ev.ImagePngBytes is { Length: > 0 } ? Convert.ToBase64String(ev.ImagePngBytes) : null
        };
        return SendToWebAsync(new { type = "agentEvent", payload = dto });
    }

    private Task<string?> PickProjectFolderAsync(string? initialFolder)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Application.Instance.AsyncInvoke(() =>
        {
            try
            {
                var dialog = new SelectFolderDialog { Title = "选择项目文件夹" };
                if (!string.IsNullOrWhiteSpace(initialFolder) && Directory.Exists(initialFolder))
                {
                    dialog.Directory = initialFolder;
                }
                var result = dialog.ShowDialog((Control?)ParentWindow ?? this);
                tcs.TrySetResult(result == DialogResult.Ok ? dialog.Directory : null);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    private async Task PushProjectSkillsAsync(
        string? folder,
        string action,
        bool ok = true,
        string? error = null,
        string? select = null,
        string? deletedName = null,
        int? importedCount = null)
    {
        var plugin = RhinoAgentPlugin.Instance;
        if (plugin == null) return;
        var target = (folder ?? string.Empty).Trim();
        if (target.Length == 0)
            target = (plugin.Runtime.CurrentConfig.ProjectFolder ?? string.Empty).Trim();
        var skills = target.Length == 0
            ? new List<AgentSkill>()
            : (await plugin.Runtime.ListProjectSkillsAsync(target)).ToList();
        var skillsDir = target.Length == 0 ? string.Empty : Path.Combine(target, "RhinoAgent", "skills");
        var projectName = target.Length == 0 ? string.Empty : DeriveProjectName(target);
        await SendToWebAsync(new
        {
            type = "projectSkills",
            folder = target,
            projectName,
            skillsDir,
            skills,
            action,
            ok,
            error,
            select,
            deletedName,
            importedCount
        });
    }

    private Task<List<(string Name, string Content, string Path)>> PickSkillFilesAsync(string title)
    {
        var tcs = new TaskCompletionSource<List<(string Name, string Content, string Path)>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Application.Instance.AsyncInvoke(() =>
        {
            try
            {
                var files = new List<(string Name, string Content, string Path)>();
                var dialog = new OpenFileDialog { Title = title, MultiSelect = true };
                dialog.Filters.Add(new FileFilter("技能文件 (.md, .txt)", ".md", ".txt", ".markdown"));
                dialog.Filters.Add(new FileFilter("所有文件", "*.*"));

                if (dialog.ShowDialog((Control?)ParentWindow ?? this) == DialogResult.Ok)
                {
                    foreach (var path in dialog.Filenames.Take(20))
                    {
                        try
                        {
                            var text = File.ReadAllText(path);
                            if (text.Length > 262144) continue;
                            var name = Path.GetFileNameWithoutExtension(path);
                            if (string.IsNullOrWhiteSpace(name)) continue;
                            files.Add((name.Trim(), text.Trim(), path));
                        }
                        catch
                        {
                            // Skip unreadable individual files.
                        }
                    }
                }
                tcs.TrySetResult(files);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    private async Task<List<AgentSkill>> ImportSkillFilesAsync()
    {
        var files = await PickSkillFilesAsync("从文件目录导入技能").ConfigureAwait(false);
        var skills = new List<AgentSkill>();
        foreach (var (name, text, path) in files)
        {
            var firstLine = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .FirstOrDefault(l => !l.StartsWith('#') && !l.StartsWith('`'));
            var desc = firstLine ?? "";
            if (desc.Length > 120) desc = desc[..120] + "…";

            skills.Add(new AgentSkill
            {
                Id = "skill_file_" + Guid.NewGuid().ToString("N")[..8],
                Name = name,
                Description = desc,
                Instructions = text.Trim(),
                Enabled = true,
                IsBuiltIn = false,
                SourcePath = path
            });
        }
        return skills;
    }

    private static string DeriveProjectName(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return "未指定项目";
        try
        {
            var trimmed = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var name = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(name) ? trimmed : name;
        }
        catch { return folder; }
    }

    private Task SendToWebAsync(object payload)
    {
        if (_webView == null) return Task.CompletedTask;
        var json = JsonSerializer.Serialize(payload, UiJsonOptions);
        var script = $"window.__onHostMessage && window.__onHostMessage({json});";
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Application.Instance.AsyncInvoke(async () =>
        {
            try
            {
                if (_webView != null && !_webView.IsDisposed)
                {
                    await _webView.ExecuteScriptAsync(script);
                }
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        return tcs.Task;
    }
}
