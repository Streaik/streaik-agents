using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Streaik.Responses;
using Streaik.Tools;

namespace Streaik.Agents;

internal sealed class AgentGatewayHttpException(HttpStatusCode status, string? diagnostic)
    : HttpRequestException("The gateway rejected the agent request.", null, status)
{
    public string? Diagnostic { get; } = diagnostic;
}

internal sealed record NativeFunction(string Name, string? Description, JsonElement Schema, bool? DeferLoading = null);
internal sealed record NativeCall(string? Id, string? Name, string? Arguments, JsonElement Metadata = default);
internal sealed record NativeRequest(AgentModel Model, List<ChatMessage> History, string? Instructions, ChatOptions? Options,
    IReadOnlyList<NativeFunction> Tools, IReadOnlyList<NativeFunction> GatewayTools, ChatToolMode? ToolMode, bool? Parallel, bool Stream,
    int? NativeWaitSeconds = null, bool HasFormHistory = false);

internal sealed class NativeRound
{
    public string? Id { get; set; }
    public string? Model { get; set; }
    public string Text { get; set; } = string.Empty;
    public ChatFinishReason? Finish { get; set; }
    public string? StopReason { get; set; }
    public List<NativeCall> Calls { get; } = [];
    public ResponseUsage? Usage { get; set; }
    public JsonElement Gateway { get; set; }
    public AIContent? Replay { get; set; }
    public Streaik.Tools.McpContextBlock[]? McpContext { get; set; }
}

internal abstract class NativeGatewayProtocol
{
    private static readonly HashSet<string> UnsupportedMetadata = new(StringComparer.OrdinalIgnoreCase)
    {
        "background", "previous_response_id", "previousResponseId", "conversation", "multi_agent", "multiAgent", "mcp_servers", "mcpServers",
        AgentExecutionApproval.ProofsKey, AgentExecutionApproval.HistoryKey
    };

