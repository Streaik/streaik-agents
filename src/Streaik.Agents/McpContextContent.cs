using System.Text.Json;
using Microsoft.Extensions.AI;
using Streaik.Tools;

namespace Streaik.Agents;

// Display-only. Never represented as a chat message or replayable function result.
internal sealed class McpContextContent(string location, IReadOnlyList<McpContextBlock> blocks) : AIContent
{
    public string Location { get; } = location;
    public IReadOnlyList<McpContextBlock> Blocks { get; } = blocks;

    internal static McpContextBlock[]? ReadBlocks(JsonElement blocks)
    {
        if (blocks.ValueKind != JsonValueKind.Array || blocks.GetArrayLength() is 0 or > 64) return null;
        try { return blocks.Deserialize<McpContextBlock[]>(McpContextBlock.Json); }
        catch (JsonException) { return null; }
    }

    internal static bool ReadFrame(JsonElement frame, out McpContextBlock[]? blocks)
    {
        blocks = null;
        if (frame.ValueKind != JsonValueKind.Object || !frame.TryGetProperty("type", out var type) ||
            type.ValueKind != JsonValueKind.String || !type.ValueEquals(McpContextBlock.StreamType)) return false;
        if (frame.TryGetProperty("blocks", out var data)) blocks = ReadBlocks(data);
        return true;
    }
}
