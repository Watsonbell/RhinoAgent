using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace RhinoAgent.Core.Mcp;

/// <summary>
/// Optional loopback-only (127.0.0.1) Streamable HTTP / JSON-RPC MCP endpoint so other local
/// agents (e.g. Cursor, Claude Code, Codex, local scripts) can operate Rhino through this plugin.
/// Disabled by default; never listens on non-loopback interfaces.
/// </summary>
public sealed class LocalHttpMcpServer : IAsyncDisposable
{
    private readonly Func<McpClient?> _clientAccessor;
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    public int Port { get; private set; }
    public bool IsRunning => _listener?.IsListening == true;
    public string EndpointUrl => $"http://127.0.0.1:{Port}/mcp/";
    public string LastError { get; private set; } = string.Empty;

    public LocalHttpMcpServer(Func<McpClient?> clientAccessor)
    {
        _clientAccessor = clientAccessor ?? throw new ArgumentNullException(nameof(clientAccessor));
    }

    public async Task StartAsync(int port, CancellationToken ct = default)
    {
        if (IsRunning && Port == port) return;
        await StopAsync().ConfigureAwait(false);

        Port = port;
        LastError = string.Empty;
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            LastError = $"无法监听 127.0.0.1:{port}（端口可能被占用或被系统禁止）：{ex.Message}";
            try { listener.Close(); } catch { }
            return;
        }

