using Streaik.Agents.Documentation;

namespace Streaik.Agents.HeaderAuth;

internal static class AgentReference
{
    public static void AddAgentOpenApi(this IServiceCollection services) => AgentOpenApi.AddAgentOpenApi(services);
    public static void MapAgentReference(this WebApplication app) => AgentOpenApi.MapAgentReference(app);
}
