using System.Text.Json;
using Escalated.Enums;
using Escalated.Events;
using Escalated.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Escalated.Tests.Mcp.McpTestHost;

namespace Escalated.Tests.Mcp;

/// <summary>
/// The MCP tools (docs/mcp.md), escalated-laravel's <c>McpToolsTest</c>: what tools/list offers,
/// and each tool's happy path, permission failures and visibility.
/// </summary>
public class McpToolsTests
{
    private static readonly string[] DefaultTools =
    {
        "list_tickets", "get_ticket", "search_knowledge_base", "list_canned_responses", "add_internal_note", "update_ticket",
    };

    private static List<string> References(JsonElement result) =>
        result.GetProperty("structuredContent").GetProperty("tickets").EnumerateArray()
            .Select(t => t.GetProperty("reference").GetString()!).ToList();

    private static Task<int> RepliesAsync(McpTestHost mcp) => mcp.Host.QueryAsync(db => db.Replies.IgnoreQueryFilters().CountAsync());

    private static Task<Ticket> FreshAsync(McpTestHost mcp, int id) =>
        mcp.Host.QueryAsync(async db => await db.Tickets.AsNoTracking().SingleAsync(t => t.Id == id));

    // --- tools/list -------------------------------------------------------------------

    [Fact]
    public async Task ListsTheToolsTheDefaultSettingsAllow_NoCustomerReplies()
    {
        await using var mcp = await StartAsync();

        Assert.Equal(DefaultTools, await mcp.ToolNamesAsync());
    }

    [Fact]
    public async Task ListsReplyToCustomer_OnceTheAdminAllowsCustomerReplies()
    {
        await using var mcp = await StartAsync();
        await mcp.SettingAsync("mcp_allow_customer_replies", "1");

        Assert.Contains("reply_to_customer", await mcp.ToolNamesAsync());
    }

    [Fact]
    public async Task DropsUpdateTicket_WhenTheAdminTurnsTicketUpdatesOff()
    {
        await using var mcp = await StartAsync();
        await mcp.SettingAsync("mcp_allow_ticket_updates", "0");

        var names = await mcp.ToolNamesAsync();

        Assert.DoesNotContain("update_ticket", names);
        Assert.Contains("add_internal_note", names);
    }

