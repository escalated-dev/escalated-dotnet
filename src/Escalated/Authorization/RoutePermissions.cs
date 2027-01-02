using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Escalated.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Routing;

namespace Escalated.Authorization;

/// <summary>
/// The permission each admin, agent and staff API route requires while roles &amp; permissions is
/// enforced (ADR 2026-10-29-configurable-access-features): escalated-laravel's
/// <c>src/Support/RoutePermissions.php</c>, keyed by HTTP method and route template instead of a
/// route name.
///
/// <para>Templates are compared with the route prefix written <c>/P</c> (so
/// <c>support/admin/tickets/{id:int}</c> is <c>/P/admin/tickets/{id:int}</c>). Entries are tried in
/// order and the first match wins. In a pattern <c>*</c> is one segment (a parameter such as
/// <c>{id:int}</c> is one), <c>**</c> any number, and <c>{a,b}</c> either word. A staff route that
/// matches nothing is refused, and a test enumerates the endpoint table so a new route cannot ship
/// without an entry.</para>
///
/// <para>Every slug is one escalated-laravel's <c>PermissionSeeder</c> seeds. An empty list means
/// "staff, no particular permission": personal screens, and plugin pages and endpoints, which the
/// plugin guards with its own capability.</para>
/// </summary>
public static partial class RoutePermissions
{
    public sealed record Entry(string Methods, string Pattern, string[] Slugs);

    /// <summary>Statuses whose change needs <c>ticket.close</c> as well as <c>ticket.edit</c>.</summary>
    public static readonly HashSet<string> ClosingStatuses = new(StringComparer.Ordinal) { "resolved", "closed", "reopened" };

    /// <summary>Bulk actions and the permission each needs.</summary>
    public static readonly Dictionary<string, string[]> BulkActions = new(StringComparer.Ordinal)
    {
        ["status"] = new[] { "ticket.edit" },
        ["priority"] = new[] { "ticket.edit" },
        ["assign"] = new[] { "ticket.assign" },
        ["tags"] = new[] { "ticket.edit" },
        ["department"] = new[] { "ticket.edit" },
        ["delete"] = new[] { "ticket.delete" },
        ["close"] = new[] { "ticket.edit", "ticket.close" },
        ["resolve"] = new[] { "ticket.edit", "ticket.close" },
        ["change_priority"] = new[] { "ticket.edit" },
    };

    /// <summary>The template prefixes whose routes are staff routes, and so must be mapped.</summary>
    public static readonly string[] StaffPrefixes = { "/P/admin", "/P/agent", "/P/api", "/admin/newsletters" };

    private static readonly ConcurrentDictionary<string, Regex> Compiled = new();

    public static IReadOnlyList<Entry> Entries { get; } = Build();

