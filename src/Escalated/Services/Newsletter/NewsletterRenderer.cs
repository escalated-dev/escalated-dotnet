using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Escalated.Models;
using Microsoft.AspNetCore.DataProtection;
using NewsletterEntity = Escalated.Models.Newsletter.Newsletter;
using NewsletterTemplate = Escalated.Models.Newsletter.NewsletterTemplate;
using NewsletterDelivery = Escalated.Models.Newsletter.NewsletterDelivery;

namespace Escalated.Services.Newsletter;

/// <summary>
/// Renders a NewsletterDelivery to themed HTML.
///
/// Stage 1: Markdown -> canonical HTML (host integrators register a converter
///          via <see cref="NewsletterRendererOptions.MarkdownToHtml"/>; default is
///          escape+paragraph fallback).
/// Stage 2: Theme wrap via simple string interpolation on a shipped HTML template.
/// Stage 3: Optional click rewriting + tracking pixel injection.
/// </summary>
public class NewsletterRenderer
{
    private static readonly string[] AllowedSchemes = { "http", "https", "mailto", "tel" };
    private static readonly Regex AnchorRegex = new(@"(?i)(<a\s[^>]*\bhref=)(""|')(.*?)\2", RegexOptions.Compiled);
    private static readonly Regex MergeFieldRegex = new(@"\{\{\s*([a-zA-Z0-9_.]+)\s*\}\}", RegexOptions.Compiled);

    private readonly NewsletterRendererOptions _options;

    public NewsletterRenderer(NewsletterRendererOptions options)
    {
        _options = options;
    }

    /// <summary>
    /// The mail for a delivery. Previews and test mails, which have no stored delivery, get
    /// direct links.
    /// </summary>
    public string Render(NewsletterDelivery delivery, NewsletterEntity newsletter, Contact contact, NewsletterTemplate? template = null)
    {
        var themed = RenderUntracked(delivery, newsletter, contact, template);

        if (!_options.TrackingEnabled) return themed;
        return InjectPixel(RewriteLinks(themed, delivery, tracked: delivery.Id > 0), delivery);
    }

    /// <summary>
    /// The page for "view in browser". Its links are direct: it shows the newsletter as it is
    /// now, and only links that were mailed are signed.
    /// </summary>
    public string RenderForBrowser(NewsletterDelivery delivery, NewsletterEntity newsletter, Contact contact, NewsletterTemplate? template = null)
    {
        var themed = RenderUntracked(delivery, newsletter, contact, template);

        if (!_options.TrackingEnabled) return themed;
        return InjectPixel(RewriteLinks(themed, delivery, tracked: false), delivery);
    }

