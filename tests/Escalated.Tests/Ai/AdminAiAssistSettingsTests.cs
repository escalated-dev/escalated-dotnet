using System.Net;
using System.Text;
using System.Text.Json;
using Escalated.Configuration;
using Escalated.Models;
using Escalated.Services;
using Escalated.Services.Ai;
using Escalated.Tests.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Escalated.Tests.Hosting.InertiaTestSupport;

namespace Escalated.Tests.Ai;

/// <summary>
/// Admin, Settings, AI assist (docs/ai-assist.md; escalated-laravel
/// <c>AdminAiAssistSettingsTest</c>): the page and its props, saving settings, the
/// connections and their sealed keys, the connection test, the model list and usage.
/// </summary>
public class AdminAiAssistSettingsTests
{
    private const string Admin = "admin-1";
    private const string Agent = "agent-1";
    private const string Url = "/support/admin/settings/ai";

    private sealed record Setup(EscalatedTestHost Host, HttpClient Client, FakeAiProvider Provider);

    private static async Task<Setup> StartAsync(Action<EscalatedOptions>? configure = null)
    {
        var provider = new FakeAiProvider();
        var host = await EscalatedTestHost.StartAsync(options =>
        {
            options.Ui.Enabled = true;
            configure?.Invoke(options);
        }, services =>
        {
            FakeAiProvider.Register(services, provider);
            services.AddSingleton<IUserDirectory>(new AiUserDirectory(new UserDirectoryEntry(Agent, "Alex Agent", "alex@example.com")));
        });
        await host.GrantRoleAsync(Admin, "escalated-admin");
        await host.GrantRoleAsync(Agent, "escalated-agent");
        return new Setup(host, host.ClientFor(Admin), provider);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, object? body = null)
    {
        var response = await client.SendAsync(Visit(method, url, body ?? new { }, referer: "http://localhost" + Url));
        Assert.True(response.StatusCode == HttpStatusCode.SeeOther, $"{method} {url}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return response;
    }

    private static async Task<JsonElement> AfterAsync(HttpClient client, HttpResponseMessage redirect) =>
        (await PageAsync(client, Url, FlashCookie(redirect))).GetProperty("props");

    private static async Task<(HttpStatusCode Status, JsonElement Body)> JsonAsync(HttpClient client, HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, string.IsNullOrEmpty(text) ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static Task<Dictionary<string, string?>> StoredAsync(EscalatedTestHost host) =>
        host.QueryAsync(db => db.Settings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value));

    private static Task<List<AiConnection>> ConnectionsAsync(EscalatedTestHost host) =>
        host.QueryAsync(db => db.AiConnections.AsNoTracking().OrderBy(c => c.Id).ToListAsync());

    private static readonly object NewConnection = new
    {
        name = "OpenAI",
        driver = "openai_compatible",
        base_url = "https://api.openai.com/v1/",
        api_key = AiTestData.ApiKey,
        model = "  gpt-test-1 ",
    };

    // ---- The page --------------------------------------------------------------------------

    [Fact]
    public async Task ThePage_ShowsTheDefaults_TheConnectionsWithoutTheirKeys_AndTheDrivers()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;
        await AiTestData.ConnectionAsync(setup.Host);

        var page = await PageAsync(setup.Client, Url);
        AssertPage(page, "Escalated/Admin/Settings/AiAssist");
        var props = page.GetProperty("props");
        var settings = props.GetProperty("settings");
        Assert.False(settings.GetProperty("ai_enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, settings.GetProperty("ai_default_connection_id").ValueKind);
        Assert.True(settings.GetProperty("ai_feature_suggest_reply").GetBoolean());
        Assert.True(settings.GetProperty("ai_feature_summarize").GetBoolean());
        Assert.True(settings.GetProperty("ai_feature_rewrite").GetBoolean());
        Assert.Equal(string.Empty, settings.GetProperty("ai_instructions").GetString());
        Assert.False(settings.GetProperty("ai_include_internal_notes").GetBoolean());
        Assert.False(settings.GetProperty("ai_include_customer_email").GetBoolean());
        Assert.True(settings.GetProperty("ai_knowledge_base").GetBoolean());
        Assert.Equal(800, settings.GetProperty("ai_max_output_tokens").GetInt32());
        Assert.Equal(0.3, settings.GetProperty("ai_temperature").GetDouble());
        Assert.Equal(10, settings.GetProperty("ai_requests_per_minute").GetInt32());
        Assert.False(settings.GetProperty("ai_log_content").GetBoolean());

        Assert.Equal(new[] { "openai_compatible", "anthropic" }, props.GetProperty("drivers").EnumerateArray().Select(d => d.GetString()));
        var connection = Assert.Single(props.GetProperty("connections").EnumerateArray().ToList());
        Keys(connection, "id", "name", "driver", "base_url", "model", "is_active", "api_key_set");
        Assert.True(connection.GetProperty("api_key_set").GetBoolean());
        Assert.False(connection.TryGetProperty("api_key", out _));
        Assert.DoesNotContain(AiTestData.ApiKey, page.GetRawText());
        Assert.Empty(props.GetProperty("usage").EnumerateArray());
    }

    [Fact]
    public async Task TheConfigIsTheFallback_UntilAnAdminSaves()
    {
        var setup = await StartAsync(options =>
        {
            options.Ai.Enabled = true;
            options.Ai.MaxOutputTokens = 400;
            options.Ai.Instructions = "Be brief.";
            options.Ai.FeatureRewrite = false;
        });
        await using var hostScope = setup.Host;

        var settings = (await PageAsync(setup.Client, Url)).GetProperty("props").GetProperty("settings");
        Assert.True(settings.GetProperty("ai_enabled").GetBoolean());
        Assert.Equal(400, settings.GetProperty("ai_max_output_tokens").GetInt32());
        Assert.Equal("Be brief.", settings.GetProperty("ai_instructions").GetString());
        Assert.False(settings.GetProperty("ai_feature_rewrite").GetBoolean());

        await AiTestData.SettingsAsync(setup.Host, ("ai_max_output_tokens", "1200"));
        Assert.Equal(1200, (await PageAsync(setup.Client, Url)).GetProperty("props").GetProperty("settings").GetProperty("ai_max_output_tokens").GetInt32());
    }

    [Fact]
    public async Task SavingTheSettings_StoresThemUnderLaravelsKeys()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;
        var connection = await AiTestData.ConnectionAsync(setup.Host);

        var response = await SendAsync(setup.Client, HttpMethod.Post, Url, new
        {
            ai_enabled = true,
            ai_default_connection_id = connection.Id,
            ai_feature_suggest_reply = true,
            ai_feature_summarize = false,
            ai_feature_rewrite = true,
            ai_instructions = "Sign off as Acme.",
            ai_include_internal_notes = true,
            ai_include_customer_email = false,
            ai_knowledge_base = false,
            ai_max_output_tokens = 1500,
            ai_temperature = 0.7,
            ai_requests_per_minute = 30,
            ai_log_content = true,
        });

        Assert.Equal("AI assist settings updated.", (await AfterAsync(setup.Client, response)).GetProperty("flash").GetProperty("success").GetString());
        var stored = await StoredAsync(setup.Host);
        Assert.Equal("1", stored["ai_enabled"]);
        Assert.Equal(connection.Id.ToString(), stored["ai_default_connection_id"]);
        Assert.Equal("0", stored["ai_feature_summarize"]);
        Assert.Equal("Sign off as Acme.", stored["ai_instructions"]);
        Assert.Equal("1", stored["ai_include_internal_notes"]);
        Assert.Equal("0", stored["ai_knowledge_base"]);
        Assert.Equal("1500", stored["ai_max_output_tokens"]);
        Assert.Equal("0.7", stored["ai_temperature"]);
        Assert.Equal("30", stored["ai_requests_per_minute"]);
        Assert.Equal("1", stored["ai_log_content"]);

        await SendAsync(setup.Client, HttpMethod.Post, Url, new { ai_default_connection_id = (int?)null, ai_instructions = (string?)null });
        stored = await StoredAsync(setup.Host);
        Assert.Equal(string.Empty, stored["ai_default_connection_id"]);
        Assert.Equal(string.Empty, stored["ai_instructions"]);
    }

    [Fact]
    public async Task SavingRefuses_BadValues_AnUnknownDefault_AndTurningOnWithoutAnActiveConnection()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;

        var bad = await SendAsync(setup.Client, HttpMethod.Post, Url, new
        {
            ai_enabled = "maybe",
            ai_max_output_tokens = 10,
            ai_temperature = 3,
            ai_requests_per_minute = 0,
            ai_instructions = new string('x', 5001),
        });
        Keys((await AfterAsync(setup.Client, bad)).GetProperty("errors"),
            "ai_enabled", "ai_max_output_tokens", "ai_temperature", "ai_requests_per_minute", "ai_instructions");

        var unknown = await SendAsync(setup.Client, HttpMethod.Post, Url, new { ai_default_connection_id = 999 });
        Assert.Equal("Choose one of the connections below.",
            (await AfterAsync(setup.Client, unknown)).GetProperty("errors").GetProperty("ai_default_connection_id").GetString());

        await AiTestData.ConnectionAsync(setup.Host, active: false);
        var on = await SendAsync(setup.Client, HttpMethod.Post, Url, new { ai_enabled = true });
        Assert.Equal("Add an active connection before turning AI assist on.",
            (await AfterAsync(setup.Client, on)).GetProperty("errors").GetProperty("ai_enabled").GetString());

        Assert.DoesNotContain((await StoredAsync(setup.Host)).Keys, k => k.StartsWith("ai_", StringComparison.Ordinal));
    }

