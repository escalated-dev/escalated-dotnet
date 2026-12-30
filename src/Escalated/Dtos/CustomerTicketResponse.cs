using System.Text.Json.Serialization;
using Escalated.Enums;
using Escalated.Models;

namespace Escalated.Dtos;

/// <summary>
/// A ticket as its own customer may read it over JSON. The entity is never returned to a
/// customer: every field here is named on purpose, with the name the entity gives it.
/// Internal notes, the assignee, SLA targets, activities, tags, metadata and linked tickets
/// of other people are staff-only.
/// </summary>
public class CustomerTicketResponse
{
    public int Id { get; init; }
    public string Reference { get; init; } = string.Empty;
    public string Subject { get; init; } = string.Empty;
    public string? Description { get; init; }
    public TicketStatus Status { get; init; }
    public TicketPriority Priority { get; init; }
    public string? TicketType { get; init; }
    public string? RequesterType { get; init; }
    public string? RequesterId { get; init; }
    public int? DepartmentId { get; init; }
    public CustomerDepartmentResponse? Department { get; init; }
    public DateTime? ResolvedAt { get; init; }
    public DateTime? ClosedAt { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
    public IReadOnlyList<CustomerReplyResponse> Replies { get; init; } = Array.Empty<CustomerReplyResponse>();
    public IReadOnlyList<CustomerAttachmentResponse> Attachments { get; init; } = Array.Empty<CustomerAttachmentResponse>();
    public CustomerRatingResponse? SatisfactionRating { get; init; }

    /// <summary>Always empty: the activity log is for staff. Kept for clients that read the list.</summary>
    public IReadOnlyList<object> Activities => Array.Empty<object>();

    /// <summary>Always empty: tags are for staff. Kept for clients that read the list.</summary>
    public IReadOnlyList<object> Tags => Array.Empty<object>();

    [JsonPropertyName("requester_name")]
    public string? RequesterName { get; init; }

    [JsonPropertyName("requester_email")]
    public string? RequesterEmail { get; init; }

    /// <summary>The newest public reply's time; null where the replies are not loaded.</summary>
    [JsonPropertyName("last_reply_at")]
    public DateTime? LastReplyAt { get; init; }

    [JsonPropertyName("last_reply_author")]
    public string? LastReplyAuthor { get; init; }

    [JsonPropertyName("is_live_chat")]
    public bool IsLiveChat { get; init; }

    [JsonPropertyName("chat_session_id")]
    public int? ChatSessionId { get; init; }

    [JsonPropertyName("chat_started_at")]
    public DateTime? ChatStartedAt { get; init; }

    [JsonPropertyName("chat_messages")]
    public IReadOnlyList<CustomerChatMessageResponse>? ChatMessages { get; init; }

    [JsonPropertyName("requester_ticket_count")]
    public int? RequesterTicketCount { get; init; }

    /// <summary>Linked tickets the same customer opened.</summary>
    [JsonPropertyName("related_tickets")]
    public IReadOnlyList<CustomerRelatedTicketResponse>? RelatedTickets { get; init; }

    [JsonPropertyName("custom_fields")]
    public IReadOnlyList<Dictionary<string, object?>>? CustomFields { get; init; }

    /// <param name="ticket">The customer's ticket, with whatever navigations the endpoint loaded.</param>
    /// <param name="withChatMessages">Also list the public replies as <c>chat_messages</c> on a chat ticket.</param>
    /// <param name="requesterTicketCount">How many tickets the customer has.</param>
    /// <param name="customFields">The ticket's custom field values.</param>
    public static CustomerTicketResponse From(Ticket ticket, bool withChatMessages = false,
        int? requesterTicketCount = null, IReadOnlyList<Dictionary<string, object?>>? customFields = null)
    {
        var replies = ticket.Replies.Where(CustomerReplyResponse.IsPublic).ToList();
        var latest = replies.MaxBy(r => r.CreatedAt);
        var chat = ticket.ChatSessions
            .OrderByDescending(s => s.Status == "active" ? 1 : 0)
            .ThenByDescending(s => s.CreatedAt)
            .FirstOrDefault();
        var related = ticket.LinksAsParent.Select(l => (l.LinkType, Other: l.ChildTicket))
            .Concat(ticket.LinksAsChild.Select(l => (l.LinkType, Other: l.ParentTicket)))
            .Where(l => l.Other is not null && ticket.RequesterId is not null
                && l.Other.RequesterId == ticket.RequesterId && l.Other.RequesterType == ticket.RequesterType)
            .Select(l => new CustomerRelatedTicketResponse(l.Other!.Id, l.Other.Reference, l.Other.Subject,
                l.Other.Status.ToString().ToLowerInvariant(), l.LinkType))
            .ToList();

        return new CustomerTicketResponse
        {
            Id = ticket.Id,
            Reference = ticket.Reference,
            Subject = ticket.Subject,
            Description = ticket.Description,
            Status = ticket.Status,
            Priority = ticket.Priority,
            TicketType = ticket.TicketType,
            RequesterType = ticket.RequesterType,
            RequesterId = ticket.RequesterId,
            DepartmentId = ticket.DepartmentId,
            Department = ticket.Department is { } d ? new CustomerDepartmentResponse(d.Id, d.Name, d.Slug) : null,
            ResolvedAt = ticket.ResolvedAt,
            ClosedAt = ticket.ClosedAt,
            CreatedAt = ticket.CreatedAt,
            UpdatedAt = ticket.UpdatedAt,
            Replies = replies.Select(r => CustomerReplyResponse.From(r, ticket.RequesterId)).ToList(),
            Attachments = ticket.Attachments.Select(CustomerAttachmentResponse.From).ToList(),
            SatisfactionRating = ticket.SatisfactionRating is { } rating
                ? new CustomerRatingResponse(rating.Id, rating.TicketId, rating.Rating, rating.Comment, rating.CreatedAt)
                : null,
            RequesterName = ticket.RequesterName ?? ticket.GuestName,
            RequesterEmail = ticket.RequesterEmail ?? ticket.GuestEmail,
            LastReplyAt = latest?.CreatedAt,
            LastReplyAuthor = latest is null ? null : latest.AuthorType ?? "Agent",
            IsLiveChat = ticket.ChatSessions.Any(s => s.Status != "ended"),
            ChatSessionId = chat?.Id,
            ChatStartedAt = chat?.CreatedAt,
            ChatMessages = withChatMessages && chat is not null
                ? replies.OrderBy(r => r.CreatedAt).Select(r => new CustomerChatMessageResponse(r.Id, r.Body, r.AuthorType,
                    CustomerReplyResponse.VisibleAuthorId(r, ticket.RequesterId), r.CreatedAt)).ToList()
                : null,
            RequesterTicketCount = requesterTicketCount,
            RelatedTickets = related.Count > 0 ? related : null,
            CustomFields = customFields,
        };
    }
}

/// <summary>A public reply as the ticket's customer may read it.</summary>
public class CustomerReplyResponse
{
    public int Id { get; init; }
    public int TicketId { get; init; }
    public string Body { get; init; } = string.Empty;
    public bool IsInternalNote => false;
    public bool IsPinned { get; init; }
    public string? Type { get; init; }
    public string? AuthorType { get; init; }

