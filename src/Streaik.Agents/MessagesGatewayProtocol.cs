using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Tools;

namespace Streaik.Agents;

internal sealed class MessagesGatewayProtocol(bool anthropic, JsonElement? responseFormat = null) : NativeGatewayProtocol
{
    public const string Path = "v1/messages";
    private const int DefaultMaxTokens = 4096;
    protected override string Route => Path;

    private static readonly string[] ProviderOptions = ["max_tokens", "max_output_tokens", "temperature", "top_p", "top_k", "stop_sequences",
        "cache_control", "inference_geo", "service_tier", "speed", "thinking", "output_config", "metadata"];
    private static readonly string[] AnthropicOptions = [.. ProviderOptions, "tools", "container"];

    protected override HttpContent Encode(NativeRequest input)
    {
        var fields = ReadMetadata(input.Model, anthropic ? AnthropicOptions : ProviderOptions);
        var tokens = input.Options?.MaxOutputTokens ?? TokenLimit(fields, "max_tokens") ?? TokenLimit(fields, "max_output_tokens") ?? DefaultMaxTokens;
        if (tokens <= 0) throw InvalidOptions();
        fields.Remove("max_output_tokens");
        List<MessageContentBlock> system = [];
        List<MessageParam> messages = [];
        if (!string.IsNullOrWhiteSpace(input.Instructions)) system.Add(Text(input.Instructions));
        foreach (var message in input.History)
        {
            var role = Role(message);
            if (role is "system" or "developer")
            {
                system.AddRange(message.Contents.OfType<TextContent>().Where(part => part.Text.Length > 0).Select(part => Text(part.Text)));
                continue;
            }
            if (role == "tool")
            {
                Append("user", message.Contents.Select(part => part switch
                {
                    FunctionResultContent result => new MessageContentBlock
                    {
                        Type = "tool_result", ToolUseId = result.CallId, Content = new MessagesContent(ResultText(result)),
                        IsError = result.Exception is not null ? true : null
                    },
                    AgentAsyncResultContent result => new MessageContentBlock
                    {
                        Type = "tool_result", ToolUseId = result.Answer.Id, Content = new MessagesContent(result.Answer.Text), Status = result.Answer.Status
                    },
                    _ => null
                }).OfType<MessageContentBlock>());
                continue;
            }
            var replay = message.Contents.OfType<MessagesReplayContent>().SingleOrDefault();
            Append(role, replay?.Blocks ?? message.Contents.Select(part => part switch
            {
                TextContent text when text.Text.Length > 0 => Text(text.Text),
                UriContent link when role == "user" => new MessageContentBlock { Type = link.MediaType.StartsWith("image/") ? "image" : "document",
                    Title = link.AdditionalProperties?["filename"] as string, Source = new() { Type = "url", Url = link.Uri.ToString() } },
                DataContent file when role == "user" => new MessageContentBlock { Type = "document", Title = file.Name,
                    Source = new() { Type = "base64", MediaType = file.MediaType, Data = Convert.ToBase64String(file.Data.Span) } },
                FunctionCallContent call => new MessageContentBlock { Type = "tool_use", Id = call.CallId, Name = call.Name,
                    Input = JsonSerializer.SerializeToElement(call.Arguments ?? new Dictionary<string, object?>()) },
                _ => null
            }).OfType<MessageContentBlock>().ToArray());
        }
        if (messages.Count == 0 && !input.HasFormHistory) throw new AgentRequestException("The Messages transport needs at least one user or assistant message.");
        var localTools = input.Tools.Concat(input.GatewayTools).Select(tool => input.NativeWaitSeconds is { } seconds && tool.Name == "wait"
            ? new MessageToolDefinition { Name = tool.Name, Type = WaitToolDefinition.AnthropicType, MaxWaitSeconds = seconds }
            : new MessageToolDefinition { Name = tool.Name, Description = tool.Description, InputSchema = tool.Schema, DeferLoading = tool.DeferLoading }).ToList();
        if (input.ToolMode is NoneChatToolMode)
            fields.Remove("container"); // Skills can require code execution, which is disabled in this mode.
        if (fields.Remove("tools", out var configured) && input.ToolMode is not NoneChatToolMode)
        {
            if (input.NativeWaitSeconds is not null && configured is { ValueKind: JsonValueKind.Array } && configured.GetArrayLength() != 0)
                throw AgentAsyncTools.Invalid("Wait cannot be combined with provider-native tools on this agent route.");
            MergeServerTools(fields, configured, localTools);
        }

        var named = (input.ToolMode as RequiredChatToolMode)?.RequiredFunctionName;
        var parallel = input.Parallel ?? (fields.ContainsKey("tools") ? input.Options?.AllowMultipleToolCalls : null);
        var choice = localTools.Count == 0 && parallel is null ? null : new MessageToolChoice
        {
            Type = input.ToolMode is RequiredChatToolMode ? named is null ? "any" : "tool" : "auto",
            Name = named, DisableParallelToolUse = parallel is { } allowed ? !allowed : null
        };
        MessagesOutputConfig? output = null;
        if (responseFormat is { } format)
            fields["output_config"] = AgentStructuredOutput.WithFormat(fields.GetValueOrDefault("output_config"), AgentStructuredOutput.MessagesFormat(format));
        else if (input.Options?.ResponseFormat is ChatResponseFormatJson json)
        {
            if (json.Schema is not { } schema) throw Unsupported("Structured JSON output on Messages requires a JSON Schema.");
            try { output = fields.GetValueOrDefault("output_config").ValueKind == JsonValueKind.Object
                    ? fields["output_config"].Deserialize<MessagesOutputConfig>(MessagesJson.Default) : null; }
            catch (JsonException) { throw InvalidOptions(); }
            (output ??= new()).Format = new() { Type = "json_schema", Schema = schema };
        }
        return EncodeWithOptions(new MessagesRequest
        {
            Model = input.Model.Id!, Messages = messages, MaxTokens = tokens, Stream = input.Stream,
            Temperature = input.Options?.Temperature ?? input.Model.Options?.Temperature, TopP = input.Options?.TopP,
            StopSequences = input.Options?.StopSequences?.ToList(),
            System = system.Count > 0 ? new MessagesContent(system) : null,
            Tools = localTools.Count == 0 || fields.ContainsKey("tools") ? null : localTools,
            ToolChoice = choice, OutputConfig = output
        }, fields, MessagesJson.Default);

        void Append(string role, IEnumerable<MessageContentBlock> content)
        {
            var blocks = content.ToList();
            if (blocks.Count == 0) return;
            if (messages.LastOrDefault() is { Content.Blocks: { } previous } last && last.Role == role)
            {
                if (blocks[0].Type == "tool_result" && previous.Any(block => block.Type != "tool_result"))
                    throw new AgentRequestException("Messages tool results must precede text in the next user turn.", "invalid_agent_tool_history");
                previous.AddRange(blocks);
            }
            else messages.Add(new() { Role = role, Content = new MessagesContent(blocks) });
        }
    }

