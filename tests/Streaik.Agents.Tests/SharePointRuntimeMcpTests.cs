using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Agents.AspNetCore;
using Streaik.Mcp.Hosting;

namespace Streaik.Agents.Tests;

public sealed class SharePointRuntimeMcpTests
{
    private const string Tool = "agent_sharepoint_runtime_ask";
    private const string WorkflowTool = "agent_sharepoint_runtime_run_workflow";
    private const string AgentLink = "https://example.sharepoint.com/sites/test/agent.json";
    private const string WorkflowLink = "https://example.sharepoint.com/sites/test/workflow.yaml";

    [Fact]
    public async Task AskKeepsLegacySchemaAndRunsWithSeparateDelegatedCredentials()
    {
        var graph = new GraphFiles();
        await using var host = await Start(graph);
        using var unauthorized = await Send(host.Client, "tools/list");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var discovery = await host.Client.GetFromJsonAsync<JsonElement>(McpDiscovery.Route);
        var remote = Assert.Single(Assert.Single(discovery.GetProperty("servers").EnumerateArray()).GetProperty("server")
            .GetProperty("remotes").EnumerateArray());
        Assert.EndsWith(SharePointRuntimeMcp.Path, remote.GetProperty("url").GetString());
        Assert.Equal("Bearer {access_token}", remote.GetProperty("headers")[0].GetProperty("value").GetString());

        var token = TestAgentHost.Token("caller");
        using var list = await Send(host.Client, "tools/list", token);
        var tool = Assert.Single((await Result(list)).GetProperty("tools").EnumerateArray());
        Assert.Equal(Tool, tool.GetProperty("name").GetString());
        Assert.Equal("Ask an AI agent by SharePoint agent.json file.", tool.GetProperty("description").GetString());
        Assert.Equal(new[] { "agentJsonFileUrl", "task" }, tool.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(value => value.GetString()));

        using var invalid = await Send(host.Client, "tools/call", token, Tool, new { agentJsonFileUrl = "https://elsewhere.test/agent.json", task = "Say hello" });
        Assert.True((await Result(invalid)).GetProperty("isError").GetBoolean());
        Assert.Equal(0, graph.Calls);

        using var call = await Send(host.Client, "tools/call", token, Tool,
            new { agentJsonFileUrl = AgentLink, task = "Say hello" }, progress: true);
        Assert.Contains("notifications/progress", await call.Content.ReadAsStringAsync());
        var reply = await Result(call);
        Assert.Contains("Hello there", reply.GetProperty("structuredContent").GetRawText());
        Assert.Equal(2, graph.Calls);
        var gateway = Assert.Single(host.Gateway.Calls.Where(item => item.Endpoint.AbsolutePath.EndsWith("/responses")));
        Assert.Equal("Bearer downstream-caller", gateway.Headers["Authorization"]);
        Assert.Contains("Say hello", gateway.Body.GetRawText());
    }

    [Fact]
    public async Task OptInYamlWorkflowInvokesTheSuppliedAgentAndReturnsLegacyEvents()
    {
        var graph = new GraphFiles();
        await using var host = await Start(graph, workflow: true);
        var token = TestAgentHost.Token("caller");
        using var list = await Send(host.Client, "tools/list", token);
        var tool = Assert.Single((await Result(list)).GetProperty("tools").EnumerateArray(), item => item.GetProperty("name").GetString() == WorkflowTool);
        Assert.Equal(new[] { "agentJsonFileUrls", "workflowYaml", "task" }, tool.GetProperty("inputSchema").GetProperty("required")
            .EnumerateArray().Select(value => value.GetString()));

        using var call = await Send(host.Client, "tools/call", token, WorkflowTool,
            new { agentJsonFileUrls = new[] { AgentLink }, workflowYaml = WorkflowLink, task = "Say hello from YAML" });
        var reply = await Result(call);
        Assert.True(reply.TryGetProperty("structuredContent", out var output), reply.GetRawText());
        Assert.NotEmpty(output.GetProperty("events").EnumerateArray());
        Assert.Equal(4, graph.Calls);
        var gateway = Assert.Single(host.Gateway.Calls.Where(item => item.Endpoint.AbsolutePath.EndsWith("/responses")));
        Assert.Contains("Say hello from YAML", gateway.Body.GetRawText());
    }

    private static Task<TestAgentHost> Start(GraphFiles graph, bool workflow = false) => TestAgentHost.StartAsync(azure: true,
        sharePointWorkflows: workflow, configureServices: services =>
        {
            SharePointRuntimeFiles.AddServices(services, (_, _) => ValueTask.FromResult("delegated-graph-test"));
            services.AddHttpClient(SharePointRuntimeFiles.ClientName).ConfigurePrimaryHttpMessageHandler(() => graph);
        });

    private static async Task<HttpResponseMessage> Send(HttpClient client, string method, string? token = null, string? name = null,
        object? args = null, bool progress = false)
    {
        var parameters = new Dictionary<string, object> { ["_meta"] = new Dictionary<string, object>
        {
            ["io.modelcontextprotocol/protocolVersion"] = McpTransport.ProtocolVersion,
            ["io.modelcontextprotocol/clientCapabilities"] = new { },
            ["io.modelcontextprotocol/clientInfo"] = new { name = "runtime-test", version = "1" },
        } };
        if (progress) ((Dictionary<string, object>)parameters["_meta"])["progressToken"] = "test-progress";
        if (name is not null) { parameters["name"] = name; parameters["arguments"] = args ?? new { }; }
        using var request = TestAgentHost.Post(SharePointRuntimeMcp.Path, new { jsonrpc = "2.0", id = 1, method, @params = parameters }, token);
        request.Headers.Add(McpTransport.VersionHeader, McpTransport.ProtocolVersion);
        request.Headers.Add("Mcp-Method", method);
        if (name is not null) request.Headers.Add("Mcp-Name", name);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> Result(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            text = text.Split('\n').Single(line => line.StartsWith("data: ") && line.Contains("\"result\""))[6..];
        Assert.True(JsonSerializer.Deserialize<JsonElement>(text).TryGetProperty("result", out var result), text);
        return result;
    }

    private sealed class GraphFiles : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var uri = request.RequestUri!;
            HttpResponseMessage response;
            if (uri.Host == "graph.microsoft.com")
            {
                Assert.Equal("delegated-graph-test", request.Headers.Authorization?.Parameter);
                var encoded = uri.AbsolutePath.Split('/')[3][2..].Replace('-', '+').Replace('_', '/');
                var link = Encoding.UTF8.GetString(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '=')));
                Assert.Contains(link, new[] { AgentLink, WorkflowLink });
                response = new(HttpStatusCode.Found);
                response.Headers.Location = new Uri(link);
            }
            else
            {
                Assert.Null(request.Headers.Authorization);
                response = new(HttpStatusCode.OK) { Content = new StringContent(uri.AbsoluteUri == AgentLink
                    ? """{"name":"GreetingAgent","instructions":"Reply with a greeting.","model":{"id":"openai/test"},"mcpServers":{"disabled-fixture":{"disabled":true}},"skills":[],"plugins":[]}"""
                    : """
                    kind: Workflow
                    trigger:
                      kind: OnConversationStart
                      id: start
                      actions:
                        - kind: InvokeAzureAgent
                          id: greet
                          agent:
                            name: GreetingAgent
                          input:
                            messages: =System.LastMessage
                          output:
                            autoSend: true
                    """) };
            }
            return Task.FromResult(response);
        }
    }
}
