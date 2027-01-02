using Escalated.Models;
using Escalated.Services;
using Escalated.Tests.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Escalated.Tests.Access;

/// <summary>Automations and escalation rules on real tables. A stored rule may name a person who has left the staff since: the ticket is not given to them.</summary>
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
                Name = "Assign",
                Active = true,
                Conditions = "[]",
                Actions = $$"""[{"type":"assign","value":"{{named}}"},{"type":"change_priority","value":"urgent"}]""",
            });
            await db.SaveChangesAsync();
        });

        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AutomationRunner>().RunAsync();

        Assert.Equal(expected, await AssigneeAsync(host, id));
        Assert.Equal(Enums.TicketPriority.Urgent, await host.QueryAsync(db => db.Tickets.Select(t => t.Priority).SingleAsync()));
    }

    [Fact]
    public async Task AnAutomationThatAddsATagTwiceStillDoesItsOtherSteps()
    {
        var (host, id) = await StartAsync();
        await using var _ = host;
        await host.SeedAsync(async db =>
        {
            db.Tags.Add(new Tag { Name = "late", Slug = "late" });
            db.Automations.Add(new Automation
            {
                Name = "Tag",
                Active = true,
                Conditions = "[]",
                Actions = """[{"type":"add_tag","value":"late"},{"type":"add_tag","value":"late"},{"type":"change_priority","value":"urgent"}]""",
            });
            await db.SaveChangesAsync();
        });

        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AutomationRunner>().RunAsync();

        Assert.Equal(1, await host.QueryAsync(db => db.TicketTags.CountAsync(t => t.TicketId == id)));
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
                Name = "Assign",
                IsActive = true,
                Conditions = "[]",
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

    [Theory]
    [InlineData(Agent, Agent)]
    [InlineData(Former, null)]
    public async Task AMacroAssignsOnlyToStaffAndTheOtherStepsStillRun(string named, string? expected)
    {
        var (host, id) = await StartAsync();
        await using var _ = host;
        using var scope = host.Services.CreateScope();
        var ticket = await scope.ServiceProvider.GetRequiredService<Data.EscalatedDbContext>().Tickets.SingleAsync();
        var macro = new Macro
        {
            Actions = $$"""[{"type":"reply","value":"Hello"},{"type":"assign","value":"{{named}}"},{"type":"priority","value":"urgent"}]""",
        };

        await scope.ServiceProvider.GetRequiredService<MacroService>().ApplyAsync(macro, ticket, Agent);

        Assert.Equal(expected, await AssigneeAsync(host, id));
        Assert.Equal(Enums.TicketPriority.Urgent, await host.QueryAsync(db => db.Tickets.Select(t => t.Priority).SingleAsync()));
        Assert.Equal(1, await host.QueryAsync(db => db.Replies.CountAsync()));
    }

    [Theory]
    [InlineData("hours_since_assigned", ">", Agent, 5, true)]
    [InlineData("hours_since_assigned", ">", Agent, 1, false)]
    [InlineData("hours_since_assigned", ">", null, 5, false)]
    [InlineData("hours_since_created", "=", null, 2, true)]
    [InlineData("hours_since_created", "=", null, 5, false)]
    [InlineData("hours_since_created", "=", null, 1, false)]
    public async Task AnAutomationReadsEveryHourConditionOfTheForm(string field, string op, string? assignee, int hoursAgo, bool matches)
    {
        var (host, id) = await StartAsync();
        await using var _ = host;
        await host.SeedAsync(async db =>
        {
            var then = DateTime.UtcNow.AddHours(-hoursAgo).AddMinutes(-5);
            await db.Tickets.Where(t => t.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.AssignedTo, assignee).SetProperty(t => t.CreatedAt, then).SetProperty(t => t.UpdatedAt, then));
            db.Automations.Add(new Automation
            {
                Name = "Hours",
                Conditions = $$"""[{"field":"{{field}}","operator":"{{op}}","value":2}]""",
                Actions = """[{"type":"change_priority","value":"urgent"}]""",
            });
            await db.SaveChangesAsync();
        });

        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AutomationRunner>().RunAsync();

        Assert.Equal(matches, await host.QueryAsync(db => db.Tickets.AnyAsync(t => t.Priority == Enums.TicketPriority.Urgent)));
    }

    [Fact]
    public async Task AnAutomationThatCannotBeReadDoesNotStopTheOthers()
    {
        var (host, id) = await StartAsync();
        await using var _ = host;
        await host.SeedAsync(async db =>
        {
            db.Automations.AddRange(
                new Automation { Name = "Hours", Position = 1, Conditions = """[{"field":"hours_since_created","operator":">","value":"soon"}]""" },
                new Automation { Name = "Actions", Position = 2, Actions = "{}" },
                new Automation { Name = "Good", Position = 3, Actions = """[{"type":"change_priority","value":"urgent"}]""" });
            await db.SaveChangesAsync();
        });

        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AutomationRunner>().RunAsync();

        Assert.Equal(Enums.TicketPriority.Urgent, await host.QueryAsync(db => db.Tickets.Select(t => t.Priority).SingleAsync()));
    }

    [Fact]
    public async Task AnEscalationRuleThatCannotBeReadDoesNotStopTheOthers()
    {
        var (host, id) = await StartAsync();
        await using var _ = host;
        await host.SeedAsync(async db =>
        {
            db.EscalationRules.AddRange(
                new EscalationRule { Name = "Hours", Order = 1, Conditions = """[{"field":"age_hours","value":"soon"}]""" },
                new EscalationRule { Name = "Actions", Order = 2, Actions = "{}" },
                new EscalationRule
                {
                    Name = "Good",
                    Order = 3,
                    Actions = """[{"type":"change_department","value":"none"},{"type":"change_priority","value":"urgent"}]""",
                });
            await db.SaveChangesAsync();
        });

        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<EscalationService>().EvaluateRulesAsync();

        Assert.Equal(Enums.TicketPriority.Urgent, await host.QueryAsync(db => db.Tickets.Select(t => t.Priority).SingleAsync()));
    }

    private static Task AddRulesAsync(EscalatedTestHost host, params string[] actions) =>
        host.SeedAsync(async db =>
        {
            db.EscalationRules.AddRange(actions.Select((a, i) => new EscalationRule { Name = "Rule " + i, Order = i, Actions = a }));
            await db.SaveChangesAsync();
        });

    [Fact]
    public async Task AnEscalationRuleNamingADeletedDepartmentGoesOnWithItsOtherSteps()
    {
        var (host, id) = await StartAsync();
        await using var _ = host;
        await AddRulesAsync(host, """[{"type":"change_department","value":"999"},{"type":"change_priority","value":"urgent"}]""");

        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<EscalationService>().EvaluateRulesAsync();

        var ticket = await host.QueryAsync(db => db.Tickets.AsNoTracking().SingleAsync(t => t.Id == id));
        Assert.Equal(Enums.TicketPriority.Urgent, ticket.Priority);
        Assert.Null(ticket.DepartmentId);
    }

    [Fact]
    public async Task AFailedSaveOfOneEscalationRuleIsNotCarriedIntoTheNext()
    {
        var (host, id) = await StartAsync();
        await using var _ = host;
        await AddRulesAsync(host,
            """[{"type":"change_priority","value":"low"}]""",
            $$"""[{"type":"assign_to","value":"{{Agent}}"}]""");

        using var scope = host.Services.CreateScope();
        // Any save that still holds the first rule's change fails.
        var context = scope.ServiceProvider.GetRequiredService<Data.EscalatedDbContext>();
        context.SavingChanges += (_, _) =>
        {
            if (context.ChangeTracker.Entries<Ticket>().Any(e => e.Entity.Priority == Enums.TicketPriority.Low))
            {
                throw new DbUpdateException("refused");
            }
        };
        await scope.ServiceProvider.GetRequiredService<EscalationService>().EvaluateRulesAsync();

        Assert.Equal(Agent, await AssigneeAsync(host, id));
    }

    [Fact]
    public async Task AnAutomationThatStopsHalfwayLeavesNothingBehind()
    {
        var (host, id) = await StartAsync();
        await using var _ = host;
        await host.SeedAsync(async db =>
        {
            db.Automations.AddRange(
                new Automation { Name = "Half", Position = 1, Actions = """[{"type":"add_note","value":"Half"},null]""" },
                new Automation { Name = "Good", Position = 2, Actions = """[{"type":"add_note","value":"Good"}]""" });
            await db.SaveChangesAsync();
        });

        using var scope = host.Services.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AutomationRunner>().RunAsync());

        Assert.Equal("Good", await host.QueryAsync(db => db.Replies.Where(r => r.TicketId == id).Select(r => r.Body).SingleAsync()));
        Assert.Equal("Good", await host.QueryAsync(db => db.Automations.Where(a => a.LastRunAt != null).Select(a => a.Name).SingleAsync()));
    }

    [Fact]
    public async Task AnAutomationWithAStepThatFailsIsUndone()
    {
        await using var host = await EscalatedTestHost.StartAsync(options => options.TicketAccessUserResolver = _ =>
            throw new InvalidOperationException("The host's user store is down."));
        await host.SeedAsync(async db =>
        {
            db.Tickets.Add(new Ticket { Reference = "ESC-1", Subject = "Subject", RequesterId = "customer" });
            db.Automations.AddRange(
                new Automation { Name = "Failing", Position = 1, Actions = """[{"type":"add_note","value":"Failing"},{"type":"assign","value":"1"}]""" },
                new Automation { Name = "Good", Position = 2, Actions = """[{"type":"add_note","value":"Good"}]""" });
            await db.SaveChangesAsync();
        });

        using var scope = host.Services.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AutomationRunner>().RunAsync());

        Assert.Equal("Good", await host.QueryAsync(db => db.Replies.Select(r => r.Body).SingleAsync()));
        Assert.Equal("Good", await host.QueryAsync(db => db.Automations.Where(a => a.LastRunAt != null).Select(a => a.Name).SingleAsync()));
    }

    [Theory]
    [InlineData("agent")]
    [InlineData("admin")]
    public async Task ABulkAssignmentToSomebodyWhoLeftIsReported(string area)
    {
        await using var host = await EscalatedTestHost.StartAsync(options => options.Ui.Enabled = true);
        await host.GrantRoleAsync(Agent, "escalated-admin");
        await host.GrantRoleAsync(Agent, "escalated-agent");
        var ids = await host.QueryAsync(async db =>
        {
            var tickets = new[] { 1, 2 }.Select(n => new Ticket { Reference = "ESC-" + n, Subject = "Subject", RequesterId = "customer" }).ToList();
            db.Tickets.AddRange(tickets);
            await db.SaveChangesAsync();
            return tickets.Select(t => t.Id).ToArray();
        });

        var client = host.ClientFor(Agent);
        var answer = await client.SendAsync(InertiaTestSupport.Visit(HttpMethod.Post, $"/support/{area}/tickets/bulk",
            new { ticket_ids = ids, action = "assign", value = Former }));
        Assert.Equal(System.Net.HttpStatusCode.SeeOther, answer.StatusCode);

        var next = InertiaTestSupport.Visit(HttpMethod.Get, $"/support/{area}/tickets");
        next.Headers.Add("Cookie", string.Join("; ", answer.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0])));
        var page = System.Text.Json.JsonDocument.Parse(await (await client.SendAsync(next)).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("2 ticket(s) not assigned: the selected agent is no longer staff or cannot see them.",
            page.GetProperty("props").GetProperty("flash").GetProperty("error").GetString());
        Assert.False(await host.QueryAsync(db => db.Tickets.AnyAsync(t => t.AssignedTo != null)));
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

    [Fact]
    public async Task SkillRoutingTakesTheNextBestAgentWhenTheBestOneLeft()
    {
        var (host, id) = await StartAsync();
        await using var _ = host;
        const string idle = "3";
        await host.GrantRoleAsync(idle, "escalated-agent");
        await host.SeedAsync(async db =>
        {
            var department = new Department { Name = "Support", Slug = "support" };
            var skill = new Skill { Name = "Billing", Slug = "billing" };
            skill.RoutingDepartments.Add(new SkillRoutingDepartment { Department = department });
            skill.AgentSkills.Add(new AgentSkill { UserId = Former, Proficiency = 5 });
            skill.AgentSkills.Add(new AgentSkill { UserId = Agent, Proficiency = 3 });
            db.Skills.Add(skill);
            // Somebody without the skill has the fewest open tickets.
            db.AgentProfiles.AddRange(new AgentProfile { UserId = idle }, new AgentProfile { UserId = Agent });
            db.Tickets.Add(new Ticket { Reference = "ESC-2", Subject = "Other", RequesterId = "customer", AssignedTo = Agent });
            await db.SaveChangesAsync();
            await db.Tickets.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.DepartmentId, department.Id));
        });

        using var scope = host.Services.CreateScope();
        var ticket = await scope.ServiceProvider.GetRequiredService<Data.EscalatedDbContext>().Tickets.SingleAsync(t => t.Id == id);
        await scope.ServiceProvider.GetRequiredService<AssignmentService>().AutoAssignAsync(ticket);

        Assert.Equal(Agent, await AssigneeAsync(host, id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATimeoutStopsOneRuleAndOurOwnCancellationStopsAll(bool cancelled)
    {
        using var stop = new CancellationTokenSource();
        await using var host = await EscalatedTestHost.StartAsync(options => options.TicketAccessUserResolver = _ =>
        {
            if (cancelled) stop.Cancel();
            throw new TaskCanceledException("timeout");
        });
        await host.SeedAsync(async db =>
        {
            db.Tickets.Add(new Ticket { Reference = "ESC-1", Subject = "Subject", RequesterId = "customer" });
            const string assign = """[{"type":"change_priority","value":"low"},{"type":"assign","value":"1"}]""";
            const string urgent = """[{"type":"change_priority","value":"urgent"}]""";
            db.Automations.Add(new Automation { Name = "1", Active = true, Position = 1, Conditions = "[]", Actions = assign });
            db.Automations.Add(new Automation { Name = "2", Active = true, Position = 2, Conditions = "[]", Actions = urgent });
            db.EscalationRules.Add(new EscalationRule { Name = "1", IsActive = true, Order = 1, Conditions = "[]", Actions = assign.Replace("\"assign\"", "\"assign_to\"") });
            db.EscalationRules.Add(new EscalationRule { Name = "2", IsActive = true, Order = 2, Conditions = "[]", Actions = urgent });
            await db.SaveChangesAsync();
        });

        foreach (var run in new Func<IServiceProvider, Task>[]
                 {
                     services => services.GetRequiredService<AutomationRunner>().RunAsync(stop.Token),
                     services => services.GetRequiredService<EscalationService>().EvaluateRulesAsync(stop.Token),
                 })
        {
            using var scope = host.Services.CreateScope();
            var thrown = await Record.ExceptionAsync(() => run(scope.ServiceProvider));
            Assert.Equal(cancelled, thrown is OperationCanceledException);
            var priority = await host.QueryAsync(async db =>
            {
                var now = await db.Tickets.Select(t => t.Priority).SingleAsync();
                await db.Tickets.ExecuteUpdateAsync(s => s.SetProperty(t => t.Priority, Enums.TicketPriority.Medium));
                return now;
            });
            Assert.Equal(!cancelled, priority == Enums.TicketPriority.Urgent);
        }
    }
}
