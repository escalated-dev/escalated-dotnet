using System.Collections.Concurrent;

namespace Escalated.Services.Ai;

/// <summary>
/// The per-agent AI assist limit: at most N requests in any 60 seconds. Counters
/// live in memory, per process, like the other in-process limiters here.
/// </summary>
public sealed class AiRateLimiter
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _hits = new();

    /// <summary>Counts a request and answers true, or answers false when the agent is over the limit.</summary>
    public bool Attempt(string key, int max)
    {
        var queue = _hits.GetOrAdd(key, _ => new Queue<DateTime>());
        lock (queue)
        {
            var now = DateTime.UtcNow;
            while (queue.Count > 0 && now - queue.Peek() >= Window) queue.Dequeue();
            if (queue.Count >= Math.Max(1, max)) return false;
            queue.Enqueue(now);
            return true;
        }
    }

    /// <summary>Seconds until the oldest counted request leaves the window; at least 1.</summary>
    public int RetryAfter(string key)
    {
        if (!_hits.TryGetValue(key, out var queue)) return 1;
        lock (queue)
        {
            if (queue.Count == 0) return 1;
            var wait = queue.Peek() + Window - DateTime.UtcNow;
            return Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
        }
    }
}
