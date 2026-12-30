using System.Transactions;
using Escalated.Configuration;
using Escalated.Data;
using Escalated.Models.Newsletter;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Escalated.Services.Newsletter;

public class NewsletterDispatcher
{
    private static readonly int[] BackoffMinutes = [1, 5, 30];

    private readonly EscalatedDbContext _db;
    private readonly NewsletterRenderer _renderer;
    private readonly INewsletterEmailSender _sender;
    private readonly INewsletterRateLimitStore _rateLimit;
    private readonly INewsletterClock _clock;
    private readonly IOptions<EscalatedOptions> _options;
    private readonly ILogger<NewsletterDispatcher> _logger;

    public NewsletterDispatcher(
        EscalatedDbContext db,
        NewsletterRenderer renderer,
        INewsletterEmailSender sender,
        INewsletterRateLimitStore rateLimit,
        INewsletterClock clock,
        IOptions<EscalatedOptions> options,
        ILogger<NewsletterDispatcher> logger)
    {
        _db = db;
        _renderer = renderer;
        _sender = sender;
        _rateLimit = rateLimit;
        _clock = clock;
        _options = options;
        _logger = logger;
    }

    public async Task DispatchBatchAsync(CancellationToken ct = default)
    {
        if (!_options.Value.EnableNewsletters)
            return;

        await ReclaimStuckRowsAsync(ct);

        var batchSize = Math.Max(1, _options.Value.Newsletters.BatchSize);
        var rateLimit = Math.Max(1, _options.Value.Newsletters.RateLimitPerMinute);
        for (var i = 0; i < batchSize; i++)
        {
            var now = _clock.UtcNow;
            var minuteKey = $"escalated:newsletters:sent:{now:yyyyMMddHHmm}";
            var sentThisMinute = _rateLimit.Get(minuteKey);
            if (sentThisMinute >= rateLimit) break;

            // Claimed one at a time, right before it is sent: a pause works at once, and no other run
            // takes a delivery back that waits for its turn here.
            var pending = _db.NewsletterDeliveries.Where(d => d.Status == "pending" && d.Newsletter!.Status == "sending"
                && (d.NextAttemptAt == null || d.NextAttemptAt <= now));
            var id = await pending.OrderBy(d => d.Id).Select(d => (long?)d.Id).FirstOrDefaultAsync(ct);
            if (id is null) break;

            // Another run may have read the same one: only the run whose update still finds it sends it.
            if (await pending.Where(d => d.Id == id).ExecuteUpdateAsync(set => set
                    .SetProperty(d => d.Status, "queued")
                    .SetProperty(d => d.ClaimedAt, now), ct) == 0)
                continue;

            _rateLimit.Put(minuteKey, sentThisMinute + 1, now.AddMinutes(2));
            await DispatchOneAsync(id.Value, ct);
        }

        await FinalizeCompletedNewslettersAsync(ct);
        await CheckAutoPauseAcrossActiveNewslettersAsync(ct);
    }

