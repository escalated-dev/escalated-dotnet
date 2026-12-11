using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Escalated.Middleware;
using Escalated.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Escalated.Tests.Hosting.InertiaTestSupport;
using static Escalated.Tests.Mcp.McpTestHost;

namespace Escalated.Tests.Mcp;

/// <summary>
/// The agent's "Connect an AI assistant" page and its token endpoints, and Admin &gt; Settings &gt;
/// MCP server (docs/mcp.md), escalated-laravel's <c>McpConnectPageTest</c>.
/// </summary>
public class McpConnectPageTests
{
    private const string PageUrl = "/support/agent/ai-assistants";
    private const string TokensUrl = "/support/agent/ai-assistants/tokens";
    private const string SettingsUrl = "/support/admin/settings/mcp";

    private static async Task<JsonElement> SharedAsync(McpTestHost mcp, string userId, string url = "/support/agent/tickets") =>
        (await PageAsync(mcp.Host.ClientFor(userId), url)).GetProperty("props").GetProperty("escalated");

    private static Task<int> TokenIdAsync(McpTestHost mcp, string name) =>
        mcp.Host.QueryAsync(db => db.ApiTokens.Where(t => t.Name == name).Select(t => t.Id).SingleAsync());

    private static Task<string> NamedTokenAsync(McpTestHost mcp, string userId, string name, string? kind = "mcp") =>
        TokenAsync(mcp.Host, userId, kind, name: name);

    private static HttpRequestMessage Json(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.ParseAdd("application/json");
        if (body is not null) request.Content = JsonContent.Create(body);
        return request;
    }

    // --- Off (the default) -----------------------------------------------------------------

