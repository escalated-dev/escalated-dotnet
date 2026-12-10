using System.Text.RegularExpressions;
using Escalated.Configuration;
using Microsoft.Extensions.Options;

namespace Escalated.Services.Email;

/// <summary>
/// The reply-by-email options an admin can change on the Settings page. Each one
/// reads the stored setting first and falls back to <see cref="EmailOptions"/>, so a
/// host that never opens the Settings page keeps whatever its configuration says.
///
/// <code>
/// Setting key                           Configuration (Escalated:Email:)       Default
/// agent_replies_enabled                 AgentReplies:Enabled                   false
/// agent_replies_require_authentication  AgentReplies:RequireAuthentication     true
/// agent_replies_allowed_domains         AgentReplies:AllowedDomains            [] (any)
/// agent_replies_notify_on_rejection     AgentReplies:NotifyOnRejection         true
/// agent_replies_trusted_authserv_ids    AgentReplies:TrustedAuthservIds        [] (none)
/// reopen_on_requester_reply             ReopenOnReply:Requester                always
/// reopen_on_agent_reply                 ReopenOnReply:Agent                    never
/// strip_quoted_requester_replies        StripQuotedRequesterReplies            false
/// </code>
///
/// Same keys and defaults as escalated-laravel's <c>Support/InboundEmailSettings</c>.
/// </summary>
public class InboundEmailSettings
{
    public const string AgentRepliesEnabledKey = "agent_replies_enabled";
    public const string AgentRepliesRequireAuthenticationKey = "agent_replies_require_authentication";
    public const string AgentRepliesAllowedDomainsKey = "agent_replies_allowed_domains";
    public const string AgentRepliesNotifyOnRejectionKey = "agent_replies_notify_on_rejection";
    public const string AgentRepliesTrustedAuthservIdsKey = "agent_replies_trusted_authserv_ids";
    public const string ReopenOnRequesterReplyKey = "reopen_on_requester_reply";
    public const string ReopenOnAgentReplyKey = "reopen_on_agent_reply";
    public const string StripQuotedRequesterRepliesKey = "strip_quoted_requester_replies";

    /// <summary>Agent reply by email, which also needs <see cref="EmailOptions.InboundSecret"/>.</summary>
    public static readonly IReadOnlyList<string> AgentReplyKeys = new[]
    {
        AgentRepliesEnabledKey, AgentRepliesRequireAuthenticationKey, AgentRepliesAllowedDomainsKey,
        AgentRepliesNotifyOnRejectionKey, AgentRepliesTrustedAuthservIdsKey,
    };

    /// <summary>The reopen and quoted-history options, which apply to every emailed reply.</summary>
    public static readonly IReadOnlyList<string> ReplyHandlingKeys = new[]
    {
        ReopenOnRequesterReplyKey, ReopenOnAgentReplyKey, StripQuotedRequesterRepliesKey,
    };

    /// <summary>Reopen a resolved or closed ticket.</summary>
    public const string ReopenAlways = "always";

    /// <summary>Reopen a resolved ticket; leave a closed one closed.</summary>
    public const string ReopenResolvedOnly = "resolved_only";

    /// <summary>Never change the status.</summary>
    public const string ReopenNever = "never";

    public static readonly IReadOnlyList<string> ReopenModes = new[] { ReopenAlways, ReopenResolvedOnly, ReopenNever };

    /// <summary>A requester's emailed reply.</summary>
    public const string RequesterReply = "requester";

    /// <summary>A staff member's emailed reply.</summary>
    public const string AgentReply = "agent";

    private static readonly Regex ListSeparator = new(@"[\s,;]+", RegexOptions.Compiled);

    private readonly SettingsService _settings;
    private readonly EmailOptions _email;

    public InboundEmailSettings(SettingsService settings, IOptions<EscalatedOptions> options)
        : this(settings, options.Value)
    {
    }

    public InboundEmailSettings(SettingsService settings, EscalatedOptions options)
    {
        _settings = settings;
        _email = options.Email;
    }

    /// <summary>Whether an inbound secret is set: agent reply addresses are signed with it.</summary>
    public bool HasInboundSecret => !string.IsNullOrEmpty(_email.InboundSecret);

