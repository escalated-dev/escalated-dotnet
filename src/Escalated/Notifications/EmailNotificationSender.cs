using Escalated.Authorization;
using Escalated.Configuration;
using Escalated.Data;
using Escalated.Models;
using Escalated.Services;
using Escalated.Services.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Escalated.Notifications;

/// <summary>
/// The default <see cref="IEscalatedNotificationSender"/>: emails the people the
/// Laravel reference's notification listeners notify, built with
/// <see cref="EmailTemplates"/> (threaded on the ticket's anchor Message-ID, with a
/// signed Reply-To when <see cref="EmailOptions.InboundSecret"/> is set) and sent
/// through <see cref="IEscalatedMailTransport"/>.
///
/// <list type="bullet">
///   <item>New ticket: the requester, and the assignee when it is created assigned.</item>
///   <item>Public reply: the requester unless they wrote it, the assignee unless they
///   wrote it, and followers other than the author, requester and assignee. Internal
///   notes email nobody.</item>
///   <item>Assigned: the agent, unless they assigned themselves.</item>
///   <item>Status changed: the requester and followers, except whoever changed it.</item>
///   <item>Escalated, SLA breached: the assignee.</item>
///   <item>Mentioned: the mentioned user.</item>
/// </list>
///
/// The requester's address is the guest email, the ticket's contact, or the host
/// user's email from <see cref="IUserDirectory"/>; agents and followers come from
/// <see cref="IUserDirectory"/>. Nobody is emailed about their own action. A failed
/// delivery is logged and never fails the change that caused it.
///
/// <para>While agent replies by email are on (see docs/agent-email-replies.md), each
/// staff recipient who is not the ticket's requester gets a Reply-To bound to them
/// and a line saying how to answer by email; everyone else keeps the ticket's
/// Reply-To. With the option off, every message is exactly as before.</para>
/// </summary>
public class EmailNotificationSender : IEscalatedNotificationSender
{
    private readonly IEscalatedMailTransport _transport;
    private readonly IUserDirectory _users;
    private readonly EscalatedDbContext _db;
    private readonly EscalatedOptions _options;
    private readonly ILogger<EmailNotificationSender> _logger;
    private readonly InboundEmailSettings? _replySettings;
    private readonly TicketAccess? _access;

    public EmailNotificationSender(
        IEscalatedMailTransport transport,
        IUserDirectory users,
        EscalatedDbContext db,
        IOptions<EscalatedOptions> options,
        ILogger<EmailNotificationSender> logger,
        InboundEmailSettings? replySettings = null,
        TicketAccess? access = null)
    {
        _transport = transport;
        _users = users;
        _db = db;
        _options = options.Value;
        _logger = logger;
        _replySettings = replySettings;
        _access = access;
    }

    private EmailOptions Email => _options.Email;

    public async Task SendNewTicketNotificationAsync(Ticket ticket, CancellationToken ct = default)
    {
        if (!_transport.IsConfigured) return;

        var recipients = new Recipients();
        recipients.Add(await RequesterAsync(ticket, ct));
        if (!string.IsNullOrEmpty(ticket.AssignedTo)) recipients.Add(await UserAsync(ticket.AssignedTo, ticket, ct));

        await SendToAllAsync(ticket, recipients, to => EmailTemplates.NewTicket(ticket, to, Email), ct);
    }

    public async Task SendReplyNotificationAsync(Reply reply, Ticket ticket, CancellationToken ct = default)
    {
        if (reply.IsInternalNote || !_transport.IsConfigured) return;

        var authorIsRequester = IsRequesterAuthored(reply, ticket);
        var recipients = new Recipients();

        if (!authorIsRequester) recipients.Add(await RequesterAsync(ticket, ct));

        if (!string.IsNullOrEmpty(ticket.AssignedTo) && reply.AuthorId != ticket.AssignedTo)
            recipients.Add(await UserAsync(ticket.AssignedTo, ticket, ct));

        foreach (var follower in await FollowerIdsAsync(ticket.Id, ct))
        {
            if (follower == reply.AuthorId || follower == ticket.RequesterId || follower == ticket.AssignedTo) continue;
            recipients.Add(await UserAsync(follower, ticket, ct));
        }

        await SendToAllAsync(ticket, recipients, to => EmailTemplates.TicketReply(ticket, reply, to, Email), ct);
    }

