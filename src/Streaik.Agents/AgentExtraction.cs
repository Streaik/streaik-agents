using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Streaik.Tools;
using Streaik.Vercel.Models;

namespace Streaik.Agents;

public sealed partial class AgentRuntime
{
    private async Task<ExtractionResponse> ExtractAsync(AgentRunTarget target, ExtractionRequest request,
        AgentRunAccounting? accounting, CancellationToken ct)
    {
        var provider = request.Model[..request.Model.IndexOf('/')];
        using var http = new HttpRequestMessage(HttpMethod.Post, "api/extractions") { Content = JsonContent.Create(request) };
        if (target.SearchHeaders.TryGetValue(provider, out var credentials))
            AddHeaders(http, ScopeHeaders(credentials, new(StringComparer.Ordinal) { provider }));
        using var response = await gateway.SendAsync(http, ct);
        if (!response.IsSuccessStatusCode) throw new AgentGatewayHttpException(response.StatusCode, "Attachment extraction failed.");
        var result = await response.Content.ReadFromJsonAsync<ExtractionResponse>(ct) ?? throw new JsonException();
        accounting?.Observe(null, result.ProviderMetadata?.GetValueOrDefault("gateway") ?? default);
        return result;
    }

    // Both streaming and non-streaming agents (including workflow participants) pass through here.
    private sealed class ExtractionClient(IChatClient inner, AttachmentExtraction extraction, bool requireInline) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            await base.GetResponseAsync(await PrepareAsync(messages, cancellationToken), options, cancellationToken);

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var update in base.GetStreamingResponseAsync(await PrepareAsync(messages, cancellationToken), options, cancellationToken))
                yield return update;
        }

        private async Task<ChatMessage[]> PrepareAsync(IEnumerable<ChatMessage> messages, CancellationToken ct)
        {
            var history = messages.ToArray();
            for (var i = 0; i < history.Length; i++)
            {
                var message = history[i];
                if (message.Role != ChatRole.User || !message.Contents.Any(part => part is DataContent or UriContent)) continue;
                var parts = message.Contents.ToList();
                for (var j = 0; j < parts.Count; j++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (requireInline && parts[j] is UriContent) throw new AgentRequestException("Extraction requires inline attachments.");
                    if (parts[j] is not DataContent data) continue;
                    try
                    {
                        var file = AttachmentExtraction.Inline(data.Uri, data.MediaType, data.Name);
                        if (await extraction.ReplaceAsync(file, ct) is { } text) parts[j] = new TextContent(text);
                    }
                    catch (JsonException) when (!requireInline) { throw new AgentRequestException("Could not read the complete document."); }
                    catch (JsonException) { throw new AgentGatewayHttpException(System.Net.HttpStatusCode.BadGateway, "Invalid attachment extraction result."); }
                }
                history[i] = message.Clone();
                history[i].Contents = parts;
            }
            return history;
        }
    }
}
