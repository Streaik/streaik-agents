using System.Text.Json;
using Streaik.Tools;

namespace Streaik.Agents;

// A form pauses a single model turn. The protected checkpoint keeps the actual upstream
// history, never a live MCP connection or the projected public tool calls.
internal sealed class AgentMcpForms(bool gatewayEnabled, AgentMcpForms.Checkpoint? saved,
    IReadOnlyDictionary<string, JsonElement> answers)
{
    internal sealed record Checkpoint(JsonElement[] History, McpFormContinuation? Operation,
        McpFormWire.Call[]? UpstreamCalls);

    internal async Task<Resume?> ResumeAsync(HostedToolTurn? hosted, CancellationToken ct)
    {
        if (saved is null) return null;
        if (saved.UpstreamCalls is { } upstream)
            return new(saved.History, GatewayCalls: upstream.Select((call, index) => (call, answers[Index(index)])).ToArray());
        var operation = saved.Operation ?? throw Invalid();
        var keyed = operation.Keys.Select((key, index) => (key, answers[Index(index)])).ToDictionary(pair => pair.key, pair => pair.Item2, StringComparer.Ordinal);
        if (hosted is null || !operation.Accepts(keyed)) throw Invalid();
        var outcome = await hosted.ResumeFormAsync(operation, keyed, ct);
        if (outcome is McpCallOutcome.InputRequired pending) throw PauseLocal(saved.History, pending);
        if (outcome is not McpCallOutcome.Completed completed) throw Invalid();
        return new(saved.History, operation.CallId, HostedToolOutput.Text(completed.Output));
    }

    internal sealed record Resume(JsonElement[] History, string? CallId = null, string? Result = null,
        (McpFormWire.Call Call, JsonElement Answer)[]? GatewayCalls = null)
    {
        internal JsonElement[] Input(McpFormWire.Protocol protocol)
        {
            var calls = GatewayCalls ?? [];
            var name = McpFormContinuation.InputToolName;
            object[] items = protocol switch
            {
                McpFormWire.Protocol.Chat =>
                    [new { role = "assistant", tool_calls = calls.Select(pair => new { id = pair.Call.Id, type = "function", function = new { name, arguments = pair.Call.Input.GetRawText() }, provider_metadata = pair.Call.Metadata }) },
                        .. calls.Select(pair => (object)new { role = "tool", tool_call_id = pair.Call.Id, content = pair.Answer.GetRawText() })],
                McpFormWire.Protocol.Messages =>
                    [new { role = "assistant", content = calls.Select(pair => new { type = "tool_use", id = pair.Call.Id, name, input = pair.Call.Input, provider_metadata = pair.Call.Metadata }) },
                        new { role = "user", content = calls.Select(pair => new { type = "tool_result", tool_use_id = pair.Call.Id, content = pair.Answer.GetRawText() }) }],
                McpFormWire.Protocol.Responses =>
                    [.. calls.Select(pair => (object)new { type = "function_call", call_id = pair.Call.Id, name, arguments = pair.Call.Input.GetRawText(), provider_metadata = pair.Call.Metadata }),
                        .. calls.Select(pair => (object)new { type = "function_call_output", call_id = pair.Call.Id, output = pair.Answer.GetRawText() })],
                _ => throw Invalid()
            };
            return [.. History, .. items.Select(item => JsonSerializer.SerializeToElement(item))];
        }
    }

    internal AgentMcpFormPause? GatewayPause(IEnumerable<McpFormWire.Call> calls, Func<JsonElement[]> history)
    {
        var batch = calls.ToArray();
        if (batch.Length == 0) return null;
        if (!gatewayEnabled || batch.Any(call => !McpFormWire.IsId(call.Id) || !IsForm(call.Input)) ||
            batch.Select(call => call.Id).Distinct(StringComparer.Ordinal).Count() != batch.Length ||
            !batch.Any(call => call.Metadata?.GetValueOrDefault("streaik")?.ContainsKey(McpFormWire.TicketKey) == true))
            throw Invalid();
        return new(new(history(), null, batch), batch.Select(call => call.Input).ToArray());
    }

    internal static AgentMcpFormPause PauseLocal(JsonElement[] history, McpCallOutcome.InputRequired pending)
        => new(new(history, pending.Continuation, null), pending.Continuation.Keys.Select(key => pending.Forms[key]).ToArray());

    internal static McpFormWire.Call GatewayCall(string? id, string? name, string? arguments, JsonElement metadata)
    {
        if (!McpFormWire.IsId(id) || !McpFormWire.IsReserved(name) || arguments is null) throw Invalid();
        return new(id!, JsonSerializer.Deserialize<JsonElement>(arguments), metadata.ValueKind == JsonValueKind.Object
            ? metadata.Deserialize<Dictionary<string, Dictionary<string, object>?>>() : null);
    }

    private static bool IsForm(JsonElement input) => input.ValueKind == JsonValueKind.Object
        && input.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String && method.ValueEquals("elicitation/create");

    internal static object? Canonical(JsonElement item) => item.ValueKind switch
    {
        JsonValueKind.Object => new SortedDictionary<string, object?>(item.EnumerateObject().ToDictionary(
            property => property.Name, property => Canonical(property.Value), StringComparer.Ordinal), StringComparer.Ordinal),
        JsonValueKind.Array => item.EnumerateArray().Select(Canonical).ToArray(),
        JsonValueKind.Undefined => null,
        _ => item
    };

    internal static string Index(int index) => index.ToString(System.Globalization.CultureInfo.InvariantCulture);
    internal static AgentRequestException Invalid() => new("Invalid, incomplete, expired, or already used hosted MCP form continuation.", "invalid_mcp_form_continuation");
}

internal sealed class AgentMcpFormPause(AgentMcpForms.Checkpoint checkpoint, JsonElement[] forms) : Exception
{
    internal AgentMcpForms.Checkpoint Checkpoint { get; } = checkpoint;
    internal JsonElement[] Forms { get; } = forms;
}
