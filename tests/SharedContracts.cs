using System.Diagnostics;
using System.Security.Cryptography;
using Escalated.Models;
using Xunit;
using static Escalated.Tests.Mcp.McpTestHost;

namespace Escalated.Tests.Controllers;

public partial class BrowserExtensionTests
{
    [Fact]
    public async Task SharedStaffContracts()
    {
        var dir = Environment.GetEnvironmentVariable("ESCALATED_CONFORMANCE_DIR")!;
        var session = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var inbound = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using var app = await StartAsync(o => o.Email.InboundSecret = inbound, staffSession: session);
        var department = new Department { Name = "Support", Slug = "support" };
        await app.Host.SeedAsync(async db =>
        {
            db.Add(department);
            db.Add(new Macro { Name = "Raise priority", Actions = """[{"type":"priority","value":"high"}]""" });
            db.Add(new CannedResponse { Title = "Greeting", Body = "Hello!" });
            await db.SaveChangesAsync();
        });
        for (var i = 1; i <= 4; i++)
        {
            await app.TicketAsync(t =>
            {
                t.Reference = "TKT-100" + i;
                t.DepartmentId = department.Id;
                t.AssignedTo = i == 1 ? Agent : null;
            });
        }

        var cookie = "staff_test=" + session;
        var client = app.Host.Client;
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        var env = new Dictionary<string, string>
        {
            ["URL"] = new Uri(client.BaseAddress!, Api).ToString(),
            ["TOKEN"] = await app.TokenAsync(Agent, null),
            ["REVOCABLE_TOKEN"] = await app.TokenAsync(Agent, null),
            ["ADMIN_TOKEN"] = await app.TokenAsync(Admin, null, """["agent","admin"]"""),
            ["MCP_TOKEN"] = app.Token,
            ["WEB_SESSION"] = cookie,
            ["WEB_PREFIX"] = "/support",
            ["PAGES"] = Path.Combine(AppContext.BaseDirectory, "Fixtures", "escalated-pages.json"),
            ["POSTMARK_TOKEN"] = inbound,
            ["POSTMARK_AUTH"] = "inbound-secret",
            ["POSTMARK_PATH"] = "/support/webhook/email/inbound?adapter=postmark",
            ["CONNECT_CODE"] = await Approve(client),
            ["CONNECT_CODE_2"] = await Approve(client),
            ["CONNECT_REDIRECT_URI"] = Redirect,
            ["CONNECT_VERIFIER"] = Verifier,
            ["FORBIDDEN_TRANSITION"] = "open:live",
        };
        var failed = new List<string>();
        foreach (var suite in new[] { "staff", "mail", "mcp", "ui" })
        {
            var options = new ProcessStartInfo("node") { WorkingDirectory = dir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            options.ArgumentList.Add("node_modules/vitest/vitest.mjs");
            options.ArgumentList.Add("run");
            if (suite != "staff")
            {
                options.ArgumentList.Add("--config");
                options.ArgumentList.Add($"vitest.{suite}.config.ts");
            }
            if (suite == "mail") env["TOKEN"] = await app.TokenAsync(Agent, null);
            foreach (var (key, val) in env) options.Environment["ESCALATED_CONFORMANCE_" + key] = val;
            using var process = Process.Start(options)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var report = await output + await errors;
            foreach (var secret in env.Values) report = report.Replace(secret, "***");
            Console.WriteLine(report);
            if (process.ExitCode != 0) failed.Add(suite);
        }
        Assert.Empty(failed);
    }
}
