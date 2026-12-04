using System.Text.Json;
using System.Text.Json.Nodes;
using Azure;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Streaik.Agents.AspNetCore;
using Streaik.Agents.Blob;

namespace Streaik.Agents.AzureAuth;

internal static class AgentManagementEndpoints
{
    private const string CollectionPath = "/api/agents";

    public static void MapBlobAgentManagement(this IEndpointRouteBuilder endpoints)
    {
        var agents = endpoints.MapGroup(CollectionPath).WithTags("Agents");
        CommonResponses(agents.MapGet("", ListAsync)).WithName("ListBlobAgents")
            .WithDescription("List shared agent definitions stored in the configured blob container. Credential fields are omitted. Set namesOnly=true to return just the name of each agent.")
            .Produces<AgentManagementList>();
        CommonResponses(agents.MapPost("", CreateAsync)).WithName("CreateBlobAgent")
            .WithDescription("Create an agent from a full definition. Its name must be unique among blob agents (case-insensitive).")
            .Accepts<Agent>("application/json").Produces<Agent>(201)
            .Produces<AgentManagementError>(400).Produces<AgentManagementError>(409).Produces(415)
            .AddOpenApiOperationTransformer(DescribeDefinitionAsync);

        var agent = agents.MapGroup("/{name}");
        ItemResponses(agent.MapGet("", RetrieveAsync)).WithName("RetrieveBlobAgent")
            .WithDescription("Get a blob agent by its case-insensitive definition name. Credential fields are omitted.")
            .Produces<Agent>();
        ItemResponses(agent.MapPost("", UpdateAsync)).WithName("UpdateBlobAgent")
            .WithDescription("Replace an existing blob agent's full definition. The body name must match the URL name. Omitted fields are removed.")
            .Accepts<Agent>("application/json").Produces<Agent>()
            .Produces<AgentManagementError>(400).Produces(415)
            .AddOpenApiOperationTransformer(DescribeDefinitionAsync);
        ItemResponses(agent.MapDelete("", DeleteAsync)).WithName("DeleteBlobAgent")
            .WithDescription("Delete a blob agent. Bundled agent definitions are not affected.")
            .Produces(204);
    }

    private static RouteHandlerBuilder CommonResponses(RouteHandlerBuilder route)
        => route.Produces(401).Produces(403).Produces<AgentManagementError>(503);

    private static RouteHandlerBuilder ItemResponses(RouteHandlerBuilder route)
        => CommonResponses(route).Produces<AgentManagementError>(404).Produces<AgentManagementError>(409);

    private static Task DescribeDefinitionAsync(OpenApiOperation operation, OpenApiOperationTransformerContext _, CancellationToken ct)
    {
        if (operation.RequestBody?.Content?.TryGetValue("application/json", out var media) == true && media is OpenApiMediaType json)
            json.Example = JsonNode.Parse("""
                {"name":"GreetingAgent","instructions":"Reply with a brief greeting.","model":{"id":"openai/gpt-6-luna"}}
                """);
        if (operation.Responses?.TryGetValue("201", out var response) == true && response is OpenApiResponse created)
            (created.Headers ??= new Dictionary<string, IOpenApiHeader>())["Location"] = new OpenApiHeader
            {
                Description = "URL of the created agent.", Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            };
        return Task.CompletedTask;
    }

    private static Task<IResult> ListAsync(BlobAgentSource source, bool? namesOnly, CancellationToken ct) => RunAsync(async () =>
    {
        var agents = await source.ListDefinitionsAsync(ct);
        return namesOnly == true
            ? Results.Ok(new { @object = "list", data = agents.Select(agent => new { name = agent.Name }).ToArray() })
            : Results.Ok(new AgentManagementList(agents.Select(AgentModelEndpoints.PublishDefinition).ToArray()));
    });

    private static Task<IResult> RetrieveAsync(string name, HttpContext context, BlobAgentSource source, CancellationToken ct)
        => RunAsync(async () => await source.FindDefinitionAsync(ReadName(context, name), ct) is { } agent
            ? Results.Ok(AgentModelEndpoints.PublishDefinition(agent)) : NotFound());

    private static Task<IResult> CreateAsync(HttpContext context, BlobAgentSource source, CancellationToken ct)
        => WriteAsync(context, source, null, ct);

    private static Task<IResult> UpdateAsync(string name, HttpContext context, BlobAgentSource source, CancellationToken ct)
        => WriteAsync(context, source, ReadName(context, name), ct);

    private static Task<IResult> DeleteAsync(string name, HttpContext context, BlobAgentSource source, CancellationToken ct)
        => RunAsync(async () => await source.DeleteAsync(ReadName(context, name), ct) ? Results.NoContent() : NotFound());

    private static Task<IResult> WriteAsync(HttpContext context, BlobAgentSource source, string? name, CancellationToken ct)
        => RunAsync(async () =>
        {
            if (!context.Request.HasJsonContentType()) return Error(415, "invalid_request", "Send the agent definition as JSON.");
            Agent? definition;
            try { definition = await context.Request.ReadFromJsonAsync<Agent>(ct); }
            catch (JsonException) { return Error(400, "invalid_request", "The agent definition is not valid JSON."); }
            if (definition is null) return Error(400, "invalid_request", "An agent definition is required.");

            if (name is not null)
                return Results.Ok(AgentModelEndpoints.PublishDefinition(await source.UpdateAsync(name, definition, ct)));

            var agent = await source.CreateAsync(definition, ct);
            var location = $"{context.Request.PathBase.ToUriComponent()}{CollectionPath}/{Uri.EscapeDataString(agent.Name!)}";
            return Results.Created(location, AgentModelEndpoints.PublishDefinition(agent));
        });

    private static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (AgentRequestException error)
        {
            return error.Code == "agent_not_found" ? NotFound() : Error(400, error.Code, error.Message);
        }
        catch (BlobAgentConflictException error) { return Error(409, "agent_conflict", error.Message); }
        catch (Exception error) when (error is RequestFailedException or AgentCatalogUnavailableException or JsonException)
        {
            return Error(503, "agent_catalog_unavailable", "The blob agent catalog is unavailable.");
        }
    }

    private static string ReadName(HttpContext context, string fallback)
    {
        // Decode the original path once, including names with slashes or a literal percent escape.
        var rawPath = context.Features.Get<IHttpRequestFeature>()?.RawTarget?.Split('?', 2)[0].TrimEnd('/');
        var start = rawPath?.LastIndexOf('/') ?? -1;
        return start < 0 ? fallback : Uri.UnescapeDataString(rawPath![(start + 1)..]);
    }

    private static IResult NotFound() => Error(404, "agent_not_found", "The named blob agent was not found.");
    private static IResult Error(int status, string code, string message)
        => Results.Json(new AgentManagementError(new(code, message)), statusCode: status);
}

internal sealed record AgentManagementList(IReadOnlyList<Agent> Data)
{
    public string Object => "list";
}

internal sealed record AgentManagementError(AgentManagementErrorDetail Error);
internal sealed record AgentManagementErrorDetail(string Code, string Message);
