using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Escalated.Services.Email;

/// <summary>
/// Sender-authentication results for an inbound message, as an adapter found
/// them. Built with <see cref="SenderAuthentication.FromAuthenticationResults"/>
/// or <see cref="SenderAuthentication.FromSesReceipt"/>.
/// </summary>
public sealed record SenderAuthenticationResult
{
    /// <summary><see cref="SenderAuthentication.SourceSes"/> or <see cref="SenderAuthentication.SourceHeader"/>.</summary>
    public required string Source { get; init; }

    /// <summary>The authserv-id at the start of an Authentication-Results header, lower-cased. Null for SES.</summary>
    public string? AuthservId { get; init; }

    /// <summary>pass, fail, softfail, neutral, none, ... or null when not reported.</summary>
    public string? Spf { get; init; }

    /// <summary>The domain SPF checked (smtp.mailfrom, or the SES envelope sender).</summary>
    public string? SpfDomain { get; init; }

    public string? Dkim { get; init; }

    /// <summary>The d= domains of the signatures that passed.</summary>
    public IReadOnlyList<string> DkimDomains { get; init; } = Array.Empty<string>();

    public string? Dmarc { get; init; }

    /// <summary>header.from of the DMARC result, when given.</summary>
    public string? DmarcDomain { get; init; }
}

/// <summary>
/// Reads sender-authentication results and judges whether they prove the
/// sender of an agent's emailed reply. Ported from escalated-laravel's
/// <c>Mail/SenderAuthentication</c>.
///
/// <para>Which results count (<see cref="Evaluate"/>): SES verdicts always; an
/// Authentication-Results header only when its authserv-id is on the configured
/// trusted list, so with no list set, header results never pass.</para>
///
/// <para>The rule: DMARC passes, or SPF and DKIM both pass for domains aligned
/// with the From domain. "Aligned" is the From domain itself or a subdomain of
/// it, which is how DMARC's relaxed mode treats the common case without the
/// public suffix list.</para>
/// </summary>
public static class SenderAuthentication
{
    public const string SourceSes = "ses";
    public const string SourceHeader = "authentication-results";

    /// <summary>The sender is proven for the From domain.</summary>
    public const string ResultPass = "pass";

    /// <summary>The results are trusted but do not prove the sender, or are missing.</summary>
    public const string ResultFail = "fail";

    /// <summary>
    /// Header results (Postmark, Mailgun) with no trusted authserv-id configured:
    /// nothing says which Authentication-Results header our own side wrote, so
    /// none is trusted.
    /// </summary>
    public const string ResultNotConfigured = "not_configured";

