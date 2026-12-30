using Escalated.Models.Newsletter;

namespace Escalated.Services.Newsletter;

public interface INewsletterClock
{
    DateTime UtcNow { get; }
}

public class SystemNewsletterClock : INewsletterClock
{
    public DateTime UtcNow => DateTime.UtcNow;
}

public interface INewsletterEmailSender
{
    /// <summary>
    /// Sends one mail. Give it the Message-ID <c>n-{NewsletterId}-{TrackingToken}@your-domain</c>:
    /// the provider webhooks find the delivery by it. Postmark replaces the Message-ID, so there
    /// also send it as the metadata field <c>escalated_message_id</c>. For SES, have the
    /// notifications include the original headers.
    /// </summary>
    Task SendAsync(NewsletterDelivery delivery, string html, CancellationToken ct = default);
}

public class NullNewsletterEmailSender : INewsletterEmailSender
{
    public Task SendAsync(NewsletterDelivery delivery, string html, CancellationToken ct = default) =>
        throw new InvalidOperationException("Newsletter mailer is not configured.");
}

public interface INewsletterRateLimitStore
{
    int Get(string key);
    void Put(string key, int value, DateTime expiresAtUtc);
}

public class MemoryNewsletterRateLimitStore : INewsletterRateLimitStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (int Count, DateTime ExpiresAtUtc)> _entries = new();

    public int Get(string key)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
                return 0;

            if (entry.ExpiresAtUtc <= DateTime.UtcNow)
            {
                _entries.Remove(key);
                return 0;
            }

            return entry.Count;
        }
    }

    public void Put(string key, int value, DateTime expiresAtUtc)
    {
        lock (_gate)
        {
            _entries[key] = (value, expiresAtUtc);
        }
    }
}