    // ---- Connections ---------------------------------------------------------------------------

    [Fact]
    public async Task AddingAConnection_SealsTheKey_AndTidiesTheUrlAndModel()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;

        var response = await SendAsync(setup.Client, HttpMethod.Post, Url + "/connections", NewConnection);

        var props = await AfterAsync(setup.Client, response);
        Assert.Equal("Connection added.", props.GetProperty("flash").GetProperty("success").GetString());
        var saved = Assert.Single(await ConnectionsAsync(setup.Host));
        Assert.Equal("https://api.openai.com/v1", saved.BaseUrl);
        Assert.Equal("gpt-test-1", saved.Model);
        Assert.True(saved.IsActive);
        Assert.NotEqual(AiTestData.ApiKey, saved.ApiKey);
        Assert.DoesNotContain(AiTestData.ApiKey, saved.ApiKey);
        Assert.Equal(AiTestData.ApiKey, AiTestData.Open(setup.Host, saved.ApiKey));
        Assert.DoesNotContain(AiTestData.ApiKey, props.GetRawText());
    }

    [Fact]
    public async Task ALocalConnection_NeedsNoKey()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;

        await SendAsync(setup.Client, HttpMethod.Post, Url + "/connections", new
        {
            name = "Ollama",
            driver = "openai_compatible",
            base_url = "http://localhost:11434/v1",
            model = "llama3",
            is_active = false,
        });

        var saved = Assert.Single(await ConnectionsAsync(setup.Host));
        Assert.Null(saved.ApiKey);
        Assert.False(saved.IsActive);
    }

    [Fact]
    public async Task AConnection_IsValidated()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;

        var bad = await SendAsync(setup.Client, HttpMethod.Post, Url + "/connections", new
        {
            name = new string('n', 101),
            driver = "gemini",
            base_url = "ftp://example.test",
            model = "",
            api_key = new string('k', 2001),
        });
        Keys((await AfterAsync(setup.Client, bad)).GetProperty("errors"), "name", "driver", "base_url", "model", "api_key");

        var missing = await SendAsync(setup.Client, HttpMethod.Post, Url + "/connections", new { });
        Keys((await AfterAsync(setup.Client, missing)).GetProperty("errors"), "name", "driver", "base_url", "model");
        Assert.Empty(await ConnectionsAsync(setup.Host));
    }

    [Fact]
    public async Task EditingAConnection_KeepsReplacesOrClearsTheKey()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;
        var connection = await AiTestData.ConnectionAsync(setup.Host);
        var url = $"{Url}/connections/{connection.Id}";
        object Body(object? key, bool clear = false) => new
        {
            name = "Renamed",
            driver = "openai_compatible",
            base_url = "https://api.example-ai.test/v1",
            model = "gpt-test-2",
            api_key = key,
            clear_api_key = clear,
        };

        var updated = await SendAsync(setup.Client, HttpMethod.Put, url, Body(null));
        Assert.Equal("Connection updated.", (await AfterAsync(setup.Client, updated)).GetProperty("flash").GetProperty("success").GetString());
        var saved = Assert.Single(await ConnectionsAsync(setup.Host));
        Assert.Equal(("Renamed", "gpt-test-2"), (saved.Name, saved.Model));
        Assert.Equal(AiTestData.ApiKey, AiTestData.Open(setup.Host, saved.ApiKey));

        await SendAsync(setup.Client, HttpMethod.Put, url, Body("********"));
        Assert.Equal(AiTestData.ApiKey, AiTestData.Open(setup.Host, (await ConnectionsAsync(setup.Host))[0].ApiKey));

        await SendAsync(setup.Client, HttpMethod.Put, url, Body("sk-new-key"));
        Assert.Equal("sk-new-key", AiTestData.Open(setup.Host, (await ConnectionsAsync(setup.Host))[0].ApiKey));

        await SendAsync(setup.Client, HttpMethod.Put, url, Body(null, clear: true));
        Assert.Null((await ConnectionsAsync(setup.Host))[0].ApiKey);
    }

    [Fact]
    public async Task ASavedKey_NeverMovesToAnotherServer_UnlessTypedAgain()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;
        var connection = await AiTestData.ConnectionAsync(setup.Host);
        var url = $"{Url}/connections/{connection.Id}";

        foreach (var moved in new[] { "https://evil.example.test/v1", "http://api.example-ai.test/v1", "https://api.example-ai.test:8443/v1" })
        {
            var refused = await SendAsync(setup.Client, HttpMethod.Put, url, new { name = "Main", driver = "openai_compatible", base_url = moved, model = "gpt-test-1" });
            Assert.Equal("Enter the API key again when you change the server it is sent to.",
                (await AfterAsync(setup.Client, refused)).GetProperty("errors").GetProperty("api_key").GetString());
            Assert.Equal("https://api.example-ai.test/v1", (await ConnectionsAsync(setup.Host))[0].BaseUrl);
        }

        await SendAsync(setup.Client, HttpMethod.Put, url, new { name = "Main", driver = "openai_compatible", base_url = "https://api.example-ai.test/v2", model = "gpt-test-1" });
        Assert.Equal("https://api.example-ai.test/v2", (await ConnectionsAsync(setup.Host))[0].BaseUrl);

        await SendAsync(setup.Client, HttpMethod.Put, url, new { name = "Main", driver = "openai_compatible", base_url = "https://other.example.test/v1", model = "gpt-test-1", api_key = "sk-other" });
        var saved = (await ConnectionsAsync(setup.Host))[0];
        Assert.Equal("https://other.example.test/v1", saved.BaseUrl);
        Assert.Equal("sk-other", AiTestData.Open(setup.Host, saved.ApiKey));

        // The connection test follows the same rule.
        var (status, body) = await JsonAsync(setup.Client, HttpMethod.Post, Url + "/test", new { connection_id = connection.Id, base_url = "https://evil.example.test/v1" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Equal("Enter the API key again when you change the server it is sent to.", body.GetProperty("message").GetString());
        Assert.Empty(setup.Provider.Requests);
    }

    [Fact]
    public async Task DeletingTheDefaultConnection_ClearsTheDefault()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;
        var connection = await AiTestData.ConnectionAsync(setup.Host);
        await AiTestData.SettingsAsync(setup.Host, ("ai_default_connection_id", connection.Id.ToString()));

        var response = await SendAsync(setup.Client, HttpMethod.Delete, $"{Url}/connections/{connection.Id}");

        Assert.Equal("Connection deleted.", (await AfterAsync(setup.Client, response)).GetProperty("flash").GetProperty("success").GetString());
        Assert.Empty(await ConnectionsAsync(setup.Host));
        Assert.Equal(string.Empty, (await StoredAsync(setup.Host))["ai_default_connection_id"]);
    }

    // ---- Test and models -------------------------------------------------------------------------

    [Fact]
    public async Task TestingASavedConnection_UsesItsKey_AndIsNotLogged()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;
        var connection = await AiTestData.ConnectionAsync(setup.Host);
        setup.Provider.Respond = (_, _) => Task.FromResult(FakeAiProvider.Json(200, FakeAiProvider.OpenAi("OK", model: "gpt-test-1-2026")));

        var (status, body) = await JsonAsync(setup.Client, HttpMethod.Post, Url + "/test", new { connection_id = connection.Id });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.Matches(@"^Connected\. The model answered in \d+ ms\.$", body.GetProperty("message").GetString());
        Assert.Equal("gpt-test-1-2026", body.GetProperty("model").GetString());
        var sent = Assert.Single(setup.Provider.Requests);
        Assert.Equal("Bearer " + AiTestData.ApiKey, sent.Header("Authorization"));
        Assert.Equal("You are checking that an API connection works. Answer with the single word OK.", sent.Json["messages"]![0]!["content"]!.GetValue<string>());
        Assert.Equal("Reply with OK.", sent.Json["messages"]![1]!["content"]!.GetValue<string>());
        Assert.Equal(200, sent.Json["max_tokens"]!.GetValue<int>());
        Assert.Empty(await setup.Host.QueryAsync(db => db.AiRequests.ToListAsync()));
    }

    [Fact]
    public async Task TestingAnUnsavedForm_WorksWithTheFormsValues()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;
        var connection = await AiTestData.ConnectionAsync(setup.Host);

        var (status, body) = await JsonAsync(setup.Client, HttpMethod.Post, Url + "/test", new
        {
            driver = "anthropic",
            base_url = "https://api.anthropic.com",
            api_key = "sk-ant-form",
            model = "claude-test-1",
        });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("https://api.anthropic.com/v1/messages", setup.Provider.Requests[0].Url.ToString());
        Assert.Equal("sk-ant-form", setup.Provider.Requests[0].Header("x-api-key"));
        Assert.False(body.GetProperty("ok").GetBoolean()); // The fake answers in the OpenAI shape.

        // A saved connection with a changed model and the saved key.
        await JsonAsync(setup.Client, HttpMethod.Post, Url + "/test", new { connection_id = connection.Id, model = "gpt-other", api_key = "********" });
        Assert.Equal("gpt-other", setup.Provider.Requests[1].Json["model"]!.GetValue<string>());
        Assert.Equal("Bearer " + AiTestData.ApiKey, setup.Provider.Requests[1].Header("Authorization"));

        var (missing, error) = await JsonAsync(setup.Client, HttpMethod.Post, Url + "/test", new { driver = "openai_compatible", base_url = "https://x.example.test/v1" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing);
        Keys(error.GetProperty("errors"), "model");

        var (invalid, _) = await JsonAsync(setup.Client, HttpMethod.Post, Url + "/test", new { });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid);
        Assert.Equal(2, setup.Provider.Requests.Count);
    }

    [Fact]
    public async Task TestingASavedConnectionWithoutAModel_AsksForOne()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;
        var connection = await AiTestData.ConnectionAsync(setup.Host);
        await setup.Host.SeedAsync(db => db.AiConnections.ExecuteUpdateAsync(s => s.SetProperty(c => c.Model, " ")));

        var (status, body) = await JsonAsync(setup.Client, HttpMethod.Post, Url + "/test", new { connection_id = connection.Id });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Equal("Enter a model first.", body.GetProperty("message").GetString());
        Assert.Empty(setup.Provider.Requests);
    }

    [Fact]
    public async Task AFailedTest_SaysWhy()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;
        var connection = await AiTestData.ConnectionAsync(setup.Host);
        setup.Provider.Respond = (_, _) => Task.FromResult(FakeAiProvider.Json(403, ""));

        var (status, body) = await JsonAsync(setup.Client, HttpMethod.Post, Url + "/test", new { connection_id = connection.Id });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body.GetProperty("ok").GetBoolean());
        Assert.Equal("The provider refused the API key (403).", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task TheModelList_ComesFromEitherDriver_Sorted()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;
        setup.Provider.Respond = (sent, _) => Task.FromResult(sent.Url.Host == "api.anthropic.com"
            ? FakeAiProvider.Json(200, new { data = new[] { new { id = "claude-b" }, new { id = "claude-a" } } })
            : FakeAiProvider.Json(200, new { data = new[] { new { id = "model-10" }, new { id = "Model-2" }, new { id = "model-1" }, new { id = "model-2" }, new { id = "model-1" } } }));

        var (status, body) = await JsonAsync(setup.Client, HttpMethod.Post, Url + "/models", new { driver = "openai_compatible", base_url = "https://api.example-ai.test/v1" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(new[] { "model-1", "Model-2", "model-2", "model-10" }, body.GetProperty("models").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal("https://api.example-ai.test/v1/models", setup.Provider.Requests[0].Url.ToString());

        var (_, anthropic) = await JsonAsync(setup.Client, HttpMethod.Post, Url + "/models", new { driver = "anthropic", base_url = "https://api.anthropic.com", api_key = "sk-ant" });
        Assert.Equal(new[] { "claude-a", "claude-b" }, anthropic.GetProperty("models").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal("https://api.anthropic.com/v1/models?limit=1000", setup.Provider.Requests[1].Url.ToString());
    }

    [Fact]
    public async Task AFailedModelList_Is422()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;
        setup.Provider.Respond = (_, _) => Task.FromResult(FakeAiProvider.Json(500, new { message = "upstream down" }));

        var (status, body) = await JsonAsync(setup.Client, HttpMethod.Post, Url + "/models", new { driver = "openai_compatible", base_url = "https://api.example-ai.test/v1" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Equal("The provider answered 500: upstream down", body.GetProperty("message").GetString());
    }

    // ---- Usage --------------------------------------------------------------------------------------

    [Fact]
    public async Task Usage_ListsTheLast100Requests_NewestFirst_WithoutTheirText()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;
        var connection = await AiTestData.ConnectionAsync(setup.Host);
        await setup.Host.SeedAsync(async db =>
        {
            for (var i = 1; i <= 105; i++)
            {
                db.AiRequests.Add(new AiRequest
                {
                    UserId = i % 2 == 0 ? Agent : "gone-user",
                    AiConnectionId = connection.Id,
                    Feature = "rewrite",
                    Model = "gpt-test-1",
                    InputTokens = i,
                    OutputTokens = 2,
                    DurationMs = 40,
                    Status = "success",
                    Prompt = "sealed-prompt",
                    Response = "sealed-response",
                });
            }

            await db.SaveChangesAsync();
        });

        var (status, body) = await JsonAsync(setup.Client, HttpMethod.Get, Url + "/usage");

        Assert.Equal(HttpStatusCode.OK, status);
        var rows = body.GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(100, rows.Count);
        Assert.Equal(105, rows[0].GetProperty("input_tokens").GetInt32());
        Keys(rows[0], "id", "created_at", "agent", "feature", "connection", "model", "input_tokens", "output_tokens", "duration_ms", "status", "error");
        Assert.Equal("#gone-user", rows[0].GetProperty("agent").GetString());
        Assert.Equal("Alex Agent", rows[1].GetProperty("agent").GetString());
        Assert.Equal("Main", rows[0].GetProperty("connection").GetString());
        Assert.DoesNotContain("sealed-prompt", body.GetRawText());
        Assert.DoesNotContain("sealed-response", body.GetRawText());

        var usage = (await PageAsync(setup.Client, Url)).GetProperty("props").GetProperty("usage");
        Assert.Equal(100, usage.GetArrayLength());
    }

    [Fact]
    public async Task AgentsAreKeptOut()
    {
        var setup = await StartAsync();
        await using var hostScope = setup.Host;
        var agent = setup.Host.ClientFor(Agent);

        Assert.Equal(HttpStatusCode.Forbidden, (await agent.SendAsync(Visit(HttpMethod.Get, Url))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await JsonAsync(agent, HttpMethod.Post, Url + "/connections", NewConnection)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await JsonAsync(agent, HttpMethod.Post, Url + "/test", new { driver = "openai_compatible", base_url = "https://x.test", model = "m" })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await JsonAsync(agent, HttpMethod.Get, Url + "/usage")).Status);
        Assert.Empty(setup.Provider.Requests);
        Assert.Empty(await ConnectionsAsync(setup.Host));
    }
}
