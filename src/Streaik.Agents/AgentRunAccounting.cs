using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Streaik.Responses;
using Streaik.Vercel.Models;

namespace Streaik.Agents;

// One per endpoint run. Observe gateway completions, not framework usage updates, which may be aggregates.
internal sealed class AgentRunAccounting(bool trackTelemetry = false)
{
    private readonly object _gate = new();
    private readonly Totals _overall = new();
    private readonly Dictionary<(string AgentId, string Provider), Totals>? _pairs = trackTelemetry ? new() : null;

    public void Observe(string agentId, string provider, ResponseResult result) => Observe(agentId, provider, result.NormalizedUsage,
        result.Metadata?.GetValueOrDefault("gateway") is JsonElement value ? value : default);

    public void Observe(string agentId, string provider, ResponseUsage? usage, JsonElement gateway)
    {
        var cost = ReadCost(gateway);
        lock (_gate)
        {
            _overall.Add(usage, cost);
            Pair(agentId, provider)?.Add(usage, cost);
        }
    }

    public void ObserveDecision(string? agentId, string provider, DecisionResponse result)
    {
        var cost = ReadCost(result.ProviderMetadata?.GetValueOrDefault("gateway") ?? default);
        lock (_gate)
        {
            // Decisions contribute cost, but not tokens, to the public response aggregate.
            _overall.AddCost(cost);
            if (agentId is not null && Pair(agentId, provider) is { } pair)
            {
                pair.AddCost(cost);
                pair.AddTokens(result.Usage?.InputTokens, result.Usage?.OutputTokens);
            }
        }
    }

    public (ResponseUsage? Usage, decimal? Cost) Snapshot()
    {
        lock (_gate) return (_overall.ResponseUsage(), _overall.Cost);
    }

    internal sealed record TelemetryRow(string AgentId, string Provider, JsonElement Usage, decimal? Cost);

    public TelemetryRow[] TelemetrySnapshot()
    {
        lock (_gate)
            return _pairs?.Select(pair => new TelemetryRow(pair.Key.AgentId, pair.Key.Provider,
                pair.Value.TelemetryUsage(), pair.Value.Cost)).ToArray() ?? [];
    }

    private Totals? Pair(string agentId, string provider)
    {
        if (_pairs is null) return null;
        var key = (agentId, provider);
        if (!_pairs.TryGetValue(key, out var pair)) _pairs.Add(key, pair = new());
        return pair;
    }

    private static decimal? ReadCost(JsonElement gateway)
    {
        if (gateway.ValueKind != JsonValueKind.Object || !gateway.TryGetProperty("cost", out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDecimal(out var number) && number >= 0 => number,
            JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                && number >= 0 => number,
            _ => null
        };
    }

    private sealed class Totals
    {
        private static readonly JsonSerializerOptions TelemetryJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        private long? _input, _output, _total, _cached, _cacheWrite, _reasoning;
        private decimal? _cost;
        private bool _costOverflow;

        public decimal? Cost => _costOverflow ? null : _cost;

        public void Add(ResponseUsage? usage, decimal? cost)
        {
            AddCost(cost);
            if (usage is null) return;
            AddTokens(usage.InputTokens, usage.OutputTokens);
            Sum(ref _total, usage.TotalTokens);
            Sum(ref _cached, usage.InputTokensDetails?.CachedTokens);
            Sum(ref _cacheWrite, usage.InputTokensDetails?.CacheWriteTokens);
            Sum(ref _reasoning, usage.OutputTokensDetails?.ReasoningTokens);
        }

        public void AddTokens(int? input, int? output)
        {
            Sum(ref _input, input);
            Sum(ref _output, output);
        }

        public void AddCost(decimal? amount)
        {
            if (_costOverflow || amount is not { } cost) return;
            var prior = _cost ?? 0;
            if (cost > decimal.MaxValue - prior) _costOverflow = true;
            else _cost = prior + cost;
        }

        public ResponseUsage? ResponseUsage()
        {
            var input = Count(_input);
            var output = Count(_output);
            var total = Count(_total);
            var cached = Count(_cached);
            var cacheWrite = Count(_cacheWrite);
            var reasoning = Count(_reasoning);
            return input is null && output is null && total is null && cached is null && cacheWrite is null && reasoning is null
                ? null : new ResponseUsage
                {
                    InputTokens = input, OutputTokens = output, TotalTokens = total,
                    InputTokensDetails = cached is not null || cacheWrite is not null
                        ? new() { CachedTokens = cached, CacheWriteTokens = cacheWrite } : null,
                    OutputTokensDetails = reasoning is not null ? new() { ReasoningTokens = reasoning } : null
                };
        }

        public JsonElement TelemetryUsage() => JsonSerializer.SerializeToElement(new
        {
            input_tokens = _input,
            output_tokens = _output,
            // Preserve reported usage when there is no split; do not use it for calculated totals.
            total_tokens = (_input + _output) ?? _total,
            input_tokens_details = _cached is not null || _cacheWrite is not null
                ? new { cached_tokens = _cached, cache_write_tokens = _cacheWrite } : null,
            output_tokens_details = _reasoning is not null ? new { reasoning_tokens = _reasoning } : null
        }, TelemetryJson);

        private static void Sum(ref long? sum, int? count)
        {
            if (count is >= 0) sum = (sum ?? 0) + count.Value;
        }

        private static int? Count(long? sum) => sum is <= int.MaxValue ? (int?)sum : null;
    }
}
