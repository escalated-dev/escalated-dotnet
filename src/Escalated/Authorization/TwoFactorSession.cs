using Escalated.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Escalated.Authorization;

/// <summary>
/// Which user has passed the two-factor challenge in this browser session (ADR
/// 2026-10-29-configurable-access-features). Kept in a data-protected, HTTP-only session cookie
/// holding the user id, so a pass for one user does not count for another and the host needs no
/// session middleware (as <see cref="Ui.UiFlash"/>).
///
/// <para>Every new login is challenged again: a cookie-authentication sign-in or sign-out on any
/// scheme clears the mark (Escalated hooks <see cref="CookieAuthenticationEvents"/>), as Laravel
/// clears it on its <c>Login</c> and <c>Logout</c> events. A host that signs users in some other
/// way calls <see cref="Forget"/> on login.</para>
/// </summary>
public static class TwoFactorSession
{
    public const string CookieName = "escalated_two_factor";
    public const string IntendedCookieName = "escalated_two_factor_intended";
    private const string Purpose = "Escalated.TwoFactor.Session";

    public static bool Passed(HttpContext context, string? userId)
    {
        if (userId is null || !context.Request.Cookies.TryGetValue(CookieName, out var cookie) || string.IsNullOrEmpty(cookie))
        {
            return false;
        }

        try
        {
            return Protector(context).Unprotect(cookie) == "passed:" + userId;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// What a staff user still has to do in this session: <c>challenge</c>, <c>enrol</c>, or null for
    /// nothing. API token requests are not challenged.
    /// </summary>
    public static async Task<string?> PendingAsync(HttpContext context, TwoFactorService twoFactor, string userId, CancellationToken ct = default)
    {
        if (!twoFactor.Enabled || context.Items.ContainsKey("EscalatedApiToken"))
        {
            return null;
        }

        if (await twoFactor.ConfirmedForAsync(userId, ct) is not null)
        {
            return Passed(context, userId) ? null : "challenge";
        }

        return await twoFactor.RequiredAsync(ct) ? "enrol" : null;
    }

    public static void MarkPassed(HttpContext context, string userId) =>
        context.Response.Cookies.Append(CookieName, Protector(context).Protect("passed:" + userId), Options(context));

    /// <summary>Clears the mark, so the next admin or agent page challenges again.</summary>
    public static void Forget(HttpContext context)
    {
        if (!context.Response.HasStarted)
        {
            context.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/" });
        }
    }

    public static void RememberIntended(HttpContext context, string url) =>
        context.Response.Cookies.Append(IntendedCookieName, url, Options(context));

    /// <summary>The page asked for before the challenge, once; only a local path.</summary>
    public static string? TakeIntended(HttpContext context)
    {
        if (!context.Request.Cookies.TryGetValue(IntendedCookieName, out var url))
        {
            return null;
        }

        context.Response.Cookies.Delete(IntendedCookieName, new CookieOptions { Path = "/" });
        return url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal) && !url.StartsWith("/\\", StringComparison.Ordinal)
            ? url
            : null;
    }

    /// <summary>The path of the challenge page, from its route: a custom <c>RoutePrefix</c> does not move it.</summary>
    internal static string ChallengePath(HttpContext context) => PagePath(context, nameof(Controllers.Ui.TwoFactorPageController.Challenge), "/two-factor/challenge");

    /// <summary>The path of the page where a user sets up two-factor, from its route.</summary>
    internal static string EnrolmentPath(HttpContext context) => PagePath(context, nameof(Controllers.Ui.TwoFactorPageController.Index), "/admin/settings/two-factor");

    private static string PagePath(HttpContext context, string action, string path) =>
        context.RequestServices.GetRequiredService<LinkGenerator>().GetPathByAction(context, action, "TwoFactorPage", new { area = "" })
        ?? context.Request.PathBase + "/support" + path; // a host without endpoint routing

    private static CookieOptions Options(HttpContext context) => new()
    {
        Path = "/",
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = context.Request.IsHttps,
    };

    private static IDataProtector Protector(HttpContext context) =>
        context.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose);
}

/// <summary>Clears the two-factor mark whenever a cookie-authentication scheme signs someone in or out.</summary>
internal sealed class TwoFactorCookieEvents : IPostConfigureOptions<CookieAuthenticationOptions>
{
    public void PostConfigure(string? name, CookieAuthenticationOptions options)
    {
        var signedIn = options.Events.OnSignedIn;
        options.Events.OnSignedIn = async context =>
        {
            TwoFactorSession.Forget(context.HttpContext);
            await signedIn(context);
        };
        var signingOut = options.Events.OnSigningOut;
        options.Events.OnSigningOut = async context =>
        {
            TwoFactorSession.Forget(context.HttpContext);
            await signingOut(context);
        };
    }
}