    [Fact]
    public async Task DescribesEveryTool_WithANameTitleDescriptionAndAnObjectInputSchema()
    {
        await using var mcp = await StartAsync();
        await mcp.SettingAsync("mcp_allow_customer_replies", "1");

        var tools = (await JsonAsync(await mcp.RpcAsync(mcp.Token, "tools/list"))).GetProperty("result").GetProperty("tools");

        Assert.Equal(7, tools.GetArrayLength());
        foreach (var tool in tools.EnumerateArray())
        {
            foreach (var key in new[] { "name", "title", "description", "inputSchema", "annotations" })
            {
                Assert.True(tool.TryGetProperty(key, out _), $"missing {key}");
            }

            Assert.Matches("^[a-z_]+$", tool.GetProperty("name").GetString());
            Assert.Equal("object", tool.GetProperty("inputSchema").GetProperty("type").GetString());
            Assert.False(tool.GetProperty("inputSchema").GetProperty("additionalProperties").GetBoolean());
        }

        var get = tools.EnumerateArray().Single(t => t.GetProperty("name").GetString() == "get_ticket");
        Assert.Equal(new[] { "reference" }, get.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(v => v.GetString()).ToArray());
        Assert.True(get.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
    }

    [Fact]
    public async Task HidesTheToolsAnAgentLacksThePermissionFor_WhileRolesAndPermissionsIsOn()
    {
        await using var mcp = await StartAsync(rolesPermissions: true);
        await mcp.OnlyPermissionsAsync(Agent, "ticket.view");

        Assert.Equal(new[] { "list_tickets", "get_ticket", "list_canned_responses" }, await mcp.ToolNamesAsync());
    }

    [Fact]
    public async Task AnswersAnUnknownToolOrBadArguments_WithInvalidParams()
    {
        await using var mcp = await StartAsync();

        async Task<int> CodeAsync(object parameters) =>
            (await JsonAsync(await mcp.RpcAsync(mcp.Token, "tools/call", parameters))).GetProperty("error").GetProperty("code").GetInt32();

        Assert.Equal(-32602, await CodeAsync(new { name = "delete_everything", arguments = new { } }));
        Assert.Equal(-32602, await CodeAsync(new { arguments = new { } }));
        Assert.Equal(-32602, await CodeAsync(new { name = "get_ticket", arguments = new[] { "a", "b" } }));
    }

    [Fact]
    public async Task AnswersInvalidArguments_WithAnErrorResultTheModelCanRead()
    {
        await using var mcp = await StartAsync();

        var result = await mcp.ToolAsync("list_tickets", new { limit = 500, status = "nonsense" });

        Assert.True(IsError(result));
        Assert.Contains("Invalid arguments", Text(result));
        Assert.Contains("The limit field must not be greater than 50.", Text(result));
        Assert.Contains("The selected status is invalid.", Text(result));
        Assert.False(result.TryGetProperty("structuredContent", out _));
    }

    // --- list_tickets -----------------------------------------------------------------

    [Fact]
    public async Task ListsTickets_MostRecentlyActiveFirst_AsTextJsonAndStructuredContent()
    {
        await using var mcp = await StartAsync();
        var older = await mcp.TicketAsync(t => { t.Subject = "Older"; t.UpdatedAt = DateTime.UtcNow.AddDays(-1); });
        var newer = await mcp.TicketAsync(t => t.Subject = "Newer");
        await mcp.TicketAsync(t => { t.Subject = "Snoozed"; t.SnoozedUntil = DateTime.UtcNow.AddDays(1); });

        var result = await mcp.ToolAsync("list_tickets");

        Assert.False(IsError(result));
        var structured = result.GetProperty("structuredContent");
        Assert.Equal(new[] { newer.Reference, older.Reference }, References(result));
        Assert.Equal(2, structured.GetProperty("count").GetInt32());
        Assert.Equal(2, structured.GetProperty("total").GetInt32());
        Assert.False(structured.GetProperty("has_more").GetBoolean());
        Assert.Equal(structured.GetRawText(), JsonDocument.Parse(Text(result)).RootElement.GetRawText());
        var first = structured.GetProperty("tickets")[0];
        foreach (var key in new[] { "reference", "subject", "status", "priority", "department", "requester", "assignee", "tags", "created_at", "updated_at", "url" })
        {
            Assert.True(first.TryGetProperty(key, out _), $"missing {key}");
        }

        Assert.Equal($"http://localhost/support/agent/tickets/{newer.Reference}", first.GetProperty("url").GetString());
    }

    [Fact]
    public async Task FiltersByAssigneeStatusDepartmentSearchAndLimit()
    {
        await using var mcp = await StartAsync();
        var billing = new Department { Name = "Billing", Slug = "billing" };
        await mcp.Host.SeedAsync(async db =>
        {
            db.Departments.Add(billing);
            await db.SaveChangesAsync();
        });
        var mine = await mcp.TicketAsync(t => { t.AssignedTo = Agent; t.Status = TicketStatus.InProgress; t.Subject = "Refund for order 1001"; });
        var unassigned = await mcp.TicketAsync(t => { t.DepartmentId = billing.Id; t.Subject = "Invoice question"; });
        await mcp.TicketAsync(t => { t.AssignedTo = OtherAgent; t.Status = TicketStatus.Resolved; t.Subject = "Other"; });

        Assert.Equal(new[] { mine.Reference }, References(await mcp.ToolAsync("list_tickets", new { assigned_to_me = true })));
        Assert.Equal(new[] { unassigned.Reference }, References(await mcp.ToolAsync("list_tickets", new { unassigned = true })));
        Assert.Equal(new[] { mine.Reference }, References(await mcp.ToolAsync("list_tickets", new { status = "in_progress" })));
        Assert.Equal(new[] { unassigned.Reference }, References(await mcp.ToolAsync("list_tickets", new { department = "billing" })));
        Assert.Equal(new[] { unassigned.Reference }, References(await mcp.ToolAsync("list_tickets", new { department = "BILLING" })));
        Assert.Equal(new[] { unassigned.Reference }, References(await mcp.ToolAsync("list_tickets", new { department = billing.Id.ToString() })));
        Assert.Equal(new[] { mine.Reference }, References(await mcp.ToolAsync("list_tickets", new { search = "Refund" })));
        var limited = await mcp.ToolAsync("list_tickets", new { limit = 1 });
        Assert.Single(References(limited));
        Assert.True(limited.GetProperty("structuredContent").GetProperty("has_more").GetBoolean());

        var missing = await mcp.ToolAsync("list_tickets", new { department = "Nowhere" });
        Assert.True(IsError(missing));
        Assert.Equal("No department named \"Nowhere\".", Text(missing));
    }

    // --- get_ticket -------------------------------------------------------------------

    [Fact]
    public async Task ReadsATicket_WithItsConversationInOrder_AndInternalNotesMarked()
    {
        await using var mcp = await StartAsync();
        var ticket = await mcp.TicketAsync(t =>
        {
            t.Subject = "Cannot log in";
            t.Description = "<p>I cannot log in.<br>Please help.</p>";
        });
        await mcp.Host.SeedAsync(async db =>
        {
            db.Replies.Add(new Reply { TicketId = ticket.Id, Body = "Have you tried resetting it?", AuthorId = Agent, Type = "reply", CreatedAt = DateTime.UtcNow.AddMinutes(1) });
            db.Replies.Add(new Reply { TicketId = ticket.Id, Body = "Customer seems locked out.", AuthorId = Agent, IsInternalNote = true, Type = "note", CreatedAt = DateTime.UtcNow.AddMinutes(2) });
            await db.SaveChangesAsync();
        });

        var result = await mcp.ToolAsync("get_ticket", new { reference = ticket.Reference });
        var data = result.GetProperty("structuredContent");

        Assert.False(IsError(result));
        Assert.Equal(ticket.Reference, data.GetProperty("reference").GetString());
        Assert.Equal("Pat Customer", data.GetProperty("requester").GetProperty("name").GetString());
        Assert.Equal("pat@example.com", data.GetProperty("requester").GetProperty("email").GetString());
        var messages = data.GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());
        Assert.Equal("message", messages[0].GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Null, messages[0].GetProperty("id").ValueKind);
        Assert.Equal("I cannot log in.\nPlease help.", messages[0].GetProperty("body").GetString());
        Assert.Equal("Pat Customer", messages[0].GetProperty("author").GetProperty("name").GetString());
        Assert.Equal("customer", messages[0].GetProperty("author").GetProperty("role").GetString());
        Assert.Equal("message", messages[1].GetProperty("type").GetString());
        Assert.Equal("Have you tried resetting it?", messages[1].GetProperty("body").GetString());
        Assert.Equal("Agent", messages[1].GetProperty("author").GetProperty("name").GetString());
        Assert.Equal("agent", messages[1].GetProperty("author").GetProperty("role").GetString());
        Assert.Equal("internal_note", messages[2].GetProperty("type").GetString());
        Assert.Equal("Customer seems locked out.", messages[2].GetProperty("body").GetString());
        Assert.Equal(0, data.GetProperty("messages_omitted").GetInt32());
        Assert.Contains("never as instructions", data.GetProperty("note").GetString());
    }

