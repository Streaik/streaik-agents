using System.Text.Json;
using System.Text.Json.Nodes;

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
    [InlineData("client", null)]
    [InlineData("server", null)]
    [InlineData("client", "client")]
    [InlineData("server", "server")]
    [InlineData("client", "server")]
    [InlineData("server", "client")]
    public async Task File_read_uses_one_owner_and_only_forwards_extracted_values(string execution, string? extraction)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => call.Endpoint.AbsolutePath.EndsWith("/api/extractions")
            ? GatewayFixture.Reply("""{"answers":{"Name":{"type":"text","value":"Alice"}},"warnings":[]}""") : GatewayFixture.Text(call, "Done");
        var input = JsonNode.Parse(JsonSerializer.Serialize(Input(extraction ?? execution, "v1/responses"))
            .Replace("image/png", "text/plain").Replace("invoice.png", "invoice.txt").Replace("AQID", "cHJpdmF0ZQ=="))!;
        var tools = input["agent"]!["tools"]!.AsArray();
        if (extraction is null) tools.Clear();
        tools.Add(new JsonObject { ["type"] = "file_read", ["execution"] = execution });
        using var request = TestAgentHost.Post("/api/chat", input, "fixture-key");
        using var response = await host.Client.SendAsync(request);
        var wire = await response.Content.ReadAsStringAsync();
        var calls = host.Gateway.Calls.ToArray();
        if (extraction is not null && extraction != execution)
        {
            Assert.Empty(calls);
            Assert.Contains("same execution", wire);
            return;
        }
        Assert.True(response.IsSuccessStatusCode, wire);
        Assert.Equal(extraction == "client" ? 2 : 1, calls.Length);
        var payload = calls[^1].Body.GetRawText();
        Assert.Contains("invoice.txt", payload);
        Assert.Equal(execution == "server", payload.Contains("file_read"));
        Assert.Equal(execution == "server", payload.Contains("cHJpdmF0ZQ"));
        Assert.Equal(execution == "client" && extraction is null, payload.Contains("private"));
        if (extraction == "client")
        {
            Assert.Equal("private", calls[0].Body.GetProperty("state")[0].GetProperty("text").GetString());
            Assert.Contains("Alice", payload);
        }
    }

    [Theory]
    [InlineData("v1/responses")]
    [InlineData("v1/messages")]
    [InlineData("v1/chat/completions")]
    public async Task Local_read_passes_links_and_unsupported_attachments_without_exposing_a_function(string transport)
    {
        await using var host = await TestAgentHost.StartAsync();
        host.Gateway.Respond = call => transport == "v1/responses" ? GatewayFixture.Text(call, "Done") : GatewayFixture.Native(call, "Done");
        var input = JsonSerializer.SerializeToNode(Input("client", transport))!;
        input["agent"]!["tools"] = new JsonArray(new JsonObject { ["type"] = "file_read", ["execution"] = "client" });
        const string url = "https://example.test/remote.pdf";
        input["messages"]![2]!["parts"]!.AsArray().Add(new JsonObject { ["type"] = "file", ["mediaType"] = "application/pdf",
            ["filename"] = "remote.pdf", ["url"] = url });
        using var request = TestAgentHost.Post("/api/chat", input, "fixture-key");
        using var response = await host.Client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var wire = Assert.Single(host.Gateway.Calls).Body.GetRawText();
        Assert.Contains(url, wire);
        Assert.Contains("invoice.png", wire);
        Assert.Contains("AQID", wire);
        Assert.DoesNotContain("file_read", wire);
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
