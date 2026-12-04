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
        => (await ReadSnapshotAsync(cancellationToken)).Agents;

    private async Task<Snapshot> ReadSnapshotAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_cache is { } cached && _clock.GetUtcNow() < cached.ExpiresAt) return cached;

        await _refresh.WaitAsync(ct);
        try
        {
            if (_cache is { } current && _clock.GetUtcNow() < current.ExpiresAt) return current;
            return _cache = await LoadAsync(_cache, ct);
        }
        finally
        {
            _refresh.Release();
        }
    }

    public async Task<IReadOnlyList<Agent>> ListDefinitionsAsync(CancellationToken ct = default)
        => RequireContainer(await ReadSnapshotAsync(ct)).Agents;

    public async Task<Agent?> FindDefinitionAsync(string name, CancellationToken ct = default)
        => Find(RequireContainer(await ReadSnapshotAsync(ct)), name)?.Agent;

    public Task<Agent> CreateAsync(Agent agent, CancellationToken ct = default) => SaveAsync(null, agent, ct);

    public Task<Agent> UpdateAsync(string name, Agent agent, CancellationToken ct = default) => SaveAsync(name, agent, ct);

    public Task<bool> DeleteAsync(string name, CancellationToken ct = default) => MutateAsync(async snapshot =>
    {
        if (Find(snapshot, name) is not { } entry) return false;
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

        return MutateAsync(async snapshot =>
        {
            var existing = Find(snapshot, name ?? agentName);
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

    private async Task<T> MutateAsync<T>(Func<Snapshot, Task<T>> action, CancellationToken ct)
    {
        // A refresh started before a write must not repopulate the cache with the old definition after the write.
        await _refresh.WaitAsync(ct);
        try
        {
            // Validate against a fresh listing, even when readers still have a live snapshot.
            var snapshot = _cache = await LoadAsync(_cache, ct);
            return await action(RequireContainer(snapshot));
        }
        catch (RequestFailedException error) when (error.Status == 412
            || error.ErrorCode is "BlobAlreadyExists" or "BlobNotFound")
        {
            throw new BlobAgentConflictException();
        }
        finally
        {
            // Retain reusable contents but force the next reader to see the mutation.
            if (_cache is { } snapshot) _cache = snapshot with { ExpiresAt = DateTimeOffset.MinValue };
            _refresh.Release();
        }
    }

    private static Snapshot RequireContainer(Snapshot snapshot) => snapshot.ContainerExists ? snapshot
        : throw new AgentCatalogUnavailableException(new InvalidOperationException("The configured blob container does not exist."));

    private static BlobDefinition? Find(Snapshot snapshot, string name)
    {
        var matches = snapshot.Entries.Values
            .Where(entry => string.Equals(entry.Agent.Name, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length > 1) throw new BlobAgentConflictException();
        return matches.SingleOrDefault();
    }

    private async Task<Snapshot> LoadAsync(Snapshot? previous, CancellationToken ct)
    {
        if (!await container.ExistsAsync(ct))
            return new(new(), Array.Empty<Agent>(), false, _clock.GetUtcNow().AddSeconds(10));

        var entries = new Dictionary<string, BlobDefinition>(StringComparer.Ordinal);
        await foreach (var item in container.GetBlobsAsync(BlobTraits.None, BlobStates.None, _prefix, ct))
        {
            if (!item.Name.EndsWith("Agent.json", StringComparison.OrdinalIgnoreCase)) continue;
            if (item.Properties?.ETag is { } tag && tag != default
                && previous?.Entries.TryGetValue(item.Name, out var saved) == true && saved.ETag == tag)
            {
                entries[item.Name] = saved;
                continue;
            }
            var blob = container.GetBlobClient(item.Name);
            BlobDownloadResult definition;
            try { definition = (await blob.DownloadContentAsync(ct)).Value; }
            catch (RequestFailedException error) when (error.ErrorCode == "BlobNotFound") { continue; }
            using var stream = definition.Content.ToStream();
            if (AgentDefinitionImport.Read(stream, definition.Details?.LastModified ?? item.Properties?.LastModified) is { } agent)
                entries[item.Name] = new(agent, blob, definition.Details?.ETag ?? item.Properties?.ETag ?? default);
        }
        var agents = entries.Values.Select(entry => entry.Agent).OrderBy(agent => agent.Name, StringComparer.OrdinalIgnoreCase).ToList().AsReadOnly();
        return new(entries, agents, true, _clock.GetUtcNow().Add(CacheDuration));
    }

    private static string? NormalizePrefix(string? value)
        => value?.Trim().Replace('\\', '/').Trim('/') is { Length: > 0 } path ? path + "/" : null;

    private sealed record BlobDefinition(Agent Agent, BlobClient Blob, ETag ETag);
    private sealed record Snapshot(Dictionary<string, BlobDefinition> Entries, IReadOnlyList<Agent> Agents, bool ContainerExists, DateTimeOffset ExpiresAt);
}

public sealed class BlobAgentConflictException() : Exception("The blob agent already exists, is ambiguous, or changed during the operation.");