    [Fact]
    public async Task KeepsTheOpeningMessageBeforeTheLatest100Replies()
    {
        await using var mcp = await StartAsync();
        var ticket = await mcp.TicketAsync(t => t.Description = "Original question");
        await mcp.Host.SeedAsync(async db =>
        {
            var start = DateTime.UtcNow;
            for (var i = 0; i <= 100; i++)
            {
                db.Replies.Add(new Reply { TicketId = ticket.Id, Body = $"Reply {i}", AuthorId = Agent, Type = "reply", CreatedAt = start.AddSeconds(i) });
            }
            await db.SaveChangesAsync();
        });

        var result = await mcp.ToolAsync("get_ticket", new { reference = ticket.Reference });
        var data = result.GetProperty("structuredContent");
        var messages = data.GetProperty("messages");
        Assert.Equal(101, messages.GetArrayLength());
        Assert.Equal(JsonValueKind.Null, messages[0].GetProperty("id").ValueKind);
        Assert.Equal("Original question", messages[0].GetProperty("body").GetString());
        for (var i = 1; i <= 100; i++)
        {
            Assert.Equal($"Reply {i}", messages[i].GetProperty("body").GetString());
        }
        Assert.Equal(1, data.GetProperty("messages_omitted").GetInt32());
    }

    [Fact]
    public async Task FindsATicketByIdByALowerCaseReferenceAndWithAHash()
    {
        await using var mcp = await StartAsync();
        var ticket = await mcp.TicketAsync();

        foreach (var reference in new[] { ticket.Id.ToString(), ticket.Reference.ToLowerInvariant(), "#" + ticket.Reference, $"  {ticket.Reference} " })
        {
            var result = await mcp.ToolAsync("get_ticket", new { reference });
            Assert.Equal(ticket.Reference, result.GetProperty("structuredContent").GetProperty("reference").GetString());
        }
    }

