using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Escalated.Authorization;
using Escalated.Data;
using Escalated.Enums;
using Escalated.Models;
using Escalated.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Escalated.Configuration;

namespace Escalated.Services.Email.Inbound;

/// <summary>
/// Orchestrates the full inbound email pipeline:
/// <c>parser output → router resolution → reply-on-existing or
/// create-new-ticket</c>.
///
/// <para>Called from <see cref="Controllers.InboundEmailController"/>
/// after the parser normalizes the provider payload and the router
/// decides whether this is a reply or a new ticket. Writes the
/// <see cref="InboundEmail"/> audit row transition and delegates to
/// <see cref="TicketService.AddReplyAsync"/> or
/// <see cref="TicketService.CreateAsync"/>.</para>
///
/// <para>A thread match alone is not enough to post: the sender must
/// be the ticket's requester (guest email, contact email, or the
/// requester user's email, compared case-insensitively), and the reply
/// is posted as that requester, never as an identity named by the
/// unauthenticated <c>From</c> header. Anything else becomes a new
/// ticket, and only an accepted reply reopens a resolved or closed
/// ticket.</para>
///
/// <para>Attachments are stored on the reply (or, for a new ticket, the
/// ticket): inline content through <see cref="IAttachmentStorage"/>,
/// provider-hosted files (Mailgun) through <see cref="AttachmentDownloader"/>.
/// Like Laravel, at most <c>Attachments.MaxPerReply</c> are kept, and files over
/// <c>Attachments.MaxSizeKb</c> or with executable/script extensions are skipped.
/// A hosted file that could not be fetched is returned in
/// <see cref="ProcessResult.PendingAttachmentDownloads"/> so the host can
/// retry it.</para>
///
/// <para>Agent reply by email (off by default, see docs/agent-email-replies.md):
/// a message sent to a staff member's own signed Reply-To
/// (<c>reply+{ticket}.a{user}.{mac}@{domain}</c>) is handled by
/// <see cref="ProcessAgentReplyAsync"/>. It posts on the ticket as that staff
/// member or is rejected, and never opens a ticket.</para>
/// </summary>
public class InboundEmailService
{
    // Rejection codes for an agent's emailed reply, in the order they are checked.
    // Same codes as escalated-laravel's InboundEmailService::REJECT_*.
    public const string RejectInvalidAddress = "invalid_address";
    public const string RejectUnknownUser = "unknown_user";
    public const string RejectTicketNotFound = "ticket_not_found";
    public const string RejectSenderMismatch = "sender_mismatch";
    public const string RejectNoAccess = "no_access";
    public const string RejectDomainNotAllowed = "domain_not_allowed";
    public const string RejectNotAuthenticated = "not_authenticated";
    public const string RejectAuthenticationNotConfigured = "authentication_not_configured";
    public const string RejectEmptyBody = "empty_body";

    /// <summary>Rejections that send no notice: the address does not prove who the user is.</summary>
    private static readonly HashSet<string> SilentRejections = new() { RejectInvalidAddress, RejectUnknownUser };

    /// <summary>A first line of exactly this (any case) makes an agent's emailed reply an internal note.</summary>
    public const string NoteCommand = "#note";

