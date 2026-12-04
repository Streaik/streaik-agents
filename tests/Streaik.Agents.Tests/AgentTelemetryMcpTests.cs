using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Mcp.Hosting;
using Streaik.Telemetry;

namespace Streaik.Agents.Tests;

public sealed class AgentTelemetryMcpTests
{
    private const string Origin = "https://web.example.test";
    private const string TelemetryPath = "/ai-telemetry";

    [Fact]
    public async Task Disabled_telemetry_is_not_mapped_or_exported()
    {
        await using var host = await TestAgentHost.StartAsync(azure: true);
        var catalog = await host.Client.GetFromJsonAsync<JsonElement>(McpDiscovery.Route);
        Assert.Empty(catalog.GetProperty("servers").EnumerateArray());
        using var response = await SendAsync(host.Client, "tools/list");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Telemetry_discovery_and_structured_tools_use_existing_agents_auth()
    {
        await using var host = await TestAgentHost.StartAsync(azure: true, configureServices: services => services.AddScoped<IUsageReader, Reader>());
        var catalog = await host.Client.GetFromJsonAsync<JsonElement>(McpDiscovery.Route);
        var server = Assert.Single(catalog.GetProperty("servers").EnumerateArray()).GetProperty("server");
        var remote = Assert.Single(server.GetProperty("remotes").EnumerateArray());
        var url = new Uri(host.Client.BaseAddress!, TelemetryPath).AbsoluteUri;
        Assert.Equal(url, remote.GetProperty("url").GetString());
        Assert.Equal("Bearer {access_token}", Assert.Single(remote.GetProperty("headers").EnumerateArray()).GetProperty("value").GetString());
        Assert.Equal(url, Assert.Single(server.GetProperty("_meta").GetProperty("net.streaik/entra-protected-remotes").EnumerateArray()).GetString());

        using var legacy = await SendAsync(host.Client, "tools/list", path: "/mcp/ai-telemetry");
        Assert.Equal(HttpStatusCode.NotFound, legacy.StatusCode);
        using var anonymous = await SendAsync(host.Client, "tools/list");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("Bearer", Assert.Single(anonymous.Headers.WwwAuthenticate).Scheme);
        Assert.Equal(Origin, Assert.Single(anonymous.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Contains("WWW-Authenticate", anonymous.Headers.GetValues("Access-Control-Expose-Headers").Single());
        using var wrongAudience = await SendAsync(host.Client, "tools/list", TestAgentHost.Token("caller", audience: "gateway"));
        Assert.Equal(HttpStatusCode.Unauthorized, wrongAudience.StatusCode);
        using var wrongScope = await SendAsync(host.Client, "tools/list", TestAgentHost.Token("caller", scope: "other"));
        Assert.Equal(HttpStatusCode.Forbidden, wrongScope.StatusCode);

        var token = TestAgentHost.Token("caller");
        using var listed = await SendAsync(host.Client, "tools/list", token);
        var tools = (await ReadAsync(listed)).GetProperty("tools").EnumerateArray();
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["users"] = "userId", ["endpoints"] = "endpoint", ["targets"] = "provider", ["events"] = "timestamp",
        };
        Assert.Equal(expected.Count, tools.Count());
        foreach (var tool in tools)
        {
            var name = tool.GetProperty("name").GetString()!;
            var field = expected[name["ai_telemetry_list_".Length..]];
            Assert.True(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            var output = tool.GetProperty("outputSchema").GetProperty("properties");
            var item = output.GetProperty("items").GetProperty("items");
            Assert.True(item.GetProperty("properties").TryGetProperty(field, out _));
            Assert.True(output.TryGetProperty("nextCursor", out _));
            var input = tool.GetProperty("inputSchema").GetProperty("properties");
            Assert.True(input.TryGetProperty("pageSize", out _));
            Assert.False(input.TryGetProperty("services", out _));
            using var called = await SendAsync(host.Client, "tools/call", token, name, new { pageSize = 1 });
            var structured = (await ReadAsync(called)).GetProperty("structuredContent");
            var row = Assert.Single(structured.GetProperty("items").EnumerateArray());
            Assert.True(row.TryGetProperty(field, out _));
            if (field == "userId") Assert.Equal("someone-else", row.GetProperty(field).GetString());
        }
        using var invalid = await SendAsync(host.Client, "tools/call", token, "ai_telemetry_list_users", new { pageSize = 0 });
        var error = await ReadAsync(invalid);
        Assert.True(error.GetProperty("isError").GetBoolean());
        Assert.Contains("Page size must be", error.GetProperty("content")[0].GetProperty("text").GetString());
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string? token = null,
        string? tool = null, object? arguments = null, string path = TelemetryPath)
    {
        var parameters = new Dictionary<string, object> { ["_meta"] = new Dictionary<string, object>
        {
            ["io.modelcontextprotocol/protocolVersion"] = McpTransport.ProtocolVersion,
            ["io.modelcontextprotocol/clientCapabilities"] = new { },
            ["io.modelcontextprotocol/clientInfo"] = new { name = "Agents tests", version = "1.0.0" },
        } };
        if (tool is not null)
        {
            parameters["name"] = tool;
            parameters["arguments"] = arguments ?? new { };
        }
        using var request = TestAgentHost.Post(path, new { jsonrpc = "2.0", id = 1, method, @params = parameters }, token);
        request.Headers.Add("Origin", Origin);
        request.Headers.Add(McpTransport.VersionHeader, McpTransport.ProtocolVersion);
        request.Headers.Add("Mcp-Method", method);
        if (tool is not null) request.Headers.Add("Mcp-Name", tool);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var data = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, data);
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            data = data.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
        var value = JsonSerializer.Deserialize<JsonElement>(data);
        Assert.True(value.TryGetProperty("result", out var result), data);
        return result;
    }

    private sealed class Reader : IUsageReader
    {
        public Task<UsagePage<UsageUser>> ListUsersAsync(UsagePageRequest page, CancellationToken ct)
        {
            Assert.Equal(1, page.GetSize());
            return Task.FromResult(new UsagePage<UsageUser>([new("someone-else")], "another-page"));
        }

        public Task<UsagePage<UsageEndpointInfo>> ListEndpointsAsync(UsagePageRequest page, CancellationToken ct) =>
            Task.FromResult(new UsagePage<UsageEndpointInfo>([new("/v1/responses")], null));

        public Task<UsagePage<UsageTargetInfo>> ListTargetsAsync(UsagePageRequest page, CancellationToken ct) =>
            Task.FromResult(new UsagePage<UsageTargetInfo>([new("test", "model")], null));

        public Task<UsagePage<UsageEvent>> ListEventsAsync(UsagePageRequest page, UsageEventFilter filter, CancellationToken ct) =>
            Task.FromResult(new UsagePage<UsageEvent>([new(Guid.NewGuid(), DateTimeOffset.UtcNow, "someone-else", "/v1/responses",
                "test", "model", 11, 12, 0.1m, JsonSerializer.Deserialize<JsonElement>("""{"input_tokens":11}"""))], null));
    }
}
