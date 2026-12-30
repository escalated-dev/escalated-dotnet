using System.Text.RegularExpressions;
using Escalated.Data;
using Escalated.Enums;
using Escalated.Services.Email.Inbound;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Escalated.Services;

/// <summary>What one purge run deleted, or on a dry run would delete.</summary>
public sealed record RetentionPurgeReport(
    bool DryRun,
    bool Force,
    int ClosedTickets,
    int Attachments,
    int AuditLogs,
    int GraceExpiredTickets,
    int GuestVerifications);

/// <summary>
/// Applies the data retention settings the admin Data retention page saves
/// (<c>retention_closed_tickets</c>, <c>retention_attachments</c>,
/// <c>retention_audit_logs</c>), as escalated-laravel's
/// <c>escalated:purge-expired</c>. Each period defaults to <c>never</c>, which
/// purges nothing.
///
/// <para>Closed tickets past their period are soft-deleted (<c>DeletedAt</c>);
/// with <c>force</c> they are deleted outright. Soft-deleted tickets older than
/// the 30-day grace period are deleted outright, and the text of the emails that
/// opened or answered them is cleared. Attachments and audit log rows past their
/// periods are deleted. An attachment goes with its file
/// (<see cref="IAttachmentStorage.DeleteAsync"/>), unless another attachment uses
/// the same file. Expired guest verification codes are deleted.</para>
/// </summary>
public class DataRetentionService
{
    /// <summary>How long a soft-deleted ticket is kept before it is deleted for good.</summary>
    public static readonly TimeSpan GracePeriod = TimeSpan.FromDays(30);

    private const int Batch = 200;

    /// <summary>The <c>AttachableId</c> of an attachment whose ticket was purged and whose file is still to be deleted.</summary>
    private const int Detached = 0;

    private static readonly Dictionary<string, int> DaysMap = new(StringComparer.Ordinal)
    {
        ["90_days"] = 90,
        ["180_days"] = 180,
        ["365_days"] = 365,
        ["1_year"] = 365,
        ["2_years"] = 730,
        ["3_years"] = 1095,
        ["5_years"] = 1825,
    };

    private readonly EscalatedDbContext _db;
    private readonly SettingsService _settings;
    private readonly Lazy<IAttachmentStorage?> _storage;
    private readonly ILogger<DataRetentionService>? _logger;

    public DataRetentionService(EscalatedDbContext db, SettingsService settings, IAttachmentStorage? storage = null,
        ILogger<DataRetentionService>? logger = null)
        : this(db, settings, new Lazy<IAttachmentStorage?>(storage), logger)
    {
    }

    /// <summary>Opens the storage only when a purge has files to delete: the local one creates its folder.</summary>
    internal DataRetentionService(EscalatedDbContext db, SettingsService settings, Lazy<IAttachmentStorage?> storage,
        ILogger<DataRetentionService>? logger)
    {
        _db = db;
        _settings = settings;
        _storage = storage;
        _logger = logger;
    }

    /// <summary>The period in days for a setting value; null for <c>never</c> or anything unknown.</summary>
    public static int? Days(string? setting) =>
        setting is not null && DaysMap.TryGetValue(setting, out var days) ? days : null;

    private async Task<DateTime?> CutoffAsync(string key, DateTime now, CancellationToken ct)
    {
        var days = Days(await _settings.GetAsync(key, "never", ct));
        return days is null ? null : now.AddDays(-days.Value);
    }

