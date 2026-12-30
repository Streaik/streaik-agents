using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using Streaik.Responses;
using Streaik.Responses.Extensions;
using Streaik.Responses.Streaming;
using Streaik.Tools;

namespace Streaik.Agents;

internal sealed class ResponsesChatClient(HttpClient gateway, AgentModel model, IReadOnlyDictionary<string, string>? headers,
    ChatOptions? defaults = null, AgentRunAccounting? accounting = null, HostedToolTurn? hosted = null,
    HostedToolDefinition[]? gatewayTools = null, ResponseToolDefinition[]? nativeTools = null, AgentMcpApprovals? approvals = null,
    bool reportHostedActivity = false, bool standardProtocol = false, WaitToolDefinition? wait = null, AgentMcpForms? forms = null,
    JsonElement? responseFormat = null, bool reportMcpContext = false, bool localFileRead = false) : IChatClient
{
    private const int MaximumToolRounds = 12;
    private static readonly HashSet<string> ProtectedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "input", "instructions", "stream", "store", "background", "previous_response_id", "previousResponseId", "conversation",
        "tools", "tool_choice", "toolChoice", "multiAgent", "mcp_servers", "mcpServers", "headers",
        AgentExecutionApproval.ProofsKey, AgentExecutionApproval.HistoryKey
    };

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ConfigureHostedNames(options);
        var resume = forms is null ? null : await forms.ResumeAsync(hosted, cancellationToken);
        var continuation = resume is null ? await BuildInputAsync(messages, cancellationToken) : RestoreForm(resume);
        var input = continuation.Items;
        await using var run = OpenAsyncRun(input, options, cancellationToken);
        ResponseResult result;
        List<AIContent> review;
        UsageDetails? usage = null;
        for (var round = 0; ; round++)
        {
            result = await gateway.GetResponses(CreateRequest(input, RoundOptions(options, round + (resume?.CallId is null ? 0 : 1)), stream: false, continuation), providerId: null,
                relativeUrl: Agent.DefaultTransport, headers: headers, ct: cancellationToken);
            CheckResult(result);
            AccountFor(result, ref usage);
            CheckGatewayForm(result, input);
            RemoveGatewayFormReplay(input);
            continuation.Complete(result, approvals?.Execution, model.Id);
            review = await ReadApprovalsAsync(result, cancellationToken);
            if (run is not null && IsAsyncRound(result, run))
            {
                if (review.Count != 0) throw AgentAsyncTools.Invalid("An async turn cannot hand off a live job to an approval continuation.");
                if (await ContinueAsync(result, run, input, round, RoundOptions(options, round), null, cancellationToken) is { } approval)
                { review.Add(approval); break; }
                continue;
            }
            if (IsOutputLimit(result) || review.Count > 0 || HostedCall(result, round, options) is not { } call) break;
            if (await InvokeHostedAsync(result, call, input, null, cancellationToken) is { } pending)
            {
                review.Add(pending);
                break;
            }
        }
        var calls = IsOutputLimit(result) || review.Count != 0 ? [] : GetFunctionCalls(result, options).ToList();
        var contents = new List<AIContent>();
        if (GetText(result) is { Length: > 0 } text) contents.Add(new TextContent(text));
        contents.AddRange(calls);
        contents.AddRange(review);
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            ModelId = result.Model,
            ResponseId = result.Id,
            FinishReason = IsOutputLimit(result) ? ChatFinishReason.Length : calls.Count == 0 ? ChatFinishReason.Stop : ChatFinishReason.ToolCalls,
            Usage = usage
        };
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ConfigureHostedNames(options);
        var resume = forms is null ? null : await forms.ResumeAsync(hosted, cancellationToken);
        var continuation = resume is null ? await BuildInputAsync(messages, cancellationToken) : RestoreForm(resume);
        var input = continuation.Items;
        await using var run = OpenAsyncRun(input, options, cancellationToken);
        UsageDetails? usage = null;
        foreach (var receipt in continuation.Receipts)
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [receipt] };
        continuation.Receipts.Clear();
        var relay = reportHostedActivity && gatewayTools is { Length: > 0 } && options?.ToolMode is not NoneChatToolMode;
        var relayContext = reportMcpContext && gatewayTools is { Length: > 0 } && options?.ToolMode is not NoneChatToolMode;
        var streamHeaders = headers;
        if (relay || relayContext)
        {
            var withActivity = new Dictionary<string, string>(headers ?? AgentRuntime.EmptyHeaders, StringComparer.OrdinalIgnoreCase);
            if (relay) withActivity[HostedToolActivity.ResponsesHeader] = "1";
            if (relayContext) withActivity[McpContextBlock.RequestHeader] = "1";
            streamHeaders = withActivity;
        }
        if (reportMcpContext && hosted?.McpContext is { Count: > 0 } local && options?.ToolMode is not NoneChatToolMode)
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new McpContextContent("agent", local)] };
        for (var round = 0; ; round++)
        {
            var hasText = false;
            ResponseResult? result = null;
            HostedToolActivity? gatewayCall = null;
            await foreach (var part in gateway.GetResponsesUpdates(CreateRequest(input, RoundOptions(options, round + (resume?.CallId is null ? 0 : 1)), stream: true, continuation),
                providerId: string.Empty, relativeUrl: Agent.DefaultTransport, headers: streamHeaders, ct: cancellationToken))
            {
                if (part is ResponseOutputTextDelta { Delta.Length: > 0 } delta)
                {
                    hasText = true;
                    yield return new ChatResponseUpdate(ChatRole.Assistant, delta.Delta);
                }
                else if (relayContext && part is ResponseUnknownEvent { Type: McpContextBlock.StreamType, Data: { } contextData } &&
                    McpContextContent.ReadBlocks(contextData.GetValueOrDefault("blocks")) is { } contextBlocks)
                    yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new McpContextContent("gateway", contextBlocks)] };
                else if (part is ResponseCompleted completed) { result = completed.Response; break; }
                else if (part is ResponseIncompleteEvent incomplete && IsOutputLimit(incomplete.Response)) { result = incomplete.Response; break; }
                else if (part is ResponseFailed failed) throw UpstreamFailure(failed.Response.Error?.Message);
                else if (part is ResponseError error) throw UpstreamFailure(ReadError(error));
                else if (part is ResponseIncompleteEvent failedIncomplete) throw UpstreamFailure(failedIncomplete.Response.Error?.Message);
                else if (relay && ReadGatewayActivity(part) is { } activity)
                {
                    if (activity.Output is null && activity.Error is null && gatewayCall is null)
                    {
                        gatewayCall = activity;
                        yield return ActivityUpdate(activity);
                    }
                    else if (gatewayCall is { } pending && pending.CallId == activity.CallId && pending.Name == activity.Name
                        && (activity.Output is not null || activity.Error is not null))
                    {
                        gatewayCall = null;
                        yield return ActivityUpdate(pending with { Output = activity.Output, Error = activity.Error });
                    }
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (result is null) throw new InvalidOperationException("The upstream stream closed without a terminal response.");
            CheckResult(result);
            AccountFor(result, ref usage);
            CheckGatewayForm(result, input);
            RemoveGatewayFormReplay(input);
            if (!hasText && GetText(result) is { Length: > 0 } text) yield return new ChatResponseUpdate(ChatRole.Assistant, text);
            continuation.Complete(result, approvals?.Execution, model.Id);
            foreach (var receipt in continuation.Receipts)
                yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [receipt] };
            continuation.Receipts.Clear();
            var review = await ReadApprovalsAsync(result, cancellationToken);
            var pausedLocalCall = false;
            if (run is not null && IsAsyncRound(result, run))
            {
                if (review.Count != 0) throw AgentAsyncTools.Invalid("An async turn cannot hand off a live job to an approval continuation.");
                var activity = reportHostedActivity ? new List<HostedToolActivity>() : null;
                var approval = await ContinueAsync(result, run, input, round, RoundOptions(options, round),
                    activity is null ? null : value => { activity.Add(value); return Task.CompletedTask; }, cancellationToken);
                foreach (var item in activity ?? []) yield return ActivityUpdate(item);
                if (approval is null) continue;
                review.Add(approval);
                pausedLocalCall = true;
            }
            else if (!IsOutputLimit(result) && review.Count == 0 && HostedCall(result, round, options) is { } localCall)
            {
                if (reportHostedActivity)
                {
                    await foreach (var content in InvokeWithActivityAsync(result, localCall, input, cancellationToken))
                    {
                        if (content is AgentExecutionApproval.Request) review.Add(content);
                        else yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [content] };
                    }
                }
                else if (await InvokeHostedAsync(result, localCall, input, null, cancellationToken) is { } pending) review.Add(pending);
                if (review.Count == 0) continue;
                pausedLocalCall = true;
            }
            // The paused call belongs to this host, not to the browser function dispatcher.
            var calls = pausedLocalCall || IsOutputLimit(result) ? [] : GetFunctionCalls(result, options).ToList();
            var terminal = new ChatResponseUpdate
            {
                Role = ChatRole.Assistant, ModelId = result.Model, ResponseId = result.Id,
                FinishReason = IsOutputLimit(result) ? ChatFinishReason.Length
                    : calls.Count == 0 && review.Count == 0 ? ChatFinishReason.Stop : ChatFinishReason.ToolCalls,
                // Local UI checks can see native generated images without changing the stream or replay content.
                RawRepresentation = reportHostedActivity && result.OutputItems.Any(item => item is ResponseImageGenerationCallItem) ? result : null
            };
            foreach (var call in calls) terminal.Contents.Add(call);
            foreach (var item in review) terminal.Contents.Add(item);
            if (BrowserAsyncCapture.Enabled(options) && !IsOutputLimit(result) && review.Count == 0)
                terminal.Contents.Add(new BrowserAsyncCapture(result.OutputItems
                    .Where(item => item is not ResponseReasoningItem { EncryptedContent: null or "" })
                    .Select(item => (object)JsonSerializer.SerializeToElement(item, ResponseJson.Default))));
            if (usage is not null) terminal.Contents.Add(new UsageContent(usage));
            yield return terminal;
            yield break;
        }
    }

    private async Task<List<AIContent>> ReadApprovalsAsync(ResponseResult result, CancellationToken ct)
    {
        if (!result.OutputItems.OfType<ResponseMcpApprovalRequestItem>().Any()) return [];
        if (hosted is not null && result.OutputItems.OfType<ResponseFunctionCallItem>().Any(call => hosted.Owns(call.Name)))
            throw new InvalidOperationException("The upstream mixed an approval with a backend tool call.");
        if (approvals is null) throw new AgentRequestException(
            "The upstream requested MCP approval on a route that cannot continue it.", "mcp_approval_required");
        return await approvals.ObserveAsync(model.Id, result, ct);
    }

    private ResponseFunctionCallItem? HostedCall(ResponseResult result, int round, ChatOptions? options)
    {
        if (hosted is null) return null;
        var calls = result.OutputItems.OfType<ResponseFunctionCallItem>().ToArray();
        if (!calls.Any(call => hosted.Owns(call.Name))) return null;
        if (round >= MaximumToolRounds || calls.Length != 1 || calls[0].Namespace is not null || string.IsNullOrEmpty(calls[0].CallId)
            || options?.ToolMode is NoneChatToolMode
            || options?.ToolMode is RequiredChatToolMode { RequiredFunctionName: { } name } && calls[0].Name != name)
            throw new InvalidOperationException("The gateway returned an unexpected hosted tool call.");
        return calls[0];
    }

    private AgentAsyncTools? OpenAsyncRun(List<ResponseInputItem> input, ChatOptions? options, CancellationToken ct)
    {
        if (wait is null || options?.ToolMode is NoneChatToolMode) return null;
        var run = new AgentAsyncTools(false, wait.MaxWaitSeconds ?? 600, ct);
        var previous = input.OfType<ResponseFunctionCallItem>().ToArray();
        run.Reserve(previous.Select(call => call.CallId), previous);
        return run;
    }

    private bool IsAsyncRound(ResponseResult result, AgentAsyncTools run) => run.Pending || result.OutputItems.OfType<ResponseFunctionCallItem>()
        .Any(call => call.Name == run.WaitName || hosted?.Owns(call.Name) == true);

    private async Task<AIContent?> ContinueAsync(ResponseResult result, AgentAsyncTools run, List<ResponseInputItem> input, int round,
        ChatOptions? options, Func<HostedToolActivity, Task>? observe, CancellationToken ct)
    {
        var items = result.OutputItems.ToArray();
        var calls = items.OfType<ResponseFunctionCallItem>().ToArray();
        if (round >= MaximumToolRounds || IsOutputLimit(result) || items.Any(item => item is ResponseMcpApprovalRequestItem or ResponseCustomToolCallItem)
            || options?.ToolMode is NoneChatToolMode || options?.ToolMode is RequiredChatToolMode { RequiredFunctionName: { } name }
                && calls.Any(call => call.Name != name)) throw AgentAsyncTools.Invalid("This response cannot continue an async agent tool round.");
        var step = await run.ProcessAsync(hosted, calls, observe);
        if (step.Approval is { Approval: { } approval })
            return await IssueLocalApprovalAsync(approval, ct, calls.Single());
        if (!items.OfType<ResponseInputMessage>().Any(message => message.Role == ResponseRole.Assistant) && GetText(result) is { Length: > 0 } text)
            input.Add(new ResponseInputMessage { Role = ResponseRole.Assistant, Content = new ResponseMessageContent([new OutputTextPart(text)]) });
        input.AddRange(items.Where(item => item is ResponseInputMessage { Role: ResponseRole.Assistant } or ResponseFunctionCallItem
            or ResponseReasoningItem { EncryptedContent.Length: > 0 } or ResponseToolSearchCallItem or ResponseToolSearchOutputItem));
        input.AddRange(step.Answers.Select(answer => new ResponseFunctionCallOutputItem { CallId = answer.Id, Output = answer.Text }));
        return null;
    }

    private async Task<AIContent?> InvokeHostedAsync(ResponseResult result, ResponseFunctionCallItem call, List<ResponseInputItem> input,
        Func<HostedToolActivity, Task>? observe, CancellationToken ct)
    {
        using var arguments = JsonDocument.Parse(call.Arguments);
        var outcome = observe is null
            ? await hosted!.InvokeAsync(call.Name, call.CallId, arguments.RootElement, ct)
            : await hosted!.InvokeAsync(call.Name, call.CallId, arguments.RootElement, observe, ct);
        if (outcome is McpCallOutcome.ApprovalRequired { Approval: var approval }) return await IssueLocalApprovalAsync(approval, ct);
        if (outcome is not (McpCallOutcome.Completed or McpCallOutcome.InputRequired))
            throw new AgentRequestException("This MCP call requires approval before execution and was not dispatched.", "mcp_approval_required");
        // Replay the native assistant segment in provider order, not grouped by item type.
        // Approval-bound MCP items are handled by Continuation.Complete and are not copied here.
        var openAI = AgentRuntime.GetProvider(model) == "openai";
        var items = result.OutputItems.ToArray();
        if (!items.OfType<ResponseInputMessage>().Any(message => message.Role == ResponseRole.Assistant) && GetText(result) is { Length: > 0 } text)
            input.Add(new ResponseInputMessage { Role = ResponseRole.Assistant, Content = new ResponseMessageContent([new OutputTextPart(text)]) });
        input.AddRange(items.Where(item => item is ResponseInputMessage { Role: ResponseRole.Assistant }
                or ResponseReasoningItem { EncryptedContent.Length: > 0 } or ResponseToolSearchCallItem or ResponseToolSearchOutputItem
            || openAI && item is (ResponseMcpListToolsItem { ServerLabel: not "streaik" }
                or ResponseMcpCallItem { ApprovalRequestId: null, ServerLabel: not "streaik" })
            || ReferenceEquals(item, call) || item is ResponseFunctionCallItem function && function.CallId == call.CallId));
        if (input.RemoveAll(item => item is ResponseMcpApprovalResponseItem) > 0)
            input.AddRange(result.OutputItems.OfType<ResponseMcpCallItem>());
        if (outcome is McpCallOutcome.InputRequired pending) throw AgentMcpForms.PauseLocal(Snapshot(input), pending);
        input.Add(new ResponseFunctionCallOutputItem { CallId = call.CallId, Output = HostedToolOutput.Text(((McpCallOutcome.Completed)outcome).Output) });
        return null;
    }

    private void CheckGatewayForm(ResponseResult result, List<ResponseInputItem> input)
    {
        var calls = result.OutputItems.OfType<ResponseFunctionCallItem>().ToArray();
        if (!calls.Any(call => McpFormWire.IsId(call.CallId) || McpFormWire.IsReserved(call.Name))) return;
        if (forms?.GatewayPause(calls.Select(call => AgentMcpForms.GatewayCall(call.CallId, call.Name, call.Arguments,
                call.AdditionalProperties?.GetValueOrDefault("provider_metadata") ?? default)),
            // The gateway checkpoint owns any approval that led to this form; never resubmit it.
            () => Snapshot(input.Where(item => !IsGatewayFormReplay(item) && item is not (ResponseMcpApprovalRequestItem or ResponseMcpApprovalResponseItem)))) is { } pause) throw pause;
        throw AgentMcpForms.Invalid();
    }

    private static bool IsGatewayFormReplay(ResponseInputItem item) => item switch
    {
        ResponseFunctionCallItem call => McpFormWire.IsId(call.CallId),
        ResponseFunctionCallOutputItem result => McpFormWire.IsId(result.CallId),
        _ => false
    };

    private static void RemoveGatewayFormReplay(List<ResponseInputItem> input) => input.RemoveAll(IsGatewayFormReplay);

    private static JsonElement[] Snapshot(IEnumerable<ResponseInputItem> input) => input.Select(item => JsonSerializer.SerializeToElement(item, ResponseJson.Default)).ToArray();

    private static Continuation RestoreForm(AgentMcpForms.Resume resume)
    {
        var continuation = new Continuation();
        var values = resume.GatewayCalls is null ? resume.History : resume.Input(McpFormWire.Protocol.Responses);
        continuation.Items.AddRange(values.Select(item => item.Deserialize<ResponseInputItem>(ResponseJson.Default) ?? throw AgentMcpForms.Invalid()));
        if (resume.CallId is { } id) continuation.Items.Add(new ResponseFunctionCallOutputItem { CallId = id, Output = resume.Result! });
        return continuation;
    }

    private async Task<AIContent> IssueLocalApprovalAsync(McpExecutionApproval approval, CancellationToken ct, ResponseFunctionCallItem? original = null)
    {
        if (approvals?.Execution is { } execution)
        {
            var call = AgentExecutionApproval.Call.Local(approval);
            if (original?.Async == true) call = call with { AsyncArguments = original.Arguments };
            return await execution.IssueAsync(model.Id, call, approval.Input, ct);
        }
        if (original?.Async != true && approvals is not null && HostedToolTurn.IsBuiltInApproval(approval.EndpointBinding))
            return approvals.IssueNative(model.Id, approval);
        throw new AgentRequestException("This call requires approval before execution and was not dispatched.", "mcp_approval_required");
    }

    private async IAsyncEnumerable<AIContent> InvokeWithActivityAsync(ResponseResult result, ResponseFunctionCallItem call,
        List<ResponseInputItem> input, [EnumeratorCancellation] CancellationToken ct)
    {
        // One invocation, at most two frames. Cancel and join it if enumeration stops early.
        var queue = Channel.CreateUnbounded<AIContent>(new() { SingleReader = true, SingleWriter = true });
        using var invocation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task ExecuteAsync()
        {
            try
            {
                var pending = await InvokeHostedAsync(result, call, input,
                    activity => queue.Writer.WriteAsync(new HostedToolActivityContent(activity with { Input = activity.Input.Clone() }), invocation.Token).AsTask(), invocation.Token);
                if (pending is not null) await queue.Writer.WriteAsync(pending, invocation.Token);
                queue.Writer.Complete();
            }
            catch (Exception error) { queue.Writer.TryComplete(error); }
        }
        var execution = ExecuteAsync();
        try
        {
            await foreach (var activity in queue.Reader.ReadAllAsync(ct)) yield return activity;
        }
        finally
        {
            await invocation.CancelAsync();
            await execution;
        }
    }

    private static ChatResponseUpdate ActivityUpdate(HostedToolActivity activity) => new()
    {
        Role = ChatRole.Assistant, Contents = [new HostedToolActivityContent(activity)]
    };

    private static HostedToolActivity? ReadGatewayActivity(ResponseStreamPart part)
    {
        if (part is not ResponseUnknownEvent { Type: HostedToolActivity.ResponsesEvent } evt
            || evt.Data?.GetValueOrDefault("activity") is not { ValueKind: JsonValueKind.Object } data) return null;
        var activity = data.Deserialize<HostedToolActivity>(JsonSerializerOptions.Web);
        return activity is { CallId.Length: > 0, Name.Length: > 0, Input.ValueKind: not JsonValueKind.Undefined } ? activity : null;
    }

    private void AccountFor(ResponseResult result, ref UsageDetails? total)
    {
        accounting?.Observe(result);
        if (GetUsage(result) is { } usage) (total ??= new UsageDetails()).Add(usage);
    }

    private sealed class Continuation
    {
        public List<ResponseInputItem> Items { get; } = [];
        public Dictionary<string, string> Proofs { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> History { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, (string Id, JsonElement Input, AgentExecutionApproval.Receipt Receipt)> Forwarded { get; } = new(StringComparer.Ordinal);
        public HashSet<string> NativeForwarded { get; } = new(StringComparer.Ordinal);
        public List<AgentExecutionApproval.Request> Receipts { get; } = [];

        public void Complete(ResponseResult response, AgentExecutionApproval? execution, string? model)
        {
            if (Forwarded.Count == 0 && NativeForwarded.Count == 0) return;
            bool ForwardedId(string? id) => id is not null && (Forwarded.ContainsKey(id) || NativeForwarded.Contains(id));
            Items.RemoveAll(item => item is ResponseMcpApprovalRequestItem request && ForwardedId(request.Id)
                || item is ResponseMcpApprovalResponseItem reply && ForwardedId(reply.ApprovalRequestId));
            foreach (var item in response.OutputItems.OfType<ResponseMcpCallItem>())
            {
                if (!ForwardedId(item.ApprovalRequestId)) continue;
                var proof = item.Id is { } id ? AgentExecutionApproval.Proof(response, AgentExecutionApproval.HistoryKey, id) : null;
                if (execution is not null && Forwarded.TryGetValue(item.ApprovalRequestId!, out var result))
                {
                    var output = JsonSerializer.SerializeToElement(item, ResponseJson.Default);
                    if (output.GetRawText().Length <= 512 * 1024)
                        Receipts.Add(execution.Complete(model, result.Id, result.Input, result.Receipt with { HistoryProof = proof }, output));
                }
                Items.Add(item);
                if (item.Id is { } itemId && proof is not null) History[itemId] = proof;
            }
            Forwarded.Clear();
            NativeForwarded.Clear();
            Proofs.Clear();
        }
    }

    private async Task<Continuation> BuildInputAsync(IEnumerable<ChatMessage> messages, CancellationToken ct)
    {
        var continuation = new Continuation();
        var history = messages.ToArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var completed = history.SelectMany(message => message.Contents.OfType<AgentExecutionApproval.Decision>())
            .Where(decision => Streaik.Vercel.Security.HostedToolContinuation.IsResult(decision.Part)).Select(decision => decision.Part.ToolCallId).ToHashSet(StringComparer.Ordinal);
        foreach (var message in history)
        {
            if (message.Contents.OfType<BrowserResponsesReplay>().SingleOrDefault() is { } replay)
            {
                continuation.Items.AddRange(replay.Read(model.Id));
                continue;
            }
            if (standardProtocol && hosted is not null && message.Contents.OfType<FunctionCallContent>().Any(call => hosted.Owns(call.Name)))
                throw new AgentRequestException("Caller tool history cannot represent an agent-hosted tool.", "invalid_agent_tool");
            foreach (var item in MapMessage(message))
            {
                if (item is not ResponseMcpApprovalResponseItem reply || approvals?.Ticket(reply.ApprovalRequestId, model.Id) is not { } ticket)
                {
                    continuation.Items.Add(item);
                    continue;
                }
                if (ticket.Local is { } local)
                {
                    var output = DeniedHosted;
                    if (reply.Approve == true)
                    {
                        var outcome = hosted is null ? null : await hosted.ResumeApprovedAsync(local, ct);
                        if (forms is not null && outcome is McpCallOutcome.InputRequired pendingForm)
                            throw PauseApproved(continuation.Items, AgentExecutionApproval.Call.Local(local), local.Input, pendingForm);
                        if (outcome is not McpCallOutcome.Completed result)
                            throw AgentExecutionApproval.Invalid();
                        output = result.Output;
                    }
                    AddLocal(continuation.Items, AgentExecutionApproval.Call.Local(local), local.Input, output);
                }
                else
                {
                    continuation.Items.Add(ticket.Item);
                    continuation.Items.Add(reply);
                    continuation.NativeForwarded.Add(reply.ApprovalRequestId!);
                    continuation.Proofs.Add(reply.ApprovalRequestId!, ticket.GatewayProof!);
                }
            }
            foreach (var decision in message.Contents.OfType<AgentExecutionApproval.Decision>())
            {
                if (approvals?.Execution is not { } execution) throw new InvalidOperationException("Missing MCP continuation handler.");
                var id = decision.Part.ToolCallId;
                if (!seen.Add(id)) throw AgentExecutionApproval.Invalid();
                if (Streaik.Vercel.Security.HostedToolContinuation.IsResult(decision.Part))
                {
                    var (receipt, input, output) = await execution.ReadResultAsync(model.Id, decision, ct);
                    if (receipt.Call.IsForwarded)
                    {
                        var item = output.Deserialize<ResponseMcpCallItem>(ResponseJson.Default);
                        if (item?.ApprovalRequestId != receipt.Call.CallId || item.ServerLabel != receipt.Call.Server || item.Name != receipt.Call.Name)
                            throw AgentExecutionApproval.Invalid();
                        continuation.Items.Add(item);
                        if (item.Id is { } nativeId && receipt.HistoryProof is { } proof) continuation.History[nativeId] = proof;
                    }
                    else AddLocal(continuation.Items, receipt.Call, input, receipt.Approved ? output : DeniedMcp);
                    continue;
                }
                if (completed.Contains($"run_{id}")) continue;
                var (pending, args, approved, binding) = await execution.ReadDecisionAsync(model.Id, decision, ct);
                var completion = new AgentExecutionApproval.Receipt(pending, approved);
                if (pending.IsForwarded)
                {
                    var arguments = pending.Arguments ?? "{}";
                    if (arguments.Length > 65536 || !JsonElement.DeepEquals(args, JsonSerializer.Deserialize<JsonElement>(arguments))) throw AgentExecutionApproval.Invalid();
                    if (!continuation.Forwarded.TryAdd(pending.CallId, (id, args, completion))) throw AgentExecutionApproval.Invalid();
                    if (pending.Proof is { } token) continuation.Proofs.Add(pending.CallId, token);
                    continuation.Items.Add(new ResponseMcpApprovalRequestItem { Id = pending.CallId, ServerLabel = pending.Server, Name = pending.Name, Arguments = arguments });
                    continuation.Items.Add(new ResponseMcpApprovalResponseItem { ApprovalRequestId = pending.CallId, Approve = approved });
                    continue;
                }
                var value = DeniedMcp;
                if (approved)
                {
                    var outcome = hosted is null ? null : await hosted.ResumeApprovedAsync(new(id, pending.CallId, pending.Server,
                        binding, pending.Name, ToolCaller.Direct, args), ct);
                    if (forms is not null && outcome is McpCallOutcome.InputRequired pendingForm)
                        throw PauseApproved(continuation.Items, pending, args, pendingForm);
                    if (outcome is not McpCallOutcome.Completed done)
                        throw AgentExecutionApproval.Invalid();
                    value = done.Output;
                    if (value.GetRawText().Length > 512 * 1024) throw new AgentRequestException("The MCP result is too large.", "mcp_approval_invalid");
                }
                AddLocal(continuation.Items, pending, args, value);
                continuation.Receipts.Add(execution.Complete(model.Id, id, args, completion, value));
            }
        }
        return continuation;
    }

    private static readonly JsonElement DeniedMcp = JsonSerializer.SerializeToElement("The user declined to run the MCP tool.");
    private static readonly JsonElement DeniedHosted = JsonSerializer.SerializeToElement("The user declined to run the hosted tool.");
    private static void AddLocal(List<ResponseInputItem> items, AgentExecutionApproval.Call call, JsonElement input, JsonElement output)
    {
        items.Add(LocalInvocation(call, input));
        items.Add(new ResponseFunctionCallOutputItem { CallId = call.CallId, Output = HostedToolOutput.Text(output) });
    }

    private static ResponseFunctionCallItem LocalInvocation(AgentExecutionApproval.Call call, JsonElement input) => new()
    {
        CallId = call.CallId, Name = call.LocalFunction, Arguments = call.AsyncArguments ?? input.GetRawText(),
        Async = call.AsyncArguments is not null ? true : null
    };

    private static AgentMcpFormPause PauseApproved(List<ResponseInputItem> items, AgentExecutionApproval.Call call, JsonElement input,
        McpCallOutcome.InputRequired pending) => AgentMcpForms.PauseLocal(Snapshot(items.Append(LocalInvocation(call, input))), pending);

    private static ChatOptions? RoundOptions(ChatOptions? options, int round)
    {
        if (round == 0 || options?.ToolMode is not RequiredChatToolMode { RequiredFunctionName: null }) return options;
        var followUp = options.Clone();
        followUp.ToolMode = ChatToolMode.Auto;
        return followUp;
    }

    private void ConfigureHostedNames(ChatOptions? options) => hosted?.ConfigureMcpNames(
        (options?.Tools?.OfType<AIFunctionDeclaration>().Select(tool => tool.Name) ?? [])
        .Concat((nativeTools ?? []).Select(tool => tool.Extra?.GetValueOrDefault("name"))
            .Where(name => name is { ValueKind: JsonValueKind.String }).Select(name => name!.Value.GetString()!)));

    private ResponseRequest CreateRequest(IEnumerable<ResponseInputItem> input, ChatOptions? options, bool stream, Continuation continuation)
    {
        var enableTools = options?.ToolMode is not NoneChatToolMode;
        var browserWait = BrowserAsyncCapture.Enabled(options);
        if (browserWait && AgentRuntime.GetProvider(model) != "openai")
            throw AgentAsyncTools.Invalid("Browser Wait on this agent transport requires OpenAI Responses.");
        var tools = enableTools ? options?.Tools?.OfType<AIFunctionDeclaration>().Select(FunctionTool).ToList() : null;
        if (enableTools && hosted is not null)
        {
            foreach (var tool in hosted.Functions())
            {
                if (options?.Tools?.OfType<AIFunctionDeclaration>().Any(f => f.Name == tool.Name) == true)
                    throw new AgentRequestException("A function name collides with an agent-hosted tool.", "invalid_agent_tool");
                var declaration = FunctionTool(tool.Name, tool.Description, tool.InputSchema);
                if (tool.DeferLoading is { } deferred) declaration.Extra!["defer_loading"] = JsonSerializer.SerializeToElement(deferred);
                if (wait is not null && tool.Async) AgentAsyncTools.EnableResponses(declaration);
                (tools ??= []).Add(declaration);
            }
        }
        if (enableTools && wait is not null)
        {
            const string name = WaitToolDefinition.OpenAIName;
            if (tools?.Any(tool => tool.Extra?.GetValueOrDefault("name") is { ValueKind: JsonValueKind.String } field && field.ValueEquals(name)) == true)
                throw AgentAsyncTools.Invalid("The Wait name conflicts with a declared tool.");
            var declaration = FunctionTool(name, "Wait for selected pending tasks. Their results arrive on the original calls before this status.", AgentAsyncTools.WaitSchema);
            declaration.Extra!["strict"] = JsonSerializer.SerializeToElement(true);
            (tools ??= []).Add(declaration);
        }
        if (gatewayTools is { Length: > 0 } && (enableTools || gatewayTools.Any(tool => tool is AttachmentDirective)))
        {
            tools ??= [];
            foreach (var tool in gatewayTools.Where(tool => enableTools || tool is AttachmentDirective))
            {
                var descriptor = JsonSerializer.SerializeToElement<HostedToolDefinition>(tool, HostedToolsJson.Options);
                var type = descriptor.GetProperty("type").GetString()!;
                tools.Add(new ResponseToolDefinition { Type = type, Extra = descriptor.EnumerateObject()
                    .Where(field => field.Name != "type").ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal) });
                tools[^1].Extra!["name"] = JsonSerializer.SerializeToElement(type);
                if (standardProtocol && tool is ApprovableHostedToolDefinition)
                    tools[^1].Extra!["require_approval"] = JsonSerializer.SerializeToElement("never");
            }
        }
        if (enableTools && nativeTools is { Length: > 0 }) (tools ??= []).AddRange(nativeTools);
        var anthropic = model.Id?.StartsWith("anthropic/", StringComparison.Ordinal) == true
            && model.Id is not "anthropic/agent" && !model.Id.StartsWith("anthropic/agent/", StringComparison.Ordinal);
        if (!anthropic && enableTools && model.ProviderMetadata?.GetValueOrDefault("tools") is { ValueKind: JsonValueKind.Array } configuredTools)
        {
            foreach (var tool in configuredTools.Deserialize<List<ResponseToolDefinition?>>(ResponseJson.Default)!)
            {
                // Callbacks, MCP approvals, and named gateway tools must use the runtime's registration paths.
                if (tool?.Type is not { Length: > 0 } type || type is "mcp" or "function" or "namespace") continue;
                if (HostedToolsJson.IsHostedKind(type) && tool.Extra?.GetValueOrDefault("name") is { ValueKind: JsonValueKind.String } name
                    && name.ValueEquals(type)) continue;
                (tools ??= []).Add(tool);
            }
        }
        if ((browserWait || wait is not null) && tools?.Any(tool => tool.Type is not ("function" or ExtractionDefinition.Kind or FileReadDefinition.Kind)) == true)
            throw AgentAsyncTools.Invalid("Wait cannot be combined with provider-native tools on this agent route.");
        var request = new ResponseRequest
        {
            Model = model.Id,
            Instructions = !enableTools || hosted?.Instructions is not { } catalog ? options?.Instructions : string.IsNullOrWhiteSpace(options?.Instructions)
                ? catalog : $"{options.Instructions}\n\n{catalog}",
            Input = new ResponseInput(input),
            Temperature = options?.Temperature ?? defaults?.Temperature ?? model.Options?.Temperature,
            TopP = options?.TopP ?? defaults?.TopP,
            MaxOutputTokens = options?.MaxOutputTokens ?? defaults?.MaxOutputTokens,
            Tools = tools,
            ParallelToolCalls = enableTools && (hosted is not null || gatewayTools is { Length: > 0 }) ? false
                : enableTools && standardProtocol ? options?.AllowMultipleToolCalls : null,
            ToolChoice = options?.ToolMode switch
            {
                RequiredChatToolMode { RequiredFunctionName: { } name } => new { type = "function", name },
                RequiredChatToolMode => "required",
                NoneChatToolMode => "none",
                _ => null
            },
            Text = (responseFormat is null ? options?.ResponseFormat : null) switch
            {
                ChatResponseFormatJson { Schema: { } schema } json => new
                {
                    format = new { type = "json_schema", name = json.SchemaName ?? "workflow_output", schema, description = json.SchemaDescription }
                },
                ChatResponseFormatJson => new { format = new { type = "json_object" } },
                _ => null
            },
            Stream = stream,
            Store = false
        };
        if (enableTools && (wait is not null || browserWait))
        {
            var configuredInclude = model.ProviderMetadata?.GetValueOrDefault("include");
            request.Include = [.. (configuredInclude is { ValueKind: JsonValueKind.Array } include
                ? include.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!) : [])
                .Append("reasoning.encrypted_content").Distinct(StringComparer.Ordinal)];
        }
        if (continuation.Proofs.Count != 0)
            (request.AdditionalProperties ??= [])[AgentExecutionApproval.ProofsKey] = JsonSerializer.SerializeToElement(continuation.Proofs, ResponseJson.Default);
        if (continuation.History.Count != 0)
            (request.AdditionalProperties ??= [])[AgentExecutionApproval.HistoryKey] = JsonSerializer.SerializeToElement(continuation.History, ResponseJson.Default);
        if (responseFormat is null && model.ProviderMetadata is not { Count: > 0 }) return request;

        // Configured options are native request fields, not application metadata. Deserialize the merged
        // object so known fields remain typed and unknown ones become root extension data. Runtime values win.
        var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var native = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in model.ProviderMetadata ?? [])
        {
            if (anthropic && name == "tools" && enableTools) native[name] = value;
            else if (ProtectedFields.Contains(name) || (wait is not null || browserWait) && name is ("multi_agent" or "multiAgent")) continue;
            else if (!anthropic || name is "max_output_tokens" or "temperature" or "top_p" or "reasoning" or "parallel_tool_calls") fields[name] = value;
            else if (name != "max_tokens") native[name] = value;
        }
        if (anthropic && request.MaxOutputTokens is null && !fields.ContainsKey("max_output_tokens")
            && model.ProviderMetadata?.TryGetValue("max_tokens", out var limit) == true)
        {
            if (limit.ValueKind != JsonValueKind.Number || !limit.TryGetInt32(out var max) || max <= 0)
                throw new AgentRequestException("Anthropic requires a positive max_tokens value.", "invalid_agent_model_options");
            request.MaxOutputTokens = max;
        }
        if (responseFormat is { } format)
        {
            if (anthropic)
            {
                // This gateway bridge takes Anthropic-specific output and thinking options together.
                native["output_config"] = AgentStructuredOutput.WithFormat(native.GetValueOrDefault("output_config"), AgentStructuredOutput.MessagesFormat(format));
                if (!fields.ContainsKey("max_output_tokens")) request.MaxOutputTokens ??= 4096;
            }
            else request.Text = AgentStructuredOutput.WithFormat(fields.GetValueOrDefault("text"), format);
        }
        if (native.Count != 0) fields["anthropic"] = JsonSerializer.SerializeToElement(native, ResponseJson.Default);
        if (!enableTools)
        {
            fields.Remove("parallel_tool_calls");
            fields.Remove("multi_agent");
        }
        foreach (var property in JsonSerializer.SerializeToElement(request, ResponseJson.Default).EnumerateObject())
        {
            fields.Remove(property.Name);
            fields.Add(property.Name, property.Value);
        }
        return JsonSerializer.SerializeToElement(fields).Deserialize<ResponseRequest>(ResponseJson.Default)!;
    }

    private IEnumerable<ResponseInputItem> MapMessage(ChatMessage message)
    {
        var text = message.Contents.Select(part => part switch
        {
            TextContent t when message.Role == ChatRole.Assistant => (ResponseContentPart)new OutputTextPart(t.Text),
            TextContent t => new InputTextPart(t.Text),
            DataContent file when message.Role == ChatRole.User && (localFileRead || gatewayTools?.OfType<AttachmentDirective>().Any() == true) =>
                new InputFilePart { FileData = file.Uri, Filename = file.Name },
            UriContent link when message.Role == ChatRole.User && (localFileRead || gatewayTools?.OfType<FileReadDefinition>().Any() == true) =>
                new InputFilePart { FileUrl = link.Uri.ToString(), Filename = link.AdditionalProperties?["filename"] as string },
            DataContent or UriContent when message.Role == ChatRole.User => throw new AgentRequestException("User files require inline attachment extraction."),
            _ => null
        }).OfType<ResponseContentPart>().ToArray();
        if (text.Length != 0)
            yield return new ResponseInputMessage
            {
                Role = message.Role == ChatRole.Assistant ? ResponseRole.Assistant
                    : message.Role == ChatRole.System ? ResponseRole.System : ResponseRole.User,
                Content = new ResponseMessageContent(text)
            };
        foreach (var call in message.Contents.OfType<FunctionCallContent>())
            yield return new ResponseFunctionCallItem { CallId = call.CallId, Name = call.Name, Arguments = JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>()) };
        foreach (var result in message.Contents.OfType<FunctionResultContent>())
            yield return new ResponseFunctionCallOutputItem { CallId = result.CallId, Output = result.Result switch
            {
                string plain => plain,
                JsonElement { ValueKind: JsonValueKind.String } value => value.GetString()!,
                _ => JsonSerializer.Serialize(result.Result)
            } };
        foreach (var native in message.Contents.OfType<NativeResponseContent>()) yield return native.Item;
    }

    private static ResponseToolDefinition FunctionTool(AIFunctionDeclaration tool)
    {
        var declaration = FunctionTool(tool.Name, tool.Description, tool.JsonSchema);
        if (tool is BrowserFunction { Async: true }) AgentAsyncTools.EnableResponses(declaration);
        if (tool is BrowserFunction { Wait: true }) declaration.Extra!["strict"] = JsonSerializer.SerializeToElement(true);
        return declaration;
    }

    private static ResponseToolDefinition FunctionTool(string name, string? description, JsonElement schema) => new()
    {
        Type = "function",
        Extra = new()
        {
            ["name"] = JsonSerializer.SerializeToElement(name),
            ["description"] = JsonSerializer.SerializeToElement(description),
            ["parameters"] = schema,
            ["strict"] = JsonSerializer.SerializeToElement(false)
        }
    };

    private IEnumerable<FunctionCallContent> GetFunctionCalls(ResponseResult result, ChatOptions? options)
    {
        foreach (var call in result.OutputItems.OfType<ResponseFunctionCallItem>())
        {
            if (options?.Tools?.OfType<AIFunctionDeclaration>().Any(tool => tool.Name == call.Name) != true
                || string.IsNullOrEmpty(call.CallId)
                || standardProtocol && (call.Namespace is not null || options.ToolMode is NoneChatToolMode
                    || options.ToolMode is RequiredChatToolMode { RequiredFunctionName: { } required } && required != call.Name))
                throw new InvalidOperationException("The gateway returned an unexpected function call.");
            var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(call.Arguments)
                ?? throw new JsonException("Function call arguments must be a JSON object.");
            yield return options!.Tools!.OfType<BrowserFunction>().Any(tool => tool.Name == call.Name)
                ? new BrowserFunctionCall(call.CallId, call.Name, arguments) : new FunctionCallContent(call.CallId, call.Name, arguments);
        }
    }

    private bool IsOutputLimit(ResponseResult result) => standardProtocol && result.Status == "incomplete"
        && result.IncompleteDetails is { ValueKind: JsonValueKind.Object } details
        && details.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String && reason.ValueEquals("max_output_tokens");

    private void CheckResult(ResponseResult result)
    {
        if (result.Error is not null || result.Status != "completed" && !IsOutputLimit(result))
            throw UpstreamFailure(result.Error?.Message);
    }

    private static string? ReadError(ResponseError error) => !string.IsNullOrWhiteSpace(error.Message) ? error.Message
        : error.AdditionalProperties?.TryGetValue("error", out var nested) == true && nested.ValueKind == JsonValueKind.Object
            && nested.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;

    private AgentUpstreamStreamException UpstreamFailure(string? diagnostic)
    {
        var credentials = (headers ?? AgentRuntime.EmptyHeaders).Where(header => AgentRuntime.IsTransportCredentialHeader(header.Key))
            .Select(header => header.Value).Concat(gateway.DefaultRequestHeaders.Where(header => AgentRuntime.IsTransportCredentialHeader(header.Key))
                .SelectMany(header => header.Value)).SelectMany(ResponseErrorDiagnostics.CredentialValues);
        return new AgentUpstreamStreamException(ResponseErrorDiagnostics.Sanitize(diagnostic, credentials));
    }

    internal static string GetText(ResponseResult result) => result.OutputText ?? string.Concat(result.OutputItems
        .OfType<ResponseInputMessage>().Where(message => message.Role == ResponseRole.Assistant)
        .Select(message => message.Content.Text ?? string.Concat((message.Content.Parts ?? []).OfType<OutputTextPart>().Select(part => part.Text))));

    private static UsageDetails? GetUsage(ResponseResult result) => result.NormalizedUsage is { } usage
        ? new UsageDetails { InputTokenCount = usage.InputTokens, OutputTokenCount = usage.OutputTokens, TotalTokenCount = usage.TotalTokens }
        : null;

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { } // gateway belongs to the host
}
