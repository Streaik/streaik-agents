using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Streaik.ChatCompletions.Models;
using Streaik.Responses;
using WireMessage = Streaik.ChatCompletions.Models.ChatMessage;

namespace Streaik.Agents;

internal sealed class ChatCompletionsGatewayProtocol(JsonElement? responseFormat = null) : NativeGatewayProtocol
{
    public const string Path = "v1/chat/completions";
    private const string GoogleReplayKey = "googleInteractionsReplay";
    private static readonly string[] ReasoningKeys = ["reasoning_content", "reasoning"];
    protected override string Route => Path;

    private static readonly string[] ProviderOptions = ["max_completion_tokens", "max_tokens", "temperature", "top_p", "stop",
        "frequency_penalty", "presence_penalty", "logit_bias", "seed", "service_tier", "reasoning_effort", "verbosity",
        "prompt_cache_key", "prompt_cache_retention", "prompt_cache_options", "response_format", "tools"];

    protected override HttpContent Encode(NativeRequest input)
    {
        var fields = ReadMetadata(input.Model, ProviderOptions);
        var max = input.Options?.MaxOutputTokens ?? TokenLimit(fields, "max_completion_tokens");
        var legacy = max is null ? TokenLimit(fields, "max_tokens") : null;
        if (max is <= 0) throw InvalidOptions();
        fields.Remove("max_tokens");
        fields.Remove("max_completion_tokens");

        List<WireMessage> messages = [];
        if (!string.IsNullOrWhiteSpace(input.Instructions)) messages.Add(new() { Role = "system", Content = new(input.Instructions) });
        foreach (var message in input.History)
        {
            var role = Role(message);
            if (role == "user" && message.Contents.Any(part => part is DataContent or UriContent))
            {
                messages.Add(new() { Role = role, Content = new(message.Contents.Select(part => part switch
                {
                    TextContent t => (ChatMessageContentPart)new ChatMessageTextPart { Text = t.Text },
                    DataContent file => new ChatMessageFilePart { File = new() { Filename = file.Name, FileData = file.Uri } },
                    UriContent link when link.MediaType.StartsWith("image/") => new ChatMessageImagePart { ImageUrl = new() { Url = link.Uri.ToString() } },
                    UriContent link => new ChatMessageFilePart { File = new() { Filename = link.AdditionalProperties?["filename"] as string, FileData = link.Uri.ToString() } },
                    _ => null
                }).OfType<ChatMessageContentPart>()) });
                continue;
            }
            var text = string.Concat(message.Contents.OfType<TextContent>().Select(part => part.Text));
            if (role == "tool")
            {
                foreach (var result in message.Contents.OfType<FunctionResultContent>())
                    messages.Add(new() { Role = "tool", ToolCallId = result.CallId, Content = new(ResultText(result)) });
                continue;
            }
            if (message.Contents.OfType<ChatReplayContent>().SingleOrDefault() is { } replay)
            {
                messages.Add(replay.Message);
                continue;
            }
            var calls = message.Contents.OfType<FunctionCallContent>().Select(call => (ChatCompletionToolCall)new ChatCompletionMessageToolCall
            {
                Id = call.CallId, Function = new() { Name = call.Name, Arguments = JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>()) }
            }).ToArray();
            if (role == "assistant" && messages.LastOrDefault() is { Role: "assistant" } previous)
            {
                if (text.Length > 0) previous.Content = new(previous.Content.Text + text);
                if (calls.Length > 0) previous.ToolCalls = (previous.ToolCalls ?? []).Concat(calls).ToArray();
            }
            else if (text.Length != 0 || calls.Length != 0)
                messages.Add(new() { Role = role, Content = text.Length > 0 ? new(text) : default, ToolCalls = calls.Length > 0 ? calls : null });
        }

        var tools = input.Tools.Concat(input.GatewayTools).Select(tool => new ChatCompletionTool
            { Function = new() { Name = tool.Name, Description = tool.Description, Parameters = tool.Schema, Strict = false,
                AdditionalProperties = tool.DeferLoading is { } deferred ? new() { ["defer_loading"] = JsonSerializer.SerializeToElement(deferred) } : null } }).ToArray();
        if (fields.Remove("tools", out var configured) && input.ToolMode is not (NoneChatToolMode or RequiredChatToolMode { RequiredFunctionName: not null }))
            MergeHostedTools(fields, configured, tools);

