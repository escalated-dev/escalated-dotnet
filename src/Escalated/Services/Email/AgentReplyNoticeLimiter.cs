using System.Threading.RateLimiting;

namespace Escalated.Services.Email;

/// <summary>
/// Caps the notices sent to a staff member whose emailed replies are rejected, so
/// a loop of rejections (a misconfigured forwarder, say) sends only a few. Register
/// your own implementation before <c>AddEscalated()</c> to count somewhere every
/// instance shares; the default counts in process memory.
/// </summary>
public interface IAgentReplyNoticeLimiter
{
    /// <summary>Takes one notice from <paramref name="userId"/>'s allowance; false when it is used up.</summary>
    bool TryAcquire(string userId);
}

/// <summary>
/// The default <see cref="IAgentReplyNoticeLimiter"/>: <see cref="NoticesPerHour"/>
/// notices per person in a fixed one-hour window, in process memory.
/// </summary>
public sealed class MemoryAgentReplyNoticeLimiter : IAgentReplyNoticeLimiter, IDisposable
{
    /// <summary>Same allowance as escalated-laravel.</summary>
    public const int NoticesPerHour = 3;

    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(
        userId => RateLimitPartition.GetFixedWindowLimiter(userId, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = NoticesPerHour,
            Window = TimeSpan.FromHours(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        }));

    public bool TryAcquire(string userId)
    {
        using var lease = _limiter.AttemptAcquire(userId);
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}
