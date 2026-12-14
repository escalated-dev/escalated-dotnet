using System.Globalization;
using Escalated.Authorization;
using Escalated.Data;
using Escalated.Mcp;
using Escalated.Middleware;
using Escalated.Models;
using Escalated.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace Escalated.Controllers.Api;

/// <summary>Use the token owner for both permission and visibility filters, even when a session cookie is present.</summary>
public sealed class StaffTokenFilter(EscalatedDbContext db, TicketAccess access, IGuestRateLimiter limits) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        var ct = http.RequestAborted;
        var header = http.Request.Headers.Authorization.ToString();
        http.Response.Headers.CacheControl = "no-store";
        ApiToken? token = null;
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var digest = ApiTokenAuthMiddleware.ComputeSha256(header[7..].Trim());
            token = await db.ApiTokens.SingleOrDefaultAsync(t => t.TokenHash == digest, ct);
        }
        if (token is null || token.IsExpired || token.Kind == McpSettings.TokenKind || token.TokenableId is not int owner)
        {
            context.Result = new UnauthorizedObjectResult(new { message = "Unauthenticated." });
            return;
        }

        var key = "staff:" + token.Id.ToString(CultureInfo.InvariantCulture);
        using var lease = await limits.AcquireAsync(GuestThrottleScope.ExtensionApi, key, ct);
        http.Response.Headers["X-RateLimit-Limit"] = "60";
        if (limits.Remaining(GuestThrottleScope.ExtensionApi, key) is long remaining)
            http.Response.Headers["X-RateLimit-Remaining"] = remaining.ToString(CultureInfo.InvariantCulture);
        if (!lease.IsAcquired)
        {
            http.Response.Headers.RetryAfter = "60";
            context.Result = new ObjectResult(new { message = "Too many requests.", retry_after = 60 }) { StatusCode = 429 };
            return;
        }
        var user = await access.PrincipalAsync(owner.ToString(CultureInfo.InvariantCulture));
        var admin = await access.IsAdminAsync(user);
        if ((!admin && !await access.IsAgentAsync(user)) || (!token.HasAbility("agent") && !token.HasAbility("admin"))
            || (HttpMethods.IsDelete(http.Request.Method) && (!admin || !token.HasAbility("admin"))))
        {
            context.Result = new ObjectResult(new { message = "This action is unauthorized." }) { StatusCode = 403 };
            return;
        }

        http.User = user;
        http.Items["EscalatedApiToken"] = token;
        token.LastUsedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await next();
    }
}
