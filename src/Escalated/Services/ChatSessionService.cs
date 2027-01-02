using System.Security.Cryptography;
using System.Text;
using Escalated.Authorization;
using Escalated.Configuration;
using Escalated.Data;
using Escalated.Enums;
using Escalated.Events;
using Escalated.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Escalated.Services;

/// <summary>
/// Manages live-chat session lifecycle: creation, acceptance by an agent,
/// sending messages (stored as ticket replies), and ending sessions.
/// </summary>
public class ChatSessionService
{
    private readonly EscalatedDbContext _db;
    private readonly TicketAccess? _access;
    private readonly ILogger<ChatSessionService>? _logger;
    private readonly TicketService _ticketService;
    private readonly ChatRoutingService _routing;
    private readonly IEscalatedEventDispatcher _events;
    private readonly EscalatedOptions _options;

    public ChatSessionService(
        EscalatedDbContext db,
        TicketService ticketService,
        ChatRoutingService routing,
        IEscalatedEventDispatcher events,
        IOptions<EscalatedOptions> options, TicketAccess? access = null, ILogger<ChatSessionService>? logger = null)
    {
        _db = db;
        _access = access;
        _logger = logger;
        _ticketService = ticketService;
        _routing = routing;
        _events = events;
        _options = options.Value;
    }

    /// <summary>
    /// Start a new chat session. Creates an underlying ticket with status Live
    /// and channel "chat", then applies routing rules to determine the agent
    /// or department.
    /// </summary>
    public async Task<ChatSession> StartAsync(
        string visitorName,
        string? visitorEmail = null,
        string? initialMessage = null,
        int? departmentId = null,
        CancellationToken ct = default,
        string? metadata = null)
    {
        // Create the backing ticket
        var ticket = await _ticketService.CreateAsync(
            subject: $"Chat with {visitorName}",
            description: initialMessage,
            guestName: visitorName,
            guestEmail: visitorEmail,
            departmentId: departmentId,
            ticketType: "chat",
            ct: ct,
            metadata: metadata);

        // Override channel on the ticket for chat
        ticket.TicketType = "chat";
        _db.Tickets.Update(ticket);

        var session = new ChatSession
        {
            TicketId = ticket.Id,
            VisitorName = visitorName,
            VisitorEmail = visitorEmail,
            DepartmentId = departmentId,
            Status = "waiting",
            Metadata = metadata,
            LastActivityAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        // Apply routing rules
        var route = await _routing.ResolveAsync(departmentId, ct);
        if (route.DepartmentId.HasValue)
        {
            session.DepartmentId = route.DepartmentId;
            ticket.DepartmentId = route.DepartmentId;
            _db.Tickets.Update(ticket);
        }
        await _db.SaveChangesAsync(ct);
        if (!string.IsNullOrEmpty(route.AgentId) && (_access is null || await _access.MayBeAssignedAsync(route.AgentId, ticket.Id, ct)))
        {
            session.AgentId = route.AgentId;
            session.Status = "active";
            session.AcceptedAt = DateTime.UtcNow;
            ticket.AssignedTo = route.AgentId;
            _db.Tickets.Update(ticket);
        }

        _db.ChatSessions.Add(session);
        await _db.SaveChangesAsync(ct);

        // Add the initial message as a reply if provided
        if (!string.IsNullOrWhiteSpace(initialMessage))
        {
            await _ticketService.AddReplyAsync(ticket, initialMessage, authorType: "visitor", ct: ct);
        }

        await _events.DispatchAsync(new ChatSessionStartedEvent(session), ct);
        if (!string.IsNullOrEmpty(session.AgentId))
        {
            // Routing handed the chat straight to an agent: announce it as `chat.assigned`.
            await _events.DispatchAsync(new ChatSessionAcceptedEvent(session, session.AgentId), ct);
        }

        return session;
    }

    /// <summary>
    /// Agent accepts a waiting chat session.
    /// </summary>
    public async Task<ChatSession> AcceptAsync(int sessionId, string agentId, CancellationToken ct = default)
    {
        var session = await FindByIdAsync(sessionId, ct)
            ?? throw new InvalidOperationException("Chat session not found.");

        if (session.Status != "waiting")
            throw new InvalidOperationException("Chat session is not in a waiting state.");

        if (_access is not null && !await _access.AgentCanViewAsync(agentId, session.TicketId, ct)) throw new TicketAccessDeniedException();

        // Two agents may both have read it as waiting: only the one whose update still finds it so gets
        // the chat. The ticket is assigned with it or not at all.
        // In whole microseconds, which every database keeps: a commit without an answer is known by it.
        var now = DateTime.UtcNow;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        try
        {
            await ClaimAsync(session, agentId, now, ct);
        }
        catch
        {
            // Rolled back: forget the assignment, or the next save on this context would make it.
            // Read again when next needed, so this works without the database too.
            _db.Entry(session).State = EntityState.Detached;
            foreach (var entry in _db.ChangeTracker.Entries<Ticket>().Where(e => e.Entity.Id == session.TicketId).ToList())
                entry.State = EntityState.Detached;
            throw;
        }

        _db.ChangeTracker.AcceptAllChanges();

        await _events.DispatchAsync(new ChatSessionAcceptedEvent(session, agentId), ct);

        return session;
    }

    /// <summary>The chat was no longer waiting when it was to be claimed.</summary>
    private sealed class ChatTakenException : InvalidOperationException
    {
        public ChatTakenException() : base("Chat session is not in a waiting state.") { }
    }

    private Task ClaimAsync(ChatSession session, string agentId, DateTime now, CancellationToken ct) =>
        _db.SaveTogetherAsync(
            token => AssignAsync(session, agentId, now, token),
            token => _db.ChatSessions.AnyAsync(s => s.Id == session.Id && s.Status == "active" && s.AgentId == agentId && s.AcceptedAt == now, token), ct);

    private async Task AssignAsync(ChatSession session, string agentId, DateTime now, CancellationToken ct)
    {
        var claimed = await _db.ChatSessions.Where(s => s.Id == session.Id && s.Status == "waiting")
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Status, "active")
                .SetProperty(c => c.AgentId, agentId)
                .SetProperty(c => c.AcceptedAt, now)
                .SetProperty(c => c.UpdatedAt, now), ct);
        if (claimed == 0) throw new ChatTakenException();

