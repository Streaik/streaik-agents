using System.Text.Json;

namespace Streaik.Agents.AspNetCore;

internal sealed class AgentGatewayMetadata(TimeProvider clock, long? started)
{
    private long? _firstDelta;
    private long _lastDelta;

    public void ObserveDelta()
    {
        _lastDelta = clock.GetTimestamp();
        _firstDelta ??= _lastDelta;
    }

    public JsonElement? Snapshot(int? outputTokens, decimal? cost)
    {
        var gateway = new Dictionary<string, object>();
        if (cost is { } amount) gateway["cost"] = amount;
        // Match the gateway: first outgoing content delta, then output tokens over the first-to-last delta interval.
        if (started is { } start && _firstDelta is { } first)
        {
            gateway["ttft"] = clock.GetElapsedTime(start, first).TotalSeconds;
            var duration = clock.GetElapsedTime(first, _lastDelta).TotalSeconds;
            if (outputTokens is { } tokens && duration > 0) gateway["tps"] = tokens / duration;
        }
        return gateway.Count == 0 ? null : JsonSerializer.SerializeToElement(gateway);
    }
}
