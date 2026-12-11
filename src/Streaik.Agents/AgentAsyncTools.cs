using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Streaik.Responses;
using Streaik.Tools;

namespace Streaik.Agents;

// A provider round is serialized, but dispatched tools may overlap it. The enclosing
// IChatClient invocation drains or cancels and joins its jobs before releasing the tool turn.
internal sealed class AgentAsyncTools(bool messages, int waitSeconds, CancellationToken ct) : IAsyncDisposable
{
    internal const string Handle = "task_handle";
    private const int MaxJobs = 16;
    private readonly CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
    private readonly Dictionary<string, Job> jobs = new(StringComparer.Ordinal);
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    private sealed record Job(string Name, Task<Execution> Completion) { public bool Delivered { get; set; } }
    internal sealed record Execution(string Id, string Text, JsonElement Input, JsonElement? Output = null, string? Error = null,
        McpExecutionApproval? Approval = null);
    internal sealed record Answer(string Id, string Text, string? Status = null);
    internal sealed record Batch(Answer[] Answers, Execution? Approval = null);

    internal bool Pending => jobs.Values.Any(job => !job.Delivered);
    internal string WaitName => messages ? "wait" : WaitToolDefinition.OpenAIName;
    internal static JsonElement WaitSchema { get; } = JsonSerializer.SerializeToElement(new
    {
        type = "object", properties = new { task_handles = new { type = "array", items = new { type = "string" } } },
        required = new[] { "task_handles" }, additionalProperties = false
    });

    internal static void EnableResponses(ResponseToolDefinition tool)
    {
        var fields = tool.Extra!;
        if (JsonNode.Parse(fields["parameters"].GetRawText()) is not JsonObject schema || schema["type"]?.ToString() != "object"
            || schema["properties"] is not (null or JsonObject) || schema["required"] is not (null or JsonArray))
            throw Invalid("An async function needs an object argument schema.");
        var properties = (JsonObject)(schema["properties"] ??= new JsonObject());
        var required = (JsonArray)(schema["required"] ??= new JsonArray());
        if (properties.ContainsKey(Handle) || required.Any(value => value?.ToString() == Handle))
            throw Invalid("The task_handle field is reserved for async functions.");
        properties[Handle] = new JsonObject { ["type"] = "string", ["description"] = "Choose a fresh task handle unique in this conversation." };
        required.Add(Handle);
        fields["parameters"] = JsonSerializer.SerializeToElement(schema);
        fields["async"] = JsonSerializer.SerializeToElement(true);
    }

    internal void Reserve(IEnumerable<string> ids, IEnumerable<ResponseFunctionCallItem>? history = null)
    {
        seen.UnionWith(ids);
        if (messages || history is null) return;
        foreach (var call in history.Where(call => call.Async == true))
        {
            using var args = JsonDocument.Parse(call.Arguments);
            if (args.RootElement.ValueKind == JsonValueKind.Object && args.RootElement.TryGetProperty(Handle, out var field)
                && ValidHandle(field) is { } handle)
                jobs.TryAdd(handle, new(call.CallId, Task.FromResult(new Execution(call.CallId, "", default))) { Delivered = true });
        }
    }

