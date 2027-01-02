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

    /// <summary>A ticket area of the host's own: the base class has no route, so the host names it.</summary>
    [Route("helpdesk/agent")]
    private sealed class HostTicketsController(TicketPageServices services) : TicketPageControllerBase(services)
    {
        protected override string Area => "agent";
        protected override string IndexComponent => "Host/Index";
        protected override string ShowComponent => "Host/Show";
    }

    [Fact]
    public void AHostsControllerKeepsItsOwnRouteWhenItsBaseDeclaresNone()
    {
        var action = new ControllerActionDescriptor
        {
            ControllerTypeInfo = typeof(HostTicketsController).GetTypeInfo(),
            MethodInfo = typeof(HostTicketsController).GetMethod("Index")!,
            AttributeRouteInfo = new() { Template = "helpdesk/agent/tickets" },
            EndpointMetadata = new List<object>(),
        };

        var template = RoutePermissions.Template(action, "helpdesk");

        Assert.Equal("/P/agent/tickets", template);
        Assert.Equal(new[] { "ticket.view" }, RoutePermissions.Mapped("GET", template!));
    }

    /// <summary>
    /// The staff API takes a token, and a browser's sign-in says nothing about it. With a real one,
    /// the permissions of its owner decide.
    /// </summary>
    [Theory]
    [MemberData(nameof(Prefixes))]
    public async Task RolesAndPermissions_GuardTheStaffApiForATokensOwner(string prefix)
    {
        foreach (var on in new[] { true, false })
        {
            await using var host = await StartAsync(prefix, rolesPermissions: on);
            await host.SeedAsync(async db =>
            {
                db.ApiTokens.Add(new ApiToken
                {
                    TokenableId = 1,
                    TokenableType = "User",
                    Name = "cli",
                    Abilities = """["agent","admin"]""",
                    TokenHash = ApiTokenAuthMiddleware.ComputeSha256("staff-token"),
                });
                await db.SaveChangesAsync();
            });

            var answers = (await AnswersAsync(host, typeof(StaffController), "staff-token"))
                .Select(a => (Name: $"{a.Item3} {a.Item1.RoutePattern.RawText} ({Name(a.Item2)})", Action: a.Item2.ActionName, Status: a.Item4)).ToList();

            // A token is validated for its owner whatever they may do. Without the switch every token passes.
            Assert.True(answers.Count > 10, $"only {answers.Count} staff API endpoints found");
            Assert.Empty(answers.Where(a => a.Status != (on && a.Action != nameof(StaffController.Validate) ? 403 : Reached)));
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

    private static async Task<EscalatedTestHost> StartAsync(string prefix, bool rolesPermissions = true)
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
            services => services.Configure<MvcOptions>(mvc =>
            {
                // After Escalated's guards, before the filters of a controller and the action.
                mvc.Filters.Add(new ReachedFilter());
                if (prefix == HostConvention) mvc.Conventions.Add(new MountedConvention());
            }),
            app => app.Use((context, next) =>
            {
                // Straight to one endpoint, so that no address is shadowed by another.
                if (context.Request.Headers.TryGetValue("X-Test-Endpoint", out var index))
                {
                    context.SetEndpoint(app.Services.GetRequiredService<EndpointDataSource>().Endpoints[int.Parse(index!)]);
                }

                return next(context);
            }));
        await host.GrantRoleAsync("1", "escalated-admin");
        await host.GrantRoleAsync("1", "escalated-agent");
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
                || action.ControllerTypeInfo.Assembly != typeof(EscalatedDbContext).Assembly
                || (controller is not null && action.ControllerTypeInfo != controller))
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
