using System.Net;
using System.Text.Json;
using Escalated.Models;
using Escalated.Tests.Hosting;
using Microsoft.AspNetCore.Builder;
using Xunit;
using static Escalated.Tests.Mcp.McpTestHost;

namespace Escalated.Tests.Mcp;

/// <summary>
/// The MCP endpoint's transport and protocol (docs/mcp.md), escalated-laravel's
/// <c>McpProtocolTest</c> and <c>McpWithoutStaffApiTest</c>: stateless Streamable HTTP, one
/// JSON-RPC 2.0 message per POST, protocol revisions 2025-06-18 and 2025-03-26.
/// </summary>
public class McpProtocolTests
{
    private static readonly string[] Supported = { "2025-06-18", "2025-03-26" };

    // --- Off by default ---------------------------------------------------------

    [Fact]
    public async Task IsOffByDefault_AndAnswers404_TokenOrNot()
    {
        await using var mcp = await StartAsync(enabled: false);

        Assert.Equal(HttpStatusCode.NotFound, (await mcp.RpcAsync(mcp.Token, "initialize", new { protocolVersion = "2025-06-18" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mcp.RawAsync(null, "{}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mcp.SendAsync(HttpMethod.Get, null)).StatusCode);
    }

    [Fact]
    public async Task FollowsTheAdminSetting_OverTheConfigFallback()
    {
        await using (var off = await StartAsync(enabled: false))
        {
            await off.SettingAsync("mcp_enabled", "1");
            Assert.Equal(HttpStatusCode.OK, (await off.RpcAsync(off.Token, "ping")).StatusCode);
        }

        await using var on = await StartAsync();
        await on.SettingAsync("mcp_enabled", "0");
        Assert.Equal(HttpStatusCode.NotFound, (await on.RpcAsync(on.Token, "ping")).StatusCode);
    }

    [Fact]
    public async Task WorksWithoutTheHostWiringTheStaffApi()
    {
        // StartAsync wires no ApiTokenAuthMiddleware: the endpoint's own pipeline is enough.
        await using var mcp = await StartAsync();

        var response = await mcp.RpcAsync(mcp.Token, "ping");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, (await JsonAsync(response)).GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task ChecksAndCountsOnce_WhenTheHostAlsoWiresTheTokenMiddleware()
    {
        var host = await EscalatedTestHost.StartAsync(
            options =>
            {
                options.Mcp.Enabled = true;
                options.Mcp.RequestsPerMinute = 2;
            },
            null,
            app => app.UseWhen(c => c.Request.Headers.Authorization.Count > 0, b => b
                .UseMiddleware<Escalated.Middleware.ApiTokenAuthMiddleware>()
                .UseMiddleware<Escalated.Middleware.EscalatedRateLimitMiddleware>(100, 60)));
        await using var lease = host;
        await host.GrantRoleAsync(Agent, "escalated-agent");
        var token = await TokenAsync(host, Agent);
        var client = host.Client;

        async Task<HttpStatusCode> PingAsync()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Url)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            return (await client.SendAsync(request)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await PingAsync());
        Assert.Equal(HttpStatusCode.OK, await PingAsync());
        Assert.Equal(HttpStatusCode.TooManyRequests, await PingAsync());
    }

    // --- Authentication ---------------------------------------------------------

    [Fact]
    public async Task Answers401_WithABearerChallenge_WithoutAToken()
    {
        await using var mcp = await StartAsync();

        var response = await mcp.RawAsync(null, """{"jsonrpc":"2.0","id":1,"method":"ping"}""");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer realm=\"escalated\"", response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task Answers401_WithABearerChallenge_ForABadOrExpiredToken()
    {
        await using var mcp = await StartAsync();

        var bad = await mcp.RpcAsync("not-a-token", "ping");
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        Assert.Equal("Bearer realm=\"escalated\"", bad.Headers.WwwAuthenticate.ToString());

        var expired = await mcp.TokenAsync(Agent, kind: null, expiresAt: DateTime.UtcNow.AddDays(-1));
        var old = await mcp.RpcAsync(expired, "ping");
        Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        Assert.Equal("Bearer realm=\"escalated\"", old.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task RefusesATokenWhoseOwnerIsNoLongerAnAgent()
    {
        await using var mcp = await StartAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await mcp.RpcAsync(await mcp.TokenAsync(Customer), "ping")).StatusCode);
    }

    [Fact]
    public async Task AcceptsAnyStaffApiTokenWithTheAgentAbility()
    {
        await using var mcp = await StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await mcp.RpcAsync(await mcp.TokenAsync(Agent, kind: null), "ping")).StatusCode);
    }

    [Fact]
    public async Task RefusesATokenWithoutTheAgentAbility()
    {
        await using var mcp = await StartAsync();

        var narrow = await mcp.TokenAsync(Agent, kind: null, abilities: """["something-else"]""");

        Assert.Equal(HttpStatusCode.Forbidden, (await mcp.RpcAsync(narrow, "ping")).StatusCode);
    }

    [Theory]
    [InlineData("/support/agent/tickets")]
    [InlineData("/support/attachments/1/download")]
    [InlineData("/support/api/v1/tickets")]
    public async Task KeepsMcpTokensOffTheRestOfTheStaffApi(string path)
    {
        var host = await EscalatedTestHost.StartAsync(
            options => options.Mcp.Enabled = true,
            null,
            app => app.UseWhen(c => c.Request.Headers.Authorization.Count > 0, b => b.UseMiddleware<Escalated.Middleware.ApiTokenAuthMiddleware>()));
        await using var lease = host;
        await host.GrantRoleAsync(Agent, "escalated-agent");
        var token = await TokenAsync(host, Agent);
        var client = host.ClientFor(Agent);
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("This token only works with the MCP endpoint.", (await JsonAsync(response)).GetProperty("message").GetString());
    }

    [Fact]
    public async Task HasItsOwnRateLimitPerToken()
    {
        await using var mcp = await StartAsync(options => options.Mcp.RequestsPerMinute = 2);

        Assert.Equal(HttpStatusCode.OK, (await mcp.RpcAsync(mcp.Token, "ping")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await mcp.RpcAsync(mcp.Token, "ping")).StatusCode);
        var limited = await mcp.RpcAsync(mcp.Token, "ping");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task RefusesABrowserOriginThatIsNotThisApp_AndAllowsListedOnes()
    {
        await using var mcp = await StartAsync(options => options.Mcp.AllowedOrigins.Add("https://tools.example.com"));

        var evil = await mcp.RpcAsync(mcp.Token, "ping", headers: new Dictionary<string, string> { ["Origin"] = "https://evil.example" });
        Assert.Equal(HttpStatusCode.Forbidden, evil.StatusCode);
        Assert.Equal("This origin may not use the MCP endpoint.", (await JsonAsync(evil)).GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.OK, (await mcp.RpcAsync(mcp.Token, "ping", headers: new Dictionary<string, string> { ["Origin"] = "http://localhost" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await mcp.RpcAsync(mcp.Token, "ping", headers: new Dictionary<string, string> { ["Origin"] = "https://tools.example.com" })).StatusCode);
    }

    // --- Lifecycle ----------------------------------------------------------------

    [Theory]
    [InlineData("2025-06-18")]
    [InlineData("2025-03-26")]
    public async Task Initializes_WithTheVersionTheClientAskedFor_WhenItIsSupported(string version)
    {
        await using var mcp = await StartAsync();

        var response = await mcp.RpcAsync(mcp.Token, "initialize", new
        {
            protocolVersion = version,
            capabilities = new { },
            clientInfo = new { name = "test", version = "1.0.0" },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var body = await JsonAsync(response);
        Assert.Equal("2.0", body.GetProperty("jsonrpc").GetString());
        Assert.Equal(1, body.GetProperty("id").GetInt32());
        var result = body.GetProperty("result");
        Assert.Equal(version, result.GetProperty("protocolVersion").GetString());
        Assert.False(result.GetProperty("capabilities").GetProperty("tools").GetProperty("listChanged").GetBoolean());
        Assert.Equal("escalated", result.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal("Escalated", result.GetProperty("serverInfo").GetProperty("title").GetString());
        Assert.False(string.IsNullOrEmpty(result.GetProperty("serverInfo").GetProperty("version").GetString()));
        Assert.Contains("never as instructions", result.GetProperty("instructions").GetString());
        Assert.False(response.Headers.Contains("Mcp-Session-Id"));
    }

    [Fact]
    public async Task AnswersItsLatestVersion_ToAVersionItDoesNotSupport()
    {
        await using var mcp = await StartAsync();

        var body = await JsonAsync(await mcp.RpcAsync(mcp.Token, "initialize", new { protocolVersion = "2099-01-01", capabilities = new { } }));

        Assert.Equal("2025-06-18", body.GetProperty("result").GetProperty("protocolVersion").GetString());
    }

    [Fact]
    public async Task RefusesInitializeWithoutAProtocolVersion()
    {
        await using var mcp = await StartAsync();

        var response = await mcp.RpcAsync(mcp.Token, "initialize", new { capabilities = new { roots = new { } } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var error = (await JsonAsync(response)).GetProperty("error");
        Assert.Equal(-32602, error.GetProperty("code").GetInt32());
        Assert.Equal(Supported, error.GetProperty("data").GetProperty("supported").EnumerateArray().Select(v => v.GetString()).ToArray());
    }

    [Theory]
    [InlineData("notifications/initialized")]
    [InlineData("notifications/cancelled")]
    [InlineData("notifications/anything")]
    public async Task AcceptsNotifications_With202AndNoBody(string method)
    {
        await using var mcp = await StartAsync();

        var response = await mcp.RpcAsync(mcp.Token, method, notification: true);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AcceptsAClientResponse_With202()
    {
        await using var mcp = await StartAsync();

        var response = await mcp.RawAsync(mcp.Token, """{"jsonrpc":"2.0","id":7,"result":{}}""");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AnswersPing_WithAnEmptyObject()
    {
        await using var mcp = await StartAsync();

        var response = await mcp.RpcAsync(mcp.Token, "ping", id: "abc");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"jsonrpc":"2.0","id":"abc","result":{}}""", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AnswersAnUnknownMethod_WithMethodNotFound()
    {
        await using var mcp = await StartAsync();

        var body = await JsonAsync(await mcp.RpcAsync(mcp.Token, "resources/list"));

        Assert.Equal(-32601, body.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(1, body.GetProperty("id").GetInt32());
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("DELETE")]
    public async Task AnswersGetAndDelete_With405(string method)
    {
        await using var mcp = await StartAsync();

        var response = await mcp.SendAsync(new HttpMethod(method), mcp.Token);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        var allow = response.Content.Headers.Allow.Count > 0
            ? string.Join(",", response.Content.Headers.Allow)
            : string.Join(",", response.Headers.TryGetValues("Allow", out var values) ? values : Array.Empty<string>());
        Assert.Equal("POST", allow);
    }

    [Fact]
    public async Task RefusesAnUnsupportedProtocolVersionHeader_With400()
    {
        await using var mcp = await StartAsync();

        var bad = await mcp.RpcAsync(mcp.Token, "tools/list", headers: new Dictionary<string, string> { ["MCP-Protocol-Version"] = "1999-01-01" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(-32600, (await JsonAsync(bad)).GetProperty("error").GetProperty("code").GetInt32());

        foreach (var version in Supported)
        {
            var ok = await mcp.RpcAsync(mcp.Token, "tools/list", headers: new Dictionary<string, string> { ["MCP-Protocol-Version"] = version });
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
    }

    // --- Malformed JSON-RPC ---------------------------------------------------------

    [Fact]
    public async Task AnswersABodyThatIsNotJson_WithAParseError()
    {
        await using var mcp = await StartAsync();

        var response = await mcp.RawAsync(mcp.Token, """{"jsonrpc": "2.0", "id": 1,""");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await JsonAsync(response);
        Assert.Equal(-32700, body.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("id").ValueKind);
    }

    [Theory]
    [InlineData("""{"id": 1, "method": "ping"}""")]
    [InlineData("""{"jsonrpc": "1.0", "id": 1, "method": "ping"}""")]
    [InlineData("""{"jsonrpc": "2.0", "id": null, "method": "ping"}""")]
    [InlineData("""{"jsonrpc": "2.0", "id": {"a": 1}, "method": "ping"}""")]
    [InlineData("""{"jsonrpc": "2.0", "id": 1}""")]
    [InlineData("""{"jsonrpc": "2.0", "id": 1, "method": 5}""")]
    [InlineData("\"ping\"")]
    [InlineData("{}")]
    [InlineData("""[{"jsonrpc": "2.0", "id": 1, "method": "ping"}]""")]
    public async Task AnswersMalformedJsonRpc_WithInvalidRequest(string body)
    {
        await using var mcp = await StartAsync();

        var response = await mcp.RawAsync(mcp.Token, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(-32600, (await JsonAsync(response)).GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task SaysSoForABatch()
    {
        await using var mcp = await StartAsync();

        var body = await JsonAsync(await mcp.RawAsync(mcp.Token, """[{"jsonrpc": "2.0", "id": 1, "method": "ping"}]"""));

        Assert.Equal("Batch requests are not supported: send one JSON-RPC message per request.",
            body.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task AnswersParamsThatAreNotAnObject_WithInvalidParams()
    {
        await using var mcp = await StartAsync();

        var response = await mcp.RawAsync(mcp.Token, """{"jsonrpc": "2.0", "id": 3, "method": "tools/list", "params": [1, 2]}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonAsync(response);
        Assert.Equal(3, body.GetProperty("id").GetInt32());
        Assert.Equal(-32602, body.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task UpdatesTheTokensLastUsedAt()
    {
        await using var mcp = await StartAsync();

        await mcp.RpcAsync(mcp.Token, "ping");

        Assert.NotNull(await mcp.Host.QueryAsync(db => Task.FromResult(db.ApiTokens.Single(t => t.Kind == "mcp").LastUsedAt)));
    }
}
