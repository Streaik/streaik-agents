using System.Globalization;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Vercel.Models;

namespace Streaik.Agents;

// One per endpoint run. Observe gateway completions, not framework usage updates, which may be aggregates.
internal sealed class AgentRunAccounting
{
    private readonly object _gate = new();
    private readonly Totals _overall = new();
    public void Observe(ResponseResult result) => Observe(result.NormalizedUsage,
        result.Metadata?.GetValueOrDefault("gateway") is JsonElement value ? value : default);

    public void Observe(ResponseUsage? usage, JsonElement gateway)
    {
        var cost = ReadCost(gateway);
        lock (_gate)
            _overall.Add(usage, cost);
    }

    public void ObserveDecision(DecisionResponse result)
    {
        var cost = ReadCost(result.ProviderMetadata?.GetValueOrDefault("gateway") ?? default);
        // Decisions contribute cost, but not tokens, to the public response aggregate.
        lock (_gate) _overall.AddCost(cost);
    }

    public (ResponseUsage? Usage, decimal? Cost) Snapshot()
    {
        lock (_gate) return (_overall.ResponseUsage(), _overall.Cost);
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
        private long? _input, _output, _total, _cached, _cacheWrite, _reasoning;
        private decimal? _cost;
        private bool _costOverflow;

        public decimal? Cost => _costOverflow ? null : _cost;

        public void Add(ResponseUsage? usage, decimal? cost)
        {
            AddCost(cost);
            if (usage is null) return;
            Sum(ref _input, usage.InputTokens);
            Sum(ref _output, usage.OutputTokens);
            Sum(ref _total, usage.TotalTokens);
            Sum(ref _cached, usage.InputTokensDetails?.CachedTokens);
            Sum(ref _cacheWrite, usage.InputTokensDetails?.CacheWriteTokens);
            Sum(ref _reasoning, usage.OutputTokensDetails?.ReasoningTokens);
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

        private static void Sum(ref long? sum, int? count)
        {
            if (count is >= 0) sum = (sum ?? 0) + count.Value;
        }

        private static int? Count(long? sum) => sum is <= int.MaxValue ? (int?)sum : null;
    }
}
