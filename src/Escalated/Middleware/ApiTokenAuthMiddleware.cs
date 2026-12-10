using System.Security.Cryptography;
using System.Text;
using Escalated.Data;
using Escalated.Authorization;
using Escalated.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Escalated.Middleware;

/// <summary>Whether the host put <see cref="ApiTokenAuthMiddleware"/> in its pipeline.</summary>
public sealed class ApiTokenAuthState
{
    public bool Wired { get; set; }
}

/// <summary>
/// Middleware that authenticates requests using Bearer API tokens.
/// Tokens are stored as SHA-256 hashes for security.
/// </summary>
public class ApiTokenAuthMiddleware
{
    private readonly RequestDelegate _next;

    /// <param name="next">The rest of the pipeline.</param>
    /// <param name="state">
    /// Recorded as wired, which the API tokens page reports as <c>api_enabled</c>.
    /// <c>UseMiddleware</c> passes the one <c>AddEscalated</c> registers.
    /// </param>
    public ApiTokenAuthMiddleware(RequestDelegate next, ApiTokenAuthState? state = null)
    {
        _next = next;
        if (state is not null) state.Wired = true;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // Already authenticated earlier in the pipeline (the MCP endpoint runs its own copy ahead of
        // the host's): one check, one LastUsedAt update.
        if (context.Items.ContainsKey("EscalatedApiToken"))
        {
            await _next(context);
            return;
        }

        var authHeader = context.Request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrEmpty(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = 401;
            await context.Response.WriteAsJsonAsync(new { error = "Missing or invalid Authorization header." });
            return;
        }

        var token = authHeader["Bearer ".Length..].Trim();
        var tokenHash = ComputeSha256(token);

        var db = context.RequestServices.GetRequiredService<EscalatedDbContext>();
        var apiToken = await db.ApiTokens.FirstOrDefaultAsync(t => t.TokenHash == tokenHash);

        if (apiToken == null || apiToken.IsExpired)
        {
            context.Response.StatusCode = 401;
            await context.Response.WriteAsJsonAsync(new { error = "Invalid or expired API token." });
            return;
        }

        // A token an agent made on the "Connect an AI assistant" page works only on the MCP endpoint.
        if (apiToken.Kind == Mcp.McpSettings.TokenKind && !OnMcpEndpoint(context))
        {
            context.Response.StatusCode = 403;
            await context.Response.WriteAsJsonAsync(new { message = "This token only works with the MCP endpoint." });
            return;
        }

        // Update last used
        apiToken.LastUsedAt = DateTime.UtcNow;
        db.ApiTokens.Update(apiToken);
        await db.SaveChangesAsync();

        // Store token info in HttpContext for downstream use
        context.Items["EscalatedApiToken"] = apiToken;
        context.Items["EscalatedApiTokenId"] = apiToken.Id;
        context.Items["EscalatedApiTokenableId"] = apiToken.TokenableId;

        var access = context.RequestServices.GetService<TicketAccess>();
        if (access?.IsRestricted == true)
        {
            var owner = apiToken.TokenableId?.ToString();
            var user = owner is null ? new System.Security.Claims.ClaimsPrincipal() : await access.PrincipalAsync(owner);
            if (!await access.IsAdminAsync(user) && !await access.IsAgentAsync(user))
            {
                context.Response.StatusCode = 403;
                return;
            }
            context.User = user;
            await access.ForUserAsync(user, async () => { await _next(context); return true; }, context.RequestAborted);
            return;
        }

        // A token acts as the user who owns it (ADR 2026-10-29-configurable-access-features), so the
        // admin and agent policies and, with roles and permissions on, the owner's permissions apply.
        // A request the host already authenticated keeps its own user.
        if (context.User.Identity?.IsAuthenticated != true && access is not null && apiToken.TokenableId is not null)
        {
            context.User = await access.PrincipalAsync(apiToken.TokenableId.Value.ToString());
        }

        await _next(context);
    }

    private static bool OnMcpEndpoint(HttpContext context)
    {
        var options = context.RequestServices.GetService<IOptions<EscalatedOptions>>()?.Value;
        return options is not null && Mcp.McpGuardMiddleware.IsEndpoint(context.Request, options);
    }

    public static string ComputeSha256(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