        // Assign the ticket to the agent
        var ticket = await _db.Tickets.FirstOrDefaultAsync(ticket => ticket.Id == session.TicketId, ct);
        if (ticket != null)
        {
            ticket.AssignedTo = agentId;
            ticket.UpdatedAt = now;
            // Only these two: on a second attempt the rest of this copy may be out of date.
            _db.Entry(ticket).Property(t => t.AssignedTo).IsModified = true;
            _db.Entry(ticket).Property(t => t.UpdatedAt).IsModified = true;
        }

        // The changes stay pending until the commit, so a second attempt saves them again. The session
        // is read before it, so the event tells what this agent accepted and not what came after.
        await _db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
        await _db.Entry(session).ReloadAsync(ct);
    }

    /// <summary>
    /// Hand a chat to another agent and/or department, as escalated-laravel's
    /// <c>ChatSessionService::transferChat</c>. With an agent, the session and
    /// its ticket are reassigned to that agent. With a department, the ticket
    /// moves there; without an agent too, the chat goes back to the queue
    /// (unassigned, waiting) and routing picks an agent for its new
    /// department. Announces <c>chat.transferred</c> with the previous agent,
    /// the new agent and the new department.
    /// </summary>
    /// <exception cref="InvalidOperationException">Unknown session.</exception>
    /// <exception cref="ChatTransferRefusedException">No target, an ended chat, an unknown
    /// department, or an agent who is not staff any more or cannot see the ticket.</exception>
    public async Task<ChatSession> TransferAsync(int sessionId, string? toAgentId, int? toDepartmentId, CancellationToken ct = default)
    {
        var session = await FindByIdAsync(sessionId, ct)
            ?? throw new InvalidOperationException("Chat session not found.");

        if (session.Status == "ended")
            throw ChatEnded();
        if (string.IsNullOrEmpty(toAgentId) && toDepartmentId is null)
            throw new ChatTransferRefusedException("Provide an agent_id or department_id.");
        if (toDepartmentId is { } departmentId && !await _db.Departments.AnyAsync(d => d.Id == departmentId, ct))
            throw new ChatTransferRefusedException("The selected department_id is invalid.");

        if (string.IsNullOrEmpty(toAgentId)) toAgentId = null;
        string? fromAgentId = null;
        // In whole microseconds, as in AcceptAsync.
        var now = DateTime.UtcNow;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        try
        {
            await _db.SaveTogetherAsync(
                async token => fromAgentId = await HandOverAsync(session, toAgentId, toDepartmentId, now, token),
                // Who hands the chat over may not see it in its new department.
                token => _db.ChatSessions.IgnoreQueryFilters().AnyAsync(s => s.Id == session.Id && s.UpdatedAt == now, token), ct);
        }
        catch
        {
            // Rolled back: what these were read as may be gone.
            _db.Entry(session).State = EntityState.Detached;
            foreach (var entry in _db.ChangeTracker.Entries<Ticket>().Where(e => e.Entity.Id == session.TicketId).ToList())
                entry.State = EntityState.Detached;
            throw;
        }

        _db.ChangeTracker.AcceptAllChanges();

        await _events.DispatchAsync(new ChatSessionTransferredEvent(session, fromAgentId, toAgentId, toDepartmentId), ct);

        return toAgentId is null
            ? await TicketAccessScope.WithoutVisibilityAsync(() => RouteTransferredAsync(session, toDepartmentId, ct))
            : session;
    }

    /// <summary>
    /// Gives a chat that went back to the queue to the agent routing picks. The transfer itself is done:
    /// whatever goes wrong here leaves the chat as it is now, waiting or taken by someone else.
    /// </summary>
    private async Task<ChatSession> RouteTransferredAsync(ChatSession session, int? departmentId, CancellationToken ct)
    {
        try
        {
            var route = await _routing.ResolveAsync(departmentId, ct);
            return !string.IsNullOrEmpty(route.AgentId) && (_access is null || await _access.MayBeAssignedAsync(route.AgentId, session.TicketId, ct))
                ? await AcceptAsync(session.Id, route.AgentId, ct)
                : session;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (ex is not ChatTakenException)
                _logger?.LogWarning(ex, "Chat {ChatSessionId} was transferred but could not be routed to an agent", session.Id);
            return await FindByIdAsync(session.Id, ct) ?? session;
        }
    }

    /// <summary>
    /// One attempt at a transfer: reads the chat and its ticket again, checks everything before it
    /// writes, and writes only what a transfer changes. Returns the agent who had the chat.
    /// </summary>
    private async Task<string?> HandOverAsync(ChatSession session, string? toAgentId, int? toDepartmentId, DateTime now, CancellationToken ct)
    {
        var current = await _db.ChatSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == session.Id, ct)
            ?? throw new InvalidOperationException("Chat session not found.");
        if (current.Status == "ended") throw ChatEnded();
        if (!await _db.Tickets.AnyAsync(t => t.Id == current.TicketId, ct))
            throw new InvalidOperationException("Underlying ticket not found.");

        // The agent must be staff who can see the ticket in its new department.
        if (toAgentId is not null && _access is not null && !await _access.MayBeAssignedAsync(toAgentId, current.TicketId, ct, toDepartmentId))
        {
            throw new ChatTransferRefusedException("Agent cannot access this ticket.");
        }

        var toQueue = toAgentId is null;
        var moved = await _db.ChatSessions.Where(s => s.Id == current.Id && s.Status != "ended")
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.AgentId, toAgentId)
                .SetProperty(c => c.DepartmentId, c => toDepartmentId ?? c.DepartmentId)
                .SetProperty(c => c.Status, c => toQueue ? "waiting" : c.Status)
                .SetProperty(c => c.AcceptedAt, c => toQueue ? null : c.AcceptedAt)
                .SetProperty(c => c.UpdatedAt, now), ct);
        if (moved == 0) throw ChatEnded();
        await _db.Tickets.Where(t => t.Id == current.TicketId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.AssignedTo, toAgentId)
                .SetProperty(t => t.DepartmentId, t => toDepartmentId ?? t.DepartmentId)
                .SetProperty(t => t.UpdatedAt, now), ct);

        // What the caller had changed is saved with it. It stays pending until the commit, so a second
        // attempt saves it again.
        await _db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
        await _db.Entry(session).ReloadAsync(ct);
        foreach (var entry in _db.ChangeTracker.Entries<Ticket>().Where(e => e.Entity.Id == current.TicketId && e.State == EntityState.Unchanged).ToList())
            await entry.ReloadAsync(ct);
        return current.AgentId;
    }

    private static ChatTransferRefusedException ChatEnded() => new("Chat session has already ended.");

    /// <summary>
    /// Send a message within a chat session. The message is stored as a
    /// reply on the underlying ticket.
    /// </summary>
    public async Task<Reply> SendMessageAsync(
        int sessionId,
        string body,
        string? authorId = null,
        string authorType = "visitor",
        CancellationToken ct = default)
    {
        var session = await FindByIdAsync(sessionId, ct)
            ?? throw new InvalidOperationException("Chat session not found.");

        if (session.Status == "ended")
            throw new InvalidOperationException("Chat session has ended.");

        var ticket = await _db.Tickets.FirstOrDefaultAsync(ticket => ticket.Id == session.TicketId, ct)
            ?? throw new InvalidOperationException("Underlying ticket not found.");

        var reply = await _ticketService.AddReplyAsync(ticket, body, authorId, authorType, ct: ct);

        session.LastActivityAt = DateTime.UtcNow;
        session.UpdatedAt = DateTime.UtcNow;
        _db.ChatSessions.Update(session);
        await _db.SaveChangesAsync(ct);

        await _events.DispatchAsync(new ChatMessageEvent(session, reply, authorType), ct);

        return reply;
    }

    /// <summary>
    /// End a chat session. The underlying ticket is transitioned to Resolved.
    /// </summary>
    public async Task<ChatSession> EndAsync(int sessionId, string? causerId = null, CancellationToken ct = default)
    {
        var session = await FindByIdAsync(sessionId, ct)
            ?? throw new InvalidOperationException("Chat session not found.");

        if (session.Status == "ended")
            throw new InvalidOperationException("Chat session has already ended.");

        session.Status = "ended";
        session.EndedAt = DateTime.UtcNow;
        session.UpdatedAt = DateTime.UtcNow;
        _db.ChatSessions.Update(session);

        // Resolve the underlying ticket
        var ticket = await _db.Tickets.FirstOrDefaultAsync(ticket => ticket.Id == session.TicketId, ct);
        if (ticket != null)
        {
            await _ticketService.ChangeStatusAsync(ticket, TicketStatus.Resolved, causerId, ct);
        }

        await _db.SaveChangesAsync(ct);

        await _events.DispatchAsync(new ChatSessionEndedEvent(session, causerId), ct);

        return session;
    }

    /// <summary>
    /// How long a chat may wait for an agent before
    /// <see cref="AbandonUnansweredAsync"/> turns it into an ordinary ticket
    /// (10 minutes, as in the other Escalated backends).
    /// </summary>
    public static readonly TimeSpan AbandonAfter = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Ends every chat that has waited longer than <paramref name="wait"/> without
    /// an agent. Its ticket stays open and continues by email: the visitor and any
    /// assignee get the new-ticket email that was held back while the chat was
    /// live (<see cref="ChatSessionAbandonedEvent"/>), and later replies are
    /// emailed. Webhooks receive <c>chat.ended</c>. Returns how many chats ended.
    /// </summary>
    public async Task<int> AbandonUnansweredAsync(TimeSpan wait, CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow - wait;
        var ids = await _db.ChatSessions
            .Where(s => s.Status == "waiting" && s.AgentId == null && s.CreatedAt <= cutoff)
            .Select(s => s.Id)
            .ToListAsync(ct);

        var abandoned = 0;
        foreach (var id in ids)
        {
            var session = await FindByIdAsync(id, ct);
            if (session is null || session.Status != "waiting" || session.AgentId is not null) continue;

            session.Status = "ended";
            session.EndedAt = DateTime.UtcNow;
            session.UpdatedAt = DateTime.UtcNow;
            _db.ChatSessions.Update(session);
            await _db.SaveChangesAsync(ct);
            abandoned++;

            await _events.DispatchAsync(new ChatSessionEndedEvent(session, null), ct);
            var ticket = await _db.Tickets.FirstOrDefaultAsync(t => t.Id == session.TicketId, ct);
            if (ticket is not null)
            {
                await _events.DispatchAsync(new ChatSessionAbandonedEvent(session, ticket), ct);
            }
        }

        return abandoned;
    }

    /// <summary>
    /// Give a chat a new random visitor token (256 bits, base64url) and store
    /// only its SHA-256. The widget reaches the chat through this token alone,
    /// until it expires (<see cref="VisitorTokenLifetime"/> from now), as
    /// escalated-laravel's chat grant does.
    /// </summary>
    public async Task<string> IssueVisitorTokenAsync(ChatSession session, CancellationToken ct = default)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        session.VisitorTokenHash = HashVisitorToken(token);
        session.VisitorTokenExpiresAt = VisitorTokenExpiry();
        session.UpdatedAt = DateTime.UtcNow;
        _db.ChatSessions.Update(session);
        await _db.SaveChangesAsync(ct);
        return token;
    }

    /// <summary>
    /// The chat an unexpired visitor token belongs to, or null (404). A chat
    /// started before tokens expired has no expiry yet; this request gives it a
    /// full lifetime, so chats in progress during an upgrade keep working.
    /// </summary>
    public async Task<ChatSession?> FindByVisitorTokenAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128) return null;
        var hash = HashVisitorToken(token);
        var session = await _db.ChatSessions.FirstOrDefaultAsync(session => session.VisitorTokenHash == hash, ct);
        if (session == null) return null;
        if (session.VisitorTokenExpiresAt == null)
        {
            session.VisitorTokenExpiresAt = VisitorTokenExpiry();
            await _db.SaveChangesAsync(ct);
        }
        else if (session.VisitorTokenExpiresAt <= DateTime.UtcNow)
        {
            return null;
        }

        return session;
    }

    /// <summary>
    /// How long a visitor's chat token works: the guest access grant lifetime
    /// (<c>Escalated:GuestAccess:TtlMinutes</c>, clamped to 5 minutes..7 days).
    /// </summary>
    public TimeSpan VisitorTokenLifetime => TimeSpan.FromMinutes(Math.Clamp(_options.GuestAccess.TtlMinutes, 5, 7 * 24 * 60));

    private DateTime VisitorTokenExpiry()
    {
        var now = DateTime.UtcNow;
        return new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc).Add(VisitorTokenLifetime);
    }

    public static string HashVisitorToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public async Task<ChatSession?> FindByIdAsync(int id, CancellationToken ct = default)
    {
        return await _db.ChatSessions.FirstOrDefaultAsync(session => session.Id == id, ct);
    }

    public async Task<ChatSession?> FindByTicketIdAsync(int ticketId, CancellationToken ct = default)
    {
        return await _db.ChatSessions.FirstOrDefaultAsync(s => s.TicketId == ticketId, ct);
    }

    public async Task<List<ChatSession>> GetWaitingSessionsAsync(CancellationToken ct = default)
    {
        return await _db.ChatSessions
            .Where(s => s.Status == "waiting")
            .OrderBy(s => s.CreatedAt)
            .ToListAsync(ct);
    }

    public async Task<List<ChatSession>> GetActiveSessionsForAgentAsync(string agentId, CancellationToken ct = default)
    {
        return await _db.ChatSessions
            .Where(s => s.AgentId == agentId && s.Status == "active")
            .OrderByDescending(s => s.LastActivityAt)
            .ToListAsync(ct);
    }
}

// Chat events
public record ChatSessionStartedEvent(ChatSession Session);
public record ChatSessionAcceptedEvent(ChatSession Session, string AgentId);
public record ChatSessionEndedEvent(ChatSession Session, string? CauserId);

/// <summary>
/// A chat nobody answered was ended by <see cref="ChatSessionService.AbandonUnansweredAsync"/>
/// and its ticket continues by email. Sends the held-back new-ticket email; it has
/// no webhook or trigger name of its own (webhooks receive <c>chat.ended</c>).
/// </summary>
public record ChatSessionAbandonedEvent(ChatSession Session, Ticket Ticket);

/// <summary>A chat was handed to another agent and/or department (webhook and trigger name <c>chat.transferred</c>).</summary>
public record ChatSessionTransferredEvent(ChatSession Session, string? FromAgentId, string? ToAgentId, int? ToDepartmentId);

/// <summary>A chat transfer that cannot be made; the agent chat API answers 422.</summary>
public class ChatTransferRefusedException : Exception
{
    public ChatTransferRefusedException(string message) : base(message)
    {
    }
}

/// <summary>A message was posted in a live chat (webhook and trigger name <c>chat.message</c>).</summary>
public record ChatMessageEvent(ChatSession Session, Reply Reply, string AuthorType);
