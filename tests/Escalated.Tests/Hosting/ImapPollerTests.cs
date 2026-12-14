using System.Text;
using Escalated.Services.Email.Inbound;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Escalated.Tests.Hosting;

public class ImapPollerTests
{
    [Fact]
    public async Task RepeatedDeliveryUsesTheMailboxUidAndAcknowledgesOnlyAfterProcessing()
    {
        var (host, mail, id) = await AgentEmailReplyTests.StartAsync();
        await using var lifetime = host;
        var poller = host.Services.GetRequiredService<ImapPoller>();
        var message = "From: Guest <guest@example.test>\r\nTo: support@example.test\r\nSubject: =?utf-8?Q?Caf=C3=A9?=\r\n\r\nQuestion";
        var key = ImapPoller.Identity("mail.example.test", 993, "support", "INBOX", 10, 12);
        Assert.NotEqual(key, ImapPoller.Identity("mail.example.test", 993, "support", "INBOX", 11, 12));
        var attempts = 0;
        async Task MarkSeen(CancellationToken ct)
        {
            Assert.Equal(2, await host.QueryAsync(db => db.Tickets.CountAsync()));
            if (++attempts == 1) throw new IOException("Flag update failed");
        }
        var bytes = Encoding.UTF8.GetBytes(message);
        await Assert.ThrowsAsync<IOException>(() => poller.DeliverAsync(bytes, key, MarkSeen));
        await poller.DeliverAsync(bytes, key, MarkSeen);
        Assert.Equal(2, attempts);
        Assert.Equal(2, await host.QueryAsync(db => db.Tickets.CountAsync()));
        Assert.Empty(await AgentEmailReplyTests.RepliesAsync(host));
    }

    [Fact]
    public async Task KeepsReservedRecipientsAndLeavesMalformedMessagesUnread()
    {
        var (host, mail, id) = await AgentEmailReplyTests.StartAsync(o => o.Email.AgentReplies.Enabled = false);
        await using var lifetime = host;
        var poller = host.Services.GetRequiredService<ImapPoller>();
        var message = $"From: Agent <agent@example.com>\r\nTo: support@example.test\r\nDelivered-To: reply+{id}.a2.0000000000000000@example.test\r\nMessage-ID: <original@mail.test>\r\n\r\nHello";
        var seen = 0;
        Task MarkSeen(CancellationToken ct)
        {
            seen++;
            return Task.CompletedTask;
        }
        await poller.DeliverAsync(Encoding.UTF8.GetBytes(message), "fallback", MarkSeen);
        Assert.Equal(1, await host.QueryAsync(db => db.Tickets.CountAsync()));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            poller.DeliverAsync(Encoding.UTF8.GetBytes("To: test@example.test\r\n\r\nBad"), "fallback", MarkSeen));
        Assert.Equal(1, seen);
    }
}
