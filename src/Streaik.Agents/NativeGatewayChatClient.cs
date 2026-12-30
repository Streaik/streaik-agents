using System.Runtime.CompilerServices;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using Streaik.Responses;
using Streaik.Tools;
using Streaik.Vercel.Security;

namespace Streaik.Agents;

// Shared Microsoft.Extensions.AI side of both native gateway transports. The codecs own the wire shapes.
internal sealed class NativeGatewayChatClient(NativeGatewayProtocol protocol, HttpClient gateway, AgentRunTarget target,
    ChatOptions? defaults, AgentRunAccounting? accounting, HostedToolTurn? hosted, AgentExecutionApproval? execution,
    bool reportHostedActivity, AgentMcpForms? forms = null, bool reportMcpContext = false) : IChatClient
{
    private const int MaximumToolRounds = 12;
    private static readonly JsonElement DeniedMcp = JsonSerializer.SerializeToElement("The user declined to run the MCP tool.");
    private McpFormWire.Protocol FormProtocol => protocol is MessagesGatewayProtocol ? McpFormWire.Protocol.Messages : McpFormWire.Protocol.Chat;
    private JsonElement[] formHistory = [];
    private JsonElement[]? gatewayReplay;

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ConfigureHostedNames(options);
        var resumed = await RestoreFormAsync(cancellationToken);
        var history = await BuildHistoryAsync(resumed ? [] : messages, options, cancellationToken);
        await using var run = OpenAsyncRun(history.Messages, options, cancellationToken);
        UsageDetails? usage = null;
        for (var round = 0; ; round++)
        {
            // Search/discovery tools can change the catalog between rounds.
            var input = BuildRequest(history.Messages, options, stream: false, continuing: round != 0 || resumed && gatewayReplay is null);
            var result = await ReadRoundAsync(input, cancellationToken);
            await CheckGatewayFormAsync(input, result, cancellationToken);
            var calls = ReadCalls(input, result, round);
            Account(result, ref usage);
            if (run is not null && IsAsyncRound(run, calls))
            {
                if (await ContinueAsync(run, result, calls, input.History, round, null, cancellationToken) is not null)
                    throw new AgentRequestException("This MCP call requires approval on a streaming UI route.", "mcp_approval_required");
                continue;
            }
            if (LocalCall(calls) is { } call)
            {
                if (await InvokeAsync(result, call, input, null, cancellationToken) is not null)
                    throw new AgentRequestException("This MCP call requires approval on a streaming UI route.", "mcp_approval_required");
                continue;
            }
            List<AIContent> contents = [];
            if (result.Text.Length != 0) contents.Add(new TextContent(result.Text));
            contents.AddRange(calls);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
            {
                ModelId = result.Model, ResponseId = result.Id, FinishReason = result.Finish, Usage = usage
            };
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ConfigureHostedNames(options);
        var resumed = await RestoreFormAsync(cancellationToken);
        var history = await BuildHistoryAsync(resumed ? [] : messages, options, cancellationToken);
        await using var run = OpenAsyncRun(history.Messages, options, cancellationToken);
        foreach (var receipt in history.Receipts) yield return Update(receipt);
        if (reportMcpContext && hosted?.McpContext is { Count: > 0 } local && options?.ToolMode is not NoneChatToolMode)
            yield return Update(new McpContextContent("agent", local));
        UsageDetails? usage = null;
        for (var round = 0; ; round++)
        {
            var input = BuildRequest(history.Messages, options, stream: true, continuing: round != 0 || resumed && gatewayReplay is null);
            var result = new NativeRound();
            var text = new StringBuilder();
            await foreach (var delta in ReadStreamAsync(input, result, cancellationToken))
            {
                text.Append(delta);
                yield return new ChatResponseUpdate(ChatRole.Assistant, delta) { ModelId = result.Model, ResponseId = result.Id };
            }
            result.Text = text.ToString();
            if (reportMcpContext && result.McpContext is { Length: > 0 } mcpBlocks) yield return Update(new McpContextContent("gateway", mcpBlocks));
            await CheckGatewayFormAsync(input, result, cancellationToken);
            var calls = ReadCalls(input, result, round);
            Account(result, ref usage);
            List<AIContent> contents = [];
            if (run is not null && IsAsyncRound(run, calls))
            {
                var activity = reportHostedActivity ? new List<HostedToolActivity>() : null;
                var approval = await ContinueAsync(run, result, calls, input.History, round,
                    activity is null ? null : value => { activity.Add(value); return Task.CompletedTask; }, cancellationToken);
                foreach (var item in activity ?? []) yield return Update(new HostedToolActivityContent(item));
                if (approval is null) continue;
                contents.Add(approval);
            }
            else if (LocalCall(calls) is { } call)
            {
                if (reportHostedActivity)
                {
                    await foreach (var item in InvokeWithActivityAsync(result, call, input, cancellationToken))
                    {
                        if (item is AgentExecutionApproval.Request) contents.Add(item);
                        else yield return Update(item);
                    }
                }
                else if (await InvokeAsync(result, call, input, null, cancellationToken) is { } pending) contents.Add(pending);
                if (contents.Count == 0) continue;
            }
            else contents.AddRange(calls);
            if (BrowserAsyncCapture.Enabled(options) && result.StopReason is "tool_use" or "end_turn")
            {
                var blocks = (result.Replay as MessagesGatewayProtocol.MessagesReplayContent)?.Blocks ?? [];
                contents.Add(new BrowserAsyncCapture(blocks.Select(block => (object)JsonSerializer.SerializeToElement(block, Streaik.Messages.MessagesJson.Default)), result.StopReason));
            }
            if (usage is not null) contents.Add(new UsageContent(usage));
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant, ModelId = result.Model, ResponseId = result.Id,
                FinishReason = result.Finish, Contents = contents
            };
            yield break;
        }
    }

    private async Task<NativeRound> ReadRoundAsync(NativeRequest input, CancellationToken ct)
    {
        using var timeout = Timeout(ct);
        using var request = protocol.CreateRequest(gateway, target.Headers, input);
        await ApplyFormHistoryAsync(request, timeout.Token);
        using var response = await gateway.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        await NativeGatewayProtocol.EnsureSuccessAsync(response, Sanitize, timeout.Token);
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
        if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out _))
            throw Failure(NativeGatewayProtocol.ErrorMessage(json.RootElement));
        return protocol.Decode(json.RootElement);
    }

    private async IAsyncEnumerable<string> ReadStreamAsync(NativeRequest input, NativeRound result, [EnumeratorCancellation] CancellationToken ct)
    {
        using var timeout = Timeout(ct);
        using var request = protocol.CreateRequest(gateway, target.Headers, input);
        if (reportMcpContext && target.Tools.Server.Length > 0) request.Headers.TryAddWithoutValidation(McpContextBlock.RequestHeader, "1");
        await ApplyFormHistoryAsync(request, timeout.Token);
        using var response = await gateway.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        await NativeGatewayProtocol.EnsureSuccessAsync(response, Sanitize, timeout.Token);
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        await foreach (var text in protocol.DecodeStreamAsync(stream, result, Failure, timeout.Token)) yield return text;
        timeout.Token.ThrowIfCancellationRequested();
    }

    private CancellationTokenSource Timeout(CancellationToken ct)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        source.CancelAfter(gateway.Timeout);
        return source;
    }

    private string? Sanitize(string? diagnostic)
    {
        var credentials = target.Headers.Where(header => AgentRuntime.IsTransportCredentialHeader(header.Key)).Select(header => header.Value)
            .Concat(gateway.DefaultRequestHeaders.Where(header => AgentRuntime.IsTransportCredentialHeader(header.Key)).SelectMany(header => header.Value))
            .SelectMany(ResponseErrorDiagnostics.CredentialValues);
        return ResponseErrorDiagnostics.Sanitize(diagnostic, credentials);
    }

    private AgentUpstreamStreamException Failure(string? message) => new(Sanitize(message));

    private async Task<bool> RestoreFormAsync(CancellationToken ct)
    {
        if (forms is null || await forms.ResumeAsync(hosted, ct) is not { } saved) return false;
        formHistory = saved.History;
        if (saved.GatewayCalls is not null) gatewayReplay = saved.Input(FormProtocol);
        else if (saved.CallId is { } id)
            formHistory = [.. formHistory, FormProtocol == McpFormWire.Protocol.Chat
                ? JsonSerializer.SerializeToElement(new { role = "tool", tool_call_id = id, content = saved.Result })
                : JsonSerializer.SerializeToElement(new { role = "user", content = new[] { new { type = "tool_result", tool_use_id = id, content = saved.Result } } })];
        return true;
    }

    private async Task ApplyFormHistoryAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (formHistory.Length == 0 && gatewayReplay is null) return;
        using var content = request.Content!;
        using var document = JsonDocument.Parse(await content.ReadAsStringAsync(ct));
        var fields = document.RootElement.EnumerateObject().ToDictionary(item => item.Name, item => item.Value, StringComparer.Ordinal);
        fields["messages"] = JsonSerializer.SerializeToElement((gatewayReplay ?? formHistory).Concat(fields["messages"].EnumerateArray()));
        request.Content = JsonContent.Create(JsonSerializer.SerializeToElement(fields));
    }

    private async Task CheckGatewayFormAsync(NativeRequest input, NativeRound result, CancellationToken ct)
    {
        gatewayReplay = null;
        if (!result.Calls.Any(call => McpFormWire.IsId(call.Id) || McpFormWire.IsReserved(call.Name))) return;
        if (forms is null || result.Finish != ChatFinishReason.ToolCalls) throw AgentMcpForms.Invalid();
        var history = await CaptureAsync(input, ct);
        throw forms.GatewayPause(result.Calls.Select(call => AgentMcpForms.GatewayCall(call.Id, call.Name, call.Arguments, call.Metadata)), () => history)
            ?? throw AgentMcpForms.Invalid();
    }

    private async Task<JsonElement[]> CaptureAsync(NativeRequest input, CancellationToken ct)
        => [.. formHistory, .. await protocol.CaptureHistoryAsync(input, ct)];

    private void ConfigureHostedNames(ChatOptions? options) => hosted?.ConfigureMcpNames(
        (options ?? defaults)?.Tools?.OfType<AIFunctionDeclaration>().Select(tool => tool.Name) ?? []);

    private NativeRequest BuildRequest(List<ChatMessage> history, ChatOptions? options, bool stream, bool continuing)
    {
        var effective = options?.Clone() ?? defaults?.Clone() ?? new ChatOptions();
        effective.MaxOutputTokens ??= defaults?.MaxOutputTokens;
        effective.Temperature ??= defaults?.Temperature;
        effective.TopP ??= defaults?.TopP;
        effective.StopSequences ??= defaults?.StopSequences;
        // A local invocation has already satisfied a generic required choice. Give the model a chance to answer.
        if (continuing && effective.ToolMode is RequiredChatToolMode { RequiredFunctionName: null }) effective.ToolMode = ChatToolMode.Auto;
        var mode = effective.ToolMode;
        List<NativeFunction> tools = [];
        List<NativeFunction> gatewayTools = [];
        int? waitSeconds = null;
        if (BrowserAsyncCapture.Enabled(effective))
        {
            if (protocol is not MessagesGatewayProtocol || AgentRuntime.GetProvider(target.Model) != "anthropic")
                throw AgentAsyncTools.Invalid("Browser Wait on this agent transport requires Anthropic Messages.");
            waitSeconds = 600;
        }
        var instructions = effective.Instructions;
        if (mode is not NoneChatToolMode)
        {
            if (effective.Tools?.Any(tool => tool is not AIFunctionDeclaration) == true)
                throw NativeGatewayProtocol.Unsupported("Only declared function tools are supported by the selected agent transport.");
            tools.AddRange((effective.Tools ?? []).OfType<AIFunctionDeclaration>().Select(tool => new NativeFunction(tool.Name, tool.Description, tool.JsonSchema)));
            if (hosted is not null)
            {
                tools.AddRange(hosted.Functions().Select(tool => new NativeFunction(tool.Name, tool.Description, tool.InputSchema, tool.DeferLoading)));
                if (hosted.Instructions is { } catalog)
                    instructions = string.IsNullOrWhiteSpace(instructions) ? catalog : $"{instructions}\n\n{catalog}";
            }
            // A named ordinary function choice excludes gateway-owned tools for that model round.
            if (mode is not RequiredChatToolMode { RequiredFunctionName: not null })
                gatewayTools.AddRange(target.Tools.Server.Where(tool => tool is not AttachmentDirective).Select(NativeGatewayProtocol.GatewayTool));
            if (target.Tools.LocalWait is { } wait)
            {
                waitSeconds = wait.MaxWaitSeconds ?? 600;
                tools.Add(new("wait", null, JsonSerializer.SerializeToElement(new { type = "object" })));
            }
        }
        if (tools.Select(tool => tool.Name).Distinct(StringComparer.Ordinal).Count() != tools.Count)
            throw new AgentRequestException("A function name collides with an agent-hosted tool.", "invalid_agent_tool");
        if (tools.Any(tool => (tool.Schema.ValueKind == JsonValueKind.Object && tool.Schema.EnumerateObject()
                .Any(field => NativeGatewayProtocol.IsGatewayToolMarker(field.Name))) || gatewayTools.Any(gatewayTool => gatewayTool.Name == tool.Name)))
            throw new AgentRequestException("Function tools cannot use gateway-hosted tool options or collide with gateway tool names.", "invalid_agent_tool");
        if (mode is RequiredChatToolMode required && (tools.Count + gatewayTools.Count == 0
                || required.RequiredFunctionName is { } only && !tools.Any(tool => tool.Name == only)))
            throw new AgentRequestException("Required tool choices must reference declared function tools.", "invalid_agent_tool");
        bool? parallel = tools.Count + gatewayTools.Count == 0 ? null
            : hosted is not null || gatewayTools.Count != 0 ? false : effective.AllowMultipleToolCalls;
        gatewayTools.AddRange(target.Tools.Server.OfType<AttachmentDirective>().Select(NativeGatewayProtocol.GatewayTool));
        return new(target.Model, history, instructions, effective, tools, gatewayTools, mode, parallel, stream, waitSeconds, formHistory.Length != 0);
    }

    private List<FunctionCallContent> ReadCalls(NativeRequest input, NativeRound result, int round)
    {
        if (result.Finish is null) throw new InvalidOperationException("The gateway did not finish the agent response.");
        if (result.Finish == ChatFinishReason.Length) return [];
        if ((result.Calls.Count > 0) != (result.Finish == ChatFinishReason.ToolCalls)
            || input.Parallel == false && result.Calls.Count > 1)
            throw new InvalidOperationException("The gateway returned unexpected function calls.");
        var ids = input.History.SelectMany(message => message.Contents.OfType<FunctionCallContent>()).Select(call => call.CallId).ToHashSet(StringComparer.Ordinal);
        List<FunctionCallContent> calls = [];
        foreach (var call in result.Calls)
        {
            if (string.IsNullOrWhiteSpace(call.Id) || string.IsNullOrWhiteSpace(call.Name) || call.Arguments is null || !ids.Add(call.Id)
                || !input.Tools.Any(tool => tool.Name == call.Name)
                || input.ToolMode is RequiredChatToolMode { RequiredFunctionName: { } name } && name != call.Name)
                throw new InvalidOperationException("The gateway returned an unexpected function call.");
            using var arguments = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (arguments.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Function arguments must be a JSON object.");
            var args = arguments.RootElement.Deserialize<Dictionary<string, object?>>()!;
            calls.Add(input.Options?.Tools?.OfType<BrowserFunction>().Any(tool => tool.Name == call.Name) == true
                ? new BrowserFunctionCall(call.Id, call.Name, args) : new FunctionCallContent(call.Id, call.Name, args));
        }
        if (LocalCall(calls) is not null && (round >= MaximumToolRounds || calls.Count != 1))
            throw new InvalidOperationException("The gateway returned an unexpected agent-hosted tool call.");
        return calls;
    }

    private FunctionCallContent? LocalCall(List<FunctionCallContent> calls) => hosted is null ? null : calls.FirstOrDefault(call => hosted.Owns(call.Name));

    private AgentAsyncTools? OpenAsyncRun(List<ChatMessage> history, ChatOptions? options, CancellationToken ct)
    {
        if (target.Tools.LocalWait is not { } wait || (options ?? defaults)?.ToolMode is NoneChatToolMode) return null;
        var run = new AgentAsyncTools(true, wait.MaxWaitSeconds ?? 600, ct);
        run.Reserve(history.SelectMany(message => message.Contents.OfType<FunctionCallContent>()).Select(call => call.CallId));
        return run;
    }

    private bool IsAsyncRound(AgentAsyncTools run, List<FunctionCallContent> calls)
        => run.Pending || calls.Any(call => call.Name == run.WaitName || hosted?.Owns(call.Name) == true);

    private async Task<AgentExecutionApproval.Request?> ContinueAsync(AgentAsyncTools run, NativeRound result,
        List<FunctionCallContent> calls, List<ChatMessage> history, int round, Func<HostedToolActivity, Task>? observe, CancellationToken ct)
    {
        var blocks = (result.Replay as MessagesGatewayProtocol.MessagesReplayContent)?.Blocks ?? [];
        if (round >= MaximumToolRounds || result.StopReason is not ("end_turn" or "tool_use")
            || blocks.Any(block => block.Type is not ("text" or "thinking" or "redacted_thinking" or "tool_use")
                || block.Type == "tool_use" && block.Caller is not (null or { Type: "direct" })))
            throw AgentAsyncTools.Invalid("This response cannot continue an async agent tool round.");
        var batch = await run.ProcessAsync(hosted, calls.Select(call => new ResponseFunctionCallItem
            { CallId = call.CallId, Name = call.Name, Arguments = JsonSerializer.Serialize(call.Arguments) }).ToArray(), observe);
        if (batch.Approval is { Approval: { } approval })
        {
            if (execution is not null) return await execution.IssueAsync(target.Model.Id, AgentExecutionApproval.Call.Local(approval), approval.Input, ct);
            throw new AgentRequestException("This MCP call requires approval and was not dispatched.", "mcp_approval_required");
        }
        if (blocks.Count != 0) history.Add(new(ChatRole.Assistant, [result.Replay!]));
        else if (history.LastOrDefault() is { Role: var role } previous && role == ChatRole.Tool)
        {
            // The provider merges adjacent user turns. Replace a running result with its
            // final answer when an empty assistant response was omitted between the two.
            var final = batch.Answers.Select(answer => answer.Id).ToHashSet(StringComparer.Ordinal);
            previous.Contents = previous.Contents.Where(part => part is not AgentAsyncResultContent { Answer: { Status: "running" } } running
                || !final.Contains(running.Answer.Id)).ToList();
        }
        if (batch.Answers.Length != 0) history.Add(new(ChatRole.Tool, batch.Answers.Select(answer => (AIContent)new AgentAsyncResultContent(answer)).ToList()));
        return null;
    }

    private async Task<AgentExecutionApproval.Request?> InvokeAsync(NativeRound result, FunctionCallContent call, NativeRequest input,
        Func<HostedToolActivity, Task>? observe, CancellationToken ct)
    {
        var arguments = JsonSerializer.SerializeToElement(call.Arguments);
        var outcome = observe is null ? await hosted!.InvokeAsync(call.Name, call.CallId, arguments, ct)
            : await hosted!.InvokeAsync(call.Name, call.CallId, arguments, observe, ct);
        if (outcome is McpCallOutcome.ApprovalRequired { Approval: var approval } && execution is not null)
            return await execution.IssueAsync(target.Model.Id, AgentExecutionApproval.Call.Local(approval), approval.Input, ct);
        if (outcome is not (McpCallOutcome.Completed or McpCallOutcome.InputRequired))
            throw new AgentRequestException("This MCP call requires approval before execution and was not dispatched.", "mcp_approval_required");
        List<AIContent> assistant = [];
        if (result.Text.Length > 0) assistant.Add(new TextContent(result.Text));
        assistant.Add(call);
        if (result.Replay is { } replay) assistant.Add(replay);
        input.History.Add(new(ChatRole.Assistant, assistant));
        if (outcome is McpCallOutcome.InputRequired pending) throw AgentMcpForms.PauseLocal(await CaptureAsync(input, ct), pending);
        input.History.Add(new(ChatRole.Tool, [new FunctionResultContent(call.CallId, HostedToolOutput.Text(((McpCallOutcome.Completed)outcome).Output))]));
        return null;
    }

    private async IAsyncEnumerable<AIContent> InvokeWithActivityAsync(NativeRound result, FunctionCallContent call,
        NativeRequest input, [EnumeratorCancellation] CancellationToken ct)
    {
        var queue = Channel.CreateUnbounded<AIContent>(new() { SingleReader = true, SingleWriter = true });
        using var invocation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = InvokeAndPublishAsync();
        try { await foreach (var item in queue.Reader.ReadAllAsync(ct)) yield return item; }
        finally { await invocation.CancelAsync(); await running; }

        async Task InvokeAndPublishAsync()
        {
            try
            {
                var pending = await InvokeAsync(result, call, input, activity => queue.Writer.WriteAsync(
                    new HostedToolActivityContent(activity with { Input = activity.Input.Clone() }), invocation.Token).AsTask(), invocation.Token);
                if (pending is not null) await queue.Writer.WriteAsync(pending, invocation.Token);
                queue.Writer.Complete();
            }
            catch (Exception error) { queue.Writer.TryComplete(error); }
        }
    }

    private async Task<(List<ChatMessage> Messages, List<AgentExecutionApproval.Request> Receipts)> BuildHistoryAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken ct)
    {
        var supplied = messages.ToArray();
        List<ChatMessage> history = [];
        List<AgentExecutionApproval.Request> receipts = [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var completed = supplied.SelectMany(message => message.Contents.OfType<AgentExecutionApproval.Decision>())
            .Where(decision => HostedToolContinuation.IsResult(decision.Part)).Select(decision => decision.Part.ToolCallId).ToHashSet(StringComparer.Ordinal);
        // Validate caller-supplied history before it can trigger any approval replay or local tool invocation.
        foreach (var message in supplied)
            foreach (var item in message.Contents)
                switch (item)
                {
                    case BrowserMessagesModel modelScope when !modelScope.Matches(target.Model.Id):
                        throw AgentAsyncTools.Invalid("Async browser tool history belongs to another model.");
                    case BrowserMessagesModel or MessagesGatewayProtocol.MessagesReplayContent or AgentAsyncResultContent:
                        if (protocol is not MessagesGatewayProtocol) throw AgentAsyncTools.Invalid();
                        break;
                    case FunctionCallContent call when hosted?.Owns(call.Name) == true:
                        throw new AgentRequestException("Caller tool history cannot represent an agent-hosted tool.", "invalid_agent_tool");
                    case DataContent or UriContent when message.Role == ChatRole.User && (target.Tools.Server.OfType<AttachmentDirective>().Any()
                        || target.Tools.Client.OfType<FileReadDefinition>().Any()):
                    case TextContent or FunctionCallContent or FunctionResultContent or AgentExecutionApproval.Decision or HostedToolActivityContent or UsageContent:
                        break;
                    default:
                        throw NativeGatewayProtocol.Unsupported("The selected agent transport supports text and function history, not native Responses items or other content.");
                }
        foreach (var message in supplied)
        {
            List<AIContent> content = [];
            void Flush()
            {
                if (content.Count == 0) return;
                history.Add(new(message.Role, content));
                content = [];
            }
            foreach (var item in message.Contents)
            {
                // The UI replay path keeps each browser result alongside its assistant call.
                // Both native protocols require results in separate turns.
                if (item is HostedToolActivityContent or UsageContent) continue;
                if (item is FunctionResultContent result && (message.Role == ChatRole.Assistant || message.Role == ChatRole.User))
                {
                    Flush();
                    history.Add(new(ChatRole.Tool, [result]));
                    continue;
                }
                if (item is not AgentExecutionApproval.Decision decision)
                {
                    content.Add(item);
                    continue;
                }
                Flush();
                if (execution is null || !seen.Add(decision.Part.ToolCallId)) throw AgentExecutionApproval.Invalid();
                var id = decision.Part.ToolCallId;
                if (HostedToolContinuation.IsResult(decision.Part))
                {
                    var (receipt, input, output) = await execution.ReadResultAsync(target.Model.Id, decision, ct);
                    AddLocal(receipt.Call, input, receipt.Approved ? output : DeniedMcp);
                    continue;
                }
                if (completed.Contains($"run_{id}")) continue;
                var (call, args, approved, binding) = await execution.ReadDecisionAsync(target.Model.Id, decision, ct);
                RequireLocal(call);
                var value = DeniedMcp;
                if (approved)
                {
                    var outcome = hosted is null ? null : await hosted.ResumeApprovedAsync(new(id, call.CallId, call.Server,
                        binding, call.Name, ToolCaller.Direct, args), ct);
                    if (forms is not null && outcome is McpCallOutcome.InputRequired pendingForm)
                    {
                        history.Add(Invocation(call, args));
                        var input = BuildRequest(history, options, stream: false, continuing: true);
                        throw AgentMcpForms.PauseLocal(await CaptureAsync(input, ct), pendingForm);
                    }
                    if (outcome is not McpCallOutcome.Completed done)
                        throw AgentExecutionApproval.Invalid();
                    value = done.Output;
                    if (value.GetRawText().Length > 512 * 1024) throw AgentExecutionApproval.Invalid();
                }
                AddLocal(call, args, value);
                receipts.Add(execution.Complete(target.Model.Id, id, args, new(call, approved), value));
            }
            Flush();
        }
        return (history, receipts);

        void AddLocal(AgentExecutionApproval.Call call, JsonElement input, JsonElement output)
        {
            RequireLocal(call);
            history.Add(Invocation(call, input));
            history.Add(new(ChatRole.Tool, [new FunctionResultContent(call.CallId, HostedToolOutput.Text(output))]));
        }
    }

    private static ChatMessage Invocation(AgentExecutionApproval.Call call, JsonElement input)
        => new(ChatRole.Assistant, [new FunctionCallContent(call.CallId, call.LocalFunction, input.Deserialize<Dictionary<string, object?>>()!)]);

    private static void RequireLocal(AgentExecutionApproval.Call call)
    {
        if (call.Kind is not ("local" or "builtin")) throw NativeGatewayProtocol.Unsupported("Native MCP approval history requires the Responses transport.");
    }

    private void Account(NativeRound result, ref UsageDetails? total)
    {
        accounting?.Observe(result.Usage, result.Gateway);
        if (result.Usage is { } usage) (total ??= new UsageDetails()).Add(new UsageDetails
        {
            InputTokenCount = usage.InputTokens, OutputTokenCount = usage.OutputTokens, TotalTokenCount = usage.TotalTokens
        });
    }

    private static ChatResponseUpdate Update(AIContent item) => new() { Role = ChatRole.Assistant, Contents = [item] };
    public object? GetService(Type serviceType, object? serviceKey = null) => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    public void Dispose() { } // gateway belongs to the host
}
