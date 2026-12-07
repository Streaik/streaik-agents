using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Web;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Streaik.Agents.AspNetCore;
using Streaik.Agents.AzureAuth;
using Streaik.Agents.HeaderAuth;
using Streaik.Agents.Json;
using Streaik.Tools;

namespace Streaik.Agents.Tests;

internal sealed class TestAgentHost(WebApplication app, HttpClient client, GatewayFixture gateway) : IAsyncDisposable
{
    private const string Issuer = "https://issuer.example.test/tenant/v2.0";
    private const string Audience = "00000000-0000-0000-0000-000000000001";
    internal const string DownstreamScope = "api://test-gateway/access_as_user";
    private static readonly SecurityKey SigningKey = new SymmetricSecurityKey(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray());

    public HttpClient Client { get; } = client;
    public GatewayFixture Gateway { get; } = gateway;

    public static async Task<TestAgentHost> StartAsync(bool azure = false, IAgentSource? extraSource = null, HostedToolAccess? mcp = null,
        string? signingSecret = "test-agent-tool-signing-key", TimeProvider? clock = null,
        Action<IServiceCollection>? configureServices = null, bool sharePointWorkflows = false)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["StreaikAgents:GatewayEndpoint"] = "https://gateway.example.test/base",
            ["StreaikAgents:ToolApprovalSigningSecret"] = signingSecret,
            ["StreaikAgents:GatewayScopes:0"] = DownstreamScope,
            ["StreaikAgents:SharePointRuntime:EnableWorkflows"] = sharePointWorkflows.ToString(),
            ["Mcp:BrowserOrigins:0"] = "https://web.example.test",
            ["AzureAd:Instance"] = "https://login.microsoftonline.com/",
            ["AzureAd:TenantId"] = "00000000-0000-0000-0000-000000000002",
            ["AzureAd:ClientId"] = Audience,
            ["AzureAd:RequiredScope"] = "access_as_user"
        });

        var fixture = new GatewayFixture();
        builder.Services.AddStreaikAgents(builder.Configuration.GetSection("StreaikAgents"));
        if (clock is not null) builder.Services.AddSingleton(clock);
        if (mcp is not null) builder.Services.AddSingleton(mcp);
        builder.Services.AddHttpClient(AgentHosting.GatewayClientName).ConfigurePrimaryHttpMessageHandler(() => fixture);
        if (azure)
        {
            builder.Services.AddAzureAgentSources(builder.Configuration.GetSection("BlobAgents"));
            builder.Services.AddAzureAgentAuth(builder.Configuration);
            builder.Services.Replace(ServiceDescriptor.Singleton(_ => DispatchProxy.Create<ITokenAcquisition, TestAcquisition>()));
            builder.Services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                // Keep real JWT challenge, signature and scope enforcement, but no calls to discovery or MSAL.
                var config = new OpenIdConnectConfiguration { Issuer = Issuer };
                config.SigningKeys.Add(SigningKey);
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(config);
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = Issuer, ValidAudience = Audience, IssuerSigningKey = SigningKey, ValidateIssuerSigningKey = true
                };
            });
        }
        else
        {
            builder.Services.AddSingleton<IAgentSource, JsonAgentSource>();
            builder.Services.AddScoped<IAgentGatewayHeaders, HeaderGatewayHeaders>();
            builder.Services.AddAgentOpenApi();
        }
        builder.Services.AddSingleton<IAgentSource, TestAgentSource>();
        if (extraSource is not null) builder.Services.AddSingleton(extraSource);
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        if (azure) app.MapAzureAuthAgents();
        else
        {
            app.MapStreaikAgents();
            app.MapAgentReference();
        }
        await app.StartAsync();
        return new TestAgentHost(app, new HttpClient(new SocketsHttpHandler { MaxResponseDrainSize = 0 })
        {
            BaseAddress = new Uri(app.Urls.Single()),
            Timeout = TimeSpan.FromSeconds(15)
        }, fixture);
    }

    public static string Token(string user, string scope = "access_as_user", IEnumerable<Claim>? extraClaims = null, string? audience = null) =>
        new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        Issuer, audience ?? Audience, [new Claim("sub", user), new Claim("scp", scope), .. (extraClaims ?? [])], expires: DateTime.UtcNow.AddMinutes(5),
        signingCredentials: new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256)));

    public static HttpRequestMessage Post(string path, object body, string? credential = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (credential is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        return request;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
    }

    public class TestAcquisition : DispatchProxy
    {
        protected override object Invoke(MethodInfo? method, object?[]? arguments)
        {
            Assert.Equal(nameof(ITokenAcquisition.GetAccessTokenForUserAsync), method?.Name);
            Assert.Equal(DownstreamScope, Assert.Single(arguments!.OfType<IEnumerable<string>>().Single()));
            var user = Assert.Single(arguments!.OfType<ClaimsPrincipal>());
            var subject = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
            Assert.False(string.IsNullOrWhiteSpace(subject));
            return Task.FromResult($"downstream-{subject}");
        }
    }

    private sealed class TestAgentSource : IAgentSource
    {
        public Task<IReadOnlyList<Agent>> GetAgentsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Agent>>([
                new() { Name = "GreetingAgent", Instructions = "Reply with a greeting.", Model = new() { Id = "openai/test" } },
                new() { Name = "ReviewAgent", Model = new() { Id = "openai/review" } }
            ]);
    }
}

