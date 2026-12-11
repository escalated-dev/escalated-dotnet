using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Escalated.Authorization;
using Escalated.Configuration;
using Escalated.Data;
using Escalated.Models;
using Escalated.Services;
using Escalated.Services.Ai;
using Escalated.Ui;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Escalated.Controllers.Ui;

/// <summary>
/// Admin, Settings, AI assist (<c>Escalated/Admin/Settings/AiAssist</c>), with
/// escalated-laravel's routes, props, validation and messages
/// (<c>Admin/AiAssistSettingsController</c>): the settings, the provider
/// connections, a connection test, the model list and the usage table. API keys
/// are sealed and never sent back; the page learns only <c>api_key_set</c>. A saved
/// key is never sent to a different scheme, host or port unless it is typed again.
/// </summary>
[Route("support/admin/settings/ai")]
[Authorize(Policy = EscalatedPolicies.Admin)]
[EscalatedPage]
public class AdminAiAssistSettingsController : ControllerBase
{
    public const int UsageLimit = 100;
    private const string KeyAgain = "Enter the API key again when you change the server it is sent to.";

    private readonly EscalatedDbContext _db;
    private readonly AiSettings _settings;
    private readonly AiDrivers _drivers;
    private readonly AiSecrets _secrets;
    private readonly IUserDirectory _users;
    private readonly EscalatedOptions _options;

    public AdminAiAssistSettingsController(EscalatedDbContext db, AiSettings settings, AiDrivers drivers, AiSecrets secrets,
        IUserDirectory users, IOptions<EscalatedOptions> options)
    {
        _db = db;
        _settings = settings;
        _drivers = drivers;
        _secrets = secrets;
        _users = users;
        _options = options.Value;
    }

    private string Page => EscalatedEmbed.AdminBase(_options) + "/settings/ai";

