using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Escalated.Configuration;
using Escalated.Models;
using Escalated.Services;
using Escalated.Services.Ai;
using Escalated.Tests.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace Escalated.Tests.Ai;

/// <summary>
/// A stand-in for the AI provider behind the named client: it records every request
/// and answers with <see cref="Respond"/>. No test reaches a real provider.
/// </summary>
internal sealed class FakeAiProvider : HttpMessageHandler
{
    public sealed record Sent(HttpMethod Method, Uri Url, Dictionary<string, string> Headers, string Body)
    {
        public JsonNode Json => JsonNode.Parse(Body)!;

        public string? Header(string name) =>
            Headers.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
    }

    private readonly List<Sent> _sent = new();

    public Func<Sent, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } =
        (_, _) => Task.FromResult(Json(200, OpenAi("Hello from the model.")));

    public IReadOnlyList<Sent> Requests
    {
        get
        {
            lock (_sent) return _sent.ToList();
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
        var sent = new Sent(request.Method, request.RequestUri!, headers, body);
        lock (_sent) _sent.Add(sent);
        return await Respond(sent, ct);
    }

    public static HttpResponseMessage Json(int status, object body) => new((HttpStatusCode)status)
    {
        Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
    };

    public static object OpenAi(string text, string model = "gpt-test-1", string? finish = "stop") => new
    {
        id = "chatcmpl-1",
        model,
        choices = new[] { new { index = 0, message = new { role = "assistant", content = text }, finish_reason = finish } },
        usage = new { prompt_tokens = 120, completion_tokens = 30 },
    };

    public static object Anthropic(string text, string model = "claude-test-1") => new
    {
        id = "msg_1",
        model,
        content = new object[] { new { type = "thinking", thinking = "hidden" }, new { type = "text", text } },
        stop_reason = "end_turn",
        usage = new { input_tokens = 90, output_tokens = 12 },
    };

    public static IServiceCollection Register(IServiceCollection services, FakeAiProvider provider)
    {
        services.AddHttpClient(HttpAiDriver.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => provider);
        return services;
    }
}

/// <summary>Users for display names.</summary>
internal sealed class AiUserDirectory : IUserDirectory
{
    private readonly Dictionary<string, UserDirectoryEntry> _users;

    public AiUserDirectory(params UserDirectoryEntry[] users) => _users = users.ToDictionary(u => u.Id);

    public Task<UserDirectoryPage> ListAsync(string? search, int page, int pageSize, CancellationToken ct = default) =>
        Task.FromResult(new UserDirectoryPage(_users.Values.ToList(), _users.Count, page, pageSize));

    public Task<UserDirectoryEntry?> FindAsync(string id, CancellationToken ct = default) =>
        Task.FromResult(_users.GetValueOrDefault(id));
}

internal static class AiTestData
{
    public const string ApiKey = "sk-test-key-4f8a2c9e7b1d";

    /// <summary>Saves a connection with its key sealed as the admin page seals it.</summary>
    public static async Task<AiConnection> ConnectionAsync(EscalatedTestHost host, string driver = AiDrivers.OpenAiCompatible,
        string baseUrl = "https://api.example-ai.test/v1", string? key = ApiKey, string model = "gpt-test-1", bool active = true, string name = "Main")
    {
        AiConnection connection = null!;
        var secrets = host.Services.GetRequiredService<AiSecrets>();
        await host.SeedAsync(async db =>
        {
            connection = new AiConnection { Name = name, Driver = driver, BaseUrl = baseUrl, ApiKey = secrets.Seal(key), Model = model, IsActive = active };
            db.AiConnections.Add(connection);
            await db.SaveChangesAsync();
        });
        return connection;
    }

    public static Task SettingsAsync(EscalatedTestHost host, params (string Key, string Value)[] values) => host.SeedAsync(async db =>
    {
        foreach (var (key, value) in values)
        {
            var row = db.Settings.FirstOrDefault(s => s.Key == key);
            if (row is null) db.Settings.Add(new EscalatedSettings { Key = key, Value = value });
            else row.Value = value;
        }

        await db.SaveChangesAsync();
    });

    public static string Open(EscalatedTestHost host, string? sealedValue) =>
        host.Services.GetRequiredService<AiSecrets>().Open(sealedValue)!;
}
