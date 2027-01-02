using System.Text;
using System.Text.Json;
using Escalated.Configuration;
using Escalated.Controllers.Newsletter;
using Escalated.Data;
using Escalated.Models;
using Escalated.Services.Newsletter;
using Escalated.Tests.Services.Newsletter;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace Escalated.Tests.Controllers;

public class NewsletterControllerTests
{
    [Fact]
    public async Task Open_ReturnsGif_AndRecordsOpen()
    {
        var db = TestHelpers.CreateInMemoryDb();
        var token = await SeedDeliveryAsync(db);
        var tracker = CreateTracker(db);
        var controller = CreatePublicController(db, tracker);

        var result = await controller.Open(token + ".gif", CancellationToken.None);

        var file = Assert.IsType<FileContentResult>(result);
        Assert.Equal("image/gif", file.ContentType);
        Assert.NotEmpty(file.FileContents);

        var delivery = await db.NewsletterDeliveries.SingleAsync(d => d.TrackingToken == token);
        Assert.NotNull(delivery.OpenedAt);
    }

    [Fact]
    public async Task Click_Redirects_AndRecordsClick()
    {
        var db = TestHelpers.CreateInMemoryDb();
        var token = await SeedDeliveryAsync(db);
        await db.Newsletters.ExecuteUpdateAsync(s => s.SetProperty(n => n.BodyMarkdown, "[a page](https://example.com/page)"));
        db.ChangeTracker.Clear();
        var tracker = CreateTracker(db);
        var controller = CreatePublicController(db, tracker);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes("https://example.com/page"))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

        var result = await controller.Click(token, encoded, CancellationToken.None);

        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal("https://example.com/page", redirect.Url);

