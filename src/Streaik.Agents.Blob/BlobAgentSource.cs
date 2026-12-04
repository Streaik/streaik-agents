using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace Streaik.Agents.Blob;

public sealed class BlobAgentSource(BlobContainerClient container, string? prefix = null, TimeProvider? clock = null)
    : IAgentSource
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly string? _prefix = NormalizePrefix(prefix);
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private volatile Snapshot? _cache;

    public async Task<IReadOnlyList<Agent>> GetAgentsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_cache is { } cached && _clock.GetUtcNow() < cached.ExpiresAt) return cached.Agents;

        await _refresh.WaitAsync(cancellationToken);
        try
        {
            if (_cache is { } current && _clock.GetUtcNow() < current.ExpiresAt) return current.Agents;
            var agents = (await LoadAsync(requireContainer: false, cancellationToken)).Select(entry => entry.Agent).ToList().AsReadOnly();
            _cache = new Snapshot(agents, _clock.GetUtcNow().Add(CacheDuration));
            return agents;
        }
        finally
        {
            _refresh.Release();
        }
    }

    public async Task<IReadOnlyList<Agent>> ListDefinitionsAsync(CancellationToken ct = default)
        => (await LoadAsync(requireContainer: true, ct)).Select(entry => entry.Agent)
            .OrderBy(agent => agent.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    public async Task<Agent?> FindDefinitionAsync(string name, CancellationToken ct = default)
        => (await FindAsync(name, ct))?.Agent;

    public Task<Agent> CreateAsync(Agent agent, CancellationToken ct = default) => SaveAsync(null, agent, ct);

    public Task<Agent> UpdateAsync(string name, Agent agent, CancellationToken ct = default) => SaveAsync(name, agent, ct);

    public Task<bool> DeleteAsync(string name, CancellationToken ct = default) => MutateAsync(async () =>
    {
        if (await FindAsync(name, ct) is not { } entry) return false;
        await entry.Blob.DeleteAsync(DeleteSnapshotsOption.IncludeSnapshots, new BlobRequestConditions { IfMatch = entry.ETag }, ct);
        return true;
    }, ct);

    private Task<Agent> SaveAsync(string? name, Agent agent, CancellationToken ct)
    {
        if (agent.Name is not { Length: > 0 and <= 256 } agentName || agentName != agentName.Trim()
            || agentName is "." or ".." || agentName.Any(char.IsControl))
            throw new AgentRequestException("Provide an agent name of 1–256 characters with no surrounding whitespace or control characters; '.' and '..' are not names.");
        if (name is not null && !string.Equals(name, agentName, StringComparison.OrdinalIgnoreCase))
            throw new AgentRequestException("The definition name must match the name in the URL.");
        if (agent.AdditionalProperties?.Keys.Any(Agent.IsRemovedField) == true)
            throw new AgentRequestException("The definition contains removed fields; use tools instead of mcpServers, skills or plugins.");
        AgentRuntime.Validate(agent);

        return MutateAsync(async () =>
        {
            var existing = await FindAsync(name ?? agentName, ct);
            if (name is null && existing is not null) throw new BlobAgentConflictException();
            if (name is not null && existing is null) throw new AgentRequestException("The named agent was not found.", "agent_not_found");

            // A stable case-insensitive key prevents concurrent creates from writing distinct blobs for the same name.
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(agentName.ToUpperInvariant())));
            var blob = existing?.Blob ?? container.GetBlobClient($"{_prefix}{key}/Agent.json");
            var conditions = existing is null ? new BlobRequestConditions { IfNoneMatch = ETag.All }
                : new BlobRequestConditions { IfMatch = existing.ETag };
            var result = await blob.UploadAsync(BinaryData.FromObjectAsJson(agent, JsonSerializerOptions.Web), new BlobUploadOptions
            {
                Conditions = conditions,
                HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" }
            }, ct);
            agent.Created = result.Value.LastModified.ToUnixTimeSeconds();
            return agent;
        }, ct);
    }

    private async Task<T> MutateAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        // A refresh started before a write must not repopulate the cache with the old definition after the write.
        await _refresh.WaitAsync(ct);
        try
        {
            return await action();
        }
        catch (RequestFailedException error) when (error.Status == 412
            || error.ErrorCode is "BlobAlreadyExists" or "BlobNotFound")
        {
            throw new BlobAgentConflictException();
        }
        finally
        {
            _cache = null;
            _refresh.Release();
        }
    }

    private async Task<BlobDefinition?> FindAsync(string name, CancellationToken ct)
    {
        var matches = (await LoadAsync(requireContainer: true, ct))
            .Where(entry => string.Equals(entry.Agent.Name, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length > 1) throw new BlobAgentConflictException();
        return matches.SingleOrDefault();
    }

    private async Task<List<BlobDefinition>> LoadAsync(bool requireContainer, CancellationToken ct)
    {
        if (!await container.ExistsAsync(ct))
        {
            if (requireContainer) throw new AgentCatalogUnavailableException(new InvalidOperationException("The configured blob container does not exist."));
            return [];
        }

        var agents = new List<BlobDefinition>();
        await foreach (var item in container.GetBlobsAsync(BlobTraits.None, BlobStates.None, _prefix, ct))
        {
            if (!item.Name.EndsWith("Agent.json", StringComparison.OrdinalIgnoreCase)) continue;
            var blob = container.GetBlobClient(item.Name);
            BlobDownloadResult definition;
            try { definition = (await blob.DownloadContentAsync(ct)).Value; }
            catch (RequestFailedException error) when (error.ErrorCode == "BlobNotFound") { continue; }
            using var stream = definition.Content.ToStream();
            if (AgentDefinitionImport.Read(stream, definition.Details?.LastModified ?? item.Properties?.LastModified) is { } agent)
                agents.Add(new(agent, blob, definition.Details?.ETag ?? item.Properties?.ETag ?? default));
        }
        return agents;
    }

    private static string? NormalizePrefix(string? value)
        => value?.Trim().Replace('\\', '/').Trim('/') is { Length: > 0 } path ? path + "/" : null;

    private sealed record BlobDefinition(Agent Agent, BlobClient Blob, ETag ETag);
    private sealed record Snapshot(IReadOnlyList<Agent> Agents, DateTimeOffset ExpiresAt);
}

public sealed class BlobAgentConflictException() : Exception("The blob agent already exists, is ambiguous, or changed during the operation.");
