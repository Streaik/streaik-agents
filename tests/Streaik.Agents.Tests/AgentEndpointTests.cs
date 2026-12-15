using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Tools;

namespace Streaik.Agents.Tests;

public sealed class AgentEndpointTests
{
    private const string Chat = "/api/chat";
    private const string Responses = "/v1/responses";
    private static readonly object ChatMessages = new[] { new { id = "user1", role = "user", parts = new[] { new { type = "text", text = "Say hi" } } } };
    private static readonly object ChatBody = new
    {
        model = "GreetingAgent",
        messages = ChatMessages
    };
    private static readonly object ResponseBody = new { model = "GreetingAgent", input = "Say hi" };

    [Theory]
    [InlineData("  TOKEN ready 😀  ", 14, false, true, true)]
    [InlineData("  TOKEN ready 😀  ", 15, true, false, false)]
    [InlineData("   ", 1, false, false, false)]
    [InlineData("token", 1, false, true, false)]
    public async Task Hosted_local_tests_use_framework_checks_on_one_completed_reply(string text, int minLength,
        bool caseSensitive, bool nonEmpty, bool keywords)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => GatewayFixture.Text(call, text);
        var agent = new
        {
            name = "Tested", model = new { id = "openai/test" }, evaluations = new
            {
                localEvaluator = new
                {
                    nonEmpty = new { minLength }, keywordCheck = new { keywords = new[] { "token", "ready", " " }, caseSensitive },
                    toolCallsPresent = true, toolCalledCheck = new { toolNames = new[] { "lookup" } }, hasImageContent = true
                }
            }
        };
        using var response = await host.Client.SendAsync(TestAgentHost.Post(Chat, new { agent, messages = ChatMessages }, "alice-key"));
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        var checks = EvaluationChecks(Events(wire, out var done));
        Assert.True(done);
        Assert.Equal(nonEmpty, checks.GetProperty("nonEmpty").GetBoolean());
        Assert.Equal(keywords, checks.GetProperty("keywordCheck").GetBoolean());
        Assert.False(checks.GetProperty("toolCallsPresent").GetBoolean());
        Assert.False(checks.GetProperty("toolCalledCheck").GetBoolean());
        Assert.False(checks.GetProperty("hasImageContent").GetBoolean());
        Assert.DoesNotContain("evaluations", Assert.Single(host.Gateway.Calls).Body.GetRawText());
    }

    [Fact]
    public async Task Hosted_image_check_recognizes_native_generated_images_without_adding_them_to_the_wire()
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => GatewayFixture.Complete(call, [new
        {
            type = "image_generation_call", id = "image_fixture", status = "completed", result = "aW1hZ2U=", output_format = "png"
        }]);
        var agent = new { name = "ImageTest", model = new { id = "openai/test" }, evaluations = new { localEvaluator = new { hasImageContent = true } } };
        using var response = await host.Client.SendAsync(TestAgentHost.Post(Chat, new { agent, messages = ChatMessages }, "alice-key"));
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        Assert.True(EvaluationChecks(Events(wire, out _)).GetProperty("hasImageContent").GetBoolean());
        Assert.DoesNotContain("aW1hZ2U=", wire);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Evaluations_are_not_emitted_for_truncated_ui_replies_or_native_protocols(bool ui, bool completed)
    {
        await using var host = await TestAgentHost.StartAsync();
        var agent = new { name = "Tested", transport = ui ? "v1/chat/completions" : "v1/responses",
            model = new { id = "openai/test" }, evaluations = new { localEvaluator = new { nonEmpty = new { minLength = 1 } } } };
        host.Gateway.Respond = call => completed ? GatewayFixture.Text(call, "Hello there")
            : GatewayFixture.Native(call, limit: true);
        using var response = await host.Client.SendAsync(ui ? TestAgentHost.Post(Chat, new { agent, messages = ChatMessages }, "alice-key")
            : TestAgentHost.Post(Responses, new { agent, input = "Say hi" }, "alice-key"));
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        if (ui)
        {
            var events = Events(wire, out var done);
            Assert.True(done);
            Assert.Equal("Hello there", string.Concat(events.Where(part => EventType(part) == "text-delta").Select(part => part.GetProperty("delta").GetString())));
        }
        else Assert.Contains("Hello there", wire);
        Assert.DoesNotContain("evaluations", wire);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Skill_discovery_approval_pauses_before_listing_on_chat_and_responses(bool ui, bool approve)
    {
        var listings = 0;
        await using var host = await TestAgentHost.StartAsync(azure: true, signingSecret: "test-skill-signing-key",
            mcp: new HostedToolAccess(ListSkills: _ =>
            {
                listings++;
                return Task.FromResult(new SkillDiscoveryCatalog([new("openai/packing", "packing-guide", "Packing directions")]));
            }));
        host.Gateway.Respond = call =>
        {
            var history = call.Body.GetProperty("input").GetRawText();
            if (history.Contains("function_call_output", StringComparison.Ordinal))
            {
                Assert.Contains(approve ? "packing-guide" : "declined", history);
                return GatewayFixture.Text(call, "done");
            }
            Assert.Equal("discover_skills", Assert.Single(call.Body.GetProperty("tools").EnumerateArray()).GetProperty("name").GetString());
            return GatewayFixture.Complete(call, [new { type = "function_call", call_id = "call_discover", name = "discover_skills", arguments = "{}" }]);
        };
        var request = JsonNode.Parse("""
            {"agent":{"name":"Notes","model":{"id":"openai/test"},"tools":[{"type":"skill_discovery","allowed_tools":{"read_only":true}}]}}
            """)!;
        if (ui)
        {
            request["id"] = "discovery-approval";
            request["messages"] = JsonNode.Parse("""[{"id":"u","role":"user","parts":[{"type":"text","text":"Find skills"}]}]""");
        }
        else request["input"] = "Find skills";
        var route = ui ? Chat : Responses;
        var token = TestAgentHost.Token("alice");
        using var first = await host.Client.SendAsync(TestAgentHost.Post(route, request, token));
        var wire = await first.Content.ReadAsStringAsync();
        Assert.True(first.IsSuccessStatusCode, wire);
        Assert.Equal(0, listings);
        if (ui)
        {
            var parts = Events(wire, out _);
            var decision = HostedDecision(Assert.Single(parts, part => EventType(part) == "tool-input-available"),
                Assert.Single(parts, part => EventType(part) == "tool-approval-request"), approve);
            request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(decision) });
        }
        else
        {
            var output = JsonNode.Parse(wire)!["output"]!.AsArray();
            var pending = Assert.Single(output, item => (string?)item?["type"] == "mcp_approval_request")!;
            request["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Find skills" },
                new JsonObject { ["type"] = "mcp_approval_response", ["approval_request_id"] = (string?)pending["id"], ["approve"] = approve });
        }
        using var resumed = await host.Client.SendAsync(TestAgentHost.Post(route, request, token));
        var final = await resumed.Content.ReadAsStringAsync();
        Assert.True(resumed.IsSuccessStatusCode, final);
        Assert.Contains("done", final);
        Assert.Equal(approve ? 1 : 0, listings);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("client", false)]
    [InlineData("server", true)]
    public async Task Skill_discovery_uses_the_configured_executor(string? execution, bool hosted)
    {
        await using var host = await TestAgentHost.StartAsync(azure: true);
        host.Gateway.Respond = call => GatewayFixture.Text(call, "done");
        var request = JsonNode.Parse("""
            {"id":"skill-discovery-agent","agent":{"name":"Notes","model":{"id":"openai/test"},"tools":[{"type":"skill_discovery","model":"openai/search"}]},
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Find a note-taking skill"}]}]}
            """)!;
        if (execution is not null) request["agent"]!["tools"]![0]!["execution"] = execution;
        using var response = await host.Client.SendAsync(TestAgentHost.Post(Chat, request, TestAgentHost.Token("alice")));
        Assert.Contains("done", await response.Content.ReadAsStringAsync());
        var tools = Assert.Single(host.Gateway.Calls).Body.GetProperty("tools").EnumerateArray().ToArray();
        if (hosted)
        {
            var descriptor = Assert.Single(tools);
            Assert.Equal("skill_discovery", descriptor.GetProperty("type").GetString());
            Assert.Equal("openai/search", descriptor.GetProperty("model").GetString());
            Assert.False(descriptor.TryGetProperty("execution", out _));
        }
        else
        {
            Assert.Equal(3, tools.Length);
            Assert.All(tools, tool => Assert.Equal("function", tool.GetProperty("type").GetString()));
            Assert.Contains(tools, tool => tool.GetProperty("name").ValueEquals("discover_skills"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApiChat_relays_provider_MCP_decisions_without_executing_them_locally(bool approved)
    {
        var endpoint = new Uri("https://inventory.example.test/mcp");
        var calls = 0;
        await using var host = await TestAgentHost.StartAsync(azure: true, mcp: new HostedToolAccess(
            (label, url, _, _) => ValueTask.FromResult(label == "inventory" && url == endpoint
                ? new McpEndpointAccess { ToolNames = new HashSet<string> { "lookup" } } : null),
            CreateMcpHandler: _ => new InventoryMcp(() => calls++)));
        var request = JsonNode.Parse("""
            {"id":"mcp-review-chat","agent":{"name":"Inventory","model":{"id":"openai/test"},"tools":[
              {"type":"mcp","execution":"provider","server_label":"inventory","server_url":"https://inventory.example.test/mcp",
               "namespace":true,"disabled":true,"required":true,"require_approval":"always","allowed_tools":{"read_only":true,"tool_names":["lookup"]}}]},
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"look up"}]}]}
            """)!;
        host.Gateway.Respond = call => GatewayFixture.Complete(call,
            [new { type = "mcp_approval_request", id = "mcpr_native", server_label = "inventory", name = "lookup", arguments = "{}" }]);
        using var first = await host.Client.SendAsync(TestAgentHost.Post(Chat, request, TestAgentHost.Token("alice")));
        var events = Events(await first.Content.ReadAsStringAsync(), out _);
        var approval = Assert.Single(events, part => EventType(part) == "tool-approval-request");
        Assert.Equal(0, calls);
        Assert.False(approval.GetProperty("approvalDescriptor").TryGetProperty("output", out _));
        var initialBody = host.Gateway.Calls.Single().Body;
        Assert.DoesNotContain("inventory result", initialBody.GetRawText());
        var mcp = Assert.Single(initialBody.GetProperty("tools").EnumerateArray(), tool => tool.GetProperty("type").ValueEquals("mcp"));
        Assert.Equal("always", mcp.GetProperty("require_approval").GetString());
        Assert.True(mcp.GetProperty("allowed_tools").GetProperty("read_only").GetBoolean());
        Assert.Equal("lookup", Assert.Single(mcp.GetProperty("allowed_tools").GetProperty("tool_names").EnumerateArray()).GetString());
        Assert.False(mcp.TryGetProperty("namespace", out _));
        Assert.False(mcp.TryGetProperty("disabled", out _));
        Assert.False(mcp.TryGetProperty("required", out _));
        var decisionPart = HostedDecision(Assert.Single(events, part => EventType(part) == "tool-input-available"), approval, approved);
        decisionPart["output"] = "client-selected result";
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(decisionPart) });
        host.Gateway.Respond = call => GatewayFixture.Text(call, "done");
        using var wrongUser = await host.Client.SendAsync(TestAgentHost.Post(Chat, request, TestAgentHost.Token("bob")));
        Assert.Contains("Unknown or invalid MCP execution approval", await wrongUser.Content.ReadAsStringAsync());
        Assert.Single(host.Gateway.Calls);
        using var resumed = await host.Client.SendAsync(TestAgentHost.Post(Chat, request, TestAgentHost.Token("alice")));
        Assert.Contains("done", await resumed.Content.ReadAsStringAsync());
        var input = host.Gateway.Calls.Last().Body.GetProperty("input");
        var decision = Assert.Single(input.EnumerateArray(), item => item.GetProperty("type").ValueEquals("mcp_approval_response"));
        Assert.Equal(approved, decision.GetProperty("approve").GetBoolean());
        Assert.Equal("mcpr_native", decision.GetProperty("approval_request_id").GetString());
        Assert.DoesNotContain("client-selected result", input.GetRawText());
        Assert.Equal(0, calls);
        request["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"u2","role":"user","parts":[{"type":"text","text":"Continue"}]}"""));
        using var repeat = await host.Client.SendAsync(TestAgentHost.Post(Chat, request, TestAgentHost.Token("alice")));
        Assert.DoesNotContain("mcp_approval_response", host.Gateway.Calls.Last().Body.GetProperty("input").GetRawText());
    }

    [Fact]
    public async Task Agent_hosted_MCP_preserves_deferred_declarations_and_explicit_provider_search()
    {
        await using var host = await TestAgentHost.StartAsync(azure: true, mcp: new HostedToolAccess(
            (_, _, _, _) => ValueTask.FromResult<McpEndpointAccess?>(new() { AllowUnreviewedResults = true, ToolNames = new HashSet<string> { "lookup" } }),
            CreateMcpHandler: _ => new InventoryMcp(() => throw new InvalidOperationException("Discovery must not execute the tool."))));
        host.Gateway.Respond = call => GatewayFixture.Text(call, "done");
        var request = JsonNode.Parse("""
            {"id":"agent-native-search","agent":{"name":"Inventory","model":{"id":"openai/test",
              "providerMetadata":{"tools":[{"type":"tool_search","execution":"server"}]}},"tools":[
              {"type":"mcp","server_label":"inventory","server_url":"https://inventory.example.test/mcp","defer_loading":true,"allowed_tools":["lookup"]}]},
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"look up"}]}]}
            """)!;
        using var response = await host.Client.SendAsync(TestAgentHost.Post(Chat, request, TestAgentHost.Token("alice")));
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        Assert.Contains("done", wire);
        var tools = Assert.Single(host.Gateway.Calls).Body.GetProperty("tools").EnumerateArray().ToArray();
        var search = Assert.Single(tools, tool => tool.GetProperty("type").ValueEquals("tool_search"));
        Assert.Equal("server", search.GetProperty("execution").GetString());
        var declaration = Assert.Single(tools, tool => tool.GetProperty("type").ValueEquals("function"));
        Assert.StartsWith("mcp_lookup_", declaration.GetProperty("name").GetString());
        Assert.True(declaration.GetProperty("defer_loading").GetBoolean());
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData(null, true, true)]
    [InlineData("always", false, true)]
    [InlineData("never", true, false)]
    public async Task Agent_hosted_MCP_resumes_across_instances_and_obeys_execution_approval(string? policy, bool approved, bool signed)
    {
        var calls = 0;
        var authorized = true;
        Task<TestAgentHost> Start() => TestAgentHost.StartAsync(azure: true, mcp: new HostedToolAccess(
            (_, _, _, _) => ValueTask.FromResult(authorized ? new McpEndpointAccess { AllowUnreviewedResults = true, ToolNames = new HashSet<string> { "lookup", "update" } } : null),
            CreateMcpHandler: _ => new InventoryMcp(() => calls++)), signingSecret: signed ? "local-test-agent-signing-key" : null);
        await using var host = await Start();
        await using var resumeHost = await Start();
        var request = JsonNode.Parse("""
            {"id":"agent-hosted-chat","agent":{"name":"Inventory","model":{"id":"openai/test"},"tools":[
              {"type":"mcp","server_label":"inventory","server_url":"https://inventory.example.test/mcp","defer_loading":false,"allowed_tools":{"read_only":true}}]},
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"look up"}]}]}
            """)!;
        if (policy is not null) request["agent"]!["tools"]![0]!["require_approval"] = policy;
        resumeHost.Gateway.Respond = host.Gateway.Respond = call =>
        {
            if (call.Body.ValueKind != JsonValueKind.Object) return GatewayFixture.Reply("""{"object":"list","data":[]}""");
            if (call.Body.GetProperty("input").EnumerateArray().Any(item => item.TryGetProperty("type", out var type) && type.ValueEquals("function_call_output")))
                return GatewayFixture.Text(call, "done");
            var tool = Assert.Single(call.Body.GetProperty("tools").EnumerateArray(), item => item.GetProperty("name").GetString()!.StartsWith("mcp_", StringComparison.Ordinal));
            Assert.StartsWith("mcp_lookup_", tool.GetProperty("name").GetString());
            return GatewayFixture.Complete(call, [new { type = "function_call", call_id = "call_inventory", name = tool.GetProperty("name").GetString(), arguments = "{}" }]);
        };
        using var first = await host.Client.SendAsync(TestAgentHost.Post(Chat, request, TestAgentHost.Token("alice")));
        var wire = await first.Content.ReadAsStringAsync();
        Assert.True(first.IsSuccessStatusCode, $"{wire}\n{string.Join('\n', host.Gateway.Calls.Select(call => call.Body.GetRawText()))}");
        if (policy == "never")
        {
            Assert.DoesNotContain("tool-approval-request", wire);
            Assert.Contains("done", wire);
            Assert.Equal(1, calls);
            return;
        }
        var events = Events(wire, out _);
        var approval = Assert.Single(events, part => EventType(part) == "tool-approval-request");
        Assert.Equal(signed, approval.TryGetProperty("signature", out var signature) && signature.ValueKind == JsonValueKind.String);
        Assert.Equal(0, calls);
        var decision = HostedDecision(Assert.Single(events, part => EventType(part) == "tool-input-available"), approval, approved);
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(decision) });
        if (signed)
        {
            decision["input"] = JsonNode.Parse("""{"changed":true}""");
            using var changed = await resumeHost.Client.SendAsync(TestAgentHost.Post(Chat, request, TestAgentHost.Token("alice")));
            Assert.Contains("invalid MCP execution approval", await changed.Content.ReadAsStringAsync());
            decision["input"] = new JsonObject();
            decision["approval"]!.AsObject().Remove("signature");
            using var unsigned = await resumeHost.Client.SendAsync(TestAgentHost.Post(Chat, request, TestAgentHost.Token("alice")));
            Assert.Contains("invalid MCP execution approval", await unsigned.Content.ReadAsStringAsync());
            decision["approval"]!["signature"] = signature.GetString();
        }
        if (approved)
        {
            authorized = false;
            using var denied = await resumeHost.Client.SendAsync(TestAgentHost.Post(Chat, request, TestAgentHost.Token("alice")));
            Assert.DoesNotContain("inventory result", await denied.Content.ReadAsStringAsync());
            authorized = true;
        }
        Assert.Equal(0, calls);
        using var resumed = await resumeHost.Client.SendAsync(TestAgentHost.Post(Chat, request, TestAgentHost.Token("alice")));
        var completed = await resumed.Content.ReadAsStringAsync();
        Assert.Contains("done", completed);
        Assert.Contains(approved ? "inventory result" : "declined to run", resumeHost.Gateway.Calls.Last().Body.GetProperty("input").GetRawText());
        var frames = Events(completed, out _);
        var receipt = JsonNode.Parse(Assert.Single(frames, part => EventType(part) == "tool-input-available").GetRawText())!;
        receipt["type"] = "dynamic-tool";
        receipt["state"] = "output-available";
        receipt["output"] = JsonNode.Parse(Assert.Single(frames, part => EventType(part) == "tool-output-available").GetProperty("output").GetRawText());
        decision.Parent!.AsArray().Add(receipt);
        request["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"u2","role":"user","parts":[{"type":"text","text":"Continue"}]}"""));
        using var next = await host.Client.SendAsync(TestAgentHost.Post(Chat, request, TestAgentHost.Token("alice")));
        Assert.Contains("done", await next.Content.ReadAsStringAsync());
        Assert.Equal(approved ? 1 : 0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Turning_off_local_resources_keeps_signed_agent_history_but_cannot_resume_a_pending_read(bool hosted)
    {
        var reads = 0;
        await using var host = await TestAgentHost.StartAsync(azure: true, mcp: new HostedToolAccess(
            (_, _, _, _) => ValueTask.FromResult<McpEndpointAccess?>(new() { AllowResources = true, ToolNames = new HashSet<string> { "lookup" } }),
            CreateMcpHandler: _ => new InventoryMcp(() => { }, resourceRead: () => reads++)));
        host.Gateway.Respond = call => call.Body.ValueKind != JsonValueKind.Object ? GatewayFixture.Reply("""{"object":"list","data":[]}""") :
            call.Body.GetProperty("input").GetRawText().Contains("Agent resource body", StringComparison.Ordinal)
            ? GatewayFixture.Text(call, "done") : GatewayFixture.Complete(call, [new { type = "function_call", call_id = "call_read",
                name = "read_resource", arguments = """{"server_label":"inventory","uri":"fixture://inventory"}""" }]);
        var request = JsonNode.Parse("""
            {"id":"resource-policy","agent":{"name":"Inventory","model":{"id":"openai/test"},"tools":[
              {"type":"mcp","server_label":"inventory","server_url":"https://inventory.example.test/mcp"},
              {"type":"resource_search"}, {"type":"resource_read"}]},
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Read inventory"}]}]}
            """)!;
        var tools = request["agent"]!["tools"]!.AsArray();
        var descriptor = tools[^1]!;
        var hostedDescriptor = JsonNode.Parse("""{"type":"resource_read","execution":"server"}""")!;
        Task<HttpResponseMessage> Post() => host.Client.SendAsync(TestAgentHost.Post(Chat, request, TestAgentHost.Token("alice")));
        using var first = await Post();
        var wire = await first.Content.ReadAsStringAsync();
        Assert.True(first.IsSuccessStatusCode, wire);
        var events = Events(wire, out _);
        var decision = HostedDecision(Assert.Single(events, part => EventType(part) == "tool-input-available"),
            Assert.Single(events, part => EventType(part) == "tool-approval-request"), true);
        var messages = request["messages"]!.AsArray();
        messages.Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(decision) });
        tools.Remove(descriptor);
        if (hosted) tools.Add(hostedDescriptor);
        using var blocked = await Post();
        Assert.Contains("invalid MCP execution approval", await blocked.Content.ReadAsStringAsync());
        Assert.Equal(0, reads);

        if (hosted) tools.Remove(hostedDescriptor);
        tools.Add(descriptor);
        using var approved = await Post();
        var completed = await approved.Content.ReadAsStringAsync();
        Assert.Contains("done", completed);
        var frames = Events(completed, out _);
        var receipt = JsonNode.Parse(Assert.Single(frames, part => EventType(part) == "tool-input-available").GetRawText())!;
        receipt["type"] = "dynamic-tool";
        receipt["state"] = "output-available";
        receipt["output"] = JsonNode.Parse(Assert.Single(frames, part => EventType(part) == "tool-output-available").GetProperty("output").GetRawText());
        decision.Parent!.AsArray().Add(receipt);
        messages.Add(JsonNode.Parse("""{"id":"u2","role":"user","parts":[{"type":"text","text":"Continue"}]}"""));
        tools.Remove(descriptor);
        if (hosted) tools.Add(hostedDescriptor);
        using var replayed = await Post();
        Assert.Contains("done", await replayed.Content.ReadAsStringAsync());
        var replay = host.Gateway.Calls.Last().Body;
        Assert.Contains("Agent resource body", replay.GetProperty("input").GetRawText());
        Assert.DoesNotContain("read_resource", replay.GetProperty("tools").GetRawText());
        Assert.Equal(1, reads);
    }

    private static JsonObject HostedDecision(JsonElement call, JsonElement approval, bool approved)
    {
        var part = JsonNode.Parse(call.GetRawText())!.AsObject();
        part["type"] = "dynamic-tool";
        part["state"] = "approval-responded";
        part["approval"] = new JsonObject { ["id"] = approval.GetProperty("approvalId").GetString(), ["approved"] = approved,
            ["signature"] = approval.TryGetProperty("signature", out var signature) ? signature.GetString() : null };
        return part;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Agent_owned_Wait_runs_a_slow_tool_across_provider_rounds(bool messages)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = 0;
        await using var host = await TestAgentHost.StartAsync(azure: true, mcp: new HostedToolAccess(
            (_, _, _, _) => ValueTask.FromResult<McpEndpointAccess?>(new() { AllowUnreviewedResults = true, ToolNames = new HashSet<string> { "lookup" } }),
            CreateMcpHandler: _ => new InventoryMcp(() => { Interlocked.Increment(ref executions); started.TrySetResult(); }, ct => release.Task.WaitAsync(ct))));
        var request = JsonNode.Parse("""
            {"id":"async-agent","agent":{"name":"Inventory","model":{"id":"openai/gpt-6-astra"},"tools":[
             {"type":"wait","execution":"client","max_wait_seconds":2},
             {"type":"mcp","execution":"client","async":true,"server_label":"inventory","server_url":"https://inventory.example.test/mcp","require_approval":"never"}]},
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Check inventory."}]}]}
            """)!.AsObject();
        if (messages)
        {
            request["agent"]!["transport"] = "v1/messages";
            request["agent"]!["model"]!["id"] = "anthropic/claude-opus-5-5";
        }
        var round = 0;
        host.Gateway.RespondAsync = async (call, ct) =>
        {
            if (call.Body.ValueKind != JsonValueKind.Object) return GatewayFixture.Reply("""{"object":"list","data":[]}""");
            Assert.Contains("Use the inventory reference.", call.Body.GetRawText());
            Assert.Contains("modelContextProtocolServer", call.Body.GetRawText());
            var tools = call.Body.GetProperty("tools").EnumerateArray().ToArray();
            var lookup = Assert.Single(tools, tool => tool.GetProperty("name").ValueEquals(HostedToolTurn.McpFunctionName("", "inventory", "lookup")));
            var name = lookup.GetProperty("name").GetString()!;
            var waitName = messages ? "wait" : "wait_for_tasks";
            var wait = Assert.Single(tools, tool => tool.GetProperty("name").ValueEquals(waitName));
            var history = call.Body.GetProperty(messages ? "messages" : "input");
            if (messages)
            {
                Assert.Equal("wait_20261101", wait.GetProperty("type").GetString());
                Assert.Equal("2026-10-21", call.Headers["anthropic-version"]);
                Assert.False(lookup.TryGetProperty("async", out _));
            }
            else
            {
                Assert.True(lookup.GetProperty("async").GetBoolean());
                Assert.Contains("task_handle", lookup.GetProperty("parameters").GetRawText());
                Assert.False(wait.TryGetProperty("async", out _));
                Assert.False(call.Body.GetProperty("store").GetBoolean());
            }
            switch (++round)
            {
                case 1:
                    return messages ? GatewayFixture.Native(call, tool: name, id: "toolu_find", arguments: "{}", includeReplay: true)
                        : GatewayFixture.Complete(call, [new { type = "function_call", call_id = "call_find", name, arguments = "{\"task_handle\":\"inventory_1\"}", @async = true }]);
                case 2:
                    await started.Task.WaitAsync(ct);
                    Assert.False(release.Task.IsCompleted);
                    Assert.DoesNotContain("inventory result", history.GetRawText());
                    if (messages)
                    {
                        Assert.Contains("private-signature", history.GetRawText());
                        Assert.Equal("running", history.EnumerateArray().Last().GetProperty("content")[0].GetProperty("status").GetString());
                    }
                    release.TrySetResult();
                    return messages ? GatewayFixture.Native(call, tool: waitName, id: "toolu_wait", arguments: "{\"timeout_seconds\":2}")
                        : GatewayFixture.Complete(call, [new { type = "function_call", call_id = "call_wait", name = waitName, arguments = "{\"task_handles\":[\"inventory_1\"]}" }]);
                default:
                    Assert.Contains("inventory result", history.GetRawText());
                    if (messages)
                        Assert.Equal(new[] { "toolu_wait", "toolu_find" }, history.EnumerateArray().Last().GetProperty("content").EnumerateArray()
                            .Select(block => block.GetProperty("tool_use_id").GetString()));
                    else
                        Assert.Equal(new[] { "call_find", "call_wait" }, history.EnumerateArray().Where(item => item.GetProperty("type").ValueEquals("function_call_output"))
                            .Select(item => item.GetProperty("call_id").GetString()));
                    return messages ? GatewayFixture.Native(call, text: "Inventory checked.") : GatewayFixture.Text(call, "Inventory checked.");
            }
        };
        using var submitted = TestAgentHost.Post(Chat, request, TestAgentHost.Token("alice"));
        submitted.Headers.Add(McpContextBlock.RequestHeader, "1");
        using var response = await host.Client.SendAsync(submitted, deadline.Token);
        var body = await response.Content.ReadAsStringAsync(deadline.Token);
        var events = Events(body, out _).ToArray();
        var snapshot = Assert.Single(events, part => EventType(part) == McpContextBlock.UiPartType);
        Assert.True(snapshot.GetProperty("transient").GetBoolean());
        var data = snapshot.GetProperty("data");
        Assert.Equal("agent", data.GetProperty("location").GetString());
        Assert.Equal("Use the inventory reference.", Assert.Single(data.GetProperty("blocks").EnumerateArray()).GetProperty("instructions").GetString());
        var text = string.Concat(events.Where(part => EventType(part) == "text-delta").Select(part => part.GetProperty("delta").GetString()));
        Assert.True(text == "Inventory checked.", $"Round {round}: {body}");
        Assert.Equal(3, round);
        Assert.Equal(1, executions);
    }

    private sealed class InventoryMcp(Action invoke, Func<CancellationToken, Task>? wait = null, Action? resourceRead = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is null) return new(HttpStatusCode.NoContent);
            using var doc = JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            if (!doc.RootElement.TryGetProperty("id", out var id)) return new(HttpStatusCode.Accepted);
            var method = doc.RootElement.GetProperty("method").GetString();
            if (method == "server/discover") return GatewayFixture.Reply($$$"""{"jsonrpc":"2.0","id":{{{id.GetRawText()}}},"error":{"code":-32601,"message":"Unknown method"}}""");
            var result = method switch
            {
                "initialize" when resourceRead is not null => """{"protocolVersion":"2025-06-18","capabilities":{"tools":{},"resources":{}},"serverInfo":{"name":"inventory","version":"1"}}""",
                "initialize" => """{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"inventory","version":"1"},"instructions":"Use the inventory reference."}""",
                "tools/list" => """{"tools":[{"name":"lookup","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}},{"name":"update","inputSchema":{"type":"object"}}]}""",
                "tools/call" => """{"content":[{"type":"text","text":"inventory result"}]}""",
                "resources/read" when resourceRead is not null => """{"contents":[{"uri":"fixture://inventory","text":"Agent resource body"}]}""",
                _ => throw new InvalidOperationException("Unexpected MCP method.")
            };
            if (method == "resources/read") resourceRead!.Invoke();
            if (method == "tools/call")
            {
                invoke();
                if (wait is not null) await wait(cancellationToken);
            }
            return GatewayFixture.Reply($$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{result}}}""");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Browser_owned_Wait_preserves_signed_native_history_through_Agent_Chat(bool messages)
    {
        await using var host = await TestAgentHost.StartAsync();
        const string id = "call_browser_lookup";
        var model = messages ? "anthropic/claude-opus-5-5" : "openai/gpt-6-astra";
        var args = messages ? "{}" : "{\"task_handle\":\"browser_1\"}";
        var request = JsonNode.Parse("""
            {"id":"browser-async","clientAsync":true,"agent":{"name":"Browser Lookup","model":{"id":"fixture"}},
             "tools":[{"name":"lookup","async":true,"inputSchema":{"type":"object","properties":{}}},
                      {"name":"wait_for_tasks","inputSchema":{"type":"object","properties":{}}}],
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Look it up."}]}]}
            """)!.AsObject();
        HttpRequestMessage Post()
        {
            var post = TestAgentHost.Post(Chat, request);
            post.Headers.Add(messages ? "x-anthropic-key" : "x-openai-key", "fixture-key");
            return post;
        }
        request["agent"]!["model"]!["id"] = model;
        if (messages)
        {
            request["agent"]!["transport"] = "v1/messages";
            request["tools"]![1]!["name"] = "wait";
        }
        host.Gateway.Respond = call => call.Body.ValueKind != JsonValueKind.Object ? GatewayFixture.Reply("""{"object":"list","data":[]}""")
            : messages ? GatewayFixture.Native(call, tool: "lookup", id: id, arguments: args, includeReplay: true)
            : GatewayFixture.Complete(call, [new { type = "function_call", call_id = id, name = "lookup", arguments = args, @async = true }]);
        using var first = await host.Client.SendAsync(Post());
        var firstBody = await first.Content.ReadAsStringAsync();
        Assert.True(first.IsSuccessStatusCode, firstBody);
        var events = Events(firstBody, out _);
        var input = Assert.Single(events, part => EventType(part) == "tool-input-available");
        var approval = Assert.Single(events, part => EventType(part) == "tool-approval-request");
        var capture = Assert.Single(events, part => EventType(part) == "message-metadata").GetProperty("messageMetadata").GetProperty("streaikNativeAsyncTurn");
        var part = HostedDecision(input, approval, approved: true);
        var items = JsonNode.Parse(capture.GetProperty("items").GetRawText())!.AsArray();
        JsonArray replay = messages ? new JsonArray(
            new JsonObject { ["role"] = "assistant", ["content"] = items },
            new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject
                { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = "Still running.", ["status"] = "running" }) }) : items;
        request["messages"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(part),
            ["metadata"] = new JsonObject { ["streaikNativeAsyncReplay"] = new JsonObject
                { ["model"] = model, ["dialect"] = messages ? "messages" : "responses", ["items"] = replay } }
        });
        host.Gateway.Respond = call => call.Body.ValueKind != JsonValueKind.Object ? GatewayFixture.Reply("""{"object":"list","data":[]}""")
            : messages ? GatewayFixture.Native(call, text: "Browser tool pending.") : GatewayFixture.Text(call, "Browser tool pending.");
        var signature = part["approval"]!["signature"]!.GetValue<string>();
        part["approval"]!["signature"] = "invalid";
        using var rejected = await host.Client.SendAsync(Post());
        Assert.False(rejected.IsSuccessStatusCode);
        Assert.Single(host.Gateway.Calls, call => call.Body.ValueKind == JsonValueKind.Object);
        part["approval"]!["signature"] = signature;
        using var second = await host.Client.SendAsync(Post());
        var secondBody = await second.Content.ReadAsStringAsync();
        Assert.True(secondBody.Contains("Browser tool pending.", StringComparison.Ordinal), secondBody);
        var history = host.Gateway.Calls.Last().Body.GetProperty(messages ? "messages" : "input").GetRawText();
        Assert.Contains(id, history);
        Assert.Contains(messages ? "\"status\":\"running\"" : "\"async\":true", history);
        Assert.DoesNotContain("function_call_output", history);
    }

    [Theory]
    [InlineData("v1/responses", true, false)]
    [InlineData("v1/responses", false, false)]
    [InlineData("v1/messages", true, false)]
    [InlineData("v1/messages", false, false)]
    [InlineData("v1/chat/completions", true, false)]
    [InlineData("v1/chat/completions", false, false)]
    [InlineData("v1/chat/completions", true, true)]
    public async Task Browser_calls_get_a_signed_approval_and_only_reviewed_output_is_forwarded(string transport, bool approved, bool mistralReference)
    {
        await using var host = await TestAgentHost.StartAsync();
        var request = JsonNode.Parse($$$"""
            {"agent":{"name":"Browser","transport":"{{{transport}}}","model":{"id":"openai/test"},
              "evaluations":{"localEvaluator":{"toolCallsPresent":true,"toolCalledCheck":{"toolNames":["BROWSER_LOOKUP","missing"],"mode":"Any"} } } },
             "id":"test-browser","tools":[{"name":"browser_lookup","inputSchema":{"type":"object"}}],
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"look up"}]}]}
            """)!;
        if (mistralReference)
        {
            request.AsObject().Remove("agent");
            request["model"] = "MistralAgent";
        }
        var native = transport != "v1/responses";
        var rounds = 0;
        host.Gateway.Respond = call => ++rounds == 1
            ? native ? GatewayFixture.Native(call, tool: "browser_lookup", id: "call_browser", arguments: "{\"query\":\"q\"}")
                : GatewayFixture.Complete(call, [new { type = "function_call", call_id = "call_browser", name = "browser_lookup", arguments = "{\"query\":\"q\"}" }])
            : native ? GatewayFixture.Native(call, "tool done.") : GatewayFixture.Text(call, "tool done.");
        using var first = await host.Client.SendAsync(TestAgentHost.Post(Chat, request, "alice-key"));
        var wire = await first.Content.ReadAsStringAsync();
        Assert.True(first.IsSuccessStatusCode, wire);
        var events = Events(wire, out _);
        Assert.DoesNotContain("evaluations", wire);
        var call = Assert.Single(events, part => EventType(part) == "tool-input-available");
        var approval = Assert.Single(events, part => EventType(part) == "tool-approval-request");
        Assert.False(call.GetProperty("providerExecuted").GetBoolean());
        Assert.Equal("call_browser", approval.GetProperty("toolCallId").GetString());
        var invocation = new JsonObject { ["type"] = "dynamic-tool", ["toolCallId"] = "call_browser", ["toolName"] = "browser_lookup",
            ["state"] = approved ? "output-available" : "approval-responded", ["providerExecuted"] = false,
            ["input"] = JsonNode.Parse(call.GetProperty("input").GetRawText()), ["output"] = "private",
            ["approval"] = new JsonObject { ["id"] = approval.GetProperty("approvalId").GetString(),
                ["signature"] = approval.GetProperty("signature").GetString(), ["approved"] = approved } };
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(invocation) });
        using var resumed = await host.Client.SendAsync(TestAgentHost.Post(Chat, request, "alice-key"));
        var final = await resumed.Content.ReadAsStringAsync();
        Assert.Contains("done", final);
        if (!mistralReference)
        {
            var checks = EvaluationChecks(Events(final, out _));
            Assert.True(checks.GetProperty("toolCallsPresent").GetBoolean());
            Assert.True(checks.GetProperty("toolCalledCheck").GetBoolean());
        }
        var upstream = host.Gateway.Calls.ToArray();
        Assert.All(upstream, upstreamCall => Assert.Equal($"/base/{transport}", upstreamCall.Endpoint.AbsolutePath));
        if (mistralReference)
        {
            Assert.All(upstream, upstreamCall =>
            {
                var body = upstreamCall.Body;
                Assert.Equal("mistral/mistral-medium-3-5", body.GetProperty("model").GetString());
                Assert.Equal("high", body.GetProperty("reasoning_effort").GetString());
                var tools = body.GetProperty("tools").EnumerateArray().ToArray();
                Assert.Equal(2, tools.Length);
                var function = Assert.Single(tools, tool => tool.GetProperty("type").ValueEquals("function"));
                Assert.Equal("browser_lookup", function.GetProperty("function").GetProperty("name").GetString());
                Assert.Single(tools, tool => tool.GetProperty("type").ValueEquals("image_generation"));
            });
        }
        var resent = upstream[1].Body;
        var forwarded = transport switch
        {
            "v1/responses" => resent.GetProperty("input").EnumerateArray()
                .Single(item => item.TryGetProperty("type", out var type) && type.ValueEquals("function_call_output")).GetProperty("output"),
            "v1/messages" => resent.GetProperty("messages").EnumerateArray().Last().GetProperty("content")[0].GetProperty("content"),
            _ => resent.GetProperty("messages").EnumerateArray()
                .Single(item => item.GetProperty("role").ValueEquals("tool")).GetProperty("content")
        };
        Assert.Equal(approved ? "private" : "The user declined to run this tool.", forwarded.GetString());
        invocation["input"]!["query"] = "tampered";
        using var invalid = await host.Client.SendAsync(TestAgentHost.Post(Chat, request, "alice-key"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(2, host.Gateway.Calls.Count);
    }

    [Theory]
    [InlineData("v1/messages")]
    [InlineData("v1/chat/completions")]
    public async Task Parallel_browser_results_replay_as_one_assistant_turn(string transport)
    {
        await using var host = await TestAgentHost.StartAsync(signingSecret: null);
        host.Gateway.Respond = call => GatewayFixture.Native(call, "tool done.");
        var body = JsonNode.Parse($$$"""
            {"agent":{"name":"Browser","transport":"{{{transport}}}","model":{"id":"openai/test"}},"id":"parallel-browser",
             "tools":[{"name":"browser_lookup","inputSchema":{"type":"object"}}],
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Look up both items."}]},
                         {"id":"a","role":"assistant","parts":[
                          {"type":"dynamic-tool","toolName":"browser_lookup","toolCallId":"call_one","state":"output-available","input":{},"output":"One","approval":{"id":"one","approved":true}},
                          {"type":"dynamic-tool","toolName":"browser_lookup","toolCallId":"call_two","state":"output-available","input":{},"output":"Two","approval":{"id":"two","approved":true}}]}]}
            """)!;
        using var request = TestAgentHost.Post(Chat, body, "alice-key");
        using var response = await host.Client.SendAsync(request);
        Assert.Contains("done.", await response.Content.ReadAsStringAsync());
        var calls = Assert.Single(host.Gateway.Calls).Body.GetProperty("messages").EnumerateArray().ToArray();
        var assistant = Assert.Single(calls, message => message.GetProperty("role").ValueEquals("assistant"));
        var messages = transport == "v1/messages";
        var toolCalls = assistant.GetProperty(messages ? "content" : "tool_calls").EnumerateArray();
        Assert.Equal(new[] { "call_one", "call_two" }, toolCalls.Select(call => call.GetProperty("id").GetString()));
        var results = messages ? calls[^1].GetProperty("content").EnumerateArray().ToArray()
            : calls.Where(message => message.GetProperty("role").ValueEquals("tool")).ToArray();
        Assert.Equal(new[] { "call_one", "call_two" }, results.Select(result => result.GetProperty(messages ? "tool_use_id" : "tool_call_id").GetString()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Responses_preserves_native_approval_items(bool stream)
    {
        await using var host = await TestAgentHost.StartAsync(azure: true);
        host.Gateway.Respond = call => GatewayFixture.Complete(call,
            [new { type = "mcp_approval_request", id = "mcpr_real", server_label = "inventory", name = "lookup", arguments = "{}" }]);
        using var response = await host.Client.SendAsync(TestAgentHost.Post(Responses, new { model = "GreetingAgent", input = "Find it", stream }, TestAgentHost.Token("alice")));
        var wire = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("mcpr_real", wire);
        if (stream) Assert.Contains("response.output_item.done", wire);
        var decision = new { model = "GreetingAgent", input = new object[]
        {
            new { role = "user", content = "Find it" },
            new { type = "mcp_approval_response", approval_request_id = "mcpr_real", approve = false }
        }};
        host.Gateway.Respond = call => GatewayFixture.Text(call, "not executed");
        using var wrongUser = await host.Client.SendAsync(TestAgentHost.Post(Responses, decision, TestAgentHost.Token("bob")));
        Assert.Equal(HttpStatusCode.BadRequest, wrongUser.StatusCode);
        using var resumed = await host.Client.SendAsync(TestAgentHost.Post(Responses, decision, TestAgentHost.Token("alice")));
        Assert.Contains("not executed", await resumed.Content.ReadAsStringAsync());
        Assert.Contains("mcp_approval_response", host.Gateway.Calls.Last().Body.GetRawText());
        using var repeated = await host.Client.SendAsync(TestAgentHost.Post(Responses, decision, TestAgentHost.Token("alice")));
        Assert.Equal(HttpStatusCode.BadRequest, repeated.StatusCode);
        Assert.Equal(2, host.Gateway.Calls.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Both_agent_routes_use_the_same_gateway_with_the_right_credentials(bool azure)
    {
        await using var host = await TestAgentHost.StartAsync(azure);
        var credential = azure ? TestAgentHost.Token("alice") : "alice-key";
        using var chatRequest = TestAgentHost.Post(Chat, ChatBody, credential);
        using var responseRequest = TestAgentHost.Post(Responses, ResponseBody, credential);
        foreach (var request in new[] { chatRequest, responseRequest })
        {
            request.Headers.Add("x-anthropic-key", "unrelated-key");
            request.Headers.Add("Cookie", "private=1");
            if (azure) request.Headers.Add("x-openai-key", "caller-key-not-allowed");
        }

        using var chat = await host.Client.SendAsync(chatRequest);
        Assert.Equal(HttpStatusCode.OK, chat.StatusCode);
        Assert.Equal("text/event-stream", chat.Content.Headers.ContentType?.MediaType);
        Assert.Equal("v1", Assert.Single(chat.Headers.GetValues("x-vercel-ai-ui-message-stream")));
        var events = Events(await chat.Content.ReadAsStringAsync(), out var done);
        Assert.True(done);
        Assert.Equal(new[] { "start", "start-step", "text-start", "text-delta", "text-delta", "text-end", "finish-step", "finish" }, events.Select(EventType));
        var textId = events[2].GetProperty("id").GetString();
        Assert.All(events.Skip(3).Take(3), part => Assert.Equal(textId, part.GetProperty("id").GetString()));
        Assert.Equal("Hello there", string.Concat(events.Where(e => EventType(e) == "text-delta").Select(e => e.GetProperty("delta").GetString())));

        using var responses = await host.Client.SendAsync(responseRequest);
        Assert.Equal(HttpStatusCode.OK, responses.StatusCode);
        using var json = JsonDocument.Parse(await responses.Content.ReadAsStringAsync());
        var result = json.RootElement;
        Assert.Equal("response", result.GetProperty("object").GetString());
        Assert.Equal("GreetingAgent", result.GetProperty("model").GetString());
        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.Equal("Hello there", OutputText(result));
        Assert.Equal(7, result.GetProperty("usage").GetProperty("total_tokens").GetInt32());

        Assert.Equal(2, host.Gateway.Calls.Count);
        Assert.All(host.Gateway.Calls, call =>
        {
            Assert.Equal("https://gateway.example.test/base/v1/responses", call.Endpoint.AbsoluteUri);
            Assert.False(call.Headers.ContainsKey("Cookie"));
            Assert.False(call.Headers.ContainsKey("x-anthropic-key"));
            Assert.Equal("openai/test", call.Body.GetProperty("model").GetString());
            Assert.False(call.Body.GetProperty("store").GetBoolean());
            Assert.Equal("Reply with a greeting.", call.Body.GetProperty("instructions").GetString());
            Assert.Equal("Say hi", call.Body.GetProperty("input")[0].GetProperty("content")[0].GetProperty("text").GetString());
            if (azure)
            {
                Assert.Equal("Bearer downstream-alice", call.Headers["Authorization"]);
                Assert.False(call.Headers.ContainsKey("x-openai-key"));
            }
            else
            {
                Assert.Equal("alice-key", call.Headers["x-openai-key"]);
                Assert.False(call.Headers.ContainsKey("Authorization"));
            }
        });
    }

    [Theory]
    [InlineData("v1/responses")]
    [InlineData("responses")]
    public async Task Inline_transport_streams_ordered_responses_events_and_maps_history(string transport)
    {
        await using var host = await TestAgentHost.StartAsync();
        using var request = TestAgentHost.Post(Responses, new
        {
            agent = new { name = "Inline", model = new { id = "openai/test" }, instructions = "Agent instructions", transport },
            input = new[] { new { role = "user", content = "Q1" }, new { role = "assistant", content = "A1" }, new { role = "user", content = "Q2" } },
            instructions = "Turn instructions",
            stream = true,
            max_output_tokens = 50
        }, "ignored-byok");
        request.Headers.Add("x-openai-key", "explicit-key");
        using var result = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal("text/event-stream", result.Content.Headers.ContentType?.MediaType);
        var events = Events(await result.Content.ReadAsStringAsync(), out var done);
        Assert.True(done);
        Assert.Equal(new[] { "response.created", "response.output_item.added", "response.content_part.added", "response.output_text.delta",
            "response.output_text.delta", "response.output_text.done", "response.content_part.done", "response.output_item.done", "response.completed" },
            events.Select(EventType));
        Assert.Equal(Enumerable.Range(0, events.Length), events.Select(e => e.GetProperty("sequence_number").GetInt32()));
        var completed = events[^1].GetProperty("response");
        Assert.Equal(events[0].GetProperty("response").GetProperty("id").GetString(), completed.GetProperty("id").GetString());
        Assert.Equal("Inline", completed.GetProperty("model").GetString());
        Assert.Equal("Hello there", OutputText(completed));
        Assert.Equal(7, completed.GetProperty("usage").GetProperty("total_tokens").GetInt32());
        var call = Assert.Single(host.Gateway.Calls);
        Assert.Equal("/base/v1/responses", call.Endpoint.AbsolutePath);
        Assert.Equal("explicit-key", call.Headers["x-openai-key"]);
        Assert.Equal("Agent instructions", call.Body.GetProperty("instructions").GetString());
        Assert.Equal(50, call.Body.GetProperty("max_output_tokens").GetInt32());
        var history = call.Body.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal(new[] { "system", "user", "assistant", "user" }, history.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal("output_text", history[2].GetProperty("content")[0].GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("messages")]
    [InlineData("https://example.test/v1/chat/completions")]
    [InlineData("v1/messages?stream=true")]
    [InlineData("")]
    public async Task Unsupported_transports_are_rejected_before_streaming_or_inference(string transport)
    {
        await using var host = await TestAgentHost.StartAsync();
        using var request = TestAgentHost.Post(Responses, new
        {
            agent = new { name = "Inline", model = new { id = "openai/test" }, transport }, input = "Hi", stream = true
        }, "fake-key");
        using var result = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("unsupported_transport", await ErrorCodeAsync(result));
        Assert.Empty(host.Gateway.Calls);
    }

    [Theory]
    [InlineData("/v1/responses", "{\"model\":\"GreetingAgent\",\"input\":\"Hi\",\"workflow_type\":\"unknown\"}", HttpStatusCode.BadRequest)]
    [InlineData("/v1/responses", "{\"model\":\"GreetingAgent\",\"input\":\"Hi\",\"previous_response_id\":\"resp_1\"}", HttpStatusCode.BadRequest)]
    [InlineData("/v1/responses", "{\"model\":\"MissingAgent\",\"input\":\"Hi\"}", HttpStatusCode.NotFound)]
    [InlineData("/v1/responses", "{\"model\":\"GreetingAgent\",\"input\":\"Hi\",\"agent\":{}}", HttpStatusCode.BadRequest)]
    [InlineData("/v1/responses", """{"model":"GreetingAgent","input":"Hi","workflowMetadata":null}""", HttpStatusCode.BadRequest)]
    [InlineData("/api/chat", """{"model":"GreetingAgent","messages":[{"role":"user","parts":[{"type":"text","text":"Hi"}]}],"workflowMetadata":{},"workflow_metadata":{}}""", HttpStatusCode.BadRequest)]
    [InlineData("/v1/responses", """{"agent":{"name":"Inline","model":{"id":"router/test","type":"decision"}},"input":"Hi"}""", HttpStatusCode.BadRequest)]
    [InlineData("/api/chat", "{\"agents\":[{},{}],\"messages\":[]}", HttpStatusCode.BadRequest)]
    public async Task Unsupported_routing_shapes_are_not_silently_ignored(string path, string json, HttpStatusCode status)
    {
        await using var host = await TestAgentHost.StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(status, response.StatusCode);
        Assert.Empty(host.Gateway.Calls);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    public async Task Azure_routes_require_a_valid_delegated_token(string path)
    {
        await using var host = await TestAgentHost.StartAsync(azure: true);
        var body = path == Chat ? ChatBody : ResponseBody;
        foreach (var (token, status) in new[] { ((string?)null, HttpStatusCode.Unauthorized), ("invalid", HttpStatusCode.Unauthorized),
            (TestAgentHost.Token("alice", "other_scope"), HttpStatusCode.Forbidden) })
        {
            using var request = TestAgentHost.Post(path, body, token);
            using var response = await host.Client.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
        }
        Assert.Empty(host.Gateway.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_calls_do_not_reuse_another_callers_credentials(bool azure)
    {
        await using var host = await TestAgentHost.StartAsync(azure);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            using var request = TestAgentHost.Post(Responses, new { model = "GreetingAgent", input = $"user{i}" },
                azure ? TestAgentHost.Token($"user{i}") : $"key{i}");
            using var response = await host.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }));
        Assert.Equal(8, host.Gateway.Calls.Count);
        foreach (var call in host.Gateway.Calls)
        {
            var user = call.Body.GetProperty("input")[0].GetProperty("content")[0].GetProperty("text").GetString()!;
            Assert.Equal(azure ? $"Bearer downstream-{user}" : $"key{user[4..]}", call.Headers[azure ? "Authorization" : "x-openai-key"]);
        }
    }

    [Fact]
    public async Task Header_host_requires_a_matching_provider_key()
    {
        await using var host = await TestAgentHost.StartAsync();
        using var request = TestAgentHost.Post(Responses, ResponseBody);
        request.Headers.Add("x-anthropic-key", "unrelated");
        using var result = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
        Assert.Equal("gateway_authentication", await ErrorCodeAsync(result));
        Assert.Empty(host.Gateway.Calls);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    public async Task A_truncated_upstream_stream_reports_failure_not_success(string path)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = _ => GatewayFixture.Reply(GatewayFixture.FirstDelta + "data: [DONE]\n\n", stream: true);
        using var request = TestAgentHost.Post(path, path == Chat ? ChatBody : new { model = "GreetingAgent", input = "Say hi", stream = true }, "fake-key");
        using var response = await host.Client.SendAsync(request);
        var events = Events(await response.Content.ReadAsStringAsync(), out var done);
        Assert.True(done);
        Assert.Equal(path == Chat ? "error" : "response.failed", EventType(events[^1]));
        Assert.DoesNotContain(events, e => EventType(e) is "finish" or "response.completed");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "upstream_error")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limit_exceeded")]
    public async Task Gateway_HTTP_diagnostic_preserves_status_and_redacts_credentials(HttpStatusCode status, string code)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = _ => GatewayFixture.Reply("""{"error":{"message":"Invalid provider options for private-fixture-key"}}""", status: status);
        using var request = TestAgentHost.Post(Chat, ChatBody, "private-fixture-key");
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(status, response.StatusCode);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.Contains("Invalid provider options for [redacted]", wire);
        Assert.DoesNotContain("private-fixture-key", wire);
        Assert.Equal(code, await ErrorCodeAsync(response));
    }

    [Theory]
    [InlineData("[1,2,3]")]
    [InlineData("{malformed")]
    [InlineData("{\"error\":{\"message\":\"stack trace: private upstream detail\"}}")]
    public async Task Unsafe_gateway_HTTP_errors_fall_back_without_replacing_status(string body)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = _ => GatewayFixture.Reply(body, status: HttpStatusCode.BadRequest);
        using var request = TestAgentHost.Post(Chat, ChatBody, "fake-key");
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("The gateway rejected the agent request.", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, true)]
    public async Task Gateway_stream_diagnostic_reaches_the_client_before_or_after_text(string route, bool partial)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = _ => GatewayFixture.Reply((partial ? GatewayFixture.FirstDelta : "")
            + "data: {\"type\":\"error\",\"code\":\"upstream_error\",\"message\":\"Invalid thinking configuration for private-fixture-key\"}\n\n", stream: true);
        using var request = TestAgentHost.Post(route, route == Chat ? ChatBody : new { model = "GreetingAgent", input = "Say hi", stream = true }, "private-fixture-key");
        using var response = await host.Client.SendAsync(request);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.Contains("Invalid thinking configuration for [redacted]", wire);
        Assert.DoesNotContain("private-fixture-key", wire);
        Assert.Equal(partial ? HttpStatusCode.OK : HttpStatusCode.BadGateway, response.StatusCode);
        if (!partial) return;
        var events = Events(wire, out var done);
        Assert.True(done);
        Assert.Equal(route == Chat ? "error" : "response.failed", EventType(events[^1]));
        Assert.DoesNotContain(events, e => EventType(e) is "finish" or "response.completed");
    }

    [Fact]
    public async Task A_workflow_participant_HTTP_diagnostic_reaches_the_client()
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => call.Body.GetProperty("model").ValueEquals("openai/review")
            ? GatewayFixture.Reply("""{"error":{"message":"Invalid reviewer configuration."}}""", status: HttpStatusCode.UnprocessableEntity)
            : GatewayFixture.Text(call, "draft");
        using var request = TestAgentHost.Post(Responses, new { models = new[] { "GreetingAgent", "ReviewAgent" }, input = "Say hi" }, "fake-key");
        using var response = await host.Client.SendAsync(request);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.Contains("Invalid reviewer configuration.", wire);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Disconnecting_from_the_route_cancels_the_gateway_stream()
    {
        await using var host = await TestAgentHost.StartAsync();
        using var upstream = new CancellableBody();
        host.Gateway.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(upstream) { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } }
        };
        using var request = TestAgentHost.Post(Chat, ChatBody, "fake-key");
        using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await upstream.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        response.Dispose();
        await upstream.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static string? OutputText(JsonElement response) => response.GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString();
    private static string? EventType(JsonElement value) => value.GetProperty("type").GetString();
    private static JsonElement EvaluationChecks(JsonElement[] events)
        => Assert.Single(events, part => EventType(part) == "message-metadata" && part.GetProperty("messageMetadata").TryGetProperty("evaluations", out _))
            .GetProperty("messageMetadata").GetProperty("evaluations").GetProperty("localEvaluator");
    private static JsonElement[] Events(string stream, out bool done)
    {
        var data = stream.Split('\n').Where(line => line.StartsWith("data: ", StringComparison.Ordinal)).Select(line => line[6..]).ToArray();
        done = data.LastOrDefault() == "[DONE]";
        return data.Where(line => line != "[DONE]").Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("error").GetProperty("code").GetString();
    }

    private sealed class CancellableBody() : MemoryStream(Encoding.UTF8.GetBytes(GatewayFixture.FirstDelta))
    {
        public override bool CanSeek => false;
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = base.Read(buffer.Span);
            if (read > 0) return read;
            Waiting.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            catch (OperationCanceledException) { Cancelled.TrySetResult(); throw; }
            return 0;
        }
    }
}