    private static readonly Regex HtmlLineBreak =
        new(@"<br\s*/?>|</(p|div|li|h[1-6])>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlNoteCommand =
        new(@"#note\s*(<br\s*/?>)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LineBreak = new(@"\r\n|\r|\n", RegexOptions.Compiled);

    /// <summary>Used only when the service is built by hand without one.</summary>
    private static readonly MemoryAgentReplyNoticeLimiter FallbackNoticeLimiter = new();

    private readonly EscalatedDbContext _db;
    private readonly TicketService _tickets;
    private readonly InboundEmailRouter _router;
    private readonly ILogger<InboundEmailService> _logger;
    private readonly IUserDirectory? _users;
    private readonly IAttachmentStorage? _storage;
    private readonly AttachmentDownloader? _downloader;
    private readonly AttachmentOptions _attachmentOptions;
    private readonly InboundEmailSettings _replySettings;
    private readonly TicketAccess? _access;
    private readonly AccessControl? _accessControl;
    private readonly IEscalatedNotificationSender? _notifications;
    private readonly IAgentReplyNoticeLimiter _noticeLimiter;

    /// <summary>Never accepted from inbound email or page uploads (same list as Laravel).</summary>
    internal static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "exe", "bat", "cmd", "com", "msi", "scr", "pif", "vbs", "vbe",
        "js", "jse", "wsf", "wsh", "ps1", "psm1", "psd1", "reg",
        "cpl", "hta", "inf", "lnk", "sct", "shb", "sys", "drv",
        "php", "phtml", "php3", "php4", "php5", "phar",
        "sh", "bash", "csh", "ksh", "pl", "py", "rb",
        "dll", "so", "dylib",
    };

    public InboundEmailService(
        EscalatedDbContext db,
        TicketService tickets,
        InboundEmailRouter router,
        ILogger<InboundEmailService> logger,
        IUserDirectory? users = null,
        IAttachmentStorage? storage = null,
        AttachmentDownloader? downloader = null,
        IOptions<EscalatedOptions>? options = null,
        InboundEmailSettings? replySettings = null,
        TicketAccess? access = null,
        AccessControl? accessControl = null,
        IEscalatedNotificationSender? notifications = null,
        IAgentReplyNoticeLimiter? noticeLimiter = null)
    {
        _db = db;
        _tickets = tickets;
        _router = router;
        _logger = logger;
        _users = users;
        _storage = storage;
        _downloader = downloader;
        _attachmentOptions = options?.Value.Attachments ?? new AttachmentOptions();
        _replySettings = replySettings ?? new InboundEmailSettings(new SettingsService(db), router.Options);
        _access = access;
        _accessControl = accessControl;
        _notifications = notifications;
        _noticeLimiter = noticeLimiter ?? FallbackNoticeLimiter;
    }

    private string InboundSecret => _router.Options.Email.InboundSecret;

    /// <summary>
    /// Process a parsed inbound message against the existing audit
    /// row. Returns a <see cref="ProcessResult"/> carrying the
    /// outcome (matched + reply id, or new ticket id, or skipped).
    /// </summary>
    public async Task<ProcessResult> ProcessAsync(
        InboundMessage message,
        InboundEmail inboundEmail,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(message.MessageId))
            return await RouteAsync(message, inboundEmail, _tickets, ct);

        var identity = message.FromEmail.Trim().ToLowerInvariant() + "\0" + message.MessageId.Trim();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        var receipts = _db.InboundEmails.AsNoTracking().Where(row => row.DeliveryKey == key);
        var prior = await receipts.SingleOrDefaultAsync(ct);
        if (prior is not null)
            return await ReplayAsync(prior, inboundEmail, ct);

        // Reserve the unique key before routing. Keep both the receipt and all
        // ticket writes in the same transaction so a failed delivery can retry.
        await using var transaction = _db.Database.IsRelational() && _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(ct) : null;
        inboundEmail.DeliveryKey = key;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (transaction is not null)
        {
            await transaction.RollbackAsync(ct);
            inboundEmail.DeliveryKey = null;
            // A competing request might have committed while this one waited.
            prior = await receipts.SingleOrDefaultAsync(ct);
            if (prior is null) throw;
            return await ReplayAsync(prior, inboundEmail, ct);
        }

        var afterCommit = new List<Func<Task>>();
        var tickets = transaction is null ? _tickets : _tickets.DeferEvents(afterCommit);
        var result = await RouteAsync(message, inboundEmail, tickets, ct);
        inboundEmail.RejectionReason = result.Reason;
        inboundEmail.InternalNote = result.IsInternalNote;
        await _db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        foreach (var dispatch in afterCommit) await dispatch();
        return result;
    }