    [Fact]
    public async Task Answers404OnEveryAgentRoute_WhileMcpIsOff()
    {
        await using var mcp = await StartAsync(enabled: false);
        var client = mcp.Host.ClientFor(Agent);
        var id = await mcp.Host.QueryAsync(db => db.ApiTokens.Select(t => t.Id).SingleAsync());

        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Visit(HttpMethod.Get, PageUrl))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Json(HttpMethod.Post, TokensUrl, new { name = "Laptop" }))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Json(HttpMethod.Delete, $"{TokensUrl}/{id}"))).StatusCode);
        Assert.Equal(1, await mcp.Host.QueryAsync(db => db.ApiTokens.CountAsync(t => t.Kind == "mcp")));
    }

    [Fact]
    public async Task SharesNoConnectPageLink_WhileMcpIsOff()
    {
        await using var mcp = await StartAsync(enabled: false);

        Assert.False((await SharedAsync(mcp, Agent)).TryGetProperty("mcp_connect_url", out _));
    }

    // --- On ------------------------------------------------------------------------------

    [Fact]
    public async Task SharesTheConnectPageLink_WithAgentsOnly_WhileMcpIsOn()
    {
        await using var mcp = await StartAsync();

        Assert.Equal("http://localhost" + PageUrl, (await SharedAsync(mcp, Agent)).GetProperty("mcp_connect_url").GetString());
        Assert.False((await SharedAsync(mcp, Customer, "/support")).TryGetProperty("mcp_connect_url", out _));
    }

    [Fact]
    public async Task RendersTheConnectPage_WithTheEndpoint_TheAgentsMcpTokens_AndWhatAssistantsMayDo()
    {
        await using var mcp = await StartAsync();
        await mcp.Host.SeedAsync(async db =>
        {
            // StartAsync's token: rename it so the page lists one with a known name.
            var seeded = await db.ApiTokens.SingleAsync();
            seeded.Name = "MCP: Laptop";
            await db.SaveChangesAsync();
        });
        await NamedTokenAsync(mcp, Agent, "Admin-made", kind: null);
        await NamedTokenAsync(mcp, Agent, "Browser extension", kind: "browser_extension");
        await NamedTokenAsync(mcp, OtherAgent, "MCP: Theirs");
        var mine = await TokenIdAsync(mcp, "MCP: Laptop");

        var page = await PageAsync(mcp.Host.ClientFor(Agent), PageUrl);

        AssertPage(page, "Escalated/Agent/ConnectAiAssistant");
        var props = page.GetProperty("props");
        Assert.Equal("http://localhost/support/api/v1/mcp", props.GetProperty("mcp_url").GetString());
        Assert.Equal("http://localhost" + TokensUrl, props.GetProperty("create_url").GetString());
        Assert.Equal("http://localhost" + TokensUrl + "/__ID__", props.GetProperty("revoke_url_template").GetString());
        Assert.False(props.GetProperty("settings").GetProperty("allow_customer_replies").GetBoolean());
        Assert.True(props.GetProperty("settings").GetProperty("allow_ticket_updates").GetBoolean());
        var token = Assert.Single(props.GetProperty("tokens").EnumerateArray());
        Assert.Equal(mine, token.GetProperty("id").GetInt32());
        Assert.Equal("Laptop", token.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, token.GetProperty("last_used_at").ValueKind);
        Assert.False(token.TryGetProperty("token", out _));
        Assert.False(token.TryGetProperty("token_hash", out _));
    }

    [Fact]
    public async Task CreatesATokenOnce_AnAgentMcpToken_ShownInTheAnswerAndNeverAgain()
    {
        await using var mcp = await StartAsync();
        var client = mcp.Host.ClientFor(Agent);

        var response = await client.SendAsync(Json(HttpMethod.Post, TokensUrl, new { name = "  Claude Code on my laptop " }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Claude Code on my laptop", body.GetProperty("token").GetProperty("name").GetString());
        Assert.Equal("http://localhost/support/api/v1/mcp", body.GetProperty("mcp_url").GetString());
        var plain = body.GetProperty("plain_text_token").GetString()!;
        Assert.Matches("^[0-9a-f]{64}$", plain);
        var id = body.GetProperty("token").GetProperty("id").GetInt32();
        var stored = await mcp.Host.QueryAsync(db => db.ApiTokens.AsNoTracking().SingleAsync(t => t.Id == id));
        Assert.Equal("MCP: Claude Code on my laptop", stored.Name);
        Assert.Equal("mcp", stored.Kind);
        Assert.Equal("""["agent"]""", stored.Abilities);
        Assert.Null(stored.ExpiresAt);
        Assert.Equal(ApiTokenAuthMiddleware.ComputeSha256(plain), stored.TokenHash);
        Assert.Equal(7, stored.TokenableId);

        // It works on the MCP endpoint as this agent.
        Assert.Equal(HttpStatusCode.OK, (await mcp.RpcAsync(plain, "ping")).StatusCode);

        // The page lists it without the secret.
        var page = await PageAsync(client, PageUrl);
        Assert.DoesNotContain(plain, page.GetRawText());
        Assert.DoesNotContain(stored.TokenHash, page.GetRawText());
    }

    [Theory]
    [InlineData("""{"name":""}""")]
    [InlineData("""{"name":"   "}""")]
    [InlineData("""{"name":["xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx"]}""")]
    [InlineData("""{"name":"xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx"}""")]
    [InlineData("""{"name":null}""")]
    [InlineData("{}")]
    public async Task NeedsANameForANewToken(string body)
    {
        await using var mcp = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, TokensUrl)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");

        var response = await mcp.Host.ClientFor(Agent).SendAsync(request);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(1, await mcp.Host.QueryAsync(db => db.ApiTokens.CountAsync()));
    }

    [Fact]
    public async Task RevokesTheAgentsOwnMcpToken_AndNoOther()
    {
        await using var mcp = await StartAsync();
        await NamedTokenAsync(mcp, OtherAgent, "MCP: Theirs");
        await NamedTokenAsync(mcp, Agent, "Admin-made", kind: null);
        var mine = await TokenIdAsync(mcp, "MCP: Test");
        var theirs = await TokenIdAsync(mcp, "MCP: Theirs");
        var notMcp = await TokenIdAsync(mcp, "Admin-made");
        var client = mcp.Host.ClientFor(Agent);

        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Json(HttpMethod.Delete, $"{TokensUrl}/{theirs}"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Json(HttpMethod.Delete, $"{TokensUrl}/{notMcp}"))).StatusCode);
        var revoked = await client.SendAsync(Json(HttpMethod.Delete, $"{TokensUrl}/{mine}"));
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        Assert.Equal("Token revoked.", JsonDocument.Parse(await revoked.Content.ReadAsStringAsync()).RootElement.GetProperty("message").GetString());

        var left = await mcp.Host.QueryAsync(db => db.ApiTokens.Select(t => t.Id).ToListAsync());
        Assert.DoesNotContain(mine, left);
        Assert.Contains(theirs, left);
        Assert.Contains(notMcp, left);

        // The revoked token no longer works.
        Assert.Equal(HttpStatusCode.Unauthorized, (await mcp.RpcAsync(mcp.Token, "ping")).StatusCode);
    }

    [Fact]
    public async Task RevokingFromThePage_GoesBackWith303()
    {
        await using var mcp = await StartAsync();
        var mine = await TokenIdAsync(mcp, "MCP: Test");

        var response = await mcp.Host.ClientFor(Agent).SendAsync(Visit(HttpMethod.Delete, $"{TokensUrl}/{mine}", referer: "http://localhost" + PageUrl));

        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal(PageUrl, response.Headers.Location?.OriginalString);
        Assert.Equal(0, await mcp.Host.QueryAsync(db => db.ApiTokens.CountAsync()));
    }

    [Fact]
    public async Task RefusesTheConnectPage_ToAUserWithoutAgentAccess()
    {
        await using var mcp = await StartAsync();

        var response = await mcp.Host.ClientFor(Customer).SendAsync(Visit(HttpMethod.Get, PageUrl));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // --- Admin > Settings > MCP server ----------------------------------------------------------

    [Fact]
    public async Task ShowsTheMcpSettings_WithTheirDefaults()
    {
        await using var mcp = await StartAsync(enabled: false);

        var page = await PageAsync(mcp.Host.ClientFor(Admin), SettingsUrl);

        AssertPage(page, "Escalated/Admin/Settings/Mcp");
        var props = page.GetProperty("props");
        var settings = props.GetProperty("settings");
        Assert.False(settings.GetProperty("mcp_enabled").GetBoolean());
        Assert.False(settings.GetProperty("mcp_allow_customer_replies").GetBoolean());
        Assert.True(settings.GetProperty("mcp_allow_ticket_updates").GetBoolean());
        Assert.Equal("http://localhost/support/api/v1/mcp", props.GetProperty("mcp_url").GetString());
        Assert.Equal("http://localhost" + PageUrl, props.GetProperty("connect_url").GetString());
        Assert.Equal("http://localhost" + SettingsUrl, props.GetProperty("update_url").GetString());
    }

    [Fact]
    public async Task SavesTheMcpSettings_ToTheSettingsStore()
    {
        await using var mcp = await StartAsync(enabled: false);

        var response = await mcp.Host.ClientFor(Admin).SendAsync(Visit(HttpMethod.Post, SettingsUrl,
            new { mcp_enabled = true, mcp_allow_customer_replies = true, mcp_allow_ticket_updates = false }, "http://localhost" + SettingsUrl));

        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        var after = (await PageAsync(mcp.Host.ClientFor(Admin), SettingsUrl, FlashCookie(response))).GetProperty("props");
        Assert.Equal("MCP settings updated.", after.GetProperty("flash").GetProperty("success").GetString());
        var stored = await mcp.Host.QueryAsync(db => db.Settings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value));
        Assert.Equal("1", stored["mcp_enabled"]);
        Assert.Equal("1", stored["mcp_allow_customer_replies"]);
        Assert.Equal("0", stored["mcp_allow_ticket_updates"]);

        // Now on: the endpoint answers.
        Assert.Equal(HttpStatusCode.OK, (await mcp.RpcAsync(mcp.Token, "ping")).StatusCode);
    }

    [Fact]
    public async Task ValidatesTheMcpSettings()
    {
        await using var mcp = await StartAsync(enabled: false);

        var response = await mcp.Host.ClientFor(Admin).SendAsync(Visit(HttpMethod.Post, SettingsUrl,
            new { mcp_enabled = "maybe" }, "http://localhost" + SettingsUrl));

        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        var errors = (await PageAsync(mcp.Host.ClientFor(Admin), SettingsUrl, FlashCookie(response))).GetProperty("props").GetProperty("errors");
        Keys(errors, "mcp_enabled", "mcp_allow_customer_replies", "mcp_allow_ticket_updates");
        Assert.False(await mcp.Host.QueryAsync(db => db.Settings.AnyAsync(s => s.Key == "mcp_enabled")));
    }

    [Fact]
    public async Task KeepsTheMcpSettingsFromAgents()
    {
        await using var mcp = await StartAsync();
        var client = mcp.Host.ClientFor(Agent);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Visit(HttpMethod.Get, SettingsUrl))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Visit(HttpMethod.Post, SettingsUrl, new { mcp_enabled = true }))).StatusCode);
    }

    [Fact]
    public async Task LinksTheMcpSettingsPage_FromTheMainSettingsPage()
    {
        await using var mcp = await StartAsync(enabled: false);

        var page = await PageAsync(mcp.Host.ClientFor(Admin), "/support/admin/settings");

        AssertPage(page, "Escalated/Admin/Settings");
        var link = page.GetProperty("props").GetProperty("setting_pages")[0];
        Assert.Equal("mcp", link.GetProperty("key").GetString());
        Assert.Equal("MCP server", link.GetProperty("label").GetString());
        Assert.Equal(SettingsUrl, link.GetProperty("url").GetString());
    }
}
