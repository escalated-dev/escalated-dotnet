using System.Net;
using System.Text.Json;
using Escalated.Configuration;
using Escalated.Services;
using Escalated.Services.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Escalated.Tests.Hosting.InertiaTestSupport;

namespace Escalated.Tests.Hosting;

/// <summary>
/// The agent reply, reopen and quoted-history options on the admin Settings page:
/// stored in the settings table, with <c>Escalated:Email</c> as the fallback. As
/// escalated-laravel's AgentReplySettingsTest.
/// </summary>
public class AgentReplySettingsTests
{
    private const string Admin = "admin-1";

    private static readonly string[] AgentReplyKeys =
    {
        "agent_replies_enabled", "agent_replies_require_authentication", "agent_replies_allowed_domains",
        "agent_replies_notify_on_rejection", "agent_replies_trusted_authserv_ids",
    };

    private static readonly string[] ReplyHandlingKeys = { "reopen_on_requester_reply", "reopen_on_agent_reply", "strip_quoted_requester_replies" };

    private static async Task<(EscalatedTestHost Host, HttpClient Client)> StartAsync(Action<EscalatedOptions>? configure = null)
    {
        var host = await EscalatedTestHost.StartAsync(o =>
        {
            o.Ui.Enabled = true;
            o.Email.InboundSecret = "test-secret";
            configure?.Invoke(o);
        });
        await host.GrantRoleAsync(Admin, "escalated-admin");
        return (host, host.ClientFor(Admin));
    }

    private static List<string> Supported(JsonElement props) =>
        props.GetProperty("supported_settings").EnumerateArray().Select(s => s.GetString()!).ToList();

    [Fact]
    public async Task ShowsTheOptionsWithConfigValuesUntilAnAdminSavesThem()
    {
        var (host, client) = await StartAsync(o =>
        {
            o.Email.AgentReplies.Enabled = true;
            o.Email.AgentReplies.AllowedDomains = new List<string> { "Example.com", "corp.example.net" };
            o.Email.AgentReplies.TrustedAuthservIds = new List<string> { "mx.example.com" };
            o.Email.ReopenOnReply.Requester = "resolved_only";
        });
        await using var hostScope = host;

        var page = await PageAsync(client, "/support/admin/settings");
        AssertPage(page, "Escalated/Admin/Settings");
        var props = page.GetProperty("props");
        var settings = props.GetProperty("settings");

        Assert.True(settings.GetProperty("agent_replies_enabled").GetBoolean());
        Assert.True(settings.GetProperty("agent_replies_require_authentication").GetBoolean());
        Assert.Equal("example.com, corp.example.net", settings.GetProperty("agent_replies_allowed_domains").GetString());
        Assert.True(settings.GetProperty("agent_replies_notify_on_rejection").GetBoolean());
        Assert.Equal("mx.example.com", settings.GetProperty("agent_replies_trusted_authserv_ids").GetString());
        Assert.Equal("resolved_only", settings.GetProperty("reopen_on_requester_reply").GetString());
        Assert.Equal("never", settings.GetProperty("reopen_on_agent_reply").GetString());
        Assert.False(settings.GetProperty("strip_quoted_requester_replies").GetBoolean());
        Assert.Equal(JsonValueKind.Null, props.GetProperty("agent_replies_notice").ValueKind);
        Assert.All(AgentReplyKeys.Concat(ReplyHandlingKeys), key => Assert.Contains(key, Supported(props)));
    }

    [Fact]
    public async Task SavesTheOptionsAndTheSavedValuesWinOverConfig()
    {
        var (host, client) = await StartAsync(o => o.Email.AgentReplies.Enabled = false);
        await using var hostScope = host;

        var response = await client.SendAsync(Visit(HttpMethod.Post, "/support/admin/settings", new
        {
            agent_replies_enabled = true,
            agent_replies_require_authentication = false,
            agent_replies_allowed_domains = " Example.com;\ncorp.example.net ",
            agent_replies_notify_on_rejection = false,
            agent_replies_trusted_authserv_ids = "MX.Example.com,  mx2.example.com",
            reopen_on_requester_reply = "never",
            reopen_on_agent_reply = "resolved_only",
            strip_quoted_requester_replies = true,
        }));
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        var page = await PageAsync(client, "/support/admin/settings", FlashCookie(response));
        Assert.False(page.GetProperty("props").TryGetProperty("errors", out var errors) && errors.EnumerateObject().Any(), page.ToString());

        var stored = await host.QueryAsync(db => db.Settings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value));
        Assert.Equal("example.com, corp.example.net", stored["agent_replies_allowed_domains"]);
        Assert.Equal("mx.example.com, mx2.example.com", stored["agent_replies_trusted_authserv_ids"]);

        using var scope = host.Services.CreateScope();
        var replies = scope.ServiceProvider.GetRequiredService<InboundEmailSettings>();
        Assert.True(await replies.AgentRepliesEnabledAsync());
        Assert.False(await replies.AgentRepliesRequireAuthenticationAsync());
        Assert.False(await replies.AgentRepliesNotifyOnRejectionAsync());
        Assert.Equal(new[] { "example.com", "corp.example.net" }, await replies.AgentRepliesAllowedDomainsAsync());
        Assert.Equal(new[] { "mx.example.com", "mx2.example.com" }, await replies.TrustedAuthservIdsAsync());
        Assert.Equal("never", await replies.ReopenOnReplyAsync(InboundEmailSettings.RequesterReply));
        Assert.Equal("resolved_only", await replies.ReopenOnReplyAsync(InboundEmailSettings.AgentReply));
        Assert.True(await replies.StripQuotedRequesterRepliesAsync());
    }

    [Fact]
    public async Task RefusesAnUnknownReopenValueOrAMalformedDomain()
    {
        var (host, client) = await StartAsync();
        await using var hostScope = host;

        var response = await client.SendAsync(Visit(HttpMethod.Post, "/support/admin/settings", new
        {
            reopen_on_agent_reply = "sometimes",
            agent_replies_allowed_domains = "example.com, not a domain",
            agent_replies_trusted_authserv_ids = "mx.example.com, mx/evil",
        }));
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);

        var page = await PageAsync(client, "/support/admin/settings", FlashCookie(response));
        Keys(page.GetProperty("props").GetProperty("errors"),
            "reopen_on_agent_reply", "agent_replies_allowed_domains", "agent_replies_trusted_authserv_ids");
        Assert.Null(await host.QueryAsync(db => new SettingsService(db).GetAsync("reopen_on_agent_reply")));
    }

    [Fact]
    public async Task HidesTheAgentReplySwitchesAndExplainsWhyWhenNoInboundSecretIsSet()
    {
        var (host, client) = await StartAsync(o => o.Email.InboundSecret = string.Empty);
        await using var hostScope = host;

        var props = (await PageAsync(client, "/support/admin/settings")).GetProperty("props");

        Assert.Contains("Escalated:Email:InboundSecret", props.GetProperty("agent_replies_notice").GetString());
        Assert.All(AgentReplyKeys, key => Assert.DoesNotContain(key, Supported(props)));
        Assert.All(AgentReplyKeys, key => Assert.False(props.GetProperty("settings").TryGetProperty(key, out _), key));
        Assert.All(ReplyHandlingKeys, key => Assert.Contains(key, Supported(props)));

        // Posting them anyway stores nothing.
        await client.SendAsync(Visit(HttpMethod.Post, "/support/admin/settings", new { agent_replies_enabled = true }));
        Assert.Null(await host.QueryAsync(db => new SettingsService(db).GetAsync("agent_replies_enabled")));
    }
}
