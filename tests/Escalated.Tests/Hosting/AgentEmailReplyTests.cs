using System.Collections.Concurrent;
using System.Text.Json;
using Escalated.Configuration;
using Escalated.Data;
using Escalated.Enums;
using Escalated.Models;
using Escalated.Notifications;
using Escalated.Services;
using Escalated.Services.Email;
using Escalated.Services.Email.Inbound;
using Escalated.Tests.Services.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Escalated.Tests.Hosting;

/// <summary>
/// Agent reply by email, through <c>AddEscalated()</c>: a staff member answers a
/// notification from their own mailbox and the reply posts on the ticket as them.
/// Mirrors escalated-laravel's AgentEmailReplyTest.
/// </summary>
public class AgentEmailReplyTests
{
    internal const string Secret = "test-secret";
    internal const string Domain = "support.example.com";
    internal const string Agent = "agent-5";
    internal const string OtherAgent = "agent-6";
    internal const string Customer = "customer-7";
    internal const string Trusted = "mx.support.example.com";

    internal sealed class RecordingTransport : IEscalatedMailTransport
    {
        public ConcurrentQueue<EmailMessage> Sent { get; } = new();
        public bool IsConfigured => true;

        public Task SendAsync(EmailMessage message, CancellationToken ct = default)
        {
            Sent.Enqueue(message);
            return Task.CompletedTask;
        }

        public List<EmailMessage> To(string email) => Sent.Where(m => m.ToEmail == email).ToList();

        public int NoticesTo(string email) => To(email).Count(m => m.Subject.Contains("did not post"));
    }

    internal sealed class Directory : IUserDirectory
    {
        public static readonly Dictionary<string, string> Emails = new()
        {
            [Agent] = "dana@example.com",
            [OtherAgent] = "other@example.com",
            [Customer] = "sam@customer.test",
        };

        public Task<UserDirectoryPage> ListAsync(string? search, int page, int pageSize, CancellationToken ct = default) =>
            Task.FromResult(new UserDirectoryPage(Array.Empty<UserDirectoryEntry>(), 0, page, pageSize));

        public Task<UserDirectoryEntry?> FindAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(Emails.TryGetValue(id, out var email) ? new UserDirectoryEntry(id, id, email) : null);
    }

    internal static async Task<(EscalatedTestHost Host, RecordingTransport Mail, int TicketId)> StartAsync(
        Action<EscalatedOptions>? configure = null, TicketStatus status = TicketStatus.Open)
    {
        var mail = new RecordingTransport();
        var host = await EscalatedTestHost.StartAsync(
            o =>
            {
                o.Email.Domain = Domain;
                o.Email.InboundSecret = Secret;
                o.Email.AgentReplies.Enabled = true;
                // The authserv-id DmarcPass() writes: our own receiving server.
                o.Email.AgentReplies.TrustedAuthservIds = new List<string> { Trusted };
                configure?.Invoke(o);
            },
            services =>
            {
                services.AddSingleton<IEscalatedMailTransport>(mail);
                services.AddSingleton<IUserDirectory, Directory>();
            });
        await host.GrantRoleAsync(Agent, "escalated-agent");
        await host.GrantRoleAsync(OtherAgent, "escalated-agent");

        var id = 0;
        await host.SeedAsync(async db =>
        {
            var ticket = new Ticket
            {
                Reference = "ESC-00042",
                Subject = "Printer on fire",
                RequesterId = Customer,
                RequesterType = "User",
                Status = status,
            };
            db.Tickets.Add(ticket);
            await db.SaveChangesAsync();
            id = ticket.Id;
        });
        return (host, mail, id);
    }

    internal static SenderAuthenticationResult DmarcPass(string domain = "example.com") =>
        SenderAuthentication.FromAuthenticationResults($"{Trusted}; dmarc=pass header.from={domain}")!;

    internal static string AgentAddress(int ticketId, string userId = Agent) =>
        MessageIdUtil.BuildAgentReplyTo(ticketId, userId, Secret, Domain)!;

