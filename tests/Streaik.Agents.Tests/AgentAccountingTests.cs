using System.Text.Json.Nodes;

namespace Streaik.Agents.Tests;

public sealed class AgentAccountingTests
{
    private const string Chat = "/api/chat";
    private const string Responses = "/v1/responses";
    private const string ChatCompletions = "/v1/chat/completions";
    private const string Messages = "/v1/messages";
    private const string TwoDeltas = GatewayFixture.FirstDelta
        + "data: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_fixture\",\"delta\":\" there\"}\n\n";

    [Theory]
    [InlineData(Chat, true)]
    [InlineData(Responses, true)]
    [InlineData(Responses, false)]
    public async Task Sums_decision_cost_without_decision_usage_and_measures_only_agent_timing(string endpoint, bool stream)
    {
        var clock = new StepClock();
        var writer = new AgentUsageWriter();
        await using var host = await TestAgentHost.StartAsync(azure: true, clock: clock, configureServices: writer.Register);
        var completed = JsonNode.Parse(GatewayFixture.Completed)!;
        completed["metadata"] = JsonNode.Parse("""{"gateway":{"cost":"0.125","ttft":999,"tps":999},"unrelated":true}""");
        completed["usage"]!["input_tokens_details"] = JsonNode.Parse("""{"cached_tokens":2,"cache_write_tokens":1}""");
        completed["usage"]!["output_tokens_details"] = JsonNode.Parse("""{"reasoning_tokens":1}""");
        host.Gateway.Respond = call =>
        {
            if (call.Endpoint.AbsolutePath.EndsWith("/api/decisions", StringComparison.Ordinal))
            {
                clock.GetTimestamp(); // Simulate time spent at each routing step before the answer stream starts.
                var agentChoice = call.Body.GetProperty("questions").TryGetProperty("agent", out _);
                var (question, choice, cost) = agentChoice ? ("agent", "agent-0", "0.25") : ("model", "openai/second", "0.5");
                return GatewayFixture.Reply($$$"""
                    {"answers":{"{{{question}}}":{"type":"choice","choice":"{{{choice}}}"}},
                     "usage":{"inputTokens":100,"outputTokens":200},
                     "providerMetadata":{"gateway":{"cost":{{{cost}}}},"other":{"used":true}} }
                    """);
            }
            Assert.Equal("openai/second", call.Body.GetProperty("model").GetString());
            var result = completed.ToJsonString();
            // Only the completed result counts, even if an earlier frame carries the same totals.
            var prefix = $"data: {{\"type\":\"response.created\",\"response\":{result}}}\n\n" + GatewayFixture.FirstDelta
                + "data: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_fixture\",\"delta\":\" there\"}\n\n";
            return GatewayFixture.ReplyResult(call, result, prefix);
        };

        var chat = endpoint == Chat;
        var body = RequestBody(endpoint, stream);
        body.Remove("model");
        body["agents"] = JsonNode.Parse("""
            [{"name":"Selected","models":[{"id":"anthropic/model-router","type":"decision"},
              {"id":"openai/first","type":"language"},{"id":"openai/second","type":"language"}]},
             {"name":"Unused","model":{"id":"openai/unused"}}]
            """);
        body[chat ? "workflowType" : "workflow_type"] = "decisions";
        body[chat ? "workflowMetadata" : "workflow_metadata"] = JsonNode.Parse("""{"decisions":{"model":"anthropic/agent-router"}}""");
        using var request = TestAgentHost.Post(endpoint, body, AgentUsageWriter.Credential);
        using var response = await host.Client.SendAsync(request);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        Assert.Equal(3, host.Gateway.Calls.Count);
        var terminal = Terminal(wire, chat, stream);
        Assert.Equal("Selected", (string?)terminal["model"]);
        var usage = terminal["usage"]!;
        Assert.Equal(5, (int?)usage[chat ? "promptTokens" : "input_tokens"]);
        Assert.Equal(2, (int?)usage[chat ? "completionTokens" : "output_tokens"]);
        Assert.Equal(7, (int?)usage[chat ? "totalTokens" : "total_tokens"]);
        if (!chat)
        {
            Assert.Equal(2, (int?)usage["input_tokens_details"]!["cached_tokens"]);
            Assert.Equal(1, (int?)usage["input_tokens_details"]!["cache_write_tokens"]);
            Assert.Equal(1, (int?)usage["output_tokens_details"]!["reasoning_tokens"]);
        }
        var gateway = Assert.IsType<JsonObject>(Assert.Single(terminal[chat ? "providerMetadata" : "metadata"]!.AsObject()).Value);
        Assert.Equal(0.875m, (decimal?)gateway["cost"]);
        Assert.Equal(stream ? 6d : null, (double?)gateway["ttft"]);
        Assert.Equal(stream ? 1d : null, (double?)gateway["tps"]);
        Assert.Equal(stream ? 3 : 1, gateway.Count);

        var rows = new[] { await writer.ReadAsync(), await writer.ReadAsync() };
        Assert.All(rows, row => Assert.Equal("Selected", row.Model));
        var routing = Assert.Single(rows, row => row.Provider == "anthropic");
        Assert.Equal(200L, routing.InputTokens);
        Assert.Equal(400L, routing.OutputTokens);
        Assert.Equal(0.75m, routing.Cost);
        var answer = Assert.Single(rows, row => row.Provider == "openai");
        Assert.Equal(5L, answer.InputTokens);
        Assert.Equal(2L, answer.OutputTokens);
        Assert.Equal(0.125m, answer.Cost);
    }

