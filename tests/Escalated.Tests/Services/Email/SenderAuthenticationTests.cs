using System.Text.Json;
using Escalated.Services.Email;
using Escalated.Services.Email.Inbound;
using Escalated.Tests.Services.Email.Inbound;
using Xunit;

namespace Escalated.Tests.Services.Email;

/// <summary>Sender authentication, as escalated-laravel's SenderAuthenticationTest.</summary>
public class SenderAuthenticationTests
{
    private const string GoogleResults = "mx.google.com; dkim=pass header.i=@example.com header.s=s1 header.b=abc; "
        + "spf=pass (google.com: domain of dana@example.com designates 192.0.2.1 as permitted sender) smtp.mailfrom=dana@example.com; "
        + "dmarc=pass (p=REJECT sp=REJECT dis=NONE) header.from=example.com";

    private static readonly string[] Trusted = { "mx.test" };

    [Fact]
    public void ParsesAnAuthenticationResultsHeader()
    {
        var result = SenderAuthentication.FromAuthenticationResults(GoogleResults)!;

        Assert.Equal(SenderAuthentication.SourceHeader, result.Source);
        Assert.Equal("mx.google.com", result.AuthservId);
        Assert.Equal("pass", result.Spf);
        Assert.Equal("example.com", result.SpfDomain);
        Assert.Equal("pass", result.Dkim);
        Assert.Equal(new[] { "example.com" }, result.DkimDomains);
        Assert.Equal("pass", result.Dmarc);
        Assert.Equal("example.com", result.DmarcDomain);
    }

    [Fact]
    public void PassesWhenDmarcPassesForTheFromDomain()
    {
        var result = SenderAuthentication.FromAuthenticationResults(GoogleResults);

        Assert.True(SenderAuthentication.Passes(result, "example.com", new[] { "mx.google.com" }));
        Assert.False(SenderAuthentication.Passes(result, "other.test", new[] { "mx.google.com" }));
    }

    [Theory]
    [InlineData("mx.test; spf=pass smtp.mailfrom=bounce.example.com; dkim=pass header.d=example.com; dmarc=none", true)]
    [InlineData("mx.test; spf=pass smtp.mailfrom=example.com; dkim=pass header.d=esp.test; dmarc=none", false)]
    [InlineData("mx.test; spf=pass smtp.mailfrom=esp.test; dkim=pass header.d=example.com", false)]
    [InlineData("mx.test; spf=softfail smtp.mailfrom=example.com; dkim=pass header.d=example.com", false)]
    [InlineData("mx.test; spf=pass smtp.mailfrom=example.com", false)]
    [InlineData("mx.test; spf=fail smtp.mailfrom=example.com; dkim=fail header.d=example.com; dmarc=fail header.from=example.com", false)]
    [InlineData("mx.test; dkim=fail header.d=esp.test; dkim=pass header.d=example.com; spf=pass smtp.mailfrom=example.com", true)]
    [InlineData("mx.test; spf=pass smtp.mailfrom=notexample.com; dkim=pass header.d=notexample.com", false)]
    public void PassesWithoutDmarcOnlyWhenSpfAndDkimBothPassAligned(string header, bool passes)
    {
        Assert.Equal(passes, SenderAuthentication.Passes(SenderAuthentication.FromAuthenticationResults(header), "example.com", Trusted));
    }

    [Fact]
    public void FailsClosedWithoutResults()
    {
        Assert.Equal(SenderAuthentication.ResultFail, SenderAuthentication.Evaluate(null, "example.com", new[] { "mx.google.com" }));
        Assert.Equal(SenderAuthentication.ResultNotConfigured, SenderAuthentication.Evaluate(null, "example.com"));
        Assert.Null(SenderAuthentication.FromAuthenticationResults(string.Empty));
    }

