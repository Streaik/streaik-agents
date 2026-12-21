using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Streaik.Tools;

namespace Streaik.Agents.Tests;

public sealed class AgentGatewayTransportTests
{
    private const string Messages = "v1/messages";
    private const string Completions = "v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Key = "fixture-provider-secret";

    [Theory]
    [InlineData("v1/responses")]
    [InlineData(Completions)]
    public async Task Header_auth_relays_only_the_selected_provider_settings(string transport)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => transport == "v1/responses" ? GatewayFixture.Text(call, "Done") : GatewayFixture.Native(call, text: "Done");
        var body = new
        {
            agent = new { name = "Regional", transport, model = new { id = "cloudflare/test" } },
            messages = new[] { new { role = "user", content = "Hello" } }
        };
        using (var missing = TestAgentHost.Post("/" + Completions, body, Key))
        using (var rejected = await host.Client.SendAsync(missing))
        {
            Assert.False(rejected.IsSuccessStatusCode);
            Assert.Contains("X-cloudflare-AccountId", await rejected.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }
        Assert.Empty(host.Gateway.Calls);

        using var request = TestAgentHost.Post("/" + Completions, body, Key);
        request.Headers.Add("x-cloudflare-accountid", "abcdef0123456789abcdef0123456789");
        request.Headers.Add("X-BytePlus-Key", "other-key");
        request.Headers.Add("X-BytePlus-Region", "eu-west");
        using var response = await host.Client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var sent = Assert.Single(host.Gateway.Calls);
        Assert.Equal(Key, sent.Headers["x-cloudflare-key"]);
        Assert.Equal("abcdef0123456789abcdef0123456789", sent.Headers["x-cloudflare-accountid"]);
        Assert.DoesNotContain(sent.Headers.Keys, name => name.StartsWith("X-BytePlus-", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("abcdef0123456789abcdef0123456789", sent.Body.GetRawText());
    }

    [Theory]
    [InlineData("v1/responses", "client")]
    [InlineData(Messages, "client")]
    [InlineData(Completions, "client")]
    [InlineData("v1/responses", "server")]
    [InlineData(Messages, "server")]
    [InlineData(Completions, "server")]
    public async Task Only_hosted_resource_read_is_delegated_to_the_gateway(string transport, string execution)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => transport == "v1/responses" ? GatewayFixture.Text(call, "Done") : GatewayFixture.Native(call, text: "Done");
        var request = Parse($$$$"""
            {"agent":{"name":"Delegated","transport":"{{{{transport}}}}","model":{"id":"openai/test"},"tools":[
                {"type":"mcp","execution":"server","server_label":"docs","server_url":"https://docs.example.test/mcp","require_approval":"never"},
                {"type":"resource_search","execution":"server","model":"{{{{(execution == "client" ? "anthropic" : "openai")}}}}/selector","require_approval":"never"},
                {"type":"resource_read","execution":"{{{{execution}}}}"}]},"messages":[{"role":"user","content":"Hello"}]}
            """);
        using var response = await host.Client.SendAsync(TestAgentHost.Post("/" + Completions, request, Key));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var tools = Assert.Single(host.Gateway.Calls).Body.GetProperty("tools").EnumerateArray().ToArray();
        var descriptors = tools.Select(tool => transport == Completions ? tool.GetProperty("function") : tool).ToArray();
        var reads = descriptors.Where(tool => tool.TryGetProperty("name", out var name) && name.ValueEquals(ResourceReadDefinition.Kind));
        if (execution == "client")
        {
            Assert.Empty(reads);
            return;
        }
        var delegated = Assert.Single(reads);
        var definition = transport == "v1/responses" ? HostedToolsJson.ParseNamed(delegated, ResourceReadDefinition.Kind) :
            HostedToolsJson.ParseNamedOptions(ResourceReadDefinition.Kind, delegated.GetProperty(transport == Messages ? "input_schema" : "parameters").GetProperty(ResourceReadDefinition.Kind));
        Assert.Null(Assert.IsType<ResourceReadDefinition>(definition).Execution);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Agent_resource_read_rejects_removed_enabled_flag(bool enabled)
    {
        await using var host = await TestAgentHost.StartAsync();
        using var response = await host.Client.SendAsync(TestAgentHost.Post("/" + Completions, new
        {
            agent = new { name = "Inventory", model = new { id = "openai/test" }, tools = new[] { new { type = "resource_read", enabled } } },
            messages = new[] { new { role = "user", content = "Hello" } }
        }, Key));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Gateway.Calls);
    }

    [Theory]
    [InlineData("client", false)]
    [InlineData("server", true)]
    public async Task Only_hosted_date_time_is_delegated_to_the_gateway(string execution, bool hosted)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => GatewayFixture.Native(call);
        using var request = TestAgentHost.Post("/" + Completions, new
        {
            agent = new { name = "Clock", transport = Completions, model = new { id = "openai/test" },
                tools = new[] { new { type = "date_time", execution, allowed_callers = new[] { "direct" }, defer_loading = true } } },
            messages = new[] { new { role = "user", content = "What time is it?" } }
        }, Key);
        using var response = await host.Client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var body = Assert.Single(host.Gateway.Calls).Body;
        if (hosted)
        {
            var function = Assert.Single(body.GetProperty("tools").EnumerateArray()).GetProperty("function");
            Assert.Equal("date_time", function.GetProperty("name").GetString());
            var descriptor = Assert.IsType<DateTimeToolDefinition>(HostedToolsJson.ParseNamedOptions("date_time", function.GetProperty("parameters").GetProperty("date_time")));
            Assert.Equal(ToolCaller.Direct, Assert.Single(descriptor.AllowedCallers!));
            Assert.True(descriptor.DeferLoading);
        }
        else Assert.False(body.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() != 0);
    }