    private static void MergeServerTools(Dictionary<string, JsonElement> fields, JsonElement configured, List<MessageToolDefinition> localTools)
    {
        if (configured.ValueKind != JsonValueKind.Array) throw InvalidOptions();
        var names = localTools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        List<JsonElement> serverTools = [];
        foreach (var tool in configured.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.Object || !tool.TryGetProperty("name", out var nameField) || nameField.ValueKind != JsonValueKind.String
                || nameField.GetString() is not ("code_execution" or "web_fetch" or "web_search" or "advisor")
                || !tool.TryGetProperty("type", out var typeField) || typeField.ValueKind != JsonValueKind.String)
                throw Unsupported("Only Anthropic server tools can be configured in Messages provider options.");
            var properties = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "input_schema" };
            if (tool.EnumerateObject().Any(field => !properties.Add(field.Name))) throw InvalidOptions();
            var name = nameField.GetString()!;
            var type = typeField.GetString()!;
            if (type.Length != name.Length + 9 || !type.StartsWith(name + "_", StringComparison.Ordinal)
                || type.AsSpan(name.Length + 1).IndexOfAnyExceptInRange('0', '9') >= 0)
                throw Unsupported("Only Anthropic server tools can be configured in Messages provider options.");
            // Caller and agent-hosted functions retain ownership of their names.
            if (names.Add(name)) serverTools.Add(tool);
        }
        if (serverTools.Count != 0)
            fields["tools"] = JsonSerializer.SerializeToElement(localTools.Select(tool => JsonSerializer.SerializeToElement(tool, MessagesJson.Default)).Concat(serverTools));
    }

    public override NativeRound Decode(JsonElement body)
    {
        var response = body.Deserialize<MessagesResponse>(MessagesJson.Default) ?? throw InvalidReply();
        if (response.Role != "assistant" || response.Type != "message" || response.Content is null) throw InvalidReply();
        var round = new NativeRound
        {
            Id = response.Id, Model = response.Model, StopReason = response.StopReason, Finish = Finish(response.StopReason), Usage = NormalizeUsage(response.Usage),
            Gateway = response.Metadata?.GetValueOrDefault("gateway") ?? default,
            Text = string.Concat(response.Content.Where(block => block?.Type == "text").Select(block => block.Text))
        };
        foreach (var block in response.Content) CheckBlock(block);
        CompleteCalls(round, response.Content);
        return round;
    }

    public override async IAsyncEnumerable<string> DecodeStreamAsync(Stream stream, NativeRound round,
        Func<string?, AgentUpstreamStreamException> failure, [EnumeratorCancellation] CancellationToken ct)
    {
        var blocks = new SortedDictionary<int, BlockState>();
        MessagesUsage? usage = null;
        var started = false;
        await foreach (var data in Frames(stream, ct))
        {
            using var json = JsonDocument.Parse(data);
            if (McpContextContent.ReadFrame(json.RootElement, out var contextBlocks)) { round.McpContext = contextBlocks; continue; }
            if (HasError(json.RootElement)) throw failure(ErrorMessage(json.RootElement));
            var part = json.RootElement.Deserialize<MessageStreamPart>(MessagesJson.Default) ?? throw InvalidReply();
            if (part.Type == "error") throw failure(part.Error?.Message);
            if (part.Type == "ping") continue;
            if (part.Type != "message_start" && !started) throw InvalidReply();
            if (part.Usage is { } snapshot) MergeUsage(ref usage, snapshot);
            if (part.Metadata?.GetValueOrDefault("gateway") is { ValueKind: JsonValueKind.Object } gateway) round.Gateway = gateway;
            switch (part.Type)
            {
                case "message_start":
                    if (started || part.Message is not { Role: "assistant", Type: "message", Content.Count: 0 } message) throw InvalidReply();
                    started = true;
                    round.Id = message.Id;
                    round.Model = message.Model;
                    MergeUsage(ref usage, message.Usage);
                    if (message.Metadata?.GetValueOrDefault("gateway") is { ValueKind: JsonValueKind.Object } initial) round.Gateway = initial;
                    break;
                case "content_block_start":
                    if (part.Index is not >= 0 || part.ContentBlock is not { } block || !blocks.TryAdd(part.Index.Value, new(block)))
                        throw InvalidReply();
                    CheckBlock(block);
                    if (block is { Type: "text", Text.Length: > 0 }) yield return block.Text;
                    break;
                case "content_block_delta":
                    if (part.Index is not { } index || !blocks.TryGetValue(index, out var state) || state.Closed || part.Delta is not { } delta)
                        throw InvalidReply();
                    switch (delta.Type, state.Block.Type)
                    {
                        case ("text_delta", "text") when delta.Text is { } text:
                            state.Text.Append(text);
                            if (text.Length > 0) yield return text;
                            break;
                        case ("input_json_delta", "tool_use" or "server_tool_use") when delta.PartialJson is { } args:
                            state.HasArguments = true;
                            state.Arguments.Append(args);
                            break;
                        case ("thinking_delta", "thinking") when delta.Thinking is { } thought:
                            state.Thinking.Append(thought);
                            break;
                        case ("signature_delta", "thinking") when delta.Signature is { } signature:
                            state.Signature.Append(signature);
                            break;
                        case ("citations_delta", "text"):
                            break;
                        default:
                            // Future annotation types are not needed for text/function conversion.
                            if (delta.Type is "text_delta" or "input_json_delta" or "thinking_delta" or "signature_delta") throw InvalidReply();
                            break;
                    }
                    break;
                case "content_block_stop":
                    if (part.Index is not { } end || !blocks.TryGetValue(end, out var closed) || closed.Closed) throw InvalidReply();
                    closed.Closed = true;
                    break;
                case "message_delta":
                    if (part.Delta?.StopReason is { } reason)
                    {
                        if (round.Finish is not null) throw InvalidReply();
                        round.StopReason = reason;
                        round.Finish = Finish(reason);
                    }
                    break;
                case "message_stop":
                    if (round.Finish is null || blocks.Values.Any(value => !value.Closed)) throw InvalidReply();
                    round.Usage = NormalizeUsage(usage);
                    if (round.Finish != ChatFinishReason.Length) CompleteCalls(round, blocks.Values.Select(value => value.Complete()).ToArray());
                    yield break;
            }
        }
        throw InvalidReply();
    }

    private static void CompleteCalls(NativeRound round, IReadOnlyList<MessageContentBlock> blocks)
    {
        if (round.Finish == ChatFinishReason.Length) return;
        foreach (var block in blocks.Where(block => block.Type == "tool_use"))
            round.Calls.Add(new(block.Id, block.Name, block.Input?.GetRawText(), block.AdditionalProperties?.GetValueOrDefault("provider_metadata") ?? default));
        // Same-run local continuations replay the actual assistant blocks (including signed thinking),
        // not a reconstructed plaintext approximation. Never surface these through a public endpoint.
        if (blocks.Count > 0)
            round.Replay = new MessagesReplayContent(blocks.Where(block => block.Type is not "thinking" || !string.IsNullOrEmpty(block.Signature)).ToArray());
    }

    private void CheckBlock(MessageContentBlock? block)
    {
        if (block?.Type is not ("text" or "tool_use" or "thinking" or "redacted_thinking")
            && !(anthropic && block?.Type is ("server_tool_use" or "web_search_tool_result" or "web_fetch_tool_result" or "advisor_tool_result"
                or "code_execution_tool_result" or "bash_code_execution_tool_result" or "text_editor_code_execution_tool_result"))) throw InvalidReply();
        if (block is { Type: "tool_use", Caller.Type: not "direct" }) throw InvalidReply();
    }

    private static ChatFinishReason Finish(string? reason) => reason switch
    {
        "end_turn" or "stop_sequence" or "refusal" => ChatFinishReason.Stop,
        "max_tokens" or "model_context_window_exceeded" => ChatFinishReason.Length,
        "tool_use" => ChatFinishReason.ToolCalls,
        _ => throw InvalidReply()
    };

    private static void MergeUsage(ref MessagesUsage? total, MessagesUsage? snapshot)
    {
        if (snapshot is null) return;
        total ??= new();
        total.InputTokens = snapshot.InputTokens ?? total.InputTokens;
        total.OutputTokens = snapshot.OutputTokens ?? total.OutputTokens;
        total.CacheReadInputTokens = snapshot.CacheReadInputTokens ?? total.CacheReadInputTokens;
        total.CacheCreationInputTokens = snapshot.CacheCreationInputTokens ?? total.CacheCreationInputTokens;
        total.OutputTokensDetails = snapshot.OutputTokensDetails ?? total.OutputTokensDetails;
    }

    private static ResponseUsage? NormalizeUsage(MessagesUsage? usage)
    {
        if (usage is null) return null;
        static int? Valid(long? tokens) => tokens is >= 0 and <= int.MaxValue ? (int?)tokens : null;
        var input = Valid((long?)usage.InputTokens + (usage.CacheReadInputTokens ?? 0) + (usage.CacheCreationInputTokens ?? 0));
        return new()
        {
            InputTokens = input, OutputTokens = usage.OutputTokens, TotalTokens = Valid((long?)input + usage.OutputTokens),
            InputTokensDetails = new() { CachedTokens = usage.CacheReadInputTokens, CacheWriteTokens = usage.CacheCreationInputTokens },
            OutputTokensDetails = new() { ReasoningTokens = usage.OutputTokensDetails?.ThinkingTokens }
        };
    }

    private static MessageContentBlock Text(string text) => new() { Type = "text", Text = text };

    internal sealed class MessagesReplayContent(IReadOnlyList<MessageContentBlock> blocks) : AIContent
    {
        public IReadOnlyList<MessageContentBlock> Blocks { get; } = blocks;
    }

    private sealed class BlockState(MessageContentBlock block)
    {
        public MessageContentBlock Block { get; } = block;
        public bool Closed { get; set; }
        public bool HasArguments { get; set; }
        public StringBuilder Arguments { get; } = new();
        public StringBuilder Text { get; } = new(block.Text);
        public StringBuilder Thinking { get; } = new(block.Thinking);
        public StringBuilder Signature { get; } = new(block.Signature);

        public MessageContentBlock Complete()
        {
            if (Block.Type == "text") Block.Text = Text.ToString();
            if (Block.Type == "thinking")
            {
                Block.Thinking = Thinking.ToString();
                Block.Signature = Signature.Length == 0 ? null : Signature.ToString();
            }
            if (Block.Type is ("tool_use" or "server_tool_use") && HasArguments)
            {
                using var args = JsonDocument.Parse(Arguments.ToString(), new JsonDocumentOptions { AllowDuplicateProperties = false });
                Block.Input = args.RootElement.Clone();
            }
            return Block;
        }
    }
}
