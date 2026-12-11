using System.Security.Claims;
using Escalated.Configuration;
using Escalated.Data;
using Escalated.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Escalated.Mcp;

/// <summary>Who a tool call acts as, and the request it came in on.</summary>
public sealed class McpContext
{
    public McpContext(string userId, ClaimsPrincipal user, HttpRequest request, IServiceProvider services,
        EscalatedOptions options, IReadOnlySet<string>? granted, CancellationToken cancellationToken)
    {
        UserId = userId;
        User = user;
        Request = request;
        Services = services;
        Options = options;
        Granted = granted;
        CancellationToken = cancellationToken;
    }

    /// <summary>The host user id of the agent who owns the token.</summary>
    public string UserId { get; }

    public ClaimsPrincipal User { get; }

    public HttpRequest Request { get; }

    public IServiceProvider Services { get; }

    public EscalatedOptions Options { get; }

    /// <summary>The agent's permission slugs while roles &amp; permissions is on; null while it is off.</summary>
    public IReadOnlySet<string>? Granted { get; }

    public CancellationToken CancellationToken { get; }

    public T Get<T>()
        where T : notnull => Services.GetRequiredService<T>();
}

/// <summary>
/// One MCP tool. Tools run as the agent who owns the token, inside that agent's ticket
/// visibility (<see cref="Authorization.TicketAccess"/>), and write through the same services as
/// the agent pages.
/// </summary>
public abstract class McpTool
{
    public abstract string Name { get; }

    public abstract string Title { get; }

    public abstract string Description { get; }

    /// <summary>JSON Schema properties of the arguments object.</summary>
    protected abstract Dictionary<string, object?> Properties();

    protected virtual string[] Required => Array.Empty<string>();

    /// <summary>MCP tool annotations. Hints only: clients must not rely on them.</summary>
    protected virtual Dictionary<string, object?> Annotations() => new()
    {
        ["readOnlyHint"] = true,
        ["openWorldHint"] = false,
    };

    /// <summary>Whether the admin settings offer this tool. Off: not listed, and a call fails with <see cref="DisabledMessage"/>.</summary>
    public virtual Task<bool> EnabledAsync(McpSettings settings, CancellationToken ct) => Task.FromResult(true);

    public virtual string DisabledMessage => $"The {Name} tool is turned off by your Escalated admin.";

    /// <summary>The permission slugs a call with these arguments needs while roles &amp; permissions is on.</summary>
    public virtual IReadOnlyList<string> PermissionsFor(McpArguments arguments) => new[] { "ticket.view" };

    /// <summary>Whether tools/list shows the tool to an agent with these permissions.</summary>
    public virtual bool VisibleWith(IReadOnlySet<string> granted) => PermissionsFor(McpArguments.Empty).All(granted.Contains);

    /// <summary>
    /// Run the tool. Reads its arguments through <paramref name="arguments"/>, which collects
    /// validation failures; a tool returns null after reading when there are any. Returns the
    /// structured result (a JSON object).
    /// </summary>
    public abstract Task<Dictionary<string, object?>?> HandleAsync(McpArguments arguments, McpContext context);

    public Dictionary<string, object?> Definition()
    {
        var schema = new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = Properties(),
            ["additionalProperties"] = false,
        };
        if (Required.Length > 0)
        {
            schema["required"] = Required;
        }

        var annotations = new Dictionary<string, object?> { ["title"] = Title };
        foreach (var (key, value) in Annotations())
        {
            annotations[key] = value;
        }

        return new Dictionary<string, object?>
        {
            ["name"] = Name,
            ["title"] = Title,
            ["description"] = Description,
            ["inputSchema"] = schema,
            ["annotations"] = annotations,
        };
    }

    protected const string ReferenceDescription = "The ticket reference, e.g. ESC-1042, or its numeric id.";

    /// <summary>
    /// The ticket with this reference (ESC-1042) or id, if the agent may see it. A ticket that does
    /// not exist and one the agent may not see get the same answer, so a call cannot tell them apart.
    /// </summary>
    protected static async Task<Ticket> FindTicketAsync(string reference, McpContext context)
    {
        reference = reference.Trim().TrimStart('#');
        var db = context.Get<EscalatedDbContext>();
        var ct = context.CancellationToken;
        Ticket? ticket = null;
        if (reference.Length > 0)
        {
            ticket = await db.Tickets.FirstOrDefaultAsync(t => t.Reference == reference, ct);
            var upper = reference.ToUpperInvariant();
            if (ticket is null && upper != reference)
            {
                ticket = await db.Tickets.FirstOrDefaultAsync(t => t.Reference == upper, ct);
            }

            if (ticket is null && reference.All(char.IsAsciiDigit) && int.TryParse(reference, out var id))
            {
                ticket = await db.Tickets.FirstOrDefaultAsync(t => t.Id == id, ct);
            }
        }

        return ticket ?? throw new ToolException($"Ticket {reference} was not found, or you do not have access to it.");
    }
}