    [Theory]
    [InlineData(Completions, "mistral")]
    [InlineData(Messages, "anthropic")]
    [InlineData(Completions, "ditfa")]
    [InlineData(Messages, "ditfa")]
    public async Task Native_metadata_preserves_provider_json_but_not_runtime_controls(string transport, string provider)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => GatewayFixture.Native(call);
        var request = Parse($$$$$"""
            {"agent":{"name":"Inline","transport":"{{{{{transport}}}}}","model":{"id":"{{{{{provider}}}}}/test","providerMetadata":{
              "native_option":{"mode":"example","values":[1,null],"explicit_null":null},"native_null":null,
              "MODEL":"other/secret","MESSAGES":[{"role":"user","content":"replace"}],"STREAM":true,"STORE":true,
              "Parallel_Tool_Calls":true,"Tool_Choice":"required","HEADERS":{"authorization":"replace"},
              "{{{{{provider}}}}}":{"mcp_servers":[{"url":"https://example.test"}]}}}},
             "messages":[{"role":"user","content":"Original message"}], "tool_choice":"none", "stream":false}
            """);
        using var response = await host.Client.SendAsync(TestAgentHost.Post("/" + Completions, request, Key));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var call = Assert.Single(host.Gateway.Calls);
        Assert.Equal(Key, call.Headers[$"x-{provider}-key"]);
        var body = call.Body;
        Assert.Equal($"{provider}/test", body.GetProperty("model").GetString());
        Assert.False(body.GetProperty("stream").GetBoolean());
        Assert.Contains("Original message", body.GetProperty("messages").GetRawText());
        Assert.DoesNotContain("replace", body.GetRawText());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("native_null").ValueKind);
        Assert.True(JsonElement.DeepEquals(Parse("""{"mode":"example","values":[1,null],"explicit_null":null}"""), body.GetProperty("native_option")));
        Assert.DoesNotContain(body.EnumerateObject(), field => new[] { "tool_choice", "parallel_tool_calls", "headers", provider }
            .Contains(field.Name, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Chat_completions_omits_configured_provider_tools_when_disabled()
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => GatewayFixture.Native(call);
        var request = Parse("""
            {"agent":{"name":"Inline","transport":"v1/chat/completions","model":{"id":"mistral/test","providerMetadata":{
              "tools":[{"type":"image_generation","tool_configuration":{"include":null}}],"reasoning_effort":"high"}}},
             "messages":[{"role":"user","content":"Hello"}], "tool_choice":"none"}
            """);
        using var response = await host.Client.SendAsync(TestAgentHost.Post("/" + Completions, request, Key));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var body = Assert.Single(host.Gateway.Calls).Body;
        Assert.Equal("high", body.GetProperty("reasoning_effort").GetString());
        Assert.False(body.TryGetProperty("tools", out var tools) && tools.ValueKind is not JsonValueKind.Null);
    }

    [Theory]
    [InlineData("""{"type":"function","function":{"name":"browser_lookup"}}""")]
    [InlineData("""{"type":"mcp","server_url":"https://example.test"}""")]
    public async Task Chat_completions_provider_metadata_cannot_register_callbacks_or_mcp_tools(string descriptor)
    {
        await using var host = await TestAgentHost.StartAsync();
        var request = Parse($$$$"""
            {"agent":{"name":"Inline","transport":"v1/chat/completions","model":{"id":"mistral/test","providerMetadata":{
              "tools":[{{{{descriptor}}}}]}}},"messages":[{"role":"user","content":"Hello"}]}
            """);
        using var response = await host.Client.SendAsync(TestAgentHost.Post("/" + Completions, request, Key));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("unsupported_transport_feature", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Gateway.Calls);
    }

    [Theory]
    [InlineData("v1/responses", false)]
    [InlineData("v1/responses", true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Completions, false)]
    [InlineData(Completions, true)]
    public async Task Delegated_tools_cross_the_gateway_boundary_alongside_caller_functions(string transport, bool stream)
    {
        await using var host = await TestAgentHost.StartAsync();
        var responses = transport == "v1/responses";
        host.Gateway.Respond = call => call.Body.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() > 0
            ? responses ? GatewayFixture.Complete(call, [new { type = "function_call", call_id = "call_native", name = "weather", arguments = "{}" }])
                : GatewayFixture.Native(call, tool: "weather", arguments: "{}")
            : responses ? GatewayFixture.Text(call, "No tools") : GatewayFixture.Native(call, "No tools");
        var request = Parse($$$$"""
            {"agent":{"name":"Delegated","transport":"{{{{transport}}}}","model":{"id":"openai/test"},
              "tools":[{"type":"mcp","execution":"server","server_label":"inventory","server_url":"https://inventory.example.test/mcp","require_approval":"never"}]},
             "stream":{{{{(stream ? "true" : "false")}}}}, "messages":[{"role":"user","content":"Forecast?"}],
             "tools":[{"type":"function","function":{"name":"weather","parameters":{"type":"object"}}}]}
            """);
        using (var response = await host.Client.SendAsync(TestAgentHost.Post("/" + Completions, request, Key)))
        {
            var wire = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, wire);
            Assert.Contains("call_native", wire);
            Assert.Contains("weather", wire);
            Assert.DoesNotContain("inventory.example", wire);
        }
        var call = Assert.Single(host.Gateway.Calls);
        Assert.Equal($"/base/{transport}", call.Endpoint.AbsolutePath);
        var sent = call.Body.GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal(2, sent.Length);
        var declarations = transport == Completions ? sent.Select(tool => tool.GetProperty("function")).ToArray() : sent;
        Assert.Equal("weather", declarations[0].GetProperty("name").GetString());
        Assert.Equal("mcp", declarations[1].GetProperty("name").GetString());
        var parsed = responses ? HostedToolsJson.ParseNamed(declarations[1], "mcp") : HostedToolsJson.ParseNamedOptions("mcp",
            declarations[1].GetProperty(transport == Messages ? "input_schema" : "parameters").GetProperty("mcp"));
        var descriptor = Assert.IsType<McpToolDefinition>(parsed);
        Assert.Equal("inventory", descriptor.ServerLabel);
        Assert.IsType<McpApprovalPolicy.Never>(descriptor.RequireApproval);
        Assert.Null(descriptor.Execution); // The agent's "server" is the gateway, not the inference provider.

        var disabled = System.Text.Json.Nodes.JsonNode.Parse(request.GetRawText())!;
        disabled["tool_choice"] = "none";
        using var noTools = await host.Client.SendAsync(TestAgentHost.Post("/" + Completions, disabled, Key));
        Assert.True(noTools.IsSuccessStatusCode, await noTools.Content.ReadAsStringAsync());
        Assert.Equal(2, host.Gateway.Calls.Count);
        Assert.False(host.Gateway.Calls.Last().Body.TryGetProperty("tools", out var disabledTools)
            && disabledTools.ValueKind == JsonValueKind.Array && disabledTools.GetArrayLength() != 0);
    }

    [Theory]
    [InlineData(Messages)]
    [InlineData(Completions)]
    public async Task Caller_functions_cannot_inject_gateway_owned_tools(string transport)
    {
        await using var host = await TestAgentHost.StartAsync();
        var request = Parse($$$$$"""
            {"agent":{"name":"Inline","transport":"{{{{{transport}}}}}","model":{"id":"openai/test"}},
             "messages":[{"role":"user","content":"Forecast?"}],"tools":[{"type":"function","function":{"name":"mcp",
               "parameters":{"type":"object","mcp":{"server_label":"inventory","server_url":"https://inventory.example.test/mcp"}}}}]}
            """);
        using var response = await host.Client.SendAsync(TestAgentHost.Post("/" + Completions, request, Key));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_agent_tool", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Gateway.Calls);
    }

    [Theory]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Completions, false)]
    [InlineData(Completions, true)]
    public async Task Delegated_mcp_approval_is_not_retried_or_downgraded(string transport, bool stream)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = _ => GatewayFixture.Reply("""
            {"error":{"message":"This MCP tool requires approval. Use /v1/responses to approve and continue."}}
            """, status: HttpStatusCode.UnprocessableEntity);
        using var request = TestAgentHost.Post(Responses, new
        {
            agent = new { name = "Delegated", transport, model = new { id = "openai/test" }, tools = new[]
                { new { type = "mcp", execution = "server", server_label = "inventory", server_url = "https://inventory.example.test/mcp", require_approval = "always" } } },
            input = "Look up inventory.", stream
        }, Key);
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("requires approval", await response.Content.ReadAsStringAsync());
        var sent = Assert.Single(host.Gateway.Calls);
        Assert.Equal($"/base/{transport}", sent.Endpoint.AbsolutePath);
        var descriptor = sent.Body.GetProperty("tools")[0];
        var schema = transport == Messages ? descriptor.GetProperty("input_schema") : descriptor.GetProperty("function").GetProperty("parameters");
        Assert.Equal("always", schema.GetProperty("mcp").GetProperty("require_approval").GetString());
    }

    [Theory]
    [InlineData(Messages, false)]
    [InlineData("/v1/messages", true)]
    [InlineData(Completions, false)]
    [InlineData("/v1/chat/completions", true)]
    public async Task Responses_ingress_uses_the_selected_native_transport_and_counts_one_round(string transport, bool stream)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => GatewayFixture.Native(call);
        var messages = transport.EndsWith(Messages, StringComparison.Ordinal);
        var provider = messages ? "anthropic" : "openai";
        using var request = TestAgentHost.Post(Responses, new
        {
            agent = new { name = "Inline", transport, instructions = "Agent instructions", model = new { id = $"{provider}/test", providerMetadata = new
                { model = "other/secret", stream = !stream, store = true, max_tokens = 999, top_p = 0.8 } } },
            instructions = "Caller instructions", max_output_tokens = 123, stream,
            input = new[] { new { role = "user", content = "Q1" }, new { role = "assistant", content = "A1" }, new { role = "user", content = "Q2" } }
        }, Key);
        request.Headers.Add("x-mistral-key", "other-provider-key");
        using var response = await host.Client.SendAsync(request);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        var result = AgentAccountingTests.Terminal(wire, chat: false, stream: stream);
        Assert.Contains("Hello there", result.ToJsonString());
        Assert.Equal(6, (int?)result["usage"]!["input_tokens"]);
        Assert.Equal(2, (int?)result["usage"]!["output_tokens"]);
        Assert.Equal(8, (int?)result["usage"]!["total_tokens"]);
        Assert.Equal(2, (int?)result["usage"]!["input_tokens_details"]!["cached_tokens"]);
        Assert.Equal(1, (int?)result["usage"]!["input_tokens_details"]!["cache_write_tokens"]);
        Assert.Equal(0.004m, (decimal?)result["metadata"]!["gateway"]!["cost"]);
        var upstream = Assert.Single(host.Gateway.Calls);
        Assert.Equal($"/base/{transport.TrimStart('/')}", upstream.Endpoint.AbsolutePath);
        Assert.Equal(Key, upstream.Headers[$"x-{provider}-key"]);
        Assert.False(upstream.Headers.ContainsKey("x-mistral-key"));
        Assert.Equal($"{provider}/test", upstream.Body.GetProperty("model").GetString());
        Assert.Equal(stream, upstream.Body.GetProperty("stream").GetBoolean());
        Assert.Equal(123, upstream.Body.GetProperty(messages ? "max_tokens" : "max_completion_tokens").GetInt32());
        Assert.Equal(0.8, upstream.Body.GetProperty("top_p").GetDouble());
        Assert.Contains("Agent instructions", upstream.Body.GetRawText());
        Assert.Contains("Caller instructions", upstream.Body.GetRawText());
        var turns = upstream.Body.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(new[] { "user", "assistant", "user" }, turns.Where(turn => turn.GetProperty("role").GetString() != "system")
            .Select(turn => turn.GetProperty("role").GetString()));
        if (messages)
        {
            Assert.Equal("2023-06-01", upstream.Headers["anthropic-version"]);
            Assert.Contains("Caller instructions", upstream.Body.GetProperty("system").GetRawText());
            Assert.False(upstream.Body.TryGetProperty("store", out _));
        }
        else
        {
            Assert.False(upstream.Body.GetProperty("store").GetBoolean());
            Assert.False(upstream.Body.TryGetProperty("max_tokens", out _));
            if (stream) Assert.True(upstream.Body.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Caller_tool_history_and_returned_calls_cross_native_protocols(bool outboundMessages, bool stream)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => GatewayFixture.Native(call, tool: "weather");
        var body = outboundMessages ? $$$"""
            {"agent":{"name":"Inline","transport":"v1/messages","model":{"id":"openai/test"}},"stream":{{{(stream ? "true" : "false")}}},
             "messages":[{"role":"developer","content":"Developer note"},{"role":"user","content":"Forecast?"},
              {"role":"assistant","tool_calls":[{"id":"call_prior","type":"function","function":{"name":"weather","arguments":"{}"}}]},
              {"role":"tool","tool_call_id":"call_prior","content":"Clear"},{"role":"user","content":"Tomorrow?"}],
             "tools":[{"type":"function","function":{"name":"weather"}}],"tool_choice":{"type":"function","function":{"name":"weather"}},"parallel_tool_calls":false}
            """ : $$$"""
            {"agent":{"name":"Inline","transport":"v1/chat/completions","model":{"id":"openai/test"}},"max_tokens":127,"stream":{{{(stream ? "true" : "false")}}},
             "system":"Developer note","messages":[{"role":"user","content":"Forecast?"},
              {"role":"assistant","content":[{"type":"text","text":"Checking"},{"type":"tool_use","id":"call_prior","name":"weather","input":{}}]},
              {"role":"user","content":[{"type":"tool_result","tool_use_id":"call_prior","content":"Clear"},{"type":"text","text":"Tomorrow?"}]}],
             "tools":[{"name":"weather","input_schema":{"type":"object"}}],"tool_choice":{"type":"tool","name":"weather","disable_parallel_tool_use":true}}
            """;
        using var request = TestAgentHost.Post(outboundMessages ? "/" + Completions : "/" + Messages, Parse(body), Key);
        using var response = await host.Client.SendAsync(request);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        Assert.Contains("call_native", wire);
        Assert.Contains("Lyon", wire);
        Assert.Contains(outboundMessages ? "\"finish_reason\":\"tool_calls\"" : "\"stop_reason\":\"tool_use\"", wire);
        var sent = Assert.Single(host.Gateway.Calls).Body;
        var turns = sent.GetProperty("messages").EnumerateArray().ToArray();
        if (outboundMessages)
        {
            Assert.Equal(4096, sent.GetProperty("max_tokens").GetInt32());
            Assert.Contains("Developer note", sent.GetProperty("system").GetRawText());
            var blocks = turns[^1].GetProperty("content").EnumerateArray().ToArray();
            Assert.Equal("call_prior", blocks[0].GetProperty("tool_use_id").GetString());
            Assert.Equal("Tomorrow?", blocks[1].GetProperty("text").GetString());
            Assert.True(sent.GetProperty("tool_choice").GetProperty("disable_parallel_tool_use").GetBoolean());
        }
        else
        {
            Assert.Equal(127, sent.GetProperty("max_completion_tokens").GetInt32());
            Assert.Equal("Checking", turns[^3].GetProperty("content").GetString());
            Assert.Equal("call_prior", turns[^3].GetProperty("tool_calls")[0].GetProperty("id").GetString());
            Assert.Equal("call_prior", turns[^2].GetProperty("tool_call_id").GetString());
            Assert.False(sent.GetProperty("parallel_tool_calls").GetBoolean());
        }
    }

    [Fact]
    public async Task Mixed_transport_workflow_resumes_the_same_native_tool_turn()
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => call.Endpoint.AbsolutePath == "/base/v1/messages"
            ? call.Body.GetRawText().Contains("tool_result", StringComparison.Ordinal) ? GatewayFixture.Native(call, "Draft after tool") : GatewayFixture.Native(call, tool: "weather")
            : GatewayFixture.Native(call, "Review complete");
        using var start = TestAgentHost.Post("/" + Completions, Parse("""
            {"agents":[{"name":"Draft","transport":"v1/messages","model":{"id":"openai/draft"}},
                        {"name":"Review","transport":"v1/chat/completions","model":{"id":"openai/review"}}],
             "workflow_type":"sequential","messages":[{"role":"user","content":"What is the forecast?"}],
             "tools":[{"type":"function","function":{"name":"weather"}}]}
            """), Key);
        using var first = await host.Client.SendAsync(start);
        var paused = await first.Content.ReadAsStringAsync();
        Assert.True(first.IsSuccessStatusCode, paused);
        var token = Parse(paused).GetProperty("workflow_continuation").GetString();
        Assert.Contains("call_native", paused);
        Assert.Single(host.Gateway.Calls);

        using var resume = TestAgentHost.Post("/" + Completions, new { workflow_continuation = token,
            messages = new[] { new { role = "tool", tool_call_id = "call_native", content = "Clear" } } }, Key);
        using var final = await host.Client.SendAsync(resume);
        var wire = await final.Content.ReadAsStringAsync();
        Assert.True(final.IsSuccessStatusCode, wire);
        Assert.Contains("Review complete", wire);
        Assert.DoesNotContain("workflow_continuation", wire);
        var calls = host.Gateway.Calls.ToArray();
        Assert.Equal(new[] { "/base/v1/messages", "/base/v1/messages", "/base/v1/chat/completions" }, calls.Select(call => call.Endpoint.AbsolutePath));
        Assert.Contains("Clear", calls[1].Body.GetRawText());
        Assert.All(calls, call => Assert.False(call.Body.TryGetProperty("workflow_continuation", out _)));
    }

    [Theory]
    [InlineData(Messages)]
    [InlineData(Completions)]
    public async Task Terminal_markers_are_required_and_errors_are_sanitized(string transport)
    {
        await using var host = await TestAgentHost.StartAsync();
        var error = new { type = "error", error = new { type = "api_error", message = $"Rejected credential {Key}" } };
        host.Gateway.Respond = call => GatewayFixture.Native(call, terminate: false);
        using (var response = await SendResponsesAsync(host, transport, stream: true))
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.Contains("response.failed", text);
            Assert.DoesNotContain("response.completed", text);
        }
        host.Gateway.Respond = call => GatewayFixture.Reply(GatewayFixture.Frame(error, transport == Messages ? "error" : null), stream: true);
        using (var response = await SendResponsesAsync(host, transport, stream: true))
        {
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains("Rejected credential [redacted]", body);
            Assert.DoesNotContain(Key, body);
        }
        host.Gateway.Respond = call => GatewayFixture.Reply(JsonSerializer.Serialize(error), status: HttpStatusCode.TooManyRequests);
        using (var response = await SendResponsesAsync(host, transport, stream: false))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.DoesNotContain(Key, await response.Content.ReadAsStringAsync());
        }
        Assert.All(host.Gateway.Calls, call => Assert.Equal($"/base/{transport}", call.Endpoint.AbsolutePath));
    }

    [Theory]
    [InlineData(Messages)]
    [InlineData(Completions)]
    public async Task Gateway_call_honors_runtime_cancellation(string transport)
    {
        using var handler = new GatewayFixture();
        using var gateway = new HttpClient(handler) { BaseAddress = new Uri("https://gateway.example.test/base/") };
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.RespondAsync = async (_, ct) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Expected cancellation.");
        };
        var runtime = new AgentRuntime(gateway);
        var run = runtime.RunAsync(new Agent { Name = "Inline", Transport = transport, Model = new AgentModel { Id = "openai/test", Type = "language" } },
            [new ChatMessage(ChatRole.User, "Test")], cancellationToken: cancel.Token);
        try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { await cancel.CancelAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await run; });
        Assert.Single(handler.Calls);
    }

    [Theory]
    [InlineData(Messages)]
    [InlineData(Completions)]
    public async Task Invalid_tool_arguments_are_not_dispatched_and_length_is_preserved(string transport)
    {
        await using var host = await TestAgentHost.StartAsync();
        var body = Parse($$$"""
            {"agent":{"name":"Inline","transport":"{{{transport}}}","model":{"id":"openai/test"}},"stream":true,
             "messages":[{"role":"user","content":"Forecast?"}],"tools":[{"type":"function","function":{"name":"weather"}}]}
            """);
        host.Gateway.Respond = call => GatewayFixture.Native(call, tool: "weather", arguments: "{\"city\":");
        using (var request = TestAgentHost.Post("/" + Completions, body, Key))
        using (var response = await host.Client.SendAsync(request))
        {
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.DoesNotContain("call_native", await response.Content.ReadAsStringAsync());
        }
        host.Gateway.Respond = call => GatewayFixture.Native(call, limit: true);
        using (var request = TestAgentHost.Post("/" + Completions, body, Key))
        using (var response = await host.Client.SendAsync(request))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("\"finish_reason\":\"length\"", await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(2, host.Gateway.Calls.Count);
    }

    [Theory]
    [InlineData(Messages)]
    [InlineData(Completions)]
    public async Task Responses_only_tools_are_rejected_without_gateway_calls(string transport)
    {
        await using var host = await TestAgentHost.StartAsync();
        using var request = TestAgentHost.Post(Responses, Parse($$"""
            {"agent":{"name":"Inline","transport":"{{transport}}","model":{"id":"openai/test"},
              "tools":[{"type":"mcp","execution":"provider","server_label":"fixture","server_url":"https://example.test/mcp"}]},
             "input":"Test","stream":true}
            """), Key);
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("unsupported_transport_feature", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Gateway.Calls);
    }

    private static async Task<HttpResponseMessage> SendResponsesAsync(TestAgentHost host, string transport, bool stream)
    {
        using var request = TestAgentHost.Post(Responses,
            new { agent = new { name = "Inline", transport, model = new { id = "openai/test" } }, input = "Test", stream }, Key);
        return await host.Client.SendAsync(request);
    }

    private static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);
}
