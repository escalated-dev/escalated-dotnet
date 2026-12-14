using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Escalated.Authorization;
using Escalated.Configuration;
using Escalated.Controllers.Ui;
using Escalated.Data;
using Escalated.Mcp;
using Escalated.Middleware;
using Escalated.Models;
using Escalated.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Escalated.Controllers.Api;

[AllowAnonymous]
[Route("support/api/v1")]
[EscalatedPrefixedRoute]
public sealed class ExtensionAuthController(EscalatedDbContext db, TicketAccess access, IUserDirectory directory,
    IOptions<EscalatedOptions> options, IGuestRateLimiter limits) : ControllerBase
{
    private async Task<IActionResult?> Limit(bool exchange, CancellationToken ct)
    {
        var scope = exchange ? GuestThrottleScope.ExtensionExchange : GuestThrottleScope.ExtensionApi;
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        using var lease = await limits.AcquireAsync(scope, ip, ct);
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-RateLimit-Limit"] = exchange ? "10" : "60";
        if (limits.Remaining(scope, ip) is long remaining)
            Response.Headers["X-RateLimit-Remaining"] = remaining.ToString(CultureInfo.InvariantCulture);
        if (lease.IsAcquired) return null;
        var seconds = lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)) : 60;
        Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        Response.Headers["X-RateLimit-Remaining"] = "0";
        return StatusCode(429, new { message = "Too many requests.", retry_after = seconds });
    }

    private async Task<bool> Staff(int id)
    {
        var user = await access.PrincipalAsync(id.ToString(CultureInfo.InvariantCulture));
        return await access.IsAgentAsync(user) || await access.IsAdminAsync(user);
    }

    private async Task<ApiToken?> Current(CancellationToken ct)
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var hash = ApiTokenAuthMiddleware.ComputeSha256(header[7..].Trim());
        var token = await db.ApiTokens.SingleOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (token is null || token.Kind == McpSettings.TokenKind || token.IsExpired || token.TokenableId is not int owner) return null;
        return await Staff(owner) ? token : null;
    }

    [HttpGet("meta")]
    public async Task<IActionResult> Meta(CancellationToken ct)
    {
        Response.Headers.Vary = "Authorization";
        if (await Limit(false, ct) is { } limited) return limited;
        var path = "/" + options.Value.RoutePrefix.Trim('/') + "/agent/";
        var enabled = options.Value.Ui.Enabled;
        var features = new List<string> { "auth.revoke", "tickets.macro", "macros", "canned_responses",
            "tickets.updated_since", "tickets.open_filter", "tickets.last_customer_reply_at", "tickets.create" };
        if (enabled) features.Add("auth.exchange");
        var info = new Dictionary<string, object?>
        {
            ["api_version"] = "1.0",
            ["backend"] = "dotnet",
            ["features"] = features,
            ["connect_url"] = enabled ? McpSettings.Absolute(Request, path + "connect-extension") : null,
            ["web_url_template"] = McpSettings.Absolute(Request, path + "tickets/{reference}")
        };
        if (await Current(ct) is not null) info["backend_version"] = McpServer.Version();
        return Ok(info);
    }

    [HttpPost("auth/revoke")]
    public async Task<IActionResult> Revoke(CancellationToken ct)
    {
        if (await Limit(false, ct) is { } limited) return limited;
        if (await Current(ct) is not { } token) return Unauthorized(new { message = "Unauthenticated." });
        db.ApiTokens.Remove(token);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpPost("auth/exchange")]
    public async Task<IActionResult> Exchange([FromBody] JsonElement input, CancellationToken ct)
    {
        if (!options.Value.Ui.Enabled) return NotFound();
        if (await Limit(true, ct) is { } limited) return limited;
        string? Read(string key) => input.ValueKind == JsonValueKind.Object && input.TryGetProperty(key, out var field)
            && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        var code = Read("code");
        var verifier = Read("code_verifier");
        var uri = Read("redirect_uri");
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(verifier) || string.IsNullOrEmpty(uri))
            return UnprocessableEntity(new { message = "A code, verifier and redirect URI are required." });

        var digest = ApiTokenAuthMiddleware.ComputeSha256(code);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Claim the code and link the issued token in one transaction. A failed
        // verifier also commits the claim, so it cannot be retried.
        var query = db.ExtensionCodes.Where(c => c.Digest == digest);
        var claimed = await query.Where(c => !c.Used).ExecuteUpdateAsync(update => update.SetProperty(c => c.Used, true), ct);
        var row = await query.SingleOrDefaultAsync(ct);
        async Task<IActionResult> Invalid()
        {
            await tx.CommitAsync(ct);
            return BadRequest(new { message = "Invalid or expired code." });
        }
        if (row is null) return await Invalid();
        if (claimed != 1)
        {
            if (row.IssuedTokenId is int id)
                await db.ApiTokens.Where(t => t.Id == id && t.Kind == BrowserExtensionsController.Kind).ExecuteDeleteAsync(ct);
            return await Invalid();
        }
        if (row.ExpiresAt <= DateTime.UtcNow || uri != row.RedirectUri || !Regex.IsMatch(verifier, @"\A[A-Za-z0-9._~-]{43,128}\z"))
            return await Invalid();
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(challenge), Encoding.ASCII.GetBytes(row.Challenge))
            || !await Staff(row.UserId)) return await Invalid();

        var user = await directory.FindAsync(row.UserId.ToString(CultureInfo.InvariantCulture), ct);
        var plain = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var token = new ApiToken
        {
            TokenableId = row.UserId,
            TokenableType = "User",
            Kind = BrowserExtensionsController.Kind,
            Name = row.ClientName == "" ? "Browser extension" : "Browser extension (" + row.ClientName + ")",
            ExtensionId = row.ExtensionId,
            Abilities = """["agent"]""",
            TokenHash = ApiTokenAuthMiddleware.ComputeSha256(plain)
        };
        db.ApiTokens.Add(token);
        await db.SaveChangesAsync(ct);
        row.IssuedTokenId = token.Id;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Ok(new
        {
            token = plain,
            token_type = "Bearer",
            expires_at = token.ExpiresAt,
            user = new { id = row.UserId, name = user?.Name, email = user?.Email }
        });
    }
}
