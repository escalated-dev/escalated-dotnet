using Escalated.Configuration;
using Escalated.Models;
using Escalated.Notifications;
using Escalated.Services.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Escalated.Tests.Hosting.AgentEmailReplyTests;

namespace Escalated.Tests.Hosting;

/// <summary>
/// The Reply-To and the reply-by-email lines on outbound ticket notifications,
/// as escalated-laravel's AgentReplyAddressNotificationTest. With the options
/// off, every message is exactly as before.
/// </summary>
public class AgentReplyAddressNotificationTests
{
    private const string Follower = "follower-8";

    private static async Task<(EscalatedTestHost Host, RecordingTransport Mail, int TicketId)> StartAsync(
        Action<EscalatedOptions>? configure = null, string requester = Customer)
    {
        var (host, mail, id) = await AgentEmailReplyTests.StartAsync(o =>
        {
            o.Email.AgentReplies.Enabled = false;
            configure?.Invoke(o);
        });
        await host.SeedAsync(async db =>
        {
            var ticket = await db.Tickets.SingleAsync(t => t.Id == id);
            ticket.RequesterId = requester;
            ticket.AssignedTo = Agent;
            ticket.Description = "The printer is on fire.";
            db.TicketFollowers.Add(new TicketFollower { TicketId = id, UserId = OtherAgent });
            await db.SaveChangesAsync();
        });
        return (host, mail, id);
    }

    /// <summary>
    /// Every ticket notification. The assigned agent gets six (all but the status
    /// change, which goes to the requester and followers), the customer three, and
    /// the following agent two (the reply and the status change).
    /// </summary>
    private static async Task SendEveryNotificationAsync(EscalatedTestHost host, int ticketId)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Data.EscalatedDbContext>();
        var sender = scope.ServiceProvider.GetRequiredService<IEscalatedNotificationSender>();
        var ticket = await db.Tickets.SingleAsync(t => t.Id == ticketId);
        var reply = new Reply { Id = 99, TicketId = ticketId, Body = "It is still smoking.", AuthorId = Follower };