internal sealed class GatewayFixture : HttpMessageHandler
{
    public const string Completed = """
        {"id":"resp_fixture","object":"response","status":"completed","created_at":1690000000,"model":"openai/test",
         "output":[{"id":"msg_fixture","status":"completed","type":"message","role":"assistant","content":[{"type":"output_text","text":"Hello there","annotations":[]}]}],
         "usage":{"input_tokens":5,"output_tokens":2,"total_tokens":7}}
        """;

    public const string FirstDelta = "data: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_fixture\",\"delta\":\"Hello\"}\n\n";
    private static readonly string Sse = FirstDelta
        + "data: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_fixture\",\"delta\":\" there\"}\n\n"
        + $"data: {{\"type\":\"response.completed\",\"response\":{Completed.ReplaceLineEndings("")}}}\n\ndata: [DONE]\n\n";

    public ConcurrentQueue<GatewayCall> Calls { get; } = new();
    public Func<GatewayCall, HttpResponseMessage>? Respond { get; set; }
    public Func<GatewayCall, CancellationToken, Task<HttpResponseMessage>>? RespondAsync { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var json = JsonDocument.Parse(request.Content is null ? "null" : await request.Content.ReadAsStringAsync(cancellationToken));
        var call = new GatewayCall(request.RequestUri!, json.RootElement.Clone(),
            request.Headers.ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase));
        Calls.Enqueue(call);
        if (RespondAsync is { } respond) return await respond(call, cancellationToken);
        return Respond?.Invoke(call) ?? (request.Method == HttpMethod.Get ? Reply("""{"object":"list","data":[]}""")
            : call.Body.GetProperty("stream").GetBoolean() ? Reply(Sse, stream: true) : Reply(Completed));
    }

    public static HttpResponseMessage Reply(string content, bool stream = false, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(content, Encoding.UTF8, stream ? "text/event-stream" : "application/json")
    };

    public static HttpResponseMessage Complete(GatewayCall call, object[] output)
    {
        var result = JsonSerializer.Serialize(new { id = $"resp_{Guid.NewGuid():N}", status = "completed", output });
        return ReplyResult(call, result);
    }

    public static HttpResponseMessage ReplyResult(GatewayCall call, string result, string prefix = "") => call.Body.GetProperty("stream").GetBoolean()
        ? Reply($"{prefix}data: {{\"type\":\"response.completed\",\"response\":{result}}}\n\ndata: [DONE]\n\n", stream: true)
        : Reply(result);

    public static HttpResponseMessage Text(GatewayCall call, string text) => Complete(call,
        [new { id = "msg_fixture", type = "message", role = "assistant", content = new[] { new { type = "output_text", text } } }]);

    public static HttpResponseMessage Native(GatewayCall call, string text = "Hello there", string? tool = null, string id = "call_native",
        string arguments = "{\"city\":\"Lyon\"}", bool limit = false, bool terminate = true, bool includeReplay = false)
    {
        return call.Endpoint.AbsolutePath.EndsWith("/v1/messages", StringComparison.Ordinal) ? Messages() : Chat();

        HttpResponseMessage Messages()
        {
            var reason = limit ? "max_tokens" : tool is null ? "end_turn" : "tool_use";
            var usage = new { input_tokens = 3, output_tokens = 2, cache_read_input_tokens = 2, cache_creation_input_tokens = 1 };
            var thinking = new { type = "thinking", thinking = "private-thought", signature = "private-signature" };
            var toolIndex = includeReplay ? 1 : 0;
            if (!call.Body.GetProperty("stream").GetBoolean())
            {
                object block = tool is null ? new { type = "text", text } : new { type = "tool_use", id, name = tool, input = JsonSerializer.Deserialize<JsonElement>(arguments) };
                return Reply(JsonSerializer.Serialize(new { id = "msg_fixture", type = "message", role = "assistant", model = "fixture",
                    content = includeReplay ? new[] { thinking, block } : new[] { block }, stop_reason = reason, usage, metadata = NativeCost() }));
            }
            object start = tool is null ? new { type = "text", text = "" } : new { type = "tool_use", id, name = tool, input = new { } };
            string Delta(string fragment) => Frame(new { type = "content_block_delta", index = toolIndex, delta = tool is null
                ? (object)new { type = "text_delta", text = fragment } : new { type = "input_json_delta", partial_json = fragment } }, "content_block_delta");
            var value = tool is null ? text : arguments;
            return Reply(Frame(new { type = "message_start", message = new { id = "msg_fixture", type = "message", model = "fixture",
                    role = "assistant", content = Array.Empty<object>(), usage = new { input_tokens = 3, output_tokens = 1, cache_read_input_tokens = 2 } } }, "message_start")
                + (includeReplay
                    ? Frame(new { type = "content_block_start", index = 0, content_block = new { type = "thinking", thinking = "" } })
                        + Frame(new { type = "content_block_delta", index = 0, delta = new { type = "thinking_delta", thinking = thinking.thinking } })
                        + Frame(new { type = "content_block_delta", index = 0, delta = new { type = "signature_delta", signature = thinking.signature } })
                        + Frame(new { type = "content_block_stop", index = 0 }) : "")
                + Frame(new { type = "content_block_start", index = toolIndex, content_block = start }, "content_block_start")
                + Delta(value[..(value.Length / 2)]) + Delta(value[(value.Length / 2)..])
                + Frame(new { type = "content_block_stop", index = toolIndex }, "content_block_stop")
                + Frame(new { type = "message_delta", delta = new { stop_reason = reason }, usage = new { output_tokens = 2, cache_creation_input_tokens = 1 } }, "message_delta")
                + (terminate ? Frame(new { type = "message_stop", metadata = NativeCost() }, "message_stop") : ""), stream: true);
        }

        HttpResponseMessage Chat()
        {
            var reason = limit ? "length" : tool is null ? "stop" : "tool_calls";
            var usage = new { prompt_tokens = 6, completion_tokens = 2, total_tokens = 8, prompt_tokens_details = new { cached_tokens = 2, cache_write_tokens = 1 } };
            var googleInteractionsReplay = includeReplay ? new { model = "fixture", steps = new[] { "private-replay" } } : null;
            if (!call.Body.GetProperty("stream").GetBoolean())
            {
                object message = tool is null ? new { role = "assistant", content = text }
                    : new { role = "assistant", tool_calls = new[] { new { id, type = "function", function = new { name = tool, arguments } } },
                        googleInteractionsReplay, reasoning_content = includeReplay ? "private-thought" : null };
                return Reply(JsonSerializer.Serialize(new { id = "chatcmpl_fixture", model = "fixture",
                    choices = new[] { new { index = 0, message, finish_reason = reason } }, usage, metadata = NativeCost() }));
            }
            string Chunk(object delta, string? finish_reason = null) => Frame(new { id = "chatcmpl_fixture", model = "fixture",
                choices = new[] { new { index = 0, delta, finish_reason } } });
            var chunks = tool is null ? Chunk(new { content = text[..(text.Length / 2)] }) + Chunk(new { content = text[(text.Length / 2)..] })
                : Chunk(new { tool_calls = new[] { new { index = 0, id, type = "function", function = new { name = tool, arguments = arguments[..(arguments.Length / 2)] } } } })
                    + Chunk(new { tool_calls = new[] { new { index = 0, function = new { arguments = arguments[(arguments.Length / 2)..] } } } });
            return Reply(Chunk(new { role = "assistant" }) + (includeReplay ? Chunk(new { reasoning_content = "private-" }) : "") + chunks
                + (includeReplay ? Chunk(new { reasoning_content = "thought" }) : "")
                + Frame(new { choices = new[] { new { index = 0, delta = new { }, finish_reason = reason } }, googleInteractionsReplay })
                + Frame(new { choices = Array.Empty<object>(), usage, metadata = NativeCost() }) + (terminate ? "data: [DONE]\n\n" : ""), stream: true);
        }

        static object NativeCost() => new { gateway = new { cost = 0.004m } };
    }

    public static string Frame(object data, string? name = null) => (name is null ? "" : $"event: {name}\n") + $"data: {JsonSerializer.Serialize(data)}\n\n";
}

internal sealed record GatewayCall(Uri Endpoint, JsonElement Body, IReadOnlyDictionary<string, string> Headers);
