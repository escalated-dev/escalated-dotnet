using System.Text.Json;
using Escalated.Authorization;
using Escalated.Data;
using Escalated.Enums;
using Escalated.Events;
using Escalated.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Escalated.Services;

public class EscalationService
{
    private readonly EscalatedDbContext _db;
    private readonly TicketService _ticketService;
    private readonly AssignmentService _assignmentService;
    private readonly IEscalatedEventDispatcher _events;
    private readonly ILogger<EscalationService>? _logger;

    public EscalationService(EscalatedDbContext db, TicketService ticketService,
        AssignmentService assignmentService, IEscalatedEventDispatcher events,
        ILogger<EscalationService>? logger = null)
    {
        _logger = logger;
        _db = db;
        _ticketService = ticketService;
        _assignmentService = assignmentService;
        _events = events;
    }

    /// <summary>
    /// Evaluate all active escalation rules against open tickets. Returns count of escalated tickets.
    /// </summary>
    public async Task<int> EvaluateRulesAsync(CancellationToken ct = default)
    {
        // Import mode (ImportContext): imported history does not fire as if it were new.
        if (ImportContext.IsImporting) return 0;

        var rules = await _db.EscalationRules
            .Where(r => r.IsActive)
            .OrderBy(r => r.Order).ThenBy(r => r.Id)
            .ToListAsync(ct);

        var escalated = 0;

        foreach (var rule in rules)
        {
            try
            {
                var tickets = await FindMatchingTicketsAsync(rule, ct);
                foreach (var ticket in tickets)
                {
                    await ExecuteActionsAsync(ticket, rule, ct);
                    escalated++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // A stored value that cannot be read or saved, or a step that times out: the other rules still get their turn,
                // without the changes this one left unsaved.
                _db.ChangeTracker.Clear();
                _logger?.LogWarning(ex, "Escalation rule {RuleId} could not be run", rule.Id);
            }
        }

        return escalated;
    }

    private async Task<List<Ticket>> FindMatchingTicketsAsync(EscalationRule rule, CancellationToken ct)
    {
        var query = _db.Tickets
            .Where(t => t.Status != TicketStatus.Resolved && t.Status != TicketStatus.Closed);

        var conditions = TicketRoutingConditions.Parse(rule.Conditions);

        foreach (var condition in conditions)
        {
            var field = condition.GetValueOrDefault("field", "");
            var value = condition.GetValueOrDefault("value", "");

            query = field switch
            {
                "account" => TicketRoutingConditions.WhereAccount(query, value, condition.GetValueOrDefault("operator", "equals")),
                "ticket_type" => query.Where(t => t.TicketType == value),
                "status" => query.Where(t => t.Status == TicketStatusExtensions.Parse(value)),
                "priority" => query.Where(t => t.Priority == TicketPriorityExtensions.Parse(value)),
                "assigned" when value == "unassigned" => query.Where(t => t.AssignedTo == null),
                "assigned" => query.Where(t => t.AssignedTo != null),
                "age_hours" => query.Where(t => t.CreatedAt <= DateTime.UtcNow.AddHours(-int.Parse(value))),
                "no_response_hours" => query.Where(t =>
                    t.FirstResponseAt == null &&
                    t.CreatedAt <= DateTime.UtcNow.AddHours(-int.Parse(value))),
                "sla_breached" => query.Where(t => t.SlaFirstResponseBreached || t.SlaResolutionBreached),
                "department_id" => query.Where(t => t.DepartmentId == int.Parse(value)),
                _ => query
            };
        }

        return await query.ToListAsync(ct);
    }

    private async Task ExecuteActionsAsync(Ticket ticket, EscalationRule rule, CancellationToken ct)
    {
        var actions = JsonSerializer.Deserialize<List<Dictionary<string, string>>>(rule.Actions)
            ?? new List<Dictionary<string, string>>();

        var didEscalate = false;

        foreach (var action in actions)
        {
            var type = action.GetValueOrDefault("type", "");
            var value = action.GetValueOrDefault("value", "");

            switch (type)
            {
                case "escalate":
                    await _ticketService.ChangeStatusAsync(ticket, TicketStatus.Escalated, null, ct);
                    didEscalate = true;
                    break;
                case "change_priority":
                    await _ticketService.ChangePriorityAsync(ticket, TicketPriorityExtensions.Parse(value), null, ct);
                    break;
                case "assign_to":
                    try
                    {
                        await _assignmentService.AssignAsync(ticket, value, null, ct);
                    }
                    catch (TicketAccessDeniedException)
                    {
                        // The other steps, and the other tickets, still get their turn.
                        _logger?.LogWarning("Escalation rule {RuleId} did not assign ticket {TicketId}: user {AgentId} is no longer staff or cannot see it",
                            rule.Id, ticket.Id, value);
                    }
                    break;
                case "change_department" when int.TryParse(value, out var departmentId):
                    if (!await _db.Departments.AnyAsync(d => d.Id == departmentId, ct))
                    {
                        _logger?.LogWarning("Escalation rule {RuleId} did not move ticket {TicketId}: department {DepartmentId} does not exist",
                            rule.Id, ticket.Id, departmentId);
                        break;
                    }

                    await _ticketService.ChangeDepartmentAsync(ticket, departmentId, null, ct);
                    break;
            }
        }

        if (didEscalate)
        {
            await _events.DispatchAsync(new TicketEscalatedEvent(ticket, null), ct);
        }
    }
}