    [Fact]
    public void TrustsAHeaderOnlyFromAConfiguredAuthservId()
    {
        var result = SenderAuthentication.FromAuthenticationResults(GoogleResults);

        // No list: nothing says the header is our own server's, so it never passes.
        Assert.Equal(SenderAuthentication.ResultNotConfigured, SenderAuthentication.Evaluate(result, "example.com"));
        Assert.False(SenderAuthentication.Passes(result, "example.com"));
        // Listed, but this header names another server.
        Assert.Equal(SenderAuthentication.ResultFail, SenderAuthentication.Evaluate(result, "example.com", new[] { "mx.example.net" }));
        Assert.Equal(SenderAuthentication.ResultPass, SenderAuthentication.Evaluate(result, "example.com", new[] { "mx.example.net", "mx.google.com" }));
    }

    [Fact]
    public void UsesSesVerdictsWithoutATrustedAuthservId()
    {
        var pass = SenderAuthentication.FromSesVerdicts(null, null, "PASS", "dana@example.com");
        var fail = SenderAuthentication.FromSesVerdicts(null, null, "FAIL", "dana@example.com");

        Assert.Equal(SenderAuthentication.ResultPass, SenderAuthentication.Evaluate(pass, "example.com"));
        Assert.Equal(SenderAuthentication.ResultFail, SenderAuthentication.Evaluate(fail, "example.com"));
    }

    [Fact]
    public void ReadsSesReceiptVerdicts()
    {
        var receipt = JsonDocument.Parse("""
            {"spfVerdict":{"status":"PASS"},"dkimVerdict":{"status":"PASS"},"dmarcVerdict":{"status":"FAIL"}}
            """).RootElement;

        var result = SenderAuthentication.FromSesReceipt(receipt, "bounce@example.com", new[] { "v=1; a=rsa-sha256; d=example.com; s=s1; b=abc" })!;

        Assert.Equal(SenderAuthentication.SourceSes, result.Source);
        Assert.Equal(("pass", "pass", "fail"), (result.Spf, result.Dkim, result.Dmarc));
        Assert.Equal("example.com", result.SpfDomain);
        Assert.Equal(new[] { "example.com" }, result.DkimDomains);
        Assert.True(SenderAuthentication.Passes(result, "example.com"));
    }

    [Fact]
    public void DoesNotGuessTheSesDkimDomainWhenSeveralSignaturesArePresent()
    {
        var result = SenderAuthentication.FromSesVerdicts("PASS", "PASS", "GRAY", "bounce@example.com",
            new[] { "v=1; d=example.com; b=a", "v=1; d=esp.test; b=b" })!;

        Assert.Empty(result.DkimDomains);
        Assert.False(SenderAuthentication.Passes(result, "example.com"));
    }