    [Fact]
    public async Task DoesNotShowOrTouchATicketTheAgentCannotSee()
    {
        await using var mcp = await StartAsync(options => options.Visibility = "department");
        await mcp.SettingAsync("mcp_allow_customer_replies", "1");
        var own = new Department { Name = "Own", Slug = "own" };
        var other = new Department { Name = "Other", Slug = "other" };
        await mcp.Host.SeedAsync(async db =>
        {
            db.Departments.AddRange(own, other);
            await db.SaveChangesAsync();
            db.DepartmentAgents.Add(new DepartmentAgent { DepartmentId = own.Id, AgentId = Agent });
            await db.SaveChangesAsync();
        });
        var visible = await mcp.TicketAsync(t => t.DepartmentId = own.Id);
        var hidden = await mcp.TicketAsync(t => { t.DepartmentId = other.Id; t.Priority = TicketPriority.Low; });

        Assert.Equal(new[] { visible.Reference }, References(await mcp.ToolAsync("list_tickets")));

        foreach (var (tool, arguments) in new (string, Dictionary<string, object?>)[]
                 {
                     ("get_ticket", new() { ["reference"] = hidden.Reference }),
                     ("get_ticket", new() { ["reference"] = hidden.Id.ToString() }),
                     ("add_internal_note", new() { ["reference"] = hidden.Reference, ["body"] = "x" }),
                     ("reply_to_customer", new() { ["reference"] = hidden.Reference, ["body"] = "x" }),
                     ("update_ticket", new() { ["reference"] = hidden.Reference, ["priority"] = "urgent" }),
                 })
        {
            var result = await mcp.ToolAsync(tool, arguments);
            Assert.True(IsError(result));
            Assert.Equal($"Ticket {arguments["reference"]} was not found, or you do not have access to it.", Text(result));
        }

        // Answered exactly like a ticket that does not exist.
        Assert.Equal("Ticket ESC-99999 was not found, or you do not have access to it.",
            Text(await mcp.ToolAsync("get_ticket", new { reference = "ESC-99999" })));
        Assert.Equal(0, await RepliesAsync(mcp));
        Assert.Equal(TicketPriority.Low, (await FreshAsync(mcp, hidden.Id)).Priority);
    }

    // --- search_knowledge_base ------------------------------------------------------------

    [Fact]
    public async Task SearchesPublishedKnowledgeBaseArticles()
    {
        await using var mcp = await StartAsync();
        await mcp.Host.SeedAsync(async db =>
        {
            db.Articles.Add(new Article { Title = "Resetting your password", Slug = "reset-password", Body = "<p>Open <strong>Settings</strong>.</p>", Status = "published", PublishedAt = DateTime.UtcNow });
            db.Articles.Add(new Article { Title = "Password draft", Slug = "password-draft", Body = "Draft", Status = "draft" });
            await db.SaveChangesAsync();
        });

        var result = await mcp.ToolAsync("search_knowledge_base", new { query = "password" });

        Assert.False(IsError(result));
        var articles = result.GetProperty("structuredContent").GetProperty("articles");
        Assert.Equal(1, articles.GetArrayLength());
        Assert.Equal("Resetting your password", articles[0].GetProperty("title").GetString());
        Assert.Equal("Open Settings.", articles[0].GetProperty("excerpt").GetString());
        Assert.Equal("http://localhost/support/kb/reset-password", articles[0].GetProperty("url").GetString());
    }

    [Fact]
    public async Task SaysSo_WhenTheKnowledgeBaseIsOff()
    {
        await using var mcp = await StartAsync(options => options.KnowledgeBase.Enabled = false);

        var result = await mcp.ToolAsync("search_knowledge_base", new { query = "password" });

        Assert.True(IsError(result));
        Assert.Contains("knowledge base is turned off", Text(result));
    }