    /// <summary>The customer's own id on their replies; null on everyone else's.</summary>
    public string? AuthorId { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
    public IReadOnlyList<CustomerAttachmentResponse> Attachments { get; init; } = Array.Empty<CustomerAttachmentResponse>();

    public static bool IsPublic(Reply reply) => !reply.IsInternalNote && reply.Type != "note";

    public static string? VisibleAuthorId(Reply reply, string? requesterId) =>
        requesterId is not null && reply.AuthorId == requesterId ? reply.AuthorId : null;

    public static CustomerReplyResponse From(Reply reply, string? requesterId) => new()
    {
        Id = reply.Id,
        TicketId = reply.TicketId,
        Body = reply.Body,
        IsPinned = reply.IsPinned,
        Type = reply.Type,
        AuthorType = reply.AuthorType,
        AuthorId = VisibleAuthorId(reply, requesterId),
        CreatedAt = reply.CreatedAt,
        UpdatedAt = reply.UpdatedAt,
        Attachments = reply.Attachments.Select(CustomerAttachmentResponse.From).ToList(),
    };
}

/// <summary>A file on a public message, without where the server keeps it.</summary>
public record CustomerAttachmentResponse(int Id, string AttachableType, int AttachableId, string Filename,
    string MimeType, long Size, string? Url, DateTime CreatedAt, DateTime UpdatedAt)
{
    public static CustomerAttachmentResponse From(Attachment attachment) => new(attachment.Id, attachment.AttachableType,
        attachment.AttachableId, attachment.Filename, attachment.MimeType, attachment.Size, attachment.Url,
        attachment.CreatedAt, attachment.UpdatedAt);
}

public record CustomerDepartmentResponse(int Id, string Name, string Slug);

public record CustomerRatingResponse(int Id, int TicketId, int Rating, string? Comment, DateTime CreatedAt);

public record CustomerRelatedTicketResponse(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("reference")] string Reference,
    [property: JsonPropertyName("subject")] string Subject,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("link_type")] string LinkType);

public record CustomerChatMessageResponse(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("body")] string Body,
    [property: JsonPropertyName("author_type")] string? AuthorType,
    [property: JsonPropertyName("author_id")] string? AuthorId,
    [property: JsonPropertyName("created_at")] DateTime CreatedAt);
