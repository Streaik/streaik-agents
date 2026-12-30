using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.AI;
using Streaik.Responses;
using Streaik.Tools;
using Streaik.Vercel.Models;

namespace Streaik.Agents.AspNetCore;

internal sealed record AgentInput(IReadOnlyList<Agent> Agents, AgentWorkflow Workflow,
    IReadOnlyList<ChatMessage> Messages, bool Stream, ChatOptions? Options = null, AgentBrowserTools? Browser = null,
    AgentMcpApprovals? Mcp = null, bool IncludeUsage = false, string? UiContinuationId = null)
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public static async Task<AgentInput> ParseAsync(JsonElement body, AgentCatalog catalog, bool ui, HttpContext context, CancellationToken cancellationToken)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new AgentRequestException("The request body must be a JSON object.");

        var chatFields = (AgentChatRequest.WorkflowTypeField, AgentChatRequest.WorkflowMetadataField);
        var responsesFields = (AgentResponsesRequest.WorkflowTypeField, AgentResponsesRequest.WorkflowMetadataField);
        var (typeField, metadataField) = ui ? chatFields : responsesFields;
        var (alternateTypeField, alternateMetadataField) = ui ? responsesFields : chatFields;
        RejectAlternateField(body, typeField, alternateTypeField);
        RejectAlternateField(body, metadataField, alternateMetadataField);

        RejectFields(body, "workflowFile", "workflow_file",
            "conversation", "previous_response_id", "tool_choice", "toolChoice");
        if (body.TryGetProperty("background", out var background) && background.ValueKind is not (JsonValueKind.False or JsonValueKind.Null)
            || body.TryGetProperty("store", out var store) && store.ValueKind is not (JsonValueKind.False or JsonValueKind.Null))
            throw new AgentRequestException("Only foreground, stateless runs are supported.");
        var chat = ui ? body.Deserialize<AgentChatRequest>(WebJson) : null;
        var responses = ui ? null : body.Deserialize<AgentResponsesRequest>(WebJson);
        AgentSelection selection = chat is not null ? chat : responses!;
        var agents = await ResolveAgentsAsync(catalog, selection.Model, selection.Models, selection.Agent, selection.Agents, cancellationToken);
        var workflow = AgentWorkflow.Validate(chat?.WorkflowType ?? responses?.WorkflowType,
            chat?.WorkflowMetadata ?? responses?.WorkflowMetadata, agents, typeField, metadataField);
        var nativeTools = agents.SelectMany(agent => AgentHostedTools.Read(agent).NativeMcp).ToArray();
        if (agents.Count != 1 && nativeTools.Length != 0)
            throw new AgentRequestException("Provider MCP approval is supported only in single-agent runs.");
        AgentMcpApprovals? mcp = null;
        if (agents.Count == 1)
        {
            var subject = McpResultReviews.Subject(context.User);
            var replayAgent = agents[0].ForToolReplay();
            var scope = subject is null ? null : Hash(new { subject, agent = replayAgent });
            var reviewScope = scope is not null && chat?.Id is { Length: > 0 and <= 256 } id ? Hash(new { scope, id }) : null;
            var services = context.RequestServices;
            var chatScope = chat?.Id is { Length: > 0 and <= 256 } chatId ? Hash(new { subject, chatId, agent = replayAgent }) : null;
            var signing = services.GetService<AgentToolApprovalSigning>();
            if (signing is not null && context.User.Identity?.IsAuthenticated == true && subject is null)
                throw new AgentRequestException("Tool approval signing is unavailable for this caller.");
            mcp = new AgentMcpApprovals(ui, scope, reviewScope, services.GetRequiredService<McpApprovalDecisions>(),
                services.GetRequiredService<McpResultReviews>(), nativeTools, new AgentExecutionApproval(chatScope,
                    signing is null ? null : new Streaik.Vercel.Security.ToolApprovalSigner(signing.Secret, subject), AgentHostedTools.Read(agents[0])));
        }

        if (chat is not null)
        {
            var browser = new AgentBrowserTools(context, chat, agents);
            var last = chat.Messages?.LastOrDefault();
            // UI Message Stream clients update a trailing assistant message in place when it is resumed.
            var continuationId = last is { Role: Role.assistant, Id.Length: > 0 } ? last.Id : null;
            return new AgentInput(agents, workflow, ValidateMessages(chat.Messages?.SelectMany(message => MapUiMessage(message, browser, mcp,
                ReferenceEquals(message, last)))),
                Stream: true, Options: browser.Options, Browser: browser, Mcp: mcp, UiContinuationId: continuationId);
        }

        var request = responses!;
        var options = new ChatOptions
        {
            MaxOutputTokens = request.MaxOutputTokens, Temperature = (float?)request.Temperature, TopP = (float?)request.TopP
        };
        if (request.Tools is { Length: > 0 } declarations)
        {
            if (agents.Count != 1 || declarations.Length > 128)
                throw new AgentRequestException("Responses function tools support up to 128 declarations in single-agent runs.");
            AgentProtocolInput.SetTools(options, declarations.Select(DeclareFunction).ToList(), ChatToolMode.Auto);
        }
        // Run instructions supplement, rather than replace, the selected agent's instructions.
        var history = MapResponseInput(request.Input, options.Tools?.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal));
        var replies = history.SelectMany(message => message.Contents.OfType<NativeResponseContent>())
            .Select(content => content.Item).OfType<ResponseMcpApprovalResponseItem>().ToArray();
        if (!string.IsNullOrWhiteSpace(request.Instructions))
            history.Insert(0, new ChatMessage(ChatRole.System, request.Instructions));
        if (request.MaxOutputTokens is <= 0)
            throw new AgentRequestException("'max_output_tokens' must be positive.");
        var validated = ValidateMessages(history);
        if (replies.Length > 0)
        {
            if (mcp is null) throw new AgentRequestException("MCP approval continuation is only supported in single-agent runs.");
            if (AgentRuntime.GetTransport(agents[0]) != Agent.DefaultTransport)
                throw NativeGatewayProtocol.Unsupported("Native MCP approval history requires the Responses transport.");
            mcp.ValidateNative(replies);
        }
        return new AgentInput(agents, workflow, validated, request.Stream == true, options, Mcp: mcp);
    }

    private static AITool DeclareFunction(ResponseToolDefinition? tool)
    {
        if (tool is not { Type: "function", Extra: { } fields }
            || fields.Keys.Any(key => key is not ("name" or "description" or "parameters" or "strict"))
            || fields.TryGetValue("strict", out var strict) && strict.ValueKind is not (JsonValueKind.False or JsonValueKind.Null))
            throw new AgentRequestException("Only non-strict function tools are supported.");
        string? Text(string key) => fields.GetValueOrDefault(key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
        return AgentProtocolInput.Declaration(Text("name"), Text("description"), fields.GetValueOrDefault("parameters"));
    }

    private static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, WebJson)));

    internal static async Task<IReadOnlyList<Agent>> ResolveAgentsAsync(AgentCatalog catalog, string? model,
        IReadOnlyList<string?>? models, Agent? agent, IReadOnlyList<Agent?>? inlineAgents, CancellationToken ct)
    {
        var agents = new List<Agent>();
        if (agent is not null) agents.Add(agent);
        foreach (var inline in inlineAgents ?? [])
            agents.Add(inline ?? throw new AgentRequestException("'agents' must contain agent definitions."));
        foreach (var inline in agents) AgentRuntime.Validate(inline);
        var names = models ?? [];
        if (model is not null) names = [.. names, model];
        agents.AddRange(await catalog.ResolveAsync(names, ct));
        if (agents.Count == 0)
            throw new AgentRequestException("Select at least one agent using 'model', 'models', 'agent', or 'agents'.");
        return agents;
    }

    internal static void RejectAlternateField(JsonElement body, string name, string alternate)
    {
        if (body.EnumerateObject().Any(field => field.Name.Equals(alternate, StringComparison.OrdinalIgnoreCase)))
            throw new AgentRequestException($"Use '{name}' on this endpoint, not '{alternate}'.");
    }

    private static void RejectFields(JsonElement body, params string[] names)
    {
        foreach (var property in body.EnumerateObject())
            if (property.Value.ValueKind != JsonValueKind.Null && names.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
                throw new AgentRequestException($"'{property.Name}' is not supported in v1.");
    }

    private static List<ChatMessage> ValidateMessages(IEnumerable<ChatMessage>? messages)
    {
        var history = messages?.Where(message => message.Contents.Count > 0).ToList() ?? [];
        if (!history.Any(HasUserInput))
            throw new AgentRequestException("Provide at least one user text message.");
        return history;
    }

    private static IEnumerable<ChatMessage> MapUiMessage(UIMessage? message, AgentBrowserTools browser, AgentMcpApprovals? mcp, bool active)
    {
        if (message?.Parts is null)
            throw new AgentRequestException("A chat message must include 'parts'.");
        if (browser.ReadAsyncReplay(message) is { } native)
        {
            foreach (var entry in native) yield return entry;
            yield break;
        }
        var role = message.Role switch
        {
            Role.assistant => ChatRole.Assistant,
            Role.system => ChatRole.System,
            Role.user => ChatRole.User,
            _ => throw new AgentRequestException("Unsupported chat message role.")
        };
        var content = new List<AIContent>();
        List<FunctionResultContent> browserResults = [];
        foreach (var part in message.Parts)
        {
            if (part is ToolInvocationPart browserCall && !AgentExecutionApproval.IsContinuation(browserCall) && !AgentMcpApprovals.IsReview(browserCall))
            {
                browserResults.Add(browser.Replay(message.Role, browserCall, content));
                continue;
            }
            if (part?.Type == "reasoning") continue;
            // The UI stores an invocation and its result in one part. Rebuild parallel calls as one assistant turn
            // followed by their results, not as alternating assistant/tool turns.
            content.AddRange(browserResults);
            browserResults.Clear();
            if (part?.Type == "step-start")
            {
                // The protocol adapters group calls and results within a message. Keep successive steps separate.
                if (content.Count > 0) yield return new ChatMessage(role, content);
                content = [];
            }
            else if (part is TextUIPart { Text: { } text }) content.Add(new TextContent(text));
            else if (part is FileUIPart file && role == ChatRole.User) content.Add(Attachment(file.Url, file.Filename, linkType: file.MediaType));
            else if (part is ToolInvocationPart decision && AgentExecutionApproval.IsContinuation(decision) && mcp?.Execution is not null)
            {
                if (active || Streaik.Vercel.Security.HostedToolContinuation.IsResult(decision)) content.Add(new AgentExecutionApproval.Decision(decision, message.Role));
            }
            else if (part is ToolInvocationPart review && AgentMcpApprovals.IsReview(review) && mcp is not null)
                content.Add(mcp.Replay(message.Role, review));
            else
                throw new AgentRequestException("Only text chat message parts are supported.");
        }
        content.AddRange(browserResults);
        if (content.Count > 0) yield return new ChatMessage(role, content);
    }

    internal static bool HasUserInput(ChatMessage message) => message.Role == ChatRole.User &&
        (!string.IsNullOrWhiteSpace(message.Text) || message.Contents.Any(part => part is DataContent or UriContent));

    internal static AIContent Attachment(string? data, string? name, string? rawType = null, string? linkType = null)
    {
        if (data is not null && !data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(data, UriKind.Absolute, out var url) && url.Scheme is "https" or "http" && url.UserInfo.Length == 0)
            return new UriContent(url, linkType ?? rawType ?? "application/octet-stream") { AdditionalProperties = new() { ["filename"] = name } };
        try
        {
            var file = AttachmentExtraction.Inline(data, rawType, name, raw: rawType is not null);
            return new DataContent(Convert.FromBase64String(((DecisionFileBytes)file.Data).Data), file.MediaType) { Name = name };
        }
        catch (Exception error) when (error is JsonException or FormatException or ArgumentException)
        { throw new AgentRequestException("Extraction requires valid inline attachments."); }
    }

    private static List<ChatMessage> MapResponseInput(ResponseInput? input, HashSet<string>? tools)
    {
        if (input?.Text is { } text) return [new ChatMessage(ChatRole.User, text)];
        if (input?.Items is not { } items) throw new AgentRequestException("'input' is required.");

        var messages = new List<ChatMessage>();
        var history = new AgentProtocolInput.ToolHistory(resume: false);
        foreach (var item in items)
        {
            if (item is ResponseFunctionCallItem { Namespace: null, Caller: null, Async: not true } call && tools?.Contains(call.Name) == true)
            {
                var args = JsonSerializer.Deserialize<JsonElement>(call.Arguments);
                messages.Add(new ChatMessage(ChatRole.Assistant, [history.Call(call.CallId, call.Name, args)]));
                continue;
            }
            if (item is ResponseFunctionCallOutputItem { Output: { } result } output)
            {
                messages.Add(new ChatMessage(ChatRole.Tool, [history.Result(output.CallId, result)]));
                continue;
            }
            history.RequireResults();
            if (item is ResponseMcpApprovalResponseItem decision)
            {
                messages.Add(new ChatMessage(ChatRole.User, [new NativeResponseContent(decision)]));
                continue;
            }
            if (item is not ResponseInputMessage { Content: { } content } message)
                throw new AgentRequestException("Only text message input items are supported.");
            var role = message.Role switch
            {
                ResponseRole.Assistant => ChatRole.Assistant,
                ResponseRole.System or ResponseRole.Developer => ChatRole.System,
                ResponseRole.User => ChatRole.User,
                _ => throw new AgentRequestException("Unsupported Responses message role.")
            };
            List<AIContent> parts = content.Text is { } plain ? [new TextContent(plain)] : (content.Parts ?? []).Select<ResponseContentPart, AIContent>(part => part switch
            {
                InputTextPart { Text: { } value } => new TextContent(value),
                InputFilePart file when role == ChatRole.User => Attachment(file.FileData ?? file.FileUrl, file.Filename, "application/octet-stream"),
                InputImagePart image when role == ChatRole.User => Attachment(image.ImageUrl, null),
                InputAudioPart audio when role == ChatRole.User => Attachment(audio.AudioUrl, null),
                OutputTextPart { Text: { } value } when role == ChatRole.Assistant => new TextContent(value),
                _ => throw new AgentRequestException("Only text Responses content parts are supported.")
            }).ToList();
            messages.Add(new ChatMessage(role, parts));
        }
        history.RequireResults();
        return messages;
    }
}
