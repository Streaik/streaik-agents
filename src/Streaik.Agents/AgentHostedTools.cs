using System.Net.Http.Headers;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Tools;

namespace Streaik.Agents;

internal sealed record AgentHostedTools(HostedToolDefinition[] Client, HostedToolDefinition[] Server, ResponseToolDefinition[] NativeMcp)
{
    internal WaitToolDefinition? LocalWait => Client.OfType<WaitToolDefinition>().SingleOrDefault();
    internal bool HasWait => Client.Concat(Server).Any(tool => tool is WaitToolDefinition);
    internal bool HasForms => Client.Concat(Server).OfType<McpToolDefinition>().Any(tool => tool.SupportsFormElicitation);

    internal static AgentHostedTools Read(Agent agent)
    {
        if (agent.AdditionalProperties?.Keys.Any(Agent.IsRemovedField) == true)
            throw new AgentRequestException("Configure MCP, skills, and plugins in 'tools', not as top-level agent properties.", "invalid_agent_tool");
        List<HostedToolDefinition> client = [], server = [];
        List<ResponseToolDefinition> native = [];
        foreach (var tool in agent.Tools ?? [])
        {
            if (tool.ValueKind != JsonValueKind.Object || !tool.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
                throw new AgentRequestException("An agent tool must be an object with a string 'type'.", "invalid_agent_tool");
            // Other/native tool types remain portable configuration, not agent-hosted descriptors.
            var kind = type.GetString();
            if (!HostedToolsJson.IsHostedKind(kind)) continue;
            try
            {
                Dictionary<string, JsonElement> fields = new(StringComparer.Ordinal);
                foreach (var field in tool.EnumerateObject())
                    if (!fields.TryAdd(field.Name, field.Value)) throw new JsonException("Duplicate hosted tool property.");
                if (kind == "mcp")
                {
                    // These old switches no longer control execution. Namespace is browser presentation metadata.
                    fields.Remove("disabled");
                    fields.Remove("required");
                    if (fields.Remove("namespace", out var grouping) && grouping.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
                        throw new JsonException("namespace must be a boolean.");
                }
                var destination = client;
                if (fields.Remove("execution", out var execution))
                {
                    if (kind == "mcp" && execution.ValueKind == JsonValueKind.String && execution.ValueEquals("provider"))
                    {
                        if (fields.ContainsKey("name")) throw new JsonException("A provider MCP descriptor cannot have a hosted name.");
                        fields.Remove("type");
                        native.Add(new() { Type = "mcp", Extra = fields });
                        continue;
                    }
                    if (execution.ValueKind == JsonValueKind.String && execution.ValueEquals("server")) destination = server;
                    else if (execution.ValueKind != JsonValueKind.String || !execution.ValueEquals("client"))
                        throw new JsonException("execution must be 'client' or 'server'.");
                }
                var descriptor = HostedToolsJson.Parse(JsonSerializer.SerializeToElement(fields));
                // A client clock belongs to the device, not to the agent runtime host.
                if (descriptor is not DateTimeToolDefinition || destination == server) destination.Add(descriptor);
            }
            catch (JsonException)
            {
                // Framework JSON errors can include user-supplied strings, so only report the descriptor type.
                throw new AgentRequestException($"Invalid '{kind}' tool descriptor. Use 'client' or 'server' for hosted tools, or 'provider' for native MCP.",
                    kind == "skills" ? "invalid_agent_skill" : "invalid_agent_tool");
            }
        }
        if (client.Concat(server).OfType<SkillDiscoveryDefinition>().Count(tool => tool.Allows(ToolCaller.Direct)) > 1)
            throw new AgentRequestException("Configure Skill Discovery once for direct calls, at either client or server execution.", "invalid_agent_tool");
        if (client.Concat(server).OfType<WaitToolDefinition>().Count() > 1)
            throw new AgentRequestException("Configure Wait at only one execution location.", "invalid_agent_tool");
        if (client.Concat(server).OfType<ExtractionDefinition>().Skip(1).Any())
            throw new AgentRequestException("Configure Extraction at only one execution location.", "invalid_agent_tool");
        if (client.Concat(server).OfType<FileReadDefinition>().Skip(1).Any())
            throw new AgentRequestException("Configure File read only once.", "invalid_agent_tool");
        if (client.OfType<AttachmentDirective>().Any() && server.OfType<AttachmentDirective>().Any())
            throw new AgentRequestException("File read and Extraction must use the same execution mode.", "invalid_agent_tool");
        if (client.Concat(server).OfType<ResourceReadDefinition>().Skip(1).Any())
            throw new AgentRequestException("Configure Read resources at only one execution location.", "invalid_agent_tool");
        if (NeedsWait(client) || NeedsWait(server))
            throw new AgentRequestException("Async tools need Wait at the same execution location.", "invalid_agent_tool");
        if (client.OfType<WaitToolDefinition>().Any() && (ResourceReadDefinition.ExecutableTools(server).Any() || native.Count != 0))
            throw new AgentRequestException("Agent-executed Wait cannot be combined with gateway or provider MCP tools.", "invalid_agent_tool");
        return new(client.ToArray(), server.ToArray(), native.ToArray());

        static bool NeedsWait(List<HostedToolDefinition> tools) => !tools.OfType<WaitToolDefinition>().Any() &&
            ResourceReadDefinition.ExecutableTools(tools).OfType<DeferredHostedToolDefinition>()
                .Any(tool => tool.Async && tool.Allows(ToolCaller.Direct));
    }
}

public sealed partial class AgentRuntime
{
    private const int SkillDownloadLimit = 16 * 1024 * 1024;

    internal static IEnumerable<string> SkillProviders(Agent agent) => AgentHostedTools.Read(agent).Client
        .OfType<SkillsToolDefinition>().Where(tool => tool.Allows(ToolCaller.Direct)).SelectMany(tool => tool.Skills)
        .OfType<SkillReference>().Select(reference => SkillRoute(reference).Provider);

    internal static IEnumerable<string> SearchModels(IEnumerable<HostedToolDefinition> tools) => ResourceReadDefinition.ExecutableTools(tools)
        .Concat(tools.OfType<ExtractionDefinition>())
        .Select(tool => tool switch { ToolSearchDefinition search => search.Model, ResourceSearchDefinition search => search.Model,
            SkillDiscoveryDefinition discovery => discovery.Model, ExtractionDefinition extraction => extraction.Model, _ => null })
        .OfType<string>().Distinct(StringComparer.Ordinal);

    // The agent executes only direct tools locally. A delegated selector may also run in a gateway program.
    internal static IEnumerable<string> SearchModels(AgentHostedTools tools) =>
        SearchModels(tools.Client.Where(tool => tool.Allows(ToolCaller.Direct))).Concat(SearchModels(tools.Server)).Distinct(StringComparer.Ordinal);

    internal static IEnumerable<string> SearchProviders(Agent agent) =>
        SearchModels(AgentHostedTools.Read(agent)).Select(model => model[..model.IndexOf('/')]);

    private static (string Provider, string Path) SkillRoute(SkillReference reference)
    {
        if (reference.SkillId.Split('/') is not [var provider, var id] || provider.Length == 0
            || provider.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-'))
            || string.IsNullOrWhiteSpace(id) || id is "." or ".." || id.Any(c => char.IsControl(c) || c == '\\'))
            throw new AgentRequestException("A referenced skill_id must be in 'provider/skill' form.", "invalid_agent_skill");
        var path = $"v1/skills/{provider}/{Uri.EscapeDataString(id)}";
        if (reference.Version is { } version) path += $"/versions/{Uri.EscapeDataString(version)}";
        return (provider, path + "/content");
    }

    private async ValueTask<Stream> DownloadSkillAsync(string path, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        AddHeaders(request, headers);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/zip"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(gateway.Timeout);
        using var response = await gateway.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/zip", StringComparison.OrdinalIgnoreCase)
            || response.Content.Headers.ContentLength > SkillDownloadLimit)
            throw new InvalidOperationException("The gateway did not return a skill ZIP within the size limit.");

        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        var zip = new MemoryStream();
        try
        {
            var buffer = new byte[81920];
            for (int read; (read = await body.ReadAsync(buffer.AsMemory(), timeout.Token)) != 0;)
            {
                if (zip.Length + read > SkillDownloadLimit) throw new InvalidOperationException("The gateway skill ZIP exceeds 16 MiB.");
                zip.Write(buffer, 0, read);
            }
            zip.Position = 0;
            return zip;
        }
        catch { zip.Dispose(); throw; }
    }

    private async Task<HostedToolTurn?> OpenToolsAsync(AgentRunTarget target, CancellationToken ct, bool enforceBuiltInApprovals = false, bool interactiveForms = false)
    {
        if (target.Tools.HasForms && !interactiveForms)
            throw new AgentRequestException("Hosted MCP form elicitation requires an interactive single-agent endpoint.", "unsupported_agent_tool");
        if (target.Tools.HasForms && (target.Tools.HasWait || target.Tools.Client.Concat(target.Tools.Server)
            .OfType<McpToolDefinition>().Any(tool => tool.SupportsFormElicitation && tool.AllowedCallers?.Contains(ToolCaller.Programmatic) == true)))
            throw new AgentRequestException("Hosted MCP form elicitation requires direct, interactive tools.", "unsupported_agent_tool");
        if (target.Tools.HasWait && ((GetTransport(target.Definition), GetProvider(target.Model)) is not
                ((Agent.DefaultTransport, "openai") or (MessagesGatewayProtocol.Path, "anthropic"))
            || target.Model.Id is "anthropic/agent" || target.Model.Id?.StartsWith("anthropic/agent/", StringComparison.Ordinal) == true))
            throw NativeGatewayProtocol.Unsupported("Wait requires native OpenAI Responses or Anthropic Messages.");
        var callable = target.Tools.Client.Where(tool => tool is not AttachmentDirective).ToArray();
        if (callable.Length == 0) return null;
        try { return await HostedToolFailure.RunAsync(() => HostedToolTurn.CreateAsync(callable, ToolCaller.Direct, new(hostedAccess?.AuthorizeMcp,
            hostedAccess?.ResolveSkill ?? target.ResolveSkill, hostedAccess?.CreateMcpHandler,
            hostedAccess?.ListSkills ?? (token => ListCatalogSkillsAsync(target.SkillCatalogHeaders, token)),
            hostedAccess?.ResolveDiscoveredSkill ?? (hostedAccess?.ListSkills is null ? null : hostedAccess.ResolveSkill) ??
            ((reference, token) =>
            {
                var (provider, path) = SkillRoute(reference);
                return DownloadSkillAsync(path, ScopeHeaders(target.SkillCatalogHeaders, new(StringComparer.Ordinal) { provider }), token);
            })), ct,
            defaultSearchModel: target.Model.Id, resolveSearchModel: (model, token) => ResolveHostedSearchAsync(target, model, token),
            enforceBuiltInApprovals: enforceBuiltInApprovals), ct); }
        catch (UnauthorizedAccessException) { throw new AgentRequestException("This agent is not authorized to use the configured MCP tools.", "agent_tool_not_authorized"); }
        catch (Exception error) when (error is InvalidDataException or JsonException)
        { throw new AgentRequestException("The agent tools include an invalid skill bundle or hosted configuration.", "invalid_agent_skill"); }
    }

    private async Task<SkillDiscoveryCatalog> ListCatalogSkillsAsync(IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var skills = new Dictionary<string, DiscoverableSkill>(StringComparer.Ordinal);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        string? after = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            for (var page = 0; page < 12; page++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "v1/skills?limit=50" + (after is null ? "" : "&after=" + Uri.EscapeDataString(after)));
                AddHeaders(request, headers);
                using var response = await gateway.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                var result = body.RootElement;
                if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) break;
                foreach (var item in data.EnumerateArray())
                {
                    if (String(item, "id") is not { Length: > 0 and <= 1025 } id || id.Count(c => c == '/') != 1 ||
                        String(item, "name") is not { } name || String(item, "description") is not { } description) continue;
                    if (skills.Count >= SkillDiscoveryCatalog.Limit) return new(skills.Values.ToArray(), true);
                    skills.TryAdd(id, new(id, name, description, String(item, "default_version")));
                }
                if (!result.TryGetProperty("has_more", out var more) || more.ValueKind != JsonValueKind.True) return new(skills.Values.ToArray());
                after = String(result, "last_id");
                if (after is not { Length: > 0 and <= 1025 } || !cursors.Add(after)) break;
            }
        }
        catch (Exception error) when (RoutingFailed(error, ct)) { }
        ct.ThrowIfCancellationRequested();
        return new(skills.Values.ToArray(), true);

        static string? String(JsonElement item, string field) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