    internal static InboundMessage AgentEmail(
        string to,
        string from = "dana@example.com",
        string? text = "The replacement ships Monday.",
        string? html = null,
        SenderAuthenticationResult? authentication = null,
        bool authenticated = true,
        Dictionary<string, string>? headers = null,
        IReadOnlyList<InboundAttachment>? attachments = null) => new()
        {
            FromEmail = from,
            FromName = "Dana Agent",
            ToEmail = to,
            Subject = "RE: [ESC-00042] Printer on fire",
            BodyText = text,
            BodyHtml = html,
            MessageId = $"<{Guid.NewGuid():N}@example.com>",
            Authentication = authenticated ? authentication ?? DmarcPass() : null,
            Headers = headers ?? new Dictionary<string, string>(),
            Attachments = attachments ?? Array.Empty<InboundAttachment>(),
        };

    internal static async Task<(ProcessResult Result, InboundEmail Row)> ProcessAsync(EscalatedTestHost host, InboundMessage message)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<EscalatedDbContext>();
        var row = new InboundEmail { FromEmail = message.FromEmail, ToEmail = message.ToEmail, Adapter = "postmark", Status = "pending" };
        db.InboundEmails.Add(row);
        await db.SaveChangesAsync();
        var result = await scope.ServiceProvider.GetRequiredService<InboundEmailService>().ProcessAsync(message, row);
        return (result, row);
    }

    internal static Task SetAsync(EscalatedTestHost host, string key, string value) => host.SeedAsync(async db =>
        await new SettingsService(db).SetAsync(key, value));

    internal static Task<List<Reply>> RepliesAsync(EscalatedTestHost host) =>
        host.QueryAsync(db => db.Replies.AsNoTracking().OrderBy(r => r.Id).ToListAsync());

    internal static Task<TicketStatus> StatusAsync(EscalatedTestHost host, int id) =>
        host.QueryAsync(db => db.Tickets.Where(t => t.Id == id).Select(t => t.Status).SingleAsync());

    private static Task<int> TicketCountAsync(EscalatedTestHost host) => host.QueryAsync(db => db.Tickets.CountAsync());

    private static async Task AssertRejectedAsync(EscalatedTestHost host, (ProcessResult Result, InboundEmail Row) processed, string reason)
    {
        Assert.Equal(ProcessOutcome.Rejected, processed.Result.Outcome);
        Assert.Equal(reason, processed.Result.Reason);
        Assert.Equal("rejected", processed.Row.Status);
        Assert.Empty(await RepliesAsync(host));
        Assert.Equal(1, await TicketCountAsync(host));
    }

    [Fact]
    public async Task PostsAnAgentReplyOnTheTicketAndMailsTheCustomerOnce()
    {
        var (host, mail, id) = await StartAsync();
        await using var _ = host;

        var (result, row) = await ProcessAsync(host, AgentEmail(AgentAddress(id)));

        var reply = Assert.Single(await RepliesAsync(host));
        Assert.Equal(ProcessOutcome.RepliedToExisting, result.Outcome);
        Assert.Equal("replied", row.Status);
        Assert.Equal(id, row.TicketId);
        Assert.Equal(reply.Id, row.ReplyId);
        Assert.Equal(id, reply.TicketId);
        Assert.Equal(Agent, reply.AuthorId);
        Assert.False(reply.IsInternalNote);
        Assert.Equal("The replacement ships Monday.", reply.Body);
        Assert.Equal(1, await TicketCountAsync(host));
        Assert.Single(mail.To("sam@customer.test"));
        Assert.Equal(0, mail.NoticesTo("dana@example.com"));
    }

    [Fact]
    public async Task FindsTheAgentAddressInDeliveredToWhenTheAdapterReportsAnotherRecipient()
    {
        var (host, _, id) = await StartAsync();
        await using var _h = host;

        var (result, _) = await ProcessAsync(host, AgentEmail("support@support.example.com",
            headers: new Dictionary<string, string> { ["Delivered-To"] = AgentAddress(id) }));

        Assert.Equal(ProcessOutcome.RepliedToExisting, result.Outcome);
        Assert.Single(await RepliesAsync(host));
    }

    [Fact]
    public async Task KeepsTodaysBehaviourForAnAgentWritingToTheRequesterAddress()
    {
        var (host, _, id) = await StartAsync();
        await using var _h = host;

        var (result, _) = await ProcessAsync(host, AgentEmail(MessageIdUtil.BuildReplyTo(id, Secret, Domain)));

        Assert.Equal(ProcessOutcome.CreatedNew, result.Outcome);
        Assert.NotEqual(id, result.TicketId);
        Assert.Equal(2, await TicketCountAsync(host));
        Assert.Empty(await host.QueryAsync(db => db.Replies.Where(r => r.TicketId == id).ToListAsync()));
    }

    [Fact]
    public async Task RejectsAReplyFromAnotherFromAddressAndTellsTheAgentAtTheirStoredAddress()
    {
        var (host, mail, id) = await StartAsync();
        await using var _h = host;

        var processed = await ProcessAsync(host, AgentEmail(AgentAddress(id), from: "attacker@evil.test"));

        await AssertRejectedAsync(host, processed, InboundEmailService.RejectSenderMismatch);
        Assert.Equal(id, processed.Row.TicketId);
        Assert.Equal(1, mail.NoticesTo("dana@example.com"));
        Assert.Empty(mail.To("attacker@evil.test"));
        Assert.Empty(mail.To("sam@customer.test"));

        var notice = mail.To("dana@example.com").Single();
        Assert.Equal("Your reply to ESC-00042 did not post", notice.Subject);
        Assert.Contains("does not match your account", notice.Body);
        Assert.Equal("auto-generated", notice.Headers["Auto-Submitted"]);
        Assert.Null(notice.ReplyTo);
    }

    [Fact]
    public async Task RejectsAReplyThatFailsDmarcWhileAuthenticationIsRequired()
    {
        var (host, mail, id) = await StartAsync();
        await using var _h = host;
        var failed = SenderAuthentication.FromAuthenticationResults(
            $"{Trusted}; spf=fail smtp.mailfrom=example.com; dkim=none; dmarc=fail header.from=example.com");

        var processed = await ProcessAsync(host, AgentEmail(AgentAddress(id), authentication: failed));

        await AssertRejectedAsync(host, processed, InboundEmailService.RejectNotAuthenticated);
        Assert.Equal(1, mail.NoticesTo("dana@example.com"));
    }

    [Fact]
    public async Task RejectsAReplyWithNoAuthenticationResultsWhileAuthenticationIsRequired()
    {
        var (host, _, id) = await StartAsync();
        await using var _h = host;

        var processed = await ProcessAsync(host, AgentEmail(AgentAddress(id), authenticated: false));

        await AssertRejectedAsync(host, processed, InboundEmailService.RejectNotAuthenticated);
    }

    [Fact]
    public async Task RejectsHeaderResultsWhileNoTrustedAuthservIdIsConfiguredAndSaysSetupIsUnfinished()
    {
        var (host, mail, id) = await StartAsync(o => o.Email.AgentReplies.TrustedAuthservIds = new List<string>());
        await using var _h = host;

        // A passing header, as the sender could have written it themselves.
        var processed = await ProcessAsync(host, AgentEmail(AgentAddress(id)));

        await AssertRejectedAsync(host, processed, InboundEmailService.RejectAuthenticationNotConfigured);
        Assert.Contains("An administrator needs to finish the setup", mail.To("dana@example.com").Single().Body);
    }

    [Fact]
    public async Task AcceptsHeaderResultsFromATrustedAuthservIdSetOnTheAdminSettingsPage()
    {
        var (host, _, id) = await StartAsync(o => o.Email.AgentReplies.TrustedAuthservIds = new List<string>());
        await using var _h = host;
        await SetAsync(host, InboundEmailSettings.AgentRepliesTrustedAuthservIdsKey, "mx.other.test, MX.Support.Example.com");

        var (result, _) = await ProcessAsync(host, AgentEmail(AgentAddress(id)));

        Assert.Equal(ProcessOutcome.RepliedToExisting, result.Outcome);
        Assert.Single(await RepliesAsync(host));
    }

    [Fact]
    public async Task RejectsHeaderResultsFromAnAuthservIdThatIsNotTrusted()
    {
        var (host, _, id) = await StartAsync();
        await using var _h = host;
        var forged = SenderAuthentication.FromAuthenticationResults("mx.attacker.test; dmarc=pass header.from=example.com");

        var processed = await ProcessAsync(host, AgentEmail(AgentAddress(id), authentication: forged));

        await AssertRejectedAsync(host, processed, InboundEmailService.RejectNotAuthenticated);
    }

    [Fact]
    public async Task AcceptsSesVerdictsWithNoTrustedAuthservIdConfigured()
    {
        var (host, _, id) = await StartAsync(o => o.Email.AgentReplies.TrustedAuthservIds = new List<string>());
        await using var _h = host;
        var receipt = JsonDocument.Parse("""
            {"spfVerdict":{"status":"PASS"},"dkimVerdict":{"status":"PASS"},"dmarcVerdict":{"status":"PASS"}}
            """).RootElement;

        var (result, _) = await ProcessAsync(host, AgentEmail(AgentAddress(id),
            authentication: SenderAuthentication.FromSesReceipt(receipt, "dana@example.com", null)));

        Assert.Equal(ProcessOutcome.RepliedToExisting, result.Outcome);
    }

    [Fact]
    public async Task AcceptsAnUnauthenticatedReplyWhenAuthenticationIsNotRequired()
    {
        var (host, _, id) = await StartAsync(o => o.Email.AgentReplies.RequireAuthentication = false);
        await using var _h = host;

        var (result, _) = await ProcessAsync(host, AgentEmail(AgentAddress(id), authenticated: false));

        Assert.Equal(ProcessOutcome.RepliedToExisting, result.Outcome);
    }

    [Theory]
    [InlineData("tampered MAC")]
    [InlineData("another user id")]
    [InlineData("another ticket id")]
    public async Task RejectsATamperedOrRepointedAddressWithoutANotice(string change)
    {
        var (host, mail, id) = await StartAsync();
        await using var _h = host;
        var address = AgentAddress(id);
        address = change switch
        {
            "tampered MAC" => System.Text.RegularExpressions.Regex.Replace(address, @"\.[a-f0-9]{16}@", ".0123456789abcdef@"),
            "another user id" => address.Replace($".a{Agent}.", $".a{OtherAgent}."),
            _ => address.Replace($"reply+{id}.", $"reply+{id + 1}."),
        };

        var processed = await ProcessAsync(host, AgentEmail(address));

        await AssertRejectedAsync(host, processed, InboundEmailService.RejectInvalidAddress);
        Assert.Empty(mail.Sent);
    }

    [Fact]
    public async Task RejectsAnAddressForAUserWhoIsNotInTheDirectoryWithoutANotice()
    {
        var (host, mail, id) = await StartAsync();
        await using var _h = host;

        var processed = await ProcessAsync(host, AgentEmail(AgentAddress(id, "gone-9")));

        await AssertRejectedAsync(host, processed, InboundEmailService.RejectUnknownUser);
        Assert.Empty(mail.Sent);
    }

    [Fact]
    public async Task RejectsAReplyToATicketThatNoLongerExists()
    {
        var (host, mail, id) = await StartAsync();
        await using var _h = host;

        var processed = await ProcessAsync(host, AgentEmail(AgentAddress(id + 100)));

        await AssertRejectedAsync(host, processed, InboundEmailService.RejectTicketNotFound);
        Assert.Contains($"#{id + 100}", mail.To("dana@example.com").Single().Subject);
    }

    [Fact]
    public async Task RejectsAReplyFromAnAgentWhoLostAccessToTheTicketsDepartment()
    {
        var (host, mail, id) = await StartAsync(o => o.Visibility = "department");
        await using var _h = host;
        var departmentId = 0;
        await host.SeedAsync(async db =>
        {
            var department = new Department { Name = "Billing", Slug = "billing" };
            db.Departments.Add(department);
            await db.SaveChangesAsync();
            departmentId = department.Id;
            (await db.Tickets.SingleAsync(t => t.Id == id)).DepartmentId = department.Id;
            await db.SaveChangesAsync();
        });

        var processed = await ProcessAsync(host, AgentEmail(AgentAddress(id)));

        await AssertRejectedAsync(host, processed, InboundEmailService.RejectNoAccess);
        Assert.Equal(1, mail.NoticesTo("dana@example.com"));

        // Back in the department, the same kind of reply posts.
        await host.SeedAsync(async db =>
        {
            db.DepartmentAgents.Add(new DepartmentAgent { DepartmentId = departmentId, AgentId = Agent });
            await db.SaveChangesAsync();
        });
        Assert.Equal(ProcessOutcome.RepliedToExisting, (await ProcessAsync(host, AgentEmail(AgentAddress(id)))).Result.Outcome);
    }

    [Fact]
    public async Task RejectsAReplyFromSomeoneWhoIsNoLongerStaff()
    {
        var (host, _, id) = await StartAsync();
        await using var _h = host;
        await host.SeedAsync(async db =>
        {
            db.RoleUsers.RemoveRange(await db.RoleUsers.Where(r => r.UserId == Agent).ToListAsync());
            await db.SaveChangesAsync();
        });

        var processed = await ProcessAsync(host, AgentEmail(AgentAddress(id)));

        await AssertRejectedAsync(host, processed, InboundEmailService.RejectNoAccess);
    }

    [Fact]
    public async Task RejectsAReplyFromADomainThatIsNotAllowed()
    {
        var (host, _, id) = await StartAsync(o => o.Email.AgentReplies.AllowedDomains = new List<string> { "corp.example.net" });
        await using var _h = host;

        await AssertRejectedAsync(host, await ProcessAsync(host, AgentEmail(AgentAddress(id))), InboundEmailService.RejectDomainNotAllowed);

        await SetAsync(host, InboundEmailSettings.AgentRepliesAllowedDomainsKey, "example.com, corp.example.net");
        Assert.Equal(ProcessOutcome.RepliedToExisting, (await ProcessAsync(host, AgentEmail(AgentAddress(id)))).Result.Outcome);
    }

    [Theory]
    [InlineData("gmail.txt", "I've reset the printer queue. Can you try again and let me know?\n\nDana")]
    [InlineData("outlook.txt", "Hi Sam,\n\nThe replacement ships Monday.\n\nRegards,\nDana Agent")]
    [InlineData("apple-macos.txt", "Will do, I'll send the label today.")]
    public async Task SavesOnlyTheNewTextOfAnAgentReplyWithQuotedHistory(string fixture, string expected)
    {
        var (host, _, id) = await StartAsync();
        await using var _h = host;

        await ProcessAsync(host, AgentEmail(AgentAddress(id), text: EmailReplyFixtures.Read(fixture)));

        Assert.Equal(expected, Assert.Single(await RepliesAsync(host)).Body);
    }

    [Fact]
    public async Task SavesOnlyTheNewMarkupOfAnHtmlOnlyAgentReply()
    {
        var (host, _, id) = await StartAsync();
        await using var _h = host;

        await ProcessAsync(host, AgentEmail(AgentAddress(id), text: null, html: EmailReplyFixtures.Read("outlook.html")));

        var body = Assert.Single(await RepliesAsync(host)).Body;
        Assert.Contains("<i>Monday</i>", body);
        Assert.DoesNotContain("From:", body);
        Assert.DoesNotContain("Reply above this line", body);
    }

    [Fact]
    public async Task RejectsAnAgentReplyWithNothingAboveTheQuote()
    {
        var (host, _, id) = await StartAsync();
        await using var _h = host;

        var processed = await ProcessAsync(host, AgentEmail(AgentAddress(id),
            text: "On Tue, Dec 9, 2026 at 10:15 AM Acme <x@y.test> wrote:\n> ##- Reply above this line -##\n> old"));

        await AssertRejectedAsync(host, processed, InboundEmailService.RejectEmptyBody);
    }

    [Fact]
    public async Task SavesANoteReplyAsAnInternalNoteAndDoesNotMailTheCustomer()
    {
        var (host, mail, id) = await StartAsync();
        await using var _h = host;

        var (result, _) = await ProcessAsync(host, AgentEmail(AgentAddress(id),
            text: "\n#NOTE\nCustomer is on the legacy plan, check billing first.\n\nOn Tue, Dec 9, 2026 at 10:15 AM Acme <x@y.test> wrote:\n> old"));

        var reply = Assert.Single(await RepliesAsync(host));
        Assert.True(result.IsInternalNote);
        Assert.True(reply.IsInternalNote);
        Assert.Equal("Customer is on the legacy plan, check billing first.", reply.Body);
        Assert.Equal(Agent, reply.AuthorId);
        Assert.Empty(mail.To("sam@customer.test"));
    }

    [Fact]
    public async Task SavesAnHtmlNoteReplyWithoutTheCommand()
    {
        var (host, _, id) = await StartAsync();
        await using var _h = host;

        await ProcessAsync(host, AgentEmail(AgentAddress(id), text: null, html: "<div>#note<br>Check <b>billing</b>.</div>"));

        var reply = Assert.Single(await RepliesAsync(host));
        Assert.True(reply.IsInternalNote);
        Assert.Equal("<div>Check <b>billing</b>.</div>", reply.Body);
    }

    [Fact]
    public async Task TreatsNoteOnlyAsAnExactFirstLine()
    {
        var (host, _, id) = await StartAsync();
        await using var _h = host;

        await ProcessAsync(host, AgentEmail(AgentAddress(id), text: "See #note below\n#note"));

        Assert.False(Assert.Single(await RepliesAsync(host)).IsInternalNote);
    }

    [Fact]
    public async Task StoresAttachmentsOnTheAgentReply()
    {
        var root = Path.Combine(Path.GetTempPath(), "escalated-agent-reply-" + Guid.NewGuid().ToString("N"));
        var (host, _, id) = await StartAsync(o => o.Attachments.LocalRoot = root);
        await using var _h = host;

        try
        {
            await ProcessAsync(host, AgentEmail(AgentAddress(id), attachments: new[]
            {
                new InboundAttachment { Name = "label.txt", ContentType = "text/plain", Content = "label"u8.ToArray() },
            }));

            var reply = Assert.Single(await RepliesAsync(host));
            var stored = Assert.Single(await host.QueryAsync(db => db.Attachments.AsNoTracking().ToListAsync()));
            Assert.Equal(reply.Id, stored.AttachableId);
            Assert.Equal("label.txt", stored.Filename);
        }
        finally
        {
            if (System.IO.Directory.Exists(root)) System.IO.Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task IgnoresAnOutOfOfficeReplyFromAnAgentWithoutANotice()
    {
        var (host, mail, id) = await StartAsync();
        await using var _h = host;

        var (result, row) = await ProcessAsync(host, AgentEmail(AgentAddress(id),
            text: "I am out of the office until Monday.",
            authenticated: false,
            headers: new Dictionary<string, string> { ["Auto-Submitted"] = "auto-replied" }));

        Assert.Equal(ProcessOutcome.Ignored, result.Outcome);
        Assert.Equal("ignored", row.Status);
        Assert.Empty(await RepliesAsync(host));
        Assert.Equal(1, await TicketCountAsync(host));
        Assert.Empty(mail.Sent);
    }

    [Fact]
    public async Task RateLimitsRejectionNoticesPerPerson()
    {
        var (host, mail, id) = await StartAsync();
        await using var _h = host;

        for (var i = 1; i <= 5; i++)
        {
            await ProcessAsync(host, AgentEmail(AgentAddress(id), from: $"spoof{i}@evil.test"));
        }

        Assert.Equal(5, await host.QueryAsync(db => db.InboundEmails.CountAsync(e => e.Status == "rejected")));
        Assert.Equal(3, mail.NoticesTo("dana@example.com"));
    }

    [Fact]
    public async Task SendsNoRejectionNoticeWhenNoticesAreTurnedOff()
    {
        var (host, mail, id) = await StartAsync();
        await using var _h = host;
        await SetAsync(host, InboundEmailSettings.AgentRepliesNotifyOnRejectionKey, "0");

        var processed = await ProcessAsync(host, AgentEmail(AgentAddress(id), from: "x@evil.test"));

        Assert.Equal("rejected", processed.Row.Status);
        Assert.Empty(mail.Sent);
    }

    [Fact]
    public async Task TakesTodaysPathForAnAgentAddressWhileTheFeatureIsOff()
    {
        var (host, _, id) = await StartAsync(o => o.Email.AgentReplies.Enabled = false);
        await using var _h = host;

        var (result, _) = await ProcessAsync(host, AgentEmail(AgentAddress(id)));

        // Exactly as before this feature: an unrecognised address opens a ticket.
        Assert.Equal(ProcessOutcome.CreatedNew, result.Outcome);
        Assert.Equal(2, await TicketCountAsync(host));
        Assert.Empty(await host.QueryAsync(db => db.Replies.Where(r => r.TicketId == id).ToListAsync()));
    }

    [Fact]
    public async Task LetsTheAdminSettingSwitchAgentRepliesOnOverConfig()
    {
        var (host, _, id) = await StartAsync(o => o.Email.AgentReplies.Enabled = false);
        await using var _h = host;
        await SetAsync(host, InboundEmailSettings.AgentRepliesEnabledKey, "1");

        Assert.Equal(ProcessOutcome.RepliedToExisting, (await ProcessAsync(host, AgentEmail(AgentAddress(id)))).Result.Outcome);
    }

    [Fact]
    public async Task LeavesAResolvedTicketResolvedAfterAnAgentReplyByDefault()
    {
        var (host, _, id) = await StartAsync(status: TicketStatus.Resolved);
        await using var _h = host;

        await ProcessAsync(host, AgentEmail(AgentAddress(id)));

        Assert.Equal(TicketStatus.Resolved, await StatusAsync(host, id));
    }

    [Fact]
    public async Task TheWebhookPostsTheReplyAndReportsARejectionReason()
    {
        var (host, _, id) = await StartAsync(o => o.Email.AgentReplies.RequireAuthentication = false);
        await using var _h = host;

        async Task<JsonElement> PostAsync(string from)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/support/webhook/email/inbound?adapter=postmark")
            {
                // Postmark's field names as they are (JsonContent would camel-case them).
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    FromFull = new { Email = from, Name = "Dana" },
                    ToFull = new[] { new { Email = AgentAddress(id) } },
                    Subject = "RE: Printer on fire",
                    TextBody = "Shipping Monday.",
                    MessageID = Guid.NewGuid().ToString("N"),
                }), System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("X-Escalated-Inbound-Secret", Secret);
            var response = await host.Client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == System.Net.HttpStatusCode.Accepted, text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        var posted = await PostAsync("dana@example.com");
        Assert.Equal("replied", posted.GetProperty("status").GetString());
        Assert.Equal(id, posted.GetProperty("ticketId").GetInt32());

        var rejected = await PostAsync("attacker@evil.test");
        Assert.Equal("rejected", rejected.GetProperty("outcome").GetString());
        Assert.Equal("sender_mismatch", rejected.GetProperty("reason").GetString());
    }
}
