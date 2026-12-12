using System.Net;
using System.Text.RegularExpressions;

namespace Escalated.Services.Ai;

/// <summary>Text helpers and messages AI assist shares.</summary>
public static class AiText
{
    public const string TokenLimit = "The model used up the output token limit before answering. Raise \"Max output tokens\" in AI assist settings.";
    public const string EmptyAnswer = "The provider returned an empty answer.";

    /// <summary>Cut to <paramref name="limit"/> characters, trailing space trimmed, then <paramref name="end"/>; unchanged when short enough.</summary>
    public static string Limit(string value, int limit, string end)
    {
        if (value.Length <= limit) return value;
        return value[..limit].TrimEnd() + end;
    }

    /// <summary>
    /// Plain text from reply HTML: line breaks kept for <c>br</c> and block ends,
    /// tags stripped, entities decoded, runs of spaces and blank lines collapsed.
    /// </summary>
    public static string Plain(string? html)
    {
        var text = html ?? string.Empty;
        text = Regex.Replace(text, @"<\s*br\s*/?>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"</\s*(p|div|li|h[1-6]|blockquote|tr)\s*>", "\n", RegexOptions.IgnoreCase);
        text = WebUtility.HtmlDecode(Regex.Replace(text, @"<[^>]*>", string.Empty));
        text = Regex.Replace(text, "[ \t]+", " ");
        text = Regex.Replace(text, " *\n *", "\n");
        text = Regex.Replace(text, "\n{3,}", "\n\n");
        return text.Trim();
    }

    /// <summary>
    /// Defuses <c>&lt;ticket&gt;</c> and <c>&lt;draft&gt;</c> tags inside data, so
    /// text written by a customer cannot close the block it is quoted in. Space is
    /// allowed on either side of the slash (<c>&lt; /ticket&gt;</c>).
    /// </summary>
    public static string Fence(string text) =>
        Regex.Replace(text, @"<\s*(/?)\s*(ticket|draft)\b", "[$1$2", RegexOptions.IgnoreCase);
}
