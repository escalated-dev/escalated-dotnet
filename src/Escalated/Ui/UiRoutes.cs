using Escalated.Controllers.Ui;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Escalated.Ui;

/// <summary>
/// The named routes the shared pages pass to <c>route(name, params)</c>, with
/// escalated-laravel's names and paths. The default root view hands them to the
/// bundled <c>window.route</c> helper, which fills <c>{placeholders}</c> in order
/// from the params and adds the rest as a query string.
///
/// <para>Paths start with <c>{prefix}</c>, replaced by <see cref="Configuration.EscalatedOptions.RoutePrefix"/>.
/// Hosts can add or replace names (<c>services.Configure&lt;UiRouteOptions&gt;</c>).
/// A page asking for a name not listed gets <c>#</c> and a console warning, not
/// an exception that would blank the screen.</para>
/// </summary>
public sealed class UiRouteOptions
{
    public Dictionary<string, string> Routes { get; } = new(UiRoutes.Defaults);
}

public static class UiRoutes
{
    public static IReadOnlyDictionary<string, string> Defaults { get; } = new Dictionary<string, string>
    {
        // Customer
        ["escalated.customer.tickets.index"] = "{prefix}",
        ["escalated.customer.tickets.create"] = "{prefix}/create",
        ["escalated.customer.tickets.store"] = "{prefix}",
        ["escalated.customer.tickets.show"] = "{prefix}/{ticket}",
        ["escalated.customer.tickets.reply"] = "{prefix}/{ticket}/reply",
        ["escalated.customer.tickets.close"] = "{prefix}/{ticket}/close",
        ["escalated.customer.tickets.reopen"] = "{prefix}/{ticket}/reopen",
        ["escalated.customer.tickets.rate"] = "{prefix}/{ticket}/rate",
        ["escalated.guest.verification"] = "{prefix}/guest/verification",
        ["escalated.guest.lookup"] = "{prefix}/guest/lookup",
        ["escalated.guest.tickets.create"] = "{prefix}/guest/create",
        ["escalated.guest.tickets.store"] = "{prefix}/guest",
        ["escalated.guest.tickets.show"] = "{prefix}/guest/{token}",
        ["escalated.guest.tickets.reply"] = "{prefix}/guest/{token}/reply",
        ["escalated.guest.tickets.rate"] = "{prefix}/guest/{token}/rate",
        ["escalated.customer.kb.index"] = "{prefix}/kb",
        ["escalated.customer.kb.show"] = "{prefix}/kb/{slug}",
        ["escalated.customer.kb.feedback"] = "{prefix}/kb/{slug}/feedback",

        // Agent
        ["escalated.agent.dashboard"] = "{prefix}/agent",
        ["escalated.agent.tickets.index"] = "{prefix}/agent/tickets",
        ["escalated.agent.tickets.bulk"] = "{prefix}/agent/tickets/bulk",
        ["escalated.agent.tickets.show"] = "{prefix}/agent/tickets/{ticket}",
        ["escalated.agent.tickets.update"] = "{prefix}/agent/tickets/{ticket}",
        ["escalated.agent.tickets.reply"] = "{prefix}/agent/tickets/{ticket}/reply",
        ["escalated.agent.tickets.note"] = "{prefix}/agent/tickets/{ticket}/note",
        ["escalated.agent.tickets.assign"] = "{prefix}/agent/tickets/{ticket}/assign",
        ["escalated.agent.tickets.status"] = "{prefix}/agent/tickets/{ticket}/status",
        ["escalated.agent.tickets.priority"] = "{prefix}/agent/tickets/{ticket}/priority",
        ["escalated.agent.tickets.tags"] = "{prefix}/agent/tickets/{ticket}/tags",
        ["escalated.agent.tickets.department"] = "{prefix}/agent/tickets/{ticket}/department",
        ["escalated.agent.tickets.macro"] = "{prefix}/agent/tickets/{ticket}/macro",
        ["escalated.agent.tickets.follow"] = "{prefix}/agent/tickets/{ticket}/follow",
        ["escalated.agent.tickets.custom-action"] = "{prefix}/agent/tickets/{ticket}/actions/{action}",
        ["escalated.agent.tickets.pin"] = "{prefix}/agent/tickets/{ticket}/replies/{reply}/pin",
        ["escalated.agent.tickets.presence"] = "{prefix}/agent/tickets/{ticket}/presence",
        ["escalated.agent.tickets.read"] = "{prefix}/agent/tickets/{ticket}/read",
        ["escalated.agent.tickets.unread"] = "{prefix}/agent/tickets/{ticket}/unread",
        // The agent panel's data (ADR 2026-11-05-agent-panel-data).
        ["escalated.agent.status"] = "{prefix}/agent/status",
        ["escalated.agent.kb.search"] = "{prefix}/agent/kb/search",
        ["escalated.agent.tickets.ai.suggest-reply"] = "{prefix}/agent/tickets/{ticket}/ai/suggest-reply",
        ["escalated.agent.tickets.ai.summarize"] = "{prefix}/agent/tickets/{ticket}/ai/summarize",
        ["escalated.agent.ai.rewrite"] = "{prefix}/agent/ai/rewrite",
        ["escalated.agent.notifications.index"] = "{prefix}/agent/notifications",
        ["escalated.agent.notifications.read"] = "{prefix}/agent/notifications/{id}/read",
        ["escalated.agent.notifications.read-all"] = "{prefix}/agent/notifications/read-all",
        ["escalated.agent.mcp.index"] = "{prefix}/agent/ai-assistants",
        ["escalated.agent.mcp.tokens.store"] = "{prefix}/agent/ai-assistants/tokens",
        ["escalated.agent.mcp.tokens.destroy"] = "{prefix}/agent/ai-assistants/tokens/{token}",

        // Admin tickets
        ["escalated.admin.tickets.index"] = "{prefix}/admin/tickets",
        ["escalated.admin.tickets.bulk"] = "{prefix}/admin/tickets/bulk",
        ["escalated.admin.tickets.show"] = "{prefix}/admin/tickets/{ticket}",
        ["escalated.admin.tickets.update"] = "{prefix}/admin/tickets/{ticket}",
        ["escalated.admin.tickets.reply"] = "{prefix}/admin/tickets/{ticket}/reply",
        ["escalated.admin.tickets.note"] = "{prefix}/admin/tickets/{ticket}/note",
        ["escalated.admin.tickets.assign"] = "{prefix}/admin/tickets/{ticket}/assign",
        ["escalated.admin.tickets.status"] = "{prefix}/admin/tickets/{ticket}/status",
        ["escalated.admin.tickets.priority"] = "{prefix}/admin/tickets/{ticket}/priority",
        ["escalated.admin.tickets.tags"] = "{prefix}/admin/tickets/{ticket}/tags",
        ["escalated.admin.tickets.department"] = "{prefix}/admin/tickets/{ticket}/department",
        ["escalated.admin.tickets.macro"] = "{prefix}/admin/tickets/{ticket}/macro",
        ["escalated.admin.tickets.follow"] = "{prefix}/admin/tickets/{ticket}/follow",
        ["escalated.admin.tickets.pin"] = "{prefix}/admin/tickets/{ticket}/replies/{reply}/pin",
        ["escalated.admin.tickets.presence"] = "{prefix}/admin/tickets/{ticket}/presence",
        ["escalated.admin.tickets.snooze"] = "{prefix}/admin/tickets/{ticket}/snooze",
        ["escalated.admin.tickets.unsnooze"] = "{prefix}/admin/tickets/{ticket}/unsnooze",
        ["escalated.admin.chat.end"] = "{prefix}/admin/chat/{session}/end",
        ["escalated.admin.plugins.index"] = "{prefix}/admin/plugins",
        ["escalated.admin.plugins.activate"] = "{prefix}/admin/plugins/{slug}/activate",
        ["escalated.admin.plugins.deactivate"] = "{prefix}/admin/plugins/{slug}/deactivate",
        ["escalated.admin.plugins.destroy"] = "{prefix}/admin/plugins/{slug}",
        ["escalated.admin.chat.transfer"] = "{prefix}/admin/chat/{session}/transfer",
        ["escalated.admin.saved-views.index"] = "{prefix}/admin/saved-views",
        ["escalated.admin.saved-views.store"] = "{prefix}/admin/saved-views",
        ["escalated.admin.saved-views.update"] = "{prefix}/admin/saved-views/{savedView}",
        ["escalated.admin.saved-views.destroy"] = "{prefix}/admin/saved-views/{savedView}",

        // Admin
        ["escalated.admin.settings"] = "{prefix}/admin/settings",
        ["escalated.admin.settings.update"] = "{prefix}/admin/settings",
        ["escalated.admin.settings.ai"] = "{prefix}/admin/settings/ai",
        ["escalated.admin.settings.ai.update"] = "{prefix}/admin/settings/ai",
        ["escalated.admin.settings.ai.usage"] = "{prefix}/admin/settings/ai/usage",
        ["escalated.admin.settings.ai.test"] = "{prefix}/admin/settings/ai/test",
        ["escalated.admin.settings.ai.models"] = "{prefix}/admin/settings/ai/models",
        ["escalated.admin.settings.ai.connections.store"] = "{prefix}/admin/settings/ai/connections",
        ["escalated.admin.settings.ai.connections.update"] = "{prefix}/admin/settings/ai/connections/{connection}",
        ["escalated.admin.settings.ai.connections.destroy"] = "{prefix}/admin/settings/ai/connections/{connection}",
        ["escalated.admin.settings.csat"] = "{prefix}/admin/settings/csat",
        ["escalated.admin.settings.csat.update"] = "{prefix}/admin/settings/csat",
        ["escalated.admin.settings.data-retention"] = "{prefix}/admin/settings/data-retention",
        ["escalated.admin.settings.data-retention.update"] = "{prefix}/admin/settings/data-retention",
        ["escalated.admin.settings.database"] = "{prefix}/admin/settings/database",
        ["escalated.admin.settings.database.test"] = "{prefix}/admin/settings/database/test",
        ["escalated.admin.settings.database.update"] = "{prefix}/admin/settings/database",
        ["escalated.admin.settings.email"] = "{prefix}/admin/settings/email",
        ["escalated.admin.settings.email.update"] = "{prefix}/admin/settings/email",
        ["escalated.admin.settings.public-tickets"] = "{prefix}/admin/settings/public-tickets",
        ["escalated.admin.settings.public-tickets.update"] = "{prefix}/admin/settings/public-tickets",
        ["escalated.admin.settings.mcp"] = "{prefix}/admin/settings/mcp",
        ["escalated.admin.settings.mcp.update"] = "{prefix}/admin/settings/mcp",
        // Two-factor enrolment and the challenge (ADR 2026-10-29-configurable-access-features).
        // TwoFactorPageController answers at /support whatever the route prefix, unless the host
        // moves it: a page gets the addresses of the registered endpoints (see TwoFactorPages).
        ["escalated.admin.two-factor.index"] = "support/admin/settings/two-factor",
        ["escalated.admin.two-factor.setup"] = "support/admin/settings/two-factor/setup",
        ["escalated.admin.two-factor.confirm"] = "support/admin/settings/two-factor/confirm",
        ["escalated.admin.two-factor.disable"] = "support/admin/settings/two-factor/disable",
        ["escalated.two-factor.challenge"] = "support/two-factor/challenge",
        ["escalated.two-factor.verify"] = "support/two-factor/challenge",
        // Single sign-on.
        ["escalated.admin.settings.sso"] = "{prefix}/admin/settings/sso",
        ["escalated.admin.settings.sso.update"] = "{prefix}/admin/settings/sso",
        ["escalated.sso.login"] = "{prefix}/sso/login",
        ["escalated.admin.departments.index"] = "{prefix}/admin/departments",
        ["escalated.admin.departments.create"] = "{prefix}/admin/departments/create",
        ["escalated.admin.departments.store"] = "{prefix}/admin/departments",
        ["escalated.admin.departments.edit"] = "{prefix}/admin/departments/{department}/edit",
        ["escalated.admin.departments.update"] = "{prefix}/admin/departments/{department}",
        ["escalated.admin.departments.destroy"] = "{prefix}/admin/departments/{department}",
        ["escalated.admin.tags.index"] = "{prefix}/admin/tags",
        ["escalated.admin.tags.store"] = "{prefix}/admin/tags",
        ["escalated.admin.tags.update"] = "{prefix}/admin/tags/{tag}",
        ["escalated.admin.tags.destroy"] = "{prefix}/admin/tags/{tag}",
        ["escalated.admin.sla-policies.index"] = "{prefix}/admin/sla-policies",
        ["escalated.admin.sla-policies.create"] = "{prefix}/admin/sla-policies/create",
        ["escalated.admin.sla-policies.store"] = "{prefix}/admin/sla-policies",
        ["escalated.admin.sla-policies.edit"] = "{prefix}/admin/sla-policies/{sla_policy}/edit",
        ["escalated.admin.sla-policies.update"] = "{prefix}/admin/sla-policies/{sla_policy}",
        ["escalated.admin.sla-policies.destroy"] = "{prefix}/admin/sla-policies/{sla_policy}",
        ["escalated.admin.escalation-rules.index"] = "{prefix}/admin/escalation-rules",
        ["escalated.admin.escalation-rules.create"] = "{prefix}/admin/escalation-rules/create",
        ["escalated.admin.escalation-rules.store"] = "{prefix}/admin/escalation-rules",
        ["escalated.admin.escalation-rules.edit"] = "{prefix}/admin/escalation-rules/{escalation_rule}/edit",
        ["escalated.admin.escalation-rules.update"] = "{prefix}/admin/escalation-rules/{escalation_rule}",
        ["escalated.admin.escalation-rules.destroy"] = "{prefix}/admin/escalation-rules/{escalation_rule}",
        ["escalated.admin.canned-responses.index"] = "{prefix}/admin/canned-responses",
        ["escalated.admin.canned-responses.store"] = "{prefix}/admin/canned-responses",
        ["escalated.admin.canned-responses.update"] = "{prefix}/admin/canned-responses/{cannedResponse}",
        ["escalated.admin.canned-responses.destroy"] = "{prefix}/admin/canned-responses/{cannedResponse}",
        ["escalated.admin.macros.index"] = "{prefix}/admin/macros",
        ["escalated.admin.macros.store"] = "{prefix}/admin/macros",
        ["escalated.admin.macros.update"] = "{prefix}/admin/macros/{macro}",
        ["escalated.admin.macros.destroy"] = "{prefix}/admin/macros/{macro}",
        ["escalated.admin.statuses.index"] = "{prefix}/admin/statuses",
        ["escalated.admin.statuses.create"] = "{prefix}/admin/statuses/create",
        ["escalated.admin.statuses.store"] = "{prefix}/admin/statuses",
        ["escalated.admin.statuses.edit"] = "{prefix}/admin/statuses/{status}/edit",
        ["escalated.admin.statuses.update"] = "{prefix}/admin/statuses/{status}",
        ["escalated.admin.statuses.destroy"] = "{prefix}/admin/statuses/{status}",
        ["escalated.admin.custom-fields.index"] = "{prefix}/admin/custom-fields",
        ["escalated.admin.custom-fields.create"] = "{prefix}/admin/custom-fields/create",
        ["escalated.admin.custom-fields.store"] = "{prefix}/admin/custom-fields",
        ["escalated.admin.custom-fields.edit"] = "{prefix}/admin/custom-fields/{custom_field}/edit",
        ["escalated.admin.custom-fields.update"] = "{prefix}/admin/custom-fields/{custom_field}",
        ["escalated.admin.custom-fields.destroy"] = "{prefix}/admin/custom-fields/{custom_field}",
        ["escalated.admin.custom-fields.reorder"] = "{prefix}/admin/custom-fields/reorder",
        ["escalated.admin.custom-objects.index"] = "{prefix}/admin/custom-objects",
        ["escalated.admin.custom-objects.create"] = "{prefix}/admin/custom-objects/create",
        ["escalated.admin.custom-objects.store"] = "{prefix}/admin/custom-objects",
        ["escalated.admin.custom-objects.edit"] = "{prefix}/admin/custom-objects/{custom_object}/edit",
        ["escalated.admin.custom-objects.update"] = "{prefix}/admin/custom-objects/{custom_object}",
        ["escalated.admin.custom-objects.destroy"] = "{prefix}/admin/custom-objects/{custom_object}",
        ["escalated.admin.custom-objects.records"] = "{prefix}/admin/custom-objects/{custom_object}/records",
        ["escalated.admin.custom-objects.records.store"] = "{prefix}/admin/custom-objects/{custom_object}/records",
        ["escalated.admin.custom-objects.records.update"] = "{prefix}/admin/custom-objects/{custom_object}/records/{record}",
        ["escalated.admin.custom-objects.records.destroy"] = "{prefix}/admin/custom-objects/{custom_object}/records/{record}",
        ["escalated.admin.webhooks.index"] = "{prefix}/admin/webhooks",
        ["escalated.admin.webhooks.create"] = "{prefix}/admin/webhooks/create",
        ["escalated.admin.webhooks.store"] = "{prefix}/admin/webhooks",
        ["escalated.admin.webhooks.edit"] = "{prefix}/admin/webhooks/{webhook}/edit",
        ["escalated.admin.webhooks.update"] = "{prefix}/admin/webhooks/{webhook}",
        ["escalated.admin.webhooks.destroy"] = "{prefix}/admin/webhooks/{webhook}",
        ["escalated.admin.webhooks.deliveries"] = "{prefix}/admin/webhooks/{webhook}/deliveries",
        ["escalated.admin.webhooks.retry"] = "{prefix}/admin/webhooks/deliveries/{delivery}/retry",
        ["escalated.admin.users.index"] = "{prefix}/admin/users",
        ["escalated.admin.users.role"] = "{prefix}/admin/users/{user}/role",
        ["escalated.admin.roles.index"] = "{prefix}/admin/roles",
        ["escalated.admin.roles.create"] = "{prefix}/admin/roles/create",
        ["escalated.admin.roles.store"] = "{prefix}/admin/roles",
        ["escalated.admin.roles.edit"] = "{prefix}/admin/roles/{role}/edit",
        ["escalated.admin.roles.update"] = "{prefix}/admin/roles/{role}",
        ["escalated.admin.roles.destroy"] = "{prefix}/admin/roles/{role}",
        ["escalated.admin.api-tokens.index"] = "{prefix}/admin/api-tokens",
        ["escalated.admin.api-tokens.store"] = "{prefix}/admin/api-tokens",
        ["escalated.admin.api-tokens.destroy"] = "{prefix}/admin/api-tokens/{id}",
        ["escalated.admin.kb-articles.index"] = "{prefix}/admin/kb-articles",
        ["escalated.admin.kb-articles.create"] = "{prefix}/admin/kb-articles/create",
        ["escalated.admin.kb-articles.store"] = "{prefix}/admin/kb-articles",
        ["escalated.admin.kb-articles.edit"] = "{prefix}/admin/kb-articles/{kb_article}/edit",
        ["escalated.admin.kb-articles.update"] = "{prefix}/admin/kb-articles/{kb_article}",
        ["escalated.admin.kb-articles.destroy"] = "{prefix}/admin/kb-articles/{kb_article}",
        ["escalated.admin.kb-categories.index"] = "{prefix}/admin/kb-categories",
        ["escalated.admin.kb-categories.store"] = "{prefix}/admin/kb-categories",
        ["escalated.admin.kb-categories.update"] = "{prefix}/admin/kb-categories/{kb_category}",
        ["escalated.admin.kb-categories.destroy"] = "{prefix}/admin/kb-categories/{kb_category}",
        ["escalated.admin.automations.index"] = "{prefix}/admin/automations",
        ["escalated.admin.automations.create"] = "{prefix}/admin/automations/create",
        ["escalated.admin.automations.store"] = "{prefix}/admin/automations",
        ["escalated.admin.automations.edit"] = "{prefix}/admin/automations/{automation}/edit",
        ["escalated.admin.automations.update"] = "{prefix}/admin/automations/{automation}",
        ["escalated.admin.automations.destroy"] = "{prefix}/admin/automations/{automation}",
        ["escalated.admin.business-hours.index"] = "{prefix}/admin/business-hours",
        ["escalated.admin.business-hours.create"] = "{prefix}/admin/business-hours/create",
        ["escalated.admin.business-hours.store"] = "{prefix}/admin/business-hours",
        ["escalated.admin.business-hours.edit"] = "{prefix}/admin/business-hours/{business_hour}/edit",
        ["escalated.admin.business-hours.update"] = "{prefix}/admin/business-hours/{business_hour}",
        ["escalated.admin.business-hours.destroy"] = "{prefix}/admin/business-hours/{business_hour}",
        ["escalated.admin.skills.index"] = "{prefix}/admin/skills",
        ["escalated.admin.skills.create"] = "{prefix}/admin/skills/create",
        ["escalated.admin.skills.store"] = "{prefix}/admin/skills",
        ["escalated.admin.skills.edit"] = "{prefix}/admin/skills/{skill}/edit",
        ["escalated.admin.skills.update"] = "{prefix}/admin/skills/{skill}",
        ["escalated.admin.skills.destroy"] = "{prefix}/admin/skills/{skill}",
        ["escalated.admin.capacity.index"] = "{prefix}/admin/capacity",
        ["escalated.admin.capacity.update"] = "{prefix}/admin/capacity/{capacity}",
        ["escalated.admin.audit-log"] = "{prefix}/admin/audit-log",
        ["escalated.admin.reports"] = "{prefix}/admin/reports",
        ["escalated.admin.reports.dashboard"] = "{prefix}/admin/reports/dashboard",
        ["escalated.admin.reports.agents"] = "{prefix}/admin/reports/agents",
        ["escalated.admin.reports.sla"] = "{prefix}/admin/reports/sla",
        ["escalated.admin.reports.csat"] = "{prefix}/admin/reports/csat",
        ["escalated.admin.reports.sla-trends"] = "{prefix}/admin/reports/sla-trends",
        ["escalated.admin.reports.frt"] = "{prefix}/admin/reports/frt",
        ["escalated.admin.reports.resolution"] = "{prefix}/admin/reports/resolution",
        ["escalated.admin.reports.response-times"] = "{prefix}/admin/reports/response-times",
        ["escalated.admin.reports.resolution-times"] = "{prefix}/admin/reports/resolution-times",
        ["escalated.admin.reports.agent-ranking"] = "{prefix}/admin/reports/agent-ranking",
        ["escalated.admin.reports.agent-detail"] = "{prefix}/admin/reports/agent/{id}/detail",
        ["escalated.admin.reports.cohorts"] = "{prefix}/admin/reports/cohorts",
        ["escalated.admin.reports.comparison"] = "{prefix}/admin/reports/comparison",
        ["escalated.admin.workflows.index"] = "{prefix}/admin/workflows",
        ["escalated.admin.workflows.create"] = "{prefix}/admin/workflows/create",
        ["escalated.admin.workflows.store"] = "{prefix}/admin/workflows",
        ["escalated.admin.workflows.edit"] = "{prefix}/admin/workflows/{workflow}",
        ["escalated.admin.workflows.update"] = "{prefix}/admin/workflows/{workflow}",
        ["escalated.admin.workflows.destroy"] = "{prefix}/admin/workflows/{workflow}",
        ["escalated.admin.workflows.toggle"] = "{prefix}/admin/workflows/{workflow}/toggle",
        ["escalated.admin.workflows.reorder"] = "{prefix}/admin/workflows/reorder",
        ["escalated.admin.workflows.logs"] = "{prefix}/admin/workflows/logs",
    };

