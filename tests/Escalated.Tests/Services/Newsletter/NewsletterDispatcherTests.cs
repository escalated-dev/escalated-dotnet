using System.Data.Common;
using Escalated.Data;
using Escalated.Models;
using Escalated.Models.Newsletter;
using Escalated.Services.Newsletter;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using NewsletterEntity = Escalated.Models.Newsletter.Newsletter;

namespace Escalated.Tests.Services.Newsletter;

public class NewsletterDispatcherTests
{
    [Fact]
    public async Task DispatchBatchAsync_EnforcesRateLimitPerMinute()
    {
        var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var clock = new FakeNewsletterClock(now);
        var db = TestHelpers.CreateInMemoryDb();
        var sender = new RecordingNewsletterEmailSender();
        var rateLimit = new TestNewsletterRateLimitStore();
        var dispatcher = NewsletterTestHelpers.CreateDispatcher(
            db, clock, sender, rateLimit, configure: o => o.RateLimitPerMinute = 2);

        await SeedPendingDeliveriesAsync(db, count: 5);

        await dispatcher.DispatchBatchAsync();

        Assert.Equal(2, sender.SentDeliveryIds.Count);
        Assert.Equal(2, await db.NewsletterDeliveries.CountAsync(d => d.Status == "sent"));
        Assert.Equal(3, await db.NewsletterDeliveries.CountAsync(d => d.Status == "pending"));

        await dispatcher.DispatchBatchAsync();

        Assert.Equal(2, sender.SentDeliveryIds.Count);
        Assert.Equal(3, await db.NewsletterDeliveries.CountAsync(d => d.Status == "pending"));
    }

    [Fact]
    public async Task DispatchBatchAsync_SchedulesRetryBackoffViaNextAttemptAt()
    {
        var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var clock = new FakeNewsletterClock(now);
        var db = TestHelpers.CreateInMemoryDb();
        var dispatcher = NewsletterTestHelpers.CreateDispatcher(db, clock, new FailingNewsletterEmailSender());

        var (_, _, _) = await NewsletterTestHelpers.SeedNewsletterGraphAsync(db);

        await dispatcher.DispatchBatchAsync();

        var delivery = await db.NewsletterDeliveries.SingleAsync();
        Assert.Equal("pending", delivery.Status);
        Assert.Equal(1, delivery.AttemptCount);
        Assert.Equal(now.AddMinutes(1), delivery.NextAttemptAt);
        Assert.Null(delivery.ClaimedAt);

        await dispatcher.DispatchBatchAsync();
        delivery = await db.NewsletterDeliveries.SingleAsync();
        Assert.Equal(1, delivery.AttemptCount);

        clock.UtcNow = now.AddMinutes(1);
        await dispatcher.DispatchBatchAsync();
        delivery = await db.NewsletterDeliveries.SingleAsync();
        Assert.Equal(2, delivery.AttemptCount);
        Assert.Equal(now.AddMinutes(6), delivery.NextAttemptAt);
    }

    [Fact]
    public async Task DispatchBatchAsync_AutoPausesOnFirstNTerminalSampleNotCumulative()
    {
        var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var clock = new FakeNewsletterClock(now);
        var db = TestHelpers.CreateInMemoryDb();
        var sender = new RecordingNewsletterEmailSender();
        var dispatcher = NewsletterTestHelpers.CreateDispatcher(
            db, clock, sender, configure: o =>
            {
                o.AutoPauseThreshold = 5;
                o.AutoPauseBounceRate = 0.5;
                o.RateLimitPerMinute = 0;
            });

        var newsletter = await SeedAutoPauseScenarioAsync(db);

        await dispatcher.DispatchBatchAsync();

        newsletter = await db.Newsletters.SingleAsync(n => n.Id == newsletter.Id);
        Assert.Equal("paused", newsletter.Status);
    }

