using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Declarative;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Agents.AspNetCore;

public static partial class SharePointRuntimeMcp
{
    [Description("Run a workflow by a group of AI agents.")]
    [McpServerTool(Title = "Run an AI workflow", Name = "agent_sharepoint_runtime_run_workflow", Idempotent = false, ReadOnly = false, OpenWorld = true)]
    private static async Task<CallToolResult> RunWorkflow(
        [Description("Sharepoint or OneDrive link of the agent json files")] List<string> agentJsonFileUrls,
        [Description("Sharepoint or OneDrive link of the workflow yaml file")] string workflowYaml,
        string task, IServiceProvider services, RequestContext<CallToolRequestParams> requestContext,
        CancellationToken cancellationToken = default)
    {
        if (agentJsonFileUrls.Count == 0) throw new McpException("Agents missing. Please include the Agent JSON file urls.");
        if (agentJsonFileUrls.Count > 16) throw new McpException("Supply at most 16 agent file links.");
        if (string.IsNullOrWhiteSpace(task)) throw new McpException("Supply a task for the workflow.");
        var http = Caller(services);
        var files = services.GetRequiredService<SharePointRuntimeFiles>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        var agents = new Dictionary<string, Agent>(StringComparer.OrdinalIgnoreCase);
        foreach (var url in agentJsonFileUrls)
        {
            var agent = await LoadAgentAsync(http, files, url, ct);
            if (!agents.TryAdd(agent.Name!, agent)) throw new McpException("Workflow agent names must be unique.");
        }

        var bytes = await files.ReadAsync(http, workflowYaml, ct);
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var options = new DeclarativeWorkflowOptions(new RuntimeWorkflowAgents(http, agents));
        // No HTTP/MCP handler, host configuration, or environment variables are made available to file content.
        var workflow = DeclarativeWorkflowBuilder.Build<string>(reader, options, input => new ChatMessage(ChatRole.User, input));
        var progress = new ProgressWriter(requestContext);
        var events = new List<string>();
        await using var run = await InProcessExecution.RunStreamingAsync(workflow, task, cancellationToken: ct);
        await foreach (var evt in run.WatchStreamAsync(ct))
        {
            if (evt is WorkflowErrorEvent) throw new McpException("SharePoint workflow execution failed.");
            if (evt is RequestInfoEvent) throw new McpException("This MCP workflow cannot wait for additional input.");
            if (events.Count == 2048) throw new McpException("The workflow exceeded its event limit.");
            events.Add(evt.ToString());
            if (evt is AgentResponseUpdateEvent update) await progress.WriteAsync(update.Update, ct);
        }
        return new() { StructuredContent = JsonSerializer.SerializeToElement(new { events }, JsonSerializerOptions.Web) };
    }

    private sealed class RuntimeWorkflowAgents(HttpContext http, IReadOnlyDictionary<string, Agent> agents) : ResponseAgentProvider
    {
        private readonly ConcurrentDictionary<string, ConcurrentQueue<ChatMessage>> conversations = new(StringComparer.Ordinal);

        public override Task<string> CreateConversationAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = Guid.NewGuid().ToString("n");
            conversations.TryAdd(id, new());
            return Task.FromResult(id);
        }

        public override Task<ChatMessage> CreateMessageAsync(string conversationId, ChatMessage conversationMessage, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(conversationMessage.MessageId)) conversationMessage.MessageId = Guid.NewGuid().ToString("n");
            Conversation(conversationId).Enqueue(conversationMessage);
            return Task.FromResult(conversationMessage);
        }

        public override Task<ChatMessage> GetMessageAsync(string conversationId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Conversation(conversationId).First(message => message.MessageId == messageId));

        public override async IAsyncEnumerable<ChatMessage> GetMessagesAsync(string conversationId, int? limit = null, string? after = null,
            string? before = null, bool newestFirst = false, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var messages = Conversation(conversationId).ToArray();
            var start = after is null ? 0 : Array.FindIndex(messages, message => message.MessageId == after) + 1;
            var end = before is null ? messages.Length : Array.FindIndex(messages, message => message.MessageId == before);
            IEnumerable<ChatMessage> result = messages.Skip(start).Take(Math.Max(0, end - start));
            if (newestFirst) result = result.Reverse();
            if (limit is > 0) result = result.Take(limit.Value);
            foreach (var message in result)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return message;
            }
            await Task.CompletedTask;
        }

        public override async IAsyncEnumerable<AgentResponseUpdate> InvokeAgentAsync(string agentId, string? agentVersion, string? conversationId,
            IEnumerable<ChatMessage>? messages, IDictionary<string, object?>? inputArguments,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (!agents.TryGetValue(agentId, out var agent)) throw new McpException("A workflow agent was not included in the supplied files.");
            conversationId ??= await CreateConversationAsync(cancellationToken);
            var input = messages?.ToArray() ?? Conversation(conversationId).ToArray();
            if (messages is not null)
                foreach (var message in input) await CreateMessageAsync(conversationId, message, cancellationToken);
            await foreach (var update in RunAgentAsync(http, agent, input, cancellationToken)) yield return update;
        }

        private ConcurrentQueue<ChatMessage> Conversation(string id) => conversations.TryGetValue(id, out var conversation)
            ? conversation : throw new McpException("Unknown workflow conversation.");
    }
}