    private static readonly HashSet<string> RuntimeMetadata = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "messages", "input", "system", "instructions", "stream", "stream_options", "store", "tool_choice", "toolChoice",
        "parallel_tool_calls", "parallelToolCalls", "functions", "function_call", "functionCall", "web_search_options", "webSearchOptions",
        "n", "modalities", "audio", "headers", "authorization", "api-key", "api_key", "apiKey", "x-api-key",
        "provider_options", "providerOptions", "provider_metadata", "providerMetadata"
    };

    protected abstract string Route { get; }
    protected abstract HttpContent Encode(NativeRequest request);
    public abstract NativeRound Decode(JsonElement body);
    public abstract IAsyncEnumerable<string> DecodeStreamAsync(Stream stream, NativeRound result,
        Func<string?, AgentUpstreamStreamException> failure, CancellationToken ct);

    public HttpRequestMessage CreateRequest(HttpClient gateway, IReadOnlyDictionary<string, string> headers, NativeRequest input)
    {
        ValidateHistory(input.History);
        // The route is a fixed relative path. A leading slash would discard the configured gateway base path.
        var request = new HttpRequestMessage(HttpMethod.Post, Route) { Content = Encode(input) };
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(input.Stream ? "text/event-stream" : "application/json"));
        if (Route == MessagesGatewayProtocol.Path && AgentRuntime.GetProvider(input.Model) == "anthropic"
            && input.Model.Id is { } id && id != "anthropic/agent" && !id.StartsWith("anthropic/agent/", StringComparison.Ordinal)
            && !request.Headers.Contains("anthropic-version") && !gateway.DefaultRequestHeaders.Contains("anthropic-version"))
            request.Headers.Add("anthropic-version", input.NativeWaitSeconds is not null || input.GatewayTools.Any(tool => tool.Name == "wait")
                ? "2026-10-21" : "2023-06-01");
        return request;
    }

    internal async Task<JsonElement[]> CaptureHistoryAsync(NativeRequest input, CancellationToken ct)
    {
        using var content = Encode(input);
        using var document = JsonDocument.Parse(await content.ReadAsStringAsync(ct));
        return document.RootElement.GetProperty("messages").EnumerateArray().Select(message => message.Clone()).ToArray();
    }

    public static async Task EnsureSuccessAsync(HttpResponseMessage response, Func<string?, string?> sanitize, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        const int max = 16 * 1024;
        string? diagnostic = null;
        if (response.Content.Headers.ContentLength is not > max && response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                var bytes = new byte[max + 1];
                var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, deadline.Token);
                if (count <= max)
                {
                    using var json = JsonDocument.Parse(bytes.AsMemory(0, count));
                    diagnostic = sanitize(ErrorMessage(json.RootElement));
                }
            }
            catch (Exception error) when (!ct.IsCancellationRequested && error is JsonException or IOException or HttpRequestException or OperationCanceledException) { }
        }
        ct.ThrowIfCancellationRequested();
        throw new AgentGatewayHttpException(response.StatusCode, diagnostic);
    }

    protected static async IAsyncEnumerable<string> Frames(Stream stream, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var frame in SseParser.Create(stream).EnumerateAsync(ct)) yield return frame.Data;
    }

    public static string? ErrorMessage(JsonElement body) => body.ValueKind == JsonValueKind.Object
        && body.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
        && error.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;

    protected static bool HasError(JsonElement body) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out _);

    protected static Dictionary<string, JsonElement> ReadMetadata(AgentModel model, string[] supported)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var provider = AgentRuntime.GetProvider(model);
        foreach (var (name, value) in model.ProviderMetadata ?? [])
        {
            // The configuration is already scoped to the selected model. Do not allow an alternate
            // options envelope or a native field to override controls owned by the agent runtime.
            if (RuntimeMetadata.Contains(name) || name.Equals(provider, StringComparison.OrdinalIgnoreCase)
                || value.ValueKind == JsonValueKind.Undefined) continue;
            var canonical = supported.FirstOrDefault(field => field.Equals(name, StringComparison.OrdinalIgnoreCase));
            var special = name.Equals("container", StringComparison.OrdinalIgnoreCase) || name.Equals("tools", StringComparison.OrdinalIgnoreCase);
            if (UnsupportedMetadata.Contains(name) || canonical is null && special)
            {
                if (value.ValueKind == JsonValueKind.Null || name.Equals("tools", StringComparison.OrdinalIgnoreCase)
                    && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0) continue;
                throw Unsupported("The configured provider options use tools, continuation, or background features that this agent transport does not support.");
            }
            if (canonical is not null && value.ValueKind == JsonValueKind.Null) continue;
            if (!fields.TryAdd(canonical ?? name, value))
                throw InvalidOptions();
        }
        return fields;
    }

    protected static HttpContent EncodeWithOptions<T>(T request, Dictionary<string, JsonElement> fields, JsonSerializerOptions json)
    {
        if (fields.Count == 0) return JsonContent.Create(request, options: json);
        try
        {
            foreach (var field in JsonSerializer.SerializeToElement(request, json).EnumerateObject())
                if (field.Value.ValueKind != JsonValueKind.Null)
                {
                    fields.Remove(field.Name);
                    fields.Add(field.Name, field.Value);
                }
            var merged = JsonSerializer.SerializeToElement(fields);
            // Validate known wire fields, but serialize the merged JSON so native values are not normalized away.
            _ = merged.Deserialize<T>(json);
            return JsonContent.Create(merged, options: json);
        }
        catch (JsonException) { throw InvalidOptions(); }
    }

    protected static int? TokenLimit(Dictionary<string, JsonElement> fields, string name)
        => !fields.TryGetValue(name, out var value) ? null
            : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var tokens) && tokens > 0 ? tokens : throw InvalidOptions();

    internal static NativeFunction GatewayTool(HostedToolDefinition tool)
    {
        var descriptor = JsonSerializer.SerializeToElement(tool, HostedToolsJson.Options);
        var name = descriptor.GetProperty("type").GetString()!;
        var options = descriptor.EnumerateObject().Where(field => field.Name != "type")
            .ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
        // The gateway extracts these named schema options before the tool list reaches the provider.
        return new(name, null, JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["type"] = "object", [name] = options
        }));
    }

    internal static bool IsGatewayToolMarker(string name) => HostedToolsJson.IsHostedKind(name) || name == SelectModelDefinition.Name;

    protected static string ResultText(FunctionResultContent result) => result.Result switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } json => json.GetString()!,
        _ => JsonSerializer.Serialize(result.Result)
    };

    protected static string Role(ChatMessage message) => message.Role.Value switch
    {
        "user" or "assistant" or "system" or "developer" or "tool" => message.Role.Value,
        _ => throw Unsupported("The selected agent transport does not support this message role.")
    };

    private static void ValidateHistory(IEnumerable<ChatMessage> history)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new HashSet<string>(StringComparer.Ordinal);
        string? previous = null;
        foreach (var message in history)
        {
            var role = Role(message);
            if (pending.Count > 0 && role != "tool" && (role != "assistant" || previous != "assistant")) throw InvalidHistory();
            foreach (var item in message.Contents)
            {
                if (item is FunctionCallContent call && (role != "assistant" || string.IsNullOrWhiteSpace(call.CallId)
                    || string.IsNullOrWhiteSpace(call.Name) || !seen.Add(call.CallId) || !pending.Add(call.CallId))) throw InvalidHistory();
                if (item is FunctionResultContent result && (role != "tool" || !pending.Remove(result.CallId))) throw InvalidHistory();
                if (item is TextContent && role == "tool") throw InvalidHistory();
            }
            previous = role;
        }
        if (pending.Count != 0) throw InvalidHistory();
    }

    private static AgentRequestException InvalidHistory() => new("Function history requires assistant calls and exactly one matched tool result per call.", "invalid_agent_tool_history");

    protected static AgentRequestException InvalidOptions() => new("Invalid model options for the selected agent transport.", "invalid_agent_model_options");
    internal static AgentRequestException Unsupported(string message) => new(message, "unsupported_transport_feature");
    protected static InvalidOperationException InvalidReply() => new("The gateway returned an invalid or incomplete agent response.");
}
