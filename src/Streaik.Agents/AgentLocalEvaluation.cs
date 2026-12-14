using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Streaik.Responses;

namespace Streaik.Agents;

internal sealed class AgentLocalEvaluation(LocalEvaluator evaluator, IReadOnlyList<ChatMessage> history, bool checkImage)
{
    private readonly List<AIContent> _reply = [];
    private ChatFinishReason? _finish;
    private ResponseImageGenerationCallItem? _generatedImage;

    internal static AgentLocalEvaluation? Create(JsonElement? evaluations, IReadOnlyList<ChatMessage> history)
    {
        if (Property(evaluations, "localEvaluator") is not { ValueKind: JsonValueKind.Object } local) return null;

        List<EvalCheck> checks = [];
        void Add(string key, EvalCheck check) => checks.Add(item =>
        {
            var result = check(item);
            return new EvalCheckResult(result.Passed, result.Reason, key);
        });

        if (Property(local, "nonEmpty") is { ValueKind: JsonValueKind.Object } nonEmpty)
            Add("nonEmpty", EvalChecks.NonEmpty(Property(nonEmpty, "minLength") is { ValueKind: JsonValueKind.Number } length
                && length.TryGetInt32(out var minimum) ? minimum : 1));
        if (Property(local, "keywordCheck") is { } keyword && Strings(keyword, "keywords") is { Length: > 0 } words)
            Add("keywordCheck", EvalChecks.KeywordCheck(Property(keyword, "caseSensitive")?.ValueKind == JsonValueKind.True, words));
        if (Property(local, "toolCallsPresent")?.ValueKind == JsonValueKind.True)
            Add("toolCallsPresent", EvalChecks.ToolCallsPresent());
        if (Property(local, "toolCalledCheck") is { } named && Strings(named, "toolNames") is { Length: > 0 } names)
        {
            var mode = Property(named, "mode") is { ValueKind: JsonValueKind.String } modeValue
                && Enum.TryParse<ToolCalledMode>(modeValue.GetString(), ignoreCase: true, out var parsed) ? parsed : ToolCalledMode.All;
            Add("toolCalledCheck", EvalChecks.ToolCalledCheck(mode, names));
        }
        var checkImage = Property(local, "hasImageContent")?.ValueKind == JsonValueKind.True;
        if (checkImage) Add("hasImageContent", EvalChecks.HasImageContent());

        return checks.Count == 0 ? null : new(new LocalEvaluator([.. checks]), history, checkImage);
    }

    internal void Observe(AgentResponseUpdate update)
    {
        if (update.RawRepresentation is ChatResponseUpdate raw)
        {
            if (raw.FinishReason is { } finish) _finish = finish;
            if (checkImage && raw.RawRepresentation is ResponseResult response)
                _generatedImage ??= response.OutputItems.OfType<ResponseImageGenerationCallItem>().FirstOrDefault(item => !string.IsNullOrEmpty(item.Result));
        }
        foreach (var content in update.Contents)
        {
            if (content is TextContent or FunctionCallContent or DataContent or UriContent) _reply.Add(content);
            else if (content is HostedToolActivityContent { Activity: var activity })
                _reply.Add(new FunctionCallContent(activity.CallId, activity.Name));
        }
    }

    internal async Task<Dictionary<string, bool>?> CompleteAsync(string name, CancellationToken ct)
    {
        if (_finish is { } finish && finish != ChatFinishReason.Stop) return null;

        var start = history.Count - 1;
        while (start >= 0 && history[start].Role != ChatRole.User) start--;
        // Include previously streamed assistant text and completed browser calls from this turn only.
        var contents = history.Skip(start + 1).Where(message => message.Role == ChatRole.Assistant)
            .SelectMany(message => message.Contents).Concat(_reply).ToList();
        if (_generatedImage is { } image)
        {
            var format = image.AdditionalProperties?.GetValueOrDefault("output_format");
            var mediaType = format is { ValueKind: JsonValueKind.String } ? format.Value.GetString() switch
                { "jpeg" => "image/jpeg", "webp" => "image/webp", _ => "image/png" } : "image/png";
            contents.Add(new DataContent($"data:{mediaType};base64,{image.Result}", mediaType));
        }
        var text = string.Concat(contents.OfType<TextContent>().Select(part => part.Text));
        var item = new EvalItem(start >= 0 ? history[start].Text ?? string.Empty : string.Empty, text,
            [new ChatMessage(ChatRole.Assistant, contents)]);
        var result = await evaluator.EvaluateAsync([item], name, ct);
        return result.Items.SelectMany(item => item.Metrics).Where(metric => metric.Value.Interpretation is not null)
            .ToDictionary(metric => metric.Key, metric => !metric.Value.Interpretation!.Failed, StringComparer.Ordinal);
    }

    private static JsonElement? Property(JsonElement? value, string name)
        => value is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var property) ? property : null;

    private static string[] Strings(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!)
                .Where(text => !string.IsNullOrWhiteSpace(text)).ToArray() : [];
}
