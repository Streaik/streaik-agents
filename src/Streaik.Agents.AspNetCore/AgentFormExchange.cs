using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Tools;

namespace Streaik.Agents.AspNetCore;

internal sealed class AgentFormExchange(HttpContext context, McpFormWire.Request request, JsonElement body, AgentRunTarget target)
{
    private const int MaxTicket = 512 * 1024;
    private const int MaxRounds = 12;
    private readonly IMcpFormReplayStore replay = context.RequestServices.GetRequiredService<IMcpFormReplayStore>();
    private int round;

    private sealed record Ticket(string Id, string Scope, DateTimeOffset Expires, int Round, int Count, AgentModel Model, AgentMcpForms.Checkpoint Checkpoint);

    internal static McpFormWire.Protocol Protocol(AgentEndpointProtocol protocol) => protocol switch
    {
        AgentEndpointProtocol.Ui => McpFormWire.Protocol.Vercel,
        AgentEndpointProtocol.Responses => McpFormWire.Protocol.Responses,
        AgentEndpointProtocol.ChatCompletions => McpFormWire.Protocol.Chat,
        AgentEndpointProtocol.Messages => McpFormWire.Protocol.Messages,
        _ => throw new ArgumentOutOfRangeException(nameof(protocol))
    };

    internal static AgentModel ReadModel(HttpContext context, McpFormWire.Request request) => ReadTicket(context, request).Model;

    private static Ticket ReadTicket(HttpContext context, McpFormWire.Request request)
    {
        if (request.Ticket is not { Length: > 0 and <= MaxTicket } token) throw AgentMcpForms.Invalid();
        try
        {
            var ticket = JsonSerializer.Deserialize<Ticket>(Protector(context).Unprotect(token));
            return ticket is { } && ticket.Expires > DateTimeOffset.UtcNow ? ticket : throw AgentMcpForms.Invalid();
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException) { throw AgentMcpForms.Invalid(); }
    }

    internal async Task<AgentMcpForms> OpenAsync(CancellationToken ct)
    {
        AgentMcpForms.Checkpoint? checkpoint = null;
        Dictionary<string, JsonElement> answers = new(StringComparer.Ordinal);
        if (request.HasFrontier)
        {
            var ticket = ReadTicket(context, request);
            if (ticket.Scope != Scope() || ticket.Expires <= DateTimeOffset.UtcNow || ticket.Round is < 1 or > MaxRounds || ticket.Count is < 1
                || request.Calls.Length != ticket.Count || request.Answers.Count != ticket.Count) throw AgentMcpForms.Invalid();
            for (var index = 0; index < ticket.Count; index++)
            {
                var id = McpFormWire.CallId(ticket.Id, index);
                if (!request.Calls.Contains(id, StringComparer.Ordinal) || !request.Answers.TryGetValue(id, out var answer)
                    || !McpFormContinuation.IsAnswer(answer)) throw AgentMcpForms.Invalid();
                answers.Add(AgentMcpForms.Index(index), answer);
            }
            checkpoint = ticket.Checkpoint;
            if (!await replay.TryConsumeAsync(ticket.Id, ticket.Expires, ct)) throw AgentMcpForms.Invalid();
            round = ticket.Round;
        }
        return new(target.Tools.Server.OfType<McpToolDefinition>().Any(tool => tool.SupportsFormElicitation && tool.Allows(ToolCaller.Direct)), checkpoint, answers);
    }

    internal McpFormWire.Call[] Issue(AgentMcpFormPause pause)
    {
        if (round >= MaxRounds || pause.Forms.Length == 0)
            throw new AgentRequestException("The hosted MCP form round limit was reached.", "mcp_form_round_limit");
        var id = Guid.NewGuid().ToString("N");
        var ticket = new Ticket(id, Scope(), DateTimeOffset.UtcNow.AddMinutes(15), round + 1, pause.Forms.Length, target.Model, pause.Checkpoint);
        var state = JsonSerializer.Serialize(ticket);
        if (state.Length > MaxTicket) throw TooLarge();
        var token = Protector(context).Protect(state);
        if (token.Length > MaxTicket) throw TooLarge();
        return pause.Forms.Select((form, index) => new McpFormWire.Call(McpFormWire.CallId(id, index), form,
            index == 0 ? new() { ["streaik"] = new() { [McpFormWire.TicketKey] = token } } : null)).ToArray();
    }

    internal static async Task WriteNativeAsync(HttpResponse response, McpFormWire.Protocol protocol, string model, bool stream,
        McpFormWire.Call[] calls, CancellationToken ct)
    {
        if (stream)
        {
            response.ContentType = "text/event-stream";
            response.Headers.CacheControl = "no-cache";
        }
        await McpFormWire.WriteNativeAsync(protocol, model, stream, calls,
            data => response.WriteAsJsonAsync(data, ct), async (data, type) =>
            {
                if (type is not null) await response.WriteAsync($"event: {type}\n", ct);
                await response.WriteAsync($"data: {JsonSerializer.Serialize(data, JsonSerializerOptions.Web)}\n\n", ct);
                await response.Body.FlushAsync(ct);
            }, () => response.WriteAsync("data: [DONE]\n\n", ct));
    }

    private static IDataProtector Protector(HttpContext context) => context.RequestServices.GetRequiredService<IDataProtectionProvider>()
        .CreateProtector("Streaik.Agents.HostedMcpForms.v1", (context.RequestServices.GetRequiredService<IMcpFormReplayStore>() as LocalMcpFormReplayStore)?.InstanceScope ?? "shared");

    private string Scope()
    {
        var subject = McpResultReviews.Subject(context.User);
        if (context.User.Identity?.IsAuthenticated == true && subject is null) throw AgentMcpForms.Invalid();
        var fields = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in body.EnumerateObject())
        {
            // Presentation-only fields may change when the client submits tool results.
            if (field.Name is "stream" or "stream_options" || request.Protocol == McpFormWire.Protocol.Vercel && field.Name is "trigger" or "messageId") continue;
            var value = field.Value;
            if (request.Protocol == McpFormWire.Protocol.Responses && field.Name == "input" && value.ValueKind == JsonValueKind.String)
                value = JsonSerializer.SerializeToElement(new[] { new { role = "user", content = value.GetString() } });
            if (request.Protocol == McpFormWire.Protocol.Vercel && field.Name == "messages" && value.ValueKind == JsonValueKind.Array)
                fields.Add(field.Name, value.EnumerateArray().Select(UiMessage).ToArray());
            else fields.Add(field.Name, AgentMcpForms.Canonical(value));
        }
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            request.Protocol, body = fields, target.Definition, target.Model, subject,
            credentials = subject is null ? target.Headers.OrderBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
                .Select(header => new { name = header.Key.ToLowerInvariant(), header.Value })
                : null
        })));
    }

    private static object? UiMessage(JsonElement item)
    {
        if (AgentMcpForms.Canonical(item) is not SortedDictionary<string, object?> result) return AgentMcpForms.Canonical(item);
        result.Remove("metadata");
        if (item.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
            result["parts"] = parts.EnumerateArray().Where(part => part.ValueKind != JsonValueKind.Object ||
                !part.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || !type.ValueEquals("step-start"))
                .Select(AgentMcpForms.Canonical).ToArray();
        return result;
    }

    private static AgentRequestException TooLarge() => new("The hosted MCP continuation exceeds the request size limit.", "mcp_form_continuation_too_large");
}
