namespace Streaik.Agents.AspNetCore;

/// <summary>Describes the JSON request body of a Streaik agent execution endpoint.</summary>
public sealed class AgentRequestBodyMetadata
{
    internal AgentRequestBodyMetadata(Type type) => Type = type;

    /// <summary>The CLR type to use for generating the request schema.</summary>
    public Type Type { get; }

    /// <summary>Whether the body uses the AI SDK UI chat protocol.</summary>
    public bool IsUiChat => Type == typeof(AgentChatRequest);

    /// <summary>The JSON workflow type field for an agent-specific request schema, if any.</summary>
    public static string? GetWorkflowTypeField(Type type) => type == typeof(AgentChatRequest)
        ? AgentChatRequest.WorkflowTypeField
        : type == typeof(AgentResponsesRequest) ? AgentResponsesRequest.WorkflowTypeField : null;
}