    [Theory]
    [InlineData(Chat, "0", false)]
    [InlineData(Responses, "0", false)]
    [InlineData(Chat, "null", true)]
    [InlineData(Responses, "\"not-a-cost\"", true)]
    public async Task Keeps_zero_but_omits_unavailable_cost_and_does_not_invent_throughput(string endpoint, string cost, bool withText)
    {
        await using var host = await TestAgentHost.StartAsync(clock: new StepClock());
        var completed = JsonNode.Parse(GatewayFixture.Completed)!;
        completed["metadata"] = JsonNode.Parse($$$"""{"gateway":{"cost":{{{cost}}},"ttft":999,"tps":999}}""");
        completed["usage"] = JsonNode.Parse("""{"cost":123}"""); // Not a token count or a gateway price.
        if (!withText) completed["output"] = new JsonArray();
        host.Gateway.Respond = call => GatewayFixture.ReplyResult(call, completed.ToJsonString());
        using var request = TestAgentHost.Post(endpoint, RequestBody(endpoint, stream: true), "answer-key");
        using var response = await host.Client.SendAsync(request);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        var chat = endpoint == Chat;
        var terminal = Terminal(wire, chat, stream: true);
        Assert.Null(terminal["usage"]?[chat ? "totalTokens" : "total_tokens"]);
        var gateway = terminal[chat ? "providerMetadata" : "metadata"]!["gateway"]!;
        Assert.Equal(withText ? null : 0m, (decimal?)gateway["cost"]);
        Assert.Equal(withText ? 2d : null, (double?)gateway["ttft"]);
        Assert.Null(gateway["tps"]);
    }

    [Theory]
    [InlineData(ChatCompletions, false, false)]
    [InlineData(ChatCompletions, true, false)]
    [InlineData(ChatCompletions, true, true)]
    [InlineData(Messages, false, false)]
    [InlineData(Messages, true, false)]
    public async Task Protocol_endpoints_emit_gateway_cost_and_measure_stream_timing(string endpoint, bool stream, bool includeUsage)
    {
        await using var host = await TestAgentHost.StartAsync(clock: new StepClock());
        var completed = JsonNode.Parse(GatewayFixture.Completed)!;
        completed["metadata"] = JsonNode.Parse("""{"gateway":{"cost":"0.125","ttft":999,"tps":999}}""");
        host.Gateway.Respond = call => GatewayFixture.ReplyResult(call, completed.ToJsonString(), TwoDeltas);

        var body = ProtocolBody(endpoint, stream);
        if (includeUsage) body["stream_options"] = new JsonObject { ["include_usage"] = true };
        var frames = await ProtocolFramesAsync(host, endpoint, body, stream);
        Assert.All(frames[..^1], frame => Assert.Null(frame["metadata"]));
        var terminal = frames[^1];
        var gateway = Assert.IsType<JsonObject>(terminal["metadata"]?["gateway"]);
        Assert.Equal(0.125m, (decimal?)gateway["cost"]);
        Assert.Equal(stream ? 2d : null, (double?)gateway["ttft"]);
        Assert.Equal(stream ? 1d : null, (double?)gateway["tps"]);
        Assert.Equal(stream ? 3 : 1, gateway.Count);

        if (endpoint == Messages)
        {
            if (stream) Assert.Equal("message_stop", (string?)terminal["type"]);
            var message = (stream ? frames[0]["message"]! : terminal).AsObject();
            Assert.True(message.TryGetPropertyValue("stop_sequence", out var stopSequence));
            Assert.Null(stopSequence);
            Assert.Equal(2, (int?)(stream ? frames[^2] : terminal)["usage"]?["output_tokens"]);
        }
        else if (!stream || includeUsage)
        {
            if (stream) Assert.Empty(terminal["choices"]!.AsArray());
            Assert.Equal(2, (int?)terminal["usage"]?["completion_tokens"]);
        }
        else
        {
            Assert.Equal("stop", (string?)terminal["choices"]?[0]?["finish_reason"]);
            Assert.All(frames, frame => Assert.False(frame.AsObject().ContainsKey("usage")));
        }
    }

