using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using RhinoAgent.Core.Mcp;
using Xunit;

namespace RhinoAgent.Core.Tests;

public sealed class McpBridgeHostTests
{
    [Fact]
    public async Task InProcessPipeMcp_ListsToolsResourcesAndExecutesRhinoAndGhTools()
    {
        var bridge = new FakeRhinoBridge();
        await using var host = new McpBridgeHost(bridge);

        await host.StartAsync();
        Assert.True(host.IsRunning);
        Assert.NotNull(host.Client);

        var tools = await host.Client!.ListToolsAsync();
        Assert.True(tools.Count >= 24);
        Assert.Contains(tools, t => t.Name == "rhino_create_solid");
        Assert.Contains(tools, t => t.Name == "rhino_analyze_curvature");
        Assert.Contains(tools, t => t.Name == "gh_connect_many");
        Assert.Contains(tools, t => t.Name == "rhino_capture_viewport");

        // Invoke a structured GH batch-connect tool over real MCP Pipe transport
        var ghRes = await host.Client.CallToolAsync("gh_connect_many", new Dictionary<string, object?>
        {
            ["connections"] = new[]
            {
                new { sourceId = "s1", sourceParam = "0", targetId = "t1", targetParam = "Curve", clearExisting = true }
            }
        });
        Assert.NotEqual(true, ghRes.IsError);
        Assert.Contains("\"connected\":1", ((TextContentBlock)ghRes.Content[0]).Text);

        // Invoke multimodal viewport capture and verify ImageContentBlock roundtrip
        var capRes = await host.Client.CallToolAsync("rhino_capture_viewport", new Dictionary<string, object?>
        {
            ["zoomExtents"] = true
        });
        Assert.NotEqual(true, capRes.IsError);
        var imgBlock = capRes.Content.OfType<ImageContentBlock>().Single();
        Assert.Equal("image/png", imgBlock.MimeType);
        Assert.Equal(bridge.SamplePng, imgBlock.DecodedData.ToArray());

        // Verify MCP resources
        var resources = await host.Client.ListResourcesAsync();
        Assert.Contains(resources, r => r.Uri == "rhino://scene/summary");
        var summary = await host.Client.ReadResourceAsync("rhino://scene/summary");
        Assert.NotEmpty(summary.Contents);
    }

    [Fact]
    public async Task LocalHttpMcpEndpoint_SupportsInitializeListAndToolCallOnLoopback()
    {
        var port = GetFreePort();
        var bridge = new FakeRhinoBridge();
        await using var host = new McpBridgeHost(bridge);

        await host.StartAsync(enableLocalHttp: true, httpPort: port);
        Assert.True(host.IsHttpServerRunning, host.HttpServerError);
        Assert.Equal($"http://127.0.0.1:{port}/mcp/", host.HttpEndpointUrl);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        // Streamable HTTP GET without a server-initiated SSE stream must answer 405.
        var getResp = await http.GetAsync("/mcp/");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, getResp.StatusCode);

        var initReq = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"test","version":"1.0"}}}""";
        var initResp = await http.PostAsync("/mcp/", new StringContent(initReq, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
        using (var initDoc = JsonDocument.Parse(await initResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("2025-03-26", initDoc.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
            Assert.Equal("RhinoAgent-MCP", initDoc.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
        }

        // Notifications are accepted with 202 and an empty body.
        var notifyReq = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";
        var notifyResp = await http.PostAsync("/mcp/", new StringContent(notifyReq, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Accepted, notifyResp.StatusCode);

        var listReq = """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""";
        var listResp = await http.PostAsync("/mcp/", new StringContent(listReq, Encoding.UTF8, "application/json"));
        var listJson = await listResp.Content.ReadAsStringAsync();
        Assert.Contains("rhino_analyze_geometry", listJson);

        var callReq = """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"rhino_get_scene_info","arguments":{}}}""";
        var callResp = await http.PostAsync("/mcp/", new StringContent(callReq, Encoding.UTF8, "application/json"));
        var callJson = await callResp.Content.ReadAsStringAsync();
        using var callDoc = JsonDocument.Parse(callJson);
        Assert.True(callDoc.RootElement.TryGetProperty("result", out _));
        Assert.Contains(bridge.Calls, c => c.Method == nameof(FakeRhinoBridge.GetSceneInfoAsync));

        await host.ConfigureHttpEndpointAsync(false, port);
        Assert.False(host.IsHttpServerRunning);
    }

    [Fact]
    public async Task LocalHttpMcpEndpoint_ReportsErrorWhenPortIsBusyAndDoesNotBreakMcp()
    {
        var port = GetFreePort();
        var blocker = new HttpListener();
        blocker.Prefixes.Add($"http://127.0.0.1:{port}/");
        blocker.Start();
        try
        {
            var bridge = new FakeRhinoBridge();
            await using var host = new McpBridgeHost(bridge);
            await host.StartAsync(enableLocalHttp: true, httpPort: port);

            Assert.True(host.IsRunning);
            Assert.False(host.IsHttpServerRunning);
            Assert.NotEmpty(host.HttpServerError);
        }
        finally
        {
            blocker.Stop();
            blocker.Close();
        }
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
