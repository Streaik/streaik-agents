using System.Text.Json;

namespace Streaik.Agents.Tests;

public sealed class HostedExtractionTests
{
    private static object Input(string execution, string transport, bool attachment = true)
    {
        var tool = new { type = "extraction", execution, fields = new Dictionary<string, object> { ["Name"] = new { type = "text" } }, reasoning = "low", maxOutputTokens = 321 };
        var file = new { type = "file", filename = "invoice.png", mediaType = "image/png", url = "data:image/png;base64,AQID" };
        var text = new { type = "text", text = "Read it" };
        return new { agent = new { name = "Extract", instructions = "Answer", transport, model = new { id = "openai/test" }, tools = new[] { tool } },
            messages = new[] { new { id = "old", role = "user", parts = attachment ? new object[] { file } : [text] },
                new { id = "reply", role = "assistant", parts = new object[] { text } },
                new { id = "current", role = "user", parts = attachment ? new object[] { text, file } : [text] } } };
    }

    [Theory]
    [InlineData("client", "v1/responses")]
    [InlineData("client", "v1/chat/completions")]
    [InlineData("client", "v1/messages")]
    [InlineData("server", "v1/responses")]
    [InlineData("server", "v1/chat/completions")]
    [InlineData("server", "v1/messages")]
    public async Task Exactly_one_owner_and_all_history(string execution, string transport)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => call.Endpoint.AbsolutePath.EndsWith("/api/extractions")
            ? GatewayFixture.Reply("""{"answers":{"Name":{"type":"text","value":"Alice"}},"warnings":[]}""")
            : transport == "v1/responses" ? GatewayFixture.Text(call, "Done") : GatewayFixture.Native(call, "Done");
        using var request = TestAgentHost.Post("/api/chat", Input(execution, transport), "fixture-key");
        using var response = await host.Client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var calls = host.Gateway.Calls.ToArray();
        var inference = calls.Last();
        Assert.EndsWith(transport, inference.Endpoint.AbsolutePath);
        var payload = inference.Body.GetRawText();
        Assert.Contains("invoice.png", payload);
        if (execution == "server")
        {
            Assert.Single(calls);
            Assert.Contains("AQID", payload);
            Assert.Contains("extraction", payload);
            Assert.Contains("fields", payload);
        }
        else
        {
            Assert.Equal(2, calls.Length);
            Assert.EndsWith("/api/extractions", calls[0].Endpoint.AbsolutePath);
            Assert.Equal("openai/test", calls[0].Body.GetProperty("model").GetString());
            Assert.Equal(321, calls[0].Body.GetProperty("maxOutputTokens").GetInt32());
            Assert.Equal("invoice.png", calls[0].Body.GetProperty("state")[0].GetProperty("filename").GetString());
            Assert.DoesNotContain("AQID", payload);
            Assert.DoesNotContain("extraction", payload);
            Assert.Equal(3, payload.Split("Alice").Length);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refusal_stops_inference_and_no_files_skip_extraction(bool file)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => file ? GatewayFixture.Reply("""{"answers":{"Name":{"type":"refusal"}},"warnings":[]}""") : GatewayFixture.Text(call, "Done");
        using var request = TestAgentHost.Post("/api/chat", Input("client", "v1/responses", file), "fixture-key");
        using var response = await host.Client.SendAsync(request);
        await response.Content.ReadAsStringAsync();
        Assert.EndsWith(file ? "/api/extractions" : "/v1/responses", Assert.Single(host.Gateway.Calls).Endpoint.AbsolutePath);
    }

    [Fact]
    public async Task Responses_scopes_extraction_credentials_and_counts_auxiliary_cost_once()
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => call.Endpoint.AbsolutePath.EndsWith("/api/extractions")
            ? GatewayFixture.Reply("""{"answers":{"name":{"type":"text","value":"Alice"}},"warnings":[],"providerMetadata":{"gateway":{"cost":0.125}}}""")
            : GatewayFixture.Reply(GatewayFixture.Completed);
        using var request = TestAgentHost.Post("/v1/responses", new
        {
            agent = new { name = "Extract", model = new { id = "openai/test" }, tools = new[] {
                new { type = "extraction", model = "anthropic/document", fields = new { name = new { type = "text" } } } } },
            input = new[] { new { role = "user", content = new[] { new { type = "input_file", filename = "scan.png", file_data = "data:image/png;base64,AQID" } } } },
            stream = false
        });
        request.Headers.Add("X-OpenAI-Key", "answer-key");
        request.Headers.Add("X-Anthropic-Key", "document-key");
        using var response = await host.Client.SendAsync(request);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        var calls = host.Gateway.Calls.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Contains("document-key", calls[0].Headers.Values);
        Assert.DoesNotContain("answer-key", calls[0].Headers.Values);
        Assert.DoesNotContain("document-key", calls[1].Headers.Values);
        Assert.Equal(0.125m, JsonSerializer.Deserialize<JsonElement>(wire).GetProperty("metadata").GetProperty("gateway").GetProperty("cost").GetDecimal());
    }
}
