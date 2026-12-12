using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Telemetry;
using Streaik.Tools;

namespace Streaik.Agents.AspNetCore;

internal enum AgentEndpointProtocol { Ui, Responses, ChatCompletions, Messages }

public static class AgentEndpoints
{
    public static IEndpointRouteBuilder MapStreaikAgents(this IEndpointRouteBuilder endpoints)
    {
        AgentModelEndpoints.Map(endpoints);
        endpoints.MapPost("/api/chat", (HttpContext context, AgentCatalog catalog, AgentRuntime runtime) =>
            HandleAsync(context, catalog, runtime, AgentEndpointProtocol.Ui))
            .WithName("StreamAgentChat").WithTags("Vercel")
            .WithMetadata(new AgentRequestBodyMetadata(typeof(AgentChatRequest)))
            .Produces<string>(200, "text/event-stream");
        endpoints.MapPost("/v1/responses", (HttpContext context, AgentCatalog catalog, AgentRuntime runtime) =>
            HandleAsync(context, catalog, runtime, AgentEndpointProtocol.Responses))
            .WithName("CreateAgentResponse").WithTags("OpenAI")
            .WithMetadata(new AgentRequestBodyMetadata(typeof(AgentResponsesRequest)))
            .Produces<ResponseResult>(200, "application/json", "text/event-stream");
        endpoints.MapPost("/v1/chat/completions", (HttpContext context, AgentCatalog catalog, AgentRuntime runtime) =>
            HandleAsync(context, catalog, runtime, AgentEndpointProtocol.ChatCompletions))
            .WithName("CreateAgentChatCompletion").WithTags("OpenAI")
            .WithMetadata(new AgentRequestBodyMetadata(typeof(ChatCompletionOptions)))
            .Produces<ChatCompletion>(200, "application/json", "text/event-stream");
        endpoints.MapPost("/v1/messages", (HttpContext context, AgentCatalog catalog, AgentRuntime runtime) =>
            HandleAsync(context, catalog, runtime, AgentEndpointProtocol.Messages))
            .WithName("CreateAgentMessage").WithTags("Anthropic")
            .WithMetadata(new AgentRequestBodyMetadata(typeof(MessagesRequest)))
            .Produces<MessagesResponse>(200, "application/json", "text/event-stream");
        return endpoints;
    }