    [Fact]
    public async Task DispatchBatchAsync_DoesNotAutoPauseWhenBouncesAreOutsideFirstN()
    {
        var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var clock = new FakeNewsletterClock(now);
        var db = TestHelpers.CreateInMemoryDb();
        var sender = new RecordingNewsletterEmailSender();
        var dispatcher = NewsletterTestHelpers.CreateDispatcher(
            db, clock, sender, configure: o =>
            {
                o.AutoPauseThreshold = 5;
                o.AutoPauseBounceRate = 0.5;
                o.RateLimitPerMinute = 0;
            });

        var newsletter = await SeedAutoPauseScenarioAsync(db, highBouncesOnlyAfterFirstN: true);

        await dispatcher.DispatchBatchAsync();

        newsletter = await db.Newsletters.SingleAsync(n => n.Id == newsletter.Id);
        Assert.Equal("sending", newsletter.Status);
    }

    [Fact]
    public async Task DispatchBatchAsync_ReclaimsStuckQueuedRows()
    {
        var now = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var clock = new FakeNewsletterClock(now);
        var db = TestHelpers.CreateInMemoryDb();
        var sender = new RecordingNewsletterEmailSender();
        var dispatcher = NewsletterTestHelpers.CreateDispatcher(
            db, clock, sender, configure: o => o.ClaimTimeoutMinutes = 10);

        await NewsletterTestHelpers.SeedNewsletterGraphAsync(
            db,
            deliveryStatus: "queued",
            claimedAt: now.AddMinutes(-11));

        await dispatcher.DispatchBatchAsync();

        var delivery = await db.NewsletterDeliveries.SingleAsync();
        Assert.Equal("sent", delivery.Status);
        Assert.Null(delivery.ClaimedAt);
        Assert.Single(sender.SentDeliveryIds);
    }

    [Fact]
    public async Task DispatchBatchAsync_SendsNothingOfAPausedNewsletter()
    {
        var db = TestHelpers.CreateInMemoryDb();
        var sender = new RecordingNewsletterEmailSender();
        var (newsletter, _, _) = await NewsletterTestHelpers.SeedNewsletterGraphAsync(db);
        newsletter.Status = "paused";
        await db.SaveChangesAsync();

        await NewsletterTestHelpers.CreateDispatcher(db, new FakeNewsletterClock(DateTime.UtcNow), sender).DispatchBatchAsync();

        Assert.Empty(sender.SentDeliveryIds);
        Assert.Equal("pending", (await db.NewsletterDeliveries.AsNoTracking().SingleAsync()).Status);
    }

    /// <summary>Runs something once, after the pending deliveries were read and before they are claimed.</summary>
    private sealed class BeforeClaim : DbCommandInterceptor
    {
        private bool _read;

        public Func<Task>? Then { get; set; }

        private async Task SeeAsync(DbCommand command)
        {
            if (!command.CommandText.Contains("newsletter_deliveries", StringComparison.Ordinal)) return;
            if (!command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal))
            {
                _read = true;
                return;
            }

