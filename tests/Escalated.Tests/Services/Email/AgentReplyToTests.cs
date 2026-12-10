using System.Security.Cryptography;
using System.Text;
using Escalated.Services.Email;
using Xunit;

namespace Escalated.Tests.Services.Email;

/// <summary>
/// The agent Reply-To, <c>reply+{ticket}.a{user}.{mac16}@{domain}</c>, as
/// escalated-laravel's AgentReplyToTest checks it.
/// </summary>
public class AgentReplyToTests
{
    private static string Mac(string data, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(data))).ToLowerInvariant()[..16];
    }

    [Fact]
    public void BuildsAnAddressBoundToTheTicketAndTheUser()
    {
        var address = MessageIdUtil.BuildAgentReplyTo(42, "7", "secret", "support.example.com");

        Assert.Equal($"reply+42.a7.{Mac("42|7|agent", "secret")}@support.example.com", address);
        Assert.Equal((42L, "7"), MessageIdUtil.VerifyAgentReplyTo(address, "secret"));
        Assert.True(MessageIdUtil.IsAgentReplyTo(address));
    }

    [Theory]
    [InlineData("9b2f3c1e-2d4a-4b8e-9f00-1a2b3c4d5e6f")]
    [InlineData("01HZX3M4N5P6Q7R8S9T0VWXYZA")]
    public void AcceptsUuidAndUlidUserIdsAndKeepsTheirSpelling(string userId)
    {
        var address = MessageIdUtil.BuildAgentReplyTo(5, userId, "secret", "d.test");

        Assert.Equal((5L, userId), MessageIdUtil.VerifyAgentReplyTo(address, "secret"));
    }

    [Theory]
    [InlineData("a.b@c")]
    [InlineData("")]
    [InlineData("user_name")]
    public void RefusesAUserIdThatCannotBeWrittenIntoAnAddress(string userId)
    {
        Assert.Null(MessageIdUtil.BuildAgentReplyTo(5, userId, "secret", "d.test"));
    }

    [Fact]
    public void BuildsNothingWithoutASecret()
    {
        Assert.Null(MessageIdUtil.BuildAgentReplyTo(5, "7", string.Empty, "d.test"));
    }

    [Fact]
    public void RejectsATamperedOrRepointedAddress()
    {
        var address = MessageIdUtil.BuildAgentReplyTo(42, "7", "secret", "d.test")!;
        var mac = address.Split('@')[0][^16..];

        Assert.Null(MessageIdUtil.VerifyAgentReplyTo($"reply+42.a8.{mac}@d.test", "secret"));
        Assert.Null(MessageIdUtil.VerifyAgentReplyTo($"reply+43.a7.{mac}@d.test", "secret"));
        Assert.Null(MessageIdUtil.VerifyAgentReplyTo("reply+42.a7.0000000000000000@d.test", "secret"));
        Assert.Null(MessageIdUtil.VerifyAgentReplyTo(address, "other-secret"));
        Assert.Null(MessageIdUtil.VerifyAgentReplyTo(address, string.Empty));
        // Shortened MACs are not accepted.
        Assert.Null(MessageIdUtil.VerifyAgentReplyTo($"reply+42.a7.{mac[..8]}@d.test", "secret"));
    }

    [Fact]
    public void AcceptsAnUpperCasedMac()
    {
        var address = MessageIdUtil.BuildAgentReplyTo(42, "7", "secret", "d.test")!;

        Assert.Equal((42L, "7"), MessageIdUtil.VerifyAgentReplyTo(address.ToUpperInvariant(), "secret"));
    }

    [Fact]
    public void KeepsTheCaseOfTheUserId()
    {
        var address = MessageIdUtil.BuildAgentReplyTo(42, "AbC", "secret", "d.test")!;

        Assert.Equal((42L, "AbC"), MessageIdUtil.VerifyAgentReplyTo(address, "secret"));
        // Another spelling is another user, whose MAC differs.
        Assert.Null(MessageIdUtil.VerifyAgentReplyTo(address.Replace(".aAbC.", ".aabc."), "secret"));
    }

    [Fact]
    public void KeepsTheRequesterAndAgentFormatsApart()
    {
        var requester = MessageIdUtil.BuildReplyTo(42, "secret", "d.test");
        var agent = MessageIdUtil.BuildAgentReplyTo(42, "7", "secret", "d.test");

        Assert.False(MessageIdUtil.IsAgentReplyTo(requester));
        Assert.Null(MessageIdUtil.VerifyAgentReplyTo(requester, "secret"));
        Assert.Null(MessageIdUtil.VerifyReplyTo(agent, "secret"));
        Assert.Equal(42L, MessageIdUtil.VerifyReplyTo(requester, "secret"));
    }
}
