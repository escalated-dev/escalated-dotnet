using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Escalated.Authorization;
using Escalated.Configuration;
using Escalated.Data;
using Escalated.Mcp;
using Escalated.Middleware;
using Escalated.Models;
using Escalated.Ui;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Escalated.Controllers.Ui;

[Route("support/agent")]
[EscalatedPrefixedRoute]
[EscalatedPage]
[Authorize(Policy = EscalatedPolicies.Agent)]
public sealed class BrowserExtensionsController(EscalatedDbContext db, TicketAccess access,
    IOptions<EscalatedOptions> options, IAntiforgery csrf, IOptions<AntiforgeryOptions> csrfOptions) : ControllerBase
{
    internal const string Kind = "browser_extension";
    private string AgentUrl(string path) => McpSettings.Absolute(Request, "/" + options.Value.RoutePrefix.Trim('/') + "/agent/" + path);
    private int? Owner => int.TryParse(this.CurrentUserId(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static bool Valid(string? uri) => uri is not null && Regex.IsMatch(uri, @"\Ahttps://[a-p]{32}\.chromiumapp\.org/\z");

    private void Headers()
    {
        Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'";
        Response.Headers["X-Frame-Options"] = "DENY";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.CacheControl = "no-store";
    }

    private void IssueCsrf()
    {
        var token = csrf.GetAndStoreTokens(HttpContext);
        Response.Cookies.Append("XSRF-TOKEN", token.RequestToken!, new CookieOptions
        {
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            HttpOnly = false
        });
        Headers();
    }

    private Task<bool> CheckCsrf()
    {
        var value = Request.Headers["X-XSRF-TOKEN"];
        if (value.Count != 1 || csrfOptions.Value.HeaderName is not string header) return Task.FromResult(false);
        Request.Headers[header] = value;
        return csrf.IsRequestValidAsync(HttpContext);
    }

    // Inspect the raw callback before directing a guest to the host login page.
    [AllowAnonymous]
    [HttpGet("connect-extension")]
    public async Task<IActionResult> Show(CancellationToken ct)
    {
        Headers();
        string? Query(string key) => Request.Query[key].Count == 1 ? Request.Query[key][0] : null;
        if (!Valid(Query("redirect_uri"))) return BadRequest(new { message = "Invalid redirect URI." });
        if (User.Identity?.IsAuthenticated != true)
            return Redirect(QueryHelpers.AddQueryString("/login", "return_to", Request.PathBase + Request.Path + Request.QueryString));
        if (!await access.IsAgentAsync(User)) return StatusCode(403);
        IssueCsrf();
        return await Consent(Query, null, ct);
    }

    [HttpPost("connect-extension/approve")]
    public Task<IActionResult> Approve(CancellationToken ct) => Submit(true, ct);

    [HttpPost("connect-extension/deny")]
    public Task<IActionResult> Deny(CancellationToken ct) => Submit(false, ct);

    private async Task<IActionResult> Submit(bool approve, CancellationToken ct)
    {
        Headers();
        var input = await UiInput.ReadAsync(Request, ct);
        string? Field(string key) => input.Json(key) is { } json
            ? json.ValueKind == JsonValueKind.String ? json.GetString() : null
            : input.String(key);
        if (!Valid(Field("redirect_uri"))) return BadRequest(new { message = "Invalid redirect URI." });
        if (!await CheckCsrf()) return StatusCode(403);
        return await Consent(Field, approve, ct);
    }

    private async Task<IActionResult> Consent(Func<string, string?> field, bool? approve, CancellationToken ct)
    {
        var uri = field("redirect_uri")!;
        var extensionId = uri.Substring(8, 32);
        var state = field("state");
        var challenge = field("code_challenge");
        var name = string.Concat((field("client_name") ?? "").EnumerateRunes().Take(64));
        IActionResult Finish(string key, string value)
        {
            var target = QueryHelpers.AddQueryString(uri, key, value);
            if (!string.IsNullOrEmpty(state)) target = QueryHelpers.AddQueryString(target, "state", state);
            if (!InertiaHeaders.IsInertia(Request)) return Redirect(target);
            Response.Headers["X-Inertia-Location"] = target;
            return Conflict();
        }
        if (string.IsNullOrEmpty(state) || challenge is null || !Regex.IsMatch(challenge, @"\A[A-Za-z0-9_-]{43}\z") ||
            field("code_challenge_method") != "S256") return Finish("error", "invalid_request");
        if (approve is null)
            return UiResults.Render("Escalated/Agent/ConnectExtension", new
            {
                client_name = name,
                extension_id = extensionId,
                origin_host = new Uri(uri).Host,
                approve_url = AgentUrl("connect-extension/approve"),
                deny_url = AgentUrl("connect-extension/deny"),
                @params = new { redirect_uri = uri, state, code_challenge = challenge, code_challenge_method = "S256", client_name = name }
            });
        if (approve == false) return Finish("error", "access_denied");
        if (Owner is not int owner) return UnprocessableEntity(new { message = "An API token requires a numeric user id." });

        var code = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var cutoff = DateTime.UtcNow.AddMinutes(-1);
        await db.ExtensionCodes.Where(c => c.ExpiresAt < cutoff).ExecuteDeleteAsync(ct);
        db.ExtensionCodes.Add(new ExtensionCode
        {
            Digest = ApiTokenAuthMiddleware.ComputeSha256(code),
            Challenge = challenge,
            RedirectUri = uri,
            ExtensionId = extensionId,
            ClientName = name,
            UserId = owner,
            ExpiresAt = DateTime.UtcNow.AddSeconds(60)
        });
        await db.SaveChangesAsync(ct);
        return Finish("code", code);
    }

    private IQueryable<ApiToken> Connections()
    {
        var owner = Owner;
        return db.ApiTokens.Where(t => owner != null && t.TokenableType == "User" && t.TokenableId == owner && t.Kind == Kind);
    }

    [HttpGet("browser-extensions")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        IssueCsrf();
        return UiResults.Render("Escalated/Agent/BrowserExtensions", new
        {
            revoke_url_template = AgentUrl("browser-extensions/__ID__"),
            tokens = await Connections().OrderByDescending(t => t.Id).Select(t => new
            {
                id = t.Id,
                name = t.Name,
                extension_id = t.ExtensionId,
                created_at = t.CreatedAt,
                last_used_at = t.LastUsedAt,
                expires_at = t.ExpiresAt
            }).ToListAsync(ct)
        });
    }

    [HttpDelete("browser-extensions/{id:int}")]
    public async Task<IActionResult> Destroy(int id, CancellationToken ct)
    {
        Headers();
        if (!await CheckCsrf()) return StatusCode(403);
        if (await Connections().Where(t => t.Id == id).ExecuteDeleteAsync(ct) == 0) return NotFound();
        Response.Headers.Location = AgentUrl("browser-extensions");
        return StatusCode(303);
    }
}