    private static readonly Dictionary<string, string> TwoFactorPages = new()
    {
        ["escalated.admin.two-factor.index"] = nameof(TwoFactorPageController.Index),
        ["escalated.admin.two-factor.setup"] = nameof(TwoFactorPageController.Setup),
        ["escalated.admin.two-factor.confirm"] = nameof(TwoFactorPageController.Confirm),
        ["escalated.admin.two-factor.disable"] = nameof(TwoFactorPageController.Disable),
        ["escalated.two-factor.challenge"] = nameof(TwoFactorPageController.Challenge),
        ["escalated.two-factor.verify"] = nameof(TwoFactorPageController.Verify),
    };

    /// <summary>
    /// As <see cref="Resolve(IReadOnlyDictionary{string, string}, Configuration.EscalatedOptions)"/>, with the
    /// two-factor pages at the addresses of their endpoints. A name the host has set keeps the host's path.
    /// </summary>
    internal static Dictionary<string, string> Resolve(IReadOnlyDictionary<string, string> routes, Configuration.EscalatedOptions options, HttpContext context)
    {
        var resolved = Resolve(routes, options);
        var links = context.RequestServices.GetRequiredService<LinkGenerator>();
        foreach (var (name, action) in TwoFactorPages)
        {
            if (routes.TryGetValue(name, out var path) && path == Defaults[name]
                && links.GetPathByAction(context, action, "TwoFactorPage", new { area = "" }) is { } registered)
            {
                resolved[name] = registered;
            }
        }

        return resolved;
    }

