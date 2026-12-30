using System.Text.Json.Serialization;
using Escalated.Data;
using Escalated.Models;
using Escalated.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Escalated.Authorization;
using Microsoft.AspNetCore.Authorization;
using Escalated.Widget;

namespace Escalated.Controllers.Admin;

[ApiController]
[Route("support/admin")]
[Authorize(Policy = EscalatedPolicies.Admin)]
public class AdminSettingsController : ControllerBase
{
    private readonly EscalatedDbContext _db;
    private readonly AuditLogService _auditLogService;
    private readonly SettingsService _settingsService;

    public AdminSettingsController(EscalatedDbContext db, AuditLogService auditLogService,
        SettingsService settingsService)
    {
        _db = db;
        _auditLogService = auditLogService;
        _settingsService = settingsService;
    }

    // --- Departments ---

    [HttpGet("departments")]
    public async Task<IActionResult> Departments()
    {
        var departments = await _db.Departments.OrderBy(d => d.Name).ToListAsync();
        return Ok(departments);
    }

    [HttpPost("departments")]
    public async Task<IActionResult> CreateDepartment([FromBody] Department dept)
    {
        if (await UnknownScheduleAsync(dept.BusinessScheduleId) is { } refused) return refused;
        dept.Slug = Department.GenerateSlug(dept.Name);
        dept.CreatedAt = DateTime.UtcNow;
        dept.UpdatedAt = DateTime.UtcNow;
        _db.Departments.Add(dept);
        await _db.SaveChangesAsync();
        return Ok(dept);
    }

    [HttpPut("departments/{id:int}")]
    public async Task<IActionResult> UpdateDepartment(int id, [FromBody] Department update)
    {
        var dept = await _db.Departments.FindAsync(id);
        if (dept == null) return NotFound();
        dept.Name = update.Name;
        dept.Description = update.Description;
        dept.IsActive = update.IsActive;
        dept.UpdatedAt = DateTime.UtcNow;
        _db.Departments.Update(dept);
        await _db.SaveChangesAsync();
        return Ok(dept);
    }

