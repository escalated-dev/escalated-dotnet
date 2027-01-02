using System.Reflection;
using System.Security.Claims;
using Escalated.Authorization;
using Escalated.Configuration;
using Escalated.Controllers.Api;
using Escalated.Controllers.Ui;
using Escalated.Data;
using Escalated.Middleware;
using Escalated.Models;
using Escalated.Services;
using Escalated.Tests.Hosting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Escalated.Tests.Access;

/// <summary>
/// Two-factor and roles and permissions guard every staff endpoint, whatever address it answers at.
/// Each test sends a request to every registered Escalated endpoint and method, and compares the
/// answer with what the endpoint's own authorization says it is, not with its address.
/// </summary>
public class StaffRouteGuardTests
{
    /// <summary>The status of a request that passed every guard. The action itself does not run.</summary>
    private const int Reached = 299;

    /// <summary>A route prefix that a convention of the host puts in front of every address.</summary>
    private const string HostConvention = "(host convention)";

    /// <summary>The admin embedded in the host's own, next to a route prefix.</summary>
    private const string Embedded = "(embedded)";

    public static TheoryData<string> Prefixes => new() { "support", "helpdesk", "help/desk", "", "admin", HostConvention, Embedded };

    /// <summary>Actions any staff user may use with no permission at all: their own pages, and plugin pages and endpoints.</summary>
    private static readonly string[] Personal =
    {
        "AdminPlugins.Page",
        "AgentPanel.Notifications", "AgentPanel.ReadAll", "AgentPanel.ReadNotification", "AgentPanel.Status",
        "BrowserExtensions.*", "McpConnection.*", "PluginHttp.Endpoint", "TwoFactorPage.*",
    };

    [Theory]
    [MemberData(nameof(Prefixes))]
    public async Task TwoFactor_GuardsEveryStaffEndpointAndNoOther(string prefix)
    {
        await using var host = await StartAsync(prefix);
        await EnrolAsync(host);

        var wrong = new List<string>();
        var guarded = 0;
        foreach (var (endpoint, action, method, status) in await AnswersAsync(host))
        {
            // The challenge itself; and the staff API, which takes a token and has no browser session.
            var expected = IsStaff(endpoint, action) && Name(action) != "TwoFactorPage.Challenge" && Name(action) != "TwoFactorPage.Verify";
            if (expected) guarded++;
            var answer = status is 302 or 303 || (status == 403 && Name(action) == "PluginHttp.Endpoint");
            if (answer != expected) wrong.Add($"{method} {endpoint.RoutePattern.RawText} ({Name(action)}): {status}");
        }

        Assert.True(wrong.Count == 0, $"{wrong.Count} of {guarded} guarded:\n" + string.Join("\n", wrong));
        Assert.True(guarded > 200, $"only {guarded} staff endpoints found");
    }

    [Theory]
    [MemberData(nameof(Prefixes))]
    public async Task RolesAndPermissions_GuardEveryStaffEndpointAndNoOther(string prefix)
    {
        await using var host = await StartAsync(prefix);

        var wrong = new List<string>();
        var guarded = 0;
        foreach (var (endpoint, action, method, status) in await AnswersAsync(host))
        {
            var name = Name(action);
            var expected = IsStaff(endpoint, action) && !Personal.Contains(name) && !Personal.Contains(name.Split('.')[0] + ".*");
            if (expected) guarded++;
            if (status == 403 != expected) wrong.Add($"{method} {endpoint.RoutePattern.RawText} ({name}): {status}");
        }

        Assert.True(wrong.Count == 0, $"{wrong.Count} of {guarded} guarded:\n" + string.Join("\n", wrong));
        Assert.True(guarded > 200, $"only {guarded} staff endpoints found");
    }

