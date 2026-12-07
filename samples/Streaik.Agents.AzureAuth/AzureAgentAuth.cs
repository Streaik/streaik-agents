using System.Collections.Concurrent;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Identity.Web;
using Streaik.Agents.AspNetCore;
using Streaik.Agents.Blob;
using Streaik.Agents.Documentation;
using Streaik.Mcp.Hosting;
using Streaik.Telemetry.Mcp;
using Streaik.Tools;

namespace Streaik.Agents.AzureAuth;

internal static class AzureAgentAuth
{
    private const string Access = "Streaik.Agents.DelegatedAccess";
    private const string McpCors = "StreaikAgentsMcp";
    private const string ScopeClaim = "http://schemas.microsoft.com/identity/claims/scope";

    public static void AddAzureAgentAuth(this IServiceCollection services, IConfiguration configuration)
    {
        var requiredScope = configuration["AzureAd:RequiredScope"];
        var gatewayScopes = configuration.GetSection("StreaikAgents:GatewayScopes").Get<string[]>();
        if (string.IsNullOrWhiteSpace(requiredScope) || requiredScope.Any(char.IsWhiteSpace)
            || gatewayScopes is not { Length: > 0 } || gatewayScopes.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("Configure AzureAd:RequiredScope and at least one StreaikAgents:GatewayScopes value.");

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddMicrosoftIdentityWebApi(configuration.GetSection("AzureAd"))
            .EnableTokenAcquisitionToCallDownstreamApi()
            .AddInMemoryTokenCaches();
        services.AddAuthorizationBuilder().AddPolicy(Access, policy => policy.RequireAuthenticatedUser()
            .RequireAssertion(context => context.User.Claims.Any(claim => claim.Type is "scp" or ScopeClaim
                && claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(requiredScope, StringComparer.Ordinal))));
        services.AddAgentOpenApi(requiredScope);
        services.AddStreaikMcpTransport();
        services.AddStreaikMcpBrowserCors(McpCors, configuration.GetSection("Mcp:BrowserOrigins").Get<string[]>() ?? []);
        services.AddScoped<IAgentGatewayHeaders>(provider =>
            new AzureGatewayHeaders(provider.GetRequiredService<ITokenAcquisition>(), gatewayScopes));

        // Only operator-configured exact endpoints receive delegated tokens. Tools executed at the
        // gateway never invoke this authorizer, and the upstream gateway token is unrelated.
        var endpoints = configuration.GetSection("StreaikAgents:McpEndpoints").Get<AzureMcpEndpoint[]>() ?? [];
        var endpointScopes = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var entry in endpoints)
        {
            if (!Uri.TryCreate(entry.Url, UriKind.Absolute, out var endpoint) || endpoint.Scheme != "https"
                || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0
                || entry.Scopes is not { Length: > 0 } scopes || scopes.Any(string.IsNullOrWhiteSpace)
                || !endpointScopes.TryAdd(endpoint.AbsoluteUri, scopes))
                throw new InvalidOperationException("Configure distinct HTTPS MCP endpoint URLs and scopes in StreaikAgents:McpEndpoints.");
        }
        if (endpointScopes.Count == 0) return;
        services.AddHttpContextAccessor();
        services.AddScoped(provider =>
        {
            var access = PublicMcpAccess.Create(allowLoopback: false, allowRequestCredentials: false);
            var tokens = provider.GetRequiredService<ITokenAcquisition>();
            var context = provider.GetRequiredService<IHttpContextAccessor>();
            var acquired = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            return access with { AuthorizeMcp = async (label, endpoint, caller, ct) =>
            {
                if (!endpointScopes.TryGetValue(endpoint.AbsoluteUri, out var scopes)
                    || context.HttpContext?.User is not { Identity.IsAuthenticated: true } user
                    || await access.AuthorizeMcp!(label, endpoint, caller, ct) is not { } grant) return null;
                if (!acquired.TryGetValue(endpoint.AbsoluteUri, out var token))
                {
                    try
                    {
                        token = await tokens.GetAccessTokenForUserAsync(scopes, authenticationScheme: JwtBearerDefaults.AuthenticationScheme,
                            user: user, tokenAcquisitionOptions: new TokenAcquisitionOptions { CancellationToken = ct });
                    }
                    catch (MicrosoftIdentityWebChallengeUserException) { return null; }
                    if (string.IsNullOrWhiteSpace(token)) return null;
                    token = acquired.GetOrAdd(endpoint.AbsoluteUri, token);
                }
                return new McpEndpointAccess
                {
                    ToolNames = grant.ToolNames,
                    AllowResources = grant.AllowResources,
                    AllowHttp = grant.AllowHttp,
                    AllowRequestAuthorization = grant.AllowRequestAuthorization,
                    AllowAllRequestHeaders = true,
                    AllowedRequestHeaders = grant.AllowedRequestHeaders,
                    Authorization = token,
                    Headers = grant.Headers,
                    AllowUnreviewedResults = grant.AllowUnreviewedResults
                };
            } };
        });
    }

    public static void MapAzureAuthAgents(this WebApplication app)
    {
        app.UseCors();
        app.UseAuthentication();
        app.UseAuthorization();
        var agents = app.MapGroup("").RequireAuthorization(Access);
        agents.MapStreaikAgents();
        if (app.Services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(BlobAgentSource)))
            agents.MapBlobAgentManagement();
        app.MapStreaikTelemetryMcp(Access, McpCors);
        app.MapStreaikSharePointRuntimeMcp(Access, McpCors,
            app.Configuration["Mcp:DarkIcon"], app.Configuration["Mcp:LightIcon"],
            enableWorkflows: app.Configuration.GetValue<bool>("StreaikAgents:SharePointRuntime:EnableWorkflows"));
        app.MapStreaikMcpDiscovery(Access);
        app.MapAgentReference();
    }
}

internal sealed record AzureMcpEndpoint(string Url, string[] Scopes);

internal sealed class AzureGatewayHeaders(ITokenAcquisition acquisition, string[] scopes) : IAgentGatewayHeaders
{
    public async ValueTask<IReadOnlyDictionary<string, string>> GetHeadersAsync(HttpContext context, Agent agent, CancellationToken cancellationToken)
    {
        if (context.User.Identity?.IsAuthenticated != true)
            throw new AgentGatewayAuthenticationException("An Entra access token is required.");
        try
        {
            var token = await acquisition.GetAccessTokenForUserAsync(scopes, authenticationScheme: JwtBearerDefaults.AuthenticationScheme,
                user: context.User, tokenAcquisitionOptions: new TokenAcquisitionOptions { CancellationToken = cancellationToken });
            if (string.IsNullOrWhiteSpace(token))
                throw new AgentGatewayAuthenticationException("A downstream gateway token could not be acquired.", forbidden: true);
            return new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" };
        }
        catch (MicrosoftIdentityWebChallengeUserException)
        {
            throw new AgentGatewayAuthenticationException("The caller needs consent or additional authentication for the gateway.", forbidden: true);
        }
    }
}
