using Erda.Core.Configuration;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;

namespace Erda.Server.Mcp;

/// <summary>
/// The remote MCP endpoint at <c>/mcp</c> — Erda as a connector in Claude ("send this to Erda"). Streamable
/// HTTP in stateless mode (each POST is self-contained; no session to pin), serving the two tools in
/// <see cref="ErdaMcpTools"/>, behind <see cref="CloudflareAccessAuth"/>. Only mapped when
/// <c>Mcp:Enabled</c>; the services are registered regardless — they are inert until mapped, and the JWT
/// options read <see cref="McpOptions"/> lazily, so a disabled feature needs no settings.
/// </summary>
public static class McpEndpoint
{
    public const string Path = "/mcp";

    /// <summary>Register the MCP server, its tools, and the Cloudflare Access scheme + policy. Call before
    /// <c>builder.Build()</c>, after the panel's cookie auth (whose default scheme this leaves alone).</summary>
    public static IServiceCollection AddMcpEndpoint(this IServiceCollection services)
    {
        services.AddCloudflareAccessAuth();

        services.AddMcpServer(options =>
            {
                options.ServerInfo = new() { Name = "erda", Title = "Erda", Version = "1.0.0" };
                options.ServerInstructions =
                    "Erda is the owner's personal assistant (Obsidian vault, reminders, calendar, WhatsApp). " +
                    "Use send_to_inbox to save content verbatim as a new note in the vault inbox, and ask_erda " +
                    "to have Erda carry out a request with its own tools. Neither tool reads data back from " +
                    "Erda beyond Erda's reply.";
            })
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools<ErdaMcpTools>();

        return services;
    }

    /// <summary>
    /// Map <c>/mcp</c> when <c>Mcp:Enabled</c>, every route behind <see cref="CloudflareAccessAuth.Policy"/>.
    /// Explicit routes outrank the SPA's <c>MapFallbackToFile</c>, so <c>/mcp</c> is never served
    /// <c>index.html</c> while enabled; when disabled nothing is mapped and the path is the SPA's again.
    /// </summary>
    public static void MapMcpEndpoint(this WebApplication app)
    {
        var mcp = app.Services.GetRequiredService<IOptions<McpOptions>>().Value;
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Mcp");

        if (!mcp.Enabled)
        {
            log.LogInformation("MCP endpoint disabled (Mcp:Enabled=false); {Path} not mapped.", Path);
            return;
        }

        log.LogInformation("MCP endpoint enabled; mapping {Path} behind Cloudflare Access (team={Team}).",
            Path, mcp.NormalizedTeamDomain);

        app.MapMcp(Path).RequireAuthorization(CloudflareAccessAuth.Policy);

        // Stateless mode maps only POST. A GET (a client probing for an SSE stream) or DELETE would
        // otherwise fall through to the SPA fallback and get index.html with a 200; answer 405 as the
        // transport spec expects — behind the same policy, so an unauthenticated probe still sees a 401.
        app.MapMethods(Path, [HttpMethods.Get, HttpMethods.Delete], (HttpContext context) =>
            {
                context.Response.Headers.Allow = HttpMethods.Post;
                return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
            })
            .RequireAuthorization(CloudflareAccessAuth.Policy);
    }
}
