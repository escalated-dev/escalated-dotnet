using System.Security.Cryptography;
using System.Text.Json;
using Escalated.Configuration;
using Escalated.Data;
using Escalated.Models;
using Escalated.Services.Newsletter;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NewsletterDelivery = Escalated.Models.Newsletter.NewsletterDelivery;
using NewsletterEntity = Escalated.Models.Newsletter.Newsletter;
using Escalated.Authorization;
using Microsoft.AspNetCore.Authorization;

namespace Escalated.Controllers.Newsletter;

[ApiController]
[NewsletterEnabled]
[Route("admin/newsletters")]
[Authorize(Policy = EscalatedPolicies.Admin)]
public class AdminNewsletterController : ControllerBase
{
    private readonly EscalatedDbContext _db;
    private readonly NewsletterPermissionService _permissions;
    private readonly NewsletterPlanner _planner;
    private readonly NewsletterRenderer _renderer;
    private readonly INewsletterEmailSender _sender;
    private readonly IOptions<EscalatedOptions> _options;

    public AdminNewsletterController(
        EscalatedDbContext db,
        NewsletterPermissionService permissions,
        NewsletterPlanner planner,
        NewsletterRenderer renderer,
        INewsletterEmailSender sender,
        IOptions<EscalatedOptions> options)
    {
        _db = db;
        _permissions = permissions;
        _planner = planner;
        _renderer = renderer;
        _sender = sender;
        _options = options;
    }

    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] string tab = "drafts", CancellationToken ct = default)
    {
        await _permissions.RequireAsync(HttpContext, "newsletters.manage", ct);
        var statuses = tab switch
        {
            "scheduled" => new[] { "scheduled", "sending", "paused" },
            "sent" => new[] { "sent", "failed" },
            _ => new[] { "draft" },
        };
        var newsletters = await _db.Newsletters
            .Include(n => n.TargetList)
            .Where(n => statuses.Contains(n.Status))
            .OrderByDescending(n => n.CreatedAt)
            .Take(50)
            .ToListAsync(ct);
        return NewsletterHttp.Inertia(this, "Escalated/Admin/Newsletters/Index", new { newsletters, tab });
    }

    [HttpGet("new")]
    public async Task<IActionResult> Create(CancellationToken ct = default)
    {
        await _permissions.RequireAsync(HttpContext, "newsletters.manage", ct);
        return NewsletterHttp.Inertia(this, "Escalated/Admin/Newsletters/Compose", await ComposePropsAsync(ct));
    }

    [HttpPost]
    public async Task<IActionResult> Store([FromBody] JsonElement body, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(HttpContext, "newsletters.manage", ct);
        var data = await ValidateFormAsync(body, ct);
        if (data.Status is "scheduled" or "sending")
        {
            await _permissions.RequireAsync(HttpContext, "newsletters.send", ct);
            if (!MailConfigured()) return BadRequest(new { from_email = "Outbound mail is not configured." });
        }

        data.CreatedBy = UserId();
        // Saved and planned together: a dispatch run in between would find nothing to send and mark it sent.
        // When the answer to the commit is lost, the ID tells whether it went through: never a second newsletter.
        var id = 0;
        await _db.SaveTogetherAsync(
            async token => id = await CreateAndPlanAsync(data, token),
            token => _db.Newsletters.AnyAsync(n => n.Id == id, token), ct);
        return NewsletterHttp.Redirect(this, $"/admin/newsletters/{id}");
    }

    private async Task<int> CreateAndPlanAsync(NewsletterEntity data, CancellationToken ct)
    {
        // Each attempt saves a copy of its own.
        var entity = new NewsletterEntity();
        _db.Entry(entity).CurrentValues.SetValues(data);
        _db.Newsletters.Add(entity);
        await _db.SaveChangesAsync(ct);
        if (entity.Status == "sending")
            await _planner.PlanAsync(entity, ct);
        return entity.Id;
    }

    [HttpPost("preview")]
    public async Task<IActionResult> Preview([FromBody] JsonElement body, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(HttpContext, "newsletters.manage", ct);
        var newsletter = new NewsletterEntity
        {
            Id = 0,
            Subject = NewsletterHttp.OptionalString(body, "subject", 998) ?? "",
            FromEmail = NewsletterHttp.Email(NewsletterHttp.OptionalString(body, "from_email", 320), "from_email")
                ?? "preview@example.test",
            Theme = NewsletterHttp.OptionalString(body, "theme", 64) ?? "default",
            BodyMarkdown = NewsletterHttp.OptionalString(body, "body_markdown"),
            TargetListId = NewsletterHttp.OptionalInt(body, "target_list_id") ?? 0,
        };
        var contact = new Contact { Id = 0, Email = "preview@example.test", Name = "Preview User" };
        var delivery = PreviewDelivery(newsletter, contact, "preview");
        return Ok(new { html = _renderer.Render(delivery, newsletter, contact) });
    }

    [HttpPost("test")]
    public async Task<IActionResult> Test([FromBody] JsonElement body, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(HttpContext, "newsletters.send", ct);
        var newsletter = await ValidateFormAsync(body, ct);
        var email = User.FindFirst("email")?.Value ?? newsletter.FromEmail;
        var contact = new Contact { Id = 0, Email = email, Name = User.Identity?.Name ?? "Tester" };
        var delivery = PreviewDelivery(newsletter, contact, GenerateToken());
        delivery.IsTest = true;
        var html = _renderer.Render(delivery, newsletter, contact);
        await _sender.SendAsync(delivery, html, ct);
        return Ok(new { ok = true });
    }

    [HttpGet("{newsletter:int}")]
    public async Task<IActionResult> Show(int newsletter, [FromQuery] string tab = "overview", [FromQuery] string? status = null, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(HttpContext, "newsletters.manage", ct);
        var entity = await FindNewsletterAsync(newsletter, ct);
        var query = _db.NewsletterDeliveries
            .Include(d => d.Contact)
            .Where(d => d.NewsletterId == entity.Id && !d.IsTest);
        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(d => d.Status == status);
        var deliveries = await query.OrderByDescending(d => d.Id).Take(100).ToListAsync(ct);
        return NewsletterHttp.Inertia(this, "Escalated/Admin/Newsletters/Show", new
        {
            newsletter = entity,
            deliveries,
            topClicks = Array.Empty<object>(),
            tab,
        });
    }

    [HttpGet("{newsletter:int}/edit")]
    public async Task<IActionResult> Edit(int newsletter, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(HttpContext, "newsletters.manage", ct);
        var entity = await FindNewsletterAsync(newsletter, ct);
        if (entity.Status is not ("draft" or "scheduled"))
            return UnprocessableEntity("Only drafts and scheduled newsletters can be edited");
        return NewsletterHttp.Inertia(this, "Escalated/Admin/Newsletters/Edit", new
        {
            compose = await ComposePropsAsync(ct),
            newsletter = entity,
        });
    }

    [HttpPut("{newsletter:int}")]
    public async Task<IActionResult> Update(int newsletter, [FromBody] JsonElement body, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(HttpContext, "newsletters.manage", ct);
        var entity = await FindNewsletterAsync(newsletter, ct);
        if (entity.Status is not ("draft" or "scheduled"))
            return UnprocessableEntity("Only drafts and scheduled newsletters can be edited");
        // What a scheduled newsletter says is what will be sent, whatever status the form asks for.
        if (entity.Status == "scheduled")
            await _permissions.RequireAsync(HttpContext, "newsletters.send", ct);
        var data = await ValidateFormAsync(body, ct);
        if (data.Status is "scheduled" or "sending")
            await _permissions.RequireAsync(HttpContext, "newsletters.send", ct);

        // Saved and planned together, and only if the newsletter is still what was checked above:
        // the dispatcher may have started sending it meanwhile.
        var status = entity.Status;
        var saved = false;
        var stamp = DateTime.UtcNow;
        stamp = stamp.AddTicks(-(stamp.Ticks % TimeSpan.TicksPerMicrosecond)); // what every database keeps
        string? planned = null;
        try
        {
            await _db.SaveTogetherAsync(
                async token =>
                {
                    saved = await SaveAndPlanAsync(newsletter, status, data, stamp, token);
                    planned = _db.ChangeTracker.Entries<NewsletterDelivery>().Where(e => e.Entity.NewsletterId == newsletter)
                        .Select(e => e.Entity.TrackingToken).FirstOrDefault();
                },
                // Whether a commit without an answer went through: by a delivery it planned, or by its time.
                token => planned is not null
                    ? _db.NewsletterDeliveries.AnyAsync(d => d.TrackingToken == planned, token)
                    : _db.Newsletters.AnyAsync(n => n.Id == newsletter && n.UpdatedAt == stamp, token), ct);
        }
        catch
        {
            // Or the caller's next save would make the change that failed.
            _db.Entry(entity).State = EntityState.Detached;
            throw;
        }

        return saved
            ? NewsletterHttp.Redirect(this, $"/admin/newsletters/{newsletter}")
            : UnprocessableEntity("Only drafts and scheduled newsletters can be edited");
    }

    private async Task<bool> SaveAndPlanAsync(int newsletter, string status, NewsletterEntity data, DateTime stamp, CancellationToken ct)
    {
        if (await _db.Newsletters.Where(n => n.Id == newsletter && n.Status == status)
                .ExecuteUpdateAsync(set => set.SetProperty(n => n.UpdatedAt, stamp), ct) == 0)
            return false;

        // Each attempt starts from the database: the context holds what was read before.
        var entity = await FindNewsletterAsync(newsletter, ct);
        await _db.Entry(entity).ReloadAsync(ct);
        entity.Subject = data.Subject;
        entity.FromEmail = data.FromEmail;
        entity.FromName = data.FromName;
        entity.ReplyTo = data.ReplyTo;
        entity.TargetListId = data.TargetListId;
        entity.TemplateId = data.TemplateId;
        entity.Theme = data.Theme;
        entity.BodyMarkdown = data.BodyMarkdown;
        entity.Status = data.Status;
        entity.ScheduledAt = data.ScheduledAt;
        entity.UpdatedAt = stamp;
        await _db.SaveChangesAsync(ct);

        if (entity.Status == "sending")
            await _planner.PlanAsync(entity, ct);
        return true;
    }

    [HttpDelete("{newsletter:int}")]
    public async Task<IActionResult> Destroy(int newsletter, CancellationToken ct = default)
    {
        await _permissions.RequireAsync(HttpContext, "newsletters.manage", ct);
        var entity = await FindNewsletterAsync(newsletter, ct);
        // Asked in the delete itself: sending may start after it was read.
        if (await _db.Newsletters.Where(n => n.Id == entity.Id && n.Status == "draft").ExecuteDeleteAsync(ct) == 0)
            return UnprocessableEntity("Only drafts can be deleted");
        return NewsletterHttp.Redirect(this, "/admin/newsletters");
    }

    private async Task<object> ComposePropsAsync(CancellationToken ct)
    {
        var lists = await _db.NewsletterLists
            .Select(l => new
            {
                l.Id,
                l.Name,
                member_count = _db.NewsletterListMembers.Count(m => m.ListId == l.Id),
            })
            .ToListAsync(ct);

        return new
        {
            lists,
            templates = await _db.NewsletterTemplates.Select(t => new { t.Id, t.Name }).ToListAsync(ct),
            themes = DiscoverThemes(),
            mailConfigured = MailConfigured(),
            canSend = true,
            defaultFromEmail = _options.Value.Newsletters.DefaultFrom,
            defaultReplyTo = _options.Value.Newsletters.DefaultReplyTo,
            defaultTheme = _options.Value.Newsletters.DefaultTheme,
        };
    }

    private async Task<NewsletterEntity> ValidateFormAsync(JsonElement body, CancellationToken ct)
    {
        var targetListId = NewsletterHttp.RequiredInt(body, "target_list_id");
        if (!await _db.NewsletterLists.AnyAsync(l => l.Id == targetListId, ct))
            throw new InvalidOperationException("target_list_id does not exist");

        var templateId = NewsletterHttp.OptionalInt(body, "template_id");
        if (templateId is not null && !await _db.NewsletterTemplates.AnyAsync(t => t.Id == templateId, ct))
            throw new InvalidOperationException("template_id does not exist");

        return new NewsletterEntity
        {
            Subject = NewsletterHttp.RequiredString(body, "subject", 998),
            FromEmail = NewsletterHttp.Email(NewsletterHttp.RequiredString(body, "from_email", 320), "from_email", true)!,
            FromName = NewsletterHttp.OptionalString(body, "from_name", 255),
            ReplyTo = NewsletterHttp.Email(NewsletterHttp.OptionalString(body, "reply_to", 320), "reply_to"),
            TargetListId = targetListId,
            TemplateId = templateId,
            Theme = NewsletterHttp.OptionalString(body, "theme", 64),
            BodyMarkdown = NewsletterHttp.OptionalString(body, "body_markdown"),
            Status = NewsletterHttp.OneOf(NewsletterHttp.OptionalString(body, "status") ?? "draft", "status", "draft", "scheduled", "sending"),
            ScheduledAt = NewsletterHttp.OptionalFutureDate(body, "scheduled_at"),
        };
    }

    private async Task<NewsletterEntity> FindNewsletterAsync(int id, CancellationToken ct) =>
        await _db.Newsletters
            .Include(n => n.TargetList)
            .Include(n => n.Template)
            .SingleOrDefaultAsync(n => n.Id == id, ct)
        ?? throw new InvalidOperationException($"Newsletter #{id} not found");

    private bool MailConfigured() => _options.Value.Newsletters.DefaultFrom is not null;

    private string? UserId() => this.CurrentUserId();

    private static NewsletterDelivery PreviewDelivery(NewsletterEntity newsletter, Contact contact, string token) => new()
    {
        NewsletterId = newsletter.Id,
        ContactId = contact.Id,
        EmailAtSend = contact.Email,
        Status = "pending",
        TrackingToken = token,
        Newsletter = newsletter,
        Contact = contact,
    };

    private static string GenerateToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();

    private string[] DiscoverThemes()
    {
        var dir = _options.Value.Newsletters.ThemesDir;
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            return Directory.GetFiles(dir, "*.html").Select(f => Path.GetFileNameWithoutExtension(f)).ToArray();
        return ["default", "branded"];
    }
}
