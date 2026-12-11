using System.Text.Json;
using Microsoft.Extensions.AI;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Vercel.Models;

namespace Streaik.Agents.AspNetCore;

internal sealed partial class AgentBrowserTools
{
    private readonly string? dialect;
    private string WaitName => dialect == "messages" ? "wait" : Streaik.Tools.WaitToolDefinition.OpenAIName;
    private readonly Dictionary<string, (bool Approved, bool Async, int Round)> nativeCalls = new(StringComparer.Ordinal);
    private readonly HashSet<string> running = new(StringComparer.Ordinal);
    private readonly HashSet<string> answered = new(StringComparer.Ordinal);
    private int round;

    internal IEnumerable<ChatMessage>? ReadAsyncReplay(UIMessage message)
    {
        if (dialect is null || message.Metadata?.GetValueOrDefault(BrowserAsyncCapture.ReplayKey) is not JsonElement replay) return null;
        if (message.Role != Role.assistant || replay.ValueKind != JsonValueKind.Object || Field(replay, "dialect") != dialect
            || Field(replay, "model") is not { Length: > 0 } model || !replay.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() is 0 or > 256) throw InvalidAsyncHistory();

        var parts = message.Parts.OfType<ToolInvocationPart>().ToArray();
        var registered = new HashSet<string>(StringComparer.Ordinal);
        List<ChatMessage> history = [];
        if (dialect == "responses")
        {
            List<ResponseInputItem> input = [];
            foreach (var raw in items.EnumerateArray())
            {
                var item = raw.Deserialize<ResponseInputItem>(ResponseJson.Default);
                switch (item)
                {
                    case ResponseInputMessage { Role: ResponseRole.Assistant, Agent: null }
                        when raw.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
                            && content.EnumerateArray().All(block => Field(block, "type") == "output_text"):
                    case ResponseReasoningItem { Agent: null, EncryptedContent.Length: > 0 }:
                        break;
                    case ResponseFunctionCallItem { Namespace: null or "", Caller: null or { Type: "direct" } } call:
                        Register(call.CallId, call.Name, JsonSerializer.Deserialize<JsonElement>(call.Arguments), call.Async == true);
                        break;
                    case ResponseFunctionCallOutputItem { CallId: { } id, Caller: null, StructuredOutput: null, Output: not null } result:
                        if (!Answer(id, false)) result.Output = "The user declined to run this tool.";
                        break;
                    default: throw InvalidAsyncHistory();
                }
                input.Add(item);
            }
            if (registered.Any(id => !nativeCalls[id].Async && !answered.Contains(id))) throw InvalidAsyncHistory();
            history.Add(new(ChatRole.Assistant, [new BrowserResponsesReplay(model, input)]));
        }
        else
        {
            foreach (var raw in items.EnumerateArray())
            {
                var messagePart = raw.Deserialize<MessageParam>(MessagesJson.Default);
                if (messagePart?.Content.Blocks is not { Count: > 0 } blocks) throw InvalidAsyncHistory();
                if (messagePart.Role == "assistant")
                {
                    round++;
                    foreach (var block in blocks)
                    {
                        if (block is { Type: "tool_use", Id: { } id, Name: { } name, Input: { } input, Caller: null or { Type: "direct" } })
                            Register(id, name, input, declarations.GetValueOrDefault(name)?.Async == true);
                        else if (block.Type is not ("text" or "thinking" or "redacted_thinking")) throw InvalidAsyncHistory();
                    }
                    history.Add(new(ChatRole.Assistant, [new BrowserMessagesModel(model), new MessagesGatewayProtocol.MessagesReplayContent(blocks)]));
                }
                else if (messagePart.Role == "user")
                {
                    List<AIContent> results = [];
                    HashSet<string> ids = new(StringComparer.Ordinal);
                    foreach (var block in blocks)
                    {
                        if (block is not { Type: "tool_result", ToolUseId: { } id, Content.Text: { } text, IsError: null }
                            || !ids.Add(id) || block.Status is not (null or "running" or "completed" or "failed")) throw InvalidAsyncHistory();
                        var allowed = Answer(id, block.Status == "running");
                        results.Add(new AgentAsyncResultContent(new(id, allowed ? text : "The user declined to run this tool.", allowed ? block.Status : "failed")));
                    }
                    history.Add(new(ChatRole.Tool, [new BrowserMessagesModel(model), .. results]));
                }
                else throw InvalidAsyncHistory();
            }
            if (registered.Any(id => !answered.Contains(id) && !running.Contains(id))) throw InvalidAsyncHistory();
        }
        if (parts.Length != registered.Count || parts.Any(part => !registered.Contains(part.ToolCallId))) throw InvalidAsyncHistory();
        return history;

        void Register(string id, string name, JsonElement input, bool async)
        {
            var part = parts.FirstOrDefault(part => part.ToolCallId == id);
            var expected = part?.ToolName ?? (part?.Type.StartsWith("tool-", StringComparison.Ordinal) == true ? part.Type[5..] : null);
            if (id.Length is 0 or > 256 || expected != name || !declarations.TryGetValue(name, out var tool) || async && !tool.Async
                || part is not { ProviderExecuted: not true, Input: JsonElement args, Approval.Approved: { } approved }
                || input.ValueKind != JsonValueKind.Object || !JsonElement.DeepEquals(input, args) || !seen.Add(id)
                || !nativeCalls.TryAdd(id, (approved, async, round))) throw InvalidAsyncHistory();
            registered.Add(id);
        }
    }

    private bool Answer(string id, bool live)
    {
        if (!nativeCalls.TryGetValue(id, out var call) || answered.Contains(id) || live && (!call.Approved || !call.Async || round != call.Round)
            || dialect == "messages" && (running.Contains(id) ? round <= call.Round : round != call.Round)) throw InvalidAsyncHistory();
        if (live) running.Add(id);
        else answered.Add(id);
        return call.Approved;
    }

    private static string? Field(JsonElement value, string field) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(field, out var member) && member.ValueKind == JsonValueKind.String ? member.GetString() : null;

    private static AgentRequestException InvalidAsyncHistory() => new("Invalid async browser tool declaration or approval history.", "invalid_async_agent_tool");
}
