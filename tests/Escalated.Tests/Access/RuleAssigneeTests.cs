using Escalated.Models;
using Escalated.Services;
using Escalated.Tests.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Escalated.Tests.Access;

/// <summary>A stored rule may name a person who has left the staff since: the ticket is not given to them.</summary>
public class RuleAssigneeTests
{
    private const string Agent = "1";
    private const string Former = "2";

    private static async Task<(EscalatedTestHost Host, int TicketId)> StartAsync()
    {
        var host = await EscalatedTestHost.StartAsync();
        await host.GrantRoleAsync(Agent, "escalated-agent");
        var id = await host.QueryAsync(async db =>
        {
            var ticket = new Ticket { Reference = "ESC-1", Subject = "Subject", RequesterId = "customer" };
            db.Tickets.Add(ticket);
            await db.SaveChangesAsync();
            return ticket.Id;
        });
        return (host, id);
    }

    private static Task<string?> AssigneeAsync(EscalatedTestHost host, int id) =>
        host.QueryAsync(db => db.Tickets.Where(t => t.Id == id).Select(t => t.AssignedTo).SingleAsync());

    [Theory]
    [InlineData(Agent, Agent)]
    [InlineData(Former, null)]
    public async Task AnAutomationAssignsOnlyToStaff(string named, string? expected)
    {
        var (host, id) = await StartAsync();
        await using var _ = host;
        await host.SeedAsync(async db =>
        {
            db.Automations.Add(new Automation
            {
                Name = "Assign", Active = true, Conditions = "[]",
                Actions = $$"""[{"type":"assign","value":"{{named}}"},{"type":"change_priority","value":"urgent"}]""",
            });
            await db.SaveChangesAsync();
        });

        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AutomationRunner>().RunAsync();

        Assert.Equal(expected, await AssigneeAsync(host, id));
        Assert.Equal(Enums.TicketPriority.Urgent, await host.QueryAsync(db => db.Tickets.Select(t => t.Priority).SingleAsync()));
    }

    [Theory]
    [InlineData(Agent, Agent)]
    [InlineData(Former, null)]
    public async Task AnEscalationRuleAssignsOnlyToStaffAndTheOtherStepsStillRun(string named, string? expected)
    {
        var (host, id) = await StartAsync();
        await using var _ = host;
        await host.SeedAsync(async db =>
        {
            db.EscalationRules.Add(new EscalationRule
            {
                Name = "Assign", IsActive = true, Conditions = "[]",
                Actions = $$"""[{"type":"assign_to","value":"{{named}}"},{"type":"change_priority","value":"urgent"}]""",
            });
            await db.SaveChangesAsync();
        });

        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<EscalationService>().EvaluateRulesAsync();

        Assert.Equal(expected, await AssigneeAsync(host, id));
        Assert.Equal(Enums.TicketPriority.Urgent, await host.QueryAsync(db => db.Tickets.Select(t => t.Priority).SingleAsync()));
    }

    [Theory]
    [InlineData(Agent, Agent)]
    [InlineData(Former, null)]
    public async Task AWorkflowAssignsOnlyToStaff(string named, string? expected)
    {
        var (host, id) = await StartAsync();
        await using var _ = host;
        using var scope = host.Services.CreateScope();
        var ticket = await scope.ServiceProvider.GetRequiredService<Data.EscalatedDbContext>().Tickets.SingleAsync();

        await scope.ServiceProvider.GetRequiredService<WorkflowExecutorService>()
            .ExecuteAsync(ticket, $$"""[{"type":"assign_agent","value":"{{named}}"}]""");

        Assert.Equal(expected, await AssigneeAsync(host, id));
    }

    [Fact]
    public async Task AutoAssignmentPassesOverSomebodyWhoLeft()
    {
        var (host, id) = await StartAsync();
        await using var _ = host;
        await host.SeedAsync(async db =>
        {
            var department = new Department { Name = "Support", Slug = "support" };
            db.Departments.Add(department);
            // The one who left has the fewest open tickets.
            db.AgentProfiles.AddRange(new AgentProfile { UserId = Former }, new AgentProfile { UserId = Agent });
            db.Tickets.Add(new Ticket { Reference = "ESC-2", Subject = "Other", RequesterId = "customer", AssignedTo = Agent });
            await db.SaveChangesAsync();
            await db.Tickets.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.DepartmentId, department.Id));
        });

        using var scope = host.Services.CreateScope();
        var ticket = await scope.ServiceProvider.GetRequiredService<Data.EscalatedDbContext>().Tickets.SingleAsync(t => t.Id == id);
        await scope.ServiceProvider.GetRequiredService<AssignmentService>().AutoAssignAsync(ticket);

        Assert.Equal(Agent, await AssigneeAsync(host, id));
    }
}
