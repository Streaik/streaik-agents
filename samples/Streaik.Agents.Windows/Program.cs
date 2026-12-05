using Streaik.Agents;
using Streaik.Agents.AspNetCore;
using Streaik.Agents.Documentation;
using Streaik.Agents.HeaderAuth;
using Streaik.Agents.Json;
using Streaik.Windows.Hosting;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.AddLoopbackHost(defaultPort: 5001);

builder.Configuration["StreaikAgents:GatewayEndpoint"] ??= "http://localhost:5000";
builder.Services.AddStreaikAgents(builder.Configuration.GetSection("StreaikAgents"));
builder.Services.AddSingleton<IAgentSource, JsonAgentSource>();
builder.Services.AddScoped<IAgentGatewayHeaders, HeaderGatewayHeaders>();
AgentOpenApi.AddAgentOpenApi(builder.Services);

var app = builder.Build();
app.UseLoopbackHost();
app.MapGet("/healthz", () => Results.Ok()).ExcludeFromDescription();
app.MapStreaikAgents();
AgentOpenApi.MapAgentReference(app);
await app.RunAsync();