    public Task<bool> AgentRepliesEnabledAsync(CancellationToken ct = default) =>
        BoolAsync(AgentRepliesEnabledKey, _email.AgentReplies.Enabled, ct);

    public Task<bool> AgentRepliesRequireAuthenticationAsync(CancellationToken ct = default) =>
        BoolAsync(AgentRepliesRequireAuthenticationKey, _email.AgentReplies.RequireAuthentication, ct);

    public Task<bool> AgentRepliesNotifyOnRejectionAsync(CancellationToken ct = default) =>
        BoolAsync(AgentRepliesNotifyOnRejectionKey, _email.AgentReplies.NotifyOnRejection, ct);

    /// <summary>
    /// Sender domains allowed to post agent replies, lower-cased. Empty means any
    /// domain. Stored as text separated by commas, spaces or new lines.
    /// </summary>
    public async Task<IReadOnlyList<string>> AgentRepliesAllowedDomainsAsync(CancellationToken ct = default)
    {
        var stored = await _settings.GetAsync(AgentRepliesAllowedDomainsKey, null, ct);
        return stored is null ? ParseList(_email.AgentReplies.AllowedDomains) : ParseList(stored);
    }

    /// <summary>
    /// Authentication-Results authserv-ids to trust, lower-cased: the names your
    /// own receiving mail server writes. Empty means no header is trusted, so
    /// agent replies through Postmark or Mailgun cannot pass sender
    /// authentication. SES verdicts do not need it.
    /// </summary>
    public async Task<IReadOnlyList<string>> TrustedAuthservIdsAsync(CancellationToken ct = default)
    {
        var stored = await _settings.GetAsync(AgentRepliesTrustedAuthservIdsKey, null, ct);
        return stored is null ? ParseList(_email.AgentReplies.TrustedAuthservIds) : ParseList(stored);
    }

    /// <summary>
    /// How an emailed reply changes a resolved or closed ticket:
    /// <see cref="ReopenAlways"/>, <see cref="ReopenResolvedOnly"/> or <see cref="ReopenNever"/>.
    /// </summary>
    /// <param name="kind"><see cref="RequesterReply"/> or <see cref="AgentReply"/>.</param>
    public async Task<string> ReopenOnReplyAsync(string kind, CancellationToken ct = default)
    {
        var isAgent = kind == AgentReply;
        var fallback = isAgent ? ReopenNever : ReopenAlways;
        var configured = isAgent ? _email.ReopenOnReply.Agent : _email.ReopenOnReply.Requester;
        configured = IsReopenMode(configured) ? configured : fallback;

        var stored = await _settings.GetAsync(isAgent ? ReopenOnAgentReplyKey : ReopenOnRequesterReplyKey, null, ct);
        return IsReopenMode(stored) ? stored! : configured;
    }

    /// <summary>Whether quoted history is cut from a requester's emailed reply. An agent's is always cut.</summary>
    public Task<bool> StripQuotedRequesterRepliesAsync(CancellationToken ct = default) =>
        BoolAsync(StripQuotedRequesterRepliesKey, _email.StripQuotedRequesterReplies, ct);

    /// <summary>
    /// Whether notifications carry the "reply above this line" marker: only when
    /// something cuts at it, so mail is unchanged for installs that use neither option.
    /// </summary>
    public async Task<bool> ReplyMarkerEnabledAsync(CancellationToken ct = default) =>
        await AgentRepliesEnabledAsync(ct) || await StripQuotedRequesterRepliesAsync(ct);

    public static bool IsReopenMode(string? value) => value is not null && ReopenModes.Contains(value);

    /// <summary>Split a list of domains or authserv-ids, lower-cased, without duplicates.</summary>
    public static IReadOnlyList<string> ParseList(string? value) => ParseList(ListSeparator.Split(value ?? string.Empty));

    public static IReadOnlyList<string> ParseList(IEnumerable<string?> items) =>
        items.SelectMany(item => ListSeparator.Split(item ?? string.Empty))
            .Select(item => item.Trim(' ', '\t', '\n', '\r', '\0', '\x0B', '@', '.').ToLowerInvariant())
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private async Task<bool> BoolAsync(string key, bool fallback, CancellationToken ct)
    {
        var stored = (await _settings.GetAsync(key, null, ct))?.Trim().ToLowerInvariant();
        return stored switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => fallback,
        };
    }
}
