using System.Text.Json;
using System.Text.RegularExpressions;
using Escalated.Data;
using Escalated.Models;
using Escalated.Services.Newsletter;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authorization;

namespace Escalated.Controllers.Newsletter;

[ApiController]
[NewsletterEnabled]
[Route("escalated/webhooks/newsletter")]
[AllowAnonymous]
public class NewsletterEspWebhookController : ControllerBase
{
    private static readonly Regex MessageIdTokenRegex = new(
        @"n-\d+-([A-Za-z0-9]+)@",
        RegexOptions.Compiled);

    private static readonly Regex LocalMessageIdTokenRegex = new(
        @"^n-\d+-([A-Za-z0-9]+)$",
        RegexOptions.Compiled);

    private static readonly HashSet<string> PostmarkHardBounceTypes = new(StringComparer.Ordinal)
    {
        "HardBounce",
        "BadEmailAddress",
        "BlockedRecipient",
    };

    /// <summary>The Postmark metadata field that carries <c>n-{newsletter}-{token}</c>.</summary>
    private const string MetadataKey = "escalated_message_id";

    private readonly NewsletterTracker _tracker;

    public NewsletterEspWebhookController(NewsletterTracker tracker, EscalatedDbContext db)
    {
        _tracker = tracker;
    }

    [HttpPost("postmark")]
    public async Task<IActionResult> Postmark([FromBody] JsonElement body, CancellationToken ct)
    {
        // MessageID is Postmark's own id; ours comes back in the metadata the mail was sent with.
        var token = FirstToken(
            body.TryGetProperty("Metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object ? GetString(metadata, MetadataKey) : null,
            HeaderValue(body, "Headers"),
            GetString(body, "MessageID"));

        switch (GetString(body, "RecordType"))
        {
            case "Open":
                await _tracker.RecordOpenAsync(token, ct);
                break;
            case "Click":
                await _tracker.RecordClickAsync(token, GetString(body, "OriginalLink") ?? string.Empty, ct);
                break;
            case "Bounce":
                await _tracker.RecordBounceAsync(
                    token,
                    PostmarkHardBounceTypes.Contains(GetString(body, "Type") ?? string.Empty) ? "hard" : "soft",
                    GetString(body, "Description"),
                    ct);
                break;
            case "SpamComplaint":
                await _tracker.RecordComplaintAsync(token, ct);
                break;
        }

        return Ok(new { ok = true });
    }

    [HttpPost("mailgun")]
    public async Task<IActionResult> Mailgun([FromBody] JsonElement body, CancellationToken ct)
    {
        if (!body.TryGetProperty("event-data", out var eventData))
            return Ok(new { ok = true });

        var messageId = string.Empty;
        if (eventData.TryGetProperty("message", out var message) &&
            message.TryGetProperty("headers", out var headers) &&
            headers.TryGetProperty("message-id", out var messageIdEl))
        {
            messageId = messageIdEl.GetString() ?? string.Empty;
        }

        var token = TokenFromMessageId(messageId);

        switch (GetString(eventData, "event"))
        {
            case "opened":
                await _tracker.RecordOpenAsync(token, ct);
                break;
            case "clicked":
                await _tracker.RecordClickAsync(token, GetString(eventData, "url") ?? string.Empty, ct);
                break;
            case "failed":
                var severity = GetString(eventData, "severity");
                var description = string.Empty;
                if (eventData.TryGetProperty("delivery-status", out var deliveryStatus))
                    description = GetString(deliveryStatus, "description") ?? string.Empty;
                await _tracker.RecordBounceAsync(
                    token,
                    severity == "permanent" ? "hard" : "soft",
                    description,
                    ct);
                break;
            case "complained":
                await _tracker.RecordComplaintAsync(token, ct);
                break;
        }

        return Ok(new { ok = true });
    }

    [HttpPost("ses")]
    public async Task<IActionResult> Ses([FromBody] JsonElement body, CancellationToken ct)
    {
        JsonElement message;
        if (body.TryGetProperty("Message", out var messageEl))
        {
            message = messageEl.ValueKind == JsonValueKind.String
                ? JsonDocument.Parse(messageEl.GetString() ?? "{}").RootElement
                : messageEl;
        }
        else
        {
            message = body;
        }

        // mail.messageId is SES's own id; the Message-ID the mail was sent with is among its headers.
        var token = string.Empty;
        if (message.TryGetProperty("mail", out var mail) && mail.ValueKind == JsonValueKind.Object)
        {
            token = FirstToken(
                mail.TryGetProperty("commonHeaders", out var common) && common.ValueKind == JsonValueKind.Object ? GetString(common, "messageId") : null,
                HeaderValue(mail, "headers"),
                GetString(mail, "messageId"));
        }

        var eventType = GetString(message, "eventType") ?? GetString(message, "notificationType");
        switch (eventType)
        {
            case "Open":
                await _tracker.RecordOpenAsync(token, ct);
                break;
            case "Click":
                var link = string.Empty;
                if (message.TryGetProperty("click", out var click))
                    link = GetString(click, "link") ?? string.Empty;
                await _tracker.RecordClickAsync(token, link, ct);
                break;
            case "Bounce":
                var bounceType = string.Empty;
                var bounceSubType = string.Empty;
                if (message.TryGetProperty("bounce", out var bounce))
                {
                    bounceType = GetString(bounce, "bounceType") ?? string.Empty;
                    bounceSubType = GetString(bounce, "bounceSubType") ?? string.Empty;
                }

                await _tracker.RecordBounceAsync(
                    token,
                    bounceType == "Permanent" ? "hard" : "soft",
                    bounceSubType,
                    ct);
                break;
            case "Complaint":
                await _tracker.RecordComplaintAsync(token, ct);
                break;
        }

        return Ok(new { ok = true });
    }

    [HttpPost("sendgrid")]
    public async Task<IActionResult> Sendgrid([FromBody] JsonElement body, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Array)
            return Ok(new { ok = true });

        foreach (var evt in body.EnumerateArray())
        {
            var messageId = GetString(evt, "smtp-id") ?? GetString(evt, "sg_message_id") ?? string.Empty;
            var token = TokenFromMessageId(messageId);

            switch (GetString(evt, "event"))
            {
                case "open":
                    await _tracker.RecordOpenAsync(token, ct);
                    break;
                case "click":
                    await _tracker.RecordClickAsync(token, GetString(evt, "url") ?? string.Empty, ct);
                    break;
                case "bounce":
                    await _tracker.RecordBounceAsync(token, "hard", GetString(evt, "reason"), ct);
                    break;
                case "dropped":
                    await _tracker.RecordBounceAsync(token, "hard", GetString(evt, "reason"), ct);
                    break;
                case "spamreport":
                    await _tracker.RecordComplaintAsync(token, ct);
                    break;
            }
        }

        return Ok(new { ok = true });
    }