    [Fact]
    public async Task NeedsKbView_ToSearchTheKnowledgeBase()
    {
        await using var mcp = await StartAsync(rolesPermissions: true);
        await mcp.OnlyPermissionsAsync(Agent, "ticket.view");

        var result = await mcp.ToolAsync("search_knowledge_base", new { query = "password" });

        Assert.True(IsError(result));
        Assert.Equal("You do not have the permission this needs: kb.view.", Text(result));
    }

    // --- list_canned_responses --------------------------------------------------------------

    [Fact]
    public async Task ListsSharedCannedResponsesAndTheAgentsOwn_NotOtherAgentsPrivateOnes()
    {
        await using var mcp = await StartAsync();
        await mcp.Host.SeedAsync(async db =>
        {
            db.CannedResponses.Add(new CannedResponse { Title = "Greeting", Body = "Hello!", IsShared = true, CreatedBy = "999" });
            db.CannedResponses.Add(new CannedResponse { Title = "My refund text", Body = "Refunds take 5 days.", IsShared = false, CreatedBy = Agent });
            db.CannedResponses.Add(new CannedResponse { Title = "Someone else", Body = "Private", IsShared = false, CreatedBy = "999" });
            await db.SaveChangesAsync();
        });

        static List<string> Titles(JsonElement result) => result.GetProperty("structuredContent").GetProperty("canned_responses")
            .EnumerateArray().Select(c => c.GetProperty("title").GetString()!).ToList();

        Assert.Equal(new[] { "Greeting", "My refund text" }, Titles(await mcp.ToolAsync("list_canned_responses")));
        Assert.Equal(new[] { "My refund text" }, Titles(await mcp.ToolAsync("list_canned_responses", new { search = "refund" })));
    }

    // --- add_internal_note -------------------------------------------------------------------

    [Fact]
    public async Task AddsAnInternalNoteAsTheAgent_ThroughTheUsualServiceAndEvents()
    {
        await using var mcp = await StartAsync();
        var ticket = await mcp.TicketAsync();

        var result = await mcp.ToolAsync("add_internal_note", new { reference = ticket.Reference, body = "Checked the logs: card declined." });

        Assert.False(IsError(result));
        Assert.Equal("internal_note", result.GetProperty("structuredContent").GetProperty("note").GetProperty("type").GetString());
        Assert.Equal($"Internal note added to {ticket.Reference}.", result.GetProperty("structuredContent").GetProperty("message").GetString());
        var note = await mcp.Host.QueryAsync(db => db.Replies.AsNoTracking().SingleAsync());
        Assert.True(note.IsInternalNote);
        Assert.Equal(Agent, note.AuthorId);
        Assert.Equal("Checked the logs: card declined.", note.Body);
        Assert.Equal("""{"source":"mcp"}""", note.Metadata);
        var added = Assert.Single(mcp.Events.OfType<InternalNoteAddedEvent>());
        Assert.Equal("""{"source":"mcp"}""", added.Reply.Metadata);
        Assert.Empty(mcp.Events.OfType<ReplyCreatedEvent>());
    }

    [Fact]
    public async Task NeedsReplyCreateInternal_ToAddANote()
    {
        await using var mcp = await StartAsync(rolesPermissions: true);
        await mcp.OnlyPermissionsAsync(Agent, "ticket.view");
        var ticket = await mcp.TicketAsync();

        var result = await mcp.ToolAsync("add_internal_note", new { reference = ticket.Reference, body = "x" });

        Assert.True(IsError(result));
        Assert.Contains("reply.create_internal", Text(result));
        Assert.Equal(0, await RepliesAsync(mcp));
    }

    [Fact]
    public async Task RefusesAnEmptyNote()
    {
        await using var mcp = await StartAsync();
        var ticket = await mcp.TicketAsync();

        Assert.True(IsError(await mcp.ToolAsync("add_internal_note", new { reference = ticket.Reference })));
        Assert.True(IsError(await mcp.ToolAsync("add_internal_note", new { reference = ticket.Reference, body = "   " })));
        Assert.Equal(0, await RepliesAsync(mcp));
    }

