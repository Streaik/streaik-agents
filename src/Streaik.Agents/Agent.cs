using System.Text.Json;
using System.Text.Json.Serialization;
using Streaik.Tools;

namespace Streaik.Agents;

public sealed class Agent
{
    internal const string DefaultTransport = "v1/responses";
    private AgentModel? _model;
    private IReadOnlyList<JsonElement>? _tools;

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("instructions")]
    public string? Instructions { get; init; }

    [JsonPropertyName("model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentModel? Model { get => _model; init => _model = value; }

    [JsonPropertyName("models")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AgentModel?>? Models { get; init; }

    [JsonPropertyName("tags")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Tags { get; init; }

    [JsonPropertyName("owned_by")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OwnedBy { get; init; }

    [JsonPropertyName("argumentHint")]
    public string? ArgumentHint { get; init; }

    // Keep portable configuration for features this runtime does not execute yet.
    [JsonPropertyName("responseFormat")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ResponseFormat { get; init; }

    [JsonPropertyName("mcpClient")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentMcpClientPolicy? McpClient { get; init; }

    [JsonPropertyName("tools")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<JsonElement>? Tools { get => _tools; init => _tools = value; }

    [JsonPropertyName("icons")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<JsonElement>? Icons { get; init; }

    [JsonPropertyName("evaluations")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Evaluations { get; init; }

    [JsonPropertyName("transcription")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentModel? Transcription { get; init; }

    [JsonPropertyName("speech")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentSpeech? Speech { get; init; }

    [JsonPropertyName("transport")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Transport { get; init; }

    [JsonIgnore]
    public long? Created { get; internal set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }

    internal static bool IsRemovedField(string name) => name.Equals("mcpServers", StringComparison.OrdinalIgnoreCase)
        || name.Equals("skills", StringComparison.OrdinalIgnoreCase) || name.Equals("plugins", StringComparison.OrdinalIgnoreCase);

    // The prospective resource policy is checked before execution, not bound into completed tool receipts.
    internal Agent ForToolReplay()
    {
        if (Tools is null) return this;
        var tools = Tools.Where(tool => tool.ValueKind != JsonValueKind.Object || !tool.TryGetProperty("type", out var type) ||
            type.ValueKind != JsonValueKind.String || !type.ValueEquals(ResourceReadDefinition.Kind)).ToArray();
        if (tools.Length == Tools.Count) return this;
        var target = (Agent)MemberwiseClone();
        target._tools = tools.Length == 0 ? null : tools;
        return target;
    }

    // Preserve the logical agent for existing host credential resolvers, but identify the current provider.
    internal Agent ForModel(AgentModel model)
    {
        if (ReferenceEquals(Model, model)) return this;
        var target = (Agent)MemberwiseClone();
        target._model = model;
        return target;
    }
}

public sealed class AgentModel
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("type")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Type { get; init; }

    [JsonPropertyName("options")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentModelOptions? Options { get; init; }

    [JsonPropertyName("providerMetadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement>? ProviderMetadata { get; init; }

    [JsonPropertyName("providerHeaders")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? ProviderHeaders { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

public sealed class AgentModelOptions
{
    [JsonPropertyName("temperature")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? Temperature { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

public sealed class AgentSpeech
{
    [JsonPropertyName("model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentModel? Model { get; init; }

    [JsonPropertyName("voice")]
    public string? Voice { get; init; }

    [JsonPropertyName("outputFormat")]
    public JsonElement? OutputFormat { get; init; }

    [JsonPropertyName("instructions")]
    public string? Instructions { get; init; }

    [JsonPropertyName("speed")]
    public double? Speed { get; init; }

    [JsonPropertyName("language")]
    public string? Language { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; init; }
}

public sealed class AgentRequestException(string message, string code = "invalid_request") : Exception(message)
{
    public string Code { get; } = code;
}