    [Fact]
    public async Task AnActionThatCannotBeClassifiedIsGuarded()
    {
        await using var host = await StartAsync("support");
        await EnrolAsync(host);
        using var scope = host.Services.CreateScope();
        foreach (var filter in new IAsyncResourceFilter[]
                 {
                     scope.ServiceProvider.GetRequiredService<RequireTwoFactorFilter>(),
                     scope.ServiceProvider.GetRequiredService<EnforceRoutePermissionsFilter>(),
                 })
        {
            // An action of Escalated's with no address and no policy of its own.
            var action = new ControllerActionDescriptor
            {
                ControllerTypeInfo = typeof(AgentPanelController).GetTypeInfo(),
                MethodInfo = typeof(object).GetMethod(nameof(ToString))!,
            };
            var http = new DefaultHttpContext
            {
                RequestServices = scope.ServiceProvider,
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "1") }, "Test")),
            };
            var context = new ResourceExecutingContext(new ActionContext(http, new RouteData(), action),
                new List<IFilterMetadata>(), new List<IValueProviderFactory>());

            await filter.OnResourceExecutionAsync(context, () => throw new InvalidOperationException("It was let through."));

            Assert.NotNull(context.Result);
        }
    }

    /// <summary>A ticket area of the host's own: the base class has no route, so the host gives it one.</summary>
    private class HostTicketsController(TicketPageServices services) : TicketPageControllerBase(services)
    {
        protected override string Area => "agent";
        protected override string IndexComponent => "Host/Index";
        protected override string ShowComponent => "Host/Show";

        [HttpGet("extra")]
        public IActionResult Extra() => Ok();
    }

    [Route("helpdesk/agent")]
    private sealed class PrefixedTicketsController(TicketPageServices services) : HostTicketsController(services);

    [Route("agent")]
    private sealed class BareTicketsController(TicketPageServices services) : HostTicketsController(services);

    /// <summary>Gives the host's controller its route, as a convention of the host's would.</summary>
    private sealed class AreaConvention(string route) : IControllerModelConvention
    {
        public void Apply(ControllerModel controller)
        {
            if (controller.ControllerType != typeof(HostTicketsController)) return;
            controller.Selectors.Single().AttributeRouteModel = new AttributeRouteModel(new RouteAttribute(route));
        }
    }

    private sealed class HostControllers(Type controller) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(controller.GetTypeInfo());
    }

    [Theory]
    [InlineData("helpdesk", typeof(PrefixedTicketsController), null)]
    [InlineData("", typeof(BareTicketsController), null)]
    [InlineData("helpdesk", typeof(HostTicketsController), "helpdesk/agent")]
    [InlineData("helpdesk", typeof(HostTicketsController), "helpdesk/admin")]
    [InlineData("", typeof(HostTicketsController), "agent")]
    [InlineData("helpdesk", typeof(HostTicketsController), "tenants/{tenant}/agent")]
    [InlineData("helpdesk", typeof(HostTicketsController), "desk")]
    public async Task AHostsTicketControllerNeedsThePermissionsOfTheTicketPages(string prefix, Type controller, string? route)
    {
        await using var host = await StartAsync(prefix, roles: new() { ["1"] = new[] { "ticket.view" } }, services: services =>
        {
            services.AddControllers().ConfigureApplicationPartManager(parts => parts.FeatureProviders.Add(new HostControllers(controller)));
            if (route is not null) services.Configure<MvcOptions>(mvc => mvc.Conventions.Add(new AreaConvention(route)));
        });

        var answers = (await AnswersAsync(host, controller)).Select(a => (a.Item3, a.Item2.ActionName, a.Item4)).ToList();

        Assert.True(answers.Count > 10, $"only {answers.Count} endpoints found");
        Assert.Equal(Reached, answers.Single(a => a.ActionName == "Index").Item3);
        Assert.Equal(Reached, answers.Single(a => a.ActionName == "Show").Item3);
        // An action of the host's own has no permission mapped.
        Assert.Equal(403, answers.Single(a => a.ActionName == "Extra").Item3);
        Assert.Equal(403, answers.Single(a => a.ActionName == "Assign").Item3);
        Assert.Equal(403, answers.Single(a => a.ActionName == "Reply").Item3);

        await host.SeedAsync(async db =>
        {
            db.RolePermissions.AddRange(db.Permissions.Where(p => p.Slug != "ticket.view").Select(p => p.Id).ToList()
                .Select(id => new RolePermission { RoleId = db.Roles.Single(r => r.Slug == "test-1").Id, PermissionId = id }));
            await db.SaveChangesAsync();
        });
        var refused = (await AnswersAsync(host, controller)).Where(a => a.Item4 == 403).Select(a => a.Item2.ActionName);
        Assert.Equal(new[] { "Extra" }, refused);
    }

    /// <summary>
    /// The staff API takes a token, and a browser's sign-in says nothing about it. With a real one,
    /// the permissions of its owner decide, not those of the user signed in to the browser.
    /// </summary>
    [Theory]
    [MemberData(nameof(Prefixes))]
    public async Task RolesAndPermissions_GuardTheStaffApiForATokensOwner(string prefix)
    {
        var all = PermissionSeeder.Permissions.Select(p => p.Slug).ToArray();
        foreach (var (on, owner, browser, expected) in new[]
                 {
                     (true, Array.Empty<string>(), all, 403),
                     (true, all, Array.Empty<string>(), Reached),
                     (false, Array.Empty<string>(), Array.Empty<string>(), Reached),
                 })
        {
            await using var host = await StartAsync(prefix, on, new() { ["1"] = browser, ["2"] = owner });
            await host.SeedAsync(async db =>
            {
                db.ApiTokens.Add(new ApiToken
                {
                    TokenableId = 2,
                    TokenableType = "User",
                    Name = "cli",
                    Abilities = """["agent","admin"]""",
                    TokenHash = ApiTokenAuthMiddleware.ComputeSha256("staff-token"),
                });
                await db.SaveChangesAsync();
            });

            var answers = (await AnswersAsync(host, typeof(StaffController), "staff-token"))
                .Select(a => (Name: $"{a.Item3} {a.Item1.RoutePattern.RawText} ({Name(a.Item2)})", Action: a.Item2.ActionName, Status: a.Item4)).ToList();

            // A token is validated for its owner whatever they may do.
            Assert.True(answers.Count > 10, $"only {answers.Count} staff API endpoints found");
            Assert.DoesNotContain(answers, a => a.Status != (a.Action == nameof(StaffController.Validate) ? Reached : expected));
        }
    }

    /// <summary>Whether the endpoint is for staff, from its policy. Anything not open to customers or guests is.</summary>
    private static bool IsStaff(RouteEndpoint endpoint, ControllerActionDescriptor action)
    {
        // Consent for a browser extension sends a guest to the host's sign-in itself.
        if (action.ControllerTypeInfo == typeof(BrowserExtensionsController)) return true;
        return endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null
            && endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().All(a => a.Policy != EscalatedPolicies.Customer);
    }

    private static string Name(ControllerActionDescriptor action) => action.ControllerName + "." + action.ActionName;

    private static async Task<EscalatedTestHost> StartAsync(
        string prefix, bool rolesPermissions = true, Dictionary<string, string[]>? roles = null, Action<IServiceCollection>? services = null)
    {
        var host = await EscalatedTestHost.StartAsync(
            options =>
            {
                options.Ui.Enabled = true;
                options.EnableNewsletters = true;
                options.Ui.Embed.Enabled = prefix == Embedded;
                if (prefix != HostConvention) options.RoutePrefix = prefix == Embedded ? "helpdesk" : prefix;
                options.Access.TwoFactor = options.Access.Sso = true;
                options.Access.RolesPermissions = rolesPermissions;
            },
            collection =>
            {
                collection.Configure<MvcOptions>(mvc =>
                {
                    // After Escalated's guards, before the filters of a controller and the action.
                    mvc.Filters.Add(new ReachedFilter());
                    if (prefix == HostConvention) mvc.Conventions.Add(new MountedConvention());
                });
                services?.Invoke(collection);
            },
            app => app.Use((context, next) =>
            {
                // Straight to one endpoint, so that no address is shadowed by another.
                if (context.Request.Headers.TryGetValue("X-Test-Endpoint", out var index))
                {
                    context.SetEndpoint(app.Services.GetRequiredService<EndpointDataSource>().Endpoints[int.Parse(index!)]);
                }

                return next(context);
            }));
        foreach (var user in new[] { "1" }.Union(roles?.Keys.ToArray() ?? Array.Empty<string>()))
        {
            await host.GrantRoleAsync(user, "escalated-admin");
            await host.GrantRoleAsync(user, "escalated-agent");
        }

        if (roles is null) return host;
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PermissionSeeder>().SeedAsync();
        foreach (var (user, slugs) in roles)
        {
            await host.GrantRoleAsync(user, "test-" + user);
            await host.SeedAsync(async db =>
            {
                var role = db.Roles.Single(r => r.Slug == "test-" + user);
                db.RolePermissions.AddRange(db.Permissions.Where(p => slugs.Contains(p.Slug)).Select(p => p.Id).ToList()
                    .Select(id => new RolePermission { RoleId = role.Id, PermissionId = id }));
                await db.SaveChangesAsync();
            });
        }

        return host;
    }

    private static async Task EnrolAsync(EscalatedTestHost host)
    {
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<TwoFactorService>();
        var setup = await service.SetupAsync("1", "1");
        var secret = System.Text.RegularExpressions.Regex.Match(setup.QrUri, "secret=([A-Z2-7]+)").Groups[1].Value;
        Assert.NotNull(await service.ConfirmAsync("1", TwoFactorService.CodeAt(secret, DateTime.UtcNow)));
    }

    private static async Task<List<(RouteEndpoint, ControllerActionDescriptor, string, int)>> AnswersAsync(
        EscalatedTestHost host, Type? controller = null, string? token = null)
    {
        var client = host.ClientFor("1");
        var answers = new List<(RouteEndpoint, ControllerActionDescriptor, string, int)>();
        var endpoints = host.Services.GetRequiredService<EndpointDataSource>().Endpoints;
        for (var i = 0; i < endpoints.Count; i++)
        {
            if (endpoints[i] is not RouteEndpoint endpoint
                || endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is not { } action
                || (controller is null
                    ? action.ControllerTypeInfo.Assembly != typeof(EscalatedDbContext).Assembly
                    : action.ControllerTypeInfo != controller))
            {
                continue;
            }

            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Where(m => m != "OPTIONS"))
            {
                var request = new HttpRequestMessage(new HttpMethod(method), "/any");
                request.Headers.Add("X-Test-Endpoint", i.ToString());
                if (token is not null) request.Headers.Authorization = new("Bearer", token);
                answers.Add((endpoint, action, method, (int)(await client.SendAsync(request)).StatusCode));
            }
        }

        return answers;
    }

    private sealed class ReachedFilter : IResourceFilter, IOrderedFilter
    {
        public int Order => -500;

        public void OnResourceExecuting(ResourceExecutingContext context) => context.Result = new StatusCodeResult(Reached);

        public void OnResourceExecuted(ResourceExecutedContext context)
        {
        }
    }

    private sealed class MountedConvention : IControllerModelConvention
    {
        public void Apply(ControllerModel controller)
        {
            foreach (var selector in controller.Selectors.Where(s => s.AttributeRouteModel is not null))
            {
                selector.AttributeRouteModel = AttributeRouteModel.CombineAttributeRouteModel(
                    new AttributeRouteModel(new RouteAttribute("tenants/{tenant}")), selector.AttributeRouteModel);
            }
        }
    }
}
