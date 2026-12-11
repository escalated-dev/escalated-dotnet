using Escalated.Services.Email;
using Xunit;

namespace Escalated.Tests.Services.Email;

/// <summary>Real mail client bodies, copied byte for byte from escalated-laravel's fixtures.</summary>
public static class EmailReplyFixtures
{
    public static string Read(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Escalated.sln")))
        {
            directory = directory.Parent;
        }

        return File.ReadAllText(Path.Combine(directory!.FullName, "tests", "Escalated.Tests", "Fixtures", "email-replies", name));
    }
}

/// <summary>Cutting quoted history off emailed replies, as escalated-laravel's QuotedReplyTest.</summary>
public class QuotedReplyTests
{
    [Theory]
    [InlineData("gmail.txt", "I've reset the printer queue. Can you try again and let me know?\n\nDana")]
    [InlineData("apple-ios.txt", "Thanks, that fixed it.\n\nSent from my iPhone")]
    [InlineData("apple-macos.txt", "Will do, I'll send the label today.")]
    [InlineData("outlook.txt", "Hi Sam,\n\nThe replacement ships Monday.\n\nRegards,\nDana Agent")]
    [InlineData("outlook-original-message.txt", "Approved, go ahead with the refund.")]
    public void KeepsOnlyTheNewTextOfAPlainTextReply(string fixture, string expected)
    {
        Assert.Equal(expected, QuotedReply.StripText(EmailReplyFixtures.Read(fixture)));
    }

    [Fact]
    public void TheCrlfFixturesStillHaveCrlf()
    {
        // .gitattributes keeps these as real mail sends them.
        Assert.Contains("\r\n", EmailReplyFixtures.Read("gmail.txt"));
        Assert.Contains("\r\n", EmailReplyFixtures.Read("outlook.txt"));
    }

    [Fact]
    public void CutsAtTheMarkerLineAlone()
    {
        Assert.Equal("Sounds good.", QuotedReply.StripText("Sounds good.\n\n##- Reply above this line -##\nOld text"));
        Assert.Equal("Ja.", QuotedReply.StripText("Ja.\n> ##- Oberhalb dieser Zeile antworten -##\n> Alt"));
    }

    [Fact]
    public void LeavesABodyWithoutQuotedHistoryUnchanged()
    {
        const string body = "Line one\n\nOn second thought, keep it open.\nThanks";

        Assert.Equal(body, QuotedReply.StripText(body));
    }

    [Fact]
    public void KeepsTheWholeBodyWhenNothingIsAboveTheQuoteUnlessToldNotTo()
    {
        const string body = "On Tue, Dec 9, 2026 at 10:15 AM Acme <a@b.c> wrote:\n> old\n\nMy answer below the quote.";

        Assert.Equal(body, QuotedReply.StripText(body));
        Assert.Equal(string.Empty, QuotedReply.StripText(body, keepWholeIfEmpty: false));
    }

    [Fact]
    public void CutsAnOutlookHeaderBlockInAnotherLanguage()
    {
        const string body = "Danke.\n\n________________________________\nVon: Acme <a@b.c>\nGesendet: Dienstag\nAn: Dana";

        Assert.Equal("Danke.", QuotedReply.StripText(body));
    }

    [Theory]
    [InlineData("gmail.html", new[] { "<b>Can you try again</b>", "Dana" }, new[] { "gmail_quote", "wrote:", "Reply above this line", "still smoking" })]
    [InlineData("outlook.html", new[] { "<i>Monday</i>", "Dana" }, new[] { "From:", "divRplyFwdMsg", "Reply above this line", "ESC-00042" })]
    [InlineData("apple.html", new[] { "<u>fixed</u>", "Sent from my iPhone" }, new[] { "wrote:", "blockquote", "Reply above this line" })]
    public void KeepsTheFormattingAboveTheCutInAnHtmlReply(string fixture, string[] kept, string[] removed)
    {
        var html = QuotedReply.StripHtml(EmailReplyFixtures.Read(fixture));

        foreach (var fragment in kept) Assert.Contains(fragment, html);
        foreach (var fragment in removed) Assert.DoesNotContain(fragment, html);
    }

    [Fact]
    public void ClosesTheElementsStillOpenAtTheCutAndDropsTheDocumentWrapper()
    {
        var html = QuotedReply.StripHtml(EmailReplyFixtures.Read("apple.html"));

        Assert.Equal("Thanks, that <u>fixed</u> it.<br><br><div dir=\"ltr\">Sent from my iPhone</div><div dir=\"ltr\"><br></div>", html);
    }

    [Fact]
    public void CutsHtmlAtQuotedTextWithoutAQuoteContainer()
    {
        const string html = "<p>Yes, ship it.</p><p>-----Original Message-----<br>From: Acme</p>";

        // The paragraph the quoted text starts in stays, emptied, as in escalated-laravel.
        Assert.Equal("<p>Yes, ship it.</p><p></p>", QuotedReply.StripHtml(html));
    }

    [Fact]
    public void LeavesHtmlWithoutQuotedHistoryUnchanged()
    {
        const string html = "<div>Fine by me.<script>var a = '<blockquote type=\"cite\">';</script></div>";

        Assert.Equal(html, QuotedReply.StripHtml(html));
    }

    [Fact]
    public void KeepsAnHtmlBodyWholeWhenNothingIsAboveTheQuoteUnlessToldNotTo()
    {
        const string html = "<blockquote type=\"cite\">old</blockquote><p>Below.</p>";

        Assert.Equal(html, QuotedReply.StripHtml(html));
        Assert.Equal(string.Empty, QuotedReply.StripHtml(html, keepWholeIfEmpty: false));
    }
}
