using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Escalated.Authorization;
using Escalated.Controllers.Ui;
using Escalated.Data;
using Escalated.Middleware;
using Escalated.Models;
using Escalated.Services;
using Escalated.Tests.Hosting;
using Escalated.Ui;
using Escalated.Hubs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;
using static Escalated.Tests.Hosting.InertiaTestSupport;

namespace Escalated.Tests.Access;

/// <summary>
/// Two-factor authentication (ADR 2026-10-29-configurable-access-features, port test checklist),
/// through the real pipeline: switched on, and off (the default).
/// </summary>
public class TwoFactorTests
{
    /// <summary>A browser: one user, its cookies kept between requests.</summary>
    private sealed class Browser
    {
        private readonly HttpClient _client;
        private readonly Dictionary<string, string> _cookies = new();

        public Browser(HttpClient client) => _client = client;

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            if (_cookies.Count > 0)
            {
                request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(c => c.Key + "=" + c.Value)));
            }

            var response = await _client.SendAsync(request);
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var value in values)
                {
                    var pair = value.Split(';')[0];
                    var name = pair[..pair.IndexOf('=')];
                    var content = pair[(pair.IndexOf('=') + 1)..];
                    if (content.Length == 0 || value.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase))
                    {
                        _cookies.Remove(name);
                    }
                    else
                    {
                        _cookies[name] = content;
                    }
                }
            }

            return response;
        }

        public Task<HttpResponseMessage> GetAsync(string url) => SendAsync(Visit(HttpMethod.Get, url));

        public Task<HttpResponseMessage> PostAsync(string url, object body) => SendAsync(Visit(HttpMethod.Post, url, body));

        public async Task<JsonElement> PageAsync(string url)
        {
            var response = await GetAsync(url);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {url}: {(int)response.StatusCode} {text}");
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        public void Forget(string name) => _cookies.Remove(name);
    }

    private static async Task<EscalatedTestHost> StartAsync(bool on, bool tokens = false) =>
        await EscalatedTestHost.StartAsync(
            options =>
            {
                options.Ui.Enabled = true;
                options.Access.TwoFactor = on;
            },
            null,
            tokens ? app => app.UseWhen(c => c.Request.Headers.Authorization.Count > 0, b => b.UseMiddleware<ApiTokenAuthMiddleware>()) : null);

    private static async Task<Browser> StaffAsync(EscalatedTestHost host, string userId, bool admin)
    {
        await host.GrantRoleAsync(userId, admin ? "escalated-admin" : "escalated-agent");
        return new Browser(host.ClientFor(userId));
    }

    /// <summary>A confirmed enrolment; returns its base32 secret.</summary>
    private static async Task<string> EnrolAsync(EscalatedTestHost host, string userId)
    {
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<TwoFactorService>();
        var setup = await service.SetupAsync(userId, userId);
        var secret = Regex.Match(setup.QrUri, "secret=([A-Z2-7]+)").Groups[1].Value;
        Assert.NotNull(await service.ConfirmAsync(userId, TwoFactorService.CodeAt(secret, DateTime.UtcNow)));
        return secret;
    }

    /// <summary>A code for the next time step: inside the window, and never used yet.</summary>
    private static string NextCode(string secret) => TwoFactorService.CodeAt(secret, DateTime.UtcNow.AddSeconds(30));

    /// <summary>A six-digit code that is not valid at any step near now.</summary>
    private static string WrongCode(string secret)
    {
        var now = DateTime.UtcNow;
        var valid = Enumerable.Range(-4, 9).Select(step => TwoFactorService.CodeAt(secret, now.AddSeconds(30 * step))).ToHashSet();
        return Enumerable.Range(0, 10).Select(i => i.ToString("D6")).First(code => !valid.Contains(code));
    }

    private static async Task<JsonElement> ErrorsAsync(Browser browser) =>
        (await browser.PageAsync("/support/two-factor/challenge")).GetProperty("props").GetProperty("errors");

    [Fact]
    public async Task On_AnEnrolledUserIsSentToTheChallengeFromAdminAndAgentPages()
    {
        await using var host = await StartAsync(on: true);
        var agent = await StaffAsync(host, "1", admin: false);
        var admin = await StaffAsync(host, "2", admin: true);
        await EnrolAsync(host, "1");
        await EnrolAsync(host, "2");

        var fromAgent = await agent.GetAsync("/support/agent");
        Assert.Equal(HttpStatusCode.Found, fromAgent.StatusCode);
        Assert.Equal("/support/two-factor/challenge", fromAgent.Headers.Location!.ToString());
        var fromAdmin = await admin.GetAsync("/support/admin/settings");
        Assert.Equal(HttpStatusCode.Found, fromAdmin.StatusCode);
        Assert.Equal("/support/two-factor/challenge", fromAdmin.Headers.Location!.ToString());

        // A JSON client is told, not redirected.
        var json = new HttpRequestMessage(HttpMethod.Get, "/support/agent/tickets");
        json.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var answer = await agent.SendAsync(json);
        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.True(JsonDocument.Parse(await answer.Content.ReadAsStringAsync()).RootElement.GetProperty("two_factor_required").GetBoolean());

        var challenge = await agent.PageAsync("/support/two-factor/challenge");
        Assert.Equal("Escalated/Auth/TwoFactorChallenge", challenge.GetProperty("component").GetString());
        Assert.Equal("http://localhost/support/two-factor/challenge", challenge.GetProperty("props").GetProperty("action").GetString());
        Assert.Equal(string.Empty, challenge.GetProperty("props").GetProperty("error").GetString());
    }

    [Fact]
    public async Task On_AValidCodeReturnsToTheIntendedPageAndWorksOnce()
    {
        await using var host = await StartAsync(on: true);
        var agent = await StaffAsync(host, "1", admin: false);
        var secret = await EnrolAsync(host, "1");
        Assert.Equal(HttpStatusCode.Found, (await agent.GetAsync("/support/agent/tickets?status=open")).StatusCode);

        Assert.Equal(HttpStatusCode.SeeOther, (await agent.PostAsync("/support/two-factor/challenge", new { code = WrongCode(secret) })).StatusCode);
        Assert.Equal("That code is not valid.", (await ErrorsAsync(agent)).GetProperty("code").GetString());

        var code = NextCode(secret);
        var passed = await agent.PostAsync("/support/two-factor/challenge", new { code });
        Assert.Equal(HttpStatusCode.SeeOther, passed.StatusCode);
        Assert.Equal("/support/agent/tickets?status=open", passed.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/support/agent")).StatusCode);

        // The same code (the same time step) in another browser is refused.
        var other = new Browser(host.ClientFor("1"));
        await other.PostAsync("/support/two-factor/challenge", new { code });
        Assert.Equal(HttpStatusCode.Found, (await other.GetAsync("/support/agent")).StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task On_StaffDownloadAttachmentsOnlyOnceTwoFactorIsPassed(bool inertia)
    {
        await using var host = await StartAsync(on: true);
        var agent = await StaffAsync(host, "1", admin: false);
        var secret = await EnrolAsync(host, "1");
        var (others, own) = await host.QueryAsync(async db =>
        {
            async Task<string> SeedAsync(string requester)
            {
                var ticket = new Ticket { Reference = "ESC-" + requester, Subject = "Subject", RequesterId = requester };
                db.Tickets.Add(ticket);
                await db.SaveChangesAsync();
                var attachment = new Attachment
                {
                    AttachableType = "ticket",
                    AttachableId = ticket.Id,
                    Filename = "a.pdf",
                    Disk = "s3",
                    Path = "https://cdn.example.com/a.pdf",
                };
                db.Attachments.Add(attachment);
                await db.SaveChangesAsync();
                return $"/support/attachments/{attachment.Id}/download";
            }

            return (await SeedAsync("customer"), await SeedAsync("1"));
        });

        var sent = await agent.GetAsync(others);
        Assert.Equal(HttpStatusCode.Found, sent.StatusCode);
        Assert.Equal("/support/two-factor/challenge", sent.Headers.Location!.ToString());
        var json = new HttpRequestMessage(HttpMethod.Get, others);
        json.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.SendAsync(json)).StatusCode);

        // A ticket the user requested stays open to them, as to any customer.
        Assert.Equal("https://cdn.example.com/a.pdf", (await agent.GetAsync(own)).Headers.Location!.ToString());

        var verify = Visit(HttpMethod.Post, "/support/two-factor/challenge", new { code = NextCode(secret) });
        if (!inertia) verify.Headers.Remove("X-Inertia");
        var passed = await agent.SendAsync(verify);
        if (inertia)
        {
            // A file is no page: the browser itself goes there, not the script that posted the code.
            Assert.Equal(HttpStatusCode.Conflict, passed.StatusCode);
            Assert.Equal(others, passed.Headers.GetValues("X-Inertia-Location").Single());
            Assert.Null(passed.Headers.Location);
        }
        else
        {
            Assert.Equal(HttpStatusCode.SeeOther, passed.StatusCode);
            Assert.Equal(others, passed.Headers.Location!.ToString());
        }

        Assert.Equal("https://cdn.example.com/a.pdf", (await agent.GetAsync(others)).Headers.Location!.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task On_ADownloadLeadsToTheTwoFactorPagesUnderAnotherRoutePrefix(bool enrolled)
    {
        await using var host = await EscalatedTestHost.StartAsync(options =>
        {
            options.Ui.Enabled = true;
            options.Access.TwoFactor = true;
            options.RoutePrefix = "helpdesk";
        });
        var agent = await StaffAsync(host, "1", admin: false);
        var secret = enrolled ? await EnrolAsync(host, "1") : null;
        var download = await host.QueryAsync(async db =>
        {
            db.Settings.Add(new EscalatedSettings { Key = "two_factor_required", Value = "1" });
            var ticket = new Ticket { Reference = "ESC-1", Subject = "Subject", RequesterId = "customer" };
            db.Tickets.Add(ticket);
            await db.SaveChangesAsync();
            var attachment = new Attachment { AttachableType = "ticket", AttachableId = ticket.Id, Filename = "a.pdf", Disk = "s3", Path = "https://cdn.example.com/a.pdf" };
            db.Attachments.Add(attachment);
            await db.SaveChangesAsync();
            return $"/support/attachments/{attachment.Id}/download";
        });

        var page = (await agent.GetAsync(download)).Headers.Location!.ToString();
        var shown = await agent.PageAsync(page);
        Assert.Equal(enrolled ? "Escalated/Auth/TwoFactorChallenge" : "Escalated/Admin/Settings/TwoFactor", shown.GetProperty("component").GetString());
        // The addresses that the page itself is given for its forms.
        var html = await (await agent.SendAsync(new HttpRequestMessage(HttpMethod.Get, page) { Headers = { { "Accept", "text/html" } } })).Content.ReadAsStringAsync();
        string Route(string name) => Regex.Match(html, "\"" + Regex.Escape(name) + "\":\"([^\"]+)\"").Groups[1].Value;
        if (secret is null)
        {
            Assert.Equal(page, Route("escalated.admin.two-factor.index"));
            Assert.Equal(HttpStatusCode.SeeOther, (await agent.PostAsync(Route("escalated.admin.two-factor.setup"), new { })).StatusCode);
            var refused = await agent.PostAsync(Route("escalated.admin.two-factor.confirm"), new { code = "123" });
            Assert.Equal(page, refused.Headers.Location!.ToString());
            Assert.Equal(HttpStatusCode.SeeOther, (await agent.PostAsync(Route("escalated.admin.two-factor.disable"), new { })).StatusCode);
            return;
        }

        Assert.Equal(page, Route("escalated.two-factor.challenge"));
        Assert.Equal(page, Route("escalated.two-factor.verify"));

        var action = new Uri(shown.GetProperty("props").GetProperty("action").GetString()!).AbsolutePath;
        Assert.Equal(page, (await agent.PostAsync(action, new { code = WrongCode(secret) })).Headers.Location!.ToString());
        var passed = await agent.PostAsync(action, new { code = NextCode(secret) });
        Assert.Equal(download, passed.Headers.GetValues("X-Inertia-Location").Single());
    }

    /// <summary>A host that moves the two-factor pages.</summary>
    private sealed class MovedTwoFactorPages : IControllerModelConvention
    {
        public void Apply(ControllerModel controller)
        {
            if (controller.ControllerType != typeof(TwoFactorPageController)) return;
            foreach (var route in controller.Actions.SelectMany(action => action.Selectors).Select(selector => selector.AttributeRouteModel!))
            {
                route.Template = route.Template!.Replace("support/", "helpdesk/");
            }
        }
    }

    [Fact]
    public async Task On_TheSetupFormsHaveTheAddressesOfTheRegisteredEndpoints()
    {
        await using var host = await EscalatedTestHost.StartAsync(
            options =>
            {
                options.Ui.Enabled = true;
                options.Access.TwoFactor = true;
            },
            services =>
            {
                services.Configure<MvcOptions>(mvc => mvc.Conventions.Add(new MovedTwoFactorPages()));
                services.Configure<UiRouteOptions>(routes => routes.Routes["escalated.admin.two-factor.disable"] = "account/two-factor/off");
            });
        var agent = await StaffAsync(host, "1", admin: false);
        const string page = "/helpdesk/admin/settings/two-factor";

        var html = await (await agent.SendAsync(new HttpRequestMessage(HttpMethod.Get, page) { Headers = { { "Accept", "text/html" } } })).Content.ReadAsStringAsync();

        string Route(string name) => Regex.Match(html, "\"" + Regex.Escape(name) + "\":\"([^\"]+)\"").Groups[1].Value;
        Assert.Equal(page, Route("escalated.admin.two-factor.index"));
        Assert.Equal(page + "/confirm", Route("escalated.admin.two-factor.confirm"));
        Assert.Equal("/helpdesk/two-factor/challenge", Route("escalated.two-factor.challenge"));
        Assert.Equal("/helpdesk/two-factor/challenge", Route("escalated.two-factor.verify"));
        Assert.Equal(HttpStatusCode.SeeOther, (await agent.PostAsync(Route("escalated.admin.two-factor.setup"), new { })).StatusCode);
        // A name the host sets itself keeps the host's path.
        Assert.Equal("/account/two-factor/off", Route("escalated.admin.two-factor.disable"));
    }

    [Fact]
    public async Task On_ARecoveryCodePassesOnce()
    {
        await using var host = await StartAsync(on: true);
        await StaffAsync(host, "1", admin: false);
        string recovery;
        using (var scope = host.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<TwoFactorService>();
            var setup = await service.SetupAsync("1", "1");
            var secret = Regex.Match(setup.QrUri, "secret=([A-Z2-7]+)").Groups[1].Value;
            await service.ConfirmAsync("1", TwoFactorService.CodeAt(secret, DateTime.UtcNow));
            recovery = setup.RecoveryCodes[0];
        }

        var first = new Browser(host.ClientFor("1"));
        await first.PostAsync("/support/two-factor/challenge", new { recovery_code = recovery });
        Assert.Equal(HttpStatusCode.OK, (await first.GetAsync("/support/agent")).StatusCode);

        var second = new Browser(host.ClientFor("1"));
        await second.PostAsync("/support/two-factor/challenge", new { recovery_code = recovery });
        Assert.Equal("That recovery code is not valid.", (await ErrorsAsync(second)).GetProperty("recovery_code").GetString());
        Assert.Equal(HttpStatusCode.Found, (await second.GetAsync("/support/agent")).StatusCode);
    }

    [Fact]
    public async Task On_TheVerifyRouteIsThrottled()
    {
        await using var host = await StartAsync(on: true);
        var agent = await StaffAsync(host, "1", admin: false);
        var secret = await EnrolAsync(host, "1");
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.SeeOther, (await agent.PostAsync("/support/two-factor/challenge", new { code = WrongCode(secret) })).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await agent.PostAsync("/support/two-factor/challenge", new { code = WrongCode(secret) })).StatusCode);
    }

    [Fact]
    public async Task On_ANewLoginIsChallengedAgain()
    {
        await using var host = await StartAsync(on: true);
        var agent = await StaffAsync(host, "1", admin: false);
        var secret = await EnrolAsync(host, "1");
        await agent.PostAsync("/support/two-factor/challenge", new { code = NextCode(secret) });
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/support/agent")).StatusCode);

        // A new browser session (a new login) has no mark, and a pass for one user is not another's.
        Assert.Equal(HttpStatusCode.Found, (await new Browser(host.ClientFor("1")).GetAsync("/support/agent")).StatusCode);
        await StaffAsync(host, "2", admin: false);
        await EnrolAsync(host, "2");
        Assert.Equal(HttpStatusCode.Found, (await new Browser(host.ClientFor("2")).GetAsync("/support/agent")).StatusCode);

        // A host's cookie sign-in (and sign-out) clears the mark.
        var options = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<
            Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>>().Get("probe");
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = host.Services };
        await options.Events.OnSignedIn(new Microsoft.AspNetCore.Authentication.Cookies.CookieSignedInContext(
            http, new Microsoft.AspNetCore.Authentication.AuthenticationScheme("probe", null,
                typeof(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationHandler)),
            new System.Security.Claims.ClaimsPrincipal(), new Microsoft.AspNetCore.Authentication.AuthenticationProperties(), options));
        Assert.Contains(http.Response.Headers.SetCookie, c => c!.StartsWith(TwoFactorSession.CookieName + "=;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task On_AnAgentCanEnrol()
    {
        await using var host = await StartAsync(on: true);
        var agent = await StaffAsync(host, "1", admin: false);
        var index = await agent.PageAsync("/support/admin/settings/two-factor");
        Assert.Equal("Escalated/Admin/Settings/TwoFactor", index.GetProperty("component").GetString());
        Assert.False(index.GetProperty("props").GetProperty("enabled").GetBoolean());
        Assert.False(index.GetProperty("props").GetProperty("pending").GetBoolean());
        Assert.False(index.GetProperty("props").GetProperty("required").GetBoolean());

        Assert.Equal(HttpStatusCode.SeeOther, (await agent.PostAsync("/support/admin/settings/two-factor/setup", new { })).StatusCode);
        var pending = await agent.PageAsync("/support/admin/settings/two-factor");
        var setup = pending.GetProperty("props").GetProperty("flash").GetProperty("two_factor_setup");
        Assert.StartsWith("otpauth://totp/", setup.GetProperty("qr_uri").GetString());
        Assert.Equal(8, setup.GetProperty("recovery_codes").GetArrayLength());
        Assert.True(pending.GetProperty("props").GetProperty("pending").GetBoolean());
        var secret = Regex.Match(setup.GetProperty("qr_uri").GetString()!, "secret=([A-Z2-7]+)").Groups[1].Value;
        var stored = await host.QueryAsync(db => db.TwoFactors.AsNoTracking().SingleAsync(t => t.UserId == "1"));
        Assert.DoesNotContain(secret, stored.Secret);

        Assert.Equal(HttpStatusCode.SeeOther, (await agent.PostAsync("/support/admin/settings/two-factor/confirm",
            new { code = TwoFactorService.CodeAt(secret, DateTime.UtcNow) })).StatusCode);
        var confirmed = await agent.PageAsync("/support/admin/settings/two-factor");
        Assert.True(confirmed.GetProperty("props").GetProperty("enabled").GetBoolean());
        Assert.Equal(8, confirmed.GetProperty("props").GetProperty("flash").GetProperty("two_factor_confirmed").GetProperty("recovery_codes").GetArrayLength());

        Assert.Equal(HttpStatusCode.SeeOther, (await agent.PostAsync(DisablePath, new { code = NextCode(secret) })).StatusCode);
        Assert.False(await host.QueryAsync(db => db.TwoFactors.AnyAsync(t => t.UserId == "1")));
    }

    [Theory]
    [InlineData("123", "The code field must be 6 characters.")]
    [InlineData(null, "Invalid verification code.")]
    public async Task On_AWrongConfirmCodeIsShownOnTheEnrolmentPage(string? code, string message)
    {
        await using var host = await StartAsync(on: true);
        var agent = await StaffAsync(host, "1", admin: false);
        await agent.PostAsync(EnrolmentPath + "/setup", new { });
        var qrUri = (await agent.PageAsync(EnrolmentPath)).GetProperty("props").GetProperty("flash")
            .GetProperty("two_factor_setup").GetProperty("qr_uri").GetString()!;
        code ??= WrongCode(Regex.Match(qrUri, "secret=([A-Z2-7]+)").Groups[1].Value);

        // Without a Referer header, as with a strict referrer policy.
        var refused = await agent.PostAsync(EnrolmentPath + "/confirm", new { code });
        Assert.Equal(EnrolmentPath, refused.Headers.Location!.ToString());
        Assert.Equal(message, (await agent.PageAsync(EnrolmentPath)).GetProperty("props").GetProperty("errors").GetProperty("code").GetString());
    }

    private const string EnrolmentPath = "/support/admin/settings/two-factor";
    private const string DisablePath = EnrolmentPath + "/disable";

    /// <summary>An enrolled agent who passed the challenge with a recovery code, so the next code is unused.</summary>
    private static async Task<(Browser Agent, string Secret, IReadOnlyList<string> Codes)> PassedAsync(EscalatedTestHost host)
    {
        var agent = await StaffAsync(host, "1", admin: false);
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<TwoFactorService>();
        var setup = await service.SetupAsync("1", "1");
        var secret = Regex.Match(setup.QrUri, "secret=([A-Z2-7]+)").Groups[1].Value;
        Assert.NotNull(await service.ConfirmAsync("1", TwoFactorService.CodeAt(secret, DateTime.UtcNow)));
        await agent.PostAsync("/support/two-factor/challenge", new { recovery_code = setup.RecoveryCodes[7] });
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/support/agent")).StatusCode);
        return (agent, secret, setup.RecoveryCodes);
    }

    private static Task<bool> EnrolledAsync(EscalatedTestHost host) =>
        host.QueryAsync(db => db.TwoFactors.AnyAsync(t => t.UserId == "1"));

    private static async Task AssertRefusedAsync(EscalatedTestHost host, Browser agent, object body, string field, string message)
    {
        var response = await agent.PostAsync(DisablePath, body);
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal(EnrolmentPath, response.Headers.Location!.ToString());
        Assert.True(await EnrolledAsync(host));
        var props = (await agent.PageAsync(EnrolmentPath)).GetProperty("props");
        Assert.True(props.GetProperty("disable_requires_code").GetBoolean());
        Assert.Equal(message, props.GetProperty("errors").GetProperty(field).GetString());
    }

    [Fact]
    public async Task On_DisablingWithoutAValidCodeIsRefused()
    {
        await using var host = await StartAsync(on: true);
        var (agent, secret, _) = await PassedAsync(host);
        await AssertRefusedAsync(host, agent, new { }, "code", "The code field is required when recovery code is not present.");
        await AssertRefusedAsync(host, agent, new { code = WrongCode(secret) }, "code",
            "That code is not valid. If you have just used it, wait for the next one.");
        await AssertRefusedAsync(host, agent, new { recovery_code = "AAAAAAAA-AAAAAAAA" }, "recovery_code", "That recovery code is not valid.");
    }

    [Fact]
    public async Task On_DisablingWithACodeThatIsNotAStringIsRefused()
    {
        await using var host = await StartAsync(on: true);
        var (agent, _, _) = await PassedAsync(host);
        await AssertRefusedAsync(host, agent, new { code = 123456 }, "code", "The code field must be a string.");
        await AssertRefusedAsync(host, agent, new { code = new { a = "b" } }, "code", "The code field must be a string.");
        await AssertRefusedAsync(host, agent, new { recovery_code = new[] { "x" } }, "recovery_code", "The recovery code field must be a string.");
    }

    [Fact]
    public async Task On_DisablingWithACodeThatIsTooLongIsRefused()
    {
        await using var host = await StartAsync(on: true);
        var (agent, secret, codes) = await PassedAsync(host);
        await AssertRefusedAsync(host, agent, new { code = NextCode(secret) + new string(' ', 10) + "." }, "code", "The value is too long.");
        await AssertRefusedAsync(host, agent, new { recovery_code = codes[0] + new string(' ', 48) }, "recovery_code", "The value is too long.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task On_DisablingWithAValidCodeRemovesTheEnrolment(bool recovery)
    {
        await using var host = await StartAsync(on: true);
        var (agent, secret, codes) = await PassedAsync(host);
        object body = recovery ? new { recovery_code = codes[0] } : new { code = NextCode(secret) };
        Assert.Equal(HttpStatusCode.SeeOther, (await agent.PostAsync(DisablePath, body)).StatusCode);
        Assert.False(await EnrolledAsync(host));
        var flash = (await agent.PageAsync(EnrolmentPath)).GetProperty("props").GetProperty("flash");
        Assert.Equal("Two-factor authentication disabled.", flash.GetProperty("success").GetString());
    }

    [Fact]
    public async Task On_DisablingWithAUsedCodeIsRefused()
    {
        await using var host = await StartAsync(on: true);
        var (agent, secret, codes) = await PassedAsync(host);
        var code = NextCode(secret);
        await agent.PostAsync("/support/two-factor/challenge", new { code });
        await AssertRefusedAsync(host, agent, new { code }, "code",
            "That code is not valid. If you have just used it, wait for the next one.");
        await AssertRefusedAsync(host, agent, new { recovery_code = codes[7] }, "recovery_code", "That recovery code is not valid.");
    }

    [Fact]
    public async Task On_APendingSetupIsRemovedWithoutACode()
    {
        await using var host = await StartAsync(on: true);
        var agent = await StaffAsync(host, "1", admin: false);
        await agent.PostAsync(EnrolmentPath + "/setup", new { });
        Assert.True(await EnrolledAsync(host));

        // The second time there is nothing left to remove. A code that is sent is not looked at.
        foreach (var body in new object[] { new { code = new string('1', 17) }, new { } })
        {
            Assert.Equal(HttpStatusCode.SeeOther, (await agent.PostAsync(DisablePath, body)).StatusCode);
            Assert.False(await EnrolledAsync(host));
        }
    }

    [Fact]
    public async Task On_DisablingSharesTheChallengeLimit()
    {
        await using var host = await StartAsync(on: true);
        var (agent, secret, _) = await PassedAsync(host); // the first attempt
        for (var i = 2; i <= 5; i++)
        {
            Assert.Equal(HttpStatusCode.SeeOther, (await agent.PostAsync(DisablePath, new { code = WrongCode(secret) })).StatusCode);
        }

        foreach (var path in new[] { DisablePath, "/support/two-factor/challenge" })
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, (await agent.PostAsync(path, new { code = NextCode(secret) })).StatusCode);
        }

        Assert.True(await EnrolledAsync(host));
    }

    [Fact]
    public async Task AFailedDisableKeepsTheCode()
    {
        await using var host = await StartAsync(on: true);
        var (_, secret, _) = await PassedAsync(host);
        var code = NextCode(secret);

        // A row that refers to the enrolment makes the delete fail.
        await host.SeedAsync(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("CREATE TABLE keeps_enrolment (id INTEGER REFERENCES escalated_two_factors (\"Id\"))");
            await db.Database.ExecuteSqlRawAsync("INSERT INTO keeps_enrolment SELECT \"Id\" FROM escalated_two_factors");
        });
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<TwoFactorService>();
        var tracked = await service.EnrolmentAsync("1");
        var step = tracked!.LastUsedStep;
        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => service.DisableWithCodeAsync("1", code, null));
        Assert.Equal(step, tracked.LastUsedStep);
        Assert.False(scope.ServiceProvider.GetRequiredService<EscalatedDbContext>().ChangeTracker.HasChanges());

        await host.SeedAsync(db => db.Database.ExecuteSqlRawAsync("DROP TABLE keeps_enrolment"));
        Assert.True(await service.DisableWithCodeAsync("1", code, null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADisabledEnrolmentCanBeSetUpAgainInTheSameScope(bool recovery)
    {
        await using var host = await StartAsync(on: true);
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<TwoFactorService>();
        var setup = await service.SetupAsync("1", "1");
        var secret = service.SecretOf((await service.EnrolmentAsync("1"))!);
        Assert.NotNull(await service.ConfirmAsync("1", TwoFactorService.CodeAt(secret, DateTime.UtcNow)));

        Assert.True(await service.DisableWithCodeAsync("1", recovery ? null : NextCode(secret), recovery ? setup.RecoveryCodes[0] : null));
        Assert.Empty(scope.ServiceProvider.GetRequiredService<EscalatedDbContext>().ChangeTracker.Entries<TwoFactor>());

        await service.SetupAsync("1", "1");
        Assert.True(await host.QueryAsync(db => db.TwoFactors.AnyAsync(t => t.UserId == "1" && t.ConfirmedAt == null && t.LastUsedStep == null)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADisableIsTriedAgainAfterATransientFailure(bool recovery)
    {
        await using var host = await StartAsync(on: true);
        var (_, secret, codes) = await PassedAsync(host);
        using var scope = host.Services.CreateScope();
        var failure = new RetryingDatabase.FailFirstCommit();
        var options = new DbContextOptionsBuilder<EscalatedDbContext>(scope.ServiceProvider.GetRequiredService<DbContextOptions<EscalatedDbContext>>())
            .UseRetries(failure);
        await using var db = new EscalatedDbContext(options.Options);
        var service = ActivatorUtilities.CreateInstance<TwoFactorService>(scope.ServiceProvider, db);
        Assert.NotNull(await service.EnrolmentAsync("1")); // tracked, as after the challenge filter

        Assert.True(await service.DisableWithCodeAsync("1", recovery ? null : NextCode(secret), recovery ? codes[0] : null));
        Assert.Equal(2, failure.Commits);
        Assert.False(await EnrolledAsync(host));
    }

    [Fact]
    public async Task ARecoveryCodeIsRefusedForAStaleEnrolment()
    {
        await using var host = await StartAsync(on: true);
        var (_, _, codes) = await PassedAsync(host);
        using var first = host.Services.CreateScope();
        using var second = host.Services.CreateScope();
        var one = first.ServiceProvider.GetRequiredService<TwoFactorService>();
        var two = second.ServiceProvider.GetRequiredService<TwoFactorService>();
        var fresh = (await one.EnrolmentAsync("1"))!;
        var stale = (await two.EnrolmentAsync("1"))!;

        // Both requests read the enrolment before either used the code.
        Assert.True(await one.UseRecoveryCodeAsync(fresh, codes[0]));
        Assert.False(await two.UseRecoveryCodeAsync(stale, codes[0]));

        // One enrolment can use several codes in a row, until it is deleted.
        Assert.True(await one.UseRecoveryCodeAsync(fresh, codes[1]));
        await two.ResetAsync("1");
        Assert.False(await one.UseRecoveryCodeAsync(fresh, codes[2]));
    }

    [Fact]
    public async Task On_ASetupConfirmedMeanwhileNeedsACode()
    {
        await using var host = await StartAsync(on: true);
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<TwoFactorService>();
        await service.SetupAsync("1", "1"); // tracked as pending by this scope
        await host.SeedAsync(db => db.TwoFactors.ExecuteUpdateAsync(set => set.SetProperty(t => t.ConfirmedAt, DateTime.UtcNow)));

        Assert.False(await service.DisableWithCodeAsync("1", null, null));
        Assert.True(await EnrolledAsync(host));
    }

    [Fact]
    public async Task On_WhenRequiredAnUnenrolledUserCanReachOnlyEnrolment()
    {
        await using var host = await StartAsync(on: true);
        var admin = await StaffAsync(host, "1", admin: true);
        var agent = await StaffAsync(host, "2", admin: false);
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/support/agent")).StatusCode);
        Assert.False((await agent.PageAsync("/support/agent")).GetProperty("props").GetProperty("escalated").GetProperty("two_factor_required").GetBoolean());

        // The frontend's "require for all staff" switch posts only this key.
        Assert.Equal(HttpStatusCode.SeeOther, (await admin.PostAsync("/support/admin/settings", new { two_factor_required = true })).StatusCode);
        Assert.Equal("1", await host.QueryAsync(db => db.Settings.Where(s => s.Key == "two_factor_required").Select(s => s.Value).SingleAsync()));

        var sent = await agent.GetAsync("/support/agent");
        Assert.Equal(HttpStatusCode.Found, sent.StatusCode);
        Assert.Equal("/support/admin/settings/two-factor", sent.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.Found, (await admin.GetAsync("/support/admin/settings")).StatusCode);
        var enrolment = await agent.PageAsync("/support/admin/settings/two-factor");
        Assert.True(enrolment.GetProperty("props").GetProperty("required").GetBoolean());
        Assert.True(enrolment.GetProperty("props").GetProperty("escalated").GetProperty("two_factor_required").GetBoolean());
    }

    [Fact]
    public async Task On_TheTokenApiIsNotChallenged_AndAResetClearsAnEnrolment()
    {
        await using var host = await StartAsync(on: true, tokens: true);
        await host.GrantRoleAsync("7", "escalated-agent");
        await EnrolAsync(host, "7");
        await host.SeedAsync(async db =>
        {
            db.ApiTokens.Add(new ApiToken { TokenableId = 7, TokenableType = "User", Name = "cli", TokenHash = ApiTokenAuthMiddleware.ComputeSha256("2fa-token") });
            await db.SaveChangesAsync();
        });
        var client = host.Client;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "2fa-token");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/support/agent/tickets/dashboard")).StatusCode);

        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<TwoFactorService>().ResetAsync("7");
        Assert.False(await host.QueryAsync(db => db.TwoFactors.AnyAsync(t => t.UserId == "7")));
    }

    [Fact]
    public async Task Off_NobodyIsChallengedAndTheRoutesAnswer404()
    {
        await using var host = await StartAsync(on: false);
        var agent = await StaffAsync(host, "1", admin: false);
        await EnrolAsync(host, "1");
        await host.SeedAsync(async db =>
        {
            db.Settings.Add(new EscalatedSettings { Key = "two_factor_required", Value = "1" });
            db.Settings.Add(new EscalatedSettings { Key = "two_factor", Value = "1" });
            await db.SaveChangesAsync();
        });

        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/support/agent")).StatusCode);
        foreach (var path in new[] { "/support/admin/settings/two-factor", "/support/two-factor/challenge" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync(path)).StatusCode);
        }

        foreach (var path in new[] { "/support/admin/settings/two-factor/setup", "/support/admin/settings/two-factor/confirm",
                     "/support/admin/settings/two-factor/disable", "/support/two-factor/challenge" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await agent.PostAsync(path, new { })).StatusCode);
        }

        var escalated = (await agent.PageAsync("/support/agent")).GetProperty("props").GetProperty("escalated");
        Assert.False(escalated.GetProperty("features").GetProperty("two_factor").GetBoolean());
        Assert.False(escalated.GetProperty("two_factor_required").GetBoolean());
        Assert.True(await host.QueryAsync(db => db.TwoFactors.AnyAsync(t => t.UserId == "1" && t.ConfirmedAt != null)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheLiveHubAdmitsStaffOnlyOnceTwoFactorIsPassed(bool on)
    {
        await using var host = await StartAsync(on);
        await StaffAsync(host, "1", admin: false);
        await EnrolAsync(host, "1");
        using var scope = host.Services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var features = new FeatureCollection();
        features.Set<IHttpContextFeature>(new HttpContextFeature { HttpContext = http });
        var access = scope.ServiceProvider.GetRequiredService<TicketAccess>();
        var context = new Mock<HubCallerContext>();
        context.SetupGet(c => c.ConnectionId).Returns("c1");
        context.SetupGet(c => c.User).Returns(await access.PrincipalAsync("1"));
        context.SetupGet(c => c.Features).Returns(features);
        var hub = ActivatorUtilities.CreateInstance<EscalatedHub>(scope.ServiceProvider);
        hub.Context = context.Object;
        hub.Groups = new Mock<IGroupManager>().Object;

        if (on)
        {
            var refused = await Assert.ThrowsAsync<HubException>(() => hub.JoinTicketList());
            Assert.Equal("Two-factor authentication is required.", refused.Message);
        }
        else
        {
            await hub.JoinTicketList();
        }
    }

    private sealed class HttpContextFeature : IHttpContextFeature
    {
        public HttpContext? HttpContext { get; set; }
    }

    [Theory]
    [InlineData("admin/newsletters-archive")]
    [InlineData("support/administrators")]
    [InlineData("support/api/plugins-list")]
    public async Task AHostsRouteThatOnlyBeginsLikeAGuardedOneIsNotChallenged(string template)
    {
        await using var host = await StartAsync(on: true);
        await EnrolAsync(host, "1");
        using var scope = host.Services.CreateScope();
        var http = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new(new System.Security.Claims.ClaimsIdentity(new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "1") }, "host")),
        };
        var action = new Microsoft.AspNetCore.Mvc.ActionContext(http, new(), new() { AttributeRouteInfo = new() { Template = template } });
        var context = new Microsoft.AspNetCore.Mvc.Filters.ResourceExecutingContext(action,
            new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>(), new List<Microsoft.AspNetCore.Mvc.ModelBinding.IValueProviderFactory>());
        var reached = false;

        await ActivatorUtilities.CreateInstance<RequireTwoFactorFilter>(scope.ServiceProvider).OnResourceExecutionAsync(context, () =>
        {
            reached = true;
            return Task.FromResult(new Microsoft.AspNetCore.Mvc.Filters.ResourceExecutedContext(action, new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>()));
        });

        Assert.True(reached);
    }
}
