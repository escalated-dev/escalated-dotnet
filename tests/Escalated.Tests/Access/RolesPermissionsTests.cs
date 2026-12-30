using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Escalated.Authorization;
using Escalated.Data;
using Escalated.Middleware;
using Escalated.Enums;
using Escalated.Models;
using Escalated.Tests.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Escalated.Tests.Hosting.InertiaTestSupport;

namespace Escalated.Tests.Access;

/// <summary>
/// Roles and permissions (ADR 2026-10-29-configurable-access-features, port test checklist),
/// through the real pipeline: switched on, and off (the default).
/// </summary>
public class RolesPermissionsTests
{
    private static async Task<EscalatedTestHost> StartAsync(bool on, bool tokens = false, Action<AccessOptions>? configure = null)
    {
        var host = await EscalatedTestHost.StartAsync(
            options =>
            {
                options.Ui.Enabled = true;
                options.EnableNewsletters = true;
                options.Access.RolesPermissions = on;
                configure?.Invoke(options.Access);
            },
            null,
            tokens ? app => app.UseWhen(c => c.Request.Headers.Authorization.Count > 0, b => b.UseMiddleware<ApiTokenAuthMiddleware>()) : null);
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PermissionSeeder>().SeedAsync();
        return host;
    }

    /// <summary>A staff user: the gate role, plus <paramref name="roles"/>.</summary>
    private static async Task<HttpClient> StaffAsync(EscalatedTestHost host, string userId, bool admin, params string[] roles)
    {
        await host.GrantRoleAsync(userId, admin ? "escalated-admin" : "escalated-agent");
        foreach (var role in roles)
        {
            await host.GrantRoleAsync(userId, role);
        }

        return host.ClientFor(userId);
    }

    /// <summary>A role holding exactly <paramref name="slugs"/>.</summary>
    private static async Task<string> RoleAsync(EscalatedTestHost host, params string[] slugs)
    {
        var slug = "custom-" + Guid.NewGuid().ToString("N")[..8];
        await host.SeedAsync(async db =>
        {
            var role = new Role { Name = slug, Slug = slug };
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            foreach (var permission in await db.Permissions.Where(p => slugs.Contains(p.Slug)).ToListAsync())
            {
                db.RolePermissions.Add(new RolePermission { RoleId = role.Id, PermissionId = permission.Id });
            }

            await db.SaveChangesAsync();
        });
        return slug;
    }

    private static async Task<int> TicketAsync(EscalatedTestHost host)
    {
        var id = 0;
        await host.SeedAsync(async db =>
        {
            var ticket = new Ticket { Reference = "ESC-" + Random.Shared.Next(10000, 99999), Subject = "Printer", Priority = TicketPriority.High };
            db.Tickets.Add(ticket);
            await db.SaveChangesAsync();
            id = ticket.Id;
        });
        return id;
    }

    private static async Task<HttpStatusCode> PostAsync(HttpClient client, string url, object body)
    {
        using var response = await client.SendAsync(Visit(HttpMethod.Post, url, body));
        return response.StatusCode;
    }

    private static async Task<JsonElement> EscalatedAsync(HttpClient client, string url) =>
        (await PageAsync(client, url)).GetProperty("props").GetProperty("escalated");

    [Fact]
    public async Task On_TheSwitchIsSharedAndTheRolesRoutesWork()
    {
        await using var host = await StartAsync(on: true);
        var admin = await StaffAsync(host, "1", admin: true, "admin");
        var escalated = await EscalatedAsync(admin, "/support/admin/roles");
        Assert.True(escalated.GetProperty("features").GetProperty("roles_permissions").GetBoolean());
        Assert.False(escalated.GetProperty("features").GetProperty("two_factor").GetBoolean());
        Assert.False(escalated.GetProperty("features").GetProperty("sso").GetBoolean());
        var slugs = escalated.GetProperty("permissions").EnumerateArray().Select(s => s.GetString()).ToList();
        Assert.Contains("role.manage", slugs);
        Assert.DoesNotContain("*", slugs);

        var light = await StaffAsync(host, "2", admin: false, "light_agent");
        var lightSlugs = (await EscalatedAsync(light, "/support/agent")).GetProperty("permissions").EnumerateArray()
            .Select(s => s.GetString()).OrderBy(s => s).ToList();
        Assert.Equal(new[] { "kb.view", "macro.view", "reply.create", "reply.create_internal", "tag.view", "ticket.view" }, lightSlugs);
    }

