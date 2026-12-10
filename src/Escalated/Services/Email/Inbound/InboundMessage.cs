using System.Text.RegularExpressions;

namespace Escalated.Services.Email.Inbound;

/// <summary>
/// Transport-agnostic representation of an inbound email, independent
/// of the source adapter (Postmark, Mailgun, SES, IMAP, etc.).
///
/// Adapters normalize their webhook payload into this shape; the
/// <see cref="InboundEmailService"/> then routes it to a ticket by
/// parsing canonical Message-IDs out of <see cref="InReplyTo"/> /
/// <see cref="References"/> + verifying the signed Reply-To on
/// <see cref="ToEmail"/>.
/// </summary>
public sealed record InboundMessage
{
    /// <summary>Required — the sender's email address.</summary>
    public required string FromEmail { get; init; }

    public string? FromName { get; init; }

    /// <summary>
    /// Required — the recipient address we received this at. For a
    /// reply to a ticket notification, this is the signed Reply-To
    /// we set on outbound (<c>reply+{id}.{hmac8}@{domain}</c>).
    /// </summary>
    public required string ToEmail { get; init; }

    public required string Subject { get; init; }

    public string? BodyText { get; init; }
    public string? BodyHtml { get; init; }

    /// <summary>The Message-ID header on this inbound message.</summary>
    public string? MessageId { get; init; }

    /// <summary>The In-Reply-To header, parsed out of the payload.</summary>
    public string? InReplyTo { get; init; }

    /// <summary>
    /// The References header. May contain multiple Message-IDs
    /// separated by whitespace.
    /// </summary>
    public string? References { get; init; }

    public IReadOnlyDictionary<string, string> Headers { get; init; } =
        new Dictionary<string, string>();

    public IReadOnlyList<InboundAttachment> Attachments { get; init; } =
        Array.Empty<InboundAttachment>();

    /// <summary>
    /// Sender-authentication results from the receiving side (SES receipt
    /// verdicts, or the first Authentication-Results header), or null when the
    /// adapter has none. Only agent replies by email read it.
    /// </summary>
    public SenderAuthenticationResult? Authentication { get; init; }

    /// <summary>
    /// Best body content (plain text preferred, HTML fallback).
    /// </summary>
    public string Body => BodyText ?? BodyHtml ?? string.Empty;

    private static readonly Regex AddressPattern =
        new(@"[^\s<>,;:""'()]+@[^\s<>,;:""'()]+", RegexOptions.Compiled);

    private static readonly string[] RecipientHeaders = { "To", "Delivered-To", "X-Original-To" };

    /// <summary>
    /// Every address this message was delivered to, as far as we can tell: the
    /// adapter's recipient, then the To, Delivered-To and X-Original-To headers,
    /// in that order, without duplicates (compared ignoring case; the first
    /// spelling is kept, since a user id in the address may be case-sensitive).
    /// </summary>
    public IReadOnlyList<string> RecipientAddresses()
    {
        var values = new List<string?> { ToEmail };
        foreach (var name in RecipientHeaders)
        {
            values.AddRange(Headers.Where(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value));
        }

        var addresses = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
        {
            foreach (Match match in AddressPattern.Matches(value ?? string.Empty))
            {
                if (seen.Add(match.Value)) addresses.Add(match.Value);
            }
        }

        return addresses;
    }

    /// <summary>The domain of the From address, lower-cased.</summary>
    public string FromDomain
    {
        get
        {
            var at = FromEmail.LastIndexOf('@');
            return at < 0 ? string.Empty : FromEmail[(at + 1)..].Trim().ToLowerInvariant();
        }
    }

    /// <summary>
    /// Whether the message was sent automatically rather than by a person (an
    /// out-of-office or other responder): Auto-Submitted other than "no"
    /// (RFC 3834), Precedence bulk, junk or auto_reply, or an X-Autoreply or
    /// X-Autorespond header. Header names are matched without regard to case.
    /// </summary>
    public bool IsAutoReply()
    {
        string Header(string name) =>
            Headers.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value?.Trim().ToLowerInvariant()
            ?? string.Empty;

        var autoSubmitted = Header("Auto-Submitted").Split(';')[0].Trim();
        if (autoSubmitted.Length > 0 && autoSubmitted != "no") return true;

        if (Header("Precedence") is "bulk" or "junk" or "auto_reply") return true;

        return Header("X-Autoreply").Length > 0 || Header("X-Autorespond").Length > 0;
    }
}

/// <summary>
/// Inbound attachment representation. Adapters either supply the
/// content inline (small attachments) or a URL (larger attachments
/// the adapter hosts).
/// </summary>
public sealed record InboundAttachment
{
    public required string Name { get; init; }
    public required string ContentType { get; init; }
    public long? SizeBytes { get; init; }

    /// <summary>Inline content (when size fits in the webhook payload).</summary>
    public byte[]? Content { get; init; }

    /// <summary>URL to download content from (Postmark / Mailgun-hosted).</summary>
    public string? DownloadUrl { get; init; }
}