    [HttpDelete("departments/{id:int}")]
    public async Task<IActionResult> DeleteDepartment(int id)
    {
        var dept = await _db.Departments.FindAsync(id);
        if (dept == null) return NotFound();
        _db.Departments.Remove(dept);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    /// <summary>A 422 when a business schedule id names no schedule.</summary>
    private async Task<IActionResult?> UnknownScheduleAsync(int? scheduleId)
    {
        if (scheduleId is null || await _db.BusinessSchedules.AnyAsync(s => s.Id == scheduleId)) return null;
        return UnprocessableEntity(new { message = "The selected business schedule id is invalid.", errors = new { business_schedule_id = new[] { "invalid" } } });
    }

    // --- Tags ---

    [HttpGet("tags")]
    public async Task<IActionResult> Tags()
    {
        var tags = await _db.Tags.OrderBy(t => t.Name).ToListAsync();
        return Ok(tags);
    }

    [HttpPost("tags")]
    public async Task<IActionResult> CreateTag([FromBody] Tag tag)
    {
        tag.Slug = Tag.GenerateSlug(tag.Name);
        tag.CreatedAt = DateTime.UtcNow;
        tag.UpdatedAt = DateTime.UtcNow;
        _db.Tags.Add(tag);
        await _db.SaveChangesAsync();
        return Ok(tag);
    }

    [HttpDelete("tags/{id:int}")]
    public async Task<IActionResult> DeleteTag(int id)
    {
        var tag = await _db.Tags.FindAsync(id);
        if (tag == null) return NotFound();
        _db.Tags.Remove(tag);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // --- SLA Policies ---

    [HttpGet("sla-policies")]
    public async Task<IActionResult> SlaPolicies()
    {
        var policies = await _db.SlaPolicies.ToListAsync();
        return Ok(policies);
    }

    [HttpPost("sla-policies")]
    public async Task<IActionResult> CreateSlaPolicy([FromBody] SlaPolicy policy)
    {
        if (await UnknownScheduleAsync(policy.BusinessScheduleId) is { } refused) return refused;
        policy.CreatedAt = DateTime.UtcNow;
        policy.UpdatedAt = DateTime.UtcNow;
        _db.SlaPolicies.Add(policy);
        await _db.SaveChangesAsync();
        return Ok(policy);
    }

    [HttpPut("sla-policies/{id:int}")]
    public async Task<IActionResult> UpdateSlaPolicy(int id, [FromBody] SlaPolicy update)
    {
        var policy = await _db.SlaPolicies.FindAsync(id);
        if (policy == null) return NotFound();
        policy.Name = update.Name;
        policy.Description = update.Description;
        policy.FirstResponseHours = update.FirstResponseHours;
        policy.ResolutionHours = update.ResolutionHours;
        policy.BusinessHoursOnly = update.BusinessHoursOnly;
        policy.IsDefault = update.IsDefault;
        policy.IsActive = update.IsActive;
        policy.DepartmentId = update.DepartmentId;
        policy.TicketType = update.TicketType;
        policy.UpdatedAt = DateTime.UtcNow;
        _db.SlaPolicies.Update(policy);
        await _db.SaveChangesAsync();
        return Ok(policy);
    }

    // --- Escalation Rules ---

    [HttpGet("escalation-rules")]
    public async Task<IActionResult> EscalationRules()
    {
        var rules = await _db.EscalationRules.ToListAsync();
        return Ok(rules);
    }

    [HttpPost("escalation-rules")]
    public async Task<IActionResult> CreateEscalationRule([FromBody] EscalationRule rule)
    {
        rule.CreatedAt = DateTime.UtcNow;
        rule.UpdatedAt = DateTime.UtcNow;
        _db.EscalationRules.Add(rule);
        await _db.SaveChangesAsync();
        return Ok(rule);
    }

    [HttpPut("escalation-rules/{id:int}")]
    public async Task<IActionResult> UpdateEscalationRule(int id, [FromBody] EscalationRule update)
    {
        var rule = await _db.EscalationRules.FindAsync(id);
        if (rule == null) return NotFound();
        rule.Name = update.Name;
        rule.Description = update.Description;
        rule.Conditions = update.Conditions;
        rule.Actions = update.Actions;
        rule.IsActive = update.IsActive;
        rule.UpdatedAt = DateTime.UtcNow;
        _db.EscalationRules.Update(rule);
        await _db.SaveChangesAsync();
        return Ok(rule);
    }

    // --- Canned Responses ---

    [HttpGet("canned-responses")]
    public async Task<IActionResult> CannedResponses()
    {
        return Ok(await _db.CannedResponses.ToListAsync());
    }

    [HttpPost("canned-responses")]
    public async Task<IActionResult> CreateCannedResponse([FromBody] CannedResponse response)
    {
        response.CreatedAt = DateTime.UtcNow;
        response.UpdatedAt = DateTime.UtcNow;
        _db.CannedResponses.Add(response);
        await _db.SaveChangesAsync();
        return Ok(response);
    }

    // --- Macros ---

    [HttpGet("macros")]
    public async Task<IActionResult> Macros()
    {
        return Ok(await _db.Macros.OrderBy(m => m.Order).ToListAsync());
    }

    [HttpPost("macros")]
    public async Task<IActionResult> CreateMacro([FromBody] Macro macro)
    {
        macro.CreatedAt = DateTime.UtcNow;
        macro.UpdatedAt = DateTime.UtcNow;
        _db.Macros.Add(macro);
        await _db.SaveChangesAsync();
        return Ok(macro);
    }

    // --- Automations ---

    [HttpGet("automations")]
    public async Task<IActionResult> Automations()
    {
        return Ok(await _db.Automations.OrderBy(a => a.Position).ToListAsync());
    }

    [HttpPost("automations")]
    public async Task<IActionResult> CreateAutomation([FromBody] Automation automation)
    {
        automation.CreatedAt = DateTime.UtcNow;
        automation.UpdatedAt = DateTime.UtcNow;
        _db.Automations.Add(automation);
        await _db.SaveChangesAsync();
        return Ok(automation);
    }

    // --- Webhooks ---

    [HttpGet("webhooks")]
    public async Task<IActionResult> Webhooks()
    {
        return Ok(await _db.Webhooks.ToListAsync());
    }

    [HttpPost("webhooks")]
    public async Task<IActionResult> CreateWebhook([FromBody] CreateWebhookRequest request)
    {
        if (!WebhookDispatcher.IsSafeWebhookUrl(request.Url))
        {
            return BadRequest(new { error = "Webhook URL must be an absolute HTTP(S) URL that does not target a local or private address." });
        }

        // The response carries `has_secret`, never the secret (Webhook.Secret is [JsonIgnore]).
        var webhook = new Webhook
        {
            Url = request.Url,
            Secret = string.IsNullOrEmpty(request.Secret) ? null : request.Secret,
            Description = request.Description,
            Events = CanonicalWebhookEvents(request.Events ?? "[]"),
            Active = request.Active ?? true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        _db.Webhooks.Add(webhook);
        await _db.SaveChangesAsync();
        return Ok(webhook);
    }

    /// <summary>
    /// A subscription list with legacy names (ADR 2026-10-21) stored as their
    /// canonical names, duplicates dropped. A value that is not a JSON string
    /// array is kept as it was sent.
    /// </summary>
    private static string CanonicalWebhookEvents(string events)
    {
        try
        {
            var names = System.Text.Json.JsonSerializer.Deserialize<List<string>>(events);
            if (names is null) return events;
            return System.Text.Json.JsonSerializer.Serialize(
                names.Select(Escalated.Events.EventNames.Canonicalize).Distinct().ToList());
        }
        catch (System.Text.Json.JsonException)
        {
            return events;
        }
    }

    // --- API Tokens ---

    [HttpGet("api-tokens")]
    public async Task<IActionResult> ApiTokens()
    {
        return Ok(await _db.ApiTokens.Select(t => new
        {
            t.Id,
            t.Name,
            t.Abilities,
            t.LastUsedAt,
            t.ExpiresAt,
            t.CreatedAt
        }).ToListAsync());
    }

    [HttpPost("api-tokens")]
    public async Task<IActionResult> CreateApiToken([FromBody] CreateApiTokenRequest request)
    {
        // A token without an owner acts as nobody; one with an owner acts as them.
        if (request.TokenableId is { } owner && await ApiTokenOwner.RefusalAsync(HttpContext, owner, HttpContext.RequestAborted) is { } refusal)
            return UnprocessableEntity(new { message = refusal, errors = new { tokenableId = new[] { refusal } } });

        var plainToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var hash = Middleware.ApiTokenAuthMiddleware.ComputeSha256(plainToken);

        var token = new ApiToken
        {
            Name = request.Name,
            TokenHash = hash,
            Abilities = request.Abilities,
            TokenableType = request.TokenableType,
            TokenableId = request.TokenableId,
            ExpiresAt = request.ExpiresAt,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        _db.ApiTokens.Add(token);
        await _db.SaveChangesAsync();

        // Return the plain token only on creation
        return Ok(new { token.Id, token.Name, plainToken, token.Abilities, token.ExpiresAt });
    }

    [HttpDelete("api-tokens/{id:int}")]
    public async Task<IActionResult> DeleteApiToken(int id)
    {
        var token = await _db.ApiTokens.FindAsync(id);
        if (token == null) return NotFound();
        _db.ApiTokens.Remove(token);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // --- Roles ---

    [HttpGet("roles")]
    public async Task<IActionResult> Roles()
    {
        return Ok(await _db.Roles.Include(r => r.Permissions).ToListAsync());
    }

    [HttpPost("roles")]
    public async Task<IActionResult> CreateRole([FromBody] CreateRoleRequest request)
    {
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Length > 100)
            return UnprocessableEntity(new { message = "The name field is required and may not be greater than 100 characters.", errors = new { name = new[] { "invalid" } } });

        var lowered = name.ToLowerInvariant();
        if (await _db.Roles.AnyAsync(r => r.Name.ToLower() == lowered))
            return UnprocessableEntity(new { message = "A role with this name already exists.", errors = new { name = new[] { "taken" } } });

        // A distinct name can still slug onto an existing role ("Escalated Admin" and the
        // system escalated-admin role, or "A/B" and "A B"): suffix until it is free.
        var baseSlug = RoleSlug.From(name);
        var slug = baseSlug;
        for (var n = 2; await _db.Roles.AnyAsync(r => r.Slug == slug); n++)
            slug = $"{baseSlug[..Math.Min(baseSlug.Length, 90)]}-{n}";

        var now = DateTime.UtcNow;
        var role = new Role { Name = name, Slug = slug, Description = request.Description, CreatedAt = now, UpdatedAt = now };
        if (request.Permissions is { Count: > 0 } ids)
        {
            var permissions = await _db.Permissions.Where(p => ids.Contains(p.Id)).ToListAsync();
            if (permissions.Count != ids.Distinct().Count())
                return UnprocessableEntity(new { message = "One or more permissions do not exist.", errors = new { permissions = new[] { "invalid" } } });
            foreach (var permission in permissions) role.Permissions.Add(permission);
        }

        _db.Roles.Add(role);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Lost a race with a concurrent create of the same slug.
            return UnprocessableEntity(new { message = "A role with this name already exists.", errors = new { name = new[] { "taken" } } });
        }
        return Ok(new { role.Id, role.Name, role.Slug, role.Description, role.IsSystem, role.CreatedAt, role.UpdatedAt });
    }

    public sealed class CreateRoleRequest
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
        public List<int>? Permissions { get; set; }
    }

    // --- Audit Logs ---

    [HttpGet("audit-logs")]
    public async Task<IActionResult> AuditLogs([FromQuery] string? userId, [FromQuery] string? entityType,
        [FromQuery] int page = 1, [FromQuery] int perPage = 50)
    {
        var (items, total) = await _auditLogService.ListAsync(userId, entityType, null, page, perPage);
        return Ok(new { data = items, total, page, perPage });
    }

    // --- Settings ---

    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings()
    {
        var settings = await _settingsService.GetAllAsync();
        // Internal state, not a setting.
        settings.Remove(SchedulerHeartbeat.SettingKey);
        return Ok(settings);
    }

    /// <summary>
    /// Whether the recurring jobs are running: <c>{healthy, last_run_at, message, commands}</c>,
    /// the same object the admin pages send as their <c>scheduler</c> prop.
    /// </summary>
    [HttpGet("settings/scheduler")]
    public async Task<IActionResult> Scheduler([FromServices] SchedulerHeartbeat heartbeat, CancellationToken ct) =>
        Ok(await heartbeat.StatusAsync(ct));

    [HttpPost("settings")]
    public async Task<IActionResult> SaveSettings([FromBody] Dictionary<string, string?> settings)
    {
        // The sites allowed to embed the widget: every entry must be a bare
        // http(s) origin or a *. subdomain pattern. Saved normalised, one per line.
        if (settings.TryGetValue(WidgetOriginPolicy.SettingKey, out var origins))
        {
            var entries = WidgetOrigins.Split(origins).ToList();
            foreach (var entry in entries.Where(e => WidgetOrigins.NormalizePattern(e) is null))
            {
                ModelState.AddModelError(WidgetOriginPolicy.SettingKey,
                    $"\"{entry}\" is not a valid origin. Use scheme://host[:port] or https://*.example.com.");
            }

            if (!ModelState.IsValid)
            {
                return ValidationProblem(ModelState);
            }

            settings[WidgetOriginPolicy.SettingKey] = string.Join('\n', WidgetOrigins.Patterns(entries));
        }

        foreach (var (key, value) in settings)
        {
            await _settingsService.SetAsync(key, value);
        }
        return Ok(new { message = "Settings saved." });
    }

    // --- Custom Fields ---

    [HttpGet("custom-fields")]
    public async Task<IActionResult> CustomFields()
    {
        return Ok(await _db.CustomFields.OrderBy(f => f.Position).ToListAsync());
    }

    [HttpPost("custom-fields")]
    public async Task<IActionResult> CreateCustomField([FromBody] CustomField field)
    {
        field.Slug = await new CustomFieldService(_db).UniqueSlugAsync(field.Name);
        field.CreatedAt = DateTime.UtcNow;
        field.UpdatedAt = DateTime.UtcNow;
        _db.CustomFields.Add(field);
        await _db.SaveChangesAsync();
        return Ok(field);
    }

    // --- Business Schedules ---

    [HttpGet("business-hours")]
    public async Task<IActionResult> BusinessHours()
    {
        return Ok(await _db.BusinessSchedules.Include(b => b.Holidays).ToListAsync());
    }

    [HttpPost("business-hours")]
    public async Task<IActionResult> CreateBusinessSchedule([FromBody] BusinessSchedule schedule)
    {
        schedule.CreatedAt = DateTime.UtcNow;
        schedule.UpdatedAt = DateTime.UtcNow;
        _db.BusinessSchedules.Add(schedule);
        await _db.SaveChangesAsync();
        return Ok(schedule);
    }

    // --- Skills ---

    [HttpGet("skills")]
    public async Task<IActionResult> Skills()
    {
        return Ok(await _db.Skills.Include(s => s.AgentSkills).ToListAsync());
    }

    [HttpPost("skills")]
    public async Task<IActionResult> CreateSkill([FromBody] Skill skill)
    {
        skill.Slug = Skill.GenerateSlug(skill.Name);
        skill.CreatedAt = DateTime.UtcNow;
        skill.UpdatedAt = DateTime.UtcNow;
        _db.Skills.Add(skill);
        await _db.SaveChangesAsync();
        return Ok(skill);
    }

    // --- Capacity ---

    [HttpGet("capacity")]
    public async Task<IActionResult> Capacity([FromServices] CapacityService capacityService)
    {
        return Ok(await capacityService.GetAllCapacitiesAsync());
    }

    // --- Custom Objects ---

    [HttpGet("custom-objects")]
    public async Task<IActionResult> CustomObjects()
    {
        return Ok(await _db.CustomObjects.ToListAsync());
    }

    [HttpPost("custom-objects")]
    public async Task<IActionResult> CreateCustomObject([FromBody] CustomObject obj)
    {
        obj.Slug = obj.Name.ToLower().Replace(" ", "_");
        obj.CreatedAt = DateTime.UtcNow;
        obj.UpdatedAt = DateTime.UtcNow;
        _db.CustomObjects.Add(obj);
        await _db.SaveChangesAsync();
        return Ok(obj);
    }

    // --- Public-ticket guest policy ---
    //
    // Three keys back the policy that decides which identity a public
    // (unauthenticated) submission is attributed to:
    //   - guest_policy_mode              ∈ { unassigned, guest_user, prompt_signup }
    //   - guest_policy_user_id           int, required when mode = guest_user
    //   - guest_policy_signup_url_template  string, optional when mode = prompt_signup
    // Consumers (widget controller, inbound router) read via SettingsService
    // so admins can switch modes at runtime without a redeploy. Mirrors the
    // Symfony PublicTicketsSettingsController.

    private static readonly HashSet<string> GuestPolicyModes = new()
    {
        "unassigned",
        "guest_user",
        "prompt_signup",
    };

    [HttpGet("settings/public-tickets")]
    public async Task<IActionResult> GetPublicTicketsSettings(CancellationToken ct = default)
    {
        var mode = await _settingsService.GetAsync("guest_policy_mode", "unassigned", ct) ?? "unassigned";
        var userIdRaw = await _settingsService.GetAsync("guest_policy_user_id", "", ct) ?? "";
        var template = await _settingsService.GetAsync("guest_policy_signup_url_template", "", ct) ?? "";

        var userId = string.IsNullOrWhiteSpace(userIdRaw) ? null : userIdRaw.Trim();

        return Ok(new
        {
            guest_policy_mode = mode,
            guest_policy_user_id = userId,
            guest_policy_signup_url_template = template,
        });
    }

    [HttpPut("settings/public-tickets")]
    public async Task<IActionResult> UpdatePublicTicketsSettings(
        [FromBody] PublicTicketsSettingsRequest request,
        CancellationToken ct = default)
    {
        var mode = GuestPolicyModes.Contains(request.GuestPolicyMode ?? "")
            ? request.GuestPolicyMode!
            : "unassigned";

        await _settingsService.SetAsync("guest_policy_mode", mode, ct);

        // Clear the mode-specific fields we don't need so stale values
        // can't leak back into behavior after a mode switch.
        if (mode == "guest_user")
        {
            var userId = (request.GuestPolicyUserId ?? string.Empty).Trim();
            await _settingsService.SetAsync(
                "guest_policy_user_id",
                string.IsNullOrEmpty(userId) ? "" : userId,
                ct);
        }
        else
        {
            await _settingsService.SetAsync("guest_policy_user_id", "", ct);
        }

        if (mode == "prompt_signup")
        {
            var template = (request.GuestPolicySignupUrlTemplate ?? "").Trim();
            if (template.Length > 500) template = template.Substring(0, 500);
            await _settingsService.SetAsync("guest_policy_signup_url_template", template, ct);
        }
        else
        {
            await _settingsService.SetAsync("guest_policy_signup_url_template", "", ct);
        }

        return await GetPublicTicketsSettings(ct);
    }
}

public record PublicTicketsSettingsRequest(
    [property: JsonPropertyName("guest_policy_mode")] string? GuestPolicyMode,
    [property: JsonPropertyName("guest_policy_user_id")] string? GuestPolicyUserId,
    [property: JsonPropertyName("guest_policy_signup_url_template")] string? GuestPolicySignupUrlTemplate);

/// <summary>
/// A webhook as API clients create it. A request type rather than the model, because
/// the model never reads or writes its <c>Secret</c> as JSON.
/// </summary>
public sealed class CreateWebhookRequest
{
    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.MaxLength(2048)]
    public string Url { get; set; } = string.Empty;

    [System.ComponentModel.DataAnnotations.MaxLength(255)]
    public string? Secret { get; set; }

    [System.ComponentModel.DataAnnotations.MaxLength(100)]
    public string? Description { get; set; }

    /// <summary>JSON array of event names, as the model stores them.</summary>
    public string? Events { get; set; }

    public bool? Active { get; set; }
}

public record CreateApiTokenRequest(string Name, string? Abilities = null, string? TokenableType = null,
    int? TokenableId = null, DateTime? ExpiresAt = null);
