using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Escalated.Services.Email;

/// <summary>
/// Cuts the quoted history off an emailed reply, so only the new text is saved
/// on the ticket. Ported from escalated-laravel's <c>Mail/QuotedReply</c>.
///
/// <para>The cut is made at the earliest of:</para>
/// <list type="number">
///   <item>the marker line every notification carries while agent replies or
///   requester stripping are on, <c>##- Reply above this line -##</c> (any line
///   between <c>##-</c> and <c>-##</c> counts, so every language works);</item>
///   <item>a <c>-----Original Message-----</c> line (Outlook desktop, Lotus);</item>
///   <item>an <c>On &lt;date&gt;, &lt;name&gt; wrote:</c> line (Gmail, Apple Mail,
///   Thunderbird), also when a client wraps it over two or three lines or quotes
///   it with <c>&gt;</c>;</item>
///   <item>an Outlook header block: a <c>From:</c> line followed within four lines
///   by <c>Sent:</c> or <c>Date:</c>, together with the <c>____</c> rule above it.</item>
/// </list>
///
/// <para>Items 2 to 4 are also matched in German, French, Spanish, Dutch and
/// Italian. Text above the cut is kept as written. If nothing is left above the
/// cut (someone replied below the quote), the body is kept whole by default
/// rather than losing what they wrote; agent replies pass
/// <c>keepWholeIfEmpty: false</c> and are rejected instead.</para>
///
/// <para>HTML bodies are cut at the first quote container Gmail, Apple Mail or
/// Outlook writes (<c>gmail_quote</c>, <c>blockquote type=cite</c>,
/// <c>divRplyFwdMsg</c> / <c>appendonsend</c>, the Outlook border-top header
/// div) or the first text matching items 1 to 3. The markup above the cut is
/// kept as written, with the elements still open at the cut closed. A full
/// document is cut inside its <c>&lt;body&gt;</c>, and only the body's content
/// is returned.</para>
/// </summary>
public static class QuotedReply
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    /// <summary>The words of the marker line put at the top of notifications.</summary>
    public const string MarkerText = "Reply above this line";

    /// <summary>A marker line, possibly quoted with "&gt;" by the replying client.</summary>
    private static readonly Regex MarkerPattern = new(@"^[\s>﻿​]*##-.*-##\s*$", Options);

    private static readonly Regex OriginalMessagePattern = new(
        @"^[\s>]*-{2,}\s*(Original Message|Ursprüngliche Nachricht|Message d'origine|Mensaje original|Oorspronkelijk bericht|Messaggio originale)\s*-{2,}\s*$",
        Options);

    /// <summary>A complete attribution line ending in "wrote:" (or a translation).</summary>
    private static readonly Regex WrotePattern = new(
        @"^[\s>]*(On|Am|Le|El|Op|Il)\s.+(wrote|schrieb|a écrit|escribió|schreef|ha scritto)\s*:\s*$", Options);

    private static readonly Regex WroteStartPattern = new(@"^[\s>]*(On|Am|Le|El|Op|Il)\s.+", Options);

    private static readonly Regex WroteEndPattern = new(@"(wrote|schrieb|a écrit|escribió|schreef|ha scritto)\s*:\s*$", Options);

    private static readonly Regex HeaderFromPattern = new(@"^[\s>]*\*?(From|Von|De|Van|Da)\s*:\*?\s*\S", Options);

    private static readonly Regex HeaderSentPattern = new(
        @"^[\s>]*\*?(Sent|Date|Gesendet|Datum|Envoyé|Enviado|Fecha|Verzonden|Inviato|Data)\s*:\*?\s*\S", Options);

    private static readonly Regex RulePattern = new(@"^[\s>]*_{8,}\s*$", Options);

    private static readonly Regex LineBreak = new(@"\r\n|\r|\n", RegexOptions.Compiled);

    private static readonly Regex Tag = new(@"<[^>]*>", RegexOptions.Compiled);

    /// <summary>The marker line put at the top of notifications.</summary>
    public static string MarkerLine => $"##- {MarkerText} -##";

    /// <summary>Cut quoted history from a plain-text body.</summary>
    public static string StripText(string text, bool keepWholeIfEmpty = true)
    {
        var lines = LineBreak.Split(text);
        var cut = CutLine(lines);
        if (cut is null) return text;

        var kept = string.Join("\n", lines.Take(cut.Value)).TrimEnd();
        if (kept.Trim().Length == 0) return keepWholeIfEmpty ? text : string.Empty;

        return kept;
    }

    /// <summary>Cut quoted history from an HTML body.</summary>
    public static string StripHtml(string html, bool keepWholeIfEmpty = true)
    {
        if (string.IsNullOrWhiteSpace(html)) return html;

        var tokens = HtmlTokenizer.Tokenize(html);

        // A full document (Outlook, Apple Mail): work inside its <body>.
        var regionStart = 0;
        var regionEnd = html.Length;
        var first = 0;
        var bodyIndex = tokens.FindIndex(t => t.Kind == HtmlTokenKind.StartTag && t.Name == "body");
        if (bodyIndex >= 0)
        {
            regionStart = tokens[bodyIndex].End;
            first = bodyIndex + 1;
            var bodyEnd = tokens.FindIndex(first, t => t.Kind == HtmlTokenKind.EndTag && t.Name == "body");
            if (bodyEnd >= 0) regionEnd = tokens[bodyEnd].Start;
        }

        var open = new List<string>();
        int? cut = null;
        for (var i = first; i < tokens.Count && tokens[i].Start < regionEnd; i++)
        {
            var token = tokens[i];
            if (token.Kind == HtmlTokenKind.StartTag)
            {
                if (IsQuoteContainer(token))
                {
                    cut = token.Start;
                    break;
                }

                if (!token.SelfClosing && !HtmlTokenizer.IsVoid(token.Name)) open.Add(token.Name);
            }
            else if (token.Kind == HtmlTokenKind.EndTag)
            {
                var at = open.LastIndexOf(token.Name);
                if (at >= 0) open.RemoveRange(at, open.Count - at);
            }
            else if (token.Kind == HtmlTokenKind.Text && !token.RawText && TextStartsQuote(WebUtility.HtmlDecode(html[token.Start..token.End])))
            {
                cut = token.Start;
                break;
            }
        }

        if (cut is null) return html;

        var kept = new StringBuilder(html[regionStart..cut.Value]);
        for (var i = open.Count - 1; i >= 0; i--) kept.Append("</").Append(open[i]).Append('>');
        var result = kept.ToString().TrimEnd();

        if (HtmlToText(result).Trim().Length == 0) return keepWholeIfEmpty ? html : string.Empty;

        return result;
    }

    /// <summary>The text of an HTML fragment: tags removed and entities decoded.</summary>
    public static string HtmlToText(string html) => WebUtility.HtmlDecode(Tag.Replace(html, string.Empty));

    /// <summary>Index of the first line of quoted history, or null.</summary>
    private static int? CutLine(IReadOnlyList<string> lines)
    {
        var count = lines.Count;
        for (var i = 0; i < count; i++)
        {
            var line = lines[i];

            if (MarkerPattern.IsMatch(line) || OriginalMessagePattern.IsMatch(line))
            {
                return IncludeRuleAbove(lines, i);
            }

            if (WrotePattern.IsMatch(line)) return i;

            // Gmail wraps a long attribution: "On ..., Name <" / "address> wrote:".
            if (WroteStartPattern.IsMatch(line))
            {
                for (var j = i + 1; j <= Math.Min(i + 2, count - 1); j++)
                {
                    if (lines[j].Trim().Length == 0) break;
                    if (WroteEndPattern.IsMatch(lines[j])) return i;
                }
            }

            if (HeaderFromPattern.IsMatch(line))
            {
                for (var j = i + 1; j <= Math.Min(i + 4, count - 1); j++)
                {
                    if (HeaderSentPattern.IsMatch(lines[j])) return IncludeRuleAbove(lines, i);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Move a cut up to an Outlook "________" rule just above it, skipping blank
    /// lines between them.
    /// </summary>
    private static int IncludeRuleAbove(IReadOnlyList<string> lines, int index)
    {
        for (var k = index - 1; k >= 0; k--)
        {
            if (lines[k].Trim().Length == 0) continue;
            return RulePattern.IsMatch(lines[k]) ? k : index;
        }

        return index;
    }

    private static bool TextStartsQuote(string text) =>
        LineBreak.Split(text).Any(line =>
            MarkerPattern.IsMatch(line) || OriginalMessagePattern.IsMatch(line) || WrotePattern.IsMatch(line));

    private static bool IsQuoteContainer(HtmlToken element)
    {
        var tag = element.Name;
        var classes = element.Attribute("class").ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var id = element.Attribute("id").ToLowerInvariant();
        var style = Regex.Replace(element.Attribute("style"), @"\s+", string.Empty).ToLowerInvariant();

        return classes.Contains("gmail_quote")                                                            // Gmail
            || (tag == "blockquote" && element.Attribute("type").Equals("cite", StringComparison.OrdinalIgnoreCase)) // Apple Mail, Thunderbird
            || classes.Contains("moz-cite-prefix")                                                        // Thunderbird attribution
            || id is "divrplyfwdmsg" or "appendonsend"                                                    // Outlook on the web / new Outlook
            || classes.Contains("outlookmessageheader")
            || (tag == "div" && style.Contains("border:none;border-top:solid", StringComparison.Ordinal)); // Outlook desktop header block
    }

    private enum HtmlTokenKind
    {
        Text,
        StartTag,
        EndTag,
        Other,
    }

    private sealed record HtmlToken(HtmlTokenKind Kind, int Start, int End, string Name = "", bool SelfClosing = false, bool RawText = false)
    {
        public Dictionary<string, string> Attributes { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        public string Attribute(string name) => Attributes.TryGetValue(name, out var value) ? value : string.Empty;
    }

    /// <summary>
    /// A small, forgiving HTML tokenizer: enough to find where the quoted history
    /// starts in a mail client's markup without a parser dependency. It does not
    /// build a tree; <see cref="StripHtml"/> tracks the open elements itself.
    /// </summary>
    private static class HtmlTokenizer
    {
        private static readonly HashSet<string> VoidElements = new(StringComparer.Ordinal)
        {
            "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
        };

        private static readonly HashSet<string> RawTextElements = new(StringComparer.Ordinal)
        {
            "script", "style", "textarea", "title",
        };

        public static bool IsVoid(string name) => VoidElements.Contains(name);

        public static List<HtmlToken> Tokenize(string html)
        {
            var tokens = new List<HtmlToken>();
            var i = 0;
            var textStart = 0;

            void FlushText(int end)
            {
                if (end > textStart) tokens.Add(new HtmlToken(HtmlTokenKind.Text, textStart, end));
            }

            while (i < html.Length)
            {
                if (html[i] != '<' || i + 1 >= html.Length)
                {
                    i++;
                    continue;
                }

                var next = html[i + 1];
                if (html.AsSpan(i).StartsWith("<!--"))
                {
                    FlushText(i);
                    var close = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    var end = close < 0 ? html.Length : close + 3;
                    tokens.Add(new HtmlToken(HtmlTokenKind.Other, i, end));
                    i = textStart = end;
                }
                else if (next is '!' or '?')
                {
                    FlushText(i);
                    var close = html.IndexOf('>', i);
                    var end = close < 0 ? html.Length : close + 1;
                    tokens.Add(new HtmlToken(HtmlTokenKind.Other, i, end));
                    i = textStart = end;
                }
                else if (next == '/' && i + 2 < html.Length && char.IsAsciiLetter(html[i + 2]))
                {
                    FlushText(i);
                    var nameStart = i + 2;
                    var nameEnd = nameStart;
                    while (nameEnd < html.Length && !char.IsWhiteSpace(html[nameEnd]) && html[nameEnd] is not ('>' or '/')) nameEnd++;
                    var close = html.IndexOf('>', nameEnd);
                    var end = close < 0 ? html.Length : close + 1;
                    tokens.Add(new HtmlToken(HtmlTokenKind.EndTag, i, end, html[nameStart..nameEnd].ToLowerInvariant()));
                    i = textStart = end;
                }
                else if (char.IsAsciiLetter(next))
                {
                    FlushText(i);
                    var token = ReadStartTag(html, i);
                    tokens.Add(token);
                    i = textStart = token.End;

                    if (!token.SelfClosing && RawTextElements.Contains(token.Name))
                    {
                        var close = html.IndexOf("</" + token.Name, i, StringComparison.OrdinalIgnoreCase);
                        var end = close < 0 ? html.Length : close;
                        if (end > i) tokens.Add(new HtmlToken(HtmlTokenKind.Text, i, end, RawText: true));
                        i = textStart = end;
                    }
                }
                else
                {
                    i++;
                }
            }

            FlushText(html.Length);
            return tokens;
        }

        private static HtmlToken ReadStartTag(string html, int start)
        {
            var i = start + 1;
            var nameStart = i;
            while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] is not ('>' or '/')) i++;
            var name = html[nameStart..i].ToLowerInvariant();
            var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var selfClosing = false;

            while (i < html.Length)
            {
                while (i < html.Length && char.IsWhiteSpace(html[i])) i++;
                if (i >= html.Length) break;
                if (html[i] == '>')
                {
                    i++;
                    return new HtmlToken(HtmlTokenKind.StartTag, start, i, name, selfClosing) { Attributes = attributes };
                }

                if (html[i] == '/')
                {
                    selfClosing = true;
                    i++;
                    continue;
                }

                selfClosing = false;
                var attrStart = i;
                while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] is not ('=' or '>' or '/')) i++;
                if (i == attrStart)
                {
                    i++;
                    continue;
                }

                var attrName = html[attrStart..i];
                while (i < html.Length && char.IsWhiteSpace(html[i])) i++;
                var value = string.Empty;
                if (i < html.Length && html[i] == '=')
                {
                    i++;
                    while (i < html.Length && char.IsWhiteSpace(html[i])) i++;
                    if (i < html.Length && html[i] is '"' or '\'')
                    {
                        var quote = html[i];
                        var close = html.IndexOf(quote, i + 1);
                        var end = close < 0 ? html.Length : close;
                        value = html[(i + 1)..end];
                        i = Math.Min(html.Length, end + 1);
                    }
                    else
                    {
                        var valueStart = i;
                        while (i < html.Length && !char.IsWhiteSpace(html[i]) && html[i] != '>') i++;
                        value = html[valueStart..i];
                    }
                }

                attributes.TryAdd(attrName, WebUtility.HtmlDecode(value));
            }

            return new HtmlToken(HtmlTokenKind.StartTag, start, html.Length, name, selfClosing) { Attributes = attributes };
        }
    }
}
