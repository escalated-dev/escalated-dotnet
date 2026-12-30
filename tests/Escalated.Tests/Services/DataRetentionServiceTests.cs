using System.Data.Common;
using Escalated.Data;
using Escalated.Enums;
using Escalated.Models;
using Escalated.Services;
using Escalated.Services.Email.Inbound;
using Escalated.Tests.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Escalated.Tests.Services;

/// <summary>
/// <see cref="DataRetentionService"/> against escalated-laravel's
/// <c>escalated:purge-expired</c>: each period defaults to never; closed tickets
/// past theirs are soft-deleted (deleted outright with --force); soft-deleted
/// tickets past the 30-day grace period go for good; attachments and audit logs
/// past theirs are deleted; expired guest codes are deleted; a dry run deletes
/// nothing.
/// </summary>
public class DataRetentionServiceTests
{
    private static readonly DateTime Now = DateTime.UtcNow;

    private static (EscalatedDbContext Db, DataRetentionService Service, SettingsService Settings) Create()
    {
        var db = TestHelpers.CreateDb();
        var settings = new SettingsService(db);
        return (db, new DataRetentionService(db, settings), settings);
    }

    private static async Task<Ticket> TicketAsync(EscalatedDbContext db, string reference, TicketStatus status, DateTime? closedAt,
        DateTime? deletedAt = null)
    {
        var ticket = new Ticket { Reference = reference, Subject = reference, Status = status, ClosedAt = closedAt, DeletedAt = deletedAt };
        db.Tickets.Add(ticket);
        await db.SaveChangesAsync();
        var reply = new Reply { TicketId = ticket.Id, Body = "hello" };
        db.Replies.Add(reply);
        await db.SaveChangesAsync();
        db.Attachments.AddRange(
            new Attachment { AttachableType = "ticket", AttachableId = ticket.Id, Filename = "a.txt", Path = "a" },
            new Attachment { AttachableType = "reply", AttachableId = reply.Id, Filename = "b.txt", Path = "b" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return ticket;
    }

    /// <summary>Every row that points at a ticket, for the hard delete to clear.</summary>
    private static async Task AddDependentsAsync(EscalatedDbContext db, Ticket ticket, Ticket other)
    {
        var workflow = new Workflow { Name = "wf", TriggerEvent = "ticket.created", Conditions = "{}", Actions = "[]" };
        var field = new CustomField { Name = "Order", Slug = "order-" + ticket.Id };
        db.AddRange(workflow, field);
        await db.SaveChangesAsync();
        db.TicketFollowers.Add(new TicketFollower { TicketId = ticket.Id, UserId = "7" });
        db.SatisfactionRatings.Add(new SatisfactionRating { TicketId = ticket.Id, Rating = 5 });
        db.WorkflowLogs.Add(new WorkflowLog { WorkflowId = workflow.Id, TicketId = ticket.Id, TriggerEvent = "ticket.created" });
        db.SideConversations.Add(new SideConversation { TicketId = ticket.Id, Subject = "aside" });
        db.ChatSessions.Add(new ChatSession { TicketId = ticket.Id });
        db.TicketLinks.Add(new TicketLink { ParentTicketId = other.Id, ChildTicketId = ticket.Id });
        db.CustomFieldValues.Add(new CustomFieldValue { CustomFieldId = field.Id, EntityType = "ticket", EntityId = ticket.Id, Value = "v" });
        db.InboundEmails.Add(new InboundEmail { FromEmail = "a@example.com", TicketId = ticket.Id });
        await db.SaveChangesAsync();
        await db.Tickets.IgnoreQueryFilters().Where(t => t.Id == other.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.MergedIntoId, ticket.Id));
        db.ChangeTracker.Clear();
    }

    private static Task<bool> ExistsAsync(EscalatedDbContext db, int id) =>
        db.Tickets.IgnoreQueryFilters().AnyAsync(t => t.Id == id);

    private static Task<DateTime?> DeletedAtAsync(EscalatedDbContext db, int id) =>
        db.Tickets.IgnoreQueryFilters().Where(t => t.Id == id).Select(t => t.DeletedAt).SingleAsync();

    [Fact]
    public async Task Never_LeavesEverythingAlone()
    {
        var (db, service, _) = Create();
        await using var _db = db;
        var old = await TicketAsync(db, "OLD", TicketStatus.Closed, Now.AddYears(-6));
        db.AuditLogs.Add(new AuditLog { EntityType = "ticket", Action = "updated", CreatedAt = Now.AddYears(-6) });
        await db.SaveChangesAsync();

        var report = await service.PurgeExpiredAsync(now: Now);

        Assert.Equal(0, report.ClosedTickets);
        Assert.Null(await DeletedAtAsync(db, old.Id));
        Assert.Equal(2, await db.Attachments.IgnoreQueryFilters().CountAsync());
        Assert.Equal(1, await db.AuditLogs.CountAsync());
        Assert.Equal((0, 0, 0), await service.PreviewAsync(Now));
    }

    [Fact]
    public async Task ClosedTickets_PastTheirPeriodAreSoftDeleted_OthersKept()
    {
        var (db, service, settings) = Create();
        await using var _db = db;
        await settings.SetAsync("retention_closed_tickets", "1_year");
        var expired = await TicketAsync(db, "OLD", TicketStatus.Closed, Now.AddYears(-2));
        var recent = await TicketAsync(db, "NEW", TicketStatus.Closed, Now.AddMonths(-1));
        var open = await TicketAsync(db, "OPEN", TicketStatus.Open, Now.AddYears(-2));
        var resolved = await TicketAsync(db, "RES", TicketStatus.Resolved, Now.AddYears(-2));

        Assert.Equal(1, (await service.PreviewAsync(Now)).Tickets);

        var dry = await service.PurgeExpiredAsync(dryRun: true, now: Now);
        Assert.Equal(1, dry.ClosedTickets);
        Assert.Null(await DeletedAtAsync(db, expired.Id));

        var report = await service.PurgeExpiredAsync(now: Now);
        Assert.Equal(1, report.ClosedTickets);
        Assert.NotNull(await DeletedAtAsync(db, expired.Id));
        foreach (var kept in new[] { recent, open, resolved })
        {
            Assert.Null(await DeletedAtAsync(db, kept.Id));
        }

        // Soft-deleted tickets are not counted again.
        Assert.Equal(0, (await service.PreviewAsync(Now)).Tickets);
        Assert.Equal(0, (await service.PurgeExpiredAsync(now: Now)).ClosedTickets);
    }

    [Fact]
    public async Task Force_DeletesTheTicketWithEveryRowPointingAtIt()
    {
        var (db, service, settings) = Create();
        await using var _db = db;
        await settings.SetAsync("retention_closed_tickets", "1_year");
        var expired = await TicketAsync(db, "OLD", TicketStatus.Closed, Now.AddYears(-2));
        var kept = await TicketAsync(db, "KEEP", TicketStatus.Open, null);
        await AddDependentsAsync(db, expired, kept);

        var report = await service.PurgeExpiredAsync(force: true, now: Now);

        Assert.Equal(1, report.ClosedTickets);
        Assert.False(await ExistsAsync(db, expired.Id));
        Assert.True(await ExistsAsync(db, kept.Id));
        Assert.Null(await db.Tickets.IgnoreQueryFilters().Where(t => t.Id == kept.Id).Select(t => t.MergedIntoId).SingleAsync());
        Assert.Equal(0, await db.Replies.IgnoreQueryFilters().CountAsync(r => r.TicketId == expired.Id));
        Assert.Equal(1, await db.Replies.IgnoreQueryFilters().CountAsync(r => r.TicketId == kept.Id));
        Assert.Equal(2, await db.Attachments.IgnoreQueryFilters().CountAsync());
        Assert.Equal(0, await db.TicketFollowers.IgnoreQueryFilters().CountAsync());
        Assert.Equal(0, await db.SatisfactionRatings.IgnoreQueryFilters().CountAsync());
        Assert.Equal(0, await db.WorkflowLogs.IgnoreQueryFilters().CountAsync());
        Assert.Equal(0, await db.SideConversations.IgnoreQueryFilters().CountAsync());
        Assert.Equal(0, await db.ChatSessions.IgnoreQueryFilters().CountAsync());
        Assert.Equal(0, await db.TicketLinks.IgnoreQueryFilters().CountAsync());
        Assert.Equal(0, await db.CustomFieldValues.IgnoreQueryFilters().CountAsync());
        Assert.Null(await db.InboundEmails.Select(i => i.TicketId).SingleAsync());
    }

    [Fact]
    public async Task SoftDeletedTickets_PastTheGracePeriodAreDeleted()
    {
        var (db, service, _) = Create();
        await using var _db = db;
        var stale = await TicketAsync(db, "STALE", TicketStatus.Closed, Now.AddYears(-2), deletedAt: Now.AddDays(-31));
        var fresh = await TicketAsync(db, "FRESH", TicketStatus.Closed, Now.AddYears(-2), deletedAt: Now.AddDays(-5));

        var dry = await service.PurgeExpiredAsync(dryRun: true, now: Now);
        Assert.Equal(1, dry.GraceExpiredTickets);
        Assert.True(await ExistsAsync(db, stale.Id));

        var report = await service.PurgeExpiredAsync(now: Now);
        Assert.Equal(1, report.GraceExpiredTickets);
        Assert.False(await ExistsAsync(db, stale.Id));
        Assert.True(await ExistsAsync(db, fresh.Id));
    }

    [Fact]
    public async Task Attachments_AuditLogs_AndGuestCodes_PastTheirCutoffsAreDeleted()
    {
        var (db, service, settings) = Create();
        await using var _db = db;
        await settings.SetAsync("retention_attachments", "1_year");
        await settings.SetAsync("retention_audit_logs", "90_days");
        var ticket = await TicketAsync(db, "T", TicketStatus.Open, null);
        await db.Attachments.IgnoreQueryFilters().Where(a => a.AttachableType == "ticket")
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.CreatedAt, Now.AddYears(-2)));
        db.AuditLogs.AddRange(
            new AuditLog { EntityType = "ticket", Action = "updated", CreatedAt = Now.AddDays(-100) },
            new AuditLog { EntityType = "ticket", Action = "updated", CreatedAt = Now.AddDays(-10) });
        db.GuestVerifications.AddRange(
            new GuestVerification { Id = "expired", Purpose = "create", ExpiresAt = Now.AddMinutes(-1) },
            new GuestVerification { Id = "live", Purpose = "create", ExpiresAt = Now.AddMinutes(10) });
        await db.SaveChangesAsync();

