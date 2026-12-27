using Eto.Drawing;
using Eto.Forms;
using RhinoAgent.Core.Agent;
using RhinoAgent.Core.Config;

namespace RhinoAgent.Plugin.UI;

/// <summary>
/// Pure native Eto.Forms fallback panel automatically used if Edge WebView2 runtime
/// is missing on a stripped/air-gapped Windows 10 machine.
/// </summary>
internal sealed class NativeFallbackControl : Panel
{
    private readonly DropDown _profileDropDown;
    private readonly TextArea _transcript;
    private readonly TextArea _promptBox;
    private readonly Button _sendBtn;
    private readonly Button _stopBtn;
    private readonly Label _statusLabel;
    private CancellationTokenSource? _runCts;

    public NativeFallbackControl(string reason)
    {
        _profileDropDown = new DropDown();
        _transcript = new TextArea { ReadOnly = true, Wrap = true };
        _promptBox = new TextArea { Height = 82 };
        _sendBtn = new Button { Text = "发送" };
        _stopBtn = new Button { Text = "停止", Enabled = false };
        _statusLabel = new Label { Text = $"原生 Eto 兜底模式 ({reason})" };

        var settingsBtn = new Button { Text = "配置 API" };
        var clearBtn = new Button { Text = "清空对话" };

        RefreshProfiles();

        _profileDropDown.SelectedIndexChanged += async (_, _) =>
        {
            var plugin = RhinoAgentPlugin.Instance;
            if (plugin == null || _profileDropDown.SelectedIndex < 0) return;
            var cfg = plugin.Runtime.CurrentConfig;
            if (_profileDropDown.SelectedIndex < cfg.Profiles.Count)
            {
                cfg.ActiveProfileId = cfg.Profiles[_profileDropDown.SelectedIndex].Id;
                await plugin.UpdateConfigAsync(cfg);
            }
        };

        settingsBtn.Click += (_, _) => OpenSettingsDialog();
        clearBtn.Click += (_, _) =>
        {
            RhinoAgentPlugin.Instance?.Runtime.ClearHistory();
            _transcript.Text = string.Empty;
        };
        _sendBtn.Click += async (_, _) => await SendAsync();
        _stopBtn.Click += (_, _) => _runCts?.Cancel();

        var topBar = new StackLayout
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Items =
            {
                new StackLayoutItem(_profileDropDown, expand: true),
                settingsBtn,
                clearBtn
            }
        };