    [Theory]
    [InlineData(ChatCompletions, "0", false)]
    [InlineData(Messages, "0", false)]
    [InlineData(ChatCompletions, "null", false)]
    [InlineData(Messages, "null", false)]
    [InlineData(ChatCompletions, "null", true)]
    [InlineData(Messages, "null", true)]
    public async Task Protocol_streams_preserve_zero_without_inventing_missing_cost_or_metrics(string endpoint, string cost, bool withText)
    {
        await using var host = await TestAgentHost.StartAsync(clock: new StepClock());
        var completed = JsonNode.Parse(GatewayFixture.Completed)!;
        completed["metadata"] = JsonNode.Parse($$"""{"gateway":{"cost":{{cost}},"ttft":999,"tps":999} }""");
        completed.AsObject().Remove("usage");
        if (!withText) completed["output"] = new JsonArray();
        host.Gateway.Respond = call => GatewayFixture.ReplyResult(call, completed.ToJsonString(), withText ? TwoDeltas : "");

        var frames = await ProtocolFramesAsync(host, endpoint, ProtocolBody(endpoint, true), stream: true);
        var metadata = frames[^1]["metadata"];
        if (cost == "null" && !withText) Assert.Null(metadata);
        else
        {
            var gateway = Assert.IsType<JsonObject>(metadata?["gateway"]);
            Assert.Equal(withText ? null : 0m, (decimal?)gateway["cost"]);
            Assert.Equal(withText ? 2d : null, (double?)gateway["ttft"]);
            Assert.Single(gateway);
        }
    }

    [Theory]
    [InlineData(ChatCompletions)]
    [InlineData(Messages)]
    public async Task Protocol_streams_measure_tool_argument_deltas_without_requiring_text(string endpoint)
    {
        await using var host = await TestAgentHost.StartAsync(clock: new StepClock());
        host.Gateway.Respond = call => GatewayFixture.Native(call, tool: "weather");
        var body = ProtocolBody(endpoint, stream: true);
        body.Remove("model");
        body["agent"] = JsonNode.Parse($$$"""{"name":"Inline","transport":"{{{endpoint[1..]}}}","model":{"id":"openai/test"}}""");
        body["tools"] = JsonNode.Parse(endpoint == ChatCompletions
            ? """[{"type":"function","function":{"name":"weather","parameters":{"type":"object"}}}]"""
            : """[{"name":"weather","input_schema":{"type":"object"}}]""");

        var frames = await ProtocolFramesAsync(host, endpoint, body, stream: true);
        Assert.Equal(endpoint == ChatCompletions ? "tool_calls" : "tool_use", endpoint == ChatCompletions
            ? (string?)frames[^1]["choices"]?[0]?["finish_reason"] : (string?)frames[^2]["delta"]?["stop_reason"]);
        var gateway = Assert.IsType<JsonObject>(frames[^1]["metadata"]?["gateway"]);
        Assert.Equal(0.004m, (decimal?)gateway["cost"]);
        Assert.Equal(2d, (double?)gateway["ttft"]);
        Assert.False(gateway.ContainsKey("tps")); // The agent emits the assembled arguments in a single delta.
    }

    private static JsonObject ProtocolBody(string endpoint, bool stream)
    {
        var body = JsonNode.Parse("""{"model":"GreetingAgent","messages":[{"role":"user","content":"Hello"}]}""")!.AsObject();
        body["stream"] = stream;
        if (endpoint == Messages) body["max_tokens"] = 32;
        return body;
    }

    private static async Task<JsonNode[]> ProtocolFramesAsync(TestAgentHost host, string endpoint, JsonObject body, bool stream)
    {
        using var request = TestAgentHost.Post(endpoint, body, "answer-key");
        using var response = await host.Client.SendAsync(request);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        return stream ? wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).ToArray() : [JsonNode.Parse(wire)!];
    }

    private static JsonObject RequestBody(string endpoint, bool stream) => endpoint == Chat
        ? JsonNode.Parse("""{"model":"GreetingAgent","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}]}""")!.AsObject()
        : new() { ["model"] = "GreetingAgent", ["input"] = "Hello", ["stream"] = stream };

    internal static JsonNode Terminal(string wire, bool chat, bool stream) => stream
        ? Assert.Single(wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!), frame => (string?)frame["type"] == (chat ? "finish" : "response.completed"))
            [chat ? "messageMetadata" : "response"]!
        : JsonNode.Parse(wire)!;

    private sealed class StepClock : TimeProvider
    {
        private long _tick;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Add(ref _tick, 2 * TimeSpan.TicksPerSecond);
    }
}
