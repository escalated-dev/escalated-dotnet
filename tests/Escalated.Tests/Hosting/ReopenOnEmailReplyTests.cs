using Escalated.Configuration;
using Escalated.Enums;
using Escalated.Services.Email;
using Escalated.Services.Email.Inbound;
using Escalated.Tests.Services.Email;
using Xunit;
using static Escalated.Tests.Hosting.AgentEmailReplyTests;

namespace Escalated.Tests.Hosting;

/// <summary>
/// Reopening a resolved or closed ticket after an emailed reply, and cutting quoted
/// history off requester replies, as escalated-laravel's ReopenOnEmailReplyTest and
/// RequesterQuotedReplyTest.
/// </summary>
public class ReopenOnEmailReplyTests
{
    private static InboundMessage RequesterEmail(int ticketId, string text = "Still broken.") => new()
    {
        FromEmail = "sam@customer.test",
        FromName = "Sam",
        ToEmail = MessageIdUtil.BuildReplyTo(ticketId, Secret, Domain)!,
        Subject = "RE: Printer on fire",
        BodyText = text,
        MessageId = $"<{Guid.NewGuid():N}@customer.test>",
    };

    private static async Task<TicketStatus> EmailedReplyAsync(string kind, TicketStatus from, Action<EscalatedOptions>? configure = null,
        (string Key, string Value)? setting = null, string? text = null)
    {
        var (host, _, id) = await StartAsync(configure, from);
        await using var _h = host;
        if (setting is { } s) await SetAsync(host, s.Key, s.Value);

        var (result, _) = kind == InboundEmailSettings.RequesterReply
            ? await ProcessAsync(host, RequesterEmail(id))
            : await ProcessAsync(host, AgentEmail(AgentAddress(id), text: text ?? "Fixed it."));
        Assert.Equal(ProcessOutcome.RepliedToExisting, result.Outcome);

        return await StatusAsync(host, id);
    }

    private static void SetMode(EscalatedOptions o, string kind, string mode)
    {
        if (kind == InboundEmailSettings.RequesterReply) o.Email.ReopenOnReply.Requester = mode;
        else o.Email.ReopenOnReply.Agent = mode;
    }

    [Theory]
    [InlineData("requester", "always", TicketStatus.Resolved, TicketStatus.Reopened)]
    [InlineData("requester", "always", TicketStatus.Closed, TicketStatus.Reopened)]
    [InlineData("requester", "resolved_only", TicketStatus.Resolved, TicketStatus.Reopened)]
    [InlineData("requester", "resolved_only", TicketStatus.Closed, TicketStatus.Closed)]
    [InlineData("requester", "never", TicketStatus.Resolved, TicketStatus.Resolved)]
    [InlineData("requester", "never", TicketStatus.Closed, TicketStatus.Closed)]
    [InlineData("agent", "always", TicketStatus.Resolved, TicketStatus.Reopened)]
    [InlineData("agent", "always", TicketStatus.Closed, TicketStatus.Reopened)]
    [InlineData("agent", "resolved_only", TicketStatus.Resolved, TicketStatus.Reopened)]
    [InlineData("agent", "resolved_only", TicketStatus.Closed, TicketStatus.Closed)]
    [InlineData("agent", "never", TicketStatus.Resolved, TicketStatus.Resolved)]
    [InlineData("agent", "never", TicketStatus.Closed, TicketStatus.Closed)]
    public async Task FollowsReopenOnReplyForEachKindOfReplyAndEachValue(string kind, string mode, TicketStatus from, TicketStatus expected)
    {
        Assert.Equal(expected, await EmailedReplyAsync(kind, from, o => SetMode(o, kind, mode)));
    }

    [Fact]
    public async Task ReopensOnRequesterRepliesAndLeavesAgentRepliesAloneByDefault()
    {
        Assert.Equal(TicketStatus.Reopened, await EmailedReplyAsync("requester", TicketStatus.Closed));
        Assert.Equal(TicketStatus.Resolved, await EmailedReplyAsync("agent", TicketStatus.Resolved));
    }

    [Fact]
    public async Task FallsBackToTheDefaultsWhenConfigHoldsAnUnknownValue()
    {
        Assert.Equal(TicketStatus.Reopened, await EmailedReplyAsync("requester", TicketStatus.Resolved, o => o.Email.ReopenOnReply.Requester = "sometimes"));
        Assert.Equal(TicketStatus.Resolved, await EmailedReplyAsync("agent", TicketStatus.Resolved, o => o.Email.ReopenOnReply.Agent = "sometimes"));
    }

    [Theory]
    [InlineData("requester", "always", "never", TicketStatus.Resolved)]
    [InlineData("agent", "never", "always", TicketStatus.Reopened)]
    public async Task LetsTheAdminSettingOverrideConfig(string kind, string configured, string saved, TicketStatus expected)
    {
        Assert.Equal(expected, await EmailedReplyAsync(kind, TicketStatus.Resolved, o => SetMode(o, kind, configured), ($"reopen_on_{kind}_reply", saved)));
    }

    [Fact]
    public async Task DoesNotReopenForAnInternalNoteSentByEmail()
    {
        Assert.Equal(TicketStatus.Resolved,
            await EmailedReplyAsync("agent", TicketStatus.Resolved, o => o.Email.ReopenOnReply.Agent = "always", text: "#note\nChecked the logs."));
    }

    // --- Quoted history on requester replies ---

    private static async Task<string> RequesterReplyBodyAsync(Action<EscalatedOptions>? configure = null, bool setting = false)
    {
        var (host, _, id) = await StartAsync(configure);
        await using var _h = host;
        if (setting) await SetAsync(host, InboundEmailSettings.StripQuotedRequesterRepliesKey, "1");

        await ProcessAsync(host, RequesterEmail(id, EmailReplyFixtures.Read("gmail.txt")));

        return Assert.Single(await RepliesAsync(host)).Body;
    }

    [Fact]
    public async Task KeepsARequesterReplyWholeByDefaultAsBefore()
    {
        Assert.Equal(EmailReplyFixtures.Read("gmail.txt"), await RequesterReplyBodyAsync());
    }

    [Fact]
    public async Task CutsQuotedHistoryFromARequesterReplyWhenTurnedOnInConfig()
    {
        Assert.Equal("I've reset the printer queue. Can you try again and let me know?\n\nDana",
            await RequesterReplyBodyAsync(o => o.Email.StripQuotedRequesterReplies = true));
    }

    [Fact]
    public async Task CutsQuotedHistoryFromARequesterReplyWhenTurnedOnInSettings()
    {
        Assert.Equal("I've reset the printer queue. Can you try again and let me know?\n\nDana",
            await RequesterReplyBodyAsync(setting: true));
    }

    [Fact]
    public async Task OpensANewTicketFromAForwardedMessageWithItsQuotedHistoryIntact()
    {
        var (host, _, _) = await StartAsync(o => o.Email.StripQuotedRequesterReplies = true);
        await using var _h = host;
        var forwarded = "FYI\n\n-----Original Message-----\nFrom: Acme\nSubject: Invoice\n\nPlease pay.";

        var (result, _) = await ProcessAsync(host, new InboundMessage
        {
            FromEmail = "someone@else.test",
            ToEmail = "support@support.example.com",
            Subject = "Fwd: Invoice",
            BodyText = forwarded,
        });

        Assert.Equal(ProcessOutcome.CreatedNew, result.Outcome);
        var description = await host.QueryAsync(db => Task.FromResult(db.Tickets.Single(t => t.Id == result.TicketId).Description));
        Assert.Equal(forwarded, description);
    }
}