        if (responseFormat is { } format)
        {
            fields.Remove("response_format");
            fields["response_format"] = AgentStructuredOutput.ChatFormat(format);
        }
        return EncodeWithOptions(new ChatCompletionOptions
        {
            Model = input.Model.Id!, Messages = messages, Stream = input.Stream, Store = false,
            StreamOptions = input.Stream ? new StreamOptions { IncludeUsage = true } : null,
            MaxCompletionTokens = max, MaxTokens = legacy,
            Temperature = input.Options?.Temperature ?? input.Model.Options?.Temperature, TopP = input.Options?.TopP,
            Stop = input.Options?.StopSequences is { Count: > 0 } stops ? new ChatCompletionStop(stops) : null,
            ParallelToolCalls = input.Parallel,
            Tools = tools.Length == 0 || fields.ContainsKey("tools") ? null! : tools,
            ToolChoiceOption = input.ToolMode switch
            {
                RequiredChatToolMode { RequiredFunctionName: { } name } => new ChatCompletionNamedToolChoice { Function = new() { Name = name } },
                RequiredChatToolMode => new ChatCompletionToolChoiceMode { Mode = "required" },
                _ => null // The wire defaults to auto with tools, none without tools.
            },
            ResponseFormat = (responseFormat is null ? input.Options?.ResponseFormat : null) switch
            {
                ChatResponseFormatJson { Schema: { } schema } json => new ChatCompletionResponseFormatJsonSchema
                { JsonSchema = new() { Name = json.SchemaName ?? "workflow_output", Schema = schema, Description = json.SchemaDescription } },
                ChatResponseFormatJson => new ChatCompletionResponseFormatJsonObject(),
                _ => null
            }
        }, fields, JsonSerializerOptions.Web);
    }

    private static void MergeHostedTools(Dictionary<string, JsonElement> fields, JsonElement configured, ChatCompletionTool[] functions)
    {
        if (configured.ValueKind != JsonValueKind.Array) throw InvalidOptions();
        if (configured.GetArrayLength() == 0) return;
        var names = functions.Select(tool => tool.Function.Name).ToHashSet(StringComparer.Ordinal);
        var tools = JsonSerializer.SerializeToElement<IEnumerable<ChatCompletionToolDefinition>>(functions, JsonSerializerOptions.Web).EnumerateArray().ToList();
        foreach (var tool in configured.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.Object || !tool.TryGetProperty("type", out var typeField)
                || typeField.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(typeField.GetString())) throw InvalidOptions();
            var type = typeField.GetString()!;
            var properties = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (tool.EnumerateObject().Any(field => !properties.Add(field.Name))) throw InvalidOptions();
            if (type.ToLowerInvariant() is "function" or "custom" or "namespace" or "mcp" or "connector" or "mcp_server" or "select_model"
                || properties.Contains("function") || properties.Contains("custom") || properties.Contains("authorization")
                || properties.Contains("server_url") || properties.Contains("server_label"))
                throw Unsupported("Only provider-hosted tools can be configured in Chat Completions provider options. Register function and MCP tools separately.");
            var name = tool.TryGetProperty("name", out var nameField) && nameField.ValueKind == JsonValueKind.String ? nameField.GetString() : null;
            if (names.Contains(type) || name is not null && names.Contains(name))
                throw new AgentRequestException("A provider tool name collides with a registered function.", "invalid_agent_tool");
            tools.Add(tool);
        }
        fields.Add("tools", JsonSerializer.SerializeToElement(tools));
    }

    public override NativeRound Decode(JsonElement body)
    {
        var response = body.Deserialize<ChatCompletion>(JsonSerializerOptions.Web) ?? throw InvalidReply();
        var choices = response.Choices?.ToArray();
        if (choices is not [{ Index: 0, Message: { Role: "assistant", Audio: null, FunctionCall: null } message } choice])
            throw InvalidReply();
        var round = new NativeRound
        {
            Id = response.Id, Model = response.Model, Text = message.Content ?? message.Refusal ?? string.Empty,
            Finish = Finish(choice.FinishReason), Usage = Usage(response.Usage),
            Gateway = response.MetadataExtensions?.GetValueOrDefault("gateway") ?? default
        };
        if (round.Finish != ChatFinishReason.Length)
        {
            var calls = message.ToolCalls?.ToArray() ?? [];
            foreach (var tool in calls)
                round.Calls.Add(tool is ChatCompletionMessageToolCall { Type: "function", Function: { } function } call
                    ? new(call.Id, function.Name, function.Arguments, call.AdditionalProperties?.GetValueOrDefault("provider_metadata") ?? default) : throw InvalidReply());
            if (calls.Length != 0)
            {
                var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var key in ReasoningKeys)
                    if (message.AdditionalProperties?.GetValueOrDefault(key) is { ValueKind: JsonValueKind.String } reasoning)
                        fields[key] = reasoning;
                if (message.AdditionalProperties?.GetValueOrDefault(GoogleReplayKey) is { ValueKind: JsonValueKind.Object } google)
                    fields[GoogleReplayKey] = google;
                round.Replay = Replay(round.Text, calls, fields);
            }
        }
        return round;
    }

    public override async IAsyncEnumerable<string> DecodeStreamAsync(Stream stream, NativeRound round,
        Func<string?, AgentUpstreamStreamException> failure, [EnumeratorCancellation] CancellationToken ct)
    {
        var tools = new SortedDictionary<int, ToolFragments>();
        var textBuffer = new StringBuilder();
        var reasoning = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        var googleReplay = default(JsonElement);
        await foreach (var data in Frames(stream, ct))
        {
            if (data == "[DONE]")
            {
                if (round.Finish is null) throw InvalidReply();
                if (round.Finish != ChatFinishReason.Length)
                {
                    var calls = new List<ChatCompletionToolCall>();
                    foreach (var tool in tools.Values)
                    {
                        var call = new NativeCall(tool.Id.ToString(), tool.Name.ToString(), tool.Arguments.ToString(), tool.Metadata);
                        round.Calls.Add(call);
                        calls.Add(new ChatCompletionMessageToolCall { Id = call.Id!, Function = new() { Name = call.Name!, Arguments = call.Arguments! } });
                    }
                    if (calls.Count != 0)
                    {
                        var fields = reasoning.ToDictionary(field => field.Key, field => JsonSerializer.SerializeToElement(field.Value.ToString()), StringComparer.Ordinal);
                        if (googleReplay.ValueKind == JsonValueKind.Object) fields[GoogleReplayKey] = googleReplay;
                        round.Replay = Replay(textBuffer.ToString(), calls, fields);
                    }
                }
                yield break;
            }
            using var json = JsonDocument.Parse(data);
            if (McpContextContent.ReadFrame(json.RootElement, out var blocks)) { round.McpContext = blocks; continue; }
            if (HasError(json.RootElement)) throw failure(ErrorMessage(json.RootElement));
            var chunk = json.RootElement.Deserialize<ChatCompletionUpdate>(JsonSerializerOptions.Web) ?? throw InvalidReply();
            round.Id ??= chunk.Id;
            round.Model ??= chunk.Model;
            if (chunk.Usage is not null) round.Usage = Usage(chunk.Usage);
            if (chunk.AdditionalProperties?.GetValueOrDefault("metadata") is { ValueKind: JsonValueKind.Object } metadata
                && metadata.TryGetProperty("gateway", out var gateway)) round.Gateway = gateway;
            if (chunk.AdditionalProperties?.GetValueOrDefault(GoogleReplayKey) is { ValueKind: JsonValueKind.Object } replay)
                googleReplay = replay;

            foreach (var choice in chunk.Choices ?? [])
            {
                if (choice is null || choice.Index != 0 || round.Finish is not null) throw InvalidReply();
                var delta = choice.Delta;
                if (delta is { Audio: not null } or { FunctionCall: not null } || delta?.Role is not (null or "assistant")) throw InvalidReply();
                foreach (var fragment in delta?.ToolCalls ?? [])
                {
                    if (fragment is null || fragment.Type is not (null or "function") || fragment.Index < 0) throw InvalidReply();
                    if (!tools.TryGetValue(fragment.Index, out var tool)) tools.Add(fragment.Index, tool = new());
                    tool.Id.Append(fragment.Id);
                    tool.Name.Append(fragment.Function?.Name);
                    tool.Arguments.Append(fragment.Function?.Arguments);
                    if (fragment.AdditionalProperties?.GetValueOrDefault("provider_metadata") is { ValueKind: JsonValueKind.Object } callMetadata)
                        tool.Metadata = callMetadata;
                }
                if (choice.FinishReason is { } reason) round.Finish = Finish(reason);
                foreach (var key in ReasoningKeys)
                    if (delta?.AdditionalProperties?.GetValueOrDefault(key) is { ValueKind: JsonValueKind.String } thought)
                    {
                        if (!reasoning.TryGetValue(key, out var buffer)) reasoning.Add(key, buffer = new());
                        buffer.Append(thought.GetString());
                    }
                if ((delta?.Content ?? delta?.Refusal) is { Length: > 0 } text)
                {
                    textBuffer.Append(text);
                    yield return text;
                }
            }
        }
        throw InvalidReply(); // EOF is not the gateway's terminal marker (including after a finish chunk).
    }

    // Kept only for the internal, same-run tool continuation. Never emit it as assistant content.
    private static ChatReplayContent Replay(string text, IEnumerable<ChatCompletionToolCall> calls, Dictionary<string, JsonElement> fields)
        => new(new WireMessage { Role = "assistant", Content = text.Length > 0 ? new(text) : default,
            ToolCalls = calls, AdditionalProperties = fields.Count == 0 ? null : fields });

    private sealed class ChatReplayContent(WireMessage message) : AIContent
    {
        public WireMessage Message { get; } = message;
    }

    private static ResponseUsage? Usage(ChatCompletionUsage? usage) => usage is null ? null : new()
    {
        InputTokens = usage.PromptTokens, OutputTokens = usage.CompletionTokens, TotalTokens = usage.TotalTokens,
        InputTokensDetails = new() { CachedTokens = usage.PromptTokensDetails?.CachedTokens, CacheWriteTokens = usage.PromptTokensDetails?.CacheWriteTokens },
        OutputTokensDetails = new() { ReasoningTokens = usage.CompletionTokensDetails?.ReasoningTokens }
    };

    private static ChatFinishReason Finish(string? reason) => reason switch
    {
        "stop" or "content_filter" => ChatFinishReason.Stop,
        "length" => ChatFinishReason.Length,
        "tool_calls" => ChatFinishReason.ToolCalls,
        _ => throw InvalidReply()
    };

    private sealed class ToolFragments
    {
        public StringBuilder Id { get; } = new();
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
        public JsonElement Metadata { get; set; }
    }
}