    private async Task DispatchOneAsync(long deliveryId, CancellationToken ct)
    {
        var delivery = await _db.NewsletterDeliveries
            .Include(d => d.Newsletter)!.ThenInclude(n => n!.Template)
            .Include(d => d.Contact)
            .SingleOrDefaultAsync(d => d.Id == deliveryId, ct);

        if (delivery?.Newsletter is null || delivery.Contact is null)
            return;

        // The context may still hold it as it was before the claim.
        await _db.Entry(delivery).ReloadAsync(ct);

        try
        {
            var html = _renderer.Render(delivery, delivery.Newsletter, delivery.Contact, delivery.Newsletter.Template);
            await _sender.SendAsync(delivery, html, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Newsletter delivery {DeliveryId} failed", delivery.Id);
            var attempts = (short)(delivery.AttemptCount + 1);
            delivery.AttemptCount = attempts;
            delivery.ClaimedAt = null;

            if (attempts >= BackoffMinutes.Length)
            {
                delivery.Status = "failed";
                delivery.FailureReason = ex.Message;
                delivery.NextAttemptAt = null;
            }
            else
            {
                delivery.Status = "pending";
                delivery.NextAttemptAt = _clock.UtcNow.AddMinutes(BackoffMinutes[attempts - 1]);
            }

            await _db.SaveChangesAsync(ct);
            return;
        }

        // The mail is out. Whatever happens now, also a shutdown, it is not to be sent again.
        var sentAt = _clock.UtcNow;
        var newsletterId = delivery.NewsletterId;
        try
        {
            await MarkSentAsync(deliveryId, newsletterId, sentAt);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Newsletter delivery {DeliveryId} was sent, but saving that failed. Trying once more.", deliveryId);
            await MarkSentAsync(deliveryId, newsletterId, sentAt);
        }
    }

    /// <summary>Marks a delivery sent and counts it, together and only once however often this runs.</summary>
    private Task MarkSentAsync(long deliveryId, int newsletterId, DateTime sentAt)
    {
        _db.ChangeTracker.Clear();

        async Task MarkAsync(CancellationToken token)
        {
            if (await _db.NewsletterDeliveries.Where(d => d.Id == deliveryId && d.SentAt == null).ExecuteUpdateAsync(set => set
                    .SetProperty(d => d.Status, "sent")
                    .SetProperty(d => d.SentAt, sentAt)
                    .SetProperty(d => d.ClaimedAt, (DateTime?)null)
                    .SetProperty(d => d.NextAttemptAt, (DateTime?)null), token) == 0)
                return;

            await _db.Newsletters.Where(n => n.Id == newsletterId).ExecuteUpdateAsync(set => set
                .SetProperty(n => n.SummarySent, n => n.SummarySent + 1)
                .SetProperty(n => n.UpdatedAt, sentAt), token);
        }

        // Inside the caller's transaction no other can be started: both are saved with it.
        if (_db.Database.CurrentTransaction is not null || _db.Database.GetEnlistedTransaction() is not null
            || Transaction.Current is not null)
            return MarkAsync(CancellationToken.None);

        return _db.Database.CreateExecutionStrategy().ExecuteInTransactionAsync(
            MarkAsync,
            token => _db.NewsletterDeliveries.AnyAsync(d => d.Id == deliveryId && d.SentAt != null, token),
            CancellationToken.None);
    }

    private async Task ReclaimStuckRowsAsync(CancellationToken ct)
    {
        var cutoff = _clock.UtcNow.AddMinutes(-Math.Max(1, _options.Value.Newsletters.ClaimTimeoutMinutes));
        await _db.NewsletterDeliveries
            .Where(d => d.Status == "queued" && d.ClaimedAt != null && d.ClaimedAt < cutoff)
            .ExecuteUpdateAsync(set => set
                .SetProperty(d => d.Status, "pending")
                .SetProperty(d => d.ClaimedAt, (DateTime?)null), ct);
    }

    private async Task FinalizeCompletedNewslettersAsync(CancellationToken ct)
    {
        var sending = await _db.Newsletters.Where(n => n.Status == "sending").ToListAsync(ct);
        foreach (var newsletter in sending)
        {
            var hasRemaining = await _db.NewsletterDeliveries.AnyAsync(
                d => d.NewsletterId == newsletter.Id && (d.Status == "pending" || d.Status == "queued"),
                ct);

            if (!hasRemaining)
            {
                newsletter.Status = "sent";
                newsletter.SentAt ??= _clock.UtcNow;
                newsletter.UpdatedAt = _clock.UtcNow;
            }
        }

        await _db.SaveChangesAsync(ct);
    }

    private async Task CheckAutoPauseAcrossActiveNewslettersAsync(CancellationToken ct)
    {
        var threshold = Math.Max(1, _options.Value.Newsletters.AutoPauseThreshold);
        var rate = _options.Value.Newsletters.AutoPauseBounceRate;
        var sending = await _db.Newsletters.Where(n => n.Status == "sending").ToListAsync(ct);

        foreach (var newsletter in sending)
        {
            var firstTerminal = await _db.NewsletterDeliveries
                .Where(d => d.NewsletterId == newsletter.Id &&
                    (d.Status == "sent" || d.Status == "bounced" || d.Status == "complained" || d.Status == "failed"))
                .OrderBy(d => d.Id)
                .Take(threshold)
                .Select(d => d.Status)
                .ToListAsync(ct);

            if (firstTerminal.Count < threshold)
                continue;

            var bounced = firstTerminal.Count(s => s == "bounced");
            if (bounced / (double)threshold >= rate)
            {
                newsletter.Status = "paused";
                newsletter.UpdatedAt = _clock.UtcNow;
                _logger.LogWarning(
                    "Newsletter {NewsletterId} auto-paused due to bounce rate {Bounced}/{Sampled}",
                    newsletter.Id,
                    bounced,
                    threshold);
            }
        }

        await _db.SaveChangesAsync(ct);
    }
}
