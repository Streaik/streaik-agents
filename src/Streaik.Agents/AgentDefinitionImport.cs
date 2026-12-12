using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Agents;

internal static class AgentDefinitionImport
{
    public static Agent? Read(Stream json, DateTimeOffset? lastModified = null)
    {
        var document = JsonSerializer.Deserialize<JsonObject>(json, JsonSerializerOptions.Web);
        if (document is null) return null;
        MigrateMcpClient(document);
        var agent = document.Deserialize<Agent>(JsonSerializerOptions.Web);
        if (agent is null || string.IsNullOrWhiteSpace(agent.Name) || agent.AdditionalProperties?.Keys.Any(Agent.IsRemovedField) == true) return null;
        agent.Created = lastModified?.ToUnixTimeSeconds();
        return agent;
    }

    // Compatibility at file boundaries only. Agent definitions use per-server options.
    internal static void MigrateMcpClient(JsonObject document)
    {
        if (!document.Remove("mcpClient", out var legacy) || legacy is not JsonObject client || document["tools"] is not JsonArray tools) return;
        var readOnly = client["policy"] is JsonObject policy && policy["readOnlyHint"] is JsonValue hint
            && hint.TryGetValue<bool>(out var enabled) && enabled;
        var form = client["capabilities"] is JsonObject capabilities && capabilities["elicitation"] is JsonObject elicitation
            && elicitation["form"] is JsonObject;
        foreach (var tool in tools.OfType<JsonObject>().Where(tool => tool["type"]?.ToJsonString() == "\"mcp\""))
        {
            if (readOnly)
            {
                if (tool["allowed_tools"] is JsonObject filter) filter["read_only"] = true;
                else if (tool["allowed_tools"] is JsonArray names)
                    tool["allowed_tools"] = new JsonObject { ["read_only"] = true, ["tool_names"] = names.DeepClone() };
                else if (tool["allowed_tools"] is null) tool["allowed_tools"] = new JsonObject { ["read_only"] = true };
            }
            if (form && (tool["execution"]?.ToJsonString() is null or "\"client\"" or "\"server\"")
                && tool["disabled"]?.ToJsonString() != "true" && tool["async"]?.ToJsonString() != "true"
                && !tool.ContainsKey("capabilities"))
                tool["capabilities"] = new JsonObject { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } };
        }
    }
}
