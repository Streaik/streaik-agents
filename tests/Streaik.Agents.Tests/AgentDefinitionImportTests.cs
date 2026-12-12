using System.Text;
using System.Text.Json;

namespace Streaik.Agents.Tests;

public sealed class AgentDefinitionImportTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacyPolicyIsRemovedAndOnlyEnabledReadOnlyIsMigrated(bool enabled)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes($$$"""
            {
              "name": "Inventory",
              "mcpClient": { "policy": { "readOnlyHint": {{{(enabled ? "true" : "false")}}}, "openWorldHint": false },
                "capabilities": { "elicitation": { "form": {} } } },
              "tools": [
                {"type":"mcp","server_label":"inventory","server_url":"https://example.test/inventory","execution":"client","allowed_tools":["lookup"]},
                {"type":"mcp","server_label":"catalog","server_url":"https://example.test/catalog","execution":"server","allowed_tools":{"tool_names":[],"read_only":false}},
                {"type":"mcp","server_label":"remote","server_url":"https://example.test/remote","execution":"provider"},
                {"type":"tool_search"}
              ]
            }
            """));
        var agent = AgentDefinitionImport.Read(input)!;
        var json = JsonSerializer.SerializeToElement(agent);
        Assert.False(json.TryGetProperty("mcpClient", out _));
        var tools = json.GetProperty("tools");
        var names = tools[0].GetProperty("allowed_tools");
        if (enabled) names = names.GetProperty("tool_names");
        Assert.Equal("lookup", names[0].GetString());
        var filter = tools[1].GetProperty("allowed_tools");
        Assert.Equal(enabled, filter.GetProperty("read_only").GetBoolean());
        Assert.Empty(filter.GetProperty("tool_names").EnumerateArray());
        Assert.Equal(enabled, tools[2].TryGetProperty("allowed_tools", out var providerFilter));
        if (enabled) Assert.True(providerFilter.GetProperty("read_only").GetBoolean());
        Assert.True(tools[0].GetProperty("capabilities").GetProperty("elicitation").TryGetProperty("form", out _));
        Assert.False(tools[2].TryGetProperty("capabilities", out _));
        Assert.False(tools[3].TryGetProperty("allowed_tools", out _));
    }
}