            if (!_read || Then is not { } then) return;
            Then = null;
            await then();
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            await SeeAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            await SeeAsync(command);
            return result;
        }
    }

    [Fact]
    public async Task DispatchBatchAsync_TwoRunsAtOnceSendADeliveryOnce()
    {
        using var lease = TestDatabase.LeaseDatabase();
        var plain = new DbContextOptionsBuilder<EscalatedDbContext>();
        lease.Configure(plain);
        await using var other = new EscalatedDbContext(plain.Options);
        lease.CreateTables(other);
        await NewsletterTestHelpers.SeedNewsletterGraphAsync(other);
        var clock = new FakeNewsletterClock(DateTime.UtcNow);
        var sender = new RecordingNewsletterEmailSender();
        var race = new BeforeClaim { Then = () => NewsletterTestHelpers.CreateDispatcher(other, clock, sender).DispatchBatchAsync() };
        await using var db = new EscalatedDbContext(new DbContextOptionsBuilder<EscalatedDbContext>(plain.Options).AddInterceptors(race).Options);

        await NewsletterTestHelpers.CreateDispatcher(db, clock, sender).DispatchBatchAsync();

        Assert.Null(race.Then);
        Assert.Single(sender.SentDeliveryIds);
    }

    private sealed class CallbackSender : INewsletterEmailSender
    {
        public int Sent { get; private set; }

        public required Func<Task> Then { get; init; }

        public Task SendAsync(NewsletterDelivery delivery, string html, CancellationToken ct = default)
        {
            Sent++;
            return Then();
        }
    }

    [Fact]
    public async Task DispatchBatchAsync_StopsWhenTheNewsletterIsPausedDuringTheRun()
    {
        var db = TestHelpers.CreateInMemoryDb();
        await SeedPendingDeliveriesAsync(db, count: 3);
        var sender = new CallbackSender { Then = () => db.Newsletters.ExecuteUpdateAsync(s => s.SetProperty(n => n.Status, "paused")) };

        await NewsletterTestHelpers.CreateDispatcher(db, new FakeNewsletterClock(DateTime.UtcNow), sender).DispatchBatchAsync();

        Assert.Equal(1, sender.Sent);
        Assert.Equal(2, await db.NewsletterDeliveries.CountAsync(d => d.Status == "pending"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DispatchBatchAsync_AMailThatIsOutIsNotSentAgainAndCountedOnceWhenSavingFails(bool answerLost)
    {
        using var lease = TestDatabase.LeaseDatabase();
        var failure = new RetryingDatabase.FailFirstCommit { Armed = false, AnswerLost = answerLost };
        var options = new DbContextOptionsBuilder<EscalatedDbContext>();
        lease.Configure(options);
        await using var db = new EscalatedDbContext(options.AddInterceptors(failure).Options);
        lease.CreateTables(db);
        await SeedPendingDeliveriesAsync(db, count: 1);
        var sender = new CallbackSender
        {
            Then = () =>
            {
                failure.Armed = true;
                return Task.CompletedTask;
            },
        };

        await NewsletterTestHelpers.CreateDispatcher(db, new FakeNewsletterClock(DateTime.UtcNow), sender).DispatchBatchAsync();

        Assert.True(failure.Commits > 1);
        Assert.Equal(1, sender.Sent);
        Assert.Equal("sent", (await db.NewsletterDeliveries.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(1, (await db.Newsletters.AsNoTracking().SingleAsync()).SummarySent);
    }

    [Fact]
    public async Task DispatchBatchAsync_RecordsTheMailInTheCallersTransaction()
    {
        var db = TestHelpers.CreateInMemoryDb();
        await SeedPendingDeliveriesAsync(db, count: 2);
        var sender = new RecordingNewsletterEmailSender();

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await NewsletterTestHelpers.CreateDispatcher(db, new FakeNewsletterClock(DateTime.UtcNow), sender).DispatchBatchAsync();
            await transaction.CommitAsync();
        }

        Assert.Equal(2, sender.SentDeliveryIds.Count);
        Assert.Equal(2, await db.NewsletterDeliveries.CountAsync(d => d.Status == "sent"));
        Assert.Equal(2, (await db.Newsletters.AsNoTracking().SingleAsync()).SummarySent);
    }

    [Fact]
    public async Task DispatchBatchAsync_KeepsTheCallersPendingChanges()
    {
        var db = TestHelpers.CreateInMemoryDb();
        await SeedPendingDeliveriesAsync(db, count: 2);
        (await db.NewsletterLists.SingleAsync()).Name = "Renamed";

        await NewsletterTestHelpers.CreateDispatcher(db, new FakeNewsletterClock(DateTime.UtcNow), new RecordingNewsletterEmailSender()).DispatchBatchAsync();
        await db.SaveChangesAsync();

        Assert.Equal("Renamed", (await db.NewsletterLists.AsNoTracking().SingleAsync()).Name);
        Assert.Equal(2, (await db.Newsletters.SingleAsync()).SummarySent);
    }

    /// <summary>Fails the first update of the sent count.</summary>
    private sealed class FailFirstCount : DbCommandInterceptor
    {
        public bool Failed { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Failed || !command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal)
                || !command.CommandText.Contains("sent\" +", StringComparison.OrdinalIgnoreCase)) return ValueTask.FromResult(result);
            Failed = true;
            throw new IOException("busy");
        }
    }

    [Fact]
    public async Task DispatchBatchAsync_CountsTheMailInTheCallersTransactionWhenCountingFailsOnce()
    {
        using var lease = TestDatabase.LeaseDatabase();
        var failure = new FailFirstCount();
        var options = new DbContextOptionsBuilder<EscalatedDbContext>();
        lease.Configure(options);
        await using var db = new EscalatedDbContext(options.AddInterceptors(failure).Options);
        lease.CreateTables(db);
        await SeedPendingDeliveriesAsync(db, count: 1);

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await NewsletterTestHelpers.CreateDispatcher(db, new FakeNewsletterClock(DateTime.UtcNow), new RecordingNewsletterEmailSender()).DispatchBatchAsync();
            await transaction.CommitAsync();
        }

        Assert.True(failure.Failed);
        Assert.Equal("sent", (await db.NewsletterDeliveries.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(1, (await db.Newsletters.AsNoTracking().SingleAsync()).SummarySent);
    }

    private static async Task SeedPendingDeliveriesAsync(EscalatedDbContext db, int count)
    {
        var list = new NewsletterList { Name = "Bulk", Kind = "static" };
        var template = new NewsletterTemplate
        {
            Name = "T",
            Theme = "default",
            BodyMarkdown = "body",
        };
        db.NewsletterLists.Add(list);
        db.NewsletterTemplates.Add(template);
        await db.SaveChangesAsync();

        var newsletter = new NewsletterEntity
        {
            Subject = "Bulk send",
            FromEmail = "news@example.com",
            TargetListId = list.Id,
            TemplateId = template.Id,
            BodyMarkdown = "Hi",
            Status = "sending",
        };
        db.Newsletters.Add(newsletter);
        await db.SaveChangesAsync();

        for (var i = 0; i < count; i++)
        {
            var contact = new Contact
            {
                Email = $"user{i}@example.com",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            };
            db.Contacts.Add(contact);
            await db.SaveChangesAsync();

            db.NewsletterDeliveries.Add(new NewsletterDelivery
            {
                NewsletterId = newsletter.Id,
                ContactId = contact.Id,
                EmailAtSend = contact.Email,
                Status = "pending",
                TrackingToken = $"tok-{i:D3}",
            });
        }

        await db.SaveChangesAsync();
    }

    private static async Task<NewsletterEntity> SeedAutoPauseScenarioAsync(
        EscalatedDbContext db,
        bool highBouncesOnlyAfterFirstN = false)
    {
        var list = new NewsletterList { Name = "Pause test", Kind = "static" };
        var template = new NewsletterTemplate
        {
            Name = "T",
            Theme = "default",
            BodyMarkdown = "body",
        };
        db.NewsletterLists.Add(list);
        db.NewsletterTemplates.Add(template);
        await db.SaveChangesAsync();

        var newsletter = new NewsletterEntity
        {
            Subject = "Pause test",
            FromEmail = "news@example.com",
            TargetListId = list.Id,
            TemplateId = template.Id,
            BodyMarkdown = "Hi",
            Status = "sending",
        };
        db.Newsletters.Add(newsletter);
        await db.SaveChangesAsync();

        for (var i = 0; i < 10; i++)
        {
            var contact = new Contact
            {
                Email = $"pause{i}@example.com",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            };
            db.Contacts.Add(contact);
            await db.SaveChangesAsync();

            var status = i switch
            {
                _ when highBouncesOnlyAfterFirstN && i == 0 => "bounced",
                _ when highBouncesOnlyAfterFirstN && i < 5 => "sent",
                _ when highBouncesOnlyAfterFirstN => "pending",
                _ when i < 3 => "bounced",
                _ when i < 5 => "sent",
                _ => "pending",
            };

            db.NewsletterDeliveries.Add(new NewsletterDelivery
            {
                NewsletterId = newsletter.Id,
                ContactId = contact.Id,
                EmailAtSend = contact.Email,
                Status = status,
                TrackingToken = $"pause-{i:D3}",
                SentAt = status is "sent" or "bounced" ? DateTime.UtcNow : null,
            });
        }

        await db.SaveChangesAsync();
        return newsletter;
    }
}