    [Fact]
    public async Task On_PassingTheAdminGateWithoutARoleGrantsNothing_AndARoleGrantingThePermissionDoes()
    {
        await using var host = await StartAsync(on: true);
        var ticket = await TicketAsync(host);
        var bare = await StaffAsync(host, "1", admin: true);
        Assert.Equal(HttpStatusCode.Forbidden, (await bare.SendAsync(Visit(HttpMethod.Get, "/support/admin/settings"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(bare, "/support/admin/departments", new { name = "Ops" }));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(bare, $"/support/agent/tickets/{ticket}/priority", new { priority = "low" }));

        var admin = await StaffAsync(host, "2", admin: true, "admin");
        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(Visit(HttpMethod.Get, "/support/admin/settings"))).StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, await PostAsync(admin, "/support/admin/departments", new { name = "Ops" }));
        Assert.NotEqual(HttpStatusCode.Forbidden, await PostAsync(admin, $"/support/agent/tickets/{ticket}/priority", new { priority = "low" }));

        var reader = await StaffAsync(host, "3", admin: true, await RoleAsync(host, "department.view"));
        Assert.Equal(HttpStatusCode.OK, (await reader.SendAsync(Visit(HttpMethod.Get, "/support/admin/departments"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(reader, "/support/admin/departments", new { name = "No" }));
    }

    [Fact]
    public async Task On_ALightAgentViewsAndNotesButCannotAssignReprioritiseCloseOrDelete()
    {
        await using var host = await StartAsync(on: true);
        var ticket = await TicketAsync(host);
        var light = await StaffAsync(host, "1", admin: true, "light_agent");

        Assert.Equal(HttpStatusCode.OK, (await light.GetAsync($"/support/agent/tickets/{ticket}")).StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, await PostAsync(light, $"/support/agent/tickets/{ticket}/note", new { body = "Looking" }));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(light, $"/support/agent/tickets/{ticket}/assign", new { agent_id = "1" }));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(light, $"/support/agent/tickets/{ticket}/priority", new { priority = "low" }));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(light, $"/support/agent/tickets/{ticket}/status", new { status = "closed" }));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(light, "/support/admin/tickets/bulk",
            new { ticket_ids = new[] { ticket }, action = "delete" }));
        var row = await host.QueryAsync(db => db.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticket));
        Assert.Equal(TicketPriority.High, row.Priority);
        Assert.NotEqual(TicketStatus.Closed, row.Status);
    }

    [Fact]
    public async Task On_AClosingStatusChangeNeedsTicketClose()
    {
        await using var host = await StartAsync(on: true);
        var ticket = await TicketAsync(host);
        var editor = await StaffAsync(host, "1", admin: false, await RoleAsync(host, "ticket.view", "ticket.edit"));
        Assert.NotEqual(HttpStatusCode.Forbidden, await PostAsync(editor, $"/support/agent/tickets/{ticket}/status", new { status = "in_progress" }));
        foreach (var closing in new[] { "closed", "resolved", "reopened" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(editor, $"/support/agent/tickets/{ticket}/status", new { status = closing }));
        }

        var closer = await StaffAsync(host, "2", admin: false, await RoleAsync(host, "ticket.view", "ticket.edit", "ticket.close"));
        Assert.NotEqual(HttpStatusCode.Forbidden, await PostAsync(closer, $"/support/agent/tickets/{ticket}/status", new { status = "resolved" }));
    }

    [Fact]
    public async Task On_BulkActionsCheckEachActionsPermission()
    {
        await using var host = await StartAsync(on: true);
        var ticket = await TicketAsync(host);
        var editor = await StaffAsync(host, "1", admin: true, await RoleAsync(host, "ticket.view", "ticket.edit"));
        var ids = new[] { ticket };
        Assert.Equal(HttpStatusCode.SeeOther, await PostAsync(editor, "/support/admin/tickets/bulk", new { ticket_ids = ids, action = "priority", value = "low" }));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(editor, "/support/admin/tickets/bulk", new { ticket_ids = ids, action = "assign", value = "1" }));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(editor, "/support/admin/tickets/bulk", new { ticket_ids = ids, action = "delete" }));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(editor, "/support/admin/tickets/bulk", new { ticket_ids = ids, action = "status", value = "closed" }));
        Assert.Equal(HttpStatusCode.SeeOther, await PostAsync(editor, "/support/admin/tickets/bulk", new { ticket_ids = ids, action = "status", value = "in_progress" }));
    }

    [Fact]
    public async Task HostStaffPermissions_ApplyToApiTokensWithRolesOff()
    {
        await using var host = await StartAsync(false, true, access =>
            access.StaffPermissions = (_, _) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>()));
        await host.GrantRoleAsync("7", "escalated-agent");
        await host.SeedAsync(async db =>
        {
            db.ApiTokens.Add(new ApiToken { TokenableId = 7, TokenableType = "User", Name = "cli", TokenHash = ApiTokenAuthMiddleware.ComputeSha256("host-token") });
            await db.SaveChangesAsync();
        });
        var client = host.Client;
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "host-token");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/support/agent/tickets/dashboard")).StatusCode);
    }

    [Fact]
    public async Task On_TheStaffApiChecksTheTokenOwnersPermissions()
    {
        await using var host = await StartAsync(on: true, tokens: true);
        await host.GrantRoleAsync("7", "escalated-agent");
        await host.SeedAsync(async db =>
        {
            db.ApiTokens.Add(new ApiToken { TokenableId = 7, TokenableType = "User", Name = "cli", TokenHash = ApiTokenAuthMiddleware.ComputeSha256("roles-token") });
            await db.SaveChangesAsync();
        });
        var client = host.Client;
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "roles-token");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/support/agent/tickets/dashboard")).StatusCode);

        await host.GrantRoleAsync("7", "light_agent");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/support/agent/tickets/dashboard")).StatusCode);
    }

    [Fact]
    public async Task On_NewslettersNeedTheirPermissions()
    {
        await using var host = await StartAsync(on: true);
        var none = await StaffAsync(host, "1", admin: true, await RoleAsync(host, "ticket.view"));
        Assert.Equal(HttpStatusCode.Forbidden, (await none.GetAsync("/admin/newsletters")).StatusCode);
        var manager = await StaffAsync(host, "2", admin: true, await RoleAsync(host, "newsletters.manage"));
        Assert.Equal(HttpStatusCode.OK, (await manager.GetAsync("/admin/newsletters")).StatusCode);
    }

    [Fact]
    public async Task EveryStaffRouteIsInTheMap()
    {
        await using var host = await StartAsync(on: true);
        var unmapped = new List<string>();
        var checkedRoutes = 0;
        foreach (var endpoint in host.Endpoints)
        {
            var template = RoutePermissions.Template(endpoint.RoutePattern.RawText, "support");
            if (template is null || !RoutePermissions.IsStaffRoute(template))
            {
                continue;
            }

            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? new[] { "GET", "POST", "PUT", "PATCH", "DELETE" };
            foreach (var method in methods.Where(m => m != "OPTIONS" && m != "HEAD"))
            {
                checkedRoutes++;
                if (RoutePermissions.Mapped(method, template) is null)
                {
                    unmapped.Add(method + " " + template);
                }
            }
        }

        Assert.True(checkedRoutes > 200, $"only {checkedRoutes} staff routes found");
        Assert.Empty(unmapped);
    }

    [Fact]
    public async Task Off_TheRolesRoutesAnswer404AndTheGatesAloneDecide()
    {
        await using var host = await StartAsync(on: false);
        var ticket = await TicketAsync(host);
        var admin = await StaffAsync(host, "1", admin: true);
        foreach (var path in new[] { "/support/admin/roles", "/support/admin/roles/create", "/support/admin/roles/1/edit" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await admin.SendAsync(Visit(HttpMethod.Get, path))).StatusCode);
        }

        Assert.Equal(HttpStatusCode.NotFound, await PostAsync(admin, "/support/admin/roles", new { name = "x" }));

        Assert.Equal(HttpStatusCode.OK, (await admin.SendAsync(Visit(HttpMethod.Get, "/support/admin/settings"))).StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, await PostAsync(admin, "/support/admin/departments", new { name = "Ops" }));
        Assert.NotEqual(HttpStatusCode.Forbidden, await PostAsync(admin, $"/support/agent/tickets/{ticket}/status", new { status = "closed" }));

        var escalated = await EscalatedAsync(admin, "/support/admin/settings");
        Assert.False(escalated.GetProperty("features").GetProperty("roles_permissions").GetBoolean());
        Assert.Equal("[\"*\"]", escalated.GetProperty("permissions").GetRawText());
        var agent = await StaffAsync(host, "2", admin: false);
        Assert.Equal("[\"*\"]", (await EscalatedAsync(agent, "/support/agent")).GetProperty("permissions").GetRawText());
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.SendAsync(Visit(HttpMethod.Get, "/support/admin/settings"))).StatusCode);
    }

    [Fact]
    public async Task Off_ASettingWithTheSwitchsNameCannotTurnItOn()
    {
        await using var host = await StartAsync(on: false);
        var admin = await StaffAsync(host, "1", admin: true);
        await host.SeedAsync(async db =>
        {
            db.Settings.Add(new EscalatedSettings { Key = "roles_permissions", Value = "1" });
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.NotFound, (await admin.SendAsync(Visit(HttpMethod.Get, "/support/admin/roles"))).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATokensOwnerMustBeStaffAndHoldNothingItsMakerLacks(bool page)
    {
        await using var host = await StartAsync(on: true);
        var maker = await StaffAsync(host, "1", admin: true, await RoleAsync(host, "api_token.manage", "settings.manage", "ticket.view"));
        await StaffAsync(host, "2", admin: true, "admin");
        await StaffAsync(host, "3", admin: false, await RoleAsync(host, "ticket.view"));

        async Task<string> CreateAsync(int owner)
        {
            object body = page
                ? new { name = "t" + owner, user_id = owner, abilities = new[] { "agent" } }
                : new { name = "t" + owner, tokenableId = owner, tokenableType = "User" };
            using var response = page
                ? await maker.SendAsync(Visit(HttpMethod.Post, "/support/admin/api-tokens", body))
                : await maker.PostAsJsonAsync("/support/admin/api-tokens", body);
            Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }

        var customer = await CreateAsync(99);
        var stronger = await CreateAsync(2);
        await CreateAsync(3);

        if (!page)
        {
            Assert.Contains("API tokens can only be given to staff.", customer);
            Assert.Contains("This user has permissions you do not have.", stronger);
        }

        Assert.Equal(new[] { "t3" }, await host.QueryAsync(db => db.ApiTokens.Select(t => t.Name).ToArrayAsync()));
    }

    [Fact]
    public async Task ANewsletterIsEditedOnlyBeforeItIsSentAndAScheduledOneNeedsTheSendPermission()
    {
        await using var host = await StartAsync(on: true);
        var editor = await StaffAsync(host, "1", admin: true, await RoleAsync(host, "newsletters.manage"));
        var sender = await StaffAsync(host, "2", admin: true, await RoleAsync(host, "newsletters.manage", "newsletters.send"));
        var list = 0;
        await host.SeedAsync(async db =>
        {
            var target = new Escalated.Models.Newsletter.NewsletterList { Name = "All", Kind = "static" };
            db.NewsletterLists.Add(target);
            await db.SaveChangesAsync();
            list = target.Id;
        });

        async Task<string> SubjectAfterAsync(HttpClient client, string status)
        {
            var id = 0;
            await host.SeedAsync(async db =>
            {
                var newsletter = new Escalated.Models.Newsletter.Newsletter
                {
                    Subject = "Before",
                    FromEmail = "news@example.com",
                    TargetListId = list,
                    BodyMarkdown = "Hi",
                    Status = status,
                };
                db.Newsletters.Add(newsletter);
                await db.SaveChangesAsync();
                id = newsletter.Id;
            });
            using var response = await client.PutAsJsonAsync($"/admin/newsletters/{id}",
                new { subject = "After", from_email = "news@example.com", target_list_id = list, status = "draft" });
            return await host.QueryAsync(db => db.Newsletters.Where(n => n.Id == id).Select(n => n.Subject).SingleAsync());
        }

        Assert.Equal("After", await SubjectAfterAsync(editor, "draft"));
        Assert.Equal("Before", await SubjectAfterAsync(editor, "scheduled"));
        Assert.Equal("After", await SubjectAfterAsync(sender, "scheduled"));
        foreach (var status in new[] { "sending", "paused", "sent", "cancelled" })
        {
            Assert.Equal("Before", await SubjectAfterAsync(sender, status));
        }
    }

    [Theory]
    [InlineData("/support/agent/tickets/{0}/macro")]
    [InlineData("/support/admin/tickets/{0}/macro")]
    public async Task AMacroNeedsThePermissionOfEveryStepAndAPrivateOneBelongsToItsMaker(string route)
    {
        await using var host = await StartAsync(on: true);
        var ticket = await TicketAsync(host);
        var editor = await StaffAsync(host, "1", admin: true, await RoleAsync(host, "ticket.view", "ticket.edit", "macro.view"));
        async Task<int> MacroAsync(string actions, bool shared = true)
        {
            var macro = new Macro { Name = "m", Actions = actions, IsShared = shared, CreatedBy = "9" };
            await host.SeedAsync(async db =>
            {
                db.Macros.Add(macro);
                await db.SaveChangesAsync();
            });
            return macro.Id;
        }

        const string priority = """{"type":"priority","value":"low"}""";
        foreach (var step in new[] { """{"type":"assign","value":"1"}""", """{"type":"reply","value":"x"}""", """{"type":"note","value":"x"}""", """{"type":"status","value":"closed"}""" })
        {
            var refused = await MacroAsync($"[{priority},{step}]");
            using var response = await editor.PostAsJsonAsync(string.Format(route, ticket), new { macroId = refused });
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        var hidden = await MacroAsync($"[{priority}]", shared: false);
        using (var response = await editor.PostAsJsonAsync(string.Format(route, ticket), new { macroId = hidden }))
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        Assert.Equal(TicketPriority.High, await host.QueryAsync(db => db.Tickets.Where(t => t.Id == ticket).Select(t => t.Priority).SingleAsync()));

        var allowed = await MacroAsync($"[{priority}]");
        using (var response = await editor.PostAsJsonAsync(string.Format(route, ticket), new { macroId = allowed }))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(TicketPriority.Low, await host.QueryAsync(db => db.Tickets.Where(t => t.Id == ticket).Select(t => t.Priority).SingleAsync()));
    }

    [Fact]
    public async Task TheTicketPageRefusesAMacroWithAStepTheUserMayNotTake()
    {
        await using var host = await StartAsync(on: true);
        var ticket = await TicketAsync(host);
        var editor = await StaffAsync(host, "1", admin: false, await RoleAsync(host, "ticket.view", "ticket.edit", "macro.view"));
        var macro = new Macro { Name = "m", Actions = """[{"type":"assign","value":"1"}]""" };
        await host.SeedAsync(async db =>
        {
            db.Macros.Add(macro);
            await db.SaveChangesAsync();
        });
        var reference = await host.QueryAsync(db => db.Tickets.Where(t => t.Id == ticket).Select(t => t.Reference).SingleAsync());

        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(editor, $"/support/agent/tickets/{reference}/macro", new { macro_id = macro.Id }));
        Assert.Null(await host.QueryAsync(db => db.Tickets.Where(t => t.Id == ticket).Select(t => t.AssignedTo).SingleAsync()));
    }

    [Fact]
    public async Task ATokensOwnerIsStaffByTheHostsResolver_NotByALeftoverRole()
    {
        await using var host = await EscalatedTestHost.StartAsync(options => options.TicketAccessUserResolver = id =>
            Task.FromResult<System.Security.Claims.ClaimsPrincipal?>(id == "7" ? null : new(new System.Security.Claims.ClaimsIdentity(
                new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, id) }, "host"))));
        var admin = await StaffAsync(host, "1", admin: true);
        await host.GrantRoleAsync("7", "escalated-agent");

        using var former = await admin.PostAsJsonAsync("/support/admin/api-tokens", new { name = "former", tokenableId = 7, tokenableType = "User" });
        using var current = await admin.PostAsJsonAsync("/support/admin/api-tokens", new { name = "current", tokenableId = 1, tokenableType = "User" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, former.StatusCode);
        Assert.True(current.IsSuccessStatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewsletterUpdateIsTriedAgainAfterATransientFailure(bool answerLost)
    {
        var failure = new RetryingDatabase.FailFirstCommit { Armed = false, AnswerLost = answerLost };
        await using var host = await EscalatedTestHost.StartAsync(
            options =>
            {
                options.Ui.Enabled = true;
                options.EnableNewsletters = true;
            },
            services =>
            {
                var options = services.Last(d => d.ServiceType == typeof(DbContextOptions<EscalatedDbContext>)).ImplementationFactory!;
                services.AddScoped(sp => new DbContextOptionsBuilder<EscalatedDbContext>((DbContextOptions<EscalatedDbContext>)options(sp))
                    .UseRetries(failure).Options);
            });
        var admin = await StaffAsync(host, "1", admin: true);
        var (list, id) = (0, 0);
        await host.SeedAsync(async db =>
        {
            var target = new Escalated.Models.Newsletter.NewsletterList { Name = "All", Kind = "static" };
            var contact = new Contact { Email = "reader@example.com" };
            db.AddRange(target, contact);
            await db.SaveChangesAsync();
            var newsletter = new Escalated.Models.Newsletter.Newsletter
            {
                Subject = "Before",
                FromEmail = "news@example.com",
                TargetListId = target.Id,
                BodyMarkdown = "Hi",
                Status = "draft",
            };
            db.AddRange(newsletter, new Escalated.Models.Newsletter.NewsletterListMember { ListId = target.Id, ContactId = contact.Id });
            await db.SaveChangesAsync();
            (list, id) = (target.Id, newsletter.Id);
        });
        failure.Armed = true;

        using var response = await admin.PutAsJsonAsync($"/admin/newsletters/{id}",
            new { subject = "After", from_email = "news@example.com", target_list_id = list, status = "sending" });

        Assert.Equal(answerLost ? 1 : 2, failure.Commits);
        var saved = await host.QueryAsync(db => db.Newsletters.SingleAsync());
        Assert.Equal(("After", "sending", 1), (saved.Subject, saved.Status, saved.SummaryTotal));
        Assert.Equal(1, await host.QueryAsync(db => db.NewsletterDeliveries.CountAsync()));
    }

    /// <summary>Runs something once, before the next transaction starts.</summary>
    private sealed class BeforeTransaction : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public Func<Task>? Then { get; set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbTransaction>> TransactionStartingAsync(
            System.Data.Common.DbConnection connection, Microsoft.EntityFrameworkCore.Diagnostics.TransactionStartingEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbTransaction> result, CancellationToken ct = default)
        {
            var then = Then;
            Then = null;
            if (then is not null) await then();
            return result;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADueNewsletterIsPlannedOnce_AlsoWhenSomeoneSendsItAtThatMoment(bool sentMeanwhile)
    {
        var race = new BeforeTransaction();
        await using var host = await EscalatedTestHost.StartAsync(options => options.EnableNewsletters = true, services =>
        {
            var options = services.Last(d => d.ServiceType == typeof(DbContextOptions<EscalatedDbContext>)).ImplementationFactory!;
            services.AddScoped(sp => new DbContextOptionsBuilder<EscalatedDbContext>((DbContextOptions<EscalatedDbContext>)options(sp))
                .AddInterceptors(race).Options);
        });
        await host.SeedAsync(async db =>
        {
            var target = new Escalated.Models.Newsletter.NewsletterList { Name = "All", Kind = "static" };
            var contact = new Contact { Email = "reader@example.com" };
            db.AddRange(target, contact);
            await db.SaveChangesAsync();
            db.AddRange(new Escalated.Models.Newsletter.NewsletterListMember { ListId = target.Id, ContactId = contact.Id },
                new Escalated.Models.Newsletter.Newsletter
                {
                    Subject = "News",
                    FromEmail = "news@example.com",
                    TargetListId = target.Id,
                    BodyMarkdown = "Hi",
                    Status = "scheduled",
                    ScheduledAt = DateTime.UtcNow.AddMinutes(-1),
                });
            await db.SaveChangesAsync();
        });
        if (sentMeanwhile)
        {
            race.Then = () => SendAsync();
            async Task SendAsync()
            {
                using var scope = host.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<EscalatedDbContext>();
                await scope.ServiceProvider.GetRequiredService<Escalated.Services.Newsletter.NewsletterPlanner>().PlanAsync(await db.Newsletters.SingleAsync());
            }
        }

        await new Escalated.Services.Newsletter.NewsletterDispatchWorker(host.Services,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Escalated.Services.Newsletter.NewsletterDispatchWorker>.Instance).TickAsync();

        Assert.Equal(1, await host.QueryAsync(db => db.NewsletterDeliveries.CountAsync()));
    }

    [Fact]
    public async Task ANewsletterThatCannotBePlannedDoesNotHoldUpTheOthers()
    {
        await using var host = await EscalatedTestHost.StartAsync(options => options.EnableNewsletters = true);
        await host.SeedAsync(async db =>
        {
            var broken = new Escalated.Models.Newsletter.NewsletterList { Name = "Broken", Kind = "dynamic", FilterJson = "[]" };
            var good = new Escalated.Models.Newsletter.NewsletterList { Name = "All", Kind = "static" };
            var contact = new Contact { Email = "reader@example.com" };
            db.AddRange(broken, good, contact);
            await db.SaveChangesAsync();
            db.Add(new Escalated.Models.Newsletter.NewsletterListMember { ListId = good.Id, ContactId = contact.Id });
            foreach (var list in new[] { broken, good })
            {
                db.Add(new Escalated.Models.Newsletter.Newsletter
                {
                    Subject = list.Name,
                    FromEmail = "news@example.com",
                    TargetListId = list.Id,
                    BodyMarkdown = "Hi",
                    Status = "scheduled",
                    ScheduledAt = DateTime.UtcNow.AddMinutes(-1),
                });
                await db.SaveChangesAsync();
            }
        });

        await new Escalated.Services.Newsletter.NewsletterDispatchWorker(host.Services,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Escalated.Services.Newsletter.NewsletterDispatchWorker>.Instance).TickAsync();

        Assert.Equal("scheduled", await host.QueryAsync(db => db.Newsletters.Where(n => n.Subject == "Broken").Select(n => n.Status).SingleAsync()));
        // Dispatched too. No mail server here, so the attempt fails and is counted.
        Assert.Equal(1, await host.QueryAsync(db => db.NewsletterDeliveries.Select(d => (int)d.AttemptCount).SingleAsync()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewNewsletterIsSavedAndPlannedTogetherOrNotAtAll(bool answerLost)
    {
        var failure = new RetryingDatabase.FailFirstCommit { Armed = false, AnswerLost = answerLost };
        await using var host = await EscalatedTestHost.StartAsync(
            options =>
            {
                options.EnableNewsletters = true;
                options.Newsletters.DefaultFrom = "news@example.com";
            },
            services =>
            {
                var options = services.Last(d => d.ServiceType == typeof(DbContextOptions<EscalatedDbContext>)).ImplementationFactory!;
                services.AddScoped(sp => new DbContextOptionsBuilder<EscalatedDbContext>((DbContextOptions<EscalatedDbContext>)options(sp))
                    .UseRetries(failure).Options);
            });
        var admin = await StaffAsync(host, "1", admin: true);
        var (good, broken) = (0, 0);
        await host.SeedAsync(async db =>
        {
            var lists = new[]
            {
                new Escalated.Models.Newsletter.NewsletterList { Name = "All", Kind = "static" },
                new Escalated.Models.Newsletter.NewsletterList { Name = "Broken", Kind = "dynamic", FilterJson = "[]" },
            };
            var contact = new Contact { Email = "reader@example.com" };
            db.AddRange(lists);
            db.Add(contact);
            await db.SaveChangesAsync();
            db.Add(new Escalated.Models.Newsletter.NewsletterListMember { ListId = lists[0].Id, ContactId = contact.Id });
            await db.SaveChangesAsync();
            (good, broken) = (lists[0].Id, lists[1].Id);
        });
        Task<HttpResponseMessage> SendNowAsync(int list) => admin.PostAsJsonAsync("/admin/newsletters",
            new { subject = "News", from_email = "news@example.com", target_list_id = list, status = "sending" });

        // Its deliveries cannot be planned.
        await Assert.ThrowsAnyAsync<Exception>(() => SendNowAsync(broken));
        Assert.Equal(0, await host.QueryAsync(db => db.Newsletters.CountAsync()));

        failure.Armed = true;
        using var response = await SendNowAsync(good);

        Assert.Equal(answerLost ? 1 : 2, failure.Commits);
        var saved = await host.QueryAsync(db => db.Newsletters.SingleAsync());
        Assert.Equal(("News", "sending", 1, "1"), (saved.Subject, saved.Status, saved.SummaryTotal, saved.CreatedBy));
        Assert.Contains($"/admin/newsletters/{saved.Id}\"", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, await host.QueryAsync(db => db.NewsletterDeliveries.CountAsync()));
    }

    [Fact]
    public async Task ANewsletterIsSavedInsideATransactionTheHostOpened()
    {
        await using var host = await EscalatedTestHost.StartAsync(options =>
        {
            options.EnableNewsletters = true;
            options.Newsletters.DefaultFrom = "news@example.com";
        }, configureApp: app => app.Use(async (context, next) =>
        {
            var db = context.RequestServices.GetRequiredService<EscalatedDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await next();
            await transaction.CommitAsync();
        }));
        var admin = await StaffAsync(host, "1", admin: true);
        var list = new Escalated.Models.Newsletter.NewsletterList { Name = "All", Kind = "static" };
        await host.SeedAsync(async db =>
        {
            db.Add(list);
            await db.SaveChangesAsync();
        });
        object Body(string subject) => new { subject, from_email = "news@example.com", target_list_id = list.Id, body_markdown = "Hi", status = "draft" };

        using var stored = await admin.PostAsJsonAsync("/admin/newsletters", Body("First"));
        var id = await host.QueryAsync(db => db.Newsletters.Where(n => n.Subject == "First").Select(n => n.Id).SingleAsync());
        using var updated = await admin.PutAsJsonAsync($"/admin/newsletters/{id}", Body("Second"));

        Assert.True((int)updated.StatusCode < 400);
        Assert.Equal("Second", (await host.QueryAsync(db => db.Newsletters.SingleAsync())).Subject);
    }

    [Fact]
    public void ABulkRequestWithManyRepeatedFieldsIsCheckedOnce()
    {
        var required = typeof(RoutePermissions).GetMethod("Required", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var input = Enumerable.Range(0, 2000).SelectMany(_ => new KeyValuePair<string, string?>[] { new("action", "status"), new("value", "closed") }).ToList();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var slugs = (List<string>)required.Invoke(null, new object[] { "POST", "/P/agent/tickets/bulk", input })!;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Contains("ticket.close", slugs);
        Assert.True(allocated < 5_000_000, $"{allocated} bytes");
    }

    /// <summary>Runs something once, before the next DELETE.</summary>
    private sealed class BeforeDelete : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public Func<Task>? Then { get; set; }

        private async Task SeeAsync(System.Data.Common.DbCommand command)
        {
            if (Then is not { } then || !command.CommandText.StartsWith("DELETE", StringComparison.Ordinal)) return;
            Then = null;
            await then();
        }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken ct = default)
        {
            await SeeAsync(command);
            return result;
        }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken ct = default)
        {
            await SeeAsync(command);
            return result;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADraftNewsletterIsDeleted_ButNotOnceItsSendingStarted(bool sentMeanwhile)
    {
        var race = new BeforeDelete();
        await using var host = await EscalatedTestHost.StartAsync(options => options.EnableNewsletters = true, services =>
        {
            var options = services.Last(d => d.ServiceType == typeof(DbContextOptions<EscalatedDbContext>)).ImplementationFactory!;
            services.AddScoped(sp => new DbContextOptionsBuilder<EscalatedDbContext>((DbContextOptions<EscalatedDbContext>)options(sp))
                .AddInterceptors(race).Options);
        });
        var admin = await StaffAsync(host, "1", admin: true);
        var id = 0;
        await host.SeedAsync(async db =>
        {
            var list = new Escalated.Models.Newsletter.NewsletterList { Name = "All", Kind = "static" };
            db.Add(list);
            await db.SaveChangesAsync();
            var newsletter = new Escalated.Models.Newsletter.Newsletter
            {
                Subject = "News",
                FromEmail = "news@example.com",
                TargetListId = list.Id,
                BodyMarkdown = "Hi",
                Status = "draft",
            };
            db.Add(newsletter);
            await db.SaveChangesAsync();
            id = newsletter.Id;
        });
        if (sentMeanwhile)
        {
            race.Then = () => host.SeedAsync(db => db.Newsletters.ExecuteUpdateAsync(set => set.SetProperty(n => n.Status, "sending")));
        }

        using var response = await admin.DeleteAsync($"/admin/newsletters/{id}");

        Assert.Null(race.Then);
        Assert.Equal(sentMeanwhile ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(sentMeanwhile ? 1 : 0, await host.QueryAsync(db => db.Newsletters.CountAsync()));
    }

    private const string Json = "application/json";
    private const string Form = "application/x-www-form-urlencoded";

    /// <summary>{0} is the ticket's id, {1} its reference.</summary>
    public static TheoryData<string, string, string, string> BodiesInOtherForms => new()
    {
        { "/support/agent/tickets/{0}/status", Json, """{"Status":"resolved"}""", "ticket.close" },
        { "/support/agent/tickets/{0}/status", Json, """{"status":"open","STATUS":"closed"}""", "ticket.close" },
        { "/support/agent/tickets/{0}/status", "application/json; charset=utf-16", """{"status":"resolved"}""", "ticket.close" },
        { "/support/agent/tickets/{0}/status", "application/vnd.host+json", """{"status":"resolved"}""", "ticket.close" },
        { "/support/agent/tickets/{1}/status", Json, """{"status":["resolved"]}""", "ticket.close" },
        { "/support/agent/tickets/{1}/status", Form, "status=resolved&status=open", "ticket.close" },
        { "/support/agent/tickets/{1}/status", Form, "status[]=resolved", "ticket.close" },
        { "/support/agent/tickets/bulk", Json, """{"TicketIds":[{0}],"Action":"assign","Value":"1"}""", "ticket.assign" },
        { "/support/agent/tickets/bulk", Json, """{"TicketIds":[{0}],"Action":"close"}""", "ticket.close" },
        { "/support/admin/tickets/bulk", Json, """{"ticket_ids":[{0}],"Action":"status","Value":"closed"}""", "ticket.close" },
        { "/support/admin/tickets/bulk", Json, """{"ticket_ids":[{0}],"action":"resolve"}""", "ticket.close" },
        { "/support/admin/tickets/bulk", Form, "ticket_ids[]={0}&action=status&action=priority&value=closed&value=low", "ticket.close" },
        { "/support/agent/tickets/{1}/reply", Json, """{"body":"x","is_internal_note":true}""", "reply.create_internal" },
        { "/support/agent/tickets/{1}/reply", Json, """{"body":"x","IsInternal":true}""", "reply.create_internal" },
        { "/support/agent/tickets/{1}/reply", Form, "body=x&is_internal_note=on&is_internal_note=0", "reply.create_internal" },
    };

    [Theory]
    [MemberData(nameof(BodiesInOtherForms))]
    public async Task ThePermissionIsAskedForWhateverFormTheBodyHas(string url, string type, string body, string permission)
    {
        await using var host = await StartAsync(on: true);
        var id = await TicketAsync(host);
        var reference = await host.QueryAsync(db => db.Tickets.Where(t => t.Id == id).Select(t => t.Reference).SingleAsync());
        string Fill(string text) => text.Replace("{0}", id.ToString()).Replace("{1}", reference);
        async Task<HttpStatusCode> SendAsync(HttpClient client)
        {
            var content = new ByteArrayContent((type.Contains("utf-16") ? System.Text.Encoding.Unicode : System.Text.Encoding.UTF8).GetBytes(Fill(body)));
            content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(type);
            // The admin's bulk route is a page action: it answers page visits only.
            using var request = url.Contains("/admin/") ? Visit(HttpMethod.Post, Fill(url)) : new HttpRequestMessage(HttpMethod.Post, Fill(url));
            request.Content = content;
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }

        var without = await StaffAsync(host, "1", admin: true, await RoleAsync(host, "ticket.view", "ticket.edit", "reply.create"));
        var with = await StaffAsync(host, "2", admin: true, await RoleAsync(host, "ticket.view", "ticket.edit", "reply.create", permission));

        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(without));
        Assert.True((int)await SendAsync(with) < 400);
    }

    [Theory]
    [InlineData(Json, "{\"status\":")]
    [InlineData("application/json; charset=unknown", "{\"status\":\"open\"}")]
    [InlineData("application/xml", "<StatusRequest><Status>closed</Status></StatusRequest>")]
    public async Task ABodyThatCannotBeReadIsRefusedWhereItDecides(string type, string body)
    {
        await using var host = await StartAsync(on: true);
        var ticket = await TicketAsync(host);
        var editor = await StaffAsync(host, "1", admin: true, await RoleAsync(host, "ticket.view", "ticket.edit"));
        var content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(body));
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(type);

        using var response = await editor.PostAsync($"/support/agent/tickets/{ticket}/status", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("could not be read", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ANoteFlagThatTheRouteDoesNotReadStillNeedsReplyCreate()
    {
        await using var host = await StartAsync(on: true);
        var ticket = await TicketAsync(host);
        var reference = await host.QueryAsync(db => db.Tickets.Where(t => t.Id == ticket).Select(t => t.Reference).SingleAsync());
        var light = await StaffAsync(host, "1", admin: true, await RoleAsync(host, "ticket.view", "reply.create_internal"));

        Assert.NotEqual(HttpStatusCode.Forbidden, await PostAsync(light, $"/support/agent/tickets/{reference}/reply", new { body = "x", is_internal_note = true }));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(light, $"/support/agent/tickets/{reference}/reply", new { body = "x", is_internal = true }));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync(light, $"/support/agent/tickets/{ticket}/reply", new { body = "x", is_internal_note = true }));
        Assert.True((await host.QueryAsync(db => db.Replies.SingleAsync())).IsInternalNote);
    }
}