    private async Task<ProcessResult> ReplayAsync(InboundEmail prior, InboundEmail attempt, CancellationToken ct)
    {
        attempt.Status = prior.Status;
        attempt.ProcessedAt = DateTime.UtcNow;
        attempt.TicketId = prior.TicketId;
        attempt.ReplyId = prior.ReplyId;
        attempt.RejectionReason = prior.RejectionReason;
        attempt.InternalNote = prior.InternalNote;
        // The receipt of a purged ticket: its text was cleared, so the copy's is not kept either.
        if (prior.TicketId is null && (prior.FromEmail.Length == 0 || prior.Status is "created" or "replied"))
        {
            attempt.FromEmail = string.Empty;
            attempt.FromName = attempt.ToEmail = attempt.Subject = attempt.BodyText = attempt.BodyHtml = null;
        }

        await _db.SaveChangesAsync(ct);
        return new ProcessResult
        {
            Outcome = prior.Status switch
            {
                "created" => ProcessOutcome.CreatedNew,
                "replied" => ProcessOutcome.RepliedToExisting,
                "rejected" => ProcessOutcome.Rejected,
                "ignored" => ProcessOutcome.Ignored,
                _ => ProcessOutcome.Skipped,
            },
            TicketId = prior.TicketId,
            ReplyId = prior.ReplyId,
            Reason = prior.RejectionReason,
            IsInternalNote = prior.InternalNote,
        };
    }

    private async Task<ProcessResult> RouteAsync(InboundMessage message, InboundEmail inboundEmail,
        TicketService tickets, CancellationToken ct)
    {
        // A reply sent to a staff member's own Reply-To. Handled completely
        // here: it posts on the ticket as that staff member or is rejected,
        // and never opens a ticket.
        // Reserve old agent addresses even after the host turns off replies.
        var agentAddress = message.RecipientAddresses().FirstOrDefault(MessageIdUtil.IsAgentReplyTo);
        if (agentAddress is not null)
        {
            return await ProcessAgentReplyAsync(message, agentAddress, inboundEmail, tickets, ct);
        }

        var ticket = await _router.ResolveTicketAsync(message, ct);
        var author = ticket is null ? null : await ResolveReplyAuthorAsync(ticket, message, ct);

        if (ticket is not null && author is not null)
        {
            var reply = await tickets.AddReplyAsync(
                ticket,
                body: await RequesterReplyBodyAsync(message, ct),
                authorId: author.AuthorId,
                authorType: "inbound_email",
                isNote: false,
                ct: ct);

            // reopen_on_requester_reply: by default (always) a resolved or
            // closed ticket is reopened, as before.
            await ReopenAfterReplyAsync(tickets, ticket, InboundEmailSettings.RequesterReply, author.AuthorId, ct);

            inboundEmail.TicketId = ticket.Id;
            inboundEmail.ReplyId = reply.Id;
            inboundEmail.Status = "replied";
            inboundEmail.ProcessedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);

            var replyPending = await StoreAttachmentsAsync(message, ticket.Id, reply.Id, ct);

            return new ProcessResult
            {
                Outcome = ProcessOutcome.RepliedToExisting,
                TicketId = ticket.Id,
                ReplyId = reply.Id,
                PendingAttachmentDownloads = replyPending,
            };
        }

        if (ticket is not null)
        {
            _logger.LogInformation(
                "[InboundEmailService] Inbound email {InboundId} matched ticket #{TicketId} but not its requester; opening a new ticket",
                inboundEmail.Id, ticket.Id);
        }

        // Skip SNS subscription confirmations / bounce echoes — these
        // match on neither threading nor subject and have no human
        // content to create a ticket from.
        if (IsNoiseEmail(message))
        {
            inboundEmail.Status = "skipped";
            inboundEmail.ProcessedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);