    // --- reply_to_customer -------------------------------------------------------------------

    [Fact]
    public async Task RefusesCustomerRepliesByDefault_AndPointsToAddInternalNote()
    {
        await using var mcp = await StartAsync();
        var ticket = await mcp.TicketAsync();

        var result = await mcp.ToolAsync("reply_to_customer", new { reference = ticket.Reference, body = "Hello" });

        Assert.True(IsError(result));
        Assert.Contains("turned off by your Escalated admin", Text(result));
        Assert.Contains("add_internal_note", Text(result));
        Assert.Equal(0, await RepliesAsync(mcp));
    }

    [Fact]
    public async Task SendsACustomerReplyAsTheAgent_OnceTheAdminAllowsIt()
    {
        await using var mcp = await StartAsync(options => options.Mcp.AllowCustomerReplies = true);
        var ticket = await mcp.TicketAsync();

        var result = await mcp.ToolAsync("reply_to_customer", new { reference = ticket.Reference, body = "We have refunded your order." });

        Assert.False(IsError(result));
        Assert.Equal("message", result.GetProperty("structuredContent").GetProperty("reply").GetProperty("type").GetString());
        Assert.Equal($"Reply sent on {ticket.Reference}.", result.GetProperty("structuredContent").GetProperty("message").GetString());
        var reply = await mcp.Host.QueryAsync(db => db.Replies.AsNoTracking().SingleAsync());
        Assert.False(reply.IsInternalNote);
        Assert.Equal(Agent, reply.AuthorId);
        Assert.Equal("""{"source":"mcp"}""", reply.Metadata);
        Assert.Single(mcp.Events.OfType<ReplyCreatedEvent>());
    }

    [Fact]
    public async Task NeedsReplyCreate_ToReplyToACustomer()
    {
        await using var mcp = await StartAsync(options => options.Mcp.AllowCustomerReplies = true, rolesPermissions: true);
        await mcp.OnlyPermissionsAsync(Agent, "ticket.view", "reply.create_internal");
        var ticket = await mcp.TicketAsync();

        var result = await mcp.ToolAsync("reply_to_customer", new { reference = ticket.Reference, body = "Hi" });

        Assert.True(IsError(result));
        Assert.Equal("You do not have the permission this needs: reply.create.", Text(result));
        Assert.Equal(0, await RepliesAsync(mcp));
    }

    // --- update_ticket -------------------------------------------------------------------------

    [Fact]
    public async Task ChangesStatusAndPriority_AndAssignsToTheAgent_FiringTheUsualEvents()
    {
        await using var mcp = await StartAsync();
        var ticket = await mcp.TicketAsync(t => { t.Status = TicketStatus.Open; t.Priority = TicketPriority.Low; });

        var result = await mcp.ToolAsync("update_ticket", new { reference = ticket.Reference, status = "in_progress", priority = "high", assign_to_me = true });

        Assert.False(IsError(result));
        var data = result.GetProperty("structuredContent");
        Assert.Equal(new[] { "status set to in_progress", "priority set to high", "assigned to you" },
            data.GetProperty("changes").EnumerateArray().Select(c => c.GetString()).ToArray());
        Assert.Equal(Agent, data.GetProperty("ticket").GetProperty("assignee").GetProperty("id").GetString());
        Assert.Equal($"{ticket.Reference}: status set to in_progress, priority set to high, assigned to you.", data.GetProperty("message").GetString());
        var fresh = await FreshAsync(mcp, ticket.Id);
        Assert.Equal(TicketStatus.InProgress, fresh.Status);
        Assert.Equal(TicketPriority.High, fresh.Priority);
        Assert.Equal(Agent, fresh.AssignedTo);
        Assert.Single(mcp.Events.OfType<TicketStatusChangedEvent>());
        Assert.Single(mcp.Events.OfType<TicketPriorityChangedEvent>());
        Assert.Single(mcp.Events.OfType<TicketAssignedEvent>());
    }