        _listener = listener;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token), _cts.Token);
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        var listener = _listener;
        var loop = _acceptLoop;

        _cts = null;
        _listener = null;
        _acceptLoop = null;

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        try { listener?.Close(); } catch { }
        if (loop != null)
        {
            try { await loop.ConfigureAwait(false); } catch { }
        }
        cts?.Dispose();
        LastError = string.Empty;
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext? context = null;
            try
            {
                context = await listener.GetContextAsync().WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { continue; }

            if (!context.Request.IsLocal)
            {
                context.Response.StatusCode = 403;
                try { context.Response.Close(); } catch { }
                continue;
            }

            _ = Task.Run(() => HandleRequestAsync(context, ct), ct);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            var path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();

            if (path == "/health")
            {
                var health = JsonSerializer.Serialize(new
                {
                    name = "RhinoAgent-MCP",
                    status = "ok",
                    endpoint = EndpointUrl
                });
                await WriteJsonAsync(ctx.Response, 200, health).ConfigureAwait(false);
                return;
            }

            if (path != "/mcp" && path != "")
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                return;
            }

            if (ctx.Request.HttpMethod == "GET")
            {
                // Stateless endpoint: no server-initiated SSE stream (MCP Streamable HTTP allows 405 here).
                ctx.Response.StatusCode = 405;
                ctx.Response.Headers["Allow"] = "POST, DELETE";
                ctx.Response.Close();
                return;
            }

            if (ctx.Request.HttpMethod == "DELETE")
            {
                // Stateless server: session termination is a no-op.
                ctx.Response.StatusCode = 204;
                ctx.Response.Close();
                return;
            }

            if (ctx.Request.HttpMethod != "POST")
            {
                ctx.Response.StatusCode = 405;
                ctx.Response.Headers["Allow"] = "POST, DELETE";
                ctx.Response.Close();
                return;
            }

            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(body);
            }
            catch (JsonException)
            {
                await WriteRpcErrorAsync(ctx.Response, null, -32700, "Invalid JSON").ConfigureAwait(false);
                return;
            }

            if (parsed is JsonArray batch)
            {
                var responses = new JsonArray();
                foreach (var item in batch.ToArray())
                {
                    if (item is JsonObject obj)
                    {
                        var resp = await ProcessJsonRpcAsync(obj, ct).ConfigureAwait(false);
                        if (resp != null) responses.Add(resp);
                    }
                }
                if (responses.Count == 0)
                {
                    ctx.Response.StatusCode = 202;
                    ctx.Response.Close();
                    return;
                }
                await WriteJsonAsync(ctx.Response, 200, responses.ToJsonString()).ConfigureAwait(false);
                return;
            }

            if (parsed is not JsonObject req)
            {
                await WriteRpcErrorAsync(ctx.Response, null, -32600, "Invalid JSON-RPC request").ConfigureAwait(false);
                return;
            }

            var response = await ProcessJsonRpcAsync(req, ct).ConfigureAwait(false);
            if (response == null)
            {
                // Notification: 202 Accepted with empty body.
                ctx.Response.StatusCode = 202;
                ctx.Response.Close();
                return;
            }
            await WriteJsonAsync(ctx.Response, 200, response.ToJsonString()).ConfigureAwait(false);
        }
        catch (KeyNotFoundException ex)
        {
            await WriteRpcErrorAsync(ctx.Response, null, -32601, ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await WriteRpcErrorAsync(ctx.Response, null, -32603, ex.Message).ConfigureAwait(false);
        }
    }

    private async Task<JsonObject?> ProcessJsonRpcAsync(JsonObject req, CancellationToken ct)
    {
        var idNode = req["id"]?.DeepClone();
        var method = req["method"]?.GetValue<string>() ?? string.Empty;
        var @params = req["params"] as JsonObject;

        try
        {
            var client = _clientAccessor();
            if (client == null)
            {
                return idNode == null ? null : RpcError(idNode, -32000, "RhinoAgent MCP host is not initialized.");
            }

            object? resultObj = method switch
            {
                "initialize" => BuildInitializeResult(@params),
                "notifications/initialized" => null,
                "notifications/cancelled" => null,
                "ping" => new { },
                "tools/list" => await HandleListToolsAsync(client, ct).ConfigureAwait(false),
                "tools/call" => await HandleCallToolAsync(client, @params, ct).ConfigureAwait(false),
                "resources/list" => await HandleListResourcesAsync(client, ct).ConfigureAwait(false),
                "resources/templates/list" => new { resourceTemplates = Array.Empty<object>() },
                "resources/read" => await HandleReadResourceAsync(client, @params, ct).ConfigureAwait(false),
                "prompts/list" => new { prompts = Array.Empty<object>() },
                _ => throw new KeyNotFoundException($"Unsupported MCP method: {method}")
            };

            if (idNode == null) return null;
            if (method.StartsWith("notifications/", StringComparison.Ordinal)) return null;

            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idNode,
                ["result"] = JsonSerializer.SerializeToNode(resultObj)
            };
        }
        catch (KeyNotFoundException ex)
        {
            return idNode == null ? null : RpcError(idNode, -32601, ex.Message);
        }
        catch (Exception ex)
        {
            return idNode == null ? null : RpcError(idNode, -32603, ex.Message);
        }
    }

    private static object BuildInitializeResult(JsonObject? @params)
    {
        var requested = @params?["protocolVersion"]?.GetValue<string>();
        var supported = new[] { "2024-11-05", "2025-03-26", "2025-06-18" };
        var version = supported.Contains(requested) ? requested! : "2025-03-26";
        return new
        {
            protocolVersion = version,
            capabilities = new
            {
                tools = new { listChanged = false },
                resources = new { subscribe = false, listChanged = false }
            },
            serverInfo = new { name = "RhinoAgent-MCP", version = "1.0.0" },
            instructions = "Rhino 8 industrial modeling, geometric/structural QA, and Grasshopper parametric design tools hosted inside the running RhinoAgent plugin."
        };
    }

    private static async Task<object> HandleListToolsAsync(McpClient client, CancellationToken ct)
    {
        var tools = await client.ListToolsAsync(cancellationToken: ct).ConfigureAwait(false);
        return new { tools = tools.Select(t => t.ProtocolTool).ToArray() };
    }

    private static async Task<object> HandleCallToolAsync(McpClient client, JsonObject? @params, CancellationToken ct)
    {
        var name = @params?["name"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing tool name.");
        var args = new Dictionary<string, object?>();
        if (@params?["arguments"] is JsonObject argObj)
        {
            foreach (var kv in argObj)
            {
                args[kv.Key] = kv.Value == null ? null : JsonSerializer.Deserialize<JsonElement>(kv.Value.ToJsonString());
            }
        }

        return await client.CallToolAsync(name, args, cancellationToken: ct).ConfigureAwait(false);
    }

    private static async Task<object> HandleListResourcesAsync(McpClient client, CancellationToken ct)
    {
        var resources = await client.ListResourcesAsync(cancellationToken: ct).ConfigureAwait(false);
        return new { resources = resources.Select(r => r.ProtocolResource).ToArray() };
    }

    private static async Task<object> HandleReadResourceAsync(McpClient client, JsonObject? @params, CancellationToken ct)
    {
        var uri = @params?["uri"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing resource uri.");
        return await client.ReadResourceAsync(uri, cancellationToken: ct).ConfigureAwait(false);
    }

    private static JsonObject RpcError(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    };

    private static Task WriteRpcErrorAsync(HttpListenerResponse resp, JsonNode? id, int code, string message)
        => WriteJsonAsync(resp, 200, RpcError(id, code, message).ToJsonString());

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        resp.StatusCode = statusCode;
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        resp.Headers["Cache-Control"] = "no-store";
        await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        resp.Close();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }
}
