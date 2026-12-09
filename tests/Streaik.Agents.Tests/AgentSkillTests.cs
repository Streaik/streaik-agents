using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Tools;

namespace Streaik.Agents.Tests;

public sealed class AgentSkillTests
{
    private const string Responses = "/v1/responses";
    private const string Chat = "/api/chat";
    private const string RemoteId = "anthropic/skill_gateway";
    private const string ExistingInstructions = "Answer with the available material.";
    private const string InlineInstructions = "Use the planning checklist.";
    private const string RemoteInstructions = "Use the notes from the reference.";
    private const string ResourceText = "Checklist reference content.";

    [Theory]
    [InlineData("v1/messages", false)]
    [InlineData("v1/messages", true)]
    [InlineData("v1/chat/completions", false)]
    [InlineData("v1/chat/completions", true)]
    public async Task Local_skills_continue_on_the_selected_native_transport(string transport, bool stream)
    {
        await using var host = await TestAgentHost.StartAsync();
        const string callId = "call_native";
        var calls = 0;
        host.Gateway.Respond = call => ++calls == 1
            ? GatewayFixture.Native(call, tool: SkillToolSet.ActivateSkill, id: callId, arguments: "{\"skill_id\":\"planning\"}", includeReplay: true)
            : GatewayFixture.Native(call, "Skill run complete");
        using var request = TestAgentHost.Post(stream ? Chat : Responses, new
        {
            agent = new { name = "NativeSkill", transport, model = new { id = "openai/test" }, tools = new[]
            {
                new { type = "skills", skills = new[] { Inline(Bundle("planning", "Plan.", InlineInstructions)) } }
            } },
            stream, input = stream ? null : "Make a plan.",
            messages = stream ? new[] { new { id = "u", role = "user", parts = new[] { new { type = "text", text = "Make a plan." } } } } : null
        }, "answer-key");
        using var response = await host.Client.SendAsync(request);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        Assert.DoesNotContain("private-", wire);
        if (stream)
        {
            Assert.Contains("Skill run", wire);
            Assert.Contains(" complete", wire);
            Assert.Collection(ToolFrames(wire),
                call => AssertActivity(call, "tool-input-available", callId),
                output => AssertActivity(output, "tool-output-available", callId));
        }
        else Assert.Contains("Skill run complete", wire);
        var upstream = host.Gateway.Calls.ToArray();
        Assert.Equal(2, upstream.Length);
        Assert.All(upstream, call => Assert.Equal($"/base/{transport}", call.Endpoint.AbsolutePath));

        var replay = upstream[1].Body.GetProperty("messages").EnumerateArray().ToArray();
        var assistant = replay[^2];
        var result = replay[^1];
        Assert.Equal("assistant", assistant.GetProperty("role").GetString());
        if (transport == "v1/messages")
        {
            var blocks = assistant.GetProperty("content").EnumerateArray().ToArray();
            Assert.Equal(2, blocks.Length);
            Assert.Equal("private-thought", blocks[0].GetProperty("thinking").GetString());
            Assert.Equal("private-signature", blocks[0].GetProperty("signature").GetString());
            var toolUse = blocks[1];
            Assert.Equal("tool_use", toolUse.GetProperty("type").GetString());
            Assert.Equal(callId, toolUse.GetProperty("id").GetString());
            Assert.Equal(SkillToolSet.ActivateSkill, toolUse.GetProperty("name").GetString());
            Assert.Equal("user", result.GetProperty("role").GetString());
            var toolResult = Assert.Single(result.GetProperty("content").EnumerateArray());
            Assert.Equal("tool_result", toolResult.GetProperty("type").GetString());
            Assert.Equal(callId, toolResult.GetProperty("tool_use_id").GetString());
            Assert.Contains(InlineInstructions, toolResult.GetProperty("content").GetString());
        }
        else
        {
            Assert.Equal("private-thought", assistant.GetProperty("reasoning_content").GetString());
            Assert.Equal("private-replay", assistant.GetProperty("googleInteractionsReplay").GetProperty("steps")[0].GetString());
            var toolCall = Assert.Single(assistant.GetProperty("tool_calls").EnumerateArray());
            Assert.Equal(callId, toolCall.GetProperty("id").GetString());
            Assert.Equal(SkillToolSet.ActivateSkill, toolCall.GetProperty("function").GetProperty("name").GetString());
            Assert.Equal("tool", result.GetProperty("role").GetString());
            Assert.Equal(callId, result.GetProperty("tool_call_id").GetString());
            Assert.Contains(InlineInstructions, result.GetProperty("content").GetString());
        }

        var usage = AgentAccountingTests.Terminal(wire, chat: stream, stream: stream);
        Assert.Equal(16, (int?)usage["usage"]![stream ? "totalTokens" : "total_tokens"]);
        Assert.Equal(0.008m, (decimal?)usage[stream ? "providerMetadata" : "metadata"]!["gateway"]!["cost"]);
    }