    /// <summary>
    /// What the periods would purge now: the page's <c>purgePreview</c>. Never
    /// throws; a count it cannot make is 0, as in Laravel.
    /// </summary>
    public async Task<(int Tickets, int Attachments, int AuditLogs)> PreviewAsync(DateTime? now = null, CancellationToken ct = default)
    {
        var at = now ?? DateTime.UtcNow;
        int tickets = 0, attachments = 0, auditLogs = 0;
        try
        {
            if (await CutoffAsync("retention_closed_tickets", at, ct) is { } ticketCutoff)
            {
                tickets = await ExpiredTickets(ticketCutoff).CountAsync(ct);
            }

            if (await CutoffAsync("retention_attachments", at, ct) is { } attachmentCutoff)
            {
                attachments = await _db.Attachments.IgnoreQueryFilters().CountAsync(a => a.CreatedAt < attachmentCutoff, ct);
            }

            if (await CutoffAsync("retention_audit_logs", at, ct) is { } auditCutoff)
            {
                auditLogs = await _db.AuditLogs.CountAsync(a => a.CreatedAt < auditCutoff, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Tables may not exist yet.
        }

        return (tickets, attachments, auditLogs);
    }

    private IQueryable<Models.Ticket> ExpiredTickets(DateTime cutoff) =>
        _db.Tickets.IgnoreQueryFilters()
            .Where(t => t.Status == TicketStatus.Closed && t.ClosedAt != null && t.ClosedAt < cutoff && t.DeletedAt == null);

    /// <summary>Runs the purge. With <paramref name="dryRun"/> it only counts.</summary>
    public async Task<RetentionPurgeReport> PurgeExpiredAsync(bool dryRun = false, bool force = false, DateTime? now = null,
        CancellationToken ct = default)
    {
        var at = now ?? DateTime.UtcNow;

        var closed = 0;
        if (await CutoffAsync("retention_closed_tickets", at, ct) is { } ticketCutoff)
        {
            closed = await ExpiredTickets(ticketCutoff).CountAsync(ct);
            if (!dryRun && closed > 0)
            {
                if (force)
                {
                    await DeleteTicketsAsync(() => ExpiredTickets(ticketCutoff), ct);
                }
                else
                {
                    await ExpiredTickets(ticketCutoff).ExecuteUpdateAsync(s => s.SetProperty(t => t.DeletedAt, at), ct);
                }
            }
        }

        var attachments = 0;
        if (await CutoffAsync("retention_attachments", at, ct) is { } attachmentCutoff)
        {
            var expired = _db.Attachments.IgnoreQueryFilters().Where(a => a.CreatedAt < attachmentCutoff);
            attachments = await expired.CountAsync(ct);
            if (!dryRun && attachments > 0) attachments = await DeleteAttachmentsAsync(expired, ct);
        }

        var auditLogs = 0;
        if (await CutoffAsync("retention_audit_logs", at, ct) is { } auditCutoff)
        {
            var expired = _db.AuditLogs.Where(a => a.CreatedAt < auditCutoff);
            auditLogs = await expired.CountAsync(ct);
            if (!dryRun && auditLogs > 0) await expired.ExecuteDeleteAsync(ct);
        }

        var graceCutoff = at - GracePeriod;
        IQueryable<Models.Ticket> GraceExpired() =>
            _db.Tickets.IgnoreQueryFilters().Where(t => t.DeletedAt != null && t.DeletedAt < graceCutoff);
        var grace = await GraceExpired().CountAsync(ct);
        if (!dryRun && grace > 0) await DeleteTicketsAsync(GraceExpired, ct);

        // The files of the tickets removed above, and any an earlier run could not delete.
        if (!dryRun) await DeleteAttachmentsAsync(_db.Attachments.IgnoreQueryFilters().Where(a => a.AttachableId == Detached), ct);

        var codes = _db.GuestVerifications.Where(v => v.ExpiresAt <= at);
        var guestCodes = await codes.CountAsync(ct);
        if (!dryRun && guestCodes > 0) await codes.ExecuteDeleteAsync(ct);

        return new RetentionPurgeReport(dryRun, force, closed, attachments, auditLogs, grace, guestCodes);
    }

    /// <summary>
    /// Deletes attachments with their files, and returns how many. A row whose file could not be
    /// deleted stays, for the next run.
    /// </summary>
    private async Task<int> DeleteAttachmentsAsync(IQueryable<Models.Attachment> query, CancellationToken ct)
    {
        var removed = 0;
        var last = 0;
        while (true)
        {
            var batch = await query.AsNoTracking().Where(a => a.Id > last).OrderBy(a => a.Id)
                .Select(a => new { a.Id, a.Path, a.Disk }).Take(Batch).ToListAsync(ct);
            if (batch.Count == 0) return removed;

            last = batch[^1].Id;

            IAttachmentStorage? storage = null;
            try
            {
                if (batch.Any(a => a.Path.Length > 0)) storage = _storage.Value;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "The attachment storage could not be opened. Attachments are kept for the next run.");
                return removed;
            }

            // Which rows use the batch's files, in one query. Only files this storage wrote.
            var disk = storage?.Name;
            // Paths that differ in case are other files only when the storage says so.
            var exact = storage?.PathComparison == StringComparison.Ordinal;
            var comparer = exact ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var files = batch.Where(a => disk is not null && a.Disk == disk && a.Path.Length > 0).GroupBy(a => a.Path, comparer).ToList();
            var paths = files.SelectMany(f => f.Select(a => a.Path)).Distinct().ToList();
            var lowered = exact ? new List<string>() : paths.Select(p => p.ToLowerInvariant()).Distinct().ToList();
            // Databases disagree on the case of letters beyond ASCII, so there any text matches: the
            // comparer below decides.
            var patterns = exact ? new List<string>() : lowered.Where(p => !System.Text.Ascii.IsValid(p))
                .Select(p => Regex.Replace(Regex.Replace(p, @"[!%_\[]", "!$0"), @"[^\x00-\x7F]+", "%")).ToList();
            var stored = _db.Attachments.IgnoreQueryFilters().AsNoTracking().Where(a => a.Disk == disk);
            stored = exact
                ? stored.Where(a => paths.Contains(a.Path))
                : stored.Where(a => paths.Contains(a.Path) || lowered.Contains(a.Path.ToLower())
                    || patterns.Any(p => EF.Functions.Like(a.Path.ToLower(), p, "!")));
            var users = paths.Count == 0 ? null
                : (await stored.Select(a => new { a.Id, a.Path }).ToListAsync(ct)).ToLookup(a => a.Path, comparer);

            var kept = new HashSet<int>();
            foreach (var file in files)
            {
                var rows = file.Select(a => a.Id).ToHashSet();
                var others = users![file.Key].Where(a => !rows.Contains(a.Id)).Select(a => a.Path).ToHashSet();
                if (others.Count > 0)
                {
                    if (storage!.PathComparison is not null) continue;

                    // Unknown whether these are the same file: neither delete it nor lose track of it.
                    var unclear = file.Where(a => !others.Contains(a.Path)).Select(a => a.Id).ToList();
                    if (unclear.Count > 0)
                    {
                        _logger?.LogWarning("Attachment {AttachmentId}: the file was not deleted, another attachment's path differs only in case. "
                            + "Set PathComparison on the attachment storage.", unclear[0]);
                        kept.UnionWith(unclear);
                    }

                    continue;
                }

                try
                {
                    foreach (var path in file.Select(a => a.Path).Distinct()) await storage!.DeleteAsync(path, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger?.LogWarning(ex, "Attachment {AttachmentId}: the file could not be deleted.", rows.First());
                    kept.UnionWith(rows);
                }
            }

            var done = batch.Select(a => a.Id).Where(id => !kept.Contains(id)).ToList();
            removed += await _db.Attachments.IgnoreQueryFilters().Where(a => done.Contains(a.Id)).ExecuteDeleteAsync(ct);
        }
    }

    /// <summary>
    /// Deletes the tickets a query selects, a batch per transaction. Most rows that
    /// point at a ticket go by the database's cascade; the ones that would block the
    /// delete or have no foreign key (polymorphic attachments and custom field
    /// values, links where it is the child, tickets merged into it, inbound emails
    /// that created it) are handled first.
    /// </summary>
    private async Task DeleteTicketsAsync(Func<IQueryable<Models.Ticket>> query, CancellationToken ct)
    {
        while (true)
        {
            var ids = await query().OrderBy(t => t.Id).Select(t => t.Id).Take(Batch).ToListAsync(ct);
            if (ids.Count == 0) return;

            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            var replyIds = await _db.Replies.IgnoreQueryFilters().Where(r => ids.Contains(r.TicketId)).Select(r => r.Id).ToListAsync(ct);

            // Files cannot be rolled back, so here the attachments only lose their owner. The rows
            // stay until the files are deleted.
            await _db.Attachments.IgnoreQueryFilters()
                .Where(a => (a.AttachableType.ToLower() == "ticket" && ids.Contains(a.AttachableId))
                    || (a.AttachableType.ToLower() == "reply" && replyIds.Contains(a.AttachableId)))
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.AttachableId, Detached), ct);
            await _db.CustomFieldValues.IgnoreQueryFilters()
                .Where(v => v.EntityType.ToLower() == "ticket" && ids.Contains(v.EntityId))
                .ExecuteDeleteAsync(ct);
            await _db.TicketLinks.IgnoreQueryFilters()
                .Where(l => ids.Contains(l.ParentTicketId) || ids.Contains(l.ChildTicketId))
                .ExecuteDeleteAsync(ct);
            await _db.TicketFollowers.IgnoreQueryFilters().Where(f => ids.Contains(f.TicketId)).ExecuteDeleteAsync(ct);
            await _db.SatisfactionRatings.IgnoreQueryFilters().Where(r => ids.Contains(r.TicketId)).ExecuteDeleteAsync(ct);
            // The log rows stay as receipts: without them a redelivered email would open a new ticket.
            await _db.InboundEmails
                .Where(i => (i.TicketId != null && ids.Contains(i.TicketId.Value)) || (i.ReplyId != null && replyIds.Contains(i.ReplyId.Value)))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(i => i.TicketId, (int?)null)
                    .SetProperty(i => i.ReplyId, (int?)null)
                    .SetProperty(i => i.FromEmail, string.Empty)
                    .SetProperty(i => i.FromName, (string?)null)
                    .SetProperty(i => i.ToEmail, (string?)null)
                    .SetProperty(i => i.Subject, (string?)null)
                    .SetProperty(i => i.BodyText, (string?)null)
                    .SetProperty(i => i.BodyHtml, (string?)null), ct);
            await _db.Tickets.IgnoreQueryFilters()
                .Where(t => t.MergedIntoId != null && ids.Contains(t.MergedIntoId.Value))
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.MergedIntoId, (int?)null), ct);
            await _db.Tickets.IgnoreQueryFilters().Where(t => ids.Contains(t.Id)).ExecuteDeleteAsync(ct);

            await transaction.CommitAsync(ct);
        }
    }
}