    /// <summary>Whether <paramref name="signature"/> is the one a mailed link to <paramref name="target"/> carries.</summary>
    public bool IsSignedLink(string token, string target, string? signature)
    {
        if (_options.LinkProtector is null || string.IsNullOrEmpty(signature)) return false;
        try
        {
            return _options.LinkProtector.Unprotect(signature) == LinkDigest(token, target);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the newsletter links to <paramref name="target"/>: the check for mail sent before
    /// links were signed.
    /// </summary>
    public bool ContainsLink(string target, NewsletterDelivery delivery, NewsletterEntity newsletter, Contact contact, NewsletterTemplate? template = null) =>
        AnchorRegex.Matches(RenderUntracked(delivery, newsletter, contact, template))
            .Any(m => m.Groups[3].Value == target || WebUtility.HtmlDecode(m.Groups[3].Value) == target);

    private static string LinkDigest(string token, string target) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token + "|" + target)));

    private string RenderUntracked(NewsletterDelivery delivery, NewsletterEntity newsletter, Contact contact, NewsletterTemplate? template)
    {
        var bodyMd = newsletter.BodyMarkdown ?? template?.BodyMarkdown ?? string.Empty;
        var themeSlug = newsletter.Theme ?? template?.Theme ?? _options.DefaultTheme;

        var body = MarkdownToHtml(bodyMd);
        body = ResolveMergeFields(body, contact, delivery);

        return RenderTheme(themeSlug, new Dictionary<string, string>
        {
            ["subject"] = newsletter.Subject ?? string.Empty,
            ["body"] = body,
            ["unsubscribe_url"] = UnsubscribeUrl(delivery),
            ["view_in_browser_url"] = ViewInBrowserUrl(delivery),
            ["brand.name"] = _options.Brand.Name,
            ["brand.accent"] = _options.Brand.Accent,
            ["brand.logo_url"] = _options.Brand.LogoUrl ?? string.Empty,
            ["brand.physical_address"] = _options.Brand.PhysicalAddress ?? string.Empty,
        });
    }

    public string UnsubscribeUrl(NewsletterDelivery d) =>
        $"{_options.BaseUrl.TrimEnd('/')}/escalated/n/u/{d.TrackingToken}";

    public string ViewInBrowserUrl(NewsletterDelivery d) =>
        $"{_options.BaseUrl.TrimEnd('/')}/escalated/n/v/{d.TrackingToken}";

    private string MarkdownToHtml(string md)
    {
        if (_options.MarkdownToHtml != null) return _options.MarkdownToHtml(md);
        var escaped = WebUtility.HtmlEncode(md);
        return "<p>" + string.Join("</p><p>", escaped.Split(new[] { "\n\n" }, StringSplitOptions.None)) + "</p>";
    }

    private string ResolveMergeFields(string html, Contact contact, NewsletterDelivery delivery) =>
        MergeFieldRegex.Replace(html, m =>
            WebUtility.HtmlEncode(ResolvePath(m.Groups[1].Value.Trim(), contact, delivery)));

    private string ResolvePath(string path, Contact contact, NewsletterDelivery delivery)
    {
        if (path == "contact.name") return contact.Name ?? string.Empty;
        if (path == "contact.first_name")
            return (contact.Name ?? string.Empty).Split(' ', 2).FirstOrDefault() ?? string.Empty;
        if (path == "contact.email") return contact.Email ?? string.Empty;
        if (path == "unsubscribe_url") return UnsubscribeUrl(delivery);
        if (path == "view_in_browser_url") return ViewInBrowserUrl(delivery);
        if (path.StartsWith("contact.metadata."))
        {
            var key = path["contact.metadata.".Length..];
            var meta = contact.GetMetadata();
            return meta.TryGetValue(key, out var v) ? v?.ToString() ?? string.Empty : string.Empty;
        }
        return string.Empty;
    }

    private string RenderTheme(string slug, Dictionary<string, string> ctx)
    {
        var dir = _options.ThemesDir;
        var path = Path.Combine(dir, $"{slug}.html");
        if (!File.Exists(path)) path = Path.Combine(dir, "default.html");
        var source = File.ReadAllText(path);

        // {{{ key }}} = raw, {{ key }} = HTML-encoded
        source = Regex.Replace(source, @"\{\{\{\s*([a-zA-Z0-9_.]+)\s*\}\}\}", m =>
            ctx.GetValueOrDefault(m.Groups[1].Value.Trim(), string.Empty));
        source = Regex.Replace(source, @"\{\{\s*([a-zA-Z0-9_.]+)\s*\}\}", m =>
            WebUtility.HtmlEncode(ctx.GetValueOrDefault(m.Groups[1].Value.Trim(), string.Empty)));

        return source;
    }

    private string RewriteLinks(string html, NewsletterDelivery delivery, bool tracked)
    {
        var unsub = UnsubscribeUrl(delivery);
        var view = ViewInBrowserUrl(delivery);
        return AnchorRegex.Replace(html, m =>
        {
            var prefix = m.Groups[1].Value;
            var quote = m.Groups[2].Value;
            var href = m.Groups[3].Value;
            if (string.IsNullOrEmpty(href) || href.StartsWith('#')) return m.Value;

            var scheme = (href.Split(':', 2).FirstOrDefault() ?? string.Empty).ToLowerInvariant();
            if (!AllowedSchemes.Contains(scheme)) return $"{prefix}{quote}#{quote}";
            if (scheme is "mailto" or "tel") return m.Value;
            if (!tracked || href.StartsWith(unsub) || href.StartsWith(view)) return m.Value;

            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(href))
                .Replace('+', '-').Replace('/', '_').TrimEnd('=');
            var url = $"{_options.BaseUrl.TrimEnd('/')}/escalated/n/c/{delivery.TrackingToken}?u={encoded}";
            if (_options.LinkProtector is { } protector)
                url += "&amp;s=" + protector.Protect(LinkDigest(delivery.TrackingToken, href));
            return $"{prefix}{quote}{url}{quote}";
        });
    }

    private string InjectPixel(string html, NewsletterDelivery delivery)
    {
        var url = $"{_options.BaseUrl.TrimEnd('/')}/escalated/n/o/{delivery.TrackingToken}.gif";
        var pixel = $"<img src=\"{WebUtility.HtmlEncode(url)}\" width=\"1\" height=\"1\" alt=\"\" />";
        return html.Contains("</body>")
            ? html.Replace("</body>", pixel + "</body>")
            : html + pixel;
    }
}

public class NewsletterRendererOptions
{
    public string BaseUrl { get; set; } = "http://localhost";
    public string DefaultTheme { get; set; } = "default";
    public bool TrackingEnabled { get; set; } = true;
    public string ThemesDir { get; set; } = string.Empty;
    public Func<string, string>? MarkdownToHtml { get; set; }
    public NewsletterBrand Brand { get; set; } = new();

    /// <summary>
    /// Signs click-tracking links. <c>AddEscalated</c> sets it. Without it, a click is only
    /// redirected to a link the newsletter contains.
    /// </summary>
    public IDataProtector? LinkProtector { get; set; }
}

public class NewsletterBrand
{
    public string Name { get; set; } = "Support";
    public string Accent { get; set; } = "#2563eb";
    public string? LogoUrl { get; set; }
    public string? PhysicalAddress { get; set; }
}