    /// <summary>
    /// The delivery an event is about, from the Message-ID the newsletter was sent with
    /// (<c>n-{newsletter}-{token}@...</c>). Never from the recipient's address: anyone can post
    /// here, and an address is no proof of having sent the mail.
    /// </summary>
    private static string TokenFromMessageId(string messageId)
    {
        var match = MessageIdTokenRegex.Match(messageId);
        if (match.Success)
            return match.Groups[1].Value;

        var local = messageId.Split('@')[0];
        var localMatch = LocalMessageIdTokenRegex.Match(local);
        return localMatch.Success ? localMatch.Groups[1].Value : string.Empty;
    }

    private static string FirstToken(params string?[] messageIds) =>
        messageIds.Select(id => TokenFromMessageId(id ?? string.Empty)).FirstOrDefault(token => token.Length > 0) ?? string.Empty;

    /// <summary>The Message-ID in a provider's <c>[{name, value}]</c> list of the mail's headers.</summary>
    private static string? HeaderValue(JsonElement parent, string property) =>
        parent.TryGetProperty(property, out var headers) && headers.ValueKind == JsonValueKind.Array
            ? headers.EnumerateArray()
                .Where(h => h.ValueKind == JsonValueKind.Object
                    && string.Equals(GetString(h, "name") ?? GetString(h, "Name"), "Message-ID", StringComparison.OrdinalIgnoreCase))
                .Select(h => GetString(h, "value") ?? GetString(h, "Value"))
                .FirstOrDefault()
            : null;

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
