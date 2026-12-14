using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Escalated.Tests.Hosting.InertiaTestSupport;
using static Escalated.Tests.Mcp.McpTestHost;

namespace Escalated.Tests.Controllers;

public partial class BrowserExtensionTests
{
    private const string Api = "/support/api/v1";
    private const string Connect = "/support/agent/connect-extension";
    private const string List = "/support/agent/browser-extensions";
    private const string Id = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Redirect = "https://" + Id + ".chromiumapp.org/";
    private const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
    private static Dictionary<string, string?> Data => new()
    {
        ["redirect_uri"] = Redirect,
        ["state"] = "request",
        ["client_name"] = new string('x', 75),
        ["code_challenge_method"] = "S256",
        ["code_challenge"] = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"
    };

    private static async Task<HttpRequestMessage> Form(HttpClient client, HttpMethod method, string path)
    {
        var page = await client.SendAsync(Visit(HttpMethod.Get, QueryHelpers.AddQueryString(Connect, Data)));
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("DENY", page.Headers.GetValues("X-Frame-Options").Single());
        var body = await page.Content.ReadFromJsonAsync<JsonElement>();
        AssertPage(body, "Escalated/Agent/ConnectExtension");
        var props = body.GetProperty("props");
        Assert.Equal(Id, props.GetProperty("extension_id").GetString());
        Assert.Equal(64, props.GetProperty("client_name").GetString()!.Length);
        var cookies = page.Headers.GetValues("Set-Cookie").Select(s => s.Split(';')[0]).ToList();
        if (client.DefaultRequestHeaders.TryGetValues("Cookie", out var sessionCookies))
        {
            cookies.AddRange(sessionCookies);
        }
        var message = Visit(method, path, Data);
        message.Headers.Add("Cookie", string.Join("; ", cookies));
        message.Headers.Add("X-XSRF-TOKEN", cookies.Single(s => s.StartsWith("XSRF-TOKEN=")).Split('=', 2)[1]);
        return message;
    }

    private static async Task<string> Approve(HttpClient client)
    {
        var response = await client.SendAsync(await Form(client, HttpMethod.Post, Connect + "/approve"));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var uri = new Uri(response.Headers.GetValues("X-Inertia-Location").Single());
        Assert.Equal(Redirect, uri.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(uri.Query);
        Assert.Equal("request", query["state"].ToString());
        return query["code"].Single()!;
    }

    private static Task<HttpResponseMessage> Exchange(HttpClient client, string code, string? verifier = Verifier) =>
        client.PostAsJsonAsync(Api + "/auth/exchange", new { code, code_verifier = verifier, redirect_uri = Redirect });

    [Fact]
    public async Task DiscoveryIgnoresUnknownTokensAndDenialReturnsOnlyStateAndError()
    {
        await using var app = await StartAsync();
        var client = app.Host.ClientFor(Agent);
        var request = new HttpRequestMessage(HttpMethod.Get, Api + "/meta");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "unknown");
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Authorization", response.Headers.Vary);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var info = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("dotnet", info.GetProperty("backend").GetString());
        Assert.Equal("http://localhost" + Connect, info.GetProperty("connect_url").GetString());
        Assert.False(info.TryGetProperty("backend_version", out _));
        var denied = await client.SendAsync(await Form(client, HttpMethod.Post, Connect + "/deny"));
        Assert.Equal(Redirect + "?error=access_denied&state=request", denied.Headers.GetValues("X-Inertia-Location").Single());
    }

    [Fact]
    public async Task RefusesInvalidRedirectBeforeLoginAndRequiresAgentConsent()
    {
        await using var app = await StartAsync();
        var client = app.Host.ClientFor(Agent);
        foreach (var suffix in new[] { "\n", "?q=x", "extra" })
        {
            var bad = await app.Host.Client.GetAsync(QueryHelpers.AddQueryString(Connect, "redirect_uri", Redirect + suffix));
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Null(bad.Headers.Location);
            Assert.Equal("DENY", bad.Headers.GetValues("X-Frame-Options").Single());
        }
        var path = QueryHelpers.AddQueryString(Connect, Data);
        Assert.Equal(HttpStatusCode.Redirect, (await app.Host.Client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Host.ClientFor(Customer).GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Connect + "/approve", Data)).StatusCode);
    }

    [Fact]
    public async Task CodeIsSingleUseAndReplayRevokesTheIssuedToken()
    {
        await using var app = await StartAsync();
        var client = app.Host.ClientFor(Agent);
        var code = await Approve(client);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Exchange(client, code, null)).StatusCode);
        var response = await Exchange(client, code);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        var page = await PageAsync(client, List);
        AssertPage(page, "Escalated/Agent/BrowserExtensions");
        var row = page.GetProperty("props").GetProperty("tokens")[0];
        Assert.Equal(Id, row.GetProperty("extension_id").GetString());
        Assert.False(await app.Host.QueryAsync(db => db.ApiTokens.AnyAsync(t => t.TokenHash == token)));
        Assert.Equal(HttpStatusCode.BadRequest, (await Exchange(client, code)).StatusCode);
        var revoke = new HttpRequestMessage(HttpMethod.Post, Api + "/auth/revoke");
        revoke.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(revoke)).StatusCode);
    }

    [Fact]
    public async Task ExchangeCountsMalformedRequestsAndLimitsThemSeparatelyFromDiscovery()
    {
        await using var app = await StartAsync();
        var client = app.Host.Client;
        for (int i = 0; i < 10; i++)
        {
            var response = await Exchange(client, "unknown", null);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal((9 - i).ToString(), response.Headers.GetValues("X-RateLimit-Remaining").Single());
        }
        var limited = await Exchange(client, "unknown");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Api + "/meta")).StatusCode);
    }

    [Fact]
    public async Task WrongVerifierConsumesCodeAndOnlyOwnerMayDisconnect()
    {
        await using var app = await StartAsync();
        var client = app.Host.ClientFor(Agent);
        var code = await Approve(client);
        Assert.Equal(HttpStatusCode.BadRequest, (await Exchange(client, code, new string('x', 43))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Exchange(client, code)).StatusCode);
        var response = await Exchange(client, await Approve(client));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        var id = await app.Host.QueryAsync(db => db.ApiTokens.Where(t => t.Kind == "browser_extension").Select(t => t.Id).SingleAsync());
        var other = app.Host.ClientFor(OtherAgent);
        Assert.Equal(HttpStatusCode.NotFound, (await other.SendAsync(await Form(other, HttpMethod.Delete, List + "/" + id))).StatusCode);
        var revoke = new HttpRequestMessage(HttpMethod.Post, Api + "/auth/revoke");
        revoke.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(revoke)).StatusCode);
    }
}
