using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Escalated.Authorization;
using Escalated.Configuration;
using Escalated.Middleware;
using Escalated.Models;
using Escalated.Services;
using Escalated.Tests.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Escalated.Tests.Mcp;

/// <summary>
/// A host with the MCP server on, an agent (user 7) and an MCP token of theirs: the helpers
/// escalated-laravel's <c>tests/Feature/Mcp/helpers.php</c> gives its MCP tests.
/// </summary>
internal sealed class McpTestHost : IAsyncDisposable
{
    public const string Url = "/support/api/v1/mcp";
    public const string Agent = "7";
    public const string OtherAgent = "8";
    public const string Admin = "9";
    public const string Customer = "20";

    private McpTestHost(EscalatedTestHost host, string token)
    {
        Host = host;
        Token = token;
    }

    public EscalatedTestHost Host { get; }

    /// <summary>An MCP token of <see cref="Agent"/>'s.</summary>
    public string Token { get; }

    public sealed class Directory : IUserDirectory
    {
        private static readonly Dictionary<string, UserDirectoryEntry> People = new()
        {
            [Agent] = new(Agent, "Agent", "agent@example.com"),
            [OtherAgent] = new(OtherAgent, "Other Agent", "b@example.com"),
            [Admin] = new(Admin, "Admin", "admin@example.com"),
            [Customer] = new(Customer, "Pat Customer", "customer@example.com"),
        };

        public Task<UserDirectoryPage> ListAsync(string? search, int page, int pageSize, CancellationToken ct = default) =>
            Task.FromResult(new UserDirectoryPage(People.Values.ToList(), People.Count, page, pageSize));

        public Task<UserDirectoryEntry?> FindAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(People.GetValueOrDefault(id));
    }

    public static async Task<McpTestHost> StartAsync(Action<EscalatedOptions>? configure = null, bool enabled = true,
        bool rolesPermissions = false, Action<IServiceCollection>? services = null, string? staffSession = null)
    {
        var host = await EscalatedTestHost.StartAsync(
            options =>
            {
                options.Ui.Enabled = true;
                options.Mcp.Enabled = enabled;
                options.Access.RolesPermissions = rolesPermissions;
                configure?.Invoke(options);
            },
            collection =>
            {
                collection.AddSingleton<IUserDirectory, Directory>();
                collection.AddSingleton<Recorder>();
                collection.AddSingleton<Escalated.Events.IEscalatedEventDispatcher>(sp => sp.GetRequiredService<Recorder>());
                services?.Invoke(collection);
            }, staffSession: staffSession);
        try
        {
            await host.GrantRoleAsync(Agent, "escalated-agent");
            await host.GrantRoleAsync(OtherAgent, "escalated-agent");
            await host.GrantRoleAsync(Admin, "escalated-admin");
            if (rolesPermissions)
            {
                using var scope = host.Services.CreateScope();
                await scope.ServiceProvider.GetRequiredService<PermissionSeeder>().SeedAsync();
            }

            var token = await TokenAsync(host, Agent);
            return new McpTestHost(host, token);
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    /// <summary>A token for <paramref name="userId"/>, of the kind the connect page makes unless told otherwise.</summary>
    public static async Task<string> TokenAsync(EscalatedTestHost host, string userId, string? kind = "mcp",
        string abilities = """["agent"]""", DateTime? expiresAt = null, string name = "MCP: Test")
    {
        var plain = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        await host.SeedAsync(async db =>
        {
            db.ApiTokens.Add(new ApiToken
            {
                Name = name,
                TokenHash = ApiTokenAuthMiddleware.ComputeSha256(plain),
                TokenableType = "User",
                TokenableId = int.Parse(userId),
                Abilities = abilities,
                Kind = kind,
                ExpiresAt = expiresAt,
            });
            await db.SaveChangesAsync();
        });
        return plain;
    }

    public Task<string> TokenAsync(string userId, string? kind = "mcp", string abilities = """["agent"]""", DateTime? expiresAt = null) =>
        TokenAsync(Host, userId, kind, abilities, expiresAt);

    /// <summary>A role holding exactly <paramref name="slugs"/>, given to <paramref name="userId"/>.</summary>
    public Task OnlyPermissionsAsync(string userId, params string[] slugs) => Host.SeedAsync(async db =>
    {
        var slug = "mcp-test-" + Guid.NewGuid().ToString("N")[..8];
        var role = new Role { Name = slug, Slug = slug };
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        foreach (var permission in await db.Permissions.Where(p => slugs.Contains(p.Slug)).ToListAsync())
        {
            db.RolePermissions.Add(new RolePermission { RoleId = role.Id, PermissionId = permission.Id });
        }

        db.RoleUsers.Add(new RoleUser { RoleId = role.Id, UserId = userId });
        await db.SaveChangesAsync();
    });

    public Task SettingAsync(string key, string value) => Host.SeedAsync(async db =>
    {
        db.Settings.Add(new EscalatedSettings { Key = key, Value = value });
        await db.SaveChangesAsync();
    });

    public async Task<Ticket> TicketAsync(Action<Ticket>? configure = null)
    {
        var ticket = new Ticket
        {
            Reference = "ESC-" + Random.Shared.Next(10000, 99999),
            Subject = "Printer on fire",
            Description = "It is on fire.",
            GuestName = "Pat Customer",
            GuestEmail = "pat@example.com",
        };
        configure?.Invoke(ticket);
        await Host.SeedAsync(async db =>
        {
            db.Tickets.Add(ticket);
            await db.SaveChangesAsync();
        });
        return ticket;
    }

    /// <summary>POSTs one JSON-RPC request. A null <paramref name="id"/> sends a notification.</summary>
    public Task<HttpResponseMessage> RpcAsync(string? token, string method, object? parameters = null,
        object? id = null, bool notification = false, IDictionary<string, string>? headers = null)
    {
        var message = new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["method"] = method };
        if (!notification)
        {
            message["id"] = id ?? 1;
        }

        if (parameters is not null)
        {
            message["params"] = parameters;
        }

        return RawAsync(token, JsonSerializer.Serialize(message), headers);
    }

    /// <summary>POSTs a raw body.</summary>
    public Task<HttpResponseMessage> RawAsync(string? token, string body, IDictionary<string, string>? headers = null) =>
        SendAsync(HttpMethod.Post, token, new StringContent(body, Encoding.UTF8, "application/json"), headers);

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string? token, HttpContent? content = null,
        IDictionary<string, string>? headers = null, string url = Url)
    {
        var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return Host.Client.SendAsync(request);
    }

