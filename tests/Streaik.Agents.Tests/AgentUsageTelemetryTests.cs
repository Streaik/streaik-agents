using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Telemetry;

namespace Streaik.Agents.Tests;

public sealed class AgentUsageTelemetryTests
{
    [Theory]
    [InlineData("/api/chat", true, false)]
    [InlineData("/v1/responses", false, false)]
    [InlineData("/v1/chat/completions", true, false)]
    [InlineData("/v1/messages", false, true)]
    public async Task Execution_endpoints_record_the_agent_id_without_changing_the_response(string route, bool stream, bool failWrite)
    {
        var writer = new AgentUsageWriter(failWrite);
        await using (var host = await TestAgentHost.StartAsync(azure: true, configureServices: writer.Register))
        {
            var completion = JsonNode.Parse(GatewayFixture.Completed)!;
            completion["metadata"] = JsonNode.Parse("""{"gateway":{"cost":0.125}}""");
            host.Gateway.Respond = call => GatewayFixture.ReplyResult(call, completion.ToJsonString(), GatewayFixture.FirstDelta);
            var body = route switch
            {
                "/api/chat" => """{"model":"GreetingAgent","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}]}""",
                "/v1/responses" => """{"model":"GreetingAgent","input":"Hello"}""",
                "/v1/chat/completions" => """{"model":"GreetingAgent","stream":true,"messages":[{"role":"user","content":"Hello"}]}""",
                _ => """{"model":"GreetingAgent","max_tokens":32,"messages":[{"role":"user","content":"Hello"}]}"""
            };
            using var request = TestAgentHost.Post(route + "?ignored=true", JsonNode.Parse(body)!, AgentUsageWriter.Credential);
            using var reply = await host.Client.SendAsync(request);
            var wire = await reply.Content.ReadAsStringAsync();
            Assert.True(reply.IsSuccessStatusCode, wire);
            Assert.Equal(stream ? "text/event-stream" : "application/json", reply.Content.Headers.ContentType?.MediaType);
            Assert.Contains("GreetingAgent", wire);
            var row = await writer.ReadAsync();
            Assert.Equal(route, row.Endpoint);
            Assert.Equal(AgentUsageWriter.UserId, row.UserId);
            Assert.Equal("GreetingAgent", row.Model);
            Assert.Equal("openai", row.Provider);
            Assert.Equal(5L, row.InputTokens);
            Assert.Equal(2L, row.OutputTokens);
            Assert.Equal(0.125m, row.Cost);
            Assert.Equal(7L, row.Usage.GetProperty("total_tokens").GetInt64());
        }
        Assert.False(writer.HasRows);
    }

    [Fact]
    public async Task Concurrent_workflow_keeps_usage_separate_for_each_agent_provider_pair()
    {
        var writer = new AgentUsageWriter();
        await using (var host = await TestAgentHost.StartAsync(azure: true, configureServices: writer.Register))
        {
            host.Gateway.Respond = call => call.Endpoint.AbsolutePath.EndsWith("/v1/messages", StringComparison.Ordinal)
                ? GatewayFixture.Native(call) : GatewayFixture.ReplyResult(call, GatewayFixture.Completed);
            using var request = TestAgentHost.Post("/v1/responses", new
            {
                models = new[] { "GreetingAgent" },
                agent = new { name = "Reviewer", model = new { id = "anthropic/fixture" }, transport = "v1/messages" },
                workflow_type = "concurrent", input = "Hello"
            }, AgentUsageWriter.Credential);
            using var reply = await host.Client.SendAsync(request);
            Assert.True(reply.IsSuccessStatusCode, await reply.Content.ReadAsStringAsync());
            var rows = new[] { await writer.ReadAsync(), await writer.ReadAsync() };
            var greeting = Assert.Single(rows, row => row.Model == "GreetingAgent");
            Assert.Equal("openai", greeting.Provider);
            Assert.Equal(5L, greeting.InputTokens);
            var reviewer = Assert.Single(rows, row => row.Model == "Reviewer");
            Assert.Equal("anthropic", reviewer.Provider);
            Assert.Equal(2L, reviewer.OutputTokens);
        }
        Assert.False(writer.HasRows);
    }

    [Fact]
    public async Task Usage_requires_a_resolvable_identity()
    {
        var writer = new AgentUsageWriter();
        await using (var host = await TestAgentHost.StartAsync(azure: true, configureServices: writer.Register))
        {
            using var request = TestAgentHost.Post("/v1/responses", new { model = "GreetingAgent", input = "Hello" }, TestAgentHost.Token("user"));
            using var reply = await host.Client.SendAsync(request);
            Assert.True(reply.IsSuccessStatusCode, await reply.Content.ReadAsStringAsync());
        }
        Assert.False(writer.HasRows);
    }
}

internal sealed class AgentUsageWriter(bool fail = false) : IUsageWriter
{
    private const string Tenant = "00000000-0000-0000-0000-000000000002";
    private const string Subject = "abcdefab-cdef-4abc-8def-abcdefabcdef";
    public const string UserId = $"entra:{Tenant}:{Subject}";
    public static string Credential => TestAgentHost.Token("user", extraClaims: [new("tid", Tenant), new("oid", Subject)]);

    private readonly Channel<UsageRecord> _rows = Channel.CreateUnbounded<UsageRecord>();
    public bool HasRows => _rows.Reader.TryPeek(out _);
    public Task<UsageRecord> ReadAsync() => _rows.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    public void Register(IServiceCollection services)
    {
        services.AddSingleton<IUsageWriter>(this);
        services.AddSingleton<IUsageUserIdResolver, EntraUsageUserIdResolver>();
        services.AddSingleton<UsageRecorder>();
    }

    public Task WriteAsync(UsageRecord record, CancellationToken cancellationToken)
    {
        _rows.Writer.TryWrite(record);
        return fail ? Task.FromException(new IOException("Test write failure")) : Task.CompletedTask;
    }
}
