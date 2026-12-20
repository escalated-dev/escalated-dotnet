using System.Globalization;
using System.Text.Json;
using Escalated.Authorization;
using Escalated.Configuration;
using Escalated.Enums;
using Escalated.Data;
using Escalated.Models;
using Escalated.Services;
using Escalated.Ui;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Escalated.Controllers.Api;

[AllowAnonymous]
[TypeFilter(typeof(StaffTokenFilter), Order = -3000)]
[Route("support/api/v1")]
[EscalatedPrefixedRoute]
public sealed class StaffController(EscalatedDbContext db, TicketAccess access, AccessControl permissions,
    TicketService tickets, AssignmentService assignments, MacroService macros, UiPresenter ui, IUserDirectory directory) : ControllerBase
{
    private string Actor => access.UserId(User)!;
    private IActionResult Missing() => NotFound(new { message = "Ticket not found." });
    private IActionResult Invalid(string field) => UnprocessableEntity(new
    {
        message = "The given data was invalid.",
        errors = new Dictionary<string, string[]> { [field] = new[] { $"Invalid {field}." } }
    });

    private static string? Field(JsonElement input, string key) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(key, out var value)
        && value.ValueKind is JsonValueKind.Number or JsonValueKind.String ? value.ToString() : null;

    // The mobile API keeps accepting a JSON token on its original route.
    // Staff clients send only a bearer header.
    [AttributeUsage(AttributeTargets.Method)]
    private sealed class WithoutBodyAttribute : Attribute, Microsoft.AspNetCore.Mvc.ActionConstraints.IActionConstraint
    {
        public int Order => 0;
        public bool Accept(Microsoft.AspNetCore.Mvc.ActionConstraints.ActionConstraintContext context)
        {
            var request = context.RouteContext.HttpContext.Request;
            return !(request.ContentLength > 0) && !request.Headers.ContainsKey("Transfer-Encoding")
                && request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>()?.CanHaveBody != true;
        }
    }

    [HttpPost("auth/validate")]
    [WithoutBody]
    public async Task<IActionResult> Validate(CancellationToken ct)
    {
        var token = (ApiToken)HttpContext.Items["EscalatedApiToken"]!;
        return Ok(new
        {
            user = await ui.UserAsync(Actor, ct),
            abilities = UiPresenter.ParseJson(token.Abilities),
            is_agent = true,
            is_admin = token.HasAbility("admin") && await access.IsAdminAsync(User),
            token_name = token.Name,
            expires_at = Utc(token.ExpiresAt)
        });
    }

    [HttpGet("tickets")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        string? Param(string key) => Request.Query[key].FirstOrDefault();
        if (!int.TryParse(Param("per_page") ?? "15", out var size) || size is < 1 or > 100) return Invalid("per_page");
        if (!int.TryParse(Param("page") ?? "1", out var page) || page < 1 || (long)page * size > int.MaxValue) return Invalid("page");
        var query = tickets.Query().AsNoTracking();
        if (Param("status") is { } status)
        {
            var parsed = TicketStatusExtensions.Parse(status);
            if (parsed.ToValue() != status) return Invalid("status");
            query = query.Where(t => t.Status == parsed);
        }
        if (Param("priority") is { } priority)
        {
            var parsed = TicketPriorityExtensions.Parse(priority);
            if (parsed.ToValue() != priority) return Invalid("priority");
            query = query.Where(t => t.Priority == parsed);
        }
        if (Param("updated_since") is { } since)
        {
            if (!DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
                return Invalid("updated_since");
            query = query.Where(t => t.UpdatedAt >= date.UtcDateTime);
        }
        if (Param("department_id") is { } department)
        {
            if (!int.TryParse(department, out var id)) return Invalid("department_id");
            query = query.Where(t => t.DepartmentId == id);
        }
        if (Param("open") == "1") query = query.Where(t => t.Status != TicketStatus.Closed && t.Status != TicketStatus.Resolved);
        if (Param("unassigned") == "1") query = query.Where(t => t.AssignedTo == null);
        if (Param("assigned_to") is { } agent) query = query.Where(t => t.AssignedTo == agent);
        if (Param("ticket_type") is { } type) query = query.Where(t => t.TicketType == type);
        if (Param("sla_breached") == "1") query = query.Where(t => t.SlaFirstResponseBreached || t.SlaResolutionBreached);
        if (Param("following") == "1") query = query.Where(t => db.TicketFollowers.Any(f => f.TicketId == t.Id && f.UserId == Actor));
        if (Request.Query.TryGetValue("tag_ids[]", out var tags))
        {
            var ids = new HashSet<int>();
            foreach (var tag in tags)
                if (int.TryParse(tag, out var id)) ids.Add(id);
                else return Invalid("tag_ids");
            query = query.Where(t => db.TicketTags.Any(x => x.TicketId == t.Id && ids.Contains(x.TagId)));
        }
        if (Param("search") is { Length: > 0 } search)
            query = query.Where(t => t.Subject.Contains(search) || t.Reference.Contains(search) ||
                (t.Description != null && t.Description.Contains(search)) ||
                (t.GuestName != null && t.GuestName.Contains(search)) || (t.GuestEmail != null && t.GuestEmail.Contains(search)) ||
                (t.Contact != null && (t.Contact.Email.Contains(search) || (t.Contact.Name != null && t.Contact.Name.Contains(search)))));
        var total = await query.CountAsync(ct);
        var asc = Param("sort_dir") == "asc";
        IOrderedQueryable<Ticket> Sort<T>(System.Linq.Expressions.Expression<Func<Ticket, T>> field)
            => asc ? query.OrderBy(field) : query.OrderByDescending(field);
        var sorted = Param("sort_by") switch
        {
            "updated_at" => Sort(t => t.UpdatedAt),
            "priority" => Sort(t => t.Priority),
            "subject" => Sort(t => t.Subject),
            "reference" => Sort(t => t.Reference),
            "status" => Sort(t => t.Status),
            "assigned_to" => Sort(t => t.AssignedTo),
            "department_id" => Sort(t => t.DepartmentId),
            "resolved_at" => Sort(t => t.ResolvedAt),
            "closed_at" => Sort(t => t.ClosedAt),
            _ => Sort(t => t.CreatedAt)
        };
        var items = await sorted.ThenByDescending(t => t.Id).Skip((page - 1) * size).Take(size).Include(t => t.Contact).ToListAsync(ct);
        var data = await ui.TicketRowsAsync(items, ct);
        for (var i = 0; i < items.Count; i++) Decorate(data[i], items[i]);
        return Ok(new { data, meta = new { total, current_page = page, per_page = size, last_page = Math.Max(1, (int)Math.Ceiling((double)total / size)) } });
    }

    private static void Decorate(Dictionary<string, object?> row, Ticket t)
    {
        row["ticket_type"] ??= "question";
        NormalizeTimes(row);
        row["status_label"] = t.Status.Label();
        row["priority_label"] = t.Priority.Label();
        row["sla_breached"] = t.SlaFirstResponseBreached || t.SlaResolutionBreached;
        row["last_customer_reply_at"] = Utc(t.LastCustomerActivityAt);
        var person = row["requester"] as Dictionary<string, object?>;
        row["requester"] = new
        {
            kind = t.RequesterId != null ? "user" : t.Contact != null ? "contact" : "guest",
            id = t.RequesterId ?? t.ContactId?.ToString(CultureInfo.InvariantCulture),
            name = person?["name"] ?? t.Contact?.Name ?? "Guest",
            email = person?["email"] ?? t.Contact?.Email
        };
    }

    // SQLite and SQL Server return timestamps without the UTC kind.
    private static DateTime? Utc(DateTime? value) => value is DateTime date ? DateTime.SpecifyKind(date, DateTimeKind.Utc) : null;

    private static Dictionary<string, object?> NormalizeTimes(Dictionary<string, object?> row)
    {
        foreach (var (key, value) in row)
            if (value is DateTime date) row[key] = Utc(date);
        return row;
    }

    [HttpGet("tickets/{reference}")]
    public async Task<IActionResult> Show(string reference, CancellationToken ct)
    {
        var t = await tickets.Query().Include(x => x.Contact).Include(x => x.ChatSessions)
            .FirstOrDefaultAsync(x => x.Reference == reference, ct);
        return t == null ? Missing() : Ok(new { data = await Detail(t, ct) });
    }

    private async Task<Dictionary<string, object?>> Detail(Ticket t, CancellationToken ct)
    {
        var row = (await ui.TicketRowsAsync(new[] { t }, ct)).Single();
        Decorate(row, t);
        row["channel"] ??= "web";
        row["metadata"] = UiPresenter.ParseJson(t.Metadata);
        row["external_reference"] = row["metadata"] is JsonElement meta ? Field(meta, "external_reference") : null;
        row["sla"] = new
        {
            first_response_due_at = Utc(t.FirstResponseDueAt),
            first_response_at = Utc(t.FirstResponseAt),
            first_response_breached = t.SlaFirstResponseBreached,
            resolution_due_at = Utc(t.ResolutionDueAt),
            resolution_breached = t.SlaResolutionBreached
        };
        var followers = db.TicketFollowers.Where(f => f.TicketId == t.Id);
        row["is_following"] = await followers.AnyAsync(f => f.UserId == Actor, ct);
        row["followers_count"] = await followers.CountAsync(ct);
        row["custom_actions"] = Array.Empty<object>();
        var replies = new List<object>();
        foreach (var reply in await db.Replies.Where(r => r.TicketId == t.Id).OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).ToListAsync(ct))
            replies.Add(NormalizeTimes(await ui.ReplyAsync(reply, t, ct)));
        row["replies"] = replies;
        return row;
    }

    [HttpPost("tickets")]
    public async Task<IActionResult> Create([FromBody] JsonElement input, CancellationToken ct)
    {
        var subject = Field(input, "subject");
        var description = Field(input, "description");
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 255) return Invalid("subject");
        if (string.IsNullOrWhiteSpace(description) || description.Length > 65535) return Invalid("description");
        var type = Field(input, "ticket_type");
        if (type != null && !Ticket.ValidTypes.Contains(type)) return Invalid("ticket_type");
        var priority = Field(input, "priority") ?? "medium";
        var level = TicketPriorityExtensions.Parse(priority);
        if (level.ToValue() != priority) return Invalid("priority");
        int? department = null;
        if (Field(input, "department_id") is { } raw)
        {
            if (!int.TryParse(raw, out var id) || !await db.Departments.AnyAsync(d => d.Id == id && d.IsActive, ct)) return Invalid("department_id");
            department = id;
        }
        string? requester = Actor, name = null, email = null;
        if (input.TryGetProperty("requester", out var who))
        {
            requester = Field(who, "id");
            if (requester != null)
            {
                if (await directory.FindAsync(requester, ct) == null) return Invalid("requester");
            }
            else
            {
                name = Field(who, "name");
                email = Field(who, "email");
                if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || email is null || email.Length > 255 ||
                    !new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(email)) return Invalid("requester");
            }
        }
        var tags = new HashSet<int>();
        if (input.TryGetProperty("tags", out var ids))
        {
            if (ids.ValueKind != JsonValueKind.Array) return Invalid("tags");
            foreach (var value in ids.EnumerateArray())
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var id)) tags.Add(id);
                else return Invalid("tags");
            if (await db.Tags.CountAsync(tag => tags.Contains(tag.Id), ct) != tags.Count) return Invalid("tags");
        }
        var metadata = new Dictionary<string, object?>();
        if (input.TryGetProperty("metadata", out var meta) && meta.ValueKind != JsonValueKind.Null)
        {
            if (meta.ValueKind != JsonValueKind.Object) return Invalid("metadata");
            foreach (var p in meta.EnumerateObject()) metadata[p.Name] = p.Value;
        }
        if (Field(input, "external_reference") is { } reference)
        {
            if (reference.Length > 255) return Invalid("external_reference");
            metadata["external_reference"] = reference;
        }
        var t = await tickets.CreateAsync(subject, description, requester, requester == null ? null : "User", level,
            department, name, email, type, ct, metadata.Count == 0 ? null : JsonSerializer.Serialize(metadata));
        if (tags.Count > 0) await tickets.AddTagsAsync(t, tags.ToArray(), Actor, ct);
        return StatusCode(201, new { data = await Detail(t, ct) });
    }

    [HttpPatch("tickets/{reference}/status")]
    public async Task<IActionResult> Status(string reference, [FromBody] JsonElement input, CancellationToken ct)
    {
        var ticket = await tickets.FindByReferenceAsync(reference, ct);
        if (ticket == null) return Missing();
        var status = Field(input, "status");
        var next = TicketStatusExtensions.Parse(status ?? "");
        if (status != next.ToValue()) return Invalid("status");
        if (ticket.Status != next)
        {
            if (!ticket.Status.CanTransitionTo(next)) return Invalid("status");
            await tickets.ChangeStatusAsync(ticket, next, Actor, ct);
        }
        return Ok(new { message = "Status updated.", status });
    }

    [HttpPatch("tickets/{reference}/priority")]
    public async Task<IActionResult> Priority(string reference, [FromBody] JsonElement input, CancellationToken ct)
    {
        var ticket = await tickets.FindByReferenceAsync(reference, ct);
        if (ticket == null) return Missing();
        var priority = Field(input, "priority");
        var level = TicketPriorityExtensions.Parse(priority ?? "");
        if (priority != level.ToValue()) return Invalid("priority");
        if (ticket.Priority != level) await tickets.ChangePriorityAsync(ticket, level, Actor, ct);
        return Ok(new { message = "Priority updated.", priority });
    }

    [HttpPost("tickets/{reference}/reply")]
    public async Task<IActionResult> Reply(string reference, [FromBody] JsonElement input, CancellationToken ct)
    {
        var ticket = await tickets.FindByReferenceAsync(reference, ct);
        if (ticket == null) return Missing();
        var body = Field(input, "body");
        if (string.IsNullOrWhiteSpace(body) || body.Length > 65535) return Invalid("body");
        if (input.TryGetProperty("is_internal_note", out var note) && note.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return Invalid("is_internal_note");
        var reply = await tickets.AddReplyAsync(ticket, body, Actor, null, note.ValueKind == JsonValueKind.True, ct);
        return StatusCode(201, new { data = NormalizeTimes(await ui.ReplyAsync(reply, ticket, ct)) });
    }

    private async Task<bool> Eligible(string id, int ticket, CancellationToken ct)
    {
        var user = await access.PrincipalAsync(id);
        return (await access.IsAgentAsync(user) || await access.IsAdminAsync(user)) &&
            await access.AgentCanViewAsync(id, ticket, ct);
    }

    [HttpPost("tickets/{reference}/assign")]
    public async Task<IActionResult> Assign(string reference, [FromBody] JsonElement input, CancellationToken ct)
    {
        var ticket = await tickets.FindByReferenceAsync(reference, ct);
        if (ticket == null) return Missing();
        var agent = Field(input, "agent_id");
        if (string.IsNullOrWhiteSpace(agent) || !await Eligible(agent, ticket.Id, ct)) return Invalid("agent_id");
        await assignments.AssignAsync(ticket, agent, Actor, ct);
        return Ok(new { message = "Ticket assigned." });
    }

    [HttpDelete("tickets/{reference}")]
    public async Task<IActionResult> Delete(string reference, CancellationToken ct)
    {
        var ticket = await tickets.FindByReferenceAsync(reference, ct);
        if (ticket == null) return Missing();
        ticket.DeletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok(new { message = "Ticket deleted." });
    }

    [HttpGet("departments")]
    public async Task<IActionResult> Departments(CancellationToken ct) =>
        Ok(new
        {
            data = await db.Departments.Where(d => d.IsActive).OrderBy(d => d.Name)
            .Select(d => new { id = d.Id, name = d.Name, description = d.Description, is_active = d.IsActive }).ToListAsync(ct)
        });

    [HttpGet("agents")]
    public async Task<IActionResult> Agents(CancellationToken ct) => Ok(new { data = await ui.AgentOptionsAsync(ct) });

    [HttpGet("canned-responses")]
    public async Task<IActionResult> Canned(CancellationToken ct) =>
        Ok(new
        {
            data = await db.CannedResponses.Where(c => c.IsShared || c.CreatedBy == Actor).OrderBy(c => c.Title)
            .Select(c => new { id = c.Id, title = c.Title, body = c.Body, category = c.Category }).ToListAsync(ct)
        });

    private IQueryable<Macro> VisibleMacros => db.Macros.Where(m => m.IsShared || m.CreatedBy == Actor);

    [HttpGet("macros")]
    public async Task<IActionResult> Macros(CancellationToken ct)
    {
        var list = await VisibleMacros.OrderBy(m => m.Order).ToListAsync(ct);
        return Ok(new { data = list.Select(m => new { id = m.Id, name = m.Name, actions = UiPresenter.ParseJson(m.Actions), order = m.Order }) });
    }

    [HttpPost("tickets/{reference}/macro")]
    public async Task<IActionResult> ApplyMacro(string reference, [FromBody] JsonElement input, CancellationToken ct)
    {
        var ticket = await tickets.FindByReferenceAsync(reference, ct);
        if (ticket == null) return Missing();
        if (!int.TryParse(Field(input, "macro_id"), out var id)) return Invalid("macro_id");
        var macro = await VisibleMacros.FirstOrDefaultAsync(m => m.Id == id, ct);
        // Unknown, or neither shared nor the caller's: the same 404 either way.
        if (macro == null) return NotFound(new { message = "Macro not found." });
        var grants = await permissions.TokenPermissionsAsync(Actor, ct);
        var state = ticket.Status;
        if (UiPresenter.ParseJson(macro.Actions) is not JsonElement { ValueKind: JsonValueKind.Array } actions)
            return Invalid("macro_id");
        foreach (var action in actions.EnumerateArray())
        {
            var type = Field(action, "type");
            var value = Field(action, "value") ?? "";
            var needed = type switch
            {
                "status" when RoutePermissions.ClosingStatuses.Contains(value) => "ticket.close",
                "reply" => "reply.create",
                "note" => "reply.create_internal",
                "assign" => "ticket.assign",
                _ => "ticket.edit"
            };
            if (permissions.TokenPermissionsEnforced && grants?.Contains(needed) != true)
                return StatusCode(403, new { message = "This action is unauthorized." });
            if (type == "assign" && !await Eligible(value, ticket.Id, ct)) return Invalid("agent_id");
            if (type == "status")
            {
                var next = TicketStatusExtensions.Parse(value);
                if (value != next.ToValue() || (state != next && !state.CanTransitionTo(next))) return Invalid("status");
                state = next;
            }
        }
        await macros.ApplyAsync(macro, ticket, Actor, ct);
        return Ok(new { message = $"Macro \"{macro.Name}\" applied." });
    }
}
