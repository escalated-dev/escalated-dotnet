using System.Data.Common;
using Escalated.Data;
using Escalated.Enums;
using Escalated.Events;
using Escalated.Models;
using Escalated.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using Xunit;

namespace Escalated.Tests.Services;

public class ChatSessionServiceTests
{
    private ChatSessionService CreateService(out Mock<IEscalatedEventDispatcher> events, string? dbName = null)
    {
        var db = TestHelpers.CreateInMemoryDb(dbName);
        events = TestHelpers.MockEventDispatcher();
        var ticketService = new TicketService(db, events.Object, TestHelpers.DefaultOptions());
        var routingService = new ChatRoutingService(db);
        return new ChatSessionService(db, ticketService, routingService, events.Object, TestHelpers.DefaultOptions());
    }

    [Fact]
    public async Task StartAsync_CreatesSessionAndTicket()
    {
        var service = CreateService(out var events);

        var session = await service.StartAsync("Test Visitor", "visitor@test.com", "Hello!");

        Assert.NotNull(session);
        Assert.Equal("Test Visitor", session.VisitorName);
        Assert.Equal("visitor@test.com", session.VisitorEmail);
        Assert.Equal("waiting", session.Status);
        Assert.True(session.TicketId > 0);
    }

    [Fact]
    public async Task AcceptAsync_TransitionsToActive()
    {
        var service = CreateService(out _);
        var session = await service.StartAsync("Visitor", initialMessage: "Hi");

        var accepted = await service.AcceptAsync(session.Id, agentId: "42");

        Assert.Equal("active", accepted.Status);
        Assert.Equal("42", accepted.AgentId);
        Assert.NotNull(accepted.AcceptedAt);
    }