    private static readonly Regex MethodPattern =
        new(@"^([a-z0-9_-]+)\s*=\s*([a-z0-9_-]+)(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex PropertyPattern =
        new(@"([a-z]+\.[a-z0-9_-]+)\s*=\s*(""[^""]*""|[^\s;]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DkimSignatureDomain =
        new(@"(?:^|;)\s*d\s*=\s*([^;\s]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Parse one Authentication-Results header value (RFC 8601).
    ///
    /// <para>Only pass the first such header on the message: the receiving MTA
    /// adds its own at the top, and anything below it came with the message and
    /// could have been written by the sender. Even the first one is only trusted
    /// once its authserv-id is configured (see <see cref="Evaluate"/>).</para>
    /// </summary>
    public static SenderAuthenticationResult? FromAuthenticationResults(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;

        var parts = StripComments(header).Split(';').Select(p => p.Trim()).ToList();
        var first = parts.Count > 0 ? parts[0] : string.Empty;
        parts.RemoveAt(0);
        var authservId = first.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant() ?? string.Empty;

        string? spf = null, spfDomain = null, dkim = null, dmarc = null, dmarcDomain = null;
        var dkimDomains = new List<string>();

        foreach (var part in parts)
        {
            var match = MethodPattern.Match(part);
            if (!match.Success) continue;

            var method = match.Groups[1].Value.ToLowerInvariant();
            var value = match.Groups[2].Value.ToLowerInvariant();
            var properties = Properties(match.Groups[3].Value);

            if (method == "spf" && spf is null)
            {
                spf = value;
                spfDomain = DomainOf(properties.GetValueOrDefault("smtp.mailfrom") ?? properties.GetValueOrDefault("smtp.helo"));
            }
            else if (method == "dkim")
            {
                // A message can carry several signatures; any one that passes
                // counts, and its domain is what alignment checks.
                if (value == "pass")
                {
                    var domain = DomainOf(properties.GetValueOrDefault("header.d") ?? properties.GetValueOrDefault("header.i"));
                    if (domain is not null && !dkimDomains.Contains(domain)) dkimDomains.Add(domain);
                    dkim = "pass";
                }
                else
                {
                    dkim ??= value;
                }
            }
            else if (method == "dmarc" && dmarc is null)
            {
                dmarc = value;
                dmarcDomain = DomainOf(properties.GetValueOrDefault("header.from"));
            }
        }

        return new SenderAuthenticationResult
        {
            Source = SourceHeader,
            AuthservId = authservId.Length > 0 ? authservId : null,
            Spf = spf,
            SpfDomain = spfDomain,
            Dkim = dkim,
            DkimDomains = dkimDomains,
            Dmarc = dmarc,
            DmarcDomain = dmarcDomain,
        };
    }

    /// <summary>
    /// Find the first Authentication-Results header in an ordered list of
    /// (name, value) pairs, top of the message first, and parse it.
    /// </summary>
    public static SenderAuthenticationResult? FromOrderedHeaders(IEnumerable<(string Name, string Value)> orderedHeaders)
    {
        foreach (var (name, value) in orderedHeaders)
        {
            if (string.Equals(name?.Trim(), "Authentication-Results", StringComparison.OrdinalIgnoreCase))
            {
                return FromAuthenticationResults(value);
            }
        }

        return null;
    }

    /// <summary>
    /// Build results from an SES receipt (<c>receipt.spfVerdict.status</c> and so
    /// on). SES signs the SNS notification, so these verdicts are trusted.
    ///
    /// <para>SES reports verdicts without domains. The SPF domain is taken from
    /// the envelope sender (<c>mail.source</c>). A DKIM domain is recorded only
    /// when the message carries exactly one DKIM-Signature, so the passing
    /// signature is known to be that one.</para>
    /// </summary>
    public static SenderAuthenticationResult? FromSesReceipt(JsonElement receipt, string? envelopeFrom, IReadOnlyList<string>? dkimSignatures = null)
    {
        string? Status(string key) =>
            receipt.ValueKind == JsonValueKind.Object
            && receipt.TryGetProperty(key, out var verdict)
            && verdict.ValueKind == JsonValueKind.Object
            && verdict.TryGetProperty("status", out var status)
            && status.ValueKind == JsonValueKind.String
                ? status.GetString()!.ToLowerInvariant()
                : null;

        return FromSesVerdicts(Status("spfVerdict"), Status("dkimVerdict"), Status("dmarcVerdict"), envelopeFrom, dkimSignatures);
    }

    /// <summary>As <see cref="FromSesReceipt"/>, from the three verdict statuses.</summary>
    public static SenderAuthenticationResult? FromSesVerdicts(string? spf, string? dkim, string? dmarc, string? envelopeFrom, IReadOnlyList<string>? dkimSignatures = null)
    {
        spf = spf?.ToLowerInvariant();
        dkim = dkim?.ToLowerInvariant();
        dmarc = dmarc?.ToLowerInvariant();
        if (spf is null && dkim is null && dmarc is null) return null;

        var dkimDomains = new List<string>();
        if (dkim == "pass" && dkimSignatures is { Count: 1 })
        {
            var match = DkimSignatureDomain.Match(dkimSignatures[0] ?? string.Empty);
            if (match.Success) dkimDomains.Add(match.Groups[1].Value.TrimEnd('.').ToLowerInvariant());
        }

        return new SenderAuthenticationResult
        {
            Source = SourceSes,
            Spf = spf,
            SpfDomain = DomainOf(envelopeFrom),
            Dkim = dkim,
            DkimDomains = dkimDomains,
            Dmarc = dmarc,
        };
    }

    /// <summary>
    /// Judge the sender of a message: <see cref="ResultPass"/>,
    /// <see cref="ResultFail"/> or <see cref="ResultNotConfigured"/>.
    ///
    /// <para>SES receipt verdicts come from Amazon in a signed notification and
    /// are always used. An Authentication-Results header is only trusted when
    /// <paramref name="trustedAuthservIds"/> is set and names the header's
    /// authserv-id: a provider that adds no header of its own would otherwise
    /// pass on a header the sender wrote. With the list empty, header results
    /// (and missing results) give <see cref="ResultNotConfigured"/>. Never fall
    /// back to trusting the first header when the list is empty.</para>
    /// </summary>
    /// <param name="trustedAuthservIds">Lower-cased authserv-ids.</param>
    public static string Evaluate(SenderAuthenticationResult? authentication, string fromDomain, IReadOnlyCollection<string>? trustedAuthservIds = null)
    {
        if (authentication is { Source: SourceSes, Spf: null, Dkim: null, Dmarc: null })
        {
            return ResultNotConfigured;
        }
        if (authentication?.Source != SourceSes)
        {
            if (trustedAuthservIds is null || trustedAuthservIds.Count == 0) return ResultNotConfigured;
            if (authentication is null || !trustedAuthservIds.Contains((authentication.AuthservId ?? string.Empty).ToLowerInvariant()))
            {
                return ResultFail;
            }
        }

        return ResultsPass(authentication!, fromDomain) ? ResultPass : ResultFail;
    }

    /// <summary>Shorthand for <c>Evaluate(...) == ResultPass</c>.</summary>
    public static bool Passes(SenderAuthenticationResult? authentication, string fromDomain, IReadOnlyCollection<string>? trustedAuthservIds = null) =>
        Evaluate(authentication, fromDomain, trustedAuthservIds) == ResultPass;

    private static bool ResultsPass(SenderAuthenticationResult authentication, string fromDomain)
    {
        fromDomain = fromDomain.Trim().ToLowerInvariant();
        if (fromDomain.Length == 0) return false;

        if (authentication.Dmarc == "pass")
        {
            return authentication.DmarcDomain is null || Aligned(authentication.DmarcDomain, fromDomain);
        }

        if (authentication.Spf != "pass" || authentication.Dkim != "pass") return false;
        if (authentication.SpfDomain is null || !Aligned(authentication.SpfDomain, fromDomain)) return false;

        return authentication.DkimDomains.Any(domain => Aligned(domain, fromDomain));
    }

    /// <summary>The authenticated domain is the From domain or a subdomain of it.</summary>
    public static bool Aligned(string authenticatedDomain, string fromDomain)
    {
        authenticatedDomain = authenticatedDomain.Trim().TrimEnd('.').ToLowerInvariant();
        fromDomain = fromDomain.Trim().TrimEnd('.').ToLowerInvariant();

        return authenticatedDomain.Length > 0 && fromDomain.Length > 0
            && (authenticatedDomain == fromDomain || authenticatedDomain.EndsWith("." + fromDomain, StringComparison.Ordinal));
    }

    /// <summary>The domain part of an address, <c>@domain</c>, or a bare domain, lower-cased.</summary>
    public static string? DomainOf(string? value)
    {
        value = (value ?? string.Empty).Trim(' ', '\t', '"', '<', '>');
        if (value.Length == 0) return null;
        var at = value.LastIndexOf('@');
        var domain = (at >= 0 ? value[(at + 1)..] : value).TrimEnd('.').ToLowerInvariant();
        return domain.Length > 0 ? domain : null;
    }

    private static Dictionary<string, string> Properties(string text)
    {
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in PropertyPattern.Matches(text))
        {
            properties.TryAdd(match.Groups[1].Value.ToLowerInvariant(), match.Groups[2].Value.Trim('"'));
        }

        return properties;
    }

    /// <summary>Remove RFC 5322 comments, e.g. "(sender IP is 192.0.2.1)".</summary>
    private static string StripComments(string value)
    {
        var output = new StringBuilder(value.Length);
        var depth = 0;
        var quoted = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\\' && i + 1 < value.Length)
            {
                if (depth == 0) output.Append(c).Append(value[i + 1]);
                i++;
                continue;
            }

            if (c == '"' && depth == 0)
            {
                quoted = !quoted;
            }
            else if (!quoted && c == '(')
            {
                depth++;
                continue;
            }
            else if (!quoted && c == ')' && depth > 0)
            {
                depth--;
                continue;
            }

            if (depth == 0) output.Append(c);
        }

        return output.ToString();
    }
}
