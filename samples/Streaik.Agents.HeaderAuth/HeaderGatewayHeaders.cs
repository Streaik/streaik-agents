using System.Net.Http.Headers;
using Streaik.Agents.AspNetCore;
using Streaik.Catalog;

namespace Streaik.Agents.HeaderAuth;

internal sealed class HeaderGatewayHeaders : IAgentGatewayHeaders
{
    public ValueTask<IReadOnlyDictionary<string, string>?> GetSkillCatalogHeadersAsync(HttpContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in context.Request.Headers)
            if (name.StartsWith("x-", StringComparison.OrdinalIgnoreCase) && name.EndsWith("-key", StringComparison.OrdinalIgnoreCase)
                && values.Count == 1 && values[0]?.Trim() is { Length: > 0 } key && !key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == ','))
                headers.TryAdd(name, key);
        foreach (var key in headers.Keys.ToArray())
        {
            var settings = ReadSettings(context, key[2..^4].ToLowerInvariant(), out var missing);
            if (missing is not null) { headers.Remove(key); continue; }
            foreach (var (name, value) in settings) headers.TryAdd(name, value);
        }
        return ValueTask.FromResult<IReadOnlyDictionary<string, string>?>(headers);
    }

    public ValueTask<IReadOnlyDictionary<string, string>> GetHeadersAsync(HttpContext context, Agent agent, CancellationToken cancellationToken)
        => GetHeadersAsync(context, agent, singleProvider: true, cancellationToken);

    public ValueTask<IReadOnlyDictionary<string, string>> GetHeadersAsync(HttpContext context, Agent agent,
        bool singleProvider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var provider = AgentRuntime.GetProvider(agent);
        var name = $"x-{provider}-key";
        var requestHeaders = context.Request.Headers;
        string? key = null;
        if (requestHeaders.TryGetValue(name, out var values))
        {
            if (values.Count == 1) key = values[0]?.Trim();
        }
        else if (singleProvider && requestHeaders.Authorization.Count == 1
            && AuthenticationHeaderValue.TryParse(requestHeaders.Authorization[0], out var auth)
            && auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            key = auth.Parameter;

        if (string.IsNullOrWhiteSpace(key) || key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == ','))
            throw new AgentGatewayAuthenticationException(singleProvider
                ? $"Provide one provider API key in '{name}' or 'Authorization: Bearer'."
                : $"Provide one provider API key in '{name}' for this mixed-provider workflow.");

        // Normalize both input forms into the selected provider's gateway credential.
        // No other caller headers or authentication reach the gateway.
        var headers = ReadSettings(context, provider, out var missing);
        if (missing is not null) throw new AgentGatewayAuthenticationException($"Provide one non-empty '{missing}' header for HeaderAuth.");
        headers.Add(name, key);
        return ValueTask.FromResult<IReadOnlyDictionary<string, string>>(headers);
    }

    private static Dictionary<string, string> ReadSettings(HttpContext context, string provider, out string? missing)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        missing = null;
        foreach (var name in ProviderCatalog.RequiredHeaders(provider))
        {
            var values = context.Request.Headers[name];
            if (values.Count != 1 || values[0]?.Trim() is not { Length: > 0 and <= 256 } value
                || value.Any(c => c is < ' ' or > '~' or ',')) { missing = name; break; }
            result[name] = value;
        }
        return result;
    }
}
