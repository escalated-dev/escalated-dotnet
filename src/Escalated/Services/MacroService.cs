using System.Text.Json;
using Escalated.Authorization;
using Escalated.Enums;
using Escalated.Models;
using Microsoft.Extensions.Logging;

namespace Escalated.Services;

public class MacroService
{
    private readonly TicketService _ticketService;
    private readonly AssignmentService _assignmentService;

    private readonly AccessControl? _permissions;
    private readonly ILogger<MacroService>? _logger;

    public MacroService(TicketService ticketService, AssignmentService assignmentService, AccessControl? permissions = null,
        ILogger<MacroService>? logger = null)
    {
        _logger = logger;
        _ticketService = ticketService;
        _assignmentService = assignmentService;
        _permissions = permissions;
    }

    /// <summary>The macros a user may run: the shared ones and their own.</summary>
    public static IQueryable<Macro> UsableBy(IQueryable<Macro> macros, string userId) =>
        macros.Where(m => m.IsShared || m.CreatedBy == userId);

    /// <summary>
    /// Whether the user holds the permission of every action in the macro, the ones the actions'
    /// own routes need. Ask before <see cref="ApplyAsync"/>, so that a macro with one action too
    /// many changes nothing. Always true while roles &amp; permissions is off.
    /// </summary>
    public async Task<bool> MayApplyAsync(Macro macro, string userId, CancellationToken ct = default) =>
        _permissions is null || await _permissions.AllowsAsync(userId,
            Actions(macro).Select(a => RoutePermissions.ForMacroAction(a.GetValueOrDefault("type"), a.GetValueOrDefault("value"))).Distinct(), ct);

    private static List<Dictionary<string, string>> Actions(Macro macro) =>
        JsonSerializer.Deserialize<List<Dictionary<string, string>>>(macro.Actions) ?? new List<Dictionary<string, string>>();

    /// <summary>
    /// Apply a macro's actions to a ticket. An assignment to somebody who may not have the ticket is
    /// logged and passed over, as in a rule.
    /// </summary>
    public async Task<Ticket> ApplyAsync(Macro macro, Ticket ticket, string causerId,
        CancellationToken ct = default)
    {
        foreach (var action in Actions(macro))
        {
            var type = action.GetValueOrDefault("type", "");
            var value = action.GetValueOrDefault("value", "");

            switch (type)
            {
                case "status":
                    ticket = await _ticketService.ChangeStatusAsync(
                        ticket, TicketStatusExtensions.Parse(value), causerId, ct);
                    break;
                case "priority":
                    ticket = await _ticketService.ChangePriorityAsync(
                        ticket, TicketPriorityExtensions.Parse(value), causerId, ct);
                    break;
                case "assign":
                    try
                    {
                        ticket = await _assignmentService.AssignAsync(
                            ticket, value, causerId, ct);
                    }
                    catch (TicketAccessDeniedException)
                    {
                        // The steps before it are saved, so the ones after it still get their turn.
                        _logger?.LogWarning("Macro {MacroId} did not assign ticket {TicketId}: user {AgentId} is no longer staff or cannot see it",
                            macro.Id, ticket.Id, value);
                    }
                    break;
                case "tags":
                    var tagIds = JsonSerializer.Deserialize<int[]>(value) ?? Array.Empty<int>();
                    ticket = await _ticketService.AddTagsAsync(ticket, tagIds, causerId, ct);
                    break;
                case "department":
                    ticket = await _ticketService.ChangeDepartmentAsync(
                        ticket, int.Parse(value), causerId, ct);
                    break;
                case "reply":
                    await _ticketService.AddReplyAsync(ticket, value, causerId, null, false, ct);
                    break;
                case "note":
                    await _ticketService.AddReplyAsync(ticket, value, causerId, null, true, ct);
                    break;
            }
        }

        return ticket;
    }
}
