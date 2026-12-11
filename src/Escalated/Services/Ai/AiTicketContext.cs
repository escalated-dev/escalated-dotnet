using Escalated.Configuration;
using Escalated.Data;
using Escalated.Enums;
using Escalated.Models;
using Escalated.Ui;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Escalated.Services.Ai;

/// <summary>
/// The ticket text AI assist sends: a short header, the conversation oldest first
/// (internal notes and the customer's email only when the admin allows them), and
/// for suggest-reply up to three knowledge base articles. When it is too long the
/// oldest messages go first; the newest always stays, cut down if it must be.
/// </summary>
public sealed class AiTicketContext
{
    public const int MaxArticles = 3;
    public const int ArticleCharacters = 1500;

    private readonly AiSettings _settings;
    private readonly EscalatedDbContext _db;
    private readonly IUserDirectory _users;
    private readonly UiPresenter _present;
    private readonly EscalatedOptions _options;

    public AiTicketContext(AiSettings settings, EscalatedDbContext db, IUserDirectory users, UiPresenter present, IOptions<EscalatedOptions> options)
    {
        _settings = settings;
        _db = db;
        _users = users;
        _present = present;
        _options = options.Value;
    }

    /// <param name="kbBaseUrl">Scheme and host for article links (e.g. <c>https://help.example.com</c>); null leaves links out.</param>
    public async Task<string> BuildAsync(Ticket ticket, bool withKnowledgeBase = false, string? kbBaseUrl = null, CancellationToken ct = default)
    {
        var limit = Math.Max(2000, _settings.Options.MaxContextCharacters);
        var requester = await _present.RequesterAsync(ticket, ct);
        var requesterName = requester?.GetValueOrDefault("name") as string ?? "Customer";
        var header = await HeaderAsync(ticket, requesterName, requester?.GetValueOrDefault("email") as string, ct);
        var articles = withKnowledgeBase ? await ArticlesAsync(ticket, kbBaseUrl, ct) : string.Empty;
        var budget = limit - header.Length - articles.Length;
        var messages = await MessagesAsync(ticket, requesterName, ct);
        var dropped = 0;

        while (messages.Count > 1 && Length(messages) > budget)
        {
            messages.RemoveAt(0);
            dropped++;
        }

        if (messages.Count > 0 && Length(messages) > budget)
        {
            messages[0] = AiText.Limit(messages[0], Math.Max(500, budget), " [cut]");
        }

        var conversation = "Conversation, oldest first:\n";
        if (dropped > 0) conversation += $"({dropped} earlier message(s) left out for length.)\n";
        conversation += messages.Count == 0 ? "(no messages)\n" : string.Join("\n", messages);

        return (header + "\n" + conversation + (articles.Length > 0 ? "\n" + articles : string.Empty)).Trim();
    }

    private async Task<string> HeaderAsync(Ticket ticket, string requesterName, string? requesterEmail, CancellationToken ct)
    {
        var department = ticket.Department?.Name;
        if (department is null && ticket.DepartmentId is { } departmentId)
        {
            department = await _db.Departments.AsNoTracking().Where(d => d.Id == departmentId).Select(d => d.Name).FirstOrDefaultAsync(ct);
        }

        var lines = new List<string>
        {
            "Subject: " + AiText.Plain(ticket.Subject),
            "Status: " + ticket.Status.ToValue().Replace('_', ' '),
            "Priority: " + ticket.Priority.ToValue().Replace('_', ' '),
            "Department: " + (department ?? "none"),
            "Customer: " + AiText.Plain(requesterName),
        };
        if (!string.IsNullOrEmpty(requesterEmail) && await _settings.BoolAsync("ai_include_customer_email", ct))
        {
            lines.Add("Customer email: " + requesterEmail);
        }

        return string.Join("\n", lines) + "\n";
    }