    /// <summary>
    /// A route template as the map reads it: leading slash, the route prefix written <c>/P</c>.
    /// Null for an action without an attribute route.
    /// </summary>
    public static string? Template(string? template, string routePrefix)
    {
        if (template is null)
        {
            return null;
        }

        var path = "/" + template.Trim('/');
        var prefix = "/" + routePrefix.Trim('/');
        if (path.Equals(prefix, StringComparison.OrdinalIgnoreCase) || path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
        {
            path = "/P" + path[prefix.Length..];
        }

        return path;
    }

    /// <summary>
    /// The template of an action as the map reads it. For an action of Escalated's it is the one its
    /// controller declares, so the same entries, feature switches and two-factor rules apply at
    /// whatever address it answers: under a <c>RoutePrefix</c> or not, in an embedded admin (ADR
    /// 2026-11-05-embeddable-admin), or moved by a convention of the host. An action of the host is
    /// read from its address. On a controller of the host's whose base class leaves the route to it,
    /// however the host gives it, see <see cref="InHostArea"/>. Null when there is no template; see
    /// <see cref="IsStaffAction"/>.
    /// </summary>
    public static string? Template(ActionDescriptor action, string routePrefix)
    {
        var embedded = action.EndpointMetadata?.OfType<EscalatedEmbeddedAdminMetadata>().FirstOrDefault();
        var address = Template(embedded?.StandaloneTemplate ?? action.AttributeRouteInfo?.Template, routePrefix);
        if (OwnController(action) is not { } controller)
        {
            return address;
        }

        var declared = Declared.GetValue(action, _ => new DeclaredTemplate(DeclaredBy((ControllerActionDescriptor)action, controller))).Value;
        return LeavesRouteToHost((ControllerActionDescriptor)action, controller)
            ? InHostArea((ControllerActionDescriptor)action, address, declared)
            : declared;
    }

    /// <summary>
    /// An action on a controller of the host's whose base class has no route of its own. One that the
    /// base class declares needs the same permission in any area: the one its address ends with, or the
    /// agent's when the host calls its area something else. One the host adds is read from its address.
    /// </summary>
    private static string? InHostArea(ControllerActionDescriptor action, string? address, string? declared)
    {
        if (action.MethodInfo.GetBaseDefinition().DeclaringType?.Assembly != typeof(RoutePermissions).Assembly || declared is null)
        {
            // Without a route prefix, /agent and /admin are where the prefix would be.
            return address is not null && (Under(address, "/agent") || Under(address, "/admin")) ? "/P" + address : address;
        }

        var admin = address is not null && address.EndsWith("/admin" + declared, StringComparison.OrdinalIgnoreCase);
        return (admin ? "/P/admin" : "/P/agent") + declared;
    }

    private sealed record DeclaredTemplate(string? Value);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ActionDescriptor, DeclaredTemplate> Declared = new();

    /// <summary>Whether the action is Escalated's, or the host's on a controller that derives from one of them.</summary>
    internal static bool IsOwn(ActionDescriptor action) => OwnController(action) is not null;

    /// <summary>The controller of Escalated's that the action is on, or that the host's controller derives from.</summary>
    private static Type? OwnController(ActionDescriptor action)
    {
        for (Type? type = (action as ControllerActionDescriptor)?.ControllerTypeInfo; type is not null; type = type.BaseType)
        {
            if (type.Assembly == typeof(RoutePermissions).Assembly)
            {
                return type;
            }
        }

        return null;
    }

    /// <summary>Only the ticket pages do: their addresses start at the area the deriving class is for.</summary>
    private static bool LeavesRouteToHost(ControllerActionDescriptor action, Type controller) =>
        controller == typeof(Controllers.Ui.TicketPageControllerBase) && action.ControllerTypeInfo != controller;

    private static string? DeclaredBy(ControllerActionDescriptor action, Type controller)
    {
        static List<string?> Templates(System.Reflection.MemberInfo member) =>
            member.GetCustomAttributes(inherit: true).OfType<IRouteTemplateProvider>().Select(route => route.Template).ToList();

        var templates = Templates(controller).DefaultIfEmpty()
            .SelectMany(_ => Templates(action.MethodInfo), (area, route) => AttributeRouteModel.CombineTemplates(area, route))
            .OfType<string>()
            .Select(template => Template(template, EscalatedRoutePrefixConvention.DefaultPrefix)!)
            .ToList();

        // An action with more than one address: the one whose end this is.
        var address = "/" + action.AttributeRouteInfo?.Template;
        return templates.FirstOrDefault(template => address.EndsWith(template.StartsWith("/P/", StringComparison.Ordinal) ? template[2..] : template, StringComparison.OrdinalIgnoreCase))
            ?? templates.FirstOrDefault();
    }

    /// <summary>
    /// Whether the action, with its <see cref="Template(ActionDescriptor, string)"/>, is for staff. An
    /// action of Escalated's is, unless it is open to guests or customers or is the two-factor challenge.
    /// </summary>
    internal static bool IsStaffAction(ActionDescriptor action, string? template)
    {
        if (template is not null && IsStaffRoute(template))
        {
            return true;
        }

        return IsOwn(action)
            && !(template is not null && Under(template, "/P/two-factor"))
            && !action.EndpointMetadata.OfType<IAllowAnonymous>().Any()
            && !action.EndpointMetadata.OfType<IAuthorizeData>().Any(data => data.Policy == EscalatedPolicies.Customer);
    }

    /// <summary>Whether the template is a staff route: admin, agent, the staff API, newsletters.</summary>
    public static bool IsStaffRoute(string template)
    {
        // The mobile customer and guest APIs and the host-auth endpoints are not staff routes.
        if (template.StartsWith("/P/api/v1/mobile", StringComparison.Ordinal)
            || template.StartsWith("/P/api/v1/auth", StringComparison.Ordinal))
        {
            return false;
        }

        return StaffPrefixes.Any(prefix => Under(template, prefix));
    }

    /// <summary>Whether the template is the prefix or below it: <c>/a/b</c> is not above <c>/a/b-c</c>.</summary>
    internal static bool Under(string template, string prefix) =>
        template == prefix || template.StartsWith(prefix + "/", StringComparison.Ordinal);

    /// <summary>The slugs a route needs before looking at the body, or null when it is unmapped.</summary>
    public static List<string>? Mapped(string method, string template)
    {
        var verb = method.Equals("HEAD", StringComparison.OrdinalIgnoreCase) ? "GET" : method.ToUpperInvariant();
        foreach (var entry in Entries)
        {
            if (entry.Methods != "*" && !entry.Methods.Split('|').Contains(verb))
            {
                continue;
            }

            if (Regex(entry.Pattern).IsMatch(template))
            {
                return entry.Slugs.ToList();
            }
        }

        return null;
    }

    /// <summary>Whether part of what the route needs is decided by the request body.</summary>
    public static bool DecidedByBody(string template, List<string> mapped) =>
        mapped.Contains("ticket.edit") || template.EndsWith("/bulk", StringComparison.Ordinal)
        || template.EndsWith("/replies", StringComparison.Ordinal) || template.EndsWith("/reply", StringComparison.Ordinal);

    /// <summary>
    /// The slugs a request needs, or null when unmapped (the caller refuses it). A status change to
    /// resolved/closed/reopened also needs <c>ticket.close</c>; a bulk action needs its own
    /// permission; a reply marked internal needs <c>reply.create_internal</c>.
    /// </summary>
    public static List<string>? Required(string method, string template, IReadOnlyDictionary<string, string?> input) =>
        Required(method, template, (IEnumerable<KeyValuePair<string, string?>>)input);

    /// <summary>
    /// As above, for a name sent more than once: every value counts. Names match in any letter case,
    /// as model binding matches them.
    /// </summary>
    internal static List<string>? Required(string method, string template, IEnumerable<KeyValuePair<string, string?>> input)
    {
        var required = Mapped(method, template);
        if (required is null)
        {
            return null;
        }

        var values = input.ToLookup(v => v.Key, v => v.Value, StringComparer.OrdinalIgnoreCase);
        if (template.EndsWith("/bulk", StringComparison.Ordinal))
        {
            var actions = values["action"].OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var action in actions)
            {
                if (BulkActions.TryGetValue(action, out var slugs)) required.AddRange(slugs);
            }

            if (actions.Contains("status") && values["value"].Any(v => Closing(v).Any())) required.Add("ticket.close");
        }
        else if (template.EndsWith("/replies", StringComparison.Ordinal) || template.EndsWith("/reply", StringComparison.Ordinal))
        {
            if (InternalFlags.Any(name => values[name].Any(v => Truthy(v?.Trim()))))
            {
                // Instead of reply.create only where the action is sure to make it a note: the routes by
                // reference read exactly this name. The others post a public reply whatever the flag.
                var flags = input.Where(v => v.Key == "is_internal_note").ToList();
                if (template.Contains("/{reference", StringComparison.Ordinal) && flags.Count > 0 && flags.All(v => Truthy(v.Value)))
                    required.Clear();
                required.Add("reply.create_internal");
            }
        }
        else if (required.Contains("ticket.edit"))
        {
            required.AddRange(values["status"].SelectMany(Closing));
        }

        return required.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>The slug one action of a macro needs: the one its own route needs.</summary>
    public static string ForMacroAction(string? type, string? value) => type switch
    {
        "status" when Closing(value).Any() => "ticket.close",
        "reply" => "reply.create",
        "note" => "reply.create_internal",
        "assign" => "ticket.assign",
        _ => "ticket.edit",
    };

    private static IEnumerable<string> Closing(string? status) =>
        status is not null && ClosingStatuses.Contains(status.Trim().ToLowerInvariant()) ? new[] { "ticket.close" } : Array.Empty<string>();

    private static readonly string[] InternalFlags = { "is_internal_note", "isInternalNote", "is_internal", "isInternal", "internal" };

    private static bool Truthy(string? value) => value?.ToLowerInvariant() is "1" or "true" or "on" or "yes";

    internal static Regex Regex(string pattern) => Compiled.GetOrAdd(pattern, Compile);

    private static Regex Compile(string pattern)
    {
        var source = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
            {
                source.Append(".+");
                i++;
            }
            else if (c == '*')
            {
                source.Append("[^/]+");
            }
            else if (c == '{')
            {
                var end = pattern.IndexOf('}', i);
                source.Append("(?:").Append(string.Join("|", pattern[(i + 1)..end].Split(',').Select(System.Text.RegularExpressions.Regex.Escape))).Append(')');
                i = end;
            }
            else
            {
                source.Append(System.Text.RegularExpressions.Regex.Escape(c.ToString()));
            }
        }

        return new Regex(source.Append('$').ToString(), RegexOptions.CultureInvariant);
    }

    private static Entry E(string methods, string pattern, params string[] slugs) => new(methods, pattern, slugs);

    /// <summary>Index and reads need <c>{group}.view</c>; the forms and every write <c>{group}.manage</c>.</summary>
    private static IEnumerable<Entry> Resource(string basePath, string group)
    {
        var view = group + ".view";
        var manage = group + ".manage";
        yield return E("GET", basePath + "/create", manage);
        yield return E("GET", basePath + "/*/edit", manage);
        yield return E("GET", basePath, view);
        yield return E("GET", basePath + "/**", view);
        yield return E("*", basePath, manage);
        yield return E("*", basePath + "/**", manage);
    }
}
