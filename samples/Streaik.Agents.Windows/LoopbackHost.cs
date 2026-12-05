namespace Streaik.Windows.Hosting;

// Keep this policy in sync between the Gateway and Agents Windows samples; the repos build independently.
internal static class LoopbackHost
{
    private const string BrowserOrigin = "https://local.streaik.com";

    internal static void AddLoopbackHost(this WebApplicationBuilder builder, int defaultPort)
    {
        var port = builder.Configuration.GetValue("Local:Port", defaultPort);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        builder.WebHost.ConfigureKestrel(options =>
        {
            // Do not load configurable Kestrel endpoints that could bind outside loopback.
            options.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
            options.ListenLocalhost(port);
        });
        builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
            .WithOrigins(BrowserOrigin).AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("WWW-Authenticate")));
    }

    internal static void UseLoopbackHost(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            var origin = request.Headers.Origin;
            var fetchSite = request.Headers["Sec-Fetch-Site"];
            var approvedOrigin = origin.Count == 1 && origin[0] == BrowserOrigin;
            var sameOrigin = origin.Count == 1 && string.Equals(origin[0],
                $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
            // With no Origin, allow native clients and direct/same-origin browser navigation, not cross-site requests.
            var trustedWithoutOrigin = origin.Count == 0 && (fetchSite.Count == 0 || fetchSite == "same-origin"
                || (fetchSite == "none" && request.Headers["Sec-Fetch-Mode"] == "navigate" && HttpMethods.IsGet(request.Method)));
            if (!IsLoopbackHost(request.Host.Host) || !(approvedOrigin || sameOrigin || trustedWithoutOrigin))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            if (approvedOrigin && HttpMethods.IsOptions(request.Method)
                && request.Headers.ContainsKey("Access-Control-Request-Method")
                && request.Headers["Access-Control-Request-Private-Network"] == "true")
                context.Response.Headers["Access-Control-Allow-Private-Network"] = "true";

            await next(context);
        });
        app.UseCors();
    }

    private static bool IsLoopbackHost(string host) => host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host is "127.0.0.1" or "[::1]" or "::1";
}