        Assert.Equal((0, 1, 1), await service.PreviewAsync(Now));

        var dry = await service.PurgeExpiredAsync(dryRun: true, now: Now);
        Assert.Equal((1, 1, 1), (dry.Attachments, dry.AuditLogs, dry.GuestVerifications));
        Assert.Equal(2, await db.Attachments.IgnoreQueryFilters().CountAsync());
        Assert.Equal(2, await db.AuditLogs.CountAsync());
        Assert.Equal(2, await db.GuestVerifications.CountAsync());

        var report = await service.PurgeExpiredAsync(now: Now);
        Assert.Equal((1, 1, 1), (report.Attachments, report.AuditLogs, report.GuestVerifications));
        Assert.Equal("reply", (await db.Attachments.IgnoreQueryFilters().SingleAsync()).AttachableType);
        Assert.Equal(1, await db.AuditLogs.CountAsync());
        Assert.Equal("live", (await db.GuestVerifications.SingleAsync()).Id);
        Assert.True(await ExistsAsync(db, ticket.Id));
    }

    [Theory]
    [InlineData("never", null)]
    [InlineData("", null)]
    [InlineData("bogus", null)]
    [InlineData("90_days", 90)]
    [InlineData("1_year", 365)]
    [InlineData("3_years", 1095)]
    [InlineData("5_years", 1825)]
    public void Days_MapsLaravelsValues(string setting, int? days) =>
        Assert.Equal(days, DataRetentionService.Days(setting));

    [Fact]
    public async Task ATicketsFilesGoWithIt_UnlessAnotherAttachmentUsesThem_AndSoDoesTheTextOfItsMail()
    {
        var root = Path.Combine(Path.GetTempPath(), "escalated-" + Guid.NewGuid().ToString("N"));
        try
        {
            var storage = new LocalFileAttachmentStorage(root);
            await using var db = TestHelpers.CreateDb();
            async Task<string> FileAsync(string name) =>
                await storage.PutAsync(name, new MemoryStream(new byte[] { 1 }), "text/plain");
            var (own, shared, foreign) = (await FileAsync("own.txt"), await FileAsync("shared.txt"), await FileAsync("foreign.txt"));
            var stale = await TicketAsync(db, "STALE", TicketStatus.Closed, Now.AddYears(-2), deletedAt: Now.AddDays(-31));
            var kept = await TicketAsync(db, "KEPT", TicketStatus.Open, null);
            Attachment Row(int ticket, string path, string disk) =>
                new() { AttachableType = "ticket", AttachableId = ticket, Filename = "f.txt", Path = path, Disk = disk };
            db.Attachments.AddRange(Row(stale.Id, own, storage.Name), Row(stale.Id, shared, storage.Name), Row(kept.Id, shared, storage.Name),
                Row(stale.Id, foreign, "somewhere-else"));
            db.InboundEmails.AddRange(
                new InboundEmail { MessageId = "<gone@x>", FromEmail = "a@example.com", FromName = "A", Subject = "s", BodyText = "t", BodyHtml = "h", TicketId = stale.Id },
                new InboundEmail { MessageId = "<kept@x>", FromEmail = "b@example.com", BodyText = "t", TicketId = kept.Id });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            await new DataRetentionService(db, new SettingsService(db), storage).PurgeExpiredAsync(now: Now);

            Assert.False(File.Exists(own));
            Assert.True(File.Exists(shared));
            Assert.True(File.Exists(foreign));
            Assert.Equal(3, await db.Attachments.IgnoreQueryFilters().CountAsync());
            var mail = await db.InboundEmails.AsNoTracking().OrderBy(i => i.Id).ToListAsync();
            Assert.Equal("<gone@x>", mail[0].MessageId);
            Assert.Equal((string.Empty, null, null, null, null), (mail[0].FromEmail, mail[0].FromName, mail[0].Subject, mail[0].BodyText, mail[0].BodyHtml));
            Assert.Equal(("b@example.com", "t"), (mail[1].FromEmail, mail[1].BodyText));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailingOnce : IAttachmentStorage
    {
        public bool Fail = true;
        public StringComparison? PathComparison { get; init; }
        public List<string> Deleted { get; } = new();
        public string Name => "local";

        public Task<string> PutAsync(string filename, Stream content, string contentType, CancellationToken ct = default) => Task.FromResult(filename);

        public Task<bool> DeleteAsync(string path, CancellationToken ct = default)
        {
            if (Fail) throw new IOException("in use");
            Deleted.Add(path);
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task AFileThatCouldNotBeDeletedIsTriedAgainOnTheNextRun()
    {
        await using var db = TestHelpers.CreateDb();
        var storage = new FailingOnce();
        var service = new DataRetentionService(db, new SettingsService(db), storage);
        await TicketAsync(db, "STALE", TicketStatus.Closed, Now.AddYears(-2), deletedAt: Now.AddDays(-31));

        await service.PurgeExpiredAsync(now: Now);
        Assert.Equal(2, await db.Attachments.IgnoreQueryFilters().CountAsync());

        storage.Fail = false;
        await service.PurgeExpiredAsync(now: Now);
        Assert.Equal(0, await db.Attachments.IgnoreQueryFilters().CountAsync());
        Assert.Equal(new[] { "a", "b" }, storage.Deleted.Order());
    }

    [Fact]
    public async Task ExpiredAttachments_TheirFilesAreComparedPerDisk_InAsManyQueriesForManyAsForOne()
    {
        async Task<(int Commands, List<string> Deleted)> PurgeAsync(int count)
        {
            using var lease = TestDatabase.LeaseDatabase();
            var counter = new CommandCounter();
            var options = new DbContextOptionsBuilder<EscalatedDbContext>();
            lease.Configure(options);
            options.AddInterceptors(counter);
            await using var db = new EscalatedDbContext(options.Options);
            lease.CreateTables(db);
            await new SettingsService(db).SetAsync("retention_attachments", "1_year");
            Attachment Row(string path, string disk, DateTime created) => new()
            {
                AttachableType = "ticket",
                AttachableId = 1,
                Filename = "f.txt",
                Path = path,
                Disk = disk,
                CreatedAt = created,
            };
            db.Attachments.AddRange(Enumerable.Range(0, count).Select(i => Row("k" + i, "local", Now.AddYears(-2))));
            // Two expired rows of one file, and the same key on another disk, still in use.
            db.Attachments.AddRange(Row("k0", "local", Now.AddYears(-2)), Row("k0", "s3", Now));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var storage = new FailingOnce { Fail = false };
            counter.Count = 0;

            var report = await new DataRetentionService(db, new SettingsService(db), storage).PurgeExpiredAsync(now: Now);

            var commands = counter.Count;
            Assert.Equal(count + 1, report.Attachments);
            Assert.Equal("s3", (await db.Attachments.IgnoreQueryFilters().SingleAsync()).Disk);
            return (commands, storage.Deleted);
        }

        var one = await PurgeAsync(1);
        var many = await PurgeAsync(50);

        Assert.Equal(new[] { "k0" }, one.Deleted);
        Assert.Equal(50, many.Deleted.Count);
        Assert.Equal(one.Commands, many.Commands);
    }

    [Fact]
    public async Task LocalStorage_ReportsAFileItCouldNotDelete()
    {
        var root = Path.Combine(Path.GetTempPath(), "escalated-" + Guid.NewGuid().ToString("N"));
        try
        {
            var storage = new LocalFileAttachmentStorage(root);
            // File.Exists says no to a folder, as it does to a file it may not see.
            var folder = Directory.CreateDirectory(Path.Combine(root, "folder")).FullName;

            await Assert.ThrowsAnyAsync<Exception>(() => storage.DeleteAsync(folder));
            Assert.True(await storage.DeleteAsync(Path.Combine(root, "gone.txt")));
            Assert.True(await storage.DeleteAsync(Path.Combine(root, "gone", "gone.txt")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ExpiredAttachments_WhosePathsDifferOnlyInCaseAreDifferentFiles()
    {
        await using var db = TestHelpers.CreateDb();
        await new SettingsService(db).SetAsync("retention_attachments", "1_year");
        db.Attachments.AddRange(new[] { "Report.pdf", "report.pdf" }.Select(path => new Attachment
        {
            AttachableType = "ticket",
            AttachableId = 1,
            Filename = "f.txt",
            Path = path,
            Disk = "local",
            CreatedAt = Now.AddYears(-2),
        }));
        await db.SaveChangesAsync();
        var storage = new FailingOnce { Fail = false };

        await new DataRetentionService(db, new SettingsService(db), storage).PurgeExpiredAsync(now: Now);

        Assert.Equal(new[] { "Report.pdf", "report.pdf" }, storage.Deleted.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(StringComparison.Ordinal, 1, 1)] // two files
    [InlineData(StringComparison.OrdinalIgnoreCase, 0, 1)] // one file, still used
    [InlineData(null, 0, 2)] // unknown: kept, and the row to try again
    public async Task AFileIsKeptWhileAnotherAttachmentMayUseItByAnotherCase(StringComparison? comparison, int deleted, int rows)
    {
        await using var db = TestHelpers.CreateDb();
        await new SettingsService(db).SetAsync("retention_attachments", "1_year");
        db.Attachments.AddRange(
            new Attachment { AttachableType = "ticket", AttachableId = 1, Filename = "f", Path = "Report.pdf", CreatedAt = Now.AddYears(-2) },
            new Attachment { AttachableType = "ticket", AttachableId = 1, Filename = "f", Path = "report.pdf", CreatedAt = Now });
        await db.SaveChangesAsync();
        var storage = new FailingOnce { Fail = false, PathComparison = comparison };

        await new DataRetentionService(db, new SettingsService(db), storage).PurgeExpiredAsync(now: Now);

        Assert.Equal(deleted, storage.Deleted.Count);
        Assert.Equal(rows, await db.Attachments.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task LocalStorage_DeletesBelowAFilesystemRoot()
    {
        var file = Path.GetTempFileName();
        Assert.True(await new LocalFileAttachmentStorage(Path.GetPathRoot(file)!).DeleteAsync(file));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task AFileIsKeptWhileAnotherAttachmentUsesItByAnotherCaseBeyondAscii()
    {
        await using var db = TestHelpers.CreateDb();
        await new SettingsService(db).SetAsync("retention_attachments", "1_year");
        Attachment Row(string path, DateTime created) =>
            new() { AttachableType = "ticket", AttachableId = 1, Filename = "f", Path = path, CreatedAt = created };
        db.Attachments.AddRange(Row("100%_r\u00e9sum\u00e9.pdf", Now.AddYears(-2)), Row("100%_R\u00c9SUM\u00c9.pdf", Now),
            Row("\u00e4_own.pdf", Now.AddYears(-2)), Row("\u00c4xown.pdf", Now));
        await db.SaveChangesAsync();
        var storage = new FailingOnce { Fail = false, PathComparison = StringComparison.OrdinalIgnoreCase };

        await new DataRetentionService(db, new SettingsService(db), storage).PurgeExpiredAsync(now: Now);

        Assert.Equal(new[] { "\u00e4_own.pdf" }, storage.Deleted);
    }

    [Fact]
    public async Task WithoutAWritableAttachmentFolder_TheSettingsPageAndTheRestOfThePurgeWork()
    {
        await using var host = await EscalatedTestHost.StartAsync(options => options.Ui.Enabled = true,
            services => services.AddSingleton<IAttachmentStorage>(_ => throw new UnauthorizedAccessException("read-only")));
        await host.GrantRoleAsync("admin", "escalated-admin");
        await host.SeedAsync(async db =>
        {
            db.GuestVerifications.Add(new GuestVerification { Id = "expired", ExpiresAt = Now.AddDays(-1) });
            await db.SaveChangesAsync();
            await TicketAsync(db, "STALE", TicketStatus.Closed, Now.AddYears(-2), deletedAt: Now.AddDays(-31));
        });

        using var page = await host.ClientFor("admin").SendAsync(InertiaTestSupport.Visit(HttpMethod.Get, "/support/admin/settings/data-retention"));
        Assert.Equal(System.Net.HttpStatusCode.OK, page.StatusCode);
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<DataRetentionService>().PurgeExpiredAsync(now: Now);

        Assert.Equal(0, await host.QueryAsync(db => db.GuestVerifications.CountAsync()));
        // Kept, to delete them with their files once the storage can be opened.
        Assert.Equal(2, await host.QueryAsync(db => db.Attachments.IgnoreQueryFilters().CountAsync()));
    }
}
