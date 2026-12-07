using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Streaik.Mcp.Hosting;

namespace Streaik.Agents.AspNetCore;

public static partial class SharePointRuntimeMcp
{
    public const string Path = "/sharepointruntime";
    private const string Name = "SharePointRuntime";
    private const string Title = "Agent Framework SharePoint Runtime";
    private const string Description = "Run Agent Framework agents from SharePoint files.";
    private const string Version = "1.0.0";

    public static void MapStreaikSharePointRuntimeMcp(this WebApplication app, string authorizationPolicy,
        string? corsPolicy = null, string? darkIcon = null, string? lightIcon = null, bool enableWorkflows = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationPolicy);
        if (!app.Services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(SharePointRuntimeFiles))) return;

        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        tools.Add(McpServerTool.Create(typeof(SharePointRuntimeMcp).GetMethod(nameof(Ask), BindingFlags.NonPublic | BindingFlags.Static)!));
        if (enableWorkflows)
            tools.Add(McpServerTool.Create(typeof(SharePointRuntimeMcp).GetMethod(nameof(RunWorkflow), BindingFlags.NonPublic | BindingFlags.Static)!));
        var icons = new List<Icon>();
        if (!string.IsNullOrWhiteSpace(darkIcon)) icons.Add(new() { Source = darkIcon, Theme = "dark" });
        if (!string.IsNullOrWhiteSpace(lightIcon)) icons.Add(new() { Source = lightIcon, Theme = "light" });
        var server = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["$schema"] = McpDiscovery.ServerSchema,
            ["name"] = Name,
            ["title"] = Title,
            ["description"] = Description,
            ["version"] = Version,
            ["icons"] = icons,
            ["remotes"] = new[] { new { type = "streamable-http" } },
        }, McpJsonUtilities.DefaultOptions);
        app.MapStreaikMcpTransport(Path, server, (http, session, _) =>
        {
            // Preserve the legacy case-sensitive implementation name, derived from the serving host.
            var host = string.Join('.', http.Request.Host.ToString().Split('.').Reverse());
            session.ServerInfo = new Implementation { Name = $"{host}/{Name}", Title = Title, Version = Version };
            session.ToolCollection = tools;
            return Task.CompletedTask;
        }, authorizationPolicy, corsPolicy);
    }

    [Description("Ask an AI agent by SharePoint agent.json file.")]
    [McpServerTool(Title = "Ask an AI agent", Name = "agent_sharepoint_runtime_ask", Idempotent = false, ReadOnly = false, OpenWorld = true)]
    private static async Task<CallToolResult> Ask(
        [Description("Sharepoint or OneDrive link of the agent json file")] string agentJsonFileUrl,
        string task, IServiceProvider services, RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(task)) throw new McpException("Supply a task for the agent.");
        var http = Caller(services);
        var agent = await LoadAgentAsync(http, services.GetRequiredService<SharePointRuntimeFiles>(), agentJsonFileUrl, cancellationToken);
        var messages = new[] { new ChatMessage(ChatRole.User, task) };
        var result = await Observe(RunAgentAsync(http, agent, messages, cancellationToken), new ProgressWriter(requestContext), cancellationToken)
            .ToAgentResponseAsync(cancellationToken);
        return new CallToolResult { StructuredContent = JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web) };
    }

    private static HttpContext Caller(IServiceProvider services) => services.GetRequiredService<IHttpContextAccessor>().HttpContext
        ?? throw new McpException("The runtime requires a signed-in user.");

    private static async Task<Agent> LoadAgentAsync(HttpContext http, SharePointRuntimeFiles files, string link, CancellationToken ct)
    {
        var bytes = await files.ReadAsync(http, link, ct);
        try
        {
            // SharePoint can contain a UTF-8 BOM, as accepted by the original StreamReader.
            var json = bytes.AsSpan();
            if (json.StartsWith(Encoding.UTF8.Preamble)) json = json[Encoding.UTF8.Preamble.Length..];
            var agent = SharePointAgentImport.Read(json);
            AgentRuntime.Validate(agent);
            return agent;
        }
        catch (JsonException) { throw new McpException("Failed to parse Agent JSON file."); }
        catch (AgentRequestException error) { throw new McpException(error.Message); }
    }

    private static async IAsyncEnumerable<AgentResponseUpdate> RunAgentAsync(HttpContext http, Agent agent,
        IReadOnlyList<ChatMessage> messages, [EnumeratorCancellation] CancellationToken ct)
    {
        var services = http.RequestServices;
        var runtime = services.GetRequiredService<AgentRuntime>();
        var credentials = services.GetRequiredService<IAgentGatewayHeaders>();
        var singleProvider = AgentRuntime.PotentialProviders(agent).Concat(AgentRuntime.SkillProviders(agent))
            .Concat(AgentRuntime.SearchProviders(agent)).Distinct(StringComparer.Ordinal).Take(2).Count() == 1;
        async ValueTask<IReadOnlyDictionary<string, string>?> HeadersFor(Agent definition, AgentModel model, bool optional)
        {
            try { return await credentials.GetHeadersAsync(http, definition.ForModel(model), singleProvider, ct); }
            catch (AgentGatewayAuthenticationException) when (optional && !ct.IsCancellationRequested) { return null; }
        }

        IReadOnlyList<AgentRunTarget> targets;
        try
        {
            targets = await runtime.ResolveTargetsAsync([agent], messages, HeadersFor, ct);
        }
        catch (AgentRequestException error) { throw new McpException(error.Message); }
        catch (AgentGatewayAuthenticationException) { throw new McpException("The agent gateway could not authorize this run."); }
        // No approval response is supplied by this MCP contract. An approval-required call must never be auto-approved.
        await foreach (var update in runtime.StreamResolvedAsync(targets[0], messages, null, ct)) yield return update;
    }

    private static async IAsyncEnumerable<AgentResponseUpdate> Observe(IAsyncEnumerable<AgentResponseUpdate> updates,
        ProgressWriter progress, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var update in updates.WithCancellation(ct))
        {
            await progress.WriteAsync(update, ct);
            yield return update;
        }
    }

    private sealed class ProgressWriter(RequestContext<CallToolRequestParams> request)
    {
        private int progress = 1;
        private readonly Dictionary<(string, bool), StringBuilder> buffers = new();

        internal async Task WriteAsync(AgentResponseUpdate update, CancellationToken ct)
        {
            if (request.Params?.ProgressToken is { } token)
            {
                var id = string.IsNullOrWhiteSpace(update.MessageId) ? update.ResponseId ?? "response" : update.MessageId;
                foreach (var item in update.Contents)
                {
                    var delta = item switch { TextContent text => text.Text, TextReasoningContent reasoning => reasoning.Text, _ => null };
                    if (string.IsNullOrEmpty(delta)) continue;
                    var key = (id, item is TextReasoningContent);
                    if (!buffers.TryGetValue(key, out var buffer)) buffers[key] = buffer = new();
                    buffer.Append(delta);
                    await request.Server.SendNotificationAsync("notifications/progress", new ProgressNotificationParams
                    {
                        ProgressToken = token,
                        Progress = new ProgressNotificationValue { Progress = progress++, Message = buffer.ToString() },
                    }, cancellationToken: ct);
                }
            }
        }
    }
}
