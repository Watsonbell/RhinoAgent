using System.ComponentModel;
using System.IO.Pipelines;
using System.Reflection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RhinoAgent.Core.Bridge;

namespace RhinoAgent.Core.Mcp;

/// <summary>
/// Hosts an in-process MCP Server and MCP Client connected over bidirectional memory pipes
/// using the official ModelContextProtocol C# SDK, plus an optional loopback-only HTTP MCP
/// endpoint that other local agents can connect to (disabled by default).
/// </summary>
public sealed class McpBridgeHost : IAsyncDisposable
{
    private readonly IRhinoBridge _bridge;
    private readonly LocalHttpMcpServer _httpServer;

    private CancellationTokenSource? _cts;
    private Pipe? _c2sPipe;
    private Pipe? _s2cPipe;
    private StreamServerTransport? _serverTransport;
    private StreamClientTransport? _clientTransport;
    private McpServer? _server;
    private Task? _serverRunTask;

    public McpClient? Client { get; private set; }
    public bool IsRunning => Client != null && _serverRunTask != null && !_serverRunTask.IsCompleted;
    public bool IsHttpServerRunning => _httpServer.IsRunning;
    public string HttpEndpointUrl => _httpServer.IsRunning ? _httpServer.EndpointUrl : string.Empty;
    public string HttpServerError => _httpServer.LastError;

    public McpBridgeHost(IRhinoBridge bridge)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _httpServer = new LocalHttpMcpServer(() => Client);
    }

    public async Task StartAsync(bool enableLocalHttp = false, int httpPort = 19999, CancellationToken ct = default)
    {
        if (IsRunning)
        {
            await ConfigureHttpEndpointAsync(enableLocalHttp, httpPort, ct).ConfigureAwait(false);
            return;
        }

        if (!enableLocalHttp)
        {
            // Stop any previously started listener before the pipe transport restarts.
            await _httpServer.StopAsync().ConfigureAwait(false);
        }

        _cts = new CancellationTokenSource();
        _c2sPipe = new Pipe();
        _s2cPipe = new Pipe();

        var toolset = new RhinoMcpTools(_bridge);
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation
            {
                Name = "RhinoAgent-MCP",
                Version = "1.0.0"
            },
            ServerInstructions = "MCP server for Rhino 8 industrial design modeling, structural/geometric analysis, and Grasshopper parametric design.",
            ToolCollection = BuildTools(toolset),
            ResourceCollection = BuildResources(toolset)
        };

        _serverTransport = new StreamServerTransport(
            _c2sPipe.Reader.AsStream(),
            _s2cPipe.Writer.AsStream(),
            serverName: "RhinoAgent-MCP");

        _server = McpServer.Create(_serverTransport, options);
        _serverRunTask = _server.RunAsync(_cts.Token);

        _clientTransport = new StreamClientTransport(
            _c2sPipe.Writer.AsStream(),
            _s2cPipe.Reader.AsStream());

        Client = await McpClient.CreateAsync(
            _clientTransport,
            new McpClientOptions
            {
                ClientInfo = new Implementation
                {
                    Name = "RhinoAgent-InternalClient",
                    Version = "1.0.0"
                }
            },
            cancellationToken: ct).ConfigureAwait(false);

        await ConfigureHttpEndpointAsync(enableLocalHttp, httpPort, ct).ConfigureAwait(false);
    }

    public async Task ConfigureHttpEndpointAsync(bool enable, int port, CancellationToken ct = default)
    {
        if (enable)
        {
            await _httpServer.StartAsync(port, ct).ConfigureAwait(false);
        }
        else
        {
            await _httpServer.StopAsync().ConfigureAwait(false);
        }
    }

    public async Task StopAsync()
    {
        await _httpServer.StopAsync().ConfigureAwait(false);

        if (Client != null)
        {
            try { await Client.DisposeAsync().ConfigureAwait(false); } catch { }
            Client = null;
        }

        try { _c2sPipe?.Writer.Complete(); } catch { }
        try { _s2cPipe?.Writer.Complete(); } catch { }
        try { _cts?.Cancel(); } catch { }

        if (_serverRunTask != null)
        {
            try { await _serverRunTask.ConfigureAwait(false); } catch { }
            _serverRunTask = null;
        }

        if (_serverTransport != null)
        {
            try { await _serverTransport.DisposeAsync().ConfigureAwait(false); } catch { }
            _serverTransport = null;
        }

        _server = null;
        _clientTransport = null;
        _c2sPipe = null;
        _s2cPipe = null;
        _cts?.Dispose();
        _cts = null;
    }

    private static McpServerPrimitiveCollection<McpServerTool> BuildTools(RhinoMcpTools target)
    {
        var collection = new McpServerPrimitiveCollection<McpServerTool>();
        var methods = typeof(RhinoMcpTools).GetMethods(BindingFlags.Public | BindingFlags.Instance);
        foreach (var method in methods)
        {
            var toolAttr = method.GetCustomAttribute<McpServerToolAttribute>();
            if (toolAttr == null) continue;

            var descAttr = method.GetCustomAttribute<DescriptionAttribute>();
            var tool = McpServerTool.Create(method, target, new McpServerToolCreateOptions
            {
                Name = toolAttr.Name,
                Title = toolAttr.Title,
                Description = descAttr?.Description,
                ReadOnly = toolAttr.ReadOnly,
                Destructive = toolAttr.Destructive,
                Idempotent = toolAttr.Idempotent
            });
            collection.Add(tool);
        }
        return collection;
    }

    private static McpServerResourceCollection BuildResources(RhinoMcpTools target)
    {
        var collection = new McpServerResourceCollection();
        var methods = typeof(RhinoMcpTools).GetMethods(BindingFlags.Public | BindingFlags.Instance);
        foreach (var method in methods)
        {
            var resAttr = method.GetCustomAttribute<McpServerResourceAttribute>();
            if (resAttr == null) continue;

            var descAttr = method.GetCustomAttribute<DescriptionAttribute>();
            var resource = McpServerResource.Create(method, target, new McpServerResourceCreateOptions
            {
                UriTemplate = resAttr.UriTemplate,
                Name = resAttr.Name,
                Title = resAttr.Title,
                MimeType = resAttr.MimeType,
                Description = descAttr?.Description
            });
            collection.Add(resource);
        }
        return collection;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await _httpServer.DisposeAsync().ConfigureAwait(false);
    }
}