        await sender.SendNewTicketNotificationAsync(ticket);
        await sender.SendReplyNotificationAsync(reply, ticket);
        await sender.SendMentionNotificationAsync(reply, ticket, Agent);
        await sender.SendAssignmentNotificationAsync(ticket, Agent, causerId: null);
        await sender.SendStatusChangeNotificationAsync(ticket, "open", "resolved", causerId: null);
        await sender.SendSlaBreachNotificationAsync(ticket, "resolution");
        await sender.SendEscalationNotificationAsync(ticket);
    }

    private static string RequesterAddress(int id) => MessageIdUtil.BuildReplyTo(id, Secret, Domain)!;

    [Fact]
    public async Task GivesEveryRecipientTodaysReplyToWhileAgentRepliesAreOff()
    {
        var (host, mail, id) = await StartAsync();
        await using var _ = host;

        await SendEveryNotificationAsync(host, id);

        Assert.Equal(6, mail.To("dana@example.com").Count);
        Assert.Equal(3, mail.To("sam@customer.test").Count);
        Assert.Equal(2, mail.To("other@example.com").Count);
        Assert.All(mail.Sent, m => Assert.Equal(RequesterAddress(id), m.ReplyTo));
        Assert.All(mail.Sent, m => Assert.DoesNotContain("##-", m.Body));
        Assert.All(mail.Sent, m => Assert.DoesNotContain("#note", m.Body));
    }

    [Fact]
    public async Task GivesAStaffRecipientTheirOwnReplyToWhileAgentRepliesAreOn()
    {
        var (host, mail, id) = await StartAsync(o => o.Email.AgentReplies.Enabled = true);
        await using var _ = host;

        await SendEveryNotificationAsync(host, id);

        Assert.Equal(6, mail.To("dana@example.com").Count);
        Assert.Equal(2, mail.To("other@example.com").Count);
        Assert.All(mail.To("dana@example.com"), m => Assert.Equal(AgentAddress(id), m.ReplyTo));
        Assert.All(mail.To("other@example.com"), m => Assert.Equal(AgentAddress(id, OtherAgent), m.ReplyTo));
        Assert.All(mail.To("sam@customer.test"), m => Assert.Equal(RequesterAddress(id), m.ReplyTo));
    }

    [Fact]
    public async Task KeepsTheRequesterReplyToForAStaffMemberWhoIsTheRequester()
    {
        var (host, mail, id) = await StartAsync(o => o.Email.AgentReplies.Enabled = true, requester: Agent);
        await using var _ = host;

        using (var scope = host.Services.CreateScope())
        {
            var ticket = await scope.ServiceProvider.GetRequiredService<Data.EscalatedDbContext>().Tickets.SingleAsync(t => t.Id == id);
            await scope.ServiceProvider.GetRequiredService<IEscalatedNotificationSender>().SendNewTicketNotificationAsync(ticket);
        }

        Assert.Equal(RequesterAddress(id), Assert.Single(mail.To("dana@example.com")).ReplyTo);
    }

    [Fact]
    public async Task KeepsTheRequesterReplyToForARecipientWhoIsNotStaff()
    {
        var (host, mail, id) = await StartAsync(o => o.Email.AgentReplies.Enabled = true);
        await using var _ = host;
        await host.SeedAsync(async db =>
        {
            db.RoleUsers.RemoveRange(await db.RoleUsers.Where(r => r.UserId == OtherAgent).ToListAsync());
            await db.SaveChangesAsync();
        });

        await SendEveryNotificationAsync(host, id);

        Assert.All(mail.To("other@example.com"), m => Assert.Equal(RequesterAddress(id), m.ReplyTo));
        Assert.NotEmpty(mail.To("other@example.com"));
    }

    [Fact]
    public async Task SetsNoReplyToWithoutAnInboundSecretEvenWithAgentRepliesOn()
    {
        var (host, mail, id) = await StartAsync(o =>
        {
            o.Email.InboundSecret = string.Empty;
            o.Email.AgentReplies.Enabled = true;
        });
        await using var _ = host;

        await SendEveryNotificationAsync(host, id);

        Assert.NotEmpty(mail.Sent);
        Assert.All(mail.Sent, m => Assert.Null(m.ReplyTo));
        Assert.All(mail.Sent, m => Assert.DoesNotContain("#note", m.Body));
    }

    [Fact]
    public async Task ShowsTheCustomersWordsTheMarkerAndTheAgentHintInAgentNotifications()
    {
        var (host, mail, id) = await StartAsync(o => o.Email.AgentReplies.Enabled = true);
        await using var _ = host;

        await SendEveryNotificationAsync(host, id);

        var toAgent = mail.To("dana@example.com");
        Assert.All(toAgent, m => Assert.StartsWith("<p>##- Reply above this line -##</p><p>" + EmailTemplates.AgentReplyHint + "</p>", m.Body));
        Assert.Contains(toAgent, m => m.Body.Contains("It is still smoking."));
        Assert.Contains(toAgent, m => m.Body.Contains("The printer is on fire."));

        var toCustomer = mail.To("sam@customer.test");
        Assert.All(toCustomer, m => Assert.Contains("##- Reply above this line -##", m.Body));
        Assert.All(toCustomer, m => Assert.DoesNotContain("#note", m.Body));
    }

    [Fact]
    public async Task AddsTheMarkerForRequestersWhenOnlyRequesterStrippingIsOn()
    {
        var (host, mail, id) = await StartAsync();
        await using var _ = host;
        await SetAsync(host, InboundEmailSettings.StripQuotedRequesterRepliesKey, "1");

        await SendEveryNotificationAsync(host, id);

        Assert.All(mail.To("sam@customer.test"), m => Assert.StartsWith("<p>##- Reply above this line -##</p>", m.Body));
        Assert.All(mail.Sent, m => Assert.Equal(RequesterAddress(id), m.ReplyTo));
        Assert.All(mail.Sent, m => Assert.DoesNotContain("#note", m.Body));
    }
}
