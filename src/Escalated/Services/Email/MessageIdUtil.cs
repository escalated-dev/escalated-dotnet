using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Escalated.Services.Email;

/// <summary>
/// Pure helpers for RFC 5322 Message-ID threading and signed Reply-To
/// addresses. Mirrors the NestJS reference
/// <c>escalated-nestjs/src/services/email/message-id.ts</c> and the
/// Spring <c>dev.escalated.services.email.MessageIdUtil</c>.
///
/// <para>Message-ID format:</para>
/// <list type="bullet">
///   <item><c>&lt;ticket-{ticketId}@{domain}&gt;</c> — initial ticket email</item>
///   <item><c>&lt;ticket-{ticketId}-reply-{replyId}@{domain}&gt;</c> — agent reply</item>
/// </list>
///
/// <para>Signed Reply-To format:
/// <c>reply+{ticketId}.{hmac8}@{domain}</c></para>
///
/// <para>The signed Reply-To carries ticket identity even when clients
/// strip our Message-ID / In-Reply-To headers — the inbound provider
/// webhook verifies the 8-char HMAC-SHA256 prefix before routing.</para>
///
/// <para>Agent Reply-To format (agent reply by email):
/// <c>reply+{ticketId}.a{userId}.{mac16}@{domain}</c>. Given only to a staff
/// member's notifications. It names the ticket and the recipient, and the MAC
/// (the first 16 hex characters of HMAC-SHA256 over
/// <c>"{ticketId}|{userId}|agent"</c>) binds the two, so it cannot be edited to
/// point at another ticket or another person. The requester format above is
/// unchanged. See docs/agent-email-replies.md.</para>
/// </summary>
public static class MessageIdUtil
{
    private static readonly Regex TicketIdPattern =
        new(@"ticket-(\d+)(?:-reply-\d+)?@", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReplyLocalPattern =
        new(@"^reply\+(\d+)\.([a-f0-9]{8})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AgentUserIdPattern =
        new(@"^[A-Za-z0-9-]{1,64}$", RegexOptions.Compiled);

    private static readonly Regex AgentReplyLocalPattern =
        new(@"^reply\+(\d+)\.a([A-Za-z0-9-]{1,64})\.([a-f0-9]{16})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Hex characters of HMAC-SHA256 kept in an agent Reply-To (64 bits): long
    /// enough that guessing one is not practical, short enough that the local
    /// part stays under 64 characters for most ids.
    /// </summary>
    public const int AgentMacLength = 16;

    /// <summary>
    /// Build an RFC 5322 Message-ID. Pass <c>null</c> for <paramref name="replyId"/>
    /// on the initial ticket email; the <c>-reply-{id}</c> tail is
    /// appended only when <paramref name="replyId"/> is non-null.
    /// </summary>
    public static string BuildMessageId(long ticketId, long? replyId, string domain)
    {
        var body = replyId.HasValue
            ? $"ticket-{ticketId}-reply-{replyId.Value}"
            : $"ticket-{ticketId}";
        return $"<{body}@{domain}>";
    }

    /// <summary>
    /// Extract the ticket id from a Message-ID we issued. Accepts the
    /// header value with or without angle brackets. Returns <c>null</c>
    /// when the input doesn't match our shape.
    /// </summary>
    public static long? ParseTicketIdFromMessageId(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        var match = TicketIdPattern.Match(raw);
        if (!match.Success) return null;
        return long.TryParse(match.Groups[1].Value, out var id) ? id : null;
    }

    /// <summary>
    /// Build a signed Reply-To address.
    /// </summary>
    public static string BuildReplyTo(long ticketId, string secret, string domain)
        => $"reply+{ticketId}.{Sign(ticketId, secret)}@{domain}";

    /// <summary>
    /// Verify a reply-to address (full <c>local@domain</c> or just the
    /// local part). Returns the ticket id on match, <c>null</c> otherwise.
    /// </summary>
    public static long? VerifyReplyTo(string? address, string secret)
    {
        if (string.IsNullOrEmpty(address)) return null;
        var at = address.IndexOf('@');
        var local = at > 0 ? address[..at] : address;
        var match = ReplyLocalPattern.Match(local);
        if (!match.Success) return null;
        if (!long.TryParse(match.Groups[1].Value, out var ticketId)) return null;
        var expected = Sign(ticketId, secret);
        return CryptographicOperations.FixedTimeEquals(
                   Encoding.ASCII.GetBytes(expected.ToLowerInvariant()),
                   Encoding.ASCII.GetBytes(match.Groups[2].Value.ToLowerInvariant()))
            ? ticketId
            : null;
    }

    /// <summary>
    /// Build an agent Reply-To, <c>reply+{ticketId}.a{userId}.{mac16}@{domain}</c>.
    /// Returns <c>null</c> when the secret is empty or the user id cannot be
    /// written into an address (it must match <c>[A-Za-z0-9-]{1,64}</c>); such a
    /// recipient keeps the ticket's Reply-To.
    /// </summary>
    public static string? BuildAgentReplyTo(long ticketId, string userId, string secret, string domain)
    {
        if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(userId) || !AgentUserIdPattern.IsMatch(userId))
        {
            return null;
        }

        return $"reply+{ticketId}.a{userId}.{SignAgent(ticketId, userId, secret)}@{domain}";
    }

    /// <summary>
    /// Whether an address has the agent Reply-To shape. Says nothing about
    /// whether its MAC is valid: use <see cref="VerifyAgentReplyTo"/> for that.
    /// </summary>
    public static bool IsAgentReplyTo(string? address) => ParseAgentReplyTo(address) is not null;

    /// <summary>
    /// Verify an agent Reply-To (full address or local part). Returns the ticket
    /// id and the user id, spelled as in the address (ids may be integers, UUIDs
    /// or ULIDs), when the MAC matches; <c>null</c> otherwise. The MAC is
    /// compared in constant time and without regard to case.
    /// </summary>
    public static (long TicketId, string UserId)? VerifyAgentReplyTo(string? address, string secret)
    {
        if (string.IsNullOrEmpty(secret)) return null;
        var parsed = ParseAgentReplyTo(address);
        if (parsed is null) return null;

        var (ticketId, userId, mac) = parsed.Value;
        var expected = SignAgent(ticketId, userId, secret);
        return CryptographicOperations.FixedTimeEquals(
                   Encoding.ASCII.GetBytes(expected),
                   Encoding.ASCII.GetBytes(mac.ToLowerInvariant()))
            ? (ticketId, userId)
            : null;
    }

    private static (long TicketId, string UserId, string Mac)? ParseAgentReplyTo(string? address)
    {
        if (string.IsNullOrEmpty(address)) return null;
        var at = address.LastIndexOf('@');
        var local = at >= 0 ? address[..at] : address;
        var match = AgentReplyLocalPattern.Match(local);
        if (!match.Success) return null;
        if (!long.TryParse(match.Groups[1].Value, out var ticketId)) return null;
        return (ticketId, match.Groups[2].Value, match.Groups[3].Value);
    }

    /// <summary>
    /// HMAC-SHA256 over <c>"{ticketId}|{userId}|agent"</c>, first
    /// <see cref="AgentMacLength"/> hex characters. The "agent" suffix keeps it
    /// from equalling a MAC made for another purpose with the same key.
    /// </summary>
    private static string SignAgent(long ticketId, string userId, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var digest = hmac.ComputeHash(Encoding.UTF8.GetBytes($"{ticketId}|{userId}|agent"));
        return Convert.ToHexString(digest).ToLowerInvariant()[..AgentMacLength];
    }

    private static string Sign(long ticketId, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var digest = hmac.ComputeHash(Encoding.UTF8.GetBytes(ticketId.ToString()));
        return Convert.ToHexString(digest, 0, 4).ToLowerInvariant();
    }
}