    [Fact]
    public async Task AcceptAsync_ThrowsForNonWaiting()
    {
        var service = CreateService(out _);
        var session = await service.StartAsync("Visitor");
        await service.AcceptAsync(session.Id, agentId: "1");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.AcceptAsync(session.Id, agentId: "2"));
    }

    [Fact]
    public async Task SendMessageAsync_CreatesReply()
    {
        var service = CreateService(out _);
        var session = await service.StartAsync("Visitor");

        var reply = await service.SendMessageAsync(session.Id, "Hello from visitor");

        Assert.NotNull(reply);
        Assert.Equal("Hello from visitor", reply.Body);
    }

    [Fact]
    public async Task SendMessageAsync_ThrowsForEndedSession()
    {
        var service = CreateService(out _);
        var session = await service.StartAsync("Visitor");
        await service.EndAsync(session.Id);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SendMessageAsync(session.Id, "too late"));
    }

    [Fact]
    public async Task EndAsync_TransitionsToEnded()
    {
        var service = CreateService(out _);
        var session = await service.StartAsync("Visitor");

        var ended = await service.EndAsync(session.Id);

        Assert.Equal("ended", ended.Status);
        Assert.NotNull(ended.EndedAt);
    }

    [Fact]
    public async Task EndAsync_ThrowsForAlreadyEnded()
    {
        var service = CreateService(out _);
        var session = await service.StartAsync("Visitor");
        await service.EndAsync(session.Id);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.EndAsync(session.Id));
    }

    [Fact]
    public async Task GetWaitingSessionsAsync_ReturnsOnlyWaiting()
    {
        var service = CreateService(out _);
        await service.StartAsync("Visitor1");
        var s2 = await service.StartAsync("Visitor2");
        await service.AcceptAsync(s2.Id, agentId: "1");

        var waiting = await service.GetWaitingSessionsAsync();

        Assert.Single(waiting);
        Assert.Equal("Visitor1", waiting[0].VisitorName);
    }

    [Fact]
    public async Task GetActiveSessionsForAgentAsync_FiltersCorrectly()
    {
        var service = CreateService(out _);
        var s1 = await service.StartAsync("Visitor1");
        var s2 = await service.StartAsync("Visitor2");
        await service.AcceptAsync(s1.Id, agentId: "10");
        await service.AcceptAsync(s2.Id, agentId: "20");

        var agentSessions = await service.GetActiveSessionsForAgentAsync("10");

        Assert.Single(agentSessions);
        Assert.Equal("Visitor1", agentSessions[0].VisitorName);
    }

    [Fact]
    public async Task AcceptAsync_GivesAChatToOneOfTwoAgentsWhoBothSawItWaiting()
    {
        var db = TestHelpers.CreateInMemoryDb();
        var events = TestHelpers.MockEventDispatcher();
        var service = new ChatSessionService(db, new TicketService(db, events.Object, TestHelpers.DefaultOptions()),
            new ChatRoutingService(db), events.Object, TestHelpers.DefaultOptions());
        var session = await service.StartAsync("Visitor");

        // Agent 1's request accepts it after agent 2's has read it as waiting.
        await db.ChatSessions.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "active").SetProperty(c => c.AgentId, "1"));
        Assert.Equal("waiting", session.Status);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => service.AcceptAsync(session.Id, agentId: "2"));
        Assert.Equal("1", await db.ChatSessions.AsNoTracking().Select(c => c.AgentId).SingleAsync());
    }

    [Fact]
    public async Task AcceptAsync_LeavesTheChatWaitingWhenItsTicketCannotBeAssigned()
    {
        var db = TestHelpers.CreateInMemoryDb();
        var events = TestHelpers.MockEventDispatcher();
        var service = new ChatSessionService(db, new TicketService(db, events.Object, TestHelpers.DefaultOptions()),
            new ChatRoutingService(db), events.Object, TestHelpers.DefaultOptions());
        var session = await service.StartAsync("Visitor");
        db.SavingChanges += (_, _) => throw new IOException("database gone");

        await Assert.ThrowsAsync<IOException>(() => service.AcceptAsync(session.Id, agentId: "1"));

        var row = await db.ChatSessions.AsNoTracking().SingleAsync();
        Assert.Equal(("waiting", null), (row.Status, row.AgentId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptAsync_IsTriedAgainAfterATransientFailure(bool answerLost)
    {
        using var lease = TestDatabase.LeaseDatabase();
        var failure = new RetryingDatabase.FailFirstCommit { Armed = false, AnswerLost = answerLost };
        var options = new DbContextOptionsBuilder<EscalatedDbContext>();
        lease.Configure(options);
        await using var db = new EscalatedDbContext(options.UseRetries(failure).Options);
        lease.CreateTables(db);
        var events = TestHelpers.MockEventDispatcher();
        var service = new ChatSessionService(db, new TicketService(db, events.Object, TestHelpers.DefaultOptions()),
            new ChatRoutingService(db), events.Object, TestHelpers.DefaultOptions());
        var session = await service.StartAsync("Visitor");
        failure.Armed = true;

        await service.AcceptAsync(session.Id, agentId: "1");

        Assert.Equal(answerLost ? 1 : 2, failure.Commits);
        var row = await db.ChatSessions.AsNoTracking().SingleAsync();
        Assert.Equal(("active", "1"), (row.Status, row.AgentId));
        Assert.Equal("1", (await db.Tickets.AsNoTracking().SingleAsync()).AssignedTo);
        events.Verify(e => e.DispatchAsync(It.IsAny<ChatSessionAcceptedEvent>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class AfterCommit : DbTransactionInterceptor
    {
        public Func<Task>? Then { get; set; }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken ct = default)
        {
            if (Then is not null) await Then();
        }
    }

    [Fact]
    public async Task AcceptAsync_AnnouncesWhatWasAccepted_NotWhatHappenedAfterwards()
    {
        using var lease = TestDatabase.LeaseDatabase();
        var plain = new DbContextOptionsBuilder<EscalatedDbContext>();
        lease.Configure(plain);
        var afterCommit = new AfterCommit();
        await using var other = new EscalatedDbContext(plain.Options);
        lease.CreateTables(other);
        await using var db = new EscalatedDbContext(new DbContextOptionsBuilder<EscalatedDbContext>(plain.Options).AddInterceptors(afterCommit).Options);
        var events = TestHelpers.MockEventDispatcher();
        var service = new ChatSessionService(db, new TicketService(db, events.Object, TestHelpers.DefaultOptions()),
            new ChatRoutingService(db), events.Object, TestHelpers.DefaultOptions());
        var session = await service.StartAsync("Visitor");
        afterCommit.Then = () => other.ChatSessions.ExecuteUpdateAsync(s => s
            .SetProperty(c => c.Status, "ended").SetProperty(c => c.AgentId, "2"));

        var accepted = await service.AcceptAsync(session.Id, agentId: "1");

        Assert.Equal(("active", "1"), (accepted.Status, accepted.AgentId));
        Assert.Equal("ended", (await other.ChatSessions.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task AcceptAsync_ALostRetryLeavesNoAssignmentBehind()
    {
        using var lease = TestDatabase.LeaseDatabase();
        var plain = new DbContextOptionsBuilder<EscalatedDbContext>();
        lease.Configure(plain);
        await using var other = new EscalatedDbContext(plain.Options);
        lease.CreateTables(other);
        var failure = new RetryingDatabase.FailFirstCommit { Armed = false };
        var rolledBack = new AfterRollback();
        await using var db = new EscalatedDbContext(new DbContextOptionsBuilder<EscalatedDbContext>(plain.Options)
            .UseRetries(failure).AddInterceptors(rolledBack).Options);
        var events = TestHelpers.MockEventDispatcher();
        var service = new ChatSessionService(db, new TicketService(db, events.Object, TestHelpers.DefaultOptions()),
            new ChatRoutingService(db), events.Object, TestHelpers.DefaultOptions());
        var session = await service.StartAsync("Visitor");
        failure.Armed = true;
        rolledBack.Then = async () =>
        {
            await other.ChatSessions.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "active").SetProperty(c => c.AgentId, "2"));
            await other.Tickets.ExecuteUpdateAsync(s => s.SetProperty(t => t.AssignedTo, "2"));
        };

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => service.AcceptAsync(session.Id, agentId: "1"));
        await db.SaveChangesAsync();

        Assert.Equal("2", (await other.Tickets.AsNoTracking().SingleAsync()).AssignedTo);
        Assert.Equal("2", (await db.ChatSessions.SingleAsync()).AgentId);
    }

    /// <summary>Runs something before the second transaction, when the first is gone.</summary>
    private sealed class AfterRollback : DbTransactionInterceptor
    {
        private int _started;

        public Func<Task>? Then { get; set; }

        /// <summary>Counts the transactions from here on.</summary>
        public void Arm(Func<Task> then)
        {
            _started = 0;
            Then = then;
        }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken ct = default)
        {
            if (Then is not null && ++_started == 2) await Then();
            return result;
        }
    }

    [Fact]
    public async Task AcceptAsync_AFailureLeavesNothingInTheCallersTransaction()
    {
        var db = TestHelpers.CreateInMemoryDb();
        var events = TestHelpers.MockEventDispatcher();
        var service = new ChatSessionService(db, new TicketService(db, events.Object, TestHelpers.DefaultOptions()),
            new ChatRoutingService(db), events.Object, TestHelpers.DefaultOptions());
        var session = await service.StartAsync("Visitor");
        db.SavingChanges += (_, _) => throw new IOException("disk full");

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<IOException>(() => service.AcceptAsync(session.Id, agentId: "1"));
            await transaction.CommitAsync();
        }

        var row = await db.ChatSessions.AsNoTracking().SingleAsync();
        Assert.Equal(("waiting", null), (row.Status, row.AgentId));
    }

    [Fact]
    public async Task AcceptAsync_ACommitWithoutAnAnswerIsNotRepeatedOverNewerTicketChanges()
    {
        using var lease = TestDatabase.LeaseDatabase();
        var plain = new DbContextOptionsBuilder<EscalatedDbContext>();
        lease.Configure(plain);
        await using var other = new EscalatedDbContext(plain.Options);
        lease.CreateTables(other);
        var failure = new RetryingDatabase.FailFirstCommit { Armed = false, AnswerLost = true };
        var afterCommit = new AfterCommit();
        await using var db = new EscalatedDbContext(new DbContextOptionsBuilder<EscalatedDbContext>(plain.Options)
            .AddInterceptors(afterCommit).UseRetries(failure).Options);
        var events = TestHelpers.MockEventDispatcher();
        var service = new ChatSessionService(db, new TicketService(db, events.Object, TestHelpers.DefaultOptions()),
            new ChatRoutingService(db), events.Object, TestHelpers.DefaultOptions());
        var session = await service.StartAsync("Visitor");
        failure.Armed = true;
        afterCommit.Then = () => other.Tickets.ExecuteUpdateAsync(s => s.SetProperty(t => t.Subject, "Newer"));

        await service.AcceptAsync(session.Id, agentId: "1");

        var ticket = await other.Tickets.AsNoTracking().SingleAsync();
        Assert.Equal(("Newer", "1"), (ticket.Subject, ticket.AssignedTo));
    }

    [Fact]
    public async Task TransferAsync_SucceedsWhenAnotherAgentTakesTheChatBeforeRoutingDoes()
    {
        var db = TestHelpers.CreateInMemoryDb();
        var events = TestHelpers.MockEventDispatcher();
        var service = new ChatSessionService(db, new TicketService(db, events.Object, TestHelpers.DefaultOptions()),
            new ChatRoutingService(db), events.Object, TestHelpers.DefaultOptions());
        var session = await service.StartAsync("Visitor");
        var department = new Department { Name = "Billing", Slug = "billing" };
        db.Departments.Add(department);
        await db.SaveChangesAsync();
        db.ChatRoutingRules.Add(new ChatRoutingRule { Name = "Billing", DepartmentId = department.Id, AgentId = "routed", IsActive = true });
        db.AgentProfiles.Add(new AgentProfile { UserId = "routed", ChatStatus = "online" });
        await db.SaveChangesAsync();
        events.Setup(e => e.DispatchAsync(It.IsAny<ChatSessionTransferredEvent>(), It.IsAny<CancellationToken>()))
            .Returns(() => db.ChatSessions.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "active").SetProperty(c => c.AgentId, "2")));

        var transferred = await service.TransferAsync(session.Id, null, department.Id);

        Assert.Equal(("active", "2", department.Id), (transferred.Status, transferred.AgentId, transferred.DepartmentId));
        events.Verify(e => e.DispatchAsync(It.IsAny<ChatSessionAcceptedEvent>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AcceptAsync_ASecondAttemptKeepsATicketEditMadeInBetween()
    {
        using var lease = TestDatabase.LeaseDatabase();
        var plain = new DbContextOptionsBuilder<EscalatedDbContext>();
        lease.Configure(plain);
        await using var other = new EscalatedDbContext(plain.Options);
        lease.CreateTables(other);
        var failure = new RetryingDatabase.FailFirstCommit { Armed = false };
        var rolledBack = new AfterRollback();
        await using var db = new EscalatedDbContext(new DbContextOptionsBuilder<EscalatedDbContext>(plain.Options)
            .UseRetries(failure).AddInterceptors(rolledBack).Options);
        var events = TestHelpers.MockEventDispatcher();
        var service = new ChatSessionService(db, new TicketService(db, events.Object, TestHelpers.DefaultOptions()),
            new ChatRoutingService(db), events.Object, TestHelpers.DefaultOptions());
        var session = await service.StartAsync("Visitor");
        failure.Armed = true;
        rolledBack.Then = () => other.Tickets.ExecuteUpdateAsync(s => s.SetProperty(t => t.Subject, "Newer"));

        await service.AcceptAsync(session.Id, agentId: "1");

        Assert.Equal(2, failure.Commits);
        var ticket = await other.Tickets.AsNoTracking().SingleAsync();
        Assert.Equal(("Newer", "1"), (ticket.Subject, ticket.AssignedTo));
    }

    /// <summary>A transfer whose first commit fails; <paramref name="between"/> runs before the second attempt.</summary>
    private static async Task<(Exception? Failure, ChatSession Session, Ticket Ticket)> TransferTwiceAsync(Func<EscalatedDbContext, Task> between)
    {
        using var lease = TestDatabase.LeaseDatabase();
        var plain = new DbContextOptionsBuilder<EscalatedDbContext>();
        lease.Configure(plain);
        await using var other = new EscalatedDbContext(plain.Options);
        lease.CreateTables(other);
        var failure = new RetryingDatabase.FailFirstCommit { Armed = false };
        var rolledBack = new AfterRollback();
        await using var db = new EscalatedDbContext(new DbContextOptionsBuilder<EscalatedDbContext>(plain.Options)
            .UseRetries(failure).AddInterceptors(rolledBack).Options);
        var events = TestHelpers.MockEventDispatcher();
        var service = new ChatSessionService(db, new TicketService(db, events.Object, TestHelpers.DefaultOptions()),
            new ChatRoutingService(db), events.Object, TestHelpers.DefaultOptions());
        var session = await service.StartAsync("Visitor");
        await service.AcceptAsync(session.Id, agentId: "1");
        failure.Armed = true;
        rolledBack.Arm(() => between(other));

        var thrown = await Record.ExceptionAsync(() => service.TransferAsync(session.Id, "2", null));
        await db.SaveChangesAsync();

        return (thrown, await other.ChatSessions.AsNoTracking().SingleAsync(), await other.Tickets.AsNoTracking().SingleAsync());
    }

    [Fact]
    public async Task TransferAsync_ASecondAttemptDoesNotReopenAChatThatEndedInBetween()
    {
        var (failure, session, ticket) = await TransferTwiceAsync(async other =>
        {
            await other.ChatSessions.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "ended"));
            await other.Tickets.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, TicketStatus.Resolved));
        });

        Assert.IsType<ChatTransferRefusedException>(failure);
        Assert.Equal(("ended", "1"), (session.Status, session.AgentId));
        Assert.Equal((TicketStatus.Resolved, "1"), (ticket.Status, ticket.AssignedTo));
    }

    [Fact]
    public async Task TransferAsync_ASecondAttemptKeepsEditsMadeInBetween()
    {
        var (failure, session, ticket) = await TransferTwiceAsync(async other =>
        {
            await other.ChatSessions.ExecuteUpdateAsync(s => s.SetProperty(c => c.VisitorName, "Newer"));
            await other.Tickets.ExecuteUpdateAsync(s => s.SetProperty(t => t.Subject, "Newer"));
        });

        Assert.Null(failure);
        Assert.Equal(("Newer", "active", "2"), (session.VisitorName, session.Status, session.AgentId));
        Assert.Equal(("Newer", "2"), (ticket.Subject, ticket.AssignedTo));
    }

    [Fact]
    public async Task TransferAsync_SavesWhatTheCallerAddedOnce()
    {
        var db = TestHelpers.CreateInMemoryDb();
        var events = TestHelpers.MockEventDispatcher();
        var service = new ChatSessionService(db, new TicketService(db, events.Object, TestHelpers.DefaultOptions()),
            new ChatRoutingService(db), events.Object, TestHelpers.DefaultOptions());
        var session = await service.StartAsync("Visitor");
        var department = new Department { Name = "Billing", Slug = "billing" };
        db.Departments.Add(department);
        await db.SaveChangesAsync();
        db.Replies.Add(new Reply { TicketId = session.TicketId, Body = "Handing over", IsInternalNote = true });

        await service.TransferAsync(session.Id, "2", department.Id);
        await db.SaveChangesAsync();

        Assert.Equal("Handing over", (await db.Replies.AsNoTracking().SingleAsync()).Body);
        Assert.Equal(department.Id, (await db.Tickets.AsNoTracking().SingleAsync()).DepartmentId);
    }
}
