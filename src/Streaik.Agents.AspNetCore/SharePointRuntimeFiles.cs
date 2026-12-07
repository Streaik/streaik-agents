using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;

namespace Streaik.Agents.AspNetCore;

public sealed class SharePointRuntimeFiles(IHttpClientFactory clients, SharePointRuntimeFiles.SharePointRuntimeGraphToken acquireToken)
{
    public delegate ValueTask<string> SharePointRuntimeGraphToken(HttpContext context, CancellationToken ct);
    public const string ClientName = "Streaik.Agents.SharePointRuntimeFiles";
    private const int MaxBytes = 1024 * 1024;

    public static void AddServices(IServiceCollection services, SharePointRuntimeGraphToken acquireToken)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton(acquireToken);
        services.AddScoped<SharePointRuntimeFiles>();
        services.AddHttpClient(ClientName).RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
    }

    internal async Task<byte[]> ReadAsync(HttpContext context, string link, CancellationToken ct)
    {
        if (context.User.Identity?.IsAuthenticated != true) throw new McpException("The runtime requires a signed-in user.");
        if (link is not { Length: > 0 and <= 8192 } || !Uri.TryCreate(link, UriKind.Absolute, out var uri) || !SafeUri(uri) ||
            !(uri.IdnHost.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase) || uri.IdnHost is "1drv.ms" or "onedrive.live.com"))
            throw new McpException("Supply an HTTPS SharePoint or OneDrive file link.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = await acquireToken(context, deadline.Token);
        if (string.IsNullOrWhiteSpace(token)) throw new McpException("Microsoft Graph delegated access is unavailable.");
        var share = "u!" + Convert.ToBase64String(Encoding.UTF8.GetBytes(uri.AbsoluteUri)).TrimEnd('=').Replace('/', '_').Replace('+', '-');
        using var client = clients.CreateClient(ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://graph.microsoft.com/v1.0/shares/{share}/driveItem/content");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var graph = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (graph.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect))
            return await ReadContentAsync(graph, deadline.Token);

        // Only trust a download location returned by Graph. Never forward the Graph bearer or follow a second redirect.
        if (graph.Headers.Location is not { IsAbsoluteUri: true } location || !SafeUri(location) ||
            !(location.IdnHost.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase) ||
              location.IdnHost.EndsWith(".files.1drv.com", StringComparison.OrdinalIgnoreCase)))
            throw new McpException("Microsoft Graph returned an unsupported file download URL.");
        using var download = await client.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        return await ReadContentAsync(download, deadline.Token);
    }

    private static async Task<byte[]> ReadContentAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode) throw new McpException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Microsoft Graph denied access to the file.",
            HttpStatusCode.NotFound => "Agent file not found",
            _ => "Microsoft Graph could not read the file.",
        });
        if (response.Content.Headers.ContentLength > MaxBytes) throw new McpException("The agent runtime file is too large.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var contents = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) != 0)
        {
            if (contents.Length + read > MaxBytes) throw new McpException("The agent runtime file is too large.");
            contents.Write(buffer, 0, read);
        }
        return contents.ToArray();
    }

    private static bool SafeUri(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && uri.IsWellFormedOriginalString();
}
