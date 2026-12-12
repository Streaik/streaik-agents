using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Tools;
using Xunit;

namespace Streaik.Agents.Tests;

public sealed class AgentMcpFormTests
{
    private const string Form = """{"method":"elicitation/create","params":{"mode":"form","message":"Review","requestedSchema":{"type":"object","properties":{}}}}""";
    private const string Answer = """{"action":"decline"}""";
    private const string UpstreamTicket = "opaque-upstream-ticket";

    public static IEnumerable<object[]> Routes()
    {
        foreach (var (path, protocol) in new[] { ("/api/chat", McpFormWire.Protocol.Vercel), ("/v1/responses", McpFormWire.Protocol.Responses),
            ("/v1/chat/completions", McpFormWire.Protocol.Chat), ("/v1/messages", McpFormWire.Protocol.Messages) })
        foreach (var gateway in new[] { false, true })
        foreach (var stream in protocol == McpFormWire.Protocol.Vercel ? new[] { true } : new[] { false, true })
            yield return [path, protocol, gateway, stream];
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Single_agent_form_resumes_before_inference(string path, McpFormWire.Protocol protocol, bool delegated, bool stream)
    {
        var upstream = protocol == McpFormWire.Protocol.Vercel ? McpFormWire.Protocol.Responses : protocol;
        var transport = upstream switch { McpFormWire.Protocol.Chat => "v1/chat/completions", McpFormWire.Protocol.Messages => "v1/messages", _ => "v1/responses" };
        var requests = 0;
        var mcpCalls = 0;
        var tool = McpFormWire.CallId("gateway_fixture", 0);
        var parts = new[] { new McpFormWire.Call(tool, JsonSerializer.Deserialize<JsonElement>(Form),
            new() { ["streaik"] = new() { [McpFormWire.TicketKey] = UpstreamTicket } }) };
        await using var host = await TestAgentHost.StartAsync(mcp: new HostedToolAccess(
            (label, url, _, _) => ValueTask.FromResult(label == "inventory" && url == new Uri("https://inventory.example.test/mcp")
                ? new McpEndpointAccess { ToolNames = new HashSet<string> { "lookup" }, AllowUnreviewedResults = true } : null),
            CreateMcpHandler: _ => new FormServer(() => ++mcpCalls)));
        host.Client.DefaultRequestHeaders.Add("x-openai-key", "fixture-key");
        host.Gateway.RespondAsync = async (call, _) =>
        {
            var history = call.Body.GetProperty(upstream == McpFormWire.Protocol.Responses ? "input" : "messages").GetRawText();
            if (++requests == 1)
            {
                if (delegated)
                {
                    Assert.Contains("\"form\"", call.Body.GetProperty("tools").GetRawText());
                    return await GatewayPauseAsync(upstream, parts, stream);
                }
                var name = HostedToolTurn.McpFunctionName("", "inventory", "lookup");
                Assert.Contains(name, call.Body.GetProperty("tools").GetRawText());
                return upstream == McpFormWire.Protocol.Responses
                    ? GatewayFixture.Complete(call, [new { type = "function_call", call_id = "lookup_call", name, arguments = "{}" }])
                    : GatewayFixture.Native(call, tool: name, id: "lookup_call", arguments: "{}");
            }
            if (delegated)
            {
                Assert.Contains(UpstreamTicket, history);
                Assert.Contains("decline", history);
                if (requests == 2)
                {
                    Assert.Contains(tool, history);
                    return await GatewayPauseAsync(upstream, [parts[0] with { Id = McpFormWire.CallId("gateway_second", 0) }], stream);
                }
                Assert.Contains(McpFormWire.CallId("gateway_second", 0), history);
                Assert.DoesNotContain(tool, history);
            }
            else { Assert.DoesNotContain(McpFormContinuation.InputToolName, history); Assert.Contains("lookup_call", history); Assert.Contains("inventory result", history); }
            return upstream == McpFormWire.Protocol.Responses ? GatewayFixture.Text(call, "Inventory checked.") : GatewayFixture.Native(call, "Inventory checked.");
        };

        var body = JsonNode.Parse($$$$$"""
        {"agent":{"name":"FormAgent","model":{"id":"openai/test"},"transport":"{{{{{transport}}}}}","tools":[
          {"type":"mcp","server_label":"inventory","server_url":"https://inventory.example.test/mcp",
           "execution":"{{{{{(delegated ? "server" : "client")}}}}}","require_approval":"never","capabilities":{"elicitation":{"form":{}}}}]}}
        """)!.AsObject();
        var field = protocol == McpFormWire.Protocol.Responses ? "input" : "messages";
        body[field] = JsonNode.Parse(protocol switch
        {
            McpFormWire.Protocol.Vercel => """[{"id":"u1","role":"user","parts":[{"type":"text","text":"Check inventory."}]}]""",
            _ => """[{"role":"user","content":"Check inventory."}]"""
        });
        if (protocol == McpFormWire.Protocol.Messages) body["max_tokens"] = 64;
        if (protocol == McpFormWire.Protocol.Vercel) body["id"] = "form-chat";
        else body["stream"] = stream;

        using var first = await host.Client.PostAsJsonAsync(path, body);
        var wire = await first.Content.ReadAsStringAsync();
        Assert.True(first.IsSuccessStatusCode, wire);
        Assert.DoesNotContain(UpstreamTicket, wire);
        Assert.Equal(1, requests);
        var malformed = body.DeepClone();
        AppendAnswer(malformed[field]!.AsArray(), protocol, FindPrompt(wire, protocol).DeepClone().AsObject(), """{"action":"invalid"}""");
        using var rejected = await host.Client.PostAsJsonAsync(path, malformed);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        AppendAnswer(body[field]!.AsArray(), protocol, FindPrompt(wire, protocol).DeepClone().AsObject());
        using var next = await host.Client.PostAsJsonAsync(path, body);
        var second = await next.Content.ReadAsStringAsync();
        Assert.True(next.IsSuccessStatusCode, second);
        Assert.Equal(delegated ? 2 : 1, requests);
        AppendAnswer(body[field]!.AsArray(), protocol, FindPrompt(second, protocol).DeepClone().AsObject());
        using var valid = await host.Client.PostAsJsonAsync(path, body);
        var reply = await valid.Content.ReadAsStringAsync();
        Assert.True(valid.IsSuccessStatusCode, reply);
        Assert.Contains("Inventory", reply);
        Assert.Equal(delegated ? 0 : 3, mcpCalls);
        using var repeat = await host.Client.PostAsJsonAsync(path, body);
        Assert.Equal(HttpStatusCode.Forbidden, repeat.StatusCode);
        Assert.Equal(delegated ? 3 : 2, requests);
    }

    private static JsonNode FindPrompt(string wire, McpFormWire.Protocol protocol)
    {
        IEnumerable<JsonNode?> records = wire.StartsWith('{') ? [JsonNode.Parse(wire)]
            : wire.Split('\n').Where(line => line.StartsWith("data: {")).Select(line => JsonNode.Parse(line[6..]));
        return records.Select(record => protocol switch
        {
            McpFormWire.Protocol.Chat => (record?["choices"]?[0]?["message"] ?? record?["choices"]?[0]?["delta"])?["tool_calls"]?[0],
            McpFormWire.Protocol.Messages => record?["content"]?[0] ?? record?["content_block"],
            McpFormWire.Protocol.Responses => record?["output"]?[0] ?? (record?["response"]?["output"] is JsonArray { Count: > 0 } items ? items[0] : null),
            _ => record
        }).FirstOrDefault(node => (node?["provider_metadata"] ?? node?["providerMetadata"])?["streaik"]?[McpFormWire.TicketKey] is not null)
            ?? throw new InvalidOperationException(wire);
    }

    private static void AppendAnswer(JsonArray history, McpFormWire.Protocol protocol, JsonObject prompt, string answer = Answer)
    {
        var id = (string?)prompt[protocol switch { McpFormWire.Protocol.Vercel => "toolCallId", McpFormWire.Protocol.Responses => "call_id", _ => "id" }];
        switch (protocol)
        {
            case McpFormWire.Protocol.Vercel:
                history.Add(new JsonObject { ["role"] = "assistant", ["id"] = "a1", ["parts"] = new JsonArray(new JsonObject
                {
                    ["type"] = "dynamic-tool", ["toolName"] = McpFormContinuation.InputToolName, ["toolCallId"] = id, ["state"] = "output-available",
                    ["input"] = prompt["input"]?.DeepClone(), ["output"] = JsonNode.Parse(answer), ["callProviderMetadata"] = prompt["providerMetadata"]?.DeepClone()
                }) });
                break;
            case McpFormWire.Protocol.Responses:
                history.Add(prompt);
                history.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = id, ["output"] = answer });
                break;
            case McpFormWire.Protocol.Chat:
                prompt.Remove("index");
                history.Add(new JsonObject { ["role"] = "assistant", ["tool_calls"] = new JsonArray(prompt) });
                history.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = id, ["content"] = answer });
                break;
            case McpFormWire.Protocol.Messages:
                prompt["input"] = JsonNode.Parse(Form);
                history.Add(new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(prompt) });
                history.Add(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = answer }) });
                break;
        }
    }

    private static async Task<HttpResponseMessage> GatewayPauseAsync(McpFormWire.Protocol protocol, McpFormWire.Call[] calls, bool stream)
    {
        var output = new StringBuilder();
        await McpFormWire.WriteNativeAsync(protocol, "openai/test", stream, calls,
            data => { output.Append(JsonSerializer.Serialize(data)); return Task.CompletedTask; },
            (data, type) => { if (type is not null) output.AppendLine($"event: {type}"); output.AppendLine($"data: {JsonSerializer.Serialize(data)}\n"); return Task.CompletedTask; },
            () => { output.Append("data: [DONE]\n\n"); return Task.CompletedTask; });
        return GatewayFixture.Reply(output.ToString(), stream);
    }

    private sealed class FormServer(Func<int> next) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is null) return new(HttpStatusCode.NoContent);
            var json = JsonNode.Parse(await request.Content.ReadAsStringAsync(ct))!;
            if (json["id"] is not { } id) return new(HttpStatusCode.Accepted);
            var result = (string?)json["method"] switch
            {
                "server/discover" => """{"supportedVersions":["2026-07-28"],"capabilities":{"tools":{}},"serverInfo":{"name":"fixture","version":"1"}}""",
                "tools/list" => """{"tools":[{"name":"lookup","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}}]}""",
                "tools/call" => Call(json["params"]!),
                _ => throw new InvalidOperationException(json.ToJsonString())
            };
            return GatewayFixture.Reply($$"""{"jsonrpc":"2.0","id":{{id.ToJsonString()}},"result":{{result}}}""");
        }

        private string Call(JsonNode args)
        {
            Assert.IsType<JsonObject>(args["_meta"]?["io.modelcontextprotocol/clientCapabilities"]?["elicitation"]?["form"]);
            var round = next();
            if (round > 1)
            {
                Assert.Equal($"form-state-{round - 1}", (string?)args["requestState"]);
                Assert.Contains("decline", args["inputResponses"]?["a"]?.ToJsonString());
            }
            if (round < 3) return JsonSerializer.Serialize(new { resultType = "input_required", requestState = $"form-state-{round}", inputRequests = new { a = JsonNode.Parse(Form) } });
            return """{"content":[{"type":"text","text":"inventory result"}]}""";
        }
    }
}