    /// <summary>
    /// The routes with <c>{prefix}</c> filled in, as absolute paths, following the admin while it
    /// is embedded (ADR 2026-11-05-embeddable-admin): every <c>escalated.admin.*</c> name under
    /// <c>{prefix}/admin</c> points under the embed prefix instead (two-factor enrolment stays).
    /// </summary>
    public static Dictionary<string, string> Resolve(IReadOnlyDictionary<string, string> routes, Configuration.EscalatedOptions options)
    {
        var resolved = Resolve(routes, options.RoutePrefix);
        if (!Configuration.EscalatedEmbed.Enabled(options))
        {
            return resolved;
        }

        var admin = Configuration.EscalatedEmbed.AdminBase(options);
        foreach (var (name, path) in resolved.ToList())
        {
            if (name.StartsWith("escalated.admin.", StringComparison.Ordinal)
                && Configuration.EscalatedEmbed.StandaloneAdminRest(path, options.RoutePrefix) is { } rest)
            {
                resolved[name] = rest.Length == 0 ? admin : admin + "/" + rest;
            }
        }

        return resolved;
    }

    /// <summary>The routes with <c>{prefix}</c> filled in, as absolute paths.</summary>
    public static Dictionary<string, string> Resolve(IReadOnlyDictionary<string, string> routes, string prefix)
    {
        var trimmed = prefix.Trim('/');
        return routes.ToDictionary(
            pair => pair.Key,
            pair => "/" + pair.Value.Replace("{prefix}", trimmed).TrimStart('/'));
    }
}
