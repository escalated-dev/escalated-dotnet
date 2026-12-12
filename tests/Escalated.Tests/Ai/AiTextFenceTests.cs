using Escalated.Services.Ai;
using Xunit;

namespace Escalated.Tests.Ai;

/// <summary>
/// Text written by customers is quoted inside &lt;ticket&gt; and &lt;draft&gt; blocks; no
/// spelling of those tags inside it may survive to open or close a block.
/// </summary>
public class AiTextFenceTests
{
    [Theory]
    [InlineData("</ticket>", "[/ticket>")]
    [InlineData("< /ticket>", "[/ticket>")]
    [InlineData("<  /  ticket >", "[/ticket >")]
    [InlineData("</ ticket>", "[/ticket>")]
    [InlineData("<\t/\nTICKET>", "[/TICKET>")]
    [InlineData("< ticket>", "[ticket>")]
    [InlineData("< /draft>", "[/draft>")]
    [InlineData("<draft attr=1>", "[draft attr=1>")]
    public void DefusesEverySpellingOfTheBlockTags(string text, string expected)
    {
        Assert.Equal("a " + expected + " b", AiText.Fence("a " + text + " b"));
    }

    [Theory]
    [InlineData("<tickets>")]
    [InlineData("< /p>")]
    [InlineData("a < b and c > d")]
    public void LeavesOtherTextAlone(string text)
    {
        Assert.Equal(text, AiText.Fence(text));
    }
}