            return new ProcessResult { Outcome = ProcessOutcome.Skipped };
        }

        var newTicket = await tickets.CreateAsync(
            subject: string.IsNullOrWhiteSpace(message.Subject) ? "(no subject)" : message.Subject,
            description: message.Body,
            guestName: message.FromName,
            guestEmail: message.FromEmail,
            ct: ct);

        inboundEmail.TicketId = newTicket.Id;
        inboundEmail.Status = "created";
        inboundEmail.ProcessedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "[InboundEmailService] Created ticket #{TicketId} from inbound email {InboundId}",
            newTicket.Id, inboundEmail.Id);

        var ticketPending = await StoreAttachmentsAsync(message, newTicket.Id, null, ct);

        return new ProcessResult
        {
            Outcome = ProcessOutcome.CreatedNew,
            TicketId = newTicket.Id,
            PendingAttachmentDownloads = ticketPending,
        };
    }

    /// <summary>
    /// Decide who a threaded inbound email may post as. Returns the
    /// requester (a user id, or a null id for a guest reply) when the
    /// <c>From</c> address is the ticket's guest email, its contact's
    /// email, or its requester user's email; returns <c>null</c> when
    /// the sender is anyone else. Staff identity is never derived from
    /// <c>From</c>: an agent writing to the ticket's own address is not the
    /// requester, so the message becomes a new ticket instead. Agent replies by
    /// email go to the agent's signed address and are handled by
    /// <see cref="ProcessAgentReplyAsync"/>.
    /// </summary>
    private async Task<ReplyAuthor?> ResolveReplyAuthorAsync(
        Ticket ticket, InboundMessage message, CancellationToken ct)
    {
        var sender = NormalizeEmail(message.FromEmail);
        if (sender.Length == 0) return null;

        if (NormalizeEmail(ticket.GuestEmail) == sender) return new ReplyAuthor(null);

        if (ticket.ContactId is not null)
        {
            var contactEmail = await _db.Contacts
                .Where(c => c.Id == ticket.ContactId.Value)
                .Select(c => c.Email)
                .FirstOrDefaultAsync(ct);
            if (NormalizeEmail(contactEmail) == sender) return new ReplyAuthor(null);
        }

        if (!string.IsNullOrEmpty(ticket.RequesterId) && _users is not null)
        {
            var requester = await _users.FindAsync(ticket.RequesterId, ct);
            if (requester is not null && NormalizeEmail(requester.Email) == sender)
            {
                return new ReplyAuthor(ticket.RequesterId);
            }
        }

        return null;
    }

    private static string NormalizeEmail(string? email)
        => (email ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>
    /// Post a staff member's emailed reply on the ticket, or reject it. An
    /// automatic reply (out of office) is ignored first, with no notice.
    ///
    /// <para>Identity comes from the signed address alone. Each of these must
    /// hold, in this order, or the message is rejected with the reason shown:</para>
    /// <code>
    /// 1. the address MAC verifies                     invalid_address (no notice)
    /// 2. the user it names exists                     unknown_user (no notice)
    /// 3. the ticket it names exists                   ticket_not_found
    /// 4. From equals the user's stored email          sender_mismatch
    /// 5. the user is staff (agent or admin gate) and
    ///    may reply on the ticket (department and
    ///    account scoping; reply.create, or
    ///    reply.create_internal for a note, while
    ///    roles and permissions are on)                no_access
    /// 6. From's domain is allowed, when a list is set domain_not_allowed
    /// 7. sender authentication passes, when required  not_authenticated, or
    ///    (header results with no trusted
    ///    authserv-id configured)                      authentication_not_configured
    /// 8. text is left after cutting quoted history    empty_body
    /// </code>
    /// <para>A first line of exactly <c>#note</c> makes it an internal note.</para>
    /// </summary>
    private async Task<ProcessResult> ProcessAgentReplyAsync(
        InboundMessage message, string address, InboundEmail inboundEmail, TicketService tickets, CancellationToken ct)
    {
        if (message.IsAutoReply())
        {
            inboundEmail.Status = "ignored";
            inboundEmail.ProcessedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation(
                "[InboundEmailService] Ignored an automatic reply to an agent address (inbound email {InboundId})", inboundEmail.Id);
            return new ProcessResult { Outcome = ProcessOutcome.Ignored };
        }

        var verified = MessageIdUtil.VerifyAgentReplyTo(address, InboundSecret);
        if (verified is null || !await _replySettings.AgentRepliesEnabledAsync(ct))
        {
            return await RejectAgentReplyAsync(inboundEmail, RejectInvalidAddress, null, null, null, null, ct);
        }

        var (ticketId, userId) = verified.Value;

        var agent = _users is null ? null : await _users.FindAsync(userId, ct);
        if (agent is null)
        {
            return await RejectAgentReplyAsync(inboundEmail, RejectUnknownUser, userId, null, null, ticketId, ct);
        }

        var ticket = ticketId is > 0 and <= int.MaxValue
            ? await _db.Tickets.FirstOrDefaultAsync(t => t.Id == (int)ticketId, ct)
            : null;
        if (ticket is null)
        {
            return await RejectAgentReplyAsync(inboundEmail, RejectTicketNotFound, userId, agent, null, ticketId, ct);
        }

        var storedEmail = NormalizeEmail(agent.Email);
        if (storedEmail.Length == 0 || NormalizeEmail(message.FromEmail) != storedEmail)
        {
            return await RejectAgentReplyAsync(inboundEmail, RejectSenderMismatch, userId, agent, ticket, ticketId, ct);
        }

        var (body, isNote) = AgentReplyBody(message);

        if (!await AgentCanReplyAsync(userId, ticket, isNote, ct))
        {
            return await RejectAgentReplyAsync(inboundEmail, RejectNoAccess, userId, agent, ticket, ticketId, ct);
        }

        var allowedDomains = await _replySettings.AgentRepliesAllowedDomainsAsync(ct);
        if (allowedDomains.Count > 0 && !allowedDomains.Contains(message.FromDomain))
        {
            return await RejectAgentReplyAsync(inboundEmail, RejectDomainNotAllowed, userId, agent, ticket, ticketId, ct);
        }

        if (await _replySettings.AgentRepliesRequireAuthenticationAsync(ct))
        {
            var result = SenderAuthentication.Evaluate(
                message.Authentication, message.FromDomain, await _replySettings.TrustedAuthservIdsAsync(ct));
            if (result != SenderAuthentication.ResultPass)
            {
                var reason = result == SenderAuthentication.ResultNotConfigured
                    ? RejectAuthenticationNotConfigured
                    : RejectNotAuthenticated;
                return await RejectAgentReplyAsync(inboundEmail, reason, userId, agent, ticket, ticketId, ct);
            }
        }

        if (QuotedReply.HtmlToText(body).Trim().Length == 0)
        {
            return await RejectAgentReplyAsync(inboundEmail, RejectEmptyBody, userId, agent, ticket, ticketId, ct);
        }

        // Through TicketService, so ReplyCreated fires and the customer is
        // emailed exactly as for a reply typed in the app. A note fires
        // InternalNoteAdded instead and emails no customer.
        var reply = await tickets.AddReplyAsync(
            ticket, body, authorId: userId, authorType: "inbound_email", isNote: isNote, ct: ct);

        inboundEmail.TicketId = ticket.Id;
        inboundEmail.ReplyId = reply.Id;
        await _db.SaveChangesAsync(ct);

        var pending = await StoreAttachmentsAsync(message, ticket.Id, reply.Id, ct);

        if (!isNote)
        {
            await ReopenAfterReplyAsync(tickets, ticket, InboundEmailSettings.AgentReply, userId, ct);
        }

        inboundEmail.Status = "replied";
        inboundEmail.ProcessedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "[InboundEmailService] Agent email reply posted on ticket #{TicketId} (inbound email {InboundId}, internal note: {IsNote})",
            ticket.Id, inboundEmail.Id, isNote);

        return new ProcessResult
        {
            Outcome = ProcessOutcome.RepliedToExisting,
            TicketId = ticket.Id,
            ReplyId = reply.Id,
            IsInternalNote = isNote,
            PendingAttachmentDownloads = pending,
        };
    }

    /// <summary>
    /// Whether the user passes the agent or admin gate and may reply on the
    /// ticket: department visibility and account scoping apply, and while roles
    /// and permissions are on, the reply (or note) permission. Without
    /// <see cref="TicketAccess"/> nothing can be checked, so the answer is no.
    /// </summary>
    private async Task<bool> AgentCanReplyAsync(string userId, Ticket ticket, bool isNote, CancellationToken ct)
    {
        if (_access is null)
        {
            _logger.LogWarning("[InboundEmailService] No TicketAccess available to check an agent's emailed reply; rejecting it");
            return false;
        }

        var principal = await _access.PrincipalAsync(userId);
        if (!await _access.IsAdminAsync(principal) && !await _access.IsAgentAsync(principal)) return false;
        if (_access.IsRestricted && !await _access.CanViewAsync(principal, ticket.Id, ct)) return false;

        return _accessControl is null
            || await _accessControl.AllowsAsync(userId, new[] { isNote ? "reply.create_internal" : "reply.create" }, ct);
    }

    /// <summary>
    /// The text to post for an agent's emailed reply, with quoted history cut,
    /// and whether it is an internal note. Plain text is preferred.
    /// </summary>
    private static (string Body, bool IsNote) AgentReplyBody(InboundMessage message)
    {
        if (!string.IsNullOrEmpty(message.BodyText))
        {
            return ExtractNoteCommand(QuotedReply.StripText(message.BodyText, keepWholeIfEmpty: false));
        }

        if (!string.IsNullOrEmpty(message.BodyHtml))
        {
            return ExtractNoteCommandFromHtml(QuotedReply.StripHtml(message.BodyHtml, keepWholeIfEmpty: false));
        }

        return (string.Empty, false);
    }

    /// <summary>A first non-empty line of exactly <c>#note</c> (any case) is removed and marks a note.</summary>
    internal static (string Body, bool IsNote) ExtractNoteCommand(string text)
    {
        var lines = LineBreak.Split(text).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Trim().Length == 0) continue;
            if (!string.Equals(lines[i].Trim(), NoteCommand, StringComparison.OrdinalIgnoreCase)) return (text, false);

            lines.RemoveAt(i);
            return (string.Join("\n", lines).Trim(), true);
        }

        return (text, false);
    }

    private static (string Body, bool IsNote) ExtractNoteCommandFromHtml(string html)
    {
        var plain = QuotedReply.HtmlToText(HtmlLineBreak.Replace(html, "\n"));
        var (_, isNote) = ExtractNoteCommand(plain);
        return isNote ? (HtmlNoteCommand.Replace(html, string.Empty, 1), true) : (html, false);
    }

    /// <summary>
    /// Mark an agent's emailed reply rejected, log it, and tell the staff member
    /// at their stored address (at most three notices an hour), unless the reason
    /// is one that sends no notice or notices are turned off.
    /// </summary>
    private async Task<ProcessResult> RejectAgentReplyAsync(
        InboundEmail inboundEmail, string reason, string? userId, UserDirectoryEntry? agent, Ticket? ticket, long? ticketId,
        CancellationToken ct)
    {
        inboundEmail.Status = "rejected";
        if (ticket is not null) inboundEmail.TicketId = ticket.Id;
        inboundEmail.ProcessedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        _logger.LogWarning(
            "[InboundEmailService] Agent email reply rejected: {Reason} (inbound email {InboundId}, ticket #{TicketId}, user {UserId})",
            reason, inboundEmail.Id, ticket?.Id ?? ticketId, userId);

        var result = new ProcessResult { Outcome = ProcessOutcome.Rejected, Reason = reason, TicketId = ticket?.Id };

        if (agent is null || userId is null || SilentRejections.Contains(reason) || _notifications is null
            || !await _replySettings.AgentRepliesNotifyOnRejectionAsync(ct))
        {
            return result;
        }

        var storedEmail = agent.Email?.Trim();
        if (string.IsNullOrEmpty(storedEmail)) return result;

        // A loop of rejections (a misconfigured forwarder, say) sends at most a
        // few notices an hour per person.
        if (!_noticeLimiter.TryAcquire(userId))
        {
            _logger.LogInformation(
                "[InboundEmailService] Agent email reply rejection notice rate-limited (inbound email {InboundId}, user {UserId})",
                inboundEmail.Id, userId);
            return result;
        }

        try
        {
            await _notifications.SendAgentReplyRejectedNotificationAsync(
                new AgentReplyRejection(userId, storedEmail, ticket?.Reference ?? $"#{ticketId}", reason), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "[InboundEmailService] Sending the agent email reply rejection notice failed");
        }

        return result;
    }

    /// <summary>
    /// Reopen a resolved or closed ticket after an emailed reply, as
    /// reopen_on_requester_reply / reopen_on_agent_reply say: always (resolved or
    /// closed), resolved_only, or never.
    /// </summary>
    private async Task ReopenAfterReplyAsync(TicketService tickets, Ticket ticket, string kind, string? causerId, CancellationToken ct)
    {
        var reopen = await _replySettings.ReopenOnReplyAsync(kind, ct) switch
        {
            InboundEmailSettings.ReopenAlways => ticket.Status is TicketStatus.Resolved or TicketStatus.Closed,
            InboundEmailSettings.ReopenResolvedOnly => ticket.Status is TicketStatus.Resolved,
            _ => false,
        };

        if (reopen)
        {
            await tickets.ChangeStatusAsync(ticket, TicketStatus.Reopened, causerId, ct);
        }
    }

    /// <summary>
    /// A requester's emailed reply, with quoted history cut when
    /// strip_quoted_requester_replies is on (kept whole if nothing is left above
    /// the cut). Off by default: the body is saved as it came.
    /// </summary>
    private async Task<string> RequesterReplyBodyAsync(InboundMessage message, CancellationToken ct)
    {
        if (!await _replySettings.StripQuotedRequesterRepliesAsync(ct)) return message.Body;

        if (message.BodyText is not null) return QuotedReply.StripText(message.BodyText);
        if (message.BodyHtml is not null) return QuotedReply.StripHtml(message.BodyHtml);
        return message.Body;
    }

    private sealed record ReplyAuthor(string? AuthorId);

    /// <summary>
    /// Noise emails: empty body + empty subject, or from common
    /// bounce/no-reply / SNS confirmation senders. Skip rather than
    /// create a new ticket.
    /// </summary>
    public static bool IsNoiseEmail(InboundMessage message)
    {
        if (string.Equals(
                message.FromEmail,
                "no-reply@sns.amazonaws.com",
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (string.IsNullOrWhiteSpace(message.Body) && string.IsNullOrWhiteSpace(message.Subject))
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// Stores the message attachments against the reply (or the ticket when
    /// <paramref name="replyId"/> is null). Returns the provider-hosted ones
    /// that still need fetching: all of them when no downloader is available,
    /// otherwise only those whose download failed.
    /// </summary>
    private async Task<IReadOnlyList<PendingAttachment>> StoreAttachmentsAsync(
        InboundMessage message, int ticketId, int? replyId, CancellationToken ct)
    {
        var pending = new List<PendingAttachment>();
        if (message.Attachments.Count == 0) return pending;

        var maxBytes = (long)_attachmentOptions.MaxSizeKb * 1024;
        var maxCount = _attachmentOptions.MaxPerReply;
        var stored = 0;

        foreach (var attachment in message.Attachments)
        {
            if (maxCount > 0 && stored >= maxCount)
            {
                _logger.LogInformation("[InboundEmailService] Attachment limit {Max} reached; skipping the rest", maxCount);
                break;
            }

            var filename = AttachmentDownloader.SafeFilename(attachment.Name);
            var extension = Path.GetExtension(filename).TrimStart('.');
            if (BlockedExtensions.Contains(extension))
            {
                _logger.LogInformation("[InboundEmailService] Blocked inbound attachment {Filename}", filename);
                continue;
            }

            var size = attachment.Content?.LongLength ?? attachment.SizeBytes ?? 0;
            if (maxBytes > 0 && size > maxBytes)
            {
                _logger.LogInformation("[InboundEmailService] Skipped oversized inbound attachment {Filename} ({Bytes} bytes)", filename, size);
                continue;
            }

            if (attachment.Content is { } content)
            {
                if (_storage is null)
                {
                    _logger.LogWarning("[InboundEmailService] No IAttachmentStorage registered; dropping {Filename}", filename);
                    continue;
                }

                var contentType = string.IsNullOrWhiteSpace(attachment.ContentType) ? "application/octet-stream" : attachment.ContentType;
                using var stream = new MemoryStream(content, writable: false);
                var path = await _storage.PutAsync(filename, stream, contentType, ct);
                _db.Attachments.Add(new Attachment
                {
                    AttachableType = replyId.HasValue ? "reply" : "ticket",
                    AttachableId = replyId ?? ticketId,
                    Filename = filename,
                    MimeType = contentType,
                    Size = content.LongLength,
                    Path = path,
                    Disk = _storage.Name,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                });
                await _db.SaveChangesAsync(ct);
                stored++;
                continue;
            }

            if (string.IsNullOrEmpty(attachment.DownloadUrl)) continue;

            var hosted = new PendingAttachment
            {
                Name = attachment.Name,
                ContentType = attachment.ContentType,
                SizeBytes = attachment.SizeBytes,
                DownloadUrl = attachment.DownloadUrl,
            };

            if (_downloader is null)
            {
                pending.Add(hosted);
                continue;
            }

            try
            {
                await _downloader.DownloadAsync(hosted, ticketId, replyId, ct);
                stored++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "[InboundEmailService] Could not download inbound attachment {Filename}", filename);
                pending.Add(hosted);
            }
        }

        return pending;
    }
}

public enum ProcessOutcome
{
    RepliedToExisting,
    CreatedNew,
    Skipped,

    /// <summary>An agent's emailed reply that failed a check; see <see cref="ProcessResult.Reason"/>.</summary>
    Rejected,

    /// <summary>An automatic reply (out of office) to an agent address: not acted on.</summary>
    Ignored,
}

public class ProcessResult
{
    public ProcessOutcome Outcome { get; init; }
    public int? TicketId { get; init; }
    public int? ReplyId { get; init; }

    /// <summary>For <see cref="ProcessOutcome.Rejected"/>: the reason code (<c>InboundEmailService.Reject*</c>).</summary>
    public string? Reason { get; init; }

    /// <summary>An agent's emailed reply that started with <c>#note</c> and was saved as an internal note.</summary>
    public bool IsInternalNote { get; init; }

    /// <summary>
    /// Provider-hosted attachments the host app should download
    /// out-of-band (Mailgun hosts content behind a URL for large
    /// files). Empty when all attachments came inline.
    /// </summary>
    public IReadOnlyList<PendingAttachment> PendingAttachmentDownloads { get; init; }
        = Array.Empty<PendingAttachment>();
}

public class PendingAttachment
{
    public required string Name { get; init; }
    public required string ContentType { get; init; }
    public long? SizeBytes { get; init; }
    public required string DownloadUrl { get; init; }
}