    [Fact]
    public async Task EachAdapterTrustsOnlyTheFirstAuthenticationResultsHeader()
    {
        const string forged = "attacker.test; dmarc=pass header.from=example.com";
        const string real = "mx.receiver.test; dmarc=fail header.from=example.com";

        var postmark = await new PostmarkInboundParser().ParseAsync(JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            FromFull = new { Email = "dana@example.com" },
            ToFull = new[] { new { Email = "support@d.test" } },
            Subject = "x",
            TextBody = "x",
            Headers = new[] { new { Name = "Authentication-Results", Value = real }, new { Name = "Authentication-Results", Value = forged } },
        })).RootElement);

        var mailgun = await new MailgunInboundParser().ParseAsync(new Dictionary<string, string>
        {
            ["from"] = "dana@example.com",
            ["recipient"] = "support@d.test",
            ["subject"] = "x",
            ["body-plain"] = "x",
            ["message-headers"] = JsonSerializer.Serialize(new[] { new[] { "Authentication-Results", real }, new[] { "Authentication-Results", forged } }),
        });

        foreach (var result in new[] { postmark.Authentication, mailgun.Authentication })
        {
            Assert.NotNull(result);
            Assert.Equal("fail", result!.Dmarc);
            Assert.Equal("mx.receiver.test", result.AuthservId);
        }
    }

    [Fact]
    public async Task ReportsMissingSesVerdictsIndependentlyOfTheHeaderTrustList()
    {
        var message = JsonSerializer.Serialize(new { mail = new { source = "dana@example.com" }, receipt = new { } });
        using var signer = new SnsTestSigner();
        var parsed = await new SESInboundParser(signer.Verifier()).ParseAsync(signer.Sign(SnsTestSigner.Notification(message)));

        Assert.Equal(SenderAuthentication.ResultNotConfigured,
            SenderAuthentication.Evaluate(parsed.Authentication, "example.com", ["mx.example.com"]));
    }

    [Fact]
    public async Task ReadsSesVerdictsFromANotificationAndIgnoresHeadersInsideTheMessage()
    {
        var message = JsonSerializer.Serialize(new
        {
            mail = new
            {
                source = "dana@example.com",
                destination = new[] { "support@d.test" },
                headers = new[] { new { name = "Authentication-Results", value = "attacker.test; dmarc=pass header.from=example.com" } },
                commonHeaders = new { from = new[] { "dana@example.com" }, to = new[] { "support@d.test" }, subject = "x" },
            },
            receipt = new
            {
                spfVerdict = new { status = "PASS" },
                dkimVerdict = new { status = "FAIL" },
                dmarcVerdict = new { status = "FAIL" },
            },
        });

        using var signer = new SnsTestSigner();
        var parsed = await new SESInboundParser(signer.Verifier()).ParseAsync(signer.Sign(SnsTestSigner.Notification(message)));

        Assert.Equal(SenderAuthentication.SourceSes, parsed.Authentication!.Source);
        Assert.Equal(("pass", "fail", "fail"), (parsed.Authentication.Spf, parsed.Authentication.Dkim, parsed.Authentication.Dmarc));
    }

    [Fact]
    public async Task MailgunAddsTheMessageHeadersItDidNotSetBefore()
    {
        var message = await new MailgunInboundParser().ParseAsync(new Dictionary<string, string>
        {
            ["from"] = "dana@example.com",
            ["recipient"] = "support@d.test",
            ["subject"] = "x",
            ["body-plain"] = "x",
            ["Message-Id"] = "<top@level>",
            ["message-headers"] = JsonSerializer.Serialize(new[]
            {
                new[] { "Delivered-To", "reply+1.a2.0123456789abcdef@d.test" },
                new[] { "Delivered-To", "other@d.test" },
                new[] { "Auto-Submitted", "auto-replied" },
                new[] { "Message-Id", "<ignored@header>" },
            }),
        });

        Assert.Equal("<top@level>", message.Headers["Message-ID"]);
        Assert.True(message.IsAutoReply());
        Assert.Equal(new[] { "support@d.test", "reply+1.a2.0123456789abcdef@d.test", "other@d.test" }, message.RecipientAddresses());
    }

    [Fact]
    public void ListsRecipientsFromTheProviderAndTheHeadersWithoutDuplicates()
    {
        var message = new InboundMessage
        {
            FromEmail = "dana@example.com",
            ToEmail = "Support <support@d.test>",
            Subject = "x",
            Headers = new Dictionary<string, string>
            {
                ["To"] = "\"Acme\" <reply+1.aAbC.0123456789abcdef@d.test>, SUPPORT@d.test",
                ["X-Original-To"] = "x@d.test",
            },
        };

        Assert.Equal(new[] { "support@d.test", "reply+1.aAbC.0123456789abcdef@d.test", "x@d.test" }, message.RecipientAddresses());
        Assert.Equal("example.com", message.FromDomain);
    }

    [Theory]
    [InlineData("Auto-Submitted", "auto-replied", true)]
    [InlineData("auto-submitted", "auto-generated; owner-email=x@y", true)]
    [InlineData("Auto-Submitted", "no", false)]
    [InlineData("Precedence", "bulk", true)]
    [InlineData("Precedence", "list", false)]
    [InlineData("X-Autoreply", "yes", true)]
    [InlineData("X-Autorespond", "1", true)]
    public void SpotsAutomaticReplies(string header, string value, bool expected)
    {
        var message = new InboundMessage
        {
            FromEmail = "dana@example.com",
            ToEmail = "x@d.test",
            Subject = "x",
            Headers = new Dictionary<string, string> { [header] = value },
        };

        Assert.Equal(expected, message.IsAutoReply());
    }
}
