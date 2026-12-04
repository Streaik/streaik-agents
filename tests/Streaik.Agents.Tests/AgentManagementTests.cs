using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Azure;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Agents.Blob;
using FixtureContainer = Streaik.Agents.Tests.AgentCatalogTests.FixtureContainer;

namespace Streaik.Agents.Tests;

public sealed class AgentManagementTests
{
    private const string Collection = "/api/agents";
    private const string Item = Collection + "/Shared%2FReview%2520agent";
    private const string Legacy = "team/manual/aGeNt.JsOn";
    private const string Outside = "team-other/outside/Agent.json";

    [Fact]
    public async Task Compact_management_list_shares_the_snapshot_and_never_returns_definitions()
    {
        var storage = new FixtureContainer();
        storage.Files[Legacy] = """{"name":"Shared","instructions":"Full definition only","model":{"id":"openai/test"}}""";
        await using var host = await StartAsync(storage);
        var token = TestAgentHost.Token("alice");
        var compact = await ReadAsync(host, Collection + "?namesOnly=true", token);
        Assert.Equal("list", compact["object"]!.GetValue<string>());
        var item = Assert.Single(compact["data"]!.AsArray())!.AsObject();
        Assert.Equal("Shared", item["name"]!.GetValue<string>());
        Assert.Single(item);
        var full = await ReadAsync(host, Collection, token);
        Assert.Equal("Full definition only", full["data"]![0]!["instructions"]!.GetValue<string>());
        await ReadAsync(host, "/v1/models", token);
        await ReadAsync(host, Collection + "/Shared", token);
        Assert.Equal(1, storage.Listings);
        Assert.Equal(1, storage.Downloads);

        using var response = await SendAsync(host, HttpMethod.Post, Collection + "/Shared", token,
            """{"name":"Shared","instructions":"New","model":{"id":"openai/test"}}""");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, storage.Downloads); // The fresh write listing only needed the ETag.
        var updated = await ReadAsync(host, "/v1/models/Shared", token);
        Assert.Equal("New", updated["agent"]!["instructions"]!.GetValue<string>());
        Assert.Equal(2, storage.Downloads);
        await ReadAsync(host, Collection, token);
        Assert.Equal(2, storage.Downloads);
    }

    [Fact]
    public async Task Callers_with_the_delegated_scope_can_manage_the_same_blob_agents()
    {
        var storage = new FixtureContainer();
        storage.Files[Legacy] = """{"name":"OpenAIAgent","description":"Override","model":{"id":"openai/test"}}""";
        storage.Files[Outside] = """{"name":"Outside","model":{"id":"openai/test"}}""";
        await using var host = await StartAsync(storage);
        var alice = TestAgentHost.Token("alice");
        var bob = TestAgentHost.Token("bob");

        var original = await ReadAsync(host, "/v1/models/OpenAIAgent", alice);
        Assert.Equal("Override", original["description"]!.GetValue<string>());
        var initial = await ReadAsync(host, Collection, alice);
        Assert.Equal("OpenAIAgent", Assert.Single(initial["data"]!.AsArray())!["name"]!.GetValue<string>());

        const string definition = """
            {"name":"Shared/Review%20agent","instructions":"First draft","custom":{"keep":true},
             "model":{"id":"openai/test","providerHeaders":{"x-openai-key":"hidden-value","OpenAI-Beta":"sample"}}}
            """;
        using var created = await SendAsync(host, HttpMethod.Post, Collection, alice, definition);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(Item, created.Headers.Location!.OriginalString);
        Assert.DoesNotContain("hidden-value", await created.Content.ReadAsStringAsync());
        var read = await ReadAsync(host, Item, bob);
        Assert.Equal("Shared/Review%20agent", read["name"]!.GetValue<string>());
        Assert.True(read["custom"]!["keep"]!.GetValue<bool>());
        Assert.Null(read["model"]!["providerHeaders"]!["x-openai-key"]);
        Assert.Equal("sample", read["model"]!["providerHeaders"]!["OpenAI-Beta"]!.GetValue<string>());
        Assert.Equal("First draft", (await ReadAsync(host, Item.Replace(Collection, "/v1/models"), bob))["agent"]!["instructions"]!.GetValue<string>());

        using var conflict = await SendAsync(host, HttpMethod.Post, Collection, bob, definition.Replace("Shared/Review", "shared/review"));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var updated = await SendAsync(host, HttpMethod.Post, Item, bob,
            """{"name":"Shared/Review%20agent","instructions":"Replacement","model":{"id":"openai/next"}}""");
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Null((await ReadAsync(host, Item, alice))["custom"]);
        var updatedModel = await ReadAsync(host, Item.Replace(Collection, "/v1/models"), alice);
        Assert.Equal("Replacement", updatedModel["agent"]!["instructions"]!.GetValue<string>());

        using var updatedLegacy = await SendAsync(host, HttpMethod.Post, Collection + "/openaiagent", bob,
            """{"name":"OpenAIAgent","description":"Changed in place","model":{"id":"openai/test"}}""");
        Assert.Equal(HttpStatusCode.OK, updatedLegacy.StatusCode);
        Assert.Contains("Changed in place", storage.Files[Legacy]);
        using var deleted = await SendAsync(host, HttpMethod.Delete, Item, bob);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var missing = await SendAsync(host, HttpMethod.Get, Item.Replace(Collection, "/v1/models"), alice);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var deletedLegacy = await SendAsync(host, HttpMethod.Delete, Collection + "/OpenAIAgent", alice);
        Assert.Equal(HttpStatusCode.NoContent, deletedLegacy.StatusCode);
        Assert.Equal(Outside, Assert.Single(storage.Files).Key);
        using var bundledNotManaged = await SendAsync(host, HttpMethod.Get, Collection + "/OpenAIAgent", bob);
        Assert.Equal(HttpStatusCode.NotFound, bundledNotManaged.StatusCode);
        Assert.Equal("OpenAIAgent", (await ReadAsync(host, "/v1/models/openaiagent", bob))["id"]!.GetValue<string>());
        Assert.Empty(host.Gateway.Calls);
    }

    [Fact]
    public async Task Management_rejects_unauthorized_invalid_and_missing_requests()
    {
        var storage = new FixtureContainer();
        await using var host = await StartAsync(storage);
        const string item = Collection + "/Missing";
        const string definition = """{"name":"Missing","model":{"id":"openai/test"}}""";
        var wrongScope = TestAgentHost.Token("alice", "wrong_scope");
        foreach (var (method, path) in new[] { (HttpMethod.Get, Collection), (HttpMethod.Post, Collection),
            (HttpMethod.Get, item), (HttpMethod.Post, item), (HttpMethod.Delete, item) })
        {
            using var anonymous = await SendAsync(host, method, path, body: method == HttpMethod.Post ? definition : null);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            using var forbidden = await SendAsync(host, method, path, wrongScope, method == HttpMethod.Post ? definition : null);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        }
        Assert.Equal(0, storage.Listings);
        var token = TestAgentHost.Token("alice");
        foreach (var body in new[] { "{", "null", "{}", """{"name":"Missing"}""", definition.Replace("openai/test", "invalid"),
            definition.Replace("Missing", ".."), definition[..^1] + ",\"mcpServers\":{}}" })
        {
            using var invalid = await SendAsync(host, HttpMethod.Post, Collection, token, body);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var wrongType = await SendAsync(host, HttpMethod.Post, Collection, token, definition, "text/plain");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, wrongType.StatusCode);
        using var rename = await SendAsync(host, HttpMethod.Post, item, token, definition.Replace("Missing", "Other"));
        Assert.Equal(HttpStatusCode.BadRequest, rename.StatusCode);
        using var update = await SendAsync(host, HttpMethod.Post, item, token, definition);
        Assert.Equal(HttpStatusCode.NotFound, update.StatusCode);
        using var delete = await SendAsync(host, HttpMethod.Delete, item, token);
        Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
        Assert.Empty(storage.Files);
    }

    [Fact]
    public async Task Ambiguous_names_and_concurrent_changes_do_not_overwrite_blobs()
    {
        const string original = """{"name":"Existing","description":"First","model":{"id":"openai/test"}}""";
        const string item = Collection + "/existing";
        var storage = new FixtureContainer();
        storage.Files[Legacy] = original;
        storage.Files["team/duplicate/Agent.json"] = original;
        await using var host = await StartAsync(storage);
        var token = TestAgentHost.Token("alice");
        using var ambiguous = await SendAsync(host, HttpMethod.Delete, item, token);
        Assert.Equal(HttpStatusCode.Conflict, ambiguous.StatusCode);
        Assert.Equal(2, storage.Files.Count);
        storage.Files.Remove("team/duplicate/Agent.json");
        var externalEdit = original.Replace("First", "External");
        storage.BeforeWrite = () => storage.Files[Legacy] = externalEdit;
        using var update = await SendAsync(host, HttpMethod.Post, item, token, original.Replace("First", "Second"));
        Assert.Equal(HttpStatusCode.Conflict, update.StatusCode);
        Assert.Equal(externalEdit, Assert.Single(storage.Files).Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unavailable_storage_returns_a_sanitized_error(bool missingContainer)
    {
        await using var host = await StartAsync(new FixtureContainer { ContainerExists = !missingContainer,
            Failure = missingContainer ? null : new RequestFailedException(500, "private storage error") });
        using var response = await SendAsync(host, HttpMethod.Get, Collection, TestAgentHost.Token("alice"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var error = await response.Content.ReadAsStringAsync();
        Assert.Contains("agent_catalog_unavailable", error);
        Assert.DoesNotContain("private storage error", error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Azure_without_blob_and_header_auth_do_not_map_management_routes(bool azure)
    {
        await using var host = await TestAgentHost.StartAsync(azure);
        using var response = await SendAsync(host, HttpMethod.Get, Collection, azure ? TestAgentHost.Token("alice") : "test-key");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static Task<TestAgentHost> StartAsync(FixtureContainer storage) => TestAgentHost.StartAsync(azure: true,
        configureServices: services =>
        {
            services.AddSingleton(new BlobAgentSource(storage, "team"));
            services.AddSingleton<IAgentSource>(service => service.GetRequiredService<BlobAgentSource>());
        });

    private static async Task<JsonNode> ReadAsync(TestAgentHost host, string path, string token)
    {
        using var response = await SendAsync(host, HttpMethod.Get, path, token);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    private static async Task<HttpResponseMessage> SendAsync(TestAgentHost host, HttpMethod method, string path,
        string? token = null, string? body = null, string mediaType = "application/json")
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, mediaType);
        return await host.Client.SendAsync(request);
    }
}
