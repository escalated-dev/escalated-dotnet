using Escalated.Authorization;
using Escalated.Configuration;
using Escalated.Mcp;
using Escalated.Services;
using Escalated.Ui;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Escalated.Controllers.Ui;

/// <summary>
/// Admin &gt; Settings &gt; MCP server (<c>Escalated/Admin/Settings/Mcp</c>): whether agents may
/// connect AI assistants, and what those may do. The values live in the settings table, with
/// <see cref="McpOptions"/> as the fallback until an admin saves them.
/// </summary>
[Route("support/admin/settings/mcp")]
[EscalatedPrefixedRoute]
[Authorize(Policy = EscalatedPolicies.Admin)]
[EscalatedPage]
public class McpSettingsPageController : ControllerBase
{
    private static readonly string[] Keys =
    {
        McpSettings.EnabledKey, McpSettings.AllowCustomerRepliesKey, McpSettings.AllowTicketUpdatesKey,
    };

    private readonly McpSettings _mcp;
    private readonly SettingsService _settings;
    private readonly EscalatedOptions _options;

    public McpSettingsPageController(McpSettings mcp, SettingsService settings, IOptions<EscalatedOptions> options)
    {
        _mcp = mcp;
        _settings = settings;
        _options = options.Value;
    }

    private string PagePath => EscalatedEmbed.AdminBase(_options) + "/settings/mcp";

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct) =>
        UiResults.Render("Escalated/Admin/Settings/Mcp", new
        {
            settings = await _mcp.AllAsync(ct),
            mcp_url = McpSettings.Absolute(Request, McpSettings.EndpointPath(_options)),
            connect_url = McpSettings.Absolute(Request, McpSettings.ConnectPath(_options)),
            update_url = McpSettings.Absolute(Request, PagePath),
        });

    [HttpPost("")]
    public async Task<IActionResult> Update(CancellationToken ct)
    {
        var input = await UiInput.ReadAsync(Request, ct);
        var errors = new Dictionary<string, string>();
        var values = new Dictionary<string, string>();
        foreach (var key in Keys)
        {
            var raw = input.String(key)?.ToLowerInvariant();
            var label = key.Replace('_', ' ');
            if (raw is null) errors[key] = $"The {label} field is required.";
            else if (raw is not ("1" or "0" or "true" or "false")) errors[key] = $"The {label} field must be true or false.";
            else values[key] = raw is "1" or "true" ? "1" : "0";
        }

        if (errors.Count > 0) return UiResults.Back(HttpContext, PagePath, errors: errors);

        foreach (var (key, value) in values)
        {
            await _settings.SetAsync(key, value, ct);
        }

        return UiResults.Back(HttpContext, PagePath, success: "MCP settings updated.");
    }
}
