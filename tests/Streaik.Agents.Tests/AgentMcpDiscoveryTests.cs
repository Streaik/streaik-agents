using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Streaik.Agents.Tests;

public sealed class AgentMcpDiscoveryTests
{
    [Fact]
    public async Task Azure_agent_host_does_not_map_or_advertise_telemetry()
    {
        await using var host = await TestAgentHost.StartAsync(azure: true);
        using var request = TestAgentHost.Post("/ai-telemetry", new { jsonrpc = "2.0", id = 1, method = "tools/list" }, TestAgentHost.Token("user"));
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var discovery = await host.Client.GetFromJsonAsync<JsonElement>("/v0.1/servers");
        Assert.DoesNotContain("/ai-telemetry", discovery.GetRawText());
    }
}