    /// <summary><c>escalated.admin.settings.ai</c>.</summary>
    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var connections = await _db.AiConnections.AsNoTracking().OrderBy(c => c.Id).ToListAsync(ct);
        return UiResults.Render("Escalated/Admin/Settings/AiAssist", new
        {
            settings = await _settings.AllAsync(ct),
            connections = connections.Select(AdminRow).ToList(),
            drivers = AiDrivers.Names,
            usage = await UsageRowsAsync(ct),
        });
    }

    /// <summary><c>escalated.admin.settings.ai.update</c>.</summary>
    [HttpPost("")]
    public async Task<IActionResult> Update(CancellationToken ct)
    {
        var input = await UiInput.ReadAsync(Request, ct);
        var errors = new Dictionary<string, string>();
        var values = new Dictionary<string, object?>();

        foreach (var key in AiSettings.BoolKeys)
        {
            if (!input.Has(key)) continue;
            var flag = Bool(input.String(key));
            if (flag is null) errors[key] = $"The {Label(key)} field must be true or false.";
            else values[key] = flag.Value;
        }

        if (input.Has("ai_default_connection_id"))
        {
            var raw = input.String("ai_default_connection_id");
            if (raw is null) values["ai_default_connection_id"] = null;
            else if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) values["ai_default_connection_id"] = id;
            else errors["ai_default_connection_id"] = "The ai default connection id field must be an integer.";
        }

        if (input.Has("ai_instructions"))
        {
            var instructions = input.String("ai_instructions") ?? string.Empty;
            if (instructions.Length > 5000) errors["ai_instructions"] = "The ai instructions field must not be greater than 5000 characters.";
            else values["ai_instructions"] = instructions;
        }

        IntegerSetting(input, "ai_max_output_tokens", 50, 32000, values, errors);
        IntegerSetting(input, "ai_requests_per_minute", 1, 600, values, errors);

        if (input.Has("ai_temperature"))
        {
            var raw = input.String("ai_temperature");
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var temperature))
                errors["ai_temperature"] = "The ai temperature field must be a number.";
            else if (temperature < 0) errors["ai_temperature"] = "The ai temperature field must be at least 0.";
            else if (temperature > 2) errors["ai_temperature"] = "The ai temperature field must not be greater than 2.";
            else values["ai_temperature"] = temperature;
        }

        if (errors.Count > 0) return UiResults.Back(HttpContext, Page, errors: errors);

        if (values.GetValueOrDefault("ai_default_connection_id") is int defaultId
            && !await _db.AiConnections.AnyAsync(c => c.Id == defaultId, ct))
        {
            return UiResults.Back(HttpContext, Page, errors: new Dictionary<string, string> { ["ai_default_connection_id"] = "Choose one of the connections below." });
        }

        if (values.GetValueOrDefault("ai_enabled") is true && !await _db.AiConnections.AnyAsync(c => c.IsActive, ct))
        {
            return UiResults.Back(HttpContext, Page, errors: new Dictionary<string, string> { ["ai_enabled"] = "Add an active connection before turning AI assist on." });
        }

        await _settings.SaveAsync(values, ct);
        return UiResults.Back(HttpContext, Page, success: "AI assist settings updated.");
    }

    /// <summary><c>escalated.admin.settings.ai.connections.store</c>.</summary>
    [HttpPost("connections")]
    public async Task<IActionResult> StoreConnection(CancellationToken ct)
    {
        var input = await UiInput.ReadAsync(Request, ct);
        var (data, errors) = ValidateConnection(input);
        if (errors.Count > 0) return UiResults.Back(HttpContext, Page, errors: errors);

        var connection = new AiConnection();
        Fill(connection, data!);
        connection.ApiKey = _secrets.Seal(KeyFrom(input));
        _db.AiConnections.Add(connection);
        await _db.SaveChangesAsync(ct);

        return UiResults.Back(HttpContext, Page, success: "Connection added.");
    }

    /// <summary><c>escalated.admin.settings.ai.connections.update</c>.</summary>
    [HttpPut("connections/{id:int}")]
    public async Task<IActionResult> UpdateConnection(int id, CancellationToken ct)
    {
        var connection = await _db.AiConnections.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (connection is null) return NotFound();

        var input = await UiInput.ReadAsync(Request, ct);
        var (data, errors) = ValidateConnection(input);
        if (errors.Count > 0) return UiResults.Back(HttpContext, Page, errors: errors);

        var savedBaseUrl = connection.BaseUrl;
        Fill(connection, data!);
        var key = KeyFrom(input);
        if (input.Bool("clear_api_key"))
        {
            connection.ApiKey = null;
        }
        else if (key.Length > 0)
        {
            connection.ApiKey = _secrets.Seal(key);
        }
        else if (!string.IsNullOrEmpty(connection.ApiKey) && MovesKey(savedBaseUrl, connection.BaseUrl))
        {
            return UiResults.Back(HttpContext, Page, errors: new Dictionary<string, string> { ["api_key"] = KeyAgain });
        }

        connection.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return UiResults.Back(HttpContext, Page, success: "Connection updated.");
    }

    /// <summary><c>escalated.admin.settings.ai.connections.destroy</c>; clears the default when it was this one.</summary>
    [HttpDelete("connections/{id:int}")]
    public async Task<IActionResult> DestroyConnection(int id, CancellationToken ct)
    {
        var connection = await _db.AiConnections.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (connection is null) return NotFound();

        if (await _settings.DefaultConnectionIdAsync(ct) == connection.Id)
        {
            await _settings.SaveAsync(new Dictionary<string, object?> { ["ai_default_connection_id"] = null }, ct);
        }

        _db.AiConnections.Remove(connection);
        await _db.SaveChangesAsync(ct);
        return UiResults.Back(HttpContext, Page, success: "Connection deleted.");
    }

    /// <summary><c>escalated.admin.settings.ai.test</c>: one short request, not logged.</summary>
    [HttpPost("test")]
    public async Task<IActionResult> Test(CancellationToken ct)
    {
        var (connection, apiKey, failure) = await ConnectionFromRequestAsync(requireModel: true, ct);
        if (failure is not null) return failure;

        var clock = Stopwatch.StartNew();
        AiResult result;
        try
        {
            result = await _drivers.For(connection!).CompleteAsync(
                connection!,
                apiKey,
                "You are checking that an API connection works. Answer with the single word OK.",
                "Reply with OK.",
                Math.Max(16, Math.Min(200, await _settings.IntAsync("ai_max_output_tokens", ct))),
                await _settings.DoubleAsync("ai_temperature", ct),
                ct);
        }
        catch (AiProviderException e)
        {
            return Ok(new { ok = false, message = e.Message });
        }

        return Ok(new
        {
            ok = true,
            message = $"Connected. The model answered in {clock.ElapsedMilliseconds} ms.",
            model = result.Model ?? connection!.Model,
        });
    }

    /// <summary><c>escalated.admin.settings.ai.models</c>: <c>{models}</c>, or 422 <c>{message}</c>.</summary>
    [HttpPost("models")]
    public async Task<IActionResult> Models(CancellationToken ct)
    {
        var (connection, apiKey, failure) = await ConnectionFromRequestAsync(requireModel: false, ct);
        if (failure is not null) return failure;

        try
        {
            return Ok(new { models = await _drivers.For(connection!).ModelsAsync(connection!, apiKey, ct) });
        }
        catch (AiProviderException e)
        {
            return UnprocessableEntity(new { message = e.Message });
        }
    }

    /// <summary><c>escalated.admin.settings.ai.usage</c>: <c>{data}</c>, the last 100 requests without their text.</summary>
    [HttpGet("usage")]
    public async Task<IActionResult> Usage(CancellationToken ct) => Ok(new { data = await UsageRowsAsync(ct) });

    private async Task<List<Dictionary<string, object?>>> UsageRowsAsync(CancellationToken ct)
    {
        var rows = await _db.AiRequests.AsNoTracking().OrderByDescending(r => r.Id).Take(UsageLimit).ToListAsync(ct);
        var connectionIds = rows.Where(r => r.AiConnectionId is not null).Select(r => r.AiConnectionId!.Value).Distinct().ToList();
        var connectionNames = await _db.AiConnections.AsNoTracking().Where(c => connectionIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Name, ct);
        var agents = new Dictionary<string, string>();
        foreach (var userId in rows.Select(r => r.UserId).OfType<string>().Distinct())
        {
            var name = (await _users.FindAsync(userId, ct))?.Name;
            agents[userId] = string.IsNullOrWhiteSpace(name) ? "#" + userId : name;
        }

        return rows.Select(row => new Dictionary<string, object?>
        {
            ["id"] = row.Id,
            ["created_at"] = DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc),
            ["agent"] = row.UserId is null ? null : agents[row.UserId],
            ["feature"] = row.Feature,
            ["connection"] = row.AiConnectionId is { } connectionId ? connectionNames.GetValueOrDefault(connectionId) : null,
            ["model"] = row.Model,
            ["input_tokens"] = row.InputTokens,
            ["output_tokens"] = row.OutputTokens,
            ["duration_ms"] = row.DurationMs,
            ["status"] = row.Status,
            ["error"] = row.Error,
        }).ToList();
    }

    private static Dictionary<string, object?> AdminRow(AiConnection connection) => new()
    {
        ["id"] = connection.Id,
        ["name"] = connection.Name,
        ["driver"] = connection.Driver,
        ["base_url"] = connection.BaseUrl,
        ["model"] = connection.Model,
        ["is_active"] = connection.IsActive,
        ["api_key_set"] = !string.IsNullOrEmpty(connection.ApiKey),
    };

    private sealed record ConnectionInput(string Name, string Driver, string BaseUrl, string Model, bool IsActive);

    private static (ConnectionInput? Data, Dictionary<string, string> Errors) ValidateConnection(UiInput input)
    {
        var errors = new Dictionary<string, string>();

        var name = input.String("name");
        if (name is null) errors["name"] = "The name field is required.";
        else if (name.Length > 100) errors["name"] = "The name field must not be greater than 100 characters.";

        var driver = input.String("driver");
        if (driver is null) errors["driver"] = "The driver field is required.";
        else if (!AiDrivers.Names.Contains(driver)) errors["driver"] = "The selected driver is invalid.";

        var baseUrl = input.String("base_url");
        if (baseUrl is null) errors["base_url"] = "The base url field is required.";
        else if (baseUrl.Length > 500) errors["base_url"] = "The base url field must not be greater than 500 characters.";
        else if (!IsHttpUrl(baseUrl)) errors["base_url"] = "The base url field must be a valid URL.";

        if (input.String("api_key") is { Length: > 2000 }) errors["api_key"] = "The api key field must not be greater than 2000 characters.";

        var model = input.String("model");
        if (model is null) errors["model"] = "The model field is required.";
        else if (model.Length > 200) errors["model"] = "The model field must not be greater than 200 characters.";

        bool? active = true;
        if (input.Has("is_active"))
        {
            active = Bool(input.String("is_active"));
            if (active is null) errors["is_active"] = "The is active field must be true or false.";
        }

        if (errors.Count > 0) return (null, errors);
        return (new ConnectionInput(name!, driver!, baseUrl!.TrimEnd('/'), model!.Trim(), active!.Value), errors);
    }

    private static void Fill(AiConnection connection, ConnectionInput data)
    {
        connection.Name = data.Name;
        connection.Driver = data.Driver;
        connection.BaseUrl = data.BaseUrl;
        connection.Model = data.Model;
        connection.IsActive = data.IsActive;
    }

    /// <summary>
    /// The connection a test or model list runs against: a saved one with the form's
    /// changes on top, or the form alone. A blank key uses the saved key, unless the
    /// form moved the connection to another server.
    /// </summary>
    private async Task<(AiConnection? Connection, string? ApiKey, IActionResult? Failure)> ConnectionFromRequestAsync(bool requireModel, CancellationToken ct)
    {
        var input = await UiInput.ReadAsync(Request, ct);
        var errors = new Dictionary<string, string[]>();
        int? connectionId = null;
        if (input.String("connection_id") is { } rawId)
        {
            if (int.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) connectionId = parsed;
            else errors["connection_id"] = new[] { "The connection id field must be an integer." };
        }

        var driver = input.String("driver");
        if (driver is null && connectionId is null && !errors.ContainsKey("connection_id")) errors["driver"] = new[] { "The driver field is required when connection id is not present." };
        else if (driver is not null && !AiDrivers.Names.Contains(driver)) errors["driver"] = new[] { "The selected driver is invalid." };

        var baseUrl = input.String("base_url");
        if (baseUrl is null && connectionId is null && !errors.ContainsKey("connection_id")) errors["base_url"] = new[] { "The base url field is required when connection id is not present." };
        else if (baseUrl is { Length: > 500 }) errors["base_url"] = new[] { "The base url field must not be greater than 500 characters." };
        else if (baseUrl is not null && !IsHttpUrl(baseUrl)) errors["base_url"] = new[] { "The base url field must be a valid URL." };

        if (input.String("api_key") is { Length: > 2000 }) errors["api_key"] = new[] { "The api key field must not be greater than 2000 characters." };

        var model = input.String("model");
        if (requireModel && model is null && connectionId is null && !errors.ContainsKey("connection_id")) errors["model"] = new[] { "The model field is required when connection id is not present." };
        else if (model is { Length: > 200 }) errors["model"] = new[] { "The model field must not be greater than 200 characters." };

        if (errors.Count > 0) return (null, null, UnprocessableEntity(new { message = errors.First().Value[0], errors }));

        AiConnection? saved = null;
        if (connectionId is not null)
        {
            saved = await _db.AiConnections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == connectionId, ct);
            if (saved is null) return (null, null, NotFound());
        }

        var connection = saved is null
            ? new AiConnection()
            : new AiConnection { Id = saved.Id, Name = saved.Name, Driver = saved.Driver, BaseUrl = saved.BaseUrl, Model = saved.Model, IsActive = saved.IsActive };
        if (driver is not null) connection.Driver = driver.Trim();
        if (baseUrl is not null) connection.BaseUrl = baseUrl.TrimEnd('/');
        if (model is not null) connection.Model = model.Trim();

        string? apiKey = KeyFrom(input);
        if (apiKey.Length == 0)
        {
            apiKey = null;
            if (saved is not null && !string.IsNullOrEmpty(saved.ApiKey))
            {
                if (MovesKey(saved.BaseUrl, connection.BaseUrl)) return (null, null, UnprocessableEntity(new { message = KeyAgain }));
                apiKey = _secrets.Open(saved.ApiKey);
            }
        }

        if (requireModel && string.IsNullOrWhiteSpace(connection.Model))
        {
            return (null, null, UnprocessableEntity(new { message = "Enter a model first." }));
        }

        return (connection, apiKey, null);
    }

    /// <summary>The typed key, or empty for none, blank or the page's mask (keep the saved key).</summary>
    private static string KeyFrom(UiInput input)
    {
        var key = (input.String("api_key") ?? string.Empty).Trim();
        return IsMasked(key) ? string.Empty : key;
    }

    /// <summary>The settings pages' placeholder for a stored secret, also the older <c>abc*****</c> form.</summary>
    private static bool IsMasked(string value) => value.Length > 0 && Regex.IsMatch(value, @"^.{0,3}\*{3,}$");

    private static bool MovesKey(string? from, string? to) => Origin(from) != Origin(to);

    private static string Origin(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return string.Empty;
        var port = uri.IsDefaultPort && !HasExplicitPort(url!) ? string.Empty : uri.Port.ToString(CultureInfo.InvariantCulture);
        return $"{uri.Scheme}://{uri.Host}:{port}".ToLowerInvariant();
    }

    private static bool HasExplicitPort(string url) => Regex.IsMatch(url, @"^[a-z][a-z0-9+.-]*://[^/?#]*:\d+", RegexOptions.IgnoreCase);

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.Host.Length > 0;

    private static void IntegerSetting(UiInput input, string key, int min, int max, Dictionary<string, object?> values, Dictionary<string, string> errors)
    {
        if (!input.Has(key)) return;
        var raw = input.String(key);
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) errors[key] = $"The {Label(key)} field must be an integer.";
        else if (number < min) errors[key] = $"The {Label(key)} field must be at least {min}.";
        else if (number > max) errors[key] = $"The {Label(key)} field must not be greater than {max}.";
        else values[key] = number;
    }

    private static bool? Bool(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "1" or "true" => true,
        "0" or "false" => false,
        _ => null,
    };

    private static string Label(string key) => key.Replace('_', ' ');
}
