using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace Streaik.Agents.AspNetCore;

internal static class SharePointAgentImport
{
    internal static Agent Read(ReadOnlySpan<byte> json)
    {
        var document = JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true },
            new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject
            ?? throw new JsonException("Expected an agent object.");

        // Translate only the old declarative MCP registrations this runtime can run without
        // stripping an access policy or forwarding credentials carried by the file.
        if (document.Remove("mcpServers", out var legacy) && legacy is not null)
        {
            if (legacy is not JsonObject servers) throw new JsonException("Expected an MCP server map.");
            var tools = document["tools"] as JsonArray ?? new JsonArray();
            if (document["tools"] is not (null or JsonArray)) throw new JsonException("Expected an agent tools array.");
            foreach (var (label, value) in servers)
            {
                if (value is not JsonObject server) throw new JsonException("Expected a legacy MCP server object.");
                if (server["disabled"]?.GetValue<bool>() == true) continue;
                if (document["mcpClient"] is JsonObject client && client["policy"] is JsonObject { Count: > 0 } ||
                    server["headers"] is not (null or JsonObject { Count: 0 }))
                    throw new McpException("Migrate legacy MCP credentials and client policies to Backend 2 before running this agent.");
                if (server["type"]?.GetValue<string>() is not (null or "http" or "streamable-http"))
                    throw new McpException("This legacy agent uses an unsupported MCP transport.");
                var descriptor = new JsonObject
                {
                    ["type"] = "mcp", ["execution"] = "client", ["server_label"] = label,
                    ["server_url"] = server["url"]?.DeepClone(),
                };
                foreach (var option in new[] { "allowed_tools", "allowed_callers", "defer_loading", "namespace", "required" })
                    if (server[option] is { } setting) descriptor[option] = setting.DeepClone();
                tools.Add(descriptor);
            }
            if (document["tools"] is null && tools.Count != 0) document["tools"] = tools;
        }

        foreach (var field in new[] { "skills", "plugins" })
        {
            if (!document.Remove(field, out var legacyBundles) || legacyBundles is null or JsonArray { Count: 0 }) continue;
            throw new McpException("Migrate top-level skills and plugin bundles into Backend 2's tools array before running this agent.");
        }
        var agent = document.Deserialize<Agent>(JsonSerializerOptions.Web);
        return agent is not null && !string.IsNullOrWhiteSpace(agent.Name) ? agent : throw new McpException("The file is not an agent definition.");
    }
}
