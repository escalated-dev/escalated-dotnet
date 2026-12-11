using System.Globalization;
using System.Text.Json;
using Escalated.Authorization;
using Escalated.Configuration;
using Escalated.Data;
using Escalated.Mcp;
using Escalated.Middleware;
using Escalated.Models;
using Escalated.Ui;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Escalated.Controllers.Ui;

/// <summary>
/// "Connect an AI assistant" (<c>Escalated/Agent/ConnectAiAssistant</c>): the agent's own MCP
/// tokens (<c>docs/mcp.md</c>). Creating one answers JSON with the plain-text token, once: only
/// its SHA-256 is stored. The tokens are API tokens of kind <c>mcp</c> with the <c>agent</c>
/// ability, named "MCP: &lt;name&gt;", and work only on the MCP endpoint. Every route answers 404
/// while MCP is off.
/// </summary>
[Route("support/agent/ai-assistants")]
[EscalatedPrefixedRoute]
[Authorize(Policy = EscalatedPolicies.Agent)]
[EscalatedPage]
public class McpConnectionController : ControllerBase
{
    public const int NameMax = 64;

    private readonly EscalatedDbContext _db;
    private readonly McpSettings _settings;
    private readonly EscalatedOptions _options;

    public McpConnectionController(EscalatedDbContext db, McpSettings settings, IOptions<EscalatedOptions> options)
    {
        _db = db;
        _settings = settings;
        _options = options.Value;
    }

    private string Prefix => "/" + _options.RoutePrefix.Trim('/');

    private string McpUrl => McpSettings.Absolute(Request, McpSettings.EndpointPath(_options));

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        if (!await _settings.EnabledAsync(ct)) return NotFound();

        var tokens = await OwnTokens()
            .OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id)
            .ToListAsync(ct);
        var tokensPath = McpSettings.ConnectPath(_options) + "/tokens";

        return UiResults.Render("Escalated/Agent/ConnectAiAssistant", new
        {
            mcp_url = McpUrl,
            tokens = tokens.Select(Present).ToList(),
            create_url = McpSettings.Absolute(Request, tokensPath),
            revoke_url_template = McpSettings.Absolute(Request, tokensPath + "/__ID__"),
            settings = new Dictionary<string, object?>
            {
                ["allow_customer_replies"] = await _settings.AllowCustomerRepliesAsync(ct),
                ["allow_ticket_updates"] = await _settings.AllowTicketUpdatesAsync(ct),
            },
        });
    }

    [HttpPost("tokens")]
    public async Task<IActionResult> Store(CancellationToken ct)
    {
        if (!await _settings.EnabledAsync(ct)) return NotFound();

        var input = await UiInput.ReadAsync(Request, ct);
        var sent = input.Json("name");
        var raw = sent is { } element ? (element.ValueKind == JsonValueKind.String ? element.GetString() : null) : input.String("name");
        var name = raw?.Trim();
        string? error = null;
        if (sent is { ValueKind: not (JsonValueKind.String or JsonValueKind.Null) }) error = "The name field must be a string.";
        else if (string.IsNullOrEmpty(name)) error = "The name field is required.";
        else if (raw!.Length > NameMax) error = $"The name field must not be greater than {NameMax} characters.";

        if (error is not null)
        {
            return UnprocessableEntity(new { message = error, errors = new Dictionary<string, string[]> { ["name"] = new[] { error } } });
        }

        // API tokens belong to a numeric user id (ApiToken.TokenableId).
        var userId = this.CurrentUserId();
        if (!int.TryParse(userId, NumberStyles.None, CultureInfo.InvariantCulture, out var owner))
        {
            const string message = "This help desk can only make tokens for users with a numeric id.";
            return UnprocessableEntity(new { message, errors = new Dictionary<string, string[]> { ["name"] = new[] { message } } });
        }

        var plain = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var now = DateTime.UtcNow;
        var token = new ApiToken
        {
            Name = McpSettings.TokenNamePrefix + name,
            TokenHash = ApiTokenAuthMiddleware.ComputeSha256(plain),
            TokenableType = "User",
            TokenableId = owner,
            Abilities = """["agent"]""",
            Kind = McpSettings.TokenKind,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _db.ApiTokens.Add(token);
        await _db.SaveChangesAsync(ct);

        Response.Headers.CacheControl = "no-store, private";
        return StatusCode(StatusCodes.Status201Created, new Dictionary<string, object?>
        {
            ["token"] = Present(token),
            ["plain_text_token"] = plain,
            ["mcp_url"] = McpUrl,
        });
    }

    /// <summary>Another user's token, or one that is not an MCP token, is a 404.</summary>
    [HttpDelete("tokens/{id:int}")]
    public async Task<IActionResult> Destroy(int id, CancellationToken ct)
    {
        if (!await _settings.EnabledAsync(ct)) return NotFound();

        var token = await OwnTokens().FirstOrDefaultAsync(t => t.Id == id, ct);
        if (token is null) return NotFound();

        _db.ApiTokens.Remove(token);
        await _db.SaveChangesAsync(ct);

        var json = !InertiaHeaders.IsInertia(Request)
            && Request.Headers.Accept.ToString().Contains("json", StringComparison.OrdinalIgnoreCase);
        return json
            ? Ok(new { message = "Token revoked." })
            : UiResults.Back(HttpContext, McpSettings.ConnectPath(_options), success: "Token revoked.");
    }

    private IQueryable<ApiToken> OwnTokens()
    {
        var owner = int.TryParse(this.CurrentUserId(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : (int?)null;
        return _db.ApiTokens.Where(t => owner != null && t.TokenableId == owner && t.TokenableType == "User"
            && t.Kind == McpSettings.TokenKind);
    }

    private static Dictionary<string, object?> Present(ApiToken token) => new()
    {
        ["id"] = token.Id,
        ["name"] = token.Name.StartsWith(McpSettings.TokenNamePrefix, StringComparison.Ordinal)
            ? token.Name[McpSettings.TokenNamePrefix.Length..]
            : token.Name,
        ["created_at"] = McpPresenter.Iso(token.CreatedAt),
        ["last_used_at"] = token.LastUsedAt is { } used ? McpPresenter.Iso(used) : null,
        ["expires_at"] = token.ExpiresAt is { } expires ? McpPresenter.Iso(expires) : null,
    };
}