        var bottomBar = new StackLayout
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Items =
            {
                new StackLayoutItem(_statusLabel, expand: true),
                _stopBtn,
                _sendBtn
            }
        };

        Content = new TableLayout
        {
            Padding = new Padding(8),
            Spacing = new Eto.Drawing.Size(6, 6),
            Rows =
            {
                new TableRow(topBar),
                new TableRow(new TableCell(_transcript, scaleWidth: true)) { ScaleHeight = true },
                new TableRow(_promptBox),
                new TableRow(bottomBar)
            }
        };

        _transcript.Text = "RhinoAgent 已就绪（纯离线 Eto 原生模式）。请先点击“配置 API”填入大模型接口信息，即可直接通过 MCP 控制 Rhino 8 与 Grasshopper。\n";
    }

    private void RefreshProfiles()
    {
        var plugin = RhinoAgentPlugin.Instance;
        if (plugin == null) return;
        var cfg = plugin.Runtime.CurrentConfig;
        _profileDropDown.Items.Clear();
        var activeId = cfg.ActiveProfileId;
        var selectedIdx = 0;
        for (var i = 0; i < cfg.Profiles.Count; i++)
        {
            var p = cfg.Profiles[i];
            _profileDropDown.Items.Add(p.Name);
            if (p.Id == activeId) selectedIdx = i;
        }
        if (_profileDropDown.Items.Count > 0) _profileDropDown.SelectedIndex = selectedIdx;
    }

    private async Task SendAsync()
    {
        var prompt = _promptBox.Text?.Trim();
        var plugin = RhinoAgentPlugin.Instance;
        if (string.IsNullOrEmpty(prompt) || plugin == null) return;

        _promptBox.Text = string.Empty;
        _sendBtn.Enabled = false;
        _stopBtn.Enabled = true;
        AppendLog($"\n>>> 用户: {prompt}\n");

        _runCts = new CancellationTokenSource();
        try
        {
            await plugin.EnsureMcpStartedAsync(_runCts.Token);
            await plugin.Runtime.RunTurnAsync(
                prompt,
                ev => Application.Instance.AsyncInvoke(() => HandleAgentEvent(ev)),
                ct: _runCts.Token);
        }
        catch (OperationCanceledException)
        {
            AppendLog("\n[已停止]\n");
        }
        catch (Exception ex)
        {
            AppendLog($"\n[错误] {ex.Message}\n");
        }
        finally
        {
            _sendBtn.Enabled = true;
            _stopBtn.Enabled = false;
            _statusLabel.Text = "就绪";
            _runCts?.Dispose();
            _runCts = null;
        }
    }

    private void HandleAgentEvent(AgentUiEvent ev)
    {
        var prefix = string.IsNullOrWhiteSpace(ev.AgentAuthor) ? "" : $"[{ev.AgentAuthor}] ";
        switch (ev.Kind)
        {
            case AgentEventKind.Status:
                _statusLabel.Text = ev.Text ?? "";
                break;
            case AgentEventKind.TextDelta:
                AppendLog(ev.Text ?? "");
                break;
            case AgentEventKind.ToolStarted:
                AppendLog($"\n{prefix}[MCP 调用] {ev.ToolName}({ev.ToolArgsJson})\n");
                break;
            case AgentEventKind.ToolFinished:
                AppendLog($"{prefix}[MCP 结果 · {ev.DurationMs}ms] {ev.ToolResult}\n");
                break;
            case AgentEventKind.ApprovalRequested:
            {
                var approved = MessageBox.Show(
                    this,
                    $"{prefix}请求执行高影响操作:\n\n工具: {ev.ToolName}\n参数: {ev.ToolArgsJson}\n\n是否允许执行？",
                    "RhinoAgent 操作确认",
                    MessageBoxButtons.YesNo,
                    MessageBoxType.Question) == DialogResult.Yes;
                if (!string.IsNullOrEmpty(ev.ApprovalRequestId))
                {
                    RhinoAgentPlugin.Instance?.Runtime.ResolveToolApproval(ev.ApprovalRequestId, approved);
                }
                break;
            }
            case AgentEventKind.Completed:
                AppendLog("\n");
                break;
        }
    }

    private void AppendLog(string text)
    {
        _transcript.Append(text, scrollToCursor: true);
    }

    private void OpenSettingsDialog()
    {
        var plugin = RhinoAgentPlugin.Instance;
        if (plugin == null) return;
        var cfg = plugin.Runtime.CurrentConfig;
        var profile = cfg.GetActiveProfile();

        var providerDrop = new DropDown();
        foreach (var val in Enum.GetNames<LlmProviderType>()) providerDrop.Items.Add(val);
        providerDrop.SelectedIndex = (int)profile.Provider;

        var baseUrlBox = new TextBox { Text = profile.BaseUrl };
        var apiKeyBox = new PasswordBox { Text = profile.ApiKey };
        var modelBox = new TextBox { Text = profile.Model };
        var visionCheck = new CheckBox { Text = "启用多模态看图 (Vision)", Checked = profile.SupportsVision };
        var testLabel = new Label { Text = "" };
        var testBtn = new Button { Text = "测试连接" };
        var saveBtn = new Button { Text = "保存配置" };

        testBtn.Click += async (_, _) =>
        {
            testBtn.Enabled = false;
            testLabel.Text = "正在测试...";
            var temp = new LlmProfile
            {
                Provider = (LlmProviderType)Math.Max(0, providerDrop.SelectedIndex),
                BaseUrl = baseUrlBox.Text.Trim(),
                ApiKey = apiKeyBox.Text.Trim(),
                Model = modelBox.Text.Trim()
            };
            var res = await plugin.Runtime.TestConnectionAsync(temp);
            testLabel.Text = res.Message;
            testBtn.Enabled = true;
        };

        var dlg = new Dialog
        {
            Title = "RhinoAgent 模型与 MCP 配置",
            ClientSize = new Eto.Drawing.Size(460, 340),
            Resizable = true
        };

        saveBtn.Click += async (_, _) =>
        {
            profile.Provider = (LlmProviderType)Math.Max(0, providerDrop.SelectedIndex);
            profile.BaseUrl = baseUrlBox.Text.Trim();
            profile.ApiKey = apiKeyBox.Text.Trim();
            profile.Model = modelBox.Text.Trim();
            profile.SupportsVision = visionCheck.Checked == true;

            await plugin.UpdateConfigAsync(cfg);
            RefreshProfiles();
            dlg.Close();
        };

        dlg.Content = new DynamicLayout
        {
            Padding = new Padding(12),
            DefaultSpacing = new Eto.Drawing.Size(8, 8),
            Rows =
            {
                new DynamicRow(new Label { Text = "当前配置:" }, new Label { Text = profile.Name }),
                new DynamicRow(new Label { Text = "API 协议:" }, providerDrop),
                new DynamicRow(new Label { Text = "Base URL:" }, baseUrlBox),
                new DynamicRow(new Label { Text = "API Key:" }, apiKeyBox),
                new DynamicRow(new Label { Text = "Model:" }, modelBox),
                new DynamicRow(visionCheck),
                new DynamicRow(testBtn, testLabel),
                new DynamicRow(null, saveBtn)
            }
        };

        dlg.ShowModal(this);
    }
}
