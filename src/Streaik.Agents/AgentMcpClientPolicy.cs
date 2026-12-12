using System.Text.Json;
using System.Text.Json.Serialization;

namespace Streaik.Agents;

/// <summary>Portable client policy. MCP capabilities belong to individual hosted tools.</summary>
public sealed class AgentMcpClientPolicy
{
    [JsonPropertyName("policy"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Policy { get; init; }
}
