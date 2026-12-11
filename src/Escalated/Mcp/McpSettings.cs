using Escalated.Authorization;
using Escalated.Configuration;
using Escalated.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Escalated.Mcp;

/// <summary>
/// The MCP server's admin settings (Admin &gt; Settings &gt; MCP server), read from the settings
/// table with <see cref="McpOptions"/> as the fallback until an admin saves them.
/// </summary>
public sealed class McpSettings
{
    public const string EnabledKey = "mcp_enabled";
    public const string AllowCustomerRepliesKey = "mcp_allow_customer_replies";
    public const string AllowTicketUpdatesKey = "mcp_allow_ticket_updates";

    /// <summary>The <see cref="Models.ApiToken.Kind"/> of tokens made on the connect page.</summary>
    public const string TokenKind = "mcp";

    /// <summary>Prefix of the names of those tokens.</summary>
    public const string TokenNamePrefix = "MCP: ";

    private readonly SettingsService _settings;
    private readonly EscalatedOptions _options;

    public McpSettings(SettingsService settings, IOptions<EscalatedOptions> options)
    {
        _settings = settings;
        _options = options.Value;
    }

    public Task<bool> EnabledAsync(CancellationToken ct = default) => BoolAsync(EnabledKey, _options.Mcp.Enabled, ct);

    public Task<bool> AllowCustomerRepliesAsync(CancellationToken ct = default) =>
        BoolAsync(AllowCustomerRepliesKey, _options.Mcp.AllowCustomerReplies, ct);

    public Task<bool> AllowTicketUpdatesAsync(CancellationToken ct = default) =>
        BoolAsync(AllowTicketUpdatesKey, _options.Mcp.AllowTicketUpdates, ct);

    /// <summary>The three settings, as Admin &gt; Settings &gt; MCP server shows them.</summary>
    public async Task<Dictionary<string, object?>> AllAsync(CancellationToken ct = default) => new()
    {
        [EnabledKey] = await EnabledAsync(ct),
        [AllowCustomerRepliesKey] = await AllowCustomerRepliesAsync(ct),
        [AllowTicketUpdatesKey] = await AllowTicketUpdatesAsync(ct),
    };

    /// <summary>The endpoint path: <c>/{prefix}/api/v1/mcp</c>.</summary>
    public static string EndpointPath(EscalatedOptions options) => "/" + options.RoutePrefix.Trim('/') + "/api/v1/mcp";

    /// <summary>The agent's connect page path: <c>/{prefix}/agent/ai-assistants</c>.</summary>
    public static string ConnectPath(EscalatedOptions options) => "/" + options.RoutePrefix.Trim('/') + "/agent/ai-assistants";

    /// <summary>An absolute URL on this app for <paramref name="path"/>, as an MCP client needs it.</summary>
    public static string Absolute(HttpRequest request, string path) =>
        $"{request.Scheme}://{request.Host}{request.PathBase}{path}";

    private async Task<bool> BoolAsync(string key, bool fallback, CancellationToken ct)
    {
        string? value;
        try
        {
            value = await _settings.GetAsync(key, null, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The settings table may not exist yet.
            return fallback;
        }

        return string.IsNullOrEmpty(value) ? fallback : AccessFeatures.Truthy(value);
    }
}
