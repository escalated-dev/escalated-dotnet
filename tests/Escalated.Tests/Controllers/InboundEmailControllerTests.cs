using System.Text;
using System.Text.Json;
using Escalated.Configuration;
using Escalated.Controllers;
using Escalated.Models;
using Escalated.Services;
using Escalated.Services.Email.Inbound;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Escalated.Tests.Controllers;

/// <summary>
/// HTTP-level tests for <see cref="InboundEmailController"/>.
/// Exercises signature verification, adapter dispatch, and the
/// full response shape produced by
/// <see cref="InboundEmailService.ProcessAsync"/>.
/// </summary>
public class InboundEmailControllerTests
{
    private const string Secret = "test-inbound-secret";

    private static (InboundEmailController controller, Data.EscalatedDbContext db)
        CreateController(Data.EscalatedDbContext? context = null)
    {
        var db = context ?? TestHelpers.CreateInMemoryDb();
        var options = Options.Create(new EscalatedOptions
        {
            Email = new EmailOptions
            {
                Domain = "support.example.com",
                InboundSecret = Secret,
            },
        });
        var events = TestHelpers.MockEventDispatcher();
        var tickets = new TicketService(db, events.Object, options);
        var router = new InboundEmailRouter(db, options.Value);
        var service = new InboundEmailService(
            db, tickets, router,
            NullLogger<InboundEmailService>.Instance);

        var parsers = new IInboundEmailParser[]
        {
            new PostmarkInboundParser(),
            new MailgunInboundParser(),
        };

        var controller = new InboundEmailController(db, options, service, parsers)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext(),
            },
        };
        return (controller, db);
    }

    private static void SetBody(InboundEmailController controller, string json)
    {
        var ctx = controller.ControllerContext.HttpContext;
        var bytes = Encoding.UTF8.GetBytes(json);
        ctx.Request.Body = new MemoryStream(bytes);
        ctx.Request.ContentLength = bytes.Length;
        ctx.Request.ContentType = "application/json";
        ctx.Features.Set<IHttpBodyControlFeature>(new TestBodyControl());
    }

    private static void SetSecret(InboundEmailController controller, string? value)
    {
        if (value is null) return;
        controller.ControllerContext.HttpContext.Request.Headers["X-Escalated-Inbound-Secret"] = value;
    }

    [Fact]
    public async Task Inbound_NewTicket_ReturnsCreatedOutcome()
    {
        var (controller, db) = CreateController();
        SetSecret(controller, Secret);
        SetBody(controller, """
            {
                "From": "alice@example.com",
                "FromName": "Alice",
                "To": "support@example.com",
                "Subject": "Help with invoice",
                "TextBody": "The PDF is unreadable."
            }
            """);

        var result = await controller.Inbound("postmark", CancellationToken.None);

        var accepted = Assert.IsType<AcceptedResult>(result);
        var json = JsonSerializer.Serialize(accepted.Value);
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("creatednew", doc.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("created", doc.RootElement.GetProperty("status").GetString());
        Assert.True(doc.RootElement.GetProperty("ticketId").GetInt32() > 0);
        Assert.Equal(1, await db.Tickets.CountAsync());
    }

    [Fact]
    public async Task Inbound_RedeliveredMessageId_IsAcceptedAgainNot500()
    {
        // Providers retry a delivery they think failed, with the same Message-ID.
        // The audit row for each delivery must save, whatever happened to the first.
        var (controller, db) = CreateController();
        const string payload = """
            {
                "From": "alice@example.com",
                "To": "support@example.com",
                "Subject": "Retried",
                "TextBody": "Same message twice.",
                "MessageID": "<retry-1@example.com>"
            }
            """;

        for (var delivery = 0; delivery < 2; delivery++)
        {
            controller.ControllerContext.HttpContext = new DefaultHttpContext();
            SetSecret(controller, Secret);
            SetBody(controller, payload);
            Assert.IsType<AcceptedResult>(await controller.Inbound("postmark", CancellationToken.None));
        }

        Assert.Equal(2, await db.InboundEmails.CountAsync());
        Assert.Equal(1, await db.Tickets.CountAsync());
        Assert.Single(await db.InboundEmails.Where(row => row.DeliveryKey != null).ToListAsync());
        var created = await db.Tickets.SingleAsync();
        Assert.All(await db.InboundEmails.ToListAsync(), row => Assert.Equal(created.Id, row.TicketId));
        // No unique key on the Message-ID: on a real database a redelivery must not hit a
        // constraint violation (a 500 the provider would keep retrying).
        var messageIdIndexes = db.Model.FindEntityType(typeof(InboundEmail))!.GetIndexes()
            .Where(i => i.Properties.Any(p => p.Name == nameof(InboundEmail.MessageId)));
        Assert.All(messageIdIndexes, index => Assert.False(index.IsUnique));
    }

    [Fact]
    public async Task Inbound_RedeliveryAfterThePurgeStoresNoText()
    {
        var (controller, db) = CreateController();
        async Task DeliverAsync()
        {
            db.ChangeTracker.Clear();
            controller.ControllerContext.HttpContext = new DefaultHttpContext();
            SetSecret(controller, Secret);
            SetBody(controller, """
                { "From": "alice@example.com", "FromName": "Alice", "To": "support@example.com", "Subject": "Private",
                  "TextBody": "Private text.", "MessageID": "<purged-1@example.com>" }
                """);
            Assert.IsType<AcceptedResult>(await controller.Inbound("postmark", CancellationToken.None));
        }

        await DeliverAsync();
        await db.Tickets.ExecuteUpdateAsync(set => set.SetProperty(t => t.DeletedAt, DateTime.UtcNow.AddDays(-31)));
        await new DataRetentionService(db, new SettingsService(db)).PurgeExpiredAsync();
        await DeliverAsync();

        Assert.Equal(0, await db.Tickets.IgnoreQueryFilters().CountAsync());
        var rows = await db.InboundEmails.AsNoTracking().ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal((string.Empty, null, null, null, null, null),
            (row.FromEmail, row.FromName, row.ToEmail, row.Subject, row.BodyText, row.BodyHtml)));
    }

    [Fact]
    public async Task Inbound_RetryUsesPersistedReplyAndKeepsNewSendersIndependent()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<Data.EscalatedDbContext>().UseSqlite(connection).Options;
        await using var db = new Data.EscalatedDbContext(options);
        await db.Database.MigrateAsync();
        var ticket = new Ticket { Reference = "ESC-101", Subject = "Printer", GuestEmail = "alice@example.com" };
        db.Tickets.Add(ticket);
        await db.SaveChangesAsync();
        var address = Escalated.Services.Email.MessageIdUtil.BuildReplyTo(ticket.Id, Secret, "support.example.com");

        async Task<JsonElement> Deliver(string sender, string id)
        {
            await using var context = new Data.EscalatedDbContext(options);
            var (controller, _) = CreateController(context);
            SetSecret(controller, Secret);
            SetBody(controller, JsonSerializer.Serialize(new
            {
                From = sender,
                To = address,
                Subject = "Printer",
                TextBody = "Update",
                MessageID = id,
            }));
            var response = Assert.IsType<AcceptedResult>(await controller.Inbound("postmark", CancellationToken.None));
            return JsonSerializer.SerializeToElement(response.Value);
        }

        var first = await Deliver("alice@example.com", "same");
        var retry = await Deliver("alice@example.com", "same");
        Assert.Equal(first.GetProperty("replyId").GetInt32(), retry.GetProperty("replyId").GetInt32());
        Assert.Equal(1, await db.Replies.CountAsync());
        var other = await Deliver("bob@example.com", "same");
        Assert.NotEqual(ticket.Id, other.GetProperty("ticketId").GetInt32());
        await Deliver("alice@example.com", "");
        await Deliver("alice@example.com", " ");
        Assert.Equal(3, await db.Replies.CountAsync());
    }

    [Fact]
    public async Task Inbound_MatchedReply_ReturnsRepliedToExisting()
    {
        var (controller, db) = CreateController();

        // Seed a ticket requested by alice; with an inbound secret set,
        // only the signed Reply-To address routes mail to it.
        var ticket = new Escalated.Models.Ticket
        {
            Reference = "ESC-00055",
            Subject = "Existing",
            Status = Escalated.Enums.TicketStatus.Open,
            Priority = Escalated.Enums.TicketPriority.Medium,
            GuestEmail = "alice@example.com",
        };
        db.Tickets.Add(ticket);
        await db.SaveChangesAsync();
        var ticketId = ticket.Id;
        var replyTo = Escalated.Services.Email.MessageIdUtil.BuildReplyTo(ticketId, Secret, "support.example.com");

        SetSecret(controller, Secret);
        SetBody(controller, $$"""
            {
                "From": "alice@example.com",
                "To": "{{replyTo}}",
                "Subject": "Re: Existing",
                "TextBody": "Here's more detail.",
                "Headers": [
                    { "Name": "In-Reply-To", "Value": "<ticket-{{ticketId}}@support.example.com>" }
                ]
            }
            """);

        var result = await controller.Inbound("postmark", CancellationToken.None);

        var accepted = Assert.IsType<AcceptedResult>(result);
        var json = JsonSerializer.Serialize(accepted.Value);
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("repliedtoexisting", doc.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(ticketId, doc.RootElement.GetProperty("ticketId").GetInt32());
        Assert.True(doc.RootElement.GetProperty("replyId").GetInt32() > 0);
        // Didn't create a second ticket.
        Assert.Equal(1, await db.Tickets.CountAsync());
    }

    [Fact]
    public async Task Inbound_Skipped_ReturnsSkipped()
    {
        var (controller, db) = CreateController();
        SetSecret(controller, Secret);
        SetBody(controller, """
            {
                "From": "no-reply@sns.amazonaws.com",
                "To": "support@example.com",
                "Subject": "SubscriptionConfirmation",
                "TextBody": ""
            }
            """);

        var result = await controller.Inbound("postmark", CancellationToken.None);

        var accepted = Assert.IsType<AcceptedResult>(result);
        var json = JsonSerializer.Serialize(accepted.Value);
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("skipped", doc.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(0, await db.Tickets.CountAsync());
    }

    [Fact]
    public async Task Inbound_MissingSecret_Returns401()
    {
        var (controller, _) = CreateController();
        SetBody(controller, """{"From":"a@b.com","To":"s@c.com","Subject":"x","TextBody":"y"}""");

        var result = await controller.Inbound("postmark", CancellationToken.None);

        Assert.IsType<UnauthorizedObjectResult>(result);
    }

    [Fact]
    public async Task Inbound_BadSecret_Returns401()
    {
        var (controller, _) = CreateController();
        SetSecret(controller, "wrong");
        SetBody(controller, """{"From":"a@b.com","To":"s@c.com","Subject":"x","TextBody":"y"}""");

        var result = await controller.Inbound("postmark", CancellationToken.None);

        Assert.IsType<UnauthorizedObjectResult>(result);
    }

    [Fact]
    public async Task Inbound_UnknownAdapter_Returns400()
    {
        var (controller, _) = CreateController();
        SetSecret(controller, Secret);
        SetBody(controller, """{"From":"a@b.com"}""");

        var result = await controller.Inbound("nonesuch", CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    /// <summary>
    /// DefaultHttpContext doesn't attach an IHttpBodyControlFeature, so
    /// Request.EnableBuffering() (called inside the controller) fails.
    /// This stub is enough for the controller to read the body via a
    /// StreamReader without crashing on buffering setup.
    /// </summary>
    private class TestBodyControl : IHttpBodyControlFeature
    {
        public bool AllowSynchronousIO { get; set; } = true;
    }
}