    [Theory]
    [InlineData("v1/responses", false)]
    [InlineData("v1/responses", true)]
    [InlineData("v1/messages", false)]
    [InlineData("v1/chat/completions", false)]
    public async Task Local_skill_results_keep_binary_out_of_model_requests_and_show_reported_errors(string transport, bool missing)
    {
        await using var host = await TestAgentHost.StartAsync();
        const string callId = "call_resource";
        var path = missing ? "references/missing.png" : "references/chart.png";
        var args = JsonSerializer.Serialize(new { skill_id = "planning", path });
        var rounds = 0;
        host.Gateway.Respond = call => transport == "v1/responses"
            ? ++rounds == 1 ? GatewayFixture.Complete(call,
                [new { type = "function_call", name = SkillToolSet.ReadSkillResource, call_id = callId, arguments = args }])
                : GatewayFixture.Text(call, "Skill finished")
            : ++rounds == 1 ? GatewayFixture.Native(call, tool: SkillToolSet.ReadSkillResource, id: callId, arguments: args)
                : GatewayFixture.Native(call, "Skill finished");
        using var request = TestAgentHost.Post(Chat, new
        {
            agent = new { name = "SkillAgent", transport, model = new { id = "openai/test" }, tools = new[]
                { new { type = "skills", skills = new[] { Inline(Bundle("planning", "Plan.", InlineInstructions, "references/chart.png")) } } } },
            messages = new[] { new { id = "u", role = "user", parts = new[] { new { type = "text", text = "Look at the chart." } } } }
        }, "answer-key");
        using var response = await host.Client.SendAsync(request);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        var upstream = host.Gateway.Calls.ToArray();
        Assert.Equal(2, upstream.Length);
        var model = upstream[1].Body.GetRawText();
        var diagnostic = missing ? "The requested resource is not in this skill bundle." : "Embedded payload omitted.";
        Assert.Contains(diagnostic, model);
        if (!missing) Assert.Contains("references/chart.png", model);
        Assert.DoesNotContain("base64", model);
        Assert.Collection(ToolFrames(wire),
            call => AssertActivity(call, "tool-input-available", callId),
            output =>
            {
                AssertActivity(output, missing ? "tool-output-error" : "tool-output-available", callId);
                if (missing) Assert.Equal(diagnostic, output.GetProperty("errorText").GetString());
                else Assert.Equal("base64", output.GetProperty("output").GetProperty("structuredContent")
                    .GetProperty("skillResource").GetProperty("encoding").GetString());
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Responses_replays_encrypted_reasoning_for_agent_local_tool_rounds(bool stream)
    {
        await using var host = await TestAgentHost.StartAsync();
        var rounds = 0;
        host.Gateway.Respond = call => ++rounds == 1
            ? GatewayFixture.Complete(call, [
                new { type = "reasoning", id = "rs_fixture", encrypted_content = "private-reasoning-payload", summary = Array.Empty<object>() },
                new { type = "function_call", name = SkillToolSet.ActivateSkill, call_id = "call_skill", arguments = "{\"skill_id\":\"planning\"}" }])
            : GatewayFixture.Text(call, "Skill completed");
        using var request = TestAgentHost.Post(Responses, new
        {
            input = "Make a plan.", stream,
            agent = new { name = "SkillAgent", model = new { id = "openai/test" }, tools = new[]
                { new { type = "skills", skills = new[] { Inline(Bundle("planning", "Plan.", InlineInstructions)) } } } }
        }, "answer-key");
        using var response = await host.Client.SendAsync(request);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        Assert.Contains("Skill completed", wire);
        Assert.DoesNotContain("private-reasoning-payload", wire);
        var upstream = host.Gateway.Calls.ToArray();
        Assert.Equal(2, upstream.Length);
        var input = upstream[1].Body.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal("private-reasoning-payload", input[^3].GetProperty("encrypted_content").GetString());
        Assert.Equal("call_skill", input[^2].GetProperty("call_id").GetString());
        Assert.Equal("call_skill", input[^1].GetProperty("call_id").GetString());
    }

    [Fact]
    public async Task Gateway_execution_uses_the_same_tools_array_without_loading_the_reference_on_the_agent()
    {
        await using var host = await TestAgentHost.StartAsync();
        using var request = TestAgentHost.Post(Responses, new
        {
            input = "Make a plan.", agent = new { name = "SkillAgent", model = new { id = "openai/test" }, tools = new[]
            {
                new { type = "skills", execution = "server", skills = new[] { new { type = "skill_reference", skill_id = RemoteId } } }
            } }
        });
        request.Headers.Add("x-openai-key", "answer-key");
        using var response = await host.Client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var sent = Assert.Single(host.Gateway.Calls).Body;
        var tool = Assert.Single(sent.GetProperty("tools").EnumerateArray());
        Assert.Equal("skills", tool.GetProperty("name").GetString());
        Assert.Equal("skills", tool.GetProperty("type").GetString());
        Assert.False(tool.TryGetProperty("execution", out _));
        Assert.False(sent.TryGetProperty("hosted_tools", out _));
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    public async Task Only_API_Chat_opts_into_and_relays_gateway_hosted_activity(string endpoint)
    {
        await using var host = await TestAgentHost.StartAsync();
        const string callId = "call_delegated";
        host.Gateway.Respond = call =>
        {
            var completed = GatewayFixture.Completed.ReplaceLineEndings("");
            string Frame(string id, object? output = null) => "data: " + JsonSerializer.Serialize(new
            {
                type = HostedToolActivity.ResponsesEvent,
                activity = new { name = "streaik_activate_skill", callId = id, input = new { skill_id = RemoteId }, output }
            }) + "\n\n";
            var prefix = call.Headers.ContainsKey(HostedToolActivity.ResponsesHeader)
                ? Frame(callId) + Frame("wrong_id", new { value = "Unmatched output" }) + Frame(callId, new { value = "Hosted skill result" }) : "";
            return GatewayFixture.Reply(prefix + $$"""
                data: {"type":"response.completed","response":{{completed}}}

                data: [DONE]

                """, stream: true);
        };
        var agent = new { name = "Delegated", model = new { id = "openai/test" }, tools = new[]
        {
            new { type = "skills", execution = "server", skills = new[] { Inline(Bundle("planning", "Plan.", InlineInstructions)) } }
        } };
        using var request = TestAgentHost.Post(endpoint, endpoint == Chat
            ? new { agent, stream = true, messages = new[] { new { id = "u", role = "user", parts = new[] { new { type = "text", text = "hello" } } } } }
            : (object)new { agent, stream = true, input = "hello" });
        request.Headers.Add("x-openai-key", "answer-key");
        using var response = await host.Client.SendAsync(request);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        var upstream = Assert.Single(host.Gateway.Calls);
        Assert.Equal(endpoint == Chat, upstream.Headers.ContainsKey(HostedToolActivity.ResponsesHeader));
        Assert.Contains("Hello there", wire);
        Assert.DoesNotContain("Unmatched output", wire);
        Assert.DoesNotContain("tool-approval-request", wire);
        Assert.DoesNotContain(HostedToolActivity.ResponsesEvent, wire);
        var activity = ToolFrames(wire);
        if (endpoint != Chat) { Assert.Empty(activity); return; }
        Assert.Collection(activity,
            call => AssertActivity(call, "tool-input-available", callId),
            output => AssertActivity(output, "tool-output-available", callId));
        Assert.Equal("streaik_activate_skill", activity[0].GetProperty("toolName").GetString());
        Assert.Equal(RemoteId, activity[0].GetProperty("input").GetProperty("skill_id").GetString());
        Assert.Equal("Hosted skill result", activity[1].GetProperty("output").GetProperty("value").GetString());
        Assert.True(wire.IndexOf("Hosted skill result", StringComparison.Ordinal) < wire.IndexOf("Hello there", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Agent_run_rejects_legacy_top_level_plugins()
    {
        await using var host = await TestAgentHost.StartAsync();
        var agent = new { name = "Old plugin agent", model = new { id = "openai/test" }, plugins = Array.Empty<object>() };
        using var request = TestAgentHost.Post(Responses, new { agent, input = "hello" });
        request.Headers.Add("x-openai-key", "answer-key");
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_agent_tool", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Gateway.Calls);
    }

    [Theory]
    [InlineData("client")]
    [InlineData("server")]
    public async Task Agent_plugin_has_one_execution_owner(string execution)
    {
        await using var host = await TestAgentHost.StartAsync();
        using var memory = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(memory, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var manifest = new StreamWriter(zip.CreateEntry("plugin.json").Open()))
                manifest.Write("""{"$schema":"https://agent-plugins.org/schemas/1.0.0/plugin.schema.json","name":"fixture"}""");
            using var skill = new StreamWriter(zip.CreateEntry("skills/example/SKILL.md").Open());
            skill.Write("---\nname: example\ndescription: Fixture skill\n---\nRead me.");
        }
        var data = Convert.ToBase64String(memory.ToArray());
        var agent = new { name = "Plugin agent", model = new { id = "openai/test" }, tools = new[]
        {
            new { type = "plugins", execution, plugins = new[] { new { type = "base64", media_type = "application/zip", data } } }
        } };
        using var request = TestAgentHost.Post(Responses, new { agent, input = "hello" });
        request.Headers.Add("x-openai-key", "answer-key");
        using var response = await host.Client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var tools = Assert.Single(host.Gateway.Calls).Body.GetProperty("tools").EnumerateArray().ToArray();
        if (execution == "server")
        {
            var descriptor = Assert.Single(tools);
            Assert.Equal("plugins", descriptor.GetProperty("name").GetString());
            Assert.Equal(data, descriptor.GetProperty("plugins")[0].GetProperty("data").GetString());
            Assert.False(descriptor.TryGetProperty("execution", out _));
        }
        else
        {
            Assert.Contains(tools, tool => tool.GetProperty("name").GetString() == "activate_skill");
            Assert.All(tools, tool => Assert.DoesNotContain(data, tool.GetRawText()));
        }
    }

    [Fact]
    public async Task Chat_continues_one_reply_across_browser_tool_rounds_with_an_inline_skill()
    {
        await using var host = await TestAgentHost.StartAsync();
        var round = 0;
        host.Gateway.Respond = call => ++round switch
        {
            1 => ToolCall(call, 1, "activate_skill", new { skill_id = "planning" }),
            2 => ToolCall(call, 2, "browser_lookup", new { query = "first" }),
            3 => ToolCall(call, 3, "browser_lookup", new { query = "second" }),
            _ => GatewayFixture.Text(call, "Finished using both results.")
        };
        var body = JsonSerializer.SerializeToNode(new
        {
            agent = new { name = "Mixed", model = new { id = "openai/test" }, tools = new[]
            {
                new { type = "skills", skills = new[] { Inline(Bundle("planning", "Plan.", InlineInstructions)) } }
            } },
            id = "mixed-tools",
            tools = new[] { new { name = "browser_lookup", inputSchema = new { type = "object" } } },
            messages = new[] { new { id = "u", role = "user", parts = new[] { new { type = "text", text = "Use the skill and look up two items." } } } }
        })!;
        var messages = body["messages"]!.AsArray();

        async Task<JsonElement[]> Send()
        {
            using var request = TestAgentHost.Post(Chat, body, "answer-key");
            using var response = await host.Client.SendAsync(request);
            var wire = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, wire);
            var frames = Frames(wire).ToArray();
            Assert.Equal(new[] { "start", "start-step" }, frames.Take(2).Select(Type));
            Assert.Equal(new[] { "finish-step", "finish" }, frames.TakeLast(2).Select(Type));
            return frames;
        }

        static string? Type(JsonElement frame) => frame.GetProperty("type").GetString();
        static string? Id(JsonElement[] frames) => frames[0].GetProperty("messageId").GetString();
        static JsonNode BrowserResult(JsonElement[] frames, string callId, string output)
        {
            var approval = Assert.Single(frames, frame => Type(frame) == "tool-approval-request");
            Assert.Equal(callId, approval.GetProperty("toolCallId").GetString());
            var call = Assert.Single(frames, frame => Type(frame) == "tool-input-available" && frame.GetProperty("toolCallId").ValueEquals(callId));
            Assert.False(call.GetProperty("providerExecuted").GetBoolean());
            return new JsonObject
            {
                ["type"] = "dynamic-tool", ["toolCallId"] = callId, ["toolName"] = "browser_lookup", ["providerExecuted"] = false,
                ["state"] = "output-available", ["input"] = JsonNode.Parse(call.GetProperty("input").GetRawText()), ["output"] = output,
                ["approval"] = new JsonObject { ["id"] = approval.GetProperty("approvalId").GetString(),
                    ["signature"] = approval.GetProperty("signature").GetString(), ["approved"] = true }
            };
        }

        var first = await Send();
        var replyId = Id(first);
        Assert.False(string.IsNullOrEmpty(replyId));
        AssertActivity(first[2], "tool-input-available", "call_1");
        AssertActivity(first[3], "tool-output-available", "call_1");
        var firstResult = BrowserResult(first, "call_2", "first value");
        var parts = new JsonArray(new JsonObject { ["type"] = "step-start" }, firstResult);
        messages.Add(new JsonObject { ["id"] = replyId, ["role"] = "assistant", ["parts"] = parts });

        var second = await Send();
        Assert.Equal(replyId, Id(second));
        parts.Add(new JsonObject { ["type"] = "step-start" });
        parts.Add(BrowserResult(second, "call_3", "second value"));
        var third = await Send();
        Assert.Equal(replyId, Id(third));
        Assert.Contains(third, frame => Type(frame) == "text-delta" && frame.GetProperty("delta").ValueEquals("Finished using both results."));

        var forwarded = host.Gateway.Calls.Last().Body.GetProperty("input").EnumerateArray()
            .Where(item => item.GetProperty("type").GetString() is "function_call" or "function_call_output").ToArray();
        Assert.Collection(forwarded,
            item => AssertReplay(item, "function_call", "call_2"),
            item => AssertReplay(item, "function_call_output", "call_2"),
            item => AssertReplay(item, "function_call", "call_3"),
            item => AssertReplay(item, "function_call_output", "call_3"));

        messages.Add(new JsonObject { ["id"] = "duplicate", ["role"] = "assistant", ["parts"] = new JsonArray(firstResult.DeepClone()) });
        using var duplicate = await host.Client.SendAsync(TestAgentHost.Post(Chat, body, "answer-key"));
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Equal(4, host.Gateway.Calls.Count);
        messages.RemoveAt(messages.Count - 1);
        parts.Add(new JsonObject { ["type"] = "step-start" });
        parts.Add(new JsonObject { ["type"] = "text", ["text"] = "Finished using both results." });
        messages.Add(JsonNode.Parse("""{"id":"u2","role":"user","parts":[{"type":"text","text":"What next?"}]}"""));
        Assert.NotEqual(replyId, Id(await Send()));

        static void AssertReplay(JsonElement item, string type, string id)
        {
            Assert.Equal(type, item.GetProperty("type").GetString());
            Assert.Equal(id, item.GetProperty("call_id").GetString());
        }
    }

    [Theory]
    [InlineData(Chat, true, null)]
    [InlineData(Responses, false, "2")]
    [InlineData(Responses, true, "latest")]
    public async Task Agent_routes_discover_and_run_the_same_two_tools(string endpoint, bool stream, string? version)
    {
        await using var host = await TestAgentHost.StartAsync();
        var remote = Bundle("gateway-bundle", "Summarize\n  meeting notes.", RemoteInstructions);
        var inline = Inline(Bundle("planning", "Create a checklist.", InlineInstructions));
        var step = 0;
        host.Gateway.Respond = call => call.Body.ValueKind == JsonValueKind.Null ? Zip(remote) : ++step switch
        {
            1 => ToolCall(call, step, "activate_skill", new { skill_id = "planning" }),
            2 => ToolCall(call, step, "activate_skill", new { skill_id = RemoteId }),
            3 => ToolCall(call, step, "read_skill_resource", new { skill_id = RemoteId, path = "references/notes.md" }),
            4 => ToolCall(call, step, "read_skill_resource", new { skill_id = "planning", path = "assets/fixture.bin" }),
            _ => GatewayFixture.ReplyResult(call, GatewayFixture.Completed.Replace("Hello there", "Skill run complete").ReplaceLineEndings(""))
        };

        using var request = Request(endpoint, stream, [inline, new { type = "skill_reference", skill_id = RemoteId, version }]);
        request.Headers.Add("x-openai-key", "answer-key");
        request.Headers.Add("x-anthropic-key", "skill-key");
        request.Headers.Add("x-mistral-key", "unrelated-key");
        using var result = await host.Client.SendAsync(request);
        var responseText = await result.Content.ReadAsStringAsync();
        Assert.True(result.IsSuccessStatusCode, responseText);
        Assert.Contains("Skill run complete", responseText);
        Assert.DoesNotContain("tool-approval-request", responseText);
        var chat = endpoint == Chat;
        var terminal = AgentAccountingTests.Terminal(responseText, chat, stream);
        Assert.Equal(19, (int?)terminal["usage"]![chat ? "totalTokens" : "total_tokens"]);
        Assert.Equal(0.004m, (decimal?)terminal[chat ? "providerMetadata" : "metadata"]!["gateway"]!["cost"]);
        var activity = ToolFrames(responseText);
        if (endpoint == Chat)
        {
            Assert.Equal(8, activity.Length);
            for (var i = 1; i <= 4; i++)
            {
                AssertActivity(activity[(i - 1) * 2], "tool-input-available", $"call_{i}");
                AssertActivity(activity[(i - 1) * 2 + 1], "tool-output-available", $"call_{i}");
            }
            Assert.Equal("read_skill_resource", activity[4].GetProperty("toolName").GetString());
            Assert.Equal(ResourceText, activity[5].GetProperty("output").GetProperty("structuredContent").GetProperty("skillResource").GetProperty("text").GetString());
        }
        else Assert.Empty(activity);

        var calls = host.Gateway.Calls.ToArray();
        Assert.Equal(6, calls.Length);
        var download = calls[0];
        var versionPart = version is null ? string.Empty : $"/versions/{Uri.EscapeDataString(version)}";
        Assert.Equal($"https://gateway.example.test/base/v1/skills/{RemoteId}{versionPart}/content", download.Endpoint.AbsoluteUri);
        Assert.Equal("application/zip", download.Headers["Accept"]);
        Assert.Equal("skill-key", download.Headers["x-anthropic-key"]);
        Assert.False(download.Headers.ContainsKey("x-openai-key"));
        Assert.False(download.Headers.ContainsKey("x-mistral-key"));

        var initial = calls[1].Body;
        Assert.All(calls.Skip(1), call =>
        {
            Assert.Equal("https://gateway.example.test/base/v1/responses", call.Endpoint.AbsoluteUri);
            Assert.Equal("answer-key", call.Headers["x-openai-key"]);
            Assert.False(call.Headers.ContainsKey("x-anthropic-key"));
            Assert.False(call.Headers.ContainsKey("x-mistral-key"));
            Assert.Equal(initial.GetProperty("instructions").GetString(), call.Body.GetProperty("instructions").GetString());
        });

        var instructions = initial.GetProperty("instructions").GetString()!.Split("\n\n", StringSplitOptions.None);
        Assert.Equal(2, instructions.Length);
        Assert.Equal(ExistingInstructions, instructions[0]);
        Assert.Contains("activate_skill", instructions[1]);
        using var catalog = JsonDocument.Parse(instructions[1][(instructions[1].IndexOf('\n') + 1)..]);
        Assert.Equal("skills", Assert.Single(catalog.RootElement.EnumerateObject()).Name);
        var skills = catalog.RootElement.GetProperty("skills").EnumerateArray().ToArray();
        Assert.Equal(2, skills.Length);
        AssertSkill(skills[0], "Planning Guide", "planning", "Create a checklist.");
        AssertSkill(skills[1], "gateway-bundle", RemoteId, "Summarize meeting notes.");
        Assert.DoesNotContain(InlineInstructions, initial.GetRawText());
        Assert.DoesNotContain(RemoteInstructions, initial.GetRawText());
        Assert.DoesNotContain(ResourceText, initial.GetRawText());
        Assert.DoesNotContain("references/notes.md", initial.GetRawText());

        var tools = initial.GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal(2, tools.Length);
        AssertTool(tools[0], "activate_skill", ["skill_id"]);
        AssertTool(tools[1], "read_skill_resource", ["skill_id", "path"]);

        var inlineResult = ReadOutput(calls[2], 1).GetProperty("structuredContent").GetProperty("skill");
        Assert.Equal(InlineInstructions, inlineResult.GetProperty("instructions").GetString());
        Assert.Equal("planning", inlineResult.GetProperty("skill_id").GetString());
        var remoteResult = ReadOutput(calls[3], 2).GetProperty("structuredContent").GetProperty("skill");
        Assert.Equal(RemoteInstructions, remoteResult.GetProperty("instructions").GetString());
        Assert.Equal(RemoteId, remoteResult.GetProperty("skill_id").GetString());
        Assert.Contains("references/notes.md", remoteResult.GetProperty("resourcePaths").EnumerateArray().Select(value => value.GetString()));
        var text = ReadOutput(calls[4], 3).GetProperty("structuredContent").GetProperty("skillResource");
        Assert.Equal(ResourceText, text.GetProperty("text").GetString());
        var binary = ReadOutput(calls[5], 4).GetProperty("structuredContent").GetProperty("skillResource");
        Assert.Equal("Embedded payload omitted.", binary.GetProperty("payloadNotice").GetString());
        Assert.False(binary.TryGetProperty("data", out _));
        Assert.False(binary.TryGetProperty("encoding", out _));
    }

    [Fact]
    public async Task No_skills_does_not_add_catalog_or_tools()
    {
        await using var host = await TestAgentHost.StartAsync();
        using var request = Request(Responses, false, []);
        request.Headers.Add("x-openai-key", "answer-key");
        using var result = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var call = Assert.Single(host.Gateway.Calls);
        Assert.Equal(ExistingInstructions, call.Body.GetProperty("instructions").GetString());
        Assert.False(call.Body.TryGetProperty("tools", out _));
    }

    [Fact]
    public async Task A_mixed_provider_skill_run_does_not_reuse_an_unscoped_key()
    {
        await using var host = await TestAgentHost.StartAsync();
        using var request = Request(Responses, false, [new { type = "skill_reference", skill_id = RemoteId }]);
        request.Headers.Authorization = new("Bearer", "unscoped-key");
        request.Headers.Add("x-openai-key", "answer-key");
        using var result = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
        Assert.Empty(host.Gateway.Calls);
    }

    [Fact]
    public async Task Invalid_reference_segments_and_unsafe_ZIP_paths_are_rejected_before_inference()
    {
        await using var host = await TestAgentHost.StartAsync();
        object[] invalid = [
            new { type = "skill_reference", skill_id = "openai/.." },
            new { type = "skill_reference", skill_id = "openai/test", version = "../elsewhere" },
            Inline(Bundle("planning", "Plan.", InlineInstructions, resource: "../notes.md"))
        ];
        foreach (var skill in invalid)
        {
            using var request = Request(Responses, false, [skill]);
            request.Headers.Add("x-openai-key", "answer-key");
            using var result = await host.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Contains("invalid_agent_skill", await result.Content.ReadAsStringAsync());
        }
        Assert.Empty(host.Gateway.Calls);
    }

    private static HttpRequestMessage Request(string endpoint, bool stream, object[] skills)
    {
        var agent = new { name = "SkillAgent", model = new { id = "openai/test" }, instructions = ExistingInstructions,
            tools = skills.Length == 0 ? null : new[] { new { type = "skills", skills } } };
        return TestAgentHost.Post(endpoint, endpoint == Chat ? new
        {
            agent, stream,
            messages = new[] { new { id = "u1", role = "user", parts = new[] { new { type = "text", text = "Make a plan." } } } }
        } : (object)new { agent, stream, input = "Make a plan." });
    }

    private static object Inline(byte[] zip) => new
    {
        type = "inline", name = "Planning Guide", description = "Configured description is not the bundle description.",
        source = new { type = "base64", media_type = "application/zip", data = Convert.ToBase64String(zip) }
    };

    private static byte[] Bundle(string name, string description, string instructions, string resource = "references/notes.md")
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry($"{name}/SKILL.md").Open()))
                writer.Write($"---\nname: {name}\ndescription: >-\n  {description}\nmetadata:\n  author: fixture\n---\n\n{instructions}\n");
            using (var writer = new StreamWriter(zip.CreateEntry($"{name}/{resource}").Open())) writer.Write(ResourceText);
            using (var binary = zip.CreateEntry($"{name}/assets/fixture.bin").Open()) binary.Write([0, 255]);
        }
        return stream.ToArray();
    }

    private static HttpResponseMessage Zip(byte[] data)
    {
        var content = new ByteArrayContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage ToolCall(GatewayCall call, int id, string name, object args) => GatewayFixture.ReplyResult(call,
        JsonSerializer.Serialize(new
        {
            status = "completed", id = $"resp_{id}",
            output = new[] { new { type = "function_call", call_id = $"call_{id}", name, arguments = JsonSerializer.Serialize(args) } },
            usage = new { input_tokens = 2, output_tokens = 1, total_tokens = 3 },
            metadata = new { gateway = new { cost = 0.001m } }
        }));

    private static IEnumerable<JsonElement> Frames(string wire) => wire.Split('\n')
        .Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonSerializer.Deserialize<JsonElement>(line[6..]));

    private static JsonElement[] ToolFrames(string wire) => Frames(wire)
        .Where(frame => frame.GetProperty("type").GetString()!.StartsWith("tool-", StringComparison.Ordinal)).ToArray();

    private static void AssertActivity(JsonElement frame, string type, string callId)
    {
        Assert.Equal(type, frame.GetProperty("type").GetString());
        Assert.Equal(callId, frame.GetProperty("toolCallId").GetString());
        Assert.True(frame.GetProperty("providerExecuted").GetBoolean());
        Assert.True(frame.GetProperty("dynamic").GetBoolean());
    }

    private static JsonElement ReadOutput(GatewayCall call, int id)
    {
        var output = Assert.Single(call.Body.GetProperty("input").EnumerateArray(), item =>
            item.GetProperty("type").GetString() == "function_call_output" && item.GetProperty("call_id").GetString() == $"call_{id}");
        using var result = JsonDocument.Parse(output.GetProperty("output").GetString()!);
        Assert.False(result.RootElement.GetProperty("isError").GetBoolean());
        return result.RootElement.Clone();
    }

    private static void AssertSkill(JsonElement skill, string name, string id, string description)
    {
        Assert.Equal(3, skill.EnumerateObject().Count());
        Assert.Equal(name, skill.GetProperty("name").GetString());
        Assert.Equal(id, skill.GetProperty("skill_id").GetString());
        Assert.Equal(description, skill.GetProperty("description").GetString());
    }

    private static void AssertTool(JsonElement tool, string name, string[] fields)
    {
        Assert.Equal("function", tool.GetProperty("type").GetString());
        Assert.Equal(name, tool.GetProperty("name").GetString());
        Assert.NotEmpty(tool.GetProperty("description").GetString()!);
        var schema = tool.GetProperty("parameters");
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.Equal(fields, schema.GetProperty("required").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(fields, schema.GetProperty("properties").EnumerateObject().Select(x => x.Name));
        Assert.All(fields, field => Assert.Equal("string", schema.GetProperty("properties").GetProperty(field).GetProperty("type").GetString()));
    }
}