    public async Task SendMentionNotificationAsync(Reply reply, Ticket ticket, string mentionedUserId, CancellationToken ct = default)
    {
        if (!_transport.IsConfigured || mentionedUserId == reply.AuthorId) return;

        await SendToUserAsync(ticket, mentionedUserId, to => EmailTemplates.Mention(ticket, reply, to, Email), ct);
    }

    public Task SendAssignmentNotificationAsync(Ticket ticket, string agentId, CancellationToken ct = default) =>
        SendAssignmentNotificationAsync(ticket, agentId, null, ct);

    public async Task SendAssignmentNotificationAsync(Ticket ticket, string agentId, string? causerId, CancellationToken ct = default)
    {
        if (!_transport.IsConfigured || agentId == causerId) return;

        await SendToUserAsync(ticket, agentId, to => EmailTemplates.Assigned(ticket, to, Email), ct);
    }

    public Task SendStatusChangeNotificationAsync(Ticket ticket, string oldStatus, string newStatus, CancellationToken ct = default) =>
        SendStatusChangeNotificationAsync(ticket, oldStatus, newStatus, null, ct);

    public async Task SendStatusChangeNotificationAsync(Ticket ticket, string oldStatus, string newStatus, string? causerId, CancellationToken ct = default)
    {
        if (!_transport.IsConfigured) return;

        var recipients = new Recipients();
        if (causerId is null || causerId != ticket.RequesterId) recipients.Add(await RequesterAsync(ticket, ct));

        foreach (var follower in await FollowerIdsAsync(ticket.Id, ct))
        {
            if (follower == causerId || follower == ticket.RequesterId) continue;
            recipients.Add(await UserAsync(follower, ticket, ct));
        }

        await SendToAllAsync(ticket, recipients, to => EmailTemplates.StatusChanged(ticket, oldStatus, newStatus, to, Email), ct);
    }

    public async Task SendSlaBreachNotificationAsync(Ticket ticket, string breachType, CancellationToken ct = default)
    {
        if (!_transport.IsConfigured || string.IsNullOrEmpty(ticket.AssignedTo)) return;

        await SendToUserAsync(ticket, ticket.AssignedTo, to => EmailTemplates.SlaBreachAlert(ticket, breachType, to, Email), ct);
    }

    public async Task SendEscalationNotificationAsync(Ticket ticket, CancellationToken ct = default)
    {
        if (!_transport.IsConfigured || string.IsNullOrEmpty(ticket.AssignedTo)) return;

        await SendToUserAsync(ticket, ticket.AssignedTo, to => EmailTemplates.TicketEscalated(ticket, to, Email), ct);
    }

    /// <summary>Nothing extra: the status-change email already tells the requester.</summary>
    public Task SendResolvedNotificationAsync(Ticket ticket, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// The notice to a staff member whose emailed reply did not post, sent to the
    /// address stored on their account (<see cref="AgentReplyRejection.ToEmail"/>).
    /// </summary>
    public async Task SendAgentReplyRejectedNotificationAsync(AgentReplyRejection rejection, CancellationToken ct = default)
    {
        if (!_transport.IsConfigured || string.IsNullOrWhiteSpace(rejection.ToEmail)) return;

        await SendAsync(EmailTemplates.AgentReplyRejected(rejection), ct);
    }

    /// <summary>
    /// A reply the requester wrote: by their host user id, or a guest's (no author id,
    /// and not a system reply such as a Workflow's canned reply).
    /// </summary>
    private static bool IsRequesterAuthored(Reply reply, Ticket ticket)
    {
        if (!string.IsNullOrEmpty(reply.AuthorId)) return reply.AuthorId == ticket.RequesterId;
        return reply.AuthorType != "system";
    }

    /// <summary>The requester: the guest email, the ticket's contact, or the requester user.</summary>
    private async Task<Recipient?> RequesterAsync(Ticket ticket, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(ticket.GuestEmail)) return new Recipient(ticket.GuestEmail, null, IsRequester: true);

        if (ticket.ContactId is { } contactId)
        {
            var contact = await _db.Contacts.AsNoTracking().Where(c => c.Id == contactId).Select(c => c.Email).FirstOrDefaultAsync(ct);
            if (!string.IsNullOrWhiteSpace(contact)) return new Recipient(contact, null, IsRequester: true);
        }

        if (string.IsNullOrEmpty(ticket.RequesterId)) return null;
        var email = await UserEmailAsync(ticket.RequesterId, ct);
        return email is null ? null : new Recipient(email, ticket.RequesterId, IsRequester: true);
    }

