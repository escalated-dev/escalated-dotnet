using Escalated.Authorization;
using Escalated.Data;
using Escalated.Models;
using Escalated.Services.Ai;
using Escalated.Ui;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Escalated.Controllers.Ui;

/// <summary>
/// AI assist for agents (docs/ai-assist.md), with escalated-laravel's routes and
/// answers (<c>Agent/AiAssistController</c>): draft a reply, summarize a ticket,
/// rewrite composer text. JSON only. Each answers 404 while its feature is off,
/// before any outbound request; a ticket the agent cannot see is 404 too, checked
/// before the rate limit and the provider.
/// </summary>
[Route("support/agent")]
[Authorize(Policy = EscalatedPolicies.Agent)]
[EscalatedPage]
public class AgentAiAssistController : ControllerBase
{
    private readonly AiSettings _settings;
    private readonly AiAssistService _assist;
    private readonly EscalatedDbContext _db;

    public AgentAiAssistController(AiSettings settings, AiAssistService assist, EscalatedDbContext db)
    {
        _settings = settings;
        _assist = assist;
        _db = db;
    }

    /// <summary><c>escalated.agent.tickets.ai.suggest-reply</c>: <c>{draft}</c>.</summary>
    [HttpPost("tickets/" + TicketPageControllerBase.Reference + "/ai/suggest-reply")]
    public async Task<IActionResult> SuggestReply(string reference, CancellationToken ct)
    {
        if (!await _settings.FeatureEnabledAsync("suggest_reply", ct)) return NotFound();
        var ticket = await FindAsync(reference, ct);
        if (ticket is null) return NotFound();

        var kbBase = $"{Request.Scheme}://{Request.Host}{Request.PathBase}";
        return await AnswerAsync(async () => new { draft = await _assist.SuggestReplyAsync(ticket, this.CurrentUserId(), kbBase, ct) }, ct);
    }

    /// <summary><c>escalated.agent.tickets.ai.summarize</c>: <c>{summary}</c>.</summary>
    [HttpPost("tickets/" + TicketPageControllerBase.Reference + "/ai/summarize")]
    public async Task<IActionResult> Summarize(string reference, CancellationToken ct)
    {
        if (!await _settings.FeatureEnabledAsync("summarize", ct)) return NotFound();
        var ticket = await FindAsync(reference, ct);
        if (ticket is null) return NotFound();

        return await AnswerAsync(async () => new { summary = await _assist.SummarizeAsync(ticket, this.CurrentUserId(), ct) }, ct);
    }

    /// <summary><c>escalated.agent.ai.rewrite</c>: <c>{text}</c> from <c>{text, action, language?}</c>.</summary>
    [HttpPost("ai/rewrite")]
    public async Task<IActionResult> Rewrite(CancellationToken ct)
    {
        if (!await _settings.FeatureEnabledAsync("rewrite", ct)) return NotFound();

        var input = await UiInput.ReadAsync(Request, ct);
        var errors = new Dictionary<string, string[]>();
        var text = input.String("text");
        if (text is null) errors["text"] = new[] { "The text field is required." };
        else if (text.Length > AiAssistService.MaxRewriteCharacters) errors["text"] = new[] { $"The text field must not be greater than {AiAssistService.MaxRewriteCharacters} characters." };

        var action = input.String("action");
        if (action is null) errors["action"] = new[] { "The action field is required." };
        else if (!AiAssistService.RewriteActions.Contains(action)) errors["action"] = new[] { "The selected action is invalid." };

        var language = input.String("language");
        if (language is null && action == "translate") errors["language"] = new[] { "The language field is required when action is translate." };
        else if (language is { Length: > 60 }) errors["language"] = new[] { "The language field must not be greater than 60 characters." };

        if (errors.Count > 0) return UnprocessableEntity(new { message = errors.First().Value[0], errors });

        return await AnswerAsync(async () => new { text = await _assist.RewriteAsync(text!, action!, language, this.CurrentUserId(), ct) }, ct);
    }

    private Task<Ticket?> FindAsync(string reference, CancellationToken ct) =>
        _db.Tickets.AsNoTracking().Include(t => t.Department).FirstOrDefaultAsync(t => t.Reference == reference, ct);

    private async Task<IActionResult> AnswerAsync(Func<Task<object>> call, CancellationToken ct)
    {
        var agentId = this.CurrentUserId();
        if (!await _assist.AttemptAsync(agentId, ct))
        {
            Response.Headers.RetryAfter = _assist.RetryAfter(agentId).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Too many AI requests. Try again in a minute." });
        }

        try
        {
            return Ok(await call());
        }
        catch (AiProviderException e)
        {
            return UnprocessableEntity(new { message = e.Message });
        }
    }
}