/// <summary>
/// The challenge between the host's login and the admin and agent pages, newsletters and plugin endpoints, Laravel's
/// <c>RequireTwoFactor</c>. While two-factor is on, after the host's authorization:
/// a user with a confirmed enrolment who has not passed the challenge is sent to
/// <c>{prefix}/two-factor/challenge</c>; while two-factor is required, a staff user without one
/// is sent to enrol and reaches nothing but the enrolment routes. A page visit is redirected
/// (a GET remembered, to return to); a JSON client gets 403 with <c>two_factor_required: true</c>.
/// API token requests are not challenged.
/// </summary>
public sealed class RequireTwoFactorFilter : Microsoft.AspNetCore.Mvc.Filters.IAsyncResourceFilter
{
    private const string PluginEndpoints = "/P/api/plugins";
    private static readonly string[] Guarded = { "/P/admin", "/P/agent", "/admin/newsletters", PluginEndpoints };

    private readonly TwoFactorService _twoFactor;
    private readonly IOptions<Configuration.EscalatedOptions> _options;

    public RequireTwoFactorFilter(TwoFactorService twoFactor, IOptions<Configuration.EscalatedOptions> options)
    {
        _twoFactor = twoFactor;
        _options = options;
    }

    public async Task OnResourceExecutionAsync(Microsoft.AspNetCore.Mvc.Filters.ResourceExecutingContext context,
        Microsoft.AspNetCore.Mvc.Filters.ResourceExecutionDelegate next)
    {
        var template = RoutePermissions.Template(context.ActionDescriptor, _options.Value.RoutePrefix);
        var http = context.HttpContext;
        var userId = EscalatedUser.ResolveId(http.User, _options.Value);
        if (userId is null || !Guards(context.ActionDescriptor, template))
        {
            await next();
            return;
        }

        // Only scripts call a plugin endpoint: they are told, never redirected.
        var script = template is not null && RoutePermissions.Under(template, PluginEndpoints);
        switch (await TwoFactorSession.PendingAsync(http, _twoFactor, userId, http.RequestAborted))
        {
            case "challenge":
                context.Result = Refusal(http, "challenge", script);
                return;
            case "enrol" when template is null || !RoutePermissions.Under(template, "/P/admin/settings/two-factor"):
                context.Result = Refusal(http, "enrol", script);
                return;
        }

        await next();
    }

    /// <summary>
    /// Every staff action of Escalated's but the staff API, which takes a token and has no browser
    /// session; and the host's own actions at a guarded address.
    /// </summary>
    private static bool Guards(Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor action, string? template) =>
        (template is not null && Guarded.Any(prefix => RoutePermissions.Under(template, prefix)))
        || (RoutePermissions.IsOwn(action) && RoutePermissions.IsStaffAction(action, template)
            && !(template is not null && RoutePermissions.Under(template, "/P/api/v1")));

    /// <summary>
    /// The answer to a staff request with a <paramref name="pending"/> step
    /// (<see cref="TwoFactorSession.PendingAsync"/>): 403 for a script or JSON client, else a redirect to that step.
    /// </summary>
    internal static Microsoft.AspNetCore.Mvc.IActionResult Refusal(HttpContext http, string pending, bool script = false)
    {
        var (location, message) = pending == "challenge"
            ? (TwoFactorSession.ChallengePath(http), "Two-factor authentication is required.")
            : (TwoFactorSession.EnrolmentPath(http), "Set up two-factor authentication to continue.");
        var request = http.Request;
        var json = script || !Ui.InertiaHeaders.IsInertia(request)
            && request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase);
        if (json)
        {
            return new Microsoft.AspNetCore.Mvc.ObjectResult(new { message, two_factor_required = true }) { StatusCode = 403 };
        }

        var get = HttpMethods.IsGet(request.Method);
        if (get)
        {
            TwoFactorSession.RememberIntended(http, request.PathBase + request.Path + request.QueryString);
        }

        http.Response.Headers.Location = location;
        return new Microsoft.AspNetCore.Mvc.StatusCodeResult(get ? StatusCodes.Status302Found : StatusCodes.Status303SeeOther);
    }
}