    /// <summary>
    /// A host user, by id, remembering who they are for the Reply-To. Null for someone who has left
    /// the staff, though the ticket still names them as assignee or follower; the requester keeps
    /// the mail customers get too.
    /// </summary>
    private async Task<Recipient?> UserAsync(string userId, Ticket ticket, CancellationToken ct, bool staffOnly = false)
    {
        if ((staffOnly || userId != ticket.RequesterId) && _access is not null && await _access.HasLeftStaffAsync(userId)) return null;

        var email = await UserEmailAsync(userId, ct);
        return email is null ? null : new Recipient(email, userId, IsRequester: userId == ticket.RequesterId);
    }

    private async Task<string?> UserEmailAsync(string userId, CancellationToken ct)
    {
        var user = await _users.FindAsync(userId, ct);
        return string.IsNullOrWhiteSpace(user?.Email) ? null : user.Email;
    }

    private async Task SendToUserAsync(Ticket ticket, string userId, Func<string, EmailMessage> build, CancellationToken ct)
    {
        var recipient = await UserAsync(userId, ticket, ct, staffOnly: true);
        if (recipient is not null) await SendToAllAsync(ticket, new Recipients { recipient }, build, ct);
    }

    /// <summary>
    /// Builds and sends one copy per recipient, adding the reply-by-email parts
    /// (see <see cref="EmailTemplates.WithReplyHandling"/>) where they apply.
    /// </summary>
    private async Task SendToAllAsync(Ticket ticket, Recipients recipients, Func<string, EmailMessage> build, CancellationToken ct)
    {
        if (recipients.Count == 0) return;

        var marker = _replySettings is not null && await _replySettings.ReplyMarkerEnabledAsync(ct);
        var agentReplies = _replySettings is not null && !string.IsNullOrEmpty(Email.InboundSecret)
            && await _replySettings.AgentRepliesEnabledAsync(ct);

        foreach (var recipient in recipients)
        {
            var agentReplyTo = agentReplies ? await AgentReplyToAsync(ticket, recipient, ct) : null;
            await SendAsync(EmailTemplates.WithReplyHandling(build(recipient.Email), marker, agentReplyTo), ct);
        }
    }

    /// <summary>
    /// The Reply-To bound to a staff recipient who is not the ticket's requester,
    /// or null for anyone else (they keep the ticket's Reply-To).
    /// </summary>
    private async Task<string?> AgentReplyToAsync(Ticket ticket, Recipient recipient, CancellationToken ct)
    {
        if (recipient.UserId is null || recipient.IsRequester || _access is null) return null;

        var principal = await _access.PrincipalAsync(recipient.UserId);
        if (!await _access.IsAgentAsync(principal) && !await _access.IsAdminAsync(principal)) return null;

        return MessageIdUtil.BuildAgentReplyTo(ticket.Id, recipient.UserId, Email.InboundSecret, Email.Domain);
    }

    private Task<List<string>> FollowerIdsAsync(int ticketId, CancellationToken ct) =>
        _db.TicketFollowers.AsNoTracking().Where(f => f.TicketId == ticketId).Select(f => f.UserId).ToListAsync(ct);

    private async Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        try
        {
            await _transport.SendAsync(message, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "[EmailNotificationSender] sending \"{Subject}\" failed", message.Subject);
        }
    }

    /// <summary>One address to send to: who it belongs to, when known, and whether that is the requester.</summary>
    private sealed record Recipient(string Email, string? UserId, bool IsRequester);

    /// <summary>Distinct, non-empty addresses in the order added.</summary>
    private sealed class Recipients : List<Recipient>
    {
        public new void Add(Recipient? recipient)
        {
            if (recipient is null || string.IsNullOrWhiteSpace(recipient.Email)) return;
            if (this.Any(r => string.Equals(r.Email, recipient.Email, StringComparison.OrdinalIgnoreCase))) return;
            base.Add(recipient);
        }
    }
}
