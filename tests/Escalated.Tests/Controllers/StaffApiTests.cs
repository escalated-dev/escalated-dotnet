using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Escalated.Models;
using Escalated.Enums;
using Xunit;
using static Escalated.Tests.Mcp.McpTestHost;

namespace Escalated.Tests.Controllers;

public class StaffApiTests
{
    [Fact]
    public async Task MobileAndStaffValidationCanCoexist()
    {
        await using var app = await StartAsync(o => o.ApiAuth.Validate = value =>
            Task.FromResult<Dictionary<string, object?>?>(new Dictionary<string, object?> { ["name"] = "Mobile" }));
        var client = app.Host.Client;
        var path = "/support/api/v1/auth/validate";
        var mobile = await client.PostAsJsonAsync(path, new { token = "mobile" });
        Assert.Equal(HttpStatusCode.OK, mobile.StatusCode);
        Assert.Contains("Mobile", await mobile.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(path, null)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await app.TokenAsync(Agent, null));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(path, null)).StatusCode);
    }

    [Fact]
    public async Task MacroRouteAnswersAsTheStaffContractSays()
    {
        await using var app = await StartAsync();
        var ticket = await app.TicketAsync();
        var shared = new Macro { Name = "Raise priority", Actions = """[{"type":"priority","value":"high"}]""" };
        var hidden = new Macro { Name = "Private", IsShared = false, CreatedBy = OtherAgent, Actions = """[{"type":"priority","value":"urgent"}]""" };
        await app.Host.SeedAsync(async db =>
        {
            db.AddRange(shared, hidden);
            await db.SaveChangesAsync();
        });
        var client = app.Host.Client;
        var path = "/support/api/v1/tickets/" + ticket.Reference + "/macro";
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await app.TokenAsync(Agent, null));
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(path, new { macro_id = hidden.Id })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(path, new { macro_id = 2147483000 })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync(path, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync(path, new { macro_id = "abc" })).StatusCode);
        var applied = await client.PostAsJsonAsync(path, new { macro_id = shared.Id });
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        Assert.Equal("Macro \"Raise priority\" applied.", (await applied.Content.ReadFromJsonAsync<Dictionary<string, string>>())!["message"]);
        Assert.Equal(TicketPriority.High, await app.Host.QueryAsync(async db => (await db.Tickets.FindAsync(ticket.Id))!.Priority));
    }

    [Fact]
    public async Task StaffTokenCannotEscalateThroughMacrosOrAdminAbility()
    {
        var grants = new HashSet<string> { "ticket.view", "ticket.edit", "macro.view", "ticket.delete" };
        await using var app = await StartAsync(o => o.Access.StaffPermissions = (_, _) =>
            Task.FromResult<IReadOnlySet<string>>(grants));
        var ticket = await app.TicketAsync();
        var macro = new Macro { Name = "Close", Actions = """[{"type":"status","value":"closed"}]""" };
        await app.Host.SeedAsync(async db =>
        {
            db.Add(macro);
            await db.SaveChangesAsync();
        });
        var client = app.Host.Client;
        var path = "/support/api/v1/tickets/" + ticket.Reference;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await app.TokenAsync(Agent, null, """["admin","agent"]"""));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync(path + "/status", new { status = "closed" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path + "/macro", new { macro_id = macro.Id })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(path)).StatusCode);
        grants.Clear();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(TicketStatus.Open, await app.Host.QueryAsync(async db => (await db.Tickets.FindAsync(ticket.Id))!.Status));
    }
}