        var delivery = await db.NewsletterDeliveries.SingleAsync(d => d.TrackingToken == token);
        Assert.Equal(1, delivery.ClicksCount);
    }

    [Fact]
    public async Task Click_InvalidUrl_RedirectsHome()
    {
        var db = TestHelpers.CreateInMemoryDb();
        var token = await SeedDeliveryAsync(db);
        var controller = CreatePublicController(db, CreateTracker(db));
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes("javascript:alert(1)"))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

        var result = await controller.Click(token, encoded, CancellationToken.None);

        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal("/", redirect.Url);
    }

    [Fact]
    public async Task UnsubscribeStore_OverTheLimitSaysWhenToTryAgain()
    {
        var db = TestHelpers.CreateInMemoryDb();
        var controller = CreatePublicController(db, CreateTracker(db));
        controller.ControllerContext.HttpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.77");
        for (var i = 0; i < 60; i++)
            Assert.IsType<ContentResult>(await controller.UnsubscribeStore("unknown", CancellationToken.None));

        var refused = Assert.IsType<ObjectResult>(await controller.UnsubscribeStore("unknown", CancellationToken.None));

        Assert.Equal(429, refused.StatusCode);
        Assert.InRange(int.Parse(controller.Response.Headers.RetryAfter.ToString()), 1, 60);
    }

    [Fact]
    public async Task UnsubscribeStore_SetsMarketingOptOut()
    {
        var db = TestHelpers.CreateInMemoryDb();
        var token = await SeedDeliveryAsync(db);
        var controller = CreatePublicController(db, CreateTracker(db));

        var result = await controller.UnsubscribeStore(token, CancellationToken.None);

        Assert.IsType<ContentResult>(result);
        var contact = await db.Contacts.SingleAsync();
        Assert.NotNull(contact.MarketingOptOutAt);
    }

    [Fact]
    public async Task SendgridWebhook_MapsSpamReportToComplaint()
    {
        var db = TestHelpers.CreateInMemoryDb();
        await NewsletterTestHelpers.SeedNewsletterGraphAsync(db);
        var delivery = await db.NewsletterDeliveries
            .Include(d => d.Newsletter)
            .SingleAsync();
        delivery.TrackingToken = "abc123def456";
        await db.SaveChangesAsync();
        var controller = CreateWebhookController(db);
        var payload =
            $$"""[{"event":"spamreport","smtp-id":"<n-{{delivery.NewsletterId}}-{{delivery.TrackingToken}}@example.com>"}]""";
        var body = JsonDocument.Parse(payload).RootElement;

        var result = await controller.Sendgrid(body, CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        await db.Entry(delivery).ReloadAsync();
        Assert.Equal("complained", delivery.Status);
    }

    [Fact]
    public async Task ListStore_AndShow_RoundTrip()
    {
        var db = TestHelpers.CreateInMemoryDb();
        await SeedAdminAsync(db);
        var controller = CreateListController(db);
        var body = JsonDocument.Parse("""{"name":"VIP","kind":"static"}""").RootElement;

        await controller.Store(body, CancellationToken.None);
        var listId = await db.NewsletterLists.Select(l => l.Id).SingleAsync();

        var show = await controller.Show(listId, CancellationToken.None);
        var inertia = Assert.IsType<Escalated.Ui.InertiaResult>(show);
        Assert.Equal("Escalated/Admin/Newsletters/Lists/Show", inertia.Component);
    }

    [Fact]
    public async Task TemplateStore_RoundTripsIndex()
    {
        var db = TestHelpers.CreateInMemoryDb();
        await SeedAdminAsync(db);
        var controller = CreateTemplateController(db);
        var body = JsonDocument.Parse("""{"name":"Welcome","theme":"default","body_markdown":"Hello"}""").RootElement;

        await controller.Store(body, CancellationToken.None);

        var index = await controller.Index(CancellationToken.None);
        Assert.IsType<Escalated.Ui.InertiaResult>(index);
        Assert.Equal(1, await db.NewsletterTemplates.CountAsync());
    }

    [Fact]
    public async Task NewsletterEnabledFilter_ReturnsNotFoundWhenDisabled()
    {
        var filter = new NewsletterEnabledFilter(Options.Create(new EscalatedOptions { EnableNewsletters = false }));
        var context = new ActionContext
        {
            HttpContext = new DefaultHttpContext(),
            RouteData = new RouteData(),
            ActionDescriptor = new ActionDescriptor(),
        };
        var executing = new ActionExecutingContext(
            context,
            new List<IFilterMetadata>(),
            new Dictionary<string, object?>(),
            controller: null!);

        await filter.OnActionExecutionAsync(executing, () => throw new InvalidOperationException("should not run"));

        Assert.IsType<NotFoundResult>(executing.Result);
    }

    [Fact]
    public async Task Click_GoesOnlyWhereTheMailedLinkWent()
    {
        var db = TestHelpers.CreateInMemoryDb();
        var token = await SeedDeliveryAsync(db);
        await db.Newsletters.ExecuteUpdateAsync(s => s.SetProperty(n => n.BodyMarkdown, "[a page](https://example.com/page?a=1&b=2)"));
        db.ChangeTracker.Clear();
        var delivery = await db.NewsletterDeliveries.Include(d => d.Newsletter).Include(d => d.Contact).SingleAsync();
        var renderer = TrackingRenderer();
        var html = renderer.Render(delivery, delivery.Newsletter!, delivery.Contact!);
        var link = System.Text.RegularExpressions.Regex.Match(html, "/escalated/n/c/[^?]+\\?u=([^&\"]+)&amp;s=([^\"]+)\"");
        Assert.True(link.Success, html);
        var controller = CreatePublicController(db, CreateTracker(db), renderer);
        string Encode(string url) => Convert.ToBase64String(Encoding.UTF8.GetBytes(url)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

        // The signed link works after the newsletter's text changed.
        await db.Newsletters.ExecuteUpdateAsync(s => s.SetProperty(n => n.BodyMarkdown, "Hi"));
        db.ChangeTracker.Clear();
        Assert.IsType<RedirectResult>(await controller.Click(token, link.Groups[1].Value, CancellationToken.None, link.Groups[2].Value));

        // Another address, unsigned or with that link's signature, does not.
        foreach (var signature in new[] { null, link.Groups[2].Value, "forged" })
        {
            var page = Assert.IsType<ContentResult>(await controller.Click(token, Encode("https://elsewhere.example/"), CancellationToken.None, signature));
            Assert.Equal(404, page.StatusCode);
        }

        Assert.Equal(1, await db.NewsletterDeliveries.Select(d => d.ClicksCount).SingleAsync());
        Assert.DoesNotContain("/escalated/n/c/", renderer.RenderForBrowser(delivery, delivery.Newsletter!, delivery.Contact!));
    }

    [Theory]
    [InlineData("postmark", """{"RecordType":"SpamComplaint","MessageID":"883953f4-6105-42a2-a16a-77a8eac79483","Email":"recipient@example.com","Metadata":{"escalated_message_id":"ID"}}""")]
    [InlineData("ses", """{"notificationType":"Complaint","mail":{"messageId":"0100018c-ses-000000","destination":["recipient@example.com"],"commonHeaders":{"messageId":"<ID@example.com>"}}}""")]
    [InlineData("ses", """{"notificationType":"Complaint","mail":{"messageId":"0100018c-ses-000000","headers":[{"name":"From","value":"news@example.com"},{"name":"Message-ID","value":"<ID@example.com>"}]}}""")]
    public async Task Webhooks_FindTheDeliveryThoughTheProviderAssignsItsOwnId(string provider, string payload)
    {
        var db = TestHelpers.CreateInMemoryDb();
        await NewsletterTestHelpers.SeedNewsletterGraphAsync(db, deliveryStatus: "sent");
        await db.NewsletterDeliveries.ExecuteUpdateAsync(s => s.SetProperty(d => d.TrackingToken, "abc123"));
        db.ChangeTracker.Clear();
        var newsletter = await db.NewsletterDeliveries.Select(d => d.NewsletterId).SingleAsync();
        var body = JsonDocument.Parse(payload.Replace("ID@", $"n-{newsletter}-abc123@").Replace("\"ID\"", $"\"n-{newsletter}-abc123\"")).RootElement;
        var controller = CreateWebhookController(db);

        _ = provider == "ses" ? await controller.Ses(body, CancellationToken.None) : await controller.Postmark(body, CancellationToken.None);

        Assert.Equal("complained", await db.NewsletterDeliveries.Select(d => d.Status).SingleAsync());
    }

    [Fact]
    public async Task Webhooks_DoNotActOnAnEmailAddressAlone()
    {
        var db = TestHelpers.CreateInMemoryDb();
        await NewsletterTestHelpers.SeedNewsletterGraphAsync(db, deliveryStatus: "sent");
        db.ChangeTracker.Clear();
        var controller = CreateWebhookController(db);
        JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

        await controller.Sendgrid(Json("""[{"event":"spamreport","email":"recipient@example.com"},{"event":"bounce","email":"recipient@example.com"}]"""), CancellationToken.None);
        await controller.Postmark(Json("""{"RecordType":"SpamComplaint","Email":"recipient@example.com"}"""), CancellationToken.None);

        Assert.Equal("sent", await db.NewsletterDeliveries.Select(d => d.Status).SingleAsync());
        Assert.Null((await db.Contacts.SingleAsync()).MarketingOptOutAt);
    }

    private static NewsletterRenderer TrackingRenderer() => new(new NewsletterRendererOptions
    {
        BaseUrl = "http://localhost",
        ThemesDir = NewsletterTestHelpers.ThemesDir(),
        TrackingEnabled = true,
        MarkdownToHtml = LinkMarkdown,
        LinkProtector = new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider().CreateProtector("test"),
    });

    /// <summary>The one bit of Markdown these tests need, as a host's converter would write it.</summary>
    private static string LinkMarkdown(string markdown) => System.Text.RegularExpressions.Regex.Replace(markdown, @"\[(.+?)\]\((.+?)\)",
        m => $"<a href=\"{m.Groups[2].Value.Replace("&", "&amp;")}\">{m.Groups[1].Value}</a>");

    private static NewsletterTracker CreateTracker(EscalatedDbContext db) =>
        new(db, new BounceSuppressionStore(db), new FakeNewsletterClock(DateTime.UtcNow));

    private static NewsletterPublicController CreatePublicController(EscalatedDbContext db, NewsletterTracker tracker,
        NewsletterRenderer? renderer = null) =>
        new(tracker, renderer ?? TrackingRenderer(), db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    private static NewsletterEspWebhookController CreateWebhookController(EscalatedDbContext db) =>
        new(CreateTracker(db), db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    private static AdminNewsletterListController CreateListController(EscalatedDbContext db) =>
        new(db, new NewsletterPermissionService(db), new ContactSegmentResolver(db))
        {
            ControllerContext = CreateAdminContext(),
        };

    private static AdminNewsletterTemplateController CreateTemplateController(EscalatedDbContext db) =>
        new(db, new NewsletterPermissionService(db), NewsletterTestHelpers.NewsletterOptions())
        {
            ControllerContext = CreateAdminContext(),
        };

    private static ControllerContext CreateAdminContext() => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new System.Security.Claims.ClaimsPrincipal(
                new System.Security.Claims.ClaimsIdentity([new("sub", "admin-user")], "test")),
        },
    };

    private static async Task<string> SeedDeliveryAsync(EscalatedDbContext db)
    {
        await NewsletterTestHelpers.SeedNewsletterGraphAsync(db);
        return await db.NewsletterDeliveries.Select(d => d.TrackingToken).SingleAsync();
    }

    private static async Task SeedAdminAsync(EscalatedDbContext db)
    {
        var role = new Role { Name = "Admin", Slug = "admin" };
        db.Roles.Add(role);
        var permission = new Permission { Slug = "newsletters.manage", Name = "Manage" };
        db.Permissions.Add(permission);
        await db.SaveChangesAsync();
        db.RoleUsers.Add(new RoleUser { RoleId = role.Id, UserId = "admin-user" });
        db.RolePermissions.Add(new RolePermission { RoleId = role.Id, PermissionId = permission.Id });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Click_OnAnOldLinkWhoseThemeIsGoneShowsTheUnavailablePage()
    {
        var db = TestHelpers.CreateInMemoryDb();
        var token = await SeedDeliveryAsync(db);
        var renderer = new NewsletterRenderer(new NewsletterRendererOptions
        {
            BaseUrl = "http://localhost",
            ThemesDir = Path.Combine(Path.GetTempPath(), "gone-" + Guid.NewGuid().ToString("N")),
        });
        var url = Convert.ToBase64String(Encoding.UTF8.GetBytes("https://example.com/")).Replace('+', '-').Replace('/', '_').TrimEnd('=');

        var page = Assert.IsType<ContentResult>(await CreatePublicController(db, CreateTracker(db), renderer).Click(token, url, CancellationToken.None, null));

        Assert.Equal(404, page.StatusCode);
    }
}
