using System.Text.Json;
using Microsoft.Extensions.AI;
using Streaik.Responses;

namespace Streaik.Agents;

// A declaration only. The runtime must never invoke this function on behalf of the browser.
internal sealed class BrowserFunction(string name, string? description, JsonElement schema, bool asynchronous = false, bool wait = false) : AIFunctionDeclaration
{
    public override string Name => name;
    public override string Description => description ?? string.Empty;
    public override JsonElement JsonSchema => schema;
    internal bool Async => asynchronous;
    internal bool Wait => wait;
}

internal sealed class BrowserFunctionCall(string id, string name, Dictionary<string, object?> arguments)
    : FunctionCallContent(id, name, arguments);

internal sealed class BrowserAsyncCapture(IEnumerable<object> items, string? stop = null) : AIContent
{
    internal const string CaptureKey = "streaikNativeAsyncTurn";
    internal const string ReplayKey = "streaikNativeAsyncReplay";
    internal object Value { get; } = new { id = Guid.NewGuid().ToString("N"), stop, items = items.ToArray() };
    internal static bool Enabled(ChatOptions? options) => options?.Tools?.OfType<BrowserFunction>().Any(tool => tool.Wait) == true;
}

internal sealed class BrowserResponsesReplay(string model, IReadOnlyList<ResponseInputItem> items) : AIContent
{
    internal IReadOnlyList<ResponseInputItem> Read(string? currentModel) => currentModel == model ? items
        : throw AgentAsyncTools.Invalid("Async browser tool history belongs to another model.");
}

internal sealed class BrowserMessagesModel(string model) : AIContent
{
    internal bool Matches(string? currentModel) => currentModel == model;
}