    public static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    /// <summary>Calls a tool and returns the JSON-RPC result.</summary>
    public async Task<JsonElement> ToolAsync(string name, object? arguments = null, string? token = null)
    {
        var response = await RpcAsync(token ?? Token, "tools/call", new Dictionary<string, object?>
        {
            ["name"] = name,
            ["arguments"] = arguments ?? new Dictionary<string, object?>(),
        });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{name}: {(int)response.StatusCode} {text}");
        var body = JsonDocument.Parse(text).RootElement.Clone();
        Assert.True(body.TryGetProperty("result", out var result), text);
        return result;
    }

    public static string Text(JsonElement result) => result.GetProperty("content")[0].GetProperty("text").GetString()!;

    public static bool IsError(JsonElement result) => result.GetProperty("isError").GetBoolean();

    public async Task<List<string>> ToolNamesAsync(string? token = null)
    {
        var response = await RpcAsync(token ?? Token, "tools/list");
        var body = await JsonAsync(response);
        return body.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToList();
    }

    /// <summary>Every event dispatched, in order.</summary>
    public IReadOnlyList<object> Events => Host.Services.GetRequiredService<Recorder>().Events;

    /// <summary>A host listener that records the domain events.</summary>
    public sealed class Recorder : Escalated.Events.IEscalatedEventDispatcher
    {
        private readonly List<object> _events = new();

        public IReadOnlyList<object> Events
        {
            get
            {
                lock (_events)
                {
                    return _events.ToList();
                }
            }
        }

        public Task DispatchAsync<TEvent>(TEvent @event, CancellationToken ct = default)
            where TEvent : class
        {
            lock (_events)
            {
                _events.Add(@event);
            }

            return Task.CompletedTask;
        }
    }

    public ValueTask DisposeAsync() => Host.DisposeAsync();
}