    internal async Task<Batch> ProcessAsync(HostedToolTurn? tools, IReadOnlyList<ResponseFunctionCallItem> calls,
        Func<HostedToolActivity, Task>? observe = null)
    {
        var functions = tools?.Functions().ToDictionary(tool => tool.Name, StringComparer.Ordinal);
        var waits = calls.Where(call => call.Name == WaitName).ToArray();
        if (calls.Count > MaxJobs || waits.Length > 1 || calls.Any(call => string.IsNullOrWhiteSpace(call.CallId) || !seen.Add(call.CallId)
            || call.Namespace is { Length: > 0 } || call.Caller is not (null or { Type: "direct" }))) throw Invalid();
        var wait = waits.SingleOrDefault();
        int seconds = waitSeconds;
        HashSet<string>? requested = null;
        if (wait is not null)
        {
            if (wait.Async == true) throw Invalid();
            var input = Arguments(wait);
            if (messages && input.TryGetProperty("timeout_seconds", out var timeout))
                seconds = timeout.ValueKind == JsonValueKind.Number && timeout.TryGetInt32(out var value) && value >= 0
                    ? Math.Min(value, waitSeconds) : throw Invalid();
            if (!messages)
            {
                if (!input.TryGetProperty("task_handles", out var handles) || handles.ValueKind != JsonValueKind.Array
                    || handles.GetArrayLength() is 0 or > MaxJobs) throw Invalid();
                requested = new(StringComparer.Ordinal);
                foreach (var element in handles.EnumerateArray())
                    if (ValidHandle(element) is not { } handle || !requested.Add(handle)) throw Invalid();
            }
        }

        var plans = calls.Where(call => call != wait).Select(call =>
        {
            var known = functions?.GetValueOrDefault(call.Name) ?? throw Invalid("An async round cannot mix agent calls with another tool executor.");
            if (!known.Async && call.Async == true) throw Invalid();
            var background = known.Async && (messages || call.Async == true);
            var arguments = Arguments(call);
            var key = messages && background ? call.CallId : null;
            if (!messages && known.Async)
            {
                if (arguments.TryGetProperty(Handle, out var handle))
                {
                    key = ValidHandle(handle) ?? throw Invalid();
                    arguments = JsonSerializer.SerializeToElement(arguments.EnumerateObject()
                        .Where(field => field.Name != Handle).ToDictionary(field => field.Name, field => field.Value));
                }
                else if (background) throw Invalid();
            }
            return (Call: call, Input: arguments, Background: background, Key: key);
        }).ToArray();
        var launches = plans.Where(plan => plan.Background).Select(plan => plan.Key!).ToArray();
        if (jobs.Values.Count(job => !job.Delivered) + launches.Length > MaxJobs || launches.Distinct(StringComparer.Ordinal).Count() != launches.Length
            || launches.Any(jobs.ContainsKey)) throw Invalid();

        var earlier = messages ? jobs.Keys.ToHashSet(StringComparer.Ordinal) : null;
        List<Answer> answers = [];
        foreach (var (call, input, background, key) in plans)
        {
            ct.ThrowIfCancellationRequested();
            var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var work = InvokeAsync(tools!, call, input, dispatched, observe);
            if (background) jobs.Add(key!, new(call.Name, work));
            if (background) await Task.WhenAny(dispatched.Task, work).WaitAsync(ct);
            if (background && dispatched.Task.IsCompleted)
            {
                if (messages) answers.Add(new(call.CallId, $"Tool call {call.CallId} is still running.", "running"));
                continue;
            }
            var result = await work;
            if (result.Approval is not null)
            {
                if (background) jobs.Remove(key!);
                if (plans.Length != 1 || wait is not null || Pending)
                    throw Invalid("The agent cannot pause for approval while async tools are pending; no unapproved tool was dispatched.");
                return new([], result);
            }
            if (background) jobs[key!].Delivered = true;
            answers.Add(await FinishAsync(call.Name, result, key, observe));
        }

        var eligible = jobs.Where(entry => !entry.Value.Delivered && (earlier is null || earlier.Contains(entry.Key))
            && (requested is null || requested.Contains(entry.Key))).ToArray();
        var stopwatch = Stopwatch.StartNew();
        if (eligible.Length != 0 && (calls.Count == 0 || wait is not null && (!messages || calls.Count == 1)))
        {
            var work = eligible.Select(entry => entry.Value.Completion).ToArray();
            Task completion = messages || wait is null ? Task.WhenAny(work) : Task.WhenAll(work);
            try { await completion.WaitAsync(TimeSpan.FromSeconds(seconds), ct); }
            catch (TimeoutException) when (wait is not null) { }
            catch (TimeoutException) { throw Invalid("Async agent tools did not settle before the continuation deadline."); }
        }

        List<string> completed = [];
        foreach (var (key, job) in eligible.Where(entry => entry.Value.Completion.IsCompleted))
        {
            var result = await job.Completion;
            answers.Add(await FinishAsync(job.Name, result, key, observe));
            completed.Add(key);
            job.Delivered = true;
        }
        if (wait is not null)
        {
            var status = messages ? completed.Count > 0 ? "A result arrived." : Pending
                ? $"No news. The wait ended after {(int)stopwatch.Elapsed.TotalSeconds} seconds." : "No call is running."
                : JsonSerializer.Serialize(new { status = requested!.All(key => jobs.GetValueOrDefault(key)?.Delivered == true) ? "completed" : "pending_or_unknown", completed_task_handles = completed });
            if (messages) answers.Insert(0, new(wait.CallId, status));
            else answers.Add(new(wait.CallId, status));
        }
        return new(answers.ToArray());
    }

