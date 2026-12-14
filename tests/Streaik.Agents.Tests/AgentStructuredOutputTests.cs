using System.Net;
using System.Text.Json;
using Streaik.Agents;

namespace Streaik.Agents.Tests;

public sealed class AgentStructuredOutputTests
{
    private const string Api = "/api/chat";
    private const string Responses = "/v1/responses";
    private const string Completions = "/v1/chat/completions";
    private const string Messages = "/v1/messages";
    private const string Schema = """{"type":"object","properties":{"answer":{"type":"string"}},"required":["answer"],"additionalProperties":false}""";
    private const string Key = "fixture-provider-key";

    [Theory]
    [InlineData(Api, Responses, "openai", false)]
    [InlineData(Responses, Completions, "openai", false)]
    [InlineData(Completions, Messages, "anthropic", true)]
    [InlineData(Messages, Responses, "anthropic", true)]
    public async Task Hosted_agent_uses_its_saved_schema_on_the_configured_transport(string endpoint, string transport, string provider, bool central)
    {
        var format = Parse($$"""{"type":"json_schema","name":"result","description":"An answer","strict":true,"schema":{{Schema}}}""");
        var legacy = Parse($$$"""{"type":"json_schema","json_schema":{"name":"result","description":"An answer","strict":true,"schema":{{{Schema}}}}}""");
        var agent = new Agent { Name = "Structured", Instructions = "Answer", Transport = transport[1..],
            ResponseFormat = central ? legacy : format,
            Model = new AgentModel { Id = $"{provider}/test", ProviderMetadata = new()
            {
                [provider == "anthropic" ? "output_config" : "text"] = provider == "anthropic"
                    ? Parse("""{"effort":"medium","format":null}""") : Parse("""{"verbosity":"low","format":{"type":"text"}}""")
            } } };
        await using var host = await TestAgentHost.StartAsync(extraSource: new FixedSource(agent));
        host.Gateway.Respond = call => transport == Responses ? GatewayFixture.Text(call, "{}") : GatewayFixture.Native(call, "{}");
        var body = new Dictionary<string, object> { [central ? "model" : "agent"] = central ? agent.Name : agent };
        if (endpoint == Responses) body["input"] = "Answer";
        else body["messages"] = endpoint == Api
            ? new[] { new { id = "u1", role = "user", parts = new[] { new { type = "text", text = "Answer" } } } }
            : new[] { new { role = "user", content = "Answer" } };
        if (endpoint == Messages) body["max_tokens"] = 1500;
        using var request = TestAgentHost.Post(endpoint, body, Key);
        using var response = await host.Client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var call = Assert.Single(host.Gateway.Calls);
        Assert.EndsWith(transport, call.Endpoint.AbsolutePath);
        if (provider == "anthropic")
        {
            var native = transport == Responses ? call.Body.GetProperty("anthropic") : call.Body;
            var config = native.GetProperty("output_config");
            Assert.Equal("medium", config.GetProperty("effort").GetString());
            Assert.True(JsonElement.DeepEquals(Parse($$"""{"type":"json_schema","schema":{{Schema}}}"""), config.GetProperty("format")));
        }
        else if (transport == Responses)
        {
            var text = call.Body.GetProperty("text");
            Assert.Equal("low", text.GetProperty("verbosity").GetString());
            Assert.True(JsonElement.DeepEquals(format, text.GetProperty("format")));
        }
        else
        {
            var wrapper = call.Body.GetProperty("response_format");
            Assert.True(JsonElement.DeepEquals(legacy, wrapper));
        }
    }

    [Fact]
    public async Task Non_strict_structure_is_rejected_on_messages_before_sending_to_the_gateway()
    {
        await using var host = await TestAgentHost.StartAsync();
        using var request = TestAgentHost.Post(Responses, new
        {
            agent = new { name = "Structured", model = new { id = "anthropic/test" }, transport = Messages[1..],
                responseFormat = new { type = "json_schema", name = "result", schema = Parse(Schema), strict = false } }, input = "Answer"
        }, Key);
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("only supports strict structured output", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Gateway.Calls);
    }

    private static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private sealed class FixedSource(Agent agent) : IAgentSource
    {
        public Task<IReadOnlyList<Agent>> GetAgentsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<Agent>>([agent]);
    }
}