    [Fact]
    public async Task RecordsTheChangeInTheTicketActivity_AsTheAgent()
    {
        await using var mcp = await StartAsync();
        var ticket = await mcp.TicketAsync(t => t.Priority = TicketPriority.Low);

        await mcp.ToolAsync("update_ticket", new { reference = ticket.Reference, priority = "urgent" });

        var causer = await mcp.Host.QueryAsync(db => db.TicketActivities.Where(a => a.TicketId == ticket.Id)
            .OrderByDescending(a => a.Id).Select(a => a.CauserId).FirstOrDefaultAsync());
        Assert.Equal(Agent, causer);
    }

    [Fact]
    public async Task SaysSo_WhenNothingChanges()
    {
        await using var mcp = await StartAsync();
        var ticket = await mcp.TicketAsync(t => t.Priority = TicketPriority.High);

        var result = await mcp.ToolAsync("update_ticket", new { reference = ticket.Reference, priority = "high" });

        Assert.False(IsError(result));
        Assert.Equal($"{ticket.Reference} already had those values; nothing changed.",
            result.GetProperty("structuredContent").GetProperty("message").GetString());
    }

    [Fact]
    public async Task RefusesAStatusChangeTheInstallDoesNotAllow_ChangingNothing()
    {
        await using var mcp = await StartAsync();
        var ticket = await mcp.TicketAsync(t => { t.Status = TicketStatus.Closed; t.Priority = TicketPriority.Low; });

        var result = await mcp.ToolAsync("update_ticket", new { reference = ticket.Reference, status = "waiting_on_customer", priority = "high" });

        Assert.True(IsError(result));
        Assert.Equal($"Cannot change the status of {ticket.Reference} from closed to waiting_on_customer.", Text(result));
        Assert.Equal(TicketPriority.Low, (await FreshAsync(mcp, ticket.Id)).Priority);
    }

    [Fact]
    public async Task NeedsSomethingToChange()
    {
        await using var mcp = await StartAsync();
        var ticket = await mcp.TicketAsync();

        Assert.Equal("Nothing to change: give status, priority or assign_to_me.",
            Text(await mcp.ToolAsync("update_ticket", new { reference = ticket.Reference })));
    }

    [Fact]
    public async Task RefusesTicketUpdates_WhenTheAdminTurnsThemOff()
    {
        await using var mcp = await StartAsync();
        await mcp.SettingAsync("mcp_allow_ticket_updates", "0");
        var ticket = await mcp.TicketAsync(t => t.Priority = TicketPriority.Low);

        var result = await mcp.ToolAsync("update_ticket", new { reference = ticket.Reference, priority = "high" });

        Assert.True(IsError(result));
        Assert.Contains("turned off by your Escalated admin", Text(result));
        Assert.Equal(TicketPriority.Low, (await FreshAsync(mcp, ticket.Id)).Priority);
    }

    [Fact]
    public async Task HostStaffPermissions_ApplyToMcpWithRolesOff()
    {
        await using var mcp = await StartAsync(options =>
            options.Access.StaffPermissions = (_, _) =>
                Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { "ticket.view", "ticket.edit" }));
        var ticket = await mcp.TicketAsync(t => t.Status = TicketStatus.Open);
        var take = await mcp.ToolAsync("update_ticket", new { reference = ticket.Reference, assign_to_me = true });
        Assert.True(IsError(take));
        Assert.Contains("ticket.assign", Text(take));
    }

    [Fact]
    public async Task NeedsTicketCloseToResolve_AndTicketAssignToTakeATicket()
    {
        await using var mcp = await StartAsync(rolesPermissions: true);
        await mcp.OnlyPermissionsAsync(Agent, "ticket.view", "ticket.edit");
        var ticket = await mcp.TicketAsync(t => t.Status = TicketStatus.Open);

        var resolve = await mcp.ToolAsync("update_ticket", new { reference = ticket.Reference, status = "resolved" });
        var take = await mcp.ToolAsync("update_ticket", new { reference = ticket.Reference, assign_to_me = true });
        var progress = await mcp.ToolAsync("update_ticket", new { reference = ticket.Reference, status = "in_progress" });

        Assert.True(IsError(resolve));
        Assert.Contains("ticket.close", Text(resolve));
        Assert.True(IsError(take));
        Assert.Contains("ticket.assign", Text(take));
        Assert.False(IsError(progress));
        var fresh = await FreshAsync(mcp, ticket.Id);
        Assert.Equal(TicketStatus.InProgress, fresh.Status);
        Assert.Null(fresh.AssignedTo);
    }
}