    private async Task<Execution> InvokeAsync(HostedToolTurn tools, ResponseFunctionCallItem call, JsonElement input,
        TaskCompletionSource dispatched, Func<HostedToolActivity, Task>? observe)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        string? error = null;
        try
        {
            var outcome = await tools.InvokeAsync(call.Name, call.CallId, input, async activity =>
            {
                if (activity is { Output: null, Error: null })
                {
                    if (observe is not null) await observe(activity);
                    dispatched.TrySetResult();
                }
                else error = activity.Error;
            }, deadline.Token);
            if (outcome is McpCallOutcome.ApprovalRequired approval) return new(call.CallId, "", input, Approval: approval.Approval);
            if (outcome is McpCallOutcome.Completed completed)
                return new(call.CallId, HostedToolOutput.Text(completed.Output), input, completed.Output, error);
            throw Invalid();
        }
        catch (OperationCanceledException) when (!lifetime.IsCancellationRequested && deadline.IsCancellationRequested)
        { return new(call.CallId, "The agent tool timed out.", input, Error: "The agent tool timed out."); }
        catch (HostedToolFailure failure) when (dispatched.Task.IsCompleted)
        { return new(call.CallId, failure.Message, input, Error: failure.Message); }
    }

    private async Task<Answer> FinishAsync(string? name, Execution result, string? key, Func<HostedToolActivity, Task>? observe)
    {
        if (name is not null && observe is not null && (result.Output is not null || result.Error is not null))
            await observe(new(name, result.Id, result.Input, result.Error is null ? result.Output : null, result.Error));
        var text = !messages && key is not null ? JsonSerializer.Serialize(new { task_handle = key, output = result.Text, is_error = result.Error is not null }) : result.Text;
        return new(result.Id, text, messages && result.Error is not null ? "failed" : null);
    }

    private static JsonElement Arguments(ResponseFunctionCallItem call)
    {
        if (call.Arguments.Length > 65536) throw Invalid();
        using var json = JsonDocument.Parse(call.Arguments, new JsonDocumentOptions { AllowDuplicateProperties = false });
        return json.RootElement.ValueKind == JsonValueKind.Object ? json.RootElement.Clone() : throw Invalid();
    }

    private static string? ValidHandle(JsonElement value) => value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 128 } text
        && !text.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch)) ? text : null;

    internal static AgentRequestException Invalid(string message = "Invalid async agent tool call or reused task handle.") => new(message, "invalid_async_agent_tool");

    public async ValueTask DisposeAsync()
    {
        try { await lifetime.CancelAsync(); await Task.WhenAll(jobs.Values.Select(job => job.Completion)); }
        catch { /* The dispatch path owns errors. Observe outstanding work before disposing the turn. */ }
        finally { lifetime.Dispose(); }
    }
}

// Constructed only by the runtime; ordinary incoming tool history cannot claim a running/late result.
internal sealed class AgentAsyncResultContent(AgentAsyncTools.Answer answer) : AIContent
{
    internal AgentAsyncTools.Answer Answer { get; } = answer;
}
