using System.Collections.Concurrent;
using System.Net.Http.Json;
using Escalated.Models;
using Escalated.Notifications;
using Escalated.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Escalated.Tests.Hosting;

/// <summary>
/// Who an @-mention in an internal note emails, through the real HTTP pipeline
/// and <c>AddEscalated()</c> with the default visibility ("all"). The mention
/// email quotes the note, so only staff who can see the ticket may get one:
/// a requester or any other directory user named in a note gets nothing.
/// </summary>
public class MentionEmailTests
{
    private const string Author = "agent-5";
    private const string Colleague = "agent-6";
    private const string Customer = "customer-7";
    private const string Stranger = "user-8";

    private sealed class RecordingTransport : IEscalatedMailTransport
    {
        public ConcurrentQueue<EmailMessage> Sent { get; } = new();
        public bool IsConfigured => true;

        public Task SendAsync(EmailMessage message, CancellationToken ct = default)
        {
            Sent.Enqueue(message);
            return Task.CompletedTask;
        }

        public List<string> To => Sent.Select(m => m.ToEmail).ToList();
    }

    private sealed class Directory : IUserDirectory
    {
        private static readonly UserDirectoryEntry[] Users =
        {
            new(Author, "alice", "alice@example.com"),
            new(Colleague, "bob", "bob@example.com"),
            new(Customer, "carol", "carol@example.com"),
            new(Stranger, "dave", "dave@example.com"),
        };

        public Task<UserDirectoryPage> ListAsync(string? search, int page, int pageSize, CancellationToken ct = default)
        {
            var items = Users.Where(u => string.IsNullOrEmpty(search)
                || u.Name!.Contains(search, StringComparison.OrdinalIgnoreCase)
                || u.Email!.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
            return Task.FromResult(new UserDirectoryPage(items, items.Count, page, pageSize));
        }

        public Task<UserDirectoryEntry?> FindAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Users.FirstOrDefault(u => u.Id == id));
    }

    private static async Task<(EscalatedTestHost Host, RecordingTransport Mail, int TicketId)> StartAsync()
    {
        var mail = new RecordingTransport();
        var host = await EscalatedTestHost.StartAsync(
            o => o.Email.Domain = "help.example.com",
            services =>
            {
                services.AddSingleton<IEscalatedMailTransport>(mail);
                services.AddSingleton<IUserDirectory, Directory>();
            });
        await host.GrantRoleAsync(Author, "escalated-agent");
        await host.GrantRoleAsync(Colleague, "escalated-agent");

        var id = 0;
        await host.SeedAsync(async db =>
        {
            var ticket = new Ticket
            {
                Reference = "ESC-MENTION",
                Subject = "Printer on fire",
                Description = "Help",
                RequesterId = Customer,
                AssignedTo = Author,
            };
            db.Tickets.Add(ticket);
            await db.SaveChangesAsync();
            id = ticket.Id;
        });
        return (host, mail, id);
    }

    [Fact]
    public async Task NoteMentioningTheRequester_EmailsNobody()
    {
        var (host, mail, id) = await StartAsync();
        await using var _ = host;

        var response = await host.ClientFor(Author).PostAsJsonAsync($"/support/agent/tickets/{id}/note",
            new { body = "@carol is about to churn, offer the refund" });
        response.EnsureSuccessStatusCode();

        Assert.Empty(mail.Sent);
        Assert.Equal(0, await host.QueryAsync(db => db.Mentions.CountAsync()));
        Assert.Equal(0, await host.QueryAsync(db => db.AgentNotifications.CountAsync()));
    }

    [Fact]
    public async Task NoteMentioningANonStaffDirectoryUser_EmailsNobody()
    {
        var (host, mail, id) = await StartAsync();
        await using var _ = host;

        var response = await host.ClientFor(Author).PostAsJsonAsync($"/support/agent/tickets/{id}/note",
            new { body = "cc @dave on the internal plan" });
        response.EnsureSuccessStatusCode();

        Assert.Empty(mail.Sent);
        Assert.Equal(0, await host.QueryAsync(db => db.Mentions.CountAsync()));
    }

    [Fact]
    public async Task NoteMentioningStaff_EmailsOnlyTheStaffMember()
    {
        var (host, mail, id) = await StartAsync();
        await using var _ = host;

        var response = await host.ClientFor(Author).PostAsJsonAsync($"/support/agent/tickets/{id}/note",
            new { body = "@bob can you check this? @carol @dave" });
        response.EnsureSuccessStatusCode();

        var message = Assert.Single(mail.Sent);
        Assert.Equal("bob@example.com", message.ToEmail);
        Assert.Contains("can you check this?", message.Body);
        var mention = Assert.Single(await host.QueryAsync(db => db.Mentions.ToListAsync()));
        Assert.Equal(Colleague, mention.UserId);
    }

    [Fact]
    public async Task PublicReplyNamingSomeone_StillEmailsOnlyTheRequester()
    {
        var (host, mail, id) = await StartAsync();
        await using var _ = host;

        var response = await host.ClientFor(Author).PostAsJsonAsync($"/support/agent/tickets/{id}/reply",
            new { body = "Thanks @carol, @bob will follow up" });
        response.EnsureSuccessStatusCode();

        Assert.Equal(new[] { "carol@example.com" }, mail.To);
        Assert.Equal(0, await host.QueryAsync(db => db.Mentions.CountAsync()));
    }
}