    private static async Task HandleAsync(HttpContext context, AgentCatalog catalog, AgentRuntime runtime, AgentEndpointProtocol protocol)
    {
        var ui = protocol == AgentEndpointProtocol.Ui;
        var standard = protocol is AgentEndpointProtocol.ChatCompletions or AgentEndpointProtocol.Messages;
        var ct = context.RequestAborted;
        Task Error(int status, string code, string message) => standard
            ? AgentProtocolOutput.ErrorAsync(context, protocol, status, code, message)
            : ErrorAsync(context, status, code, message);
        AgentInput input;
        JsonElement body;
        McpFormWire.Request? formRequest;
        string? formUiContinuation = null;
        WorkflowResumeRequest? resume = null;
        WorkflowContinuation? saved = null;
        try
        {
            if (!context.Request.HasJsonContentType())
            {
                await Error(415, "invalid_request", "Send the request as JSON.");
                return;
            }
            body = await context.Request.ReadFromJsonAsync<JsonElement>(ct);
            var originalBody = body;
            try { body = McpFormWire.ReadRequest(body, AgentFormExchange.Protocol(protocol), out formRequest); }
            catch (JsonException) { throw AgentMcpForms.Invalid(); }
            if (ui && formRequest?.HasFrontier == true && originalBody.TryGetProperty("messages", out var uiMessages)
                && uiMessages.GetArrayLength() > 0 && uiMessages[uiMessages.GetArrayLength() - 1] is { ValueKind: JsonValueKind.Object } last
                && last.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                formUiContinuation = id.GetString();
            if (standard) resume = AgentProtocolInput.ReadResume(body, protocol == AgentEndpointProtocol.ChatCompletions);
            if (resume is not null && formRequest?.HasFrontier == true) throw AgentMcpForms.Invalid();
            if (resume is null)
                input = standard ? await AgentProtocolInput.ParseAsync(body, catalog, protocol, ct)
                    : await AgentInput.ParseAsync(body, catalog, ui, context, ct);
            else
            {
                var store = context.RequestServices.GetRequiredService<IAgentWorkflowContinuationStore>();
                var bytes = await store.FindAsync(resume.Token, ct);
                saved = bytes is null ? null : JsonSerializer.Deserialize<WorkflowContinuation>(bytes);
                if (saved is null || saved.Protocol != protocol) throw InvalidContinuation();
                body = saved.Request;
                var original = AgentProtocolInput.Decode(body, protocol == AgentEndpointProtocol.ChatCompletions);
                input = new(saved.Targets.Select(target => target.Definition).ToArray(), saved.Workflow, original.History,
                    resume.Stream, original.Options, IncludeUsage: resume.IncludeUsage);
            }
        }
        catch (AgentRequestException error)
        {
            await Error(error.Code switch { "agent_not_found" => 404, "invalid_mcp_form_continuation" => 403, _ => 400 }, error.Code, error.Message);
            return;
        }
        catch (JsonException)
        {
            await Error(400, "invalid_request", "The request contains malformed JSON or unsupported fields.");
            return;
        }
        catch (AgentCatalogUnavailableException)
        {
            await Error(503, "agent_catalog_unavailable", "The agent catalog is unavailable.");
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }

        AgentOutput? output = null;
        AgentProtocolOutput? protocolOutput = null;
        try
        {
            var accounting = CreateAccounting(context);
            var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            long? started = input.Stream ? clock.GetTimestamp() : null;
            var credentials = context.RequestServices.GetService<IAgentGatewayHeaders>();
            var participants = input.Agents;
            var interactiveForms = saved is null && participants.Count == 1 && AgentHostedTools.Read(participants[0]).HasForms;
            if (formRequest?.HasFrontier == true && (!interactiveForms || input.Options?.ToolMode is NoneChatToolMode))
                throw AgentMcpForms.Invalid();
            var router = saved is null && participants.Count > 1 ? input.Workflow.Router : null;
            var providers = (router is null ? participants : participants.Append(router)).SelectMany(AgentRuntime.PotentialProviders)
                .Concat(participants.SelectMany(AgentRuntime.SkillProviders)).Concat(participants.SelectMany(AgentRuntime.SearchProviders));
            var singleProvider = saved?.SingleProvider ?? providers.Distinct(StringComparer.Ordinal).Take(2).Count() == 1;
            var headerCache = new Dictionary<(Agent, AgentModel), IReadOnlyDictionary<string, string>>();
            async ValueTask<IReadOnlyDictionary<string, string>?> SkillCatalogHeaders() => credentials is null
                ? null : await credentials.GetSkillCatalogHeadersAsync(context, ct);

            async ValueTask<IReadOnlyDictionary<string, string>?> HeadersFor(Agent agent, AgentModel model, bool optional)
            {
                if (credentials is null) return AgentRuntime.EmptyHeaders;
                var key = (agent, model);
                if (headerCache.TryGetValue(key, out var headers)) return headers;
                try
                {
                    headers = await credentials.GetHeadersAsync(context, agent.ForModel(model), singleProvider, ct);
                    headerCache.Add(key, headers);
                    return headers;
                }
                catch (AgentGatewayAuthenticationException) when (optional && !ct.IsCancellationRequested) { return null; }
            }

            if (router is not null)
                participants = [await runtime.SelectAgentAsync(router, participants, input.Messages,
                    runtime.ModelHeaders(router.Model!, (await HeadersFor(router, router.Model!, false))!), ct, accounting)];
            // Resolve only the chosen agents, once per workflow run, before running answer inference.
            IReadOnlyList<AgentRunTarget> targets;
            WorkflowToolExchange? exchange = null;
            async Task<string> GetOwnerAsync(IReadOnlyList<AgentRunTarget> resolved)
            {
                var subject = McpResultReviews.Subject(context.User);
                var headers = new List<IReadOnlyDictionary<string, string>>();
                if (subject is null)
                    foreach (var target in resolved)
                        headers.Add((await HeadersFor(target.Definition, target.Model, false))!);
                return context.RequestServices.GetRequiredService<AgentWorkflowOwner>().Identify(subject, headers);
            }

            if (saved is not null)
            {
                var restored = new List<AgentRunTarget>(saved.Targets.Length);
                foreach (var target in saved.Targets)
                    restored.Add(await runtime.CreateTargetAsync(target.Definition, target.Model, HeadersFor, SkillCatalogHeaders));
                targets = restored;
                if (saved.Owner != await GetOwnerAsync(targets)) throw InvalidContinuation();
                if (resume!.Results.Count != saved.Calls.Length || saved.Calls.Any(call => !resume.Results.ContainsKey(call.Call.CallId)))
                    throw new AgentRequestException("Provide exactly one result for each pending workflow tool call.");
                if (resume.MaxOutputTokens is { } max && max != input.Options?.MaxOutputTokens)
                    throw new AgentRequestException("Keep the original 'max_tokens' when resuming a workflow.");
                var store = context.RequestServices.GetRequiredService<IAgentWorkflowContinuationStore>();
                if (!await store.ConsumeAsync(resume.Token, ct)) throw InvalidContinuation();
                exchange = new(saved.Checkpoint, saved.Calls, resume.Results);
            }
            else
            {
                var formModel = interactiveForms && formRequest?.HasFrontier == true
                    ? AgentFormExchange.ReadModel(context, formRequest) : null;
                targets = formModel is null
                    ? await runtime.ResolveTargetsAsync(participants, input.Messages, HeadersFor, ct, accounting, SkillCatalogHeaders)
                    : [await runtime.CreateTargetAsync(participants[0], formModel, HeadersFor, SkillCatalogHeaders)];
                if (standard && input.Agents.Count > 1 && input.Options?.Tools is { Count: > 0 } && input.Options.ToolMode is not NoneChatToolMode)
                    exchange = new();
            }

            var primary = targets[0];
            var model = participants.Count == 1 ? primary.Definition.Name! : input.Workflow.Type;
            var forms = interactiveForms && formRequest is not null ? new AgentFormExchange(context, formRequest, body, primary) : null;
            var formRun = forms is null ? null : await forms.OpenAsync(ct);
            if (standard) protocolOutput = new(context.Response, protocol, model, ct, accounting, clock, started, input.IncludeUsage);
            else output = new(context.Response, model, ui, ct, accounting, clock, started, input.Browser?.Signer, formUiContinuation ?? input.UiContinuationId);
            try
            {
            if (!input.Stream && participants.Count == 1 && exchange is null)
            {
                var result = await runtime.RunResolvedAsync(primary, input.Messages, input.Options, ct, input.Mcp, accounting, standard, formRun);
                if (protocolOutput is not null) await protocolOutput.WriteResultAsync(result);
                else
                {
                    var items = result.Messages.SelectMany(message => message.Contents).SelectMany(content => content switch
                    {
                        NativeResponseContent native => new[] { native.Item },
                        FunctionCallContent call => new ResponseInputItem[] { AgentOutput.FunctionItem(call) },
                        _ => Array.Empty<ResponseInputItem>()
                    });
                    await context.Response.WriteAsJsonAsync(output!.Snapshot("completed", result.Text, nativeItems: items), ResponseJson.Default, ct);
                }
                return;
            }

            var updates = participants.Count == 1 && exchange is null
                ? runtime.StreamResolvedAsync(primary, input.Messages, input.Options, ct, input.Mcp, reportHostedActivity: ui, accounting: accounting, standardProtocol: standard, forms: formRun)
                : runtime.RunWorkflowAsync(input.Workflow, targets, input.Messages.ToList(), input.Options, input.Stream, ct, accounting,
                    reportHostedActivity: ui, standardProtocol: standard, exchange: exchange);
            if (protocolOutput is not null && (!input.Stream || exchange is not null))
            {
                var text = new StringBuilder();
                await foreach (var update in updates.WithCancellation(ct)) text.Append(update.Text);
                string? continuation = null;
                FunctionCallContent[] calls = [];
                if (exchange?.Pending.Count > 0)
                {
                    // Different branches can reuse a provider call ID. Expose only one of each ID per
                    // token; the other request remains pending in the framework checkpoint.
                    var pending = exchange.Pending.Values.OrderBy(call => call.RequestId, StringComparer.Ordinal)
                        .DistinctBy(call => call.Call.CallId, StringComparer.Ordinal).ToArray();
                    calls = pending.Select(call => call.Call).ToArray();
                    var checkpoint = exchange.Checkpoints.Latest ?? throw new InvalidOperationException("The paused workflow did not checkpoint.");
                    var owner = await GetOwnerAsync(targets);
                    var state = new WorkflowContinuation(protocol, owner, singleProvider,
                        targets.Select(target => new WorkflowTarget(target.Definition, target.Model)).ToArray(), input.Workflow, body, checkpoint, pending);
                    continuation = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                    var store = context.RequestServices.GetRequiredService<IAgentWorkflowContinuationStore>();
                    await store.SaveAsync(continuation, JsonSerializer.SerializeToUtf8Bytes(state), ct);
                }
                if (!input.Stream)
                    await protocolOutput.WriteResultAsync(text.ToString(), calls, continuation: continuation);
                else
                {
                    await protocolOutput.StartAsync();
                    if (text.Length > 0) await protocolOutput.WriteAsync(new AgentResponseUpdate(ChatRole.Assistant, text.ToString()));
                    foreach (var call in calls) await protocolOutput.WriteAsync(new AgentResponseUpdate(ChatRole.Assistant, new List<AIContent> { call }));
                    await protocolOutput.CompleteAsync(continuation);
                }
                return;
            }
            if (!input.Stream)
            {
                var text = new StringBuilder();
                await foreach (var update in updates.WithCancellation(ct))
                    text.Append(update.Text);
                await context.Response.WriteAsJsonAsync(output!.Snapshot("completed", text.ToString()), ResponseJson.Default, ct);
                return;
            }

            // A form pause is its own reply, not a suffix on a partially streamed provider message.
            // Keep speculative updates only until we know whether this interactive run paused.
            if (formRun is not null) updates = BufferFormTurnAsync(updates, ct);
            await using var stream = updates.GetAsyncEnumerator(ct);
            // Keep upstream connect/authorization failures as HTTP errors until an event is available.
            var more = await stream.MoveNextAsync();
            if (protocolOutput is not null) await protocolOutput.StartAsync();
            else await output!.StartAsync();
            while (more)
            {
                if (protocolOutput is not null) await protocolOutput.WriteAsync(stream.Current);
                else await output!.WriteAsync(stream.Current);
                more = await stream.MoveNextAsync();
            }
            if (protocolOutput is not null) await protocolOutput.CompleteAsync();
            else await output!.CompleteAsync();
            }
            catch (AgentMcpFormPause pause) when (forms is not null && !context.Response.HasStarted)
            {
                var calls = forms.Issue(pause);
                if (ui)
                {
                    await output!.StartAsync();
                    foreach (var call in calls) await output.WriteFormAsync(call);
                    await output.CompleteAsync(inputRequired: true);
                }
                else await AgentFormExchange.WriteNativeAsync(context.Response, AgentFormExchange.Protocol(protocol), model, input.Stream, calls, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (AgentRequestException error) when (!context.Response.HasStarted)
        {
            await Error(error.Code == "invalid_mcp_form_continuation" ? 403 : 400, error.Code, error.Message);
        }
        catch (AgentGatewayAuthenticationException error) when (!context.Response.HasStarted)
        {
            if (!error.Forbidden) context.Response.Headers.WWWAuthenticate = "Bearer";
            await Error(error.Forbidden ? 403 : 401, "gateway_authentication", error.Message);
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            // Only carry diagnostics from the gateway boundary or intentionally public host errors.
            var upstream = FindUpstreamFailure(error);
            var (status, code, fallback) = (upstream ?? error) switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } http =>
                    ((int)http.StatusCode!.Value, "upstream_authentication", "The gateway rejected the credentials."),
                HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } =>
                    (429, "rate_limit_exceeded", "The gateway rate limit was reached."),
                ResponsesHttpException { StatusCode: { } statusCode } when (int)statusCode is >= 400 and <= 599 =>
                    ((int)statusCode, "upstream_error", "The gateway rejected the agent request."),
                AgentGatewayHttpException { StatusCode: { } statusCode } when (int)statusCode is >= 400 and <= 599 =>
                    ((int)statusCode, "upstream_error", "The gateway rejected the agent request."),
                AgentRequestException invalid => (400, invalid.Code, invalid.Message),
                HostedToolFailure failure => (failure.Status, failure.Code, failure.Message),
                OperationCanceledException => (504, "upstream_timeout", "The gateway did not respond in time."),
                _ => (502, "upstream_error", "The gateway could not complete the agent run.")
            };
            var message = upstream switch
            {
                ResponsesHttpException http => http.Diagnostic ?? fallback,
                AgentGatewayHttpException http => http.Diagnostic ?? fallback,
                AgentUpstreamStreamException streamError => streamError.Diagnostic ?? fallback,
                _ => fallback
            };
            if (context.Response.HasStarted)
            {
                if (input.Stream && protocolOutput is not null) await protocolOutput.FailAsync(status, code, message);
                else if (input.Stream && output is not null) await output.FailAsync(code, message);
                else context.Abort();
            }
            else await Error(status, code, message);
        }
    }

    private static AgentRunAccounting CreateAccounting(HttpContext context)
    {
        if (context.RequestServices.GetService<UsageRecorder>() is not { } recorder ||
            context.GetEndpoint() is not RouteEndpoint { RoutePattern.RawText: { } path })
            return new();

        var accounting = new AgentRunAccounting(trackTelemetry: true);
        var endpoint = path.StartsWith('/') ? path : "/" + path;
        context.Response.OnCompleted(() => Task.WhenAll(accounting.TelemetrySnapshot().Select(row =>
            recorder.RecordAsync(context.User, endpoint, row.Provider, row.AgentId, row.Usage, row.Cost))));
        return accounting;
    }

    private static Exception? FindUpstreamFailure(Exception error, int depth = 0) => error switch
    {
        ResponsesHttpException or AgentGatewayHttpException or AgentUpstreamStreamException or AgentRequestException or HostedToolFailure => error,
        AggregateException { InnerExceptions.Count: 1 } aggregate when depth < 8 => FindUpstreamFailure(aggregate.InnerExceptions[0], depth + 1),
        not AggregateException when depth < 8 && error.InnerException is { } inner => FindUpstreamFailure(inner, depth + 1),
        _ => null
    };

    private static async IAsyncEnumerable<AgentResponseUpdate> BufferFormTurnAsync(IAsyncEnumerable<AgentResponseUpdate> source,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        List<AgentResponseUpdate> frames = [];
        await foreach (var frame in source.WithCancellation(ct)) frames.Add(frame);
        foreach (var frame in frames) yield return frame;
    }

    private static AgentRequestException InvalidContinuation() => new("The workflow continuation is invalid, expired, or already used.", "invalid_workflow_continuation");

    private static Task ErrorAsync(HttpContext context, int status, string code, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error = new { code, message } }, context.RequestAborted);
    }
}