    private async Task<List<string>> MessagesAsync(Ticket ticket, string requesterName, CancellationToken ct)
    {
        var entries = new List<(DateTime At, string Who, string Body)>();
        if (!string.IsNullOrWhiteSpace(ticket.Description))
        {
            entries.Add((ticket.CreatedAt, $"Customer ({AiText.Plain(requesterName)})", ticket.Description));
        }

        var notes = await _settings.BoolAsync("ai_include_internal_notes", ct);
        var replies = await _db.Replies.AsNoTracking()
            .Where(r => r.TicketId == ticket.Id && (notes || !r.IsInternalNote))
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .ToListAsync(ct);
        foreach (var reply in replies)
        {
            entries.Add((reply.CreatedAt, await AuthorAsync(ticket, reply, requesterName, ct), reply.Body));
        }

        var messages = new List<string>();
        foreach (var (at, who, body) in entries)
        {
            var text = AiText.Plain(body);
            if (text.Length == 0) continue;
            messages.Add($"[{at:yyyy-MM-dd HH:mm}] {who}:\n{text}\n");
        }

        return messages;
    }

    private async Task<string> AuthorAsync(Ticket ticket, Reply reply, string requesterName, CancellationToken ct)
    {
        var customer = AgentPanelService.CustomerSide(ticket, reply);
        string name;
        if (reply.AuthorId is not null)
        {
            var user = await _users.FindAsync(reply.AuthorId, ct);
            name = !string.IsNullOrWhiteSpace(user?.Name) ? user!.Name : customer ? requesterName : "Agent";
        }
        else
        {
            name = customer ? requesterName : "System";
        }

        if (reply.IsInternalNote) return $"Internal note by agent ({AiText.Plain(name)}), not visible to the customer";
        return $"{(customer ? "Customer" : "Agent")} ({AiText.Plain(name)})";
    }

    private async Task<string> ArticlesAsync(Ticket ticket, string? kbBaseUrl, CancellationToken ct)
    {
        if (!_options.KnowledgeBase.Enabled || !await _settings.BoolAsync("ai_knowledge_base", ct)) return string.Empty;

        var words = System.Text.RegularExpressions.Regex.Split(ticket.Subject.ToLowerInvariant(), @"[^\p{L}\p{N}]+")
            .Where(word => word.Length >= 4)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(word => word.Length)
            .Take(5)
            .ToList();
        if (words.Count == 0) return string.Empty;

        // Up to five words; the query takes five, so a short list repeats its first word.
        var w = Enumerable.Range(0, 5).Select(i => i < words.Count ? words[i] : words[0]).ToArray();
        string w0 = w[0], w1 = w[1], w2 = w[2], w3 = w[3], w4 = w[4];
        var articles = await _db.Articles.AsNoTracking()
            .Where(a => a.Status == "published")
            .Where(a => a.Title.ToLower().Contains(w0) || a.Title.ToLower().Contains(w1) || a.Title.ToLower().Contains(w2)
                || a.Title.ToLower().Contains(w3) || a.Title.ToLower().Contains(w4)
                || (a.Body != null && (a.Body.ToLower().Contains(w0) || a.Body.ToLower().Contains(w1) || a.Body.ToLower().Contains(w2)
                    || a.Body.ToLower().Contains(w3) || a.Body.ToLower().Contains(w4))))
            .OrderBy(a => a.Title.ToLower().Contains(w0) ? 0 : 1)
            .ThenByDescending(a => a.UpdatedAt)
            .ThenByDescending(a => a.Id)
            .Take(MaxArticles)
            .ToListAsync(ct);
        if (articles.Count == 0) return string.Empty;

        var prefix = "/" + _options.RoutePrefix.Trim('/');
        var text = "Knowledge base articles that may help:\n";
        foreach (var article in articles)
        {
            text += "\nTitle: " + AiText.Plain(article.Title) + "\n";
            if (kbBaseUrl is not null) text += $"Link: {kbBaseUrl}{prefix}/kb/{Uri.EscapeDataString(article.Slug)}\n";
            text += AiText.Limit(AiText.Plain(article.Body), ArticleCharacters, " [cut]") + "\n";
        }

        return text;
    }

    private static int Length(List<string> messages) => messages.Sum(m => m.Length) + messages.Count;
}
