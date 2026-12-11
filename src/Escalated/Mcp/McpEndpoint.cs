using System.Security.Claims;
using Escalated.Authorization;
using Escalated.Configuration;
using Escalated.Middleware;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Escalated.Mcp;

/// <summary>
/// The MCP endpoint's own pipeline, ahead of the host's (a startup filter), so it works whether or
/// not the host wired <see cref="ApiTokenAuthMiddleware"/> for the staff API:
/// <list type="number">
/// <item><see cref="McpGuardMiddleware"/>: 404 while MCP is off, 403 for a browser origin that is
/// not allowed, and <c>WWW-Authenticate: Bearer</c> on a 401.</item>
/// <item><see cref="ApiTokenAuthMiddleware"/>: the Bearer token.</item>
/// <item><see cref="CheckPermissionMiddleware"/>: the token's <c>agent</c> ability.</item>
/// <item><see cref="McpOwnerMiddleware"/>: the token's owner is still an agent or admin.</item>
/// <item><see cref="EscalatedRateLimitMiddleware"/>: <see cref="McpOptions.RequestsPerMinute"/> per token.</item>
/// </list>
/// A host that also runs the token and rate limit middleware for this path does not count a
/// request twice: both skip a request already handled.
/// </summary>
internal sealed class McpStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        var options = app.ApplicationServices.GetRequiredService<IOptions<EscalatedOptions>>().Value;
        app.UseWhen(context => McpGuardMiddleware.IsEndpoint(context.Request, options), branch =>
        {
            branch.UseMiddleware<McpGuardMiddleware>();
            // Built by hand so the API tokens page does not report the staff API as wired.
            branch.Use(nextMiddleware => new ApiTokenAuthMiddleware(nextMiddleware).InvokeAsync);
            branch.UseMiddleware<CheckPermissionMiddleware>("agent");
            branch.UseMiddleware<McpOwnerMiddleware>();
            branch.UseMiddleware<EscalatedRateLimitMiddleware>(Math.Max(1, options.Mcp.RequestsPerMinute), 60);
        });

        next(app);
    };
}

/// <summary>
/// Runs before the token check on the MCP endpoint: 404 while the admin has not turned the MCP
/// server on, 403 for a browser <c>Origin</c> that is neither this app's nor listed in
/// <see cref="McpOptions.AllowedOrigins"/> (the transport's DNS rebinding rule; desktop and
/// command-line clients send no <c>Origin</c>), and <c>WWW-Authenticate: Bearer</c> on a 401.
/// </summary>
public sealed class McpGuardMiddleware
{
    private readonly RequestDelegate _next;

    public McpGuardMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public static bool IsEndpoint(HttpRequest request, EscalatedOptions options)
    {
        var path = request.Path.Value?.TrimEnd('/') ?? string.Empty;
        return path.Equals(McpSettings.EndpointPath(options), StringComparison.OrdinalIgnoreCase);
    }

    public async Task InvokeAsync(HttpContext context, McpSettings settings, IOptions<EscalatedOptions> options)
    {
        if (!await settings.EnabledAsync(context.RequestAborted))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(new { message = "Not Found" });
            return;
        }

        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && !OriginAllowed(origin, context.Request, options.Value.Mcp.AllowedOrigins))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { message = "This origin may not use the MCP endpoint." });
            return;
        }

        context.Response.OnStarting(() =>
        {
            if (context.Response.StatusCode == StatusCodes.Status401Unauthorized
                && !context.Response.Headers.ContainsKey("WWW-Authenticate"))
            {
                context.Response.Headers.WWWAuthenticate = "Bearer realm=\"escalated\"";
            }

            return Task.CompletedTask;
        });

        await _next(context);
    }

    private static bool OriginAllowed(string origin, HttpRequest request, IEnumerable<string> allowed)
    {
        var wanted = origin.TrimEnd('/').ToLowerInvariant();
        var candidates = new List<string> { $"{request.Scheme}://{request.Host}" };
        candidates.AddRange(allowed);
        foreach (var candidate in candidates)
        {
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            {
                continue;
            }

            var normalised = uri.IsDefaultPort
                ? $"{uri.Scheme}://{uri.Host}"
                : $"{uri.Scheme}://{uri.Host}:{uri.Port}";
            if (normalised.Equals(wanted, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// After the token check: the token's owner must still be an agent or admin. Records who the
/// request acts as for <see cref="Controllers.Api.McpController"/>.
/// </summary>
public sealed class McpOwnerMiddleware
{
    /// <summary>The <see cref="HttpContext.Items"/> key holding the owner's principal.</summary>
    public const string UserKey = "EscalatedMcpUser";

    /// <summary>The <see cref="HttpContext.Items"/> key holding the owner's host user id.</summary>
    public const string UserIdKey = "EscalatedMcpUserId";

    private readonly RequestDelegate _next;

    public McpOwnerMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, TicketAccess access)
    {
        var owner = context.Items["EscalatedApiTokenableId"]?.ToString();
        ClaimsPrincipal? user = owner is null ? null : await access.PrincipalAsync(owner);
        if (owner is null || user is null || !(await access.IsAgentAsync(user) || await access.IsAdminAsync(user)))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { message = "This token's owner is not a support agent." });
            return;
        }

        context.Items[UserKey] = user;
        context.Items[UserIdKey] = owner;
        context.User = user;
        await _next(context);
    }
}
