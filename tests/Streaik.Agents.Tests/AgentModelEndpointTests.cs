using System.Net;
using System.Text.Json;

namespace Streaik.Agents.Tests;

public sealed class AgentModelEndpointTests
{
    [Fact]
    public async Task Discovery_lists_only_summaries_and_retrieves_one_complete_public_definition()
    {
        const string definition = """
            {
              "name":"team/research%2F", "description":"Research summary", "instructions":"Answer with citations.",
              "owned_by":" Research ", "tags":["research"], "argumentHint":"A research question",
              "model":{"id":"openai/legacy"},
              "models":[{"id":"openai/first","type":"language","options":{"temperature":0.25},
                "providerMetadata":{"reasoning":{"effort":"low"},"opaque":[null,true,2]},
                "providerHeaders":{"OpenAI-Beta":"sample","x-openai-key":"provider-secret"}},
                {"id":"fireworks/routing","type":"decision"}],
              "responseFormat":{"type":"json"},"mcpClient":{"policy":{"readOnlyHint":true}},
              "tools":[{"type":"web_search"},{"type":"skills","skills":[{"type":"skill_reference","skill_id":"openai/research"}]},
                {"type":"mcp","server_label":"search","server_url":"https://search.example.test/mcp","authorization":"mcp-secret",
                 "headers":{"X-Private":"mcp-secret"},"execution":"server"},
                {"type":"plugins","plugins":[{"type":"base64","media_type":"application/zip","data":"AQ=="}]}],
              "icons":[{"src":"icon.png"}],
              "evaluations":{"localEvaluator":{"nonEmpty":{"minLength":1}}},
              "transcription":{"id":"openai/transcribe"},"speech":{"model":{"id":"openai/speech"},"voice":"voice"},
              "futureAgentField":{"preserved":true}
            }
            """;
        var agent = JsonSerializer.Deserialize<Agent>(definition, JsonSerializerOptions.Web)!;
        await using var host = await TestAgentHost.StartAsync(extraSource: new FixedSource(agent, new Agent
        {
            Name = "team/research/", Model = new AgentModel { Id = "openai/plain" }
        }));

        var list = await host.Client.GetFromJsonAsync<JsonElement>("/v1/models");
        Assert.Equal("list", list.GetProperty("object").GetString());
        Assert.Equal(2, list.EnumerateObject().Count());
        var entries = list.GetProperty("data").EnumerateArray().ToArray();
        var ids = entries.Select(entry => entry.GetProperty("id").GetString()).ToArray();
        Assert.Equal(ids.Order(StringComparer.OrdinalIgnoreCase), ids);
        Assert.All(entries, entry => Assert.False(entry.TryGetProperty("agent", out _)));
        var summary = entries.Single(entry => entry.GetProperty("id").GetString() == agent.Name);
        Assert.Equal(new[] { "created", "description", "id", "name", "object", "owned_by", "providers", "tags" },
            summary.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("model", summary.GetProperty("object").GetString());
        Assert.Equal("Research", summary.GetProperty("owned_by").GetString());
        Assert.Equal(new[] { "fireworks", "openai" }, summary.GetProperty("providers").EnumerateArray().Select(provider => provider.GetString()));
        Assert.Equal(new[] { "research", "real-time" }, summary.GetProperty("tags").EnumerateArray().Select(tag => tag.GetString()));

        var single = await host.Client.GetFromJsonAsync<JsonElement>("/v1/models/TEAM%2Fresearch%252F?query=ignored");
        Assert.Equal(agent.Name, single.GetProperty("id").GetString());
        Assert.False(single.TryGetProperty("providers", out _));
        Assert.Equal("research", Assert.Single(single.GetProperty("tags").EnumerateArray()).GetString());
        var published = single.GetProperty("agent");
        using var source = JsonDocument.Parse(definition);
        foreach (var property in source.RootElement.EnumerateObject().Where(property => property.Name is not ("models" or "tools" or "speech")))
            Assert.True(JsonElement.DeepEquals(property.Value, published.GetProperty(property.Name)), property.Name);
        var model = published.GetProperty("models")[0];
        Assert.Equal("openai/first", model.GetProperty("id").GetString());
        Assert.Equal(0.25, model.GetProperty("options").GetProperty("temperature").GetDouble());
        Assert.Equal("low", model.GetProperty("providerMetadata").GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.Equal("sample", model.GetProperty("providerHeaders").GetProperty("OpenAI-Beta").GetString());
        Assert.Equal("fireworks/routing", published.GetProperty("models")[1].GetProperty("id").GetString());
        Assert.Equal("openai/speech", published.GetProperty("speech").GetProperty("model").GetProperty("id").GetString());
        Assert.Equal("server", published.GetProperty("tools")[2].GetProperty("execution").GetString());
        Assert.Equal("openai/research", published.GetProperty("tools")[1].GetProperty("skills")[0].GetProperty("skill_id").GetString());
        Assert.Equal("AQ==", published.GetProperty("tools")[3].GetProperty("plugins")[0].GetProperty("data").GetString());
        Assert.DoesNotContain("provider-secret", single.GetRawText());
        Assert.DoesNotContain("mcp-secret", single.GetRawText());
        Assert.Equal("provider-secret", agent.Models![0]!.ProviderHeaders!["x-openai-key"]);

        var slash = await host.Client.GetFromJsonAsync<JsonElement>("/v1/models/team%2Fresearch%2F");
        Assert.Equal("team/research/", slash.GetProperty("id").GetString());
        using var missing = await host.Client.GetAsync("/v1/models/unknown");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var error = (await missing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");
        Assert.Equal("model_not_found", error.GetProperty("code").GetString());
        Assert.Equal("model", error.GetProperty("param").GetString());
        Assert.Equal("invalid_request_error", error.GetProperty("type").GetString());
        Assert.Empty(host.Gateway.Calls);
    }

    [Fact]
    public async Task Discovery_matches_any_configured_model_provider_when_filter_is_present()
    {
        const string header = "X-Provider-Filter";
        await using var host = await TestAgentHost.StartAsync(extraSource: new FixedSource(
            new Agent { Name = "Filter-legacy", Model = new() { Id = "openai/legacy" } },
            new Agent { Name = "Filter-mixed", OwnedBy = "openai", Model = new() { Id = "mistral/legacy" },
                Models = [new() { Id = "Anthropic/model" }, new() { Id = "google/model" }, new() { Id = "anthropic/other" }],
                Transcription = new() { Id = "openai/transcribe" } },
            new Agent { Name = "Filter-no-model", OwnedBy = "google", Model = new() { Id = "invalid" } }));

        Assert.Equal(new[] { "Filter-legacy", "Filter-mixed", "Filter-no-model" }, await ListAsync(null));
        Assert.Equal(new[] { "Filter-legacy", "Filter-mixed" }, await ListAsync([" OPENAI, unknown, ,google ", "openai"]));
        Assert.Equal(new[] { "Filter-legacy" }, await ListAsync(["openai"]));
        Assert.Equal(new[] { "Filter-mixed" }, await ListAsync(["AnThRoPiC"]));
        Assert.Equal(new[] { "Filter-mixed" }, await ListAsync(["mistral"]));
        Assert.Empty(await ListAsync(["unknown"]));
        Assert.Empty(await ListAsync([""]));
        Assert.Empty(await ListAsync([" , "]));

        using var detail = new HttpRequestMessage(HttpMethod.Get, "/v1/models/Filter-mixed");
        Assert.True(detail.Headers.TryAddWithoutValidation(header, "openai"));
        using var response = await host.Client.SendAsync(detail);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(host.Gateway.Calls);

        async Task<string?[]> ListAsync(string[]? filter)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
            if (filter is not null) Assert.True(request.Headers.TryAddWithoutValidation(header, filter));
            using var listed = await host.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
            Assert.Contains(header, listed.Headers.Vary);
            var data = (await listed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
            return data.EnumerateArray().Select(entry => entry.GetProperty("id").GetString())
                .Where(id => id?.StartsWith("Filter-", StringComparison.Ordinal) == true).ToArray();
        }
    }

    [Fact]
    public async Task OpenApi_exposes_only_the_endpoint_specific_workflow_metadata_and_documents_discovery()
    {
        await using var host = await TestAgentHost.StartAsync();
        var doc = await host.Client.GetFromJsonAsync<JsonElement>("/openapi/v1.json");
        var paths = doc.GetProperty("paths");
        var filter = Assert.Single(paths.GetProperty("/v1/models").GetProperty("get").GetProperty("parameters").EnumerateArray(),
            parameter => parameter.GetProperty("name").GetString() == "X-Provider-Filter");
        Assert.Equal("header", filter.GetProperty("in").GetString());
        Assert.False(filter.TryGetProperty("required", out var required) && required.GetBoolean());
        Assert.True(paths.GetProperty("/v1/models/{modelId}").TryGetProperty("get", out _));
        Check("/api/chat", "workflowMetadata", "workflow_metadata");
        Check("/v1/responses", "workflow_metadata", "workflowMetadata");

        void Check(string path, string correct, string removed)
        {
            var schema = paths.GetProperty(path).GetProperty("post").GetProperty("requestBody").GetProperty("content")
                .GetProperty("application/json").GetProperty("schema");
            if (schema.TryGetProperty("$ref", out var reference))
                schema = doc.GetProperty("components").GetProperty("schemas").GetProperty(reference.GetString()!.Split('/')[^1]);
            var fields = schema.GetProperty("properties");
            Assert.True(fields.TryGetProperty(correct, out _));
            Assert.False(fields.TryGetProperty(removed, out _));
        }
    }

    private sealed class FixedSource(params Agent[] agents) : IAgentSource
    {
        public Task<IReadOnlyList<Agent>> GetAgentsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<Agent>>(agents);
    }
}
