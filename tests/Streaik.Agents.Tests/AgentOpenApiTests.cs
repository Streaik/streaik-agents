using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Agents.Blob;

namespace Streaik.Agents.Tests;

public sealed class AgentOpenApiTests
{
    [Fact]
    public async Task Scalar_groups_the_same_operations_by_family_and_capability()
    {
        await using var host = await TestAgentHost.StartAsync();
        var family = (await host.Client.GetFromJsonAsync<JsonNode>("/openapi/v1.json"))!;
        var capability = (await host.Client.GetFromJsonAsync<JsonNode>("/openapi/capabilities.json"))!;

        Assert.Equal(new[] { "Anthropic", "OpenAI", "Vercel" }, family["tags"]!.AsArray()
            .Select(tag => tag!["name"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        Assert.Null(family["x-tagGroups"]);

        var groups = capability["x-tagGroups"]!.AsArray();
        Assert.Equal(new[] { "Chat", "LLM" }, groups.Select(group => group!["name"]!.GetValue<string>()));
        Assert.Equal(new[] { "Chat /v1", "Chat /api" }, Strings(groups[0]!["tags"]!));
        Assert.Equal("LLM /v1", Assert.Single(Strings(groups[1]!["tags"]!)));
        var displayNames = capability["tags"]!.AsArray().ToDictionary(tag => tag!["name"]!.GetValue<string>(),
            tag => tag!["x-displayName"]!.GetValue<string>());
        Assert.Equal(3, displayNames.Count);
        Assert.Equal("/v1", displayNames["Chat /v1"]);
        Assert.Equal("/api", displayNames["Chat /api"]);
        Assert.Equal("/v1", displayNames["LLM /v1"]);

        (string Path, string Method, string FamilyTag, string CapabilityTag)[] operations =
        [
            ("/v1/responses", "post", "OpenAI", "Chat /v1"),
            ("/v1/chat/completions", "post", "OpenAI", "Chat /v1"),
            ("/v1/messages", "post", "Anthropic", "Chat /v1"),
            ("/api/chat", "post", "Vercel", "Chat /api"),
            ("/v1/models", "get", "OpenAI", "LLM /v1"),
            ("/v1/models/{modelId}", "get", "OpenAI", "LLM /v1")
        ];
        Assert.Equal(operations.Length, family["paths"]!.AsObject().Count);
        foreach (var (path, method, familyTag, capabilityTag) in operations)
        {
            var familyOperation = family["paths"]![path]![method]!;
            // Without a summary, Scalar uses the route as the operation title, like the gateway.
            Assert.Null(familyOperation["summary"]);
            AssertTagAndRemove(familyOperation, familyTag);
            AssertTagAndRemove(capability["paths"]![path]![method]!, capabilityTag);
        }
        Assert.True(JsonNode.DeepEquals(family["paths"], capability["paths"]), "Only operation tags should differ.");
        Assert.True(JsonNode.DeepEquals(family["components"], capability["components"]), "Both views should use the same components.");

        var scalar = await host.Client.GetStringAsync("/scalar");
        Assert.Contains("By family", scalar);
        Assert.Contains("By capability", scalar);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("capabilities")]
    public async Task Both_documents_use_the_protocol_specific_workflow_fields(string documentName)
    {
        await using var host = await TestAgentHost.StartAsync();
        var document = (await host.Client.GetFromJsonAsync<JsonNode>($"/openapi/{documentName}.json"))!;
        var responses = document["paths"]!["/v1/responses"]!["post"]!;
        var chat = document["paths"]!["/api/chat"]!["post"]!;

        AssertWorkflowFields(responses, "workflow_type", "workflow_metadata", "workflowType", "workflowMetadata");
        AssertWorkflowFields(chat, "workflowType", "workflowMetadata", "workflow_type", "workflow_metadata");
        Assert.NotNull(chat["responses"]!["200"]!["content"]!["text/event-stream"]);
        Assert.NotNull(responses["responses"]!["200"]!["content"]!["application/json"]);
        Assert.NotNull(responses["responses"]!["200"]!["content"]!["text/event-stream"]);
        Assert.NotNull(document["components"]!["securitySchemes"]!["providerBearer"]);
        foreach (var (path, requiresMaxTokens) in new[] { ("/v1/chat/completions", false), ("/v1/messages", true) })
        {
            var operation = document["paths"]![path]!["post"]!;
            var request = operation["requestBody"]!["content"]!["application/json"]!;
            var schema = request["schema"]!;
            if (schema["$ref"] is { } reference) schema = document["components"]!["schemas"]![reference.GetValue<string>().Split('/')[^1]]!;
            if (requiresMaxTokens)
            {
                Assert.Contains("max_tokens", Strings(schema["required"]!));
                Assert.DoesNotContain("model", Strings(schema["required"]!));
            }
            var examples = request["examples"]!.AsObject();
            var example = examples["namedAgent"]!["value"]!;
            Assert.Equal("GreetingAgent", example["model"]!.GetValue<string>());
            Assert.Equal(requiresMaxTokens, example["max_tokens"] is not null);
            var workflow = examples["workflow"]!["value"]!;
            Assert.Null(workflow["model"]);
            Assert.Equal("sequential", workflow["workflow_type"]!.GetValue<string>());
            Assert.Equal(requiresMaxTokens, workflow["max_tokens"] is not null);
            var resume = examples["continueWorkflow"]!["value"]!;
            Assert.NotNull(resume["workflow_continuation"]);
            Assert.Equal(requiresMaxTokens, resume["max_tokens"] is not null);
            var responsesContent = operation["responses"]!["200"]!["content"]!;
            Assert.NotNull(responsesContent["application/json"]);
            Assert.NotNull(responsesContent["text/event-stream"]);
        }

        void AssertWorkflowFields(JsonNode operation, string type, string metadata, string alternateType, string alternateMetadata)
        {
            var request = operation["requestBody"]!["content"]!["application/json"]!;
            var example = request["examples"]!["workflow"]!["value"]!.AsObject();
            Assert.Equal("sequential", example[type]!.GetValue<string>());
            Assert.False(example.ContainsKey(alternateType));

            var schema = request["schema"]!;
            if (schema["$ref"] is { } reference) schema = document["components"]!["schemas"]![reference.GetValue<string>().Split('/')[^1]]!;
            var properties = schema["properties"]!.AsObject();
            Assert.False(properties.ContainsKey(alternateType));
            Assert.False(properties.ContainsKey(alternateMetadata));
            Assert.True(properties.ContainsKey(metadata));
            Assert.Equal("sequential", properties[type]!["default"]!.GetValue<string>());
            Assert.Equal(new[] { "sequential", "concurrent", "handoff", "groupchat", "magentic", "decisions" }, Strings(properties[type]!["enum"]!));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Azure_auth_documents_Entra_and_includes_management_only_with_blob_storage(bool withBlob)
    {
        await using var host = await TestAgentHost.StartAsync(azure: true, configureServices: services =>
        {
            if (withBlob) services.AddSingleton(new BlobAgentSource(new AgentCatalogTests.FixtureContainer()));
        });
        var scalar = await host.Client.GetStringAsync("/scalar");
        Assert.Contains("By family", scalar);
        Assert.Contains("By capability", scalar);

        foreach (var documentName in new[] { "v1", "capabilities" })
        {
            var document = (await host.Client.GetFromJsonAsync<JsonNode>($"/openapi/{documentName}.json"))!;
            var security = document["components"]!["securitySchemes"]!;
            Assert.Null(security["providerBearer"]);
            Assert.Equal("bearer", security["entraBearer"]!["scheme"]!.GetValue<string>());
            Assert.Contains("access_as_user", security["entraBearer"]!["description"]!.GetValue<string>());
            Assert.NotNull(Assert.Single(document["security"]!.AsArray())!["entraBearer"]);
            var paths = document["paths"]!;
            Assert.NotNull(paths["/v1/responses"]);
            Assert.DoesNotContain("provider API key", paths["/v1/responses"]!["post"]!["description"]!.GetValue<string>());
            Assert.Equal(documentName == "capabilities" ? "Model Context /v0.1" : "Model Context",
                Assert.Single(paths["/v0.1/servers"]!["get"]!["tags"]!.AsArray())!.GetValue<string>());
            if (documentName == "capabilities")
                Assert.Contains(document["x-tagGroups"]!.AsArray(), group => group!["name"]!.GetValue<string>() == "Model Context");

            var collection = paths["/api/agents"];
            var item = paths["/api/agents/{name}"];
            var capabilityGroup = document["x-tagGroups"]?.AsArray().Any(group => group!["name"]!.GetValue<string>() == "Agents") == true;
            Assert.Equal(withBlob && documentName == "capabilities", capabilityGroup);
            if (!withBlob)
            {
                Assert.Null(collection);
                Assert.Null(item);
                continue;
            }

            Assert.Equal(new[] { "get", "post" }, collection!.AsObject().Select(pair => pair.Key).Order(StringComparer.Ordinal));
            Assert.Equal(new[] { "delete", "get", "post" }, item!.AsObject().Select(pair => pair.Key).Order(StringComparer.Ordinal));
            Assert.NotNull(collection["post"]!["requestBody"]!["content"]!["application/json"]!["schema"]);
            Assert.NotNull(collection["post"]!["requestBody"]!["content"]!["application/json"]!["example"]!["model"]);
            Assert.NotNull(collection["post"]!["responses"]!["201"]!["headers"]!["Location"]);
            Assert.NotNull(item["post"]!["requestBody"]!["content"]!["application/json"]!["schema"]);
            Assert.NotNull(item["delete"]!["responses"]!["204"]);
            var tag = documentName == "v1" ? "Agents" : "Agents /api";
            Assert.Equal(tag, Assert.Single(Strings(item["post"]!["tags"]!)));
        }
    }

    private static void AssertTagAndRemove(JsonNode operation, string tag)
    {
        Assert.Equal(tag, Assert.Single(Strings(operation["tags"]!)));
        operation.AsObject().Remove("tags");
    }

    private static IEnumerable<string> Strings(JsonNode array) => array.AsArray().Select(item => item!.GetValue<string>());
}
