using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Streaik.Tools;

namespace Streaik.Agents;

public sealed partial class AgentRuntime(HttpClient gateway, HostedToolAccess? hostedAccess = null)
{
    public static string GetProvider(Agent agent) => GetProvider(HasId(agent.Model) ? agent.Model : ConfiguredModels(agent).FirstOrDefault());

    /// <summary>Lists the providers of the agent's configured models, without resolving a runtime target.</summary>
    public static string[] GetModelProviders(Agent agent) => ConfiguredModels(agent).Append(agent.Model)
        .Select(model => ModelProvider(model?.Id)).OfType<string>().Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal).ToArray();

    internal static string GetProvider(AgentModel? model) => ModelProvider(model?.Id)
        ?? throw new AgentRequestException("The agent's 'model.id' must be a gateway model ID in 'provider/model' form.");

    private static string? ModelProvider(string? id)
    {
        var separator = id?.IndexOf('/') ?? -1;
        if (id is null || separator < 1 || separator == id.Length - 1 || id[separator + 1] == '/'
            || id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            || id[..separator].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            return null;

        return id[..separator].ToLowerInvariant();
    }

    internal static void Validate(Agent agent)
    {
        if (string.IsNullOrWhiteSpace(agent.Name))
            throw new AgentRequestException("The agent's 'name' is required.");
        var models = ConfiguredModels(agent);
        if (models.Length == 0) _ = GetProvider((AgentModel?)null);
        foreach (var model in models) _ = GetProvider(model);
        if (HasId(agent.Model)) _ = GetProvider(agent.Model);
        if (models.All(model => model.Type == "decision") && agent.Model is not { Id.Length: > 0, Type: not "decision" })
            throw new AgentRequestException("An agent needs an answer model; decision models only select an answer model.");
        var transport = GetTransport(agent);
        var tools = AgentHostedTools.Read(agent);
        if (transport != Agent.DefaultTransport && tools.NativeMcp.Length != 0)
            throw NativeGatewayProtocol.Unsupported("Provider-executed MCP and its approval continuation require the Responses transport.");
    }

    internal static string GetTransport(Agent agent) => agent.Transport switch
    {
        null or "responses" or Agent.DefaultTransport or "/v1/responses" => Agent.DefaultTransport,
        MessagesGatewayProtocol.Path or "/v1/messages" => MessagesGatewayProtocol.Path,
        ChatCompletionsGatewayProtocol.Path or "/v1/chat/completions" => ChatCompletionsGatewayProtocol.Path,
        _ => throw new AgentRequestException("Unsupported agent 'transport'. Use 'v1/responses', 'v1/messages', or 'v1/chat/completions'.", "unsupported_transport")
    };

    public async Task<AgentResponse> RunAsync(Agent definition, IEnumerable<ChatMessage> messages,
        IReadOnlyDictionary<string, string>? gatewayHeaders = null, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Validate(definition);
        var history = messages.ToList();
        var targets = await ResolveTargetsAsync([definition], history, (_, _, _) => ValueTask.FromResult<IReadOnlyDictionary<string, string>?>(gatewayHeaders ?? EmptyHeaders), cancellationToken);
        return await RunResolvedAsync(targets[0], history, options, cancellationToken);
    }

    public async IAsyncEnumerable<AgentResponseUpdate> StreamAsync(Agent definition, IEnumerable<ChatMessage> messages,
        IReadOnlyDictionary<string, string>? gatewayHeaders = null, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Validate(definition);
        var history = messages.ToList();
        var targets = await ResolveTargetsAsync([definition], history, (_, _, _) => ValueTask.FromResult<IReadOnlyDictionary<string, string>?>(gatewayHeaders ?? EmptyHeaders), cancellationToken);
        await foreach (var update in StreamResolvedAsync(targets[0], history, options, cancellationToken)) yield return update;
    }

    internal async Task<AgentResponse> RunResolvedAsync(AgentRunTarget target, IEnumerable<ChatMessage> messages, ChatOptions? options,
        CancellationToken cancellationToken, AgentMcpApprovals? approvals = null, AgentRunAccounting? accounting = null, bool standardProtocol = false,
        AgentMcpForms? forms = null)
    {
        await using var turn = await OpenToolsAsync(target, cancellationToken, !standardProtocol && approvals is not null, forms is not null);
        return await CreateAgent(target, turn, accounting: accounting, approvals: approvals, standardProtocol: standardProtocol, forms: forms).RunAsync(messages,
            options: options is null ? null : new ChatClientAgentRunOptions(options), cancellationToken: cancellationToken);
    }

    internal async IAsyncEnumerable<AgentResponseUpdate> StreamResolvedAsync(AgentRunTarget target, IEnumerable<ChatMessage> messages, ChatOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken, AgentMcpApprovals? approvals = null, bool reportHostedActivity = false,
        AgentRunAccounting? accounting = null, bool standardProtocol = false, AgentMcpForms? forms = null, bool reportMcpContext = false)
    {
        await using var turn = await OpenToolsAsync(target, cancellationToken, !standardProtocol && approvals is not null, forms is not null);
        await foreach (var update in CreateAgent(target, turn, accounting: accounting, approvals: approvals, reportHostedActivity: reportHostedActivity,
            standardProtocol: standardProtocol, forms: forms, reportMcpContext: reportMcpContext).RunStreamingAsync(messages,
            options: options is null ? null : new ChatClientAgentRunOptions(options), cancellationToken: cancellationToken)) yield return update;
    }

    private ChatClientAgent CreateAgent(AgentRunTarget target, HostedToolTurn? turn, ChatOptions? defaults = null, AgentRunAccounting? accounting = null,
        AgentMcpApprovals? approvals = null, bool reportHostedActivity = false, bool standardProtocol = false, string? agentId = null, AgentMcpForms? forms = null,
        bool reportMcpContext = false)
    {
        var definition = target.Definition;
        var transport = GetTransport(definition);
        var responseFormat = AgentStructuredOutput.Read(definition.ResponseFormat);
        if (!standardProtocol && approvals is not null && GetTransport(definition) != Agent.DefaultTransport &&
            ResourceReadDefinition.ExecutableTools(target.Tools.Server).OfType<ApprovableHostedToolDefinition>().Any(tool => tool.RequireApproval is not McpApprovalPolicy.Never))
            throw NativeGatewayProtocol.Unsupported("Approval-enabled gateway tools require the Responses transport. Use 'never' to run them without a prompt.");
        var fileRead = target.Tools.Client.OfType<FileReadDefinition>().Any();
        var extraction = target.Tools.Client.OfType<ExtractionDefinition>().SingleOrDefault();
        IChatClient client = transport switch
        {
            Agent.DefaultTransport => new ResponsesChatClient(gateway, target.Model, target.Headers, defaults, accounting,
                turn, target.Tools.Server, target.Tools.NativeMcp, approvals, reportHostedActivity, standardProtocol, target.Tools.LocalWait, forms, responseFormat, reportMcpContext,
                fileRead && extraction is null),
            MessagesGatewayProtocol.Path => new NativeGatewayChatClient(new MessagesGatewayProtocol(GetProvider(target.Model) == "anthropic", responseFormat), gateway, target, defaults,
                accounting, turn, approvals?.Execution, reportHostedActivity, forms, reportMcpContext),
            ChatCompletionsGatewayProtocol.Path => new NativeGatewayChatClient(new ChatCompletionsGatewayProtocol(responseFormat), gateway, target, defaults,
                accounting, turn, approvals?.Execution, reportHostedActivity, forms, reportMcpContext),
            _ => throw new InvalidOperationException("Agent transport was not registered.")
        };
        if (fileRead || extraction is not null)
            client = new ExtractionClient(client, new AttachmentExtraction(extraction, target.Model.Id!,
                (request, ct) => ExtractAsync(target, request, accounting, ct), fileRead), extraction is not null);
        var agentOptions = standardProtocol ? defaults?.Clone() ?? new ChatOptions() : new ChatOptions();
        agentOptions.Instructions = definition.Instructions;
        return new ChatClientAgent(client, new ChatClientAgentOptions
        {
            Id = agentId, Name = definition.Name, Description = definition.Description,
            ChatOptions = agentOptions
        });
    }
}
