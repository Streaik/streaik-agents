using System.Text.Json.Serialization;
using Streaik.Responses;
using Streaik.Vercel.Models;

namespace Streaik.Agents.AspNetCore;

// Agent routing belongs to this API, not the gateway's provider-facing request.
internal abstract class AgentSelection
{
    public string? Model { get; init; }
    public IReadOnlyList<string?>? Models { get; init; }
    public Agent? Agent { get; init; }
    public IReadOnlyList<Agent?>? Agents { get; init; }
}

internal sealed class AgentChatRequest : AgentSelection
{
    internal const string WorkflowTypeField = "workflowType";
    internal const string WorkflowMetadataField = "workflowMetadata";

    [JsonPropertyName(WorkflowTypeField)]
    public string? WorkflowType { get; init; }
    [JsonPropertyName(WorkflowMetadataField)]
    public WorkflowMetadata? WorkflowMetadata { get; init; }
    public string? Id { get; init; }
    public bool ClientAsync { get; init; }
    public Tool[]? Tools { get; init; }
    public required UIMessage[] Messages { get; init; }
}

internal sealed class AgentResponsesRequest : AgentSelection
{
    internal const string WorkflowTypeField = "workflow_type";
    internal const string WorkflowMetadataField = "workflow_metadata";

    [JsonPropertyName(WorkflowTypeField)]
    public string? WorkflowType { get; init; }
    [JsonPropertyName(WorkflowMetadataField)]
    public WorkflowMetadata? WorkflowMetadata { get; init; }
    public required ResponseInput Input { get; init; }
    public ResponseToolDefinition[]? Tools { get; init; }
    public bool? Stream { get; init; }
    public string? Instructions { get; init; }
    public double? Temperature { get; init; }
    [JsonPropertyName("top_p")]
    public double? TopP { get; init; }
    [JsonPropertyName("max_output_tokens")]
    public int? MaxOutputTokens { get; init; }
}
