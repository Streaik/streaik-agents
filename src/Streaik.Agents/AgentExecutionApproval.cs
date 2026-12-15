using System.Text.Json;
using Microsoft.Extensions.AI;
using Streaik.Responses;
using Streaik.Tools;
using Streaik.Vercel.Models;
using Streaik.Vercel.Security;

namespace Streaik.Agents;

internal sealed class AgentExecutionApproval(string? scope, ToolApprovalSigner? signer, AgentHostedTools tools)
{
    internal const string ProofsKey = "streaik_mcp_approvals";
    internal const string HistoryKey = "streaik_mcp_history";
    internal sealed record Call(string Kind, string Server, string Name, string CallId, string? Arguments = null, string? Proof = null, string? Binding = null,
        string? AsyncArguments = null, string? AdvertisedName = null)
    {
        internal static Call Local(McpExecutionApproval approval) => HostedToolTurn.IsBuiltInApproval(approval.EndpointBinding)
            ? new("builtin", approval.ServerLabel, approval.ToolName, approval.CallId, Binding: approval.EndpointBinding)
            : new("local", approval.ServerLabel, approval.ToolName, approval.CallId, AdvertisedName: approval.AdvertisedName);

        internal bool IsForwarded => Kind is "native" or "native-builtin";
        internal string LocalFunction => Kind == "builtin" ? Name : AdvertisedName ?? HostedToolTurn.McpFunctionName("", Server, Name);
    }
    internal sealed record Receipt(Call Call, bool Approved, string? HistoryProof = null);
    internal sealed class Request(IReadOnlyList<UIMessagePart> parts) : AIContent
    {
        public IReadOnlyList<UIMessagePart> Parts { get; } = parts;
    }
    internal sealed class Decision(ToolInvocationPart part, Role role) : AIContent
    {
        public ToolInvocationPart Part { get; } = part;
        public Role Role { get; } = role;
    }

    private readonly HostedToolContinuation wire = new(signer);
    internal static bool IsContinuation(ToolInvocationPart part) => HostedToolContinuation.IsApproval(part) || HostedToolContinuation.IsResult(part);

    internal async Task<Request> IssueAsync(string? model, Call call, JsonElement input, CancellationToken ct)
    {
        try
        {
            call = call with { Binding = await BindingAsync(call, ct) };
            return new(wire.Request(Scope(model), call.Name, call.Server, input, call));
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or UnauthorizedAccessException) { throw Invalid(); }
    }

    internal async Task<(Call Call, JsonElement Input, bool Approved, string Binding)> ReadDecisionAsync(string? model, Decision decision, CancellationToken ct)
    {
        try
        {
            var (call, input, approved) = wire.ReadDecision<Call>(decision.Role, decision.Part, Scope(model));
            return (call, input, approved, await BindingAsync(call, ct));
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or UnauthorizedAccessException or ToolApprovalSignatureException)
        { throw Invalid(); }
    }

    internal async Task<(Receipt Receipt, JsonElement Input, JsonElement Output)> ReadResultAsync(string? model, Decision decision, CancellationToken ct)
    {
        try
        {
            var result = wire.ReadResult<Receipt>(decision.Role, decision.Part, Scope(model));
            _ = await BindingAsync(result.Receipt.Call, ct, historical: true);
            return result;
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or UnauthorizedAccessException or ToolApprovalSignatureException)
        { throw Invalid(); }
    }

    internal Request Complete(string? model, string id, JsonElement input, Receipt receipt, JsonElement output) =>
        new(wire.Complete(Scope(model), id, receipt.Call.Name, input, receipt, output));

    private async Task<string> BindingAsync(Call call, CancellationToken ct, bool historical = false)
    {
        if (call is not { Server.Length: > 0 and <= 256, Name.Length: > 0 and <= 256, CallId.Length: > 0 and <= 256 }) throw Invalid();
        if (call.Kind is "builtin" or "native-builtin")
        {
            var local = call.Kind == "builtin";
            var descriptors = local ? tools.Client : tools.Server;
            if (!historical && ResourceReadDefinition.IsResourceFunction(call.Name)
                && !ResourceReadDefinition.AllowsResources(descriptors)) throw Invalid();
            var binding = HostedToolTurn.BuiltInApprovalBinding(descriptors, call.Name, ToolCaller.Direct);
            if (call.Server != HostedToolTurn.BuiltInServerLabel || binding is null || call.Binding is not null && call.Binding != binding
                || call.Kind == "native-builtin" && call.Proof is null) throw Invalid();
            return binding;
        }
        McpToolDefinition? descriptor = null;
        if (call.Kind == "native" && tools.NativeMcp.Any(tool => tool.Extra?.GetValueOrDefault("server_label") is { ValueKind: JsonValueKind.String } label && label.ValueEquals(call.Server)))
            descriptor = McpResultReviews.FromNativeProviderApproval(tools.NativeMcp.Select(tool => tool.Extra).OfType<Dictionary<string, JsonElement>>(), call.Server, call.Name);
        else if (call.Kind is "local" or "native")
            descriptor = await HostedToolTurn.FindMcpAsync(call.Kind == "local" ? tools.Client : tools.Server, call.Server, ToolCaller.Direct, ct);
        if (descriptor is null || !descriptor.Allows(ToolCaller.Direct) || descriptor.RequireApproval is McpApprovalPolicy.Never
            || call.Binding is not null && call.Binding != McpToolSession.EndpointBinding(descriptor.ServerUrl)) throw Invalid();
        return McpToolSession.EndpointBinding(descriptor.ServerUrl);
    }

    private string Scope(string? model) => scope is { } value && !string.IsNullOrWhiteSpace(model) ? $"agent-api-chat:{value}:{model}"
        : throw new AgentRequestException("MCP execution approval requires a conversation ID.", "mcp_approval_not_authorized");

    internal static string? Proof(ResponseResult result, string key, string id) => result.Metadata?.GetValueOrDefault(key) is { } metadata
        && JsonSerializer.SerializeToElement(metadata, ResponseJson.Default) is { ValueKind: JsonValueKind.Object } map
        && map.TryGetProperty(id, out var token) && token.ValueKind == JsonValueKind.String ? token.GetString() : null;

    internal static AgentRequestException Invalid() => new("Unknown or invalid MCP execution approval.", "mcp_approval_invalid");
}
