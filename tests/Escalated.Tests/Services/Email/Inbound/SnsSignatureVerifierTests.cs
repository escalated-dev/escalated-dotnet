using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Escalated.Services.Email;
using Escalated.Services.Email.Inbound;
using Xunit;

namespace Escalated.Tests.Services.Email.Inbound;

/// <summary>Signs SNS envelopes the way AWS does, with a throwaway certificate.</summary>
internal sealed class SnsTestSigner : IDisposable
{
    public const string CertificateUrl = "https://sns.us-east-1.amazonaws.com/SimpleNotificationService-test.pem";

    private readonly RSA _key = RSA.Create(2048);

    public SnsTestSigner()
    {
        var request = new CertificateRequest("CN=sns.amazonaws.com", _key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        Certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    public X509Certificate2 Certificate { get; }

    public List<Uri> Loaded { get; } = new();

    public SnsSignatureVerifier Verifier() => new((url, _) =>
    {
        Loaded.Add(url);
        return Task.FromResult<X509Certificate2?>(new X509Certificate2(Certificate.Export(X509ContentType.Cert)));
    });

    /// <summary>The envelope with SignatureVersion, SigningCertURL and Signature added.</summary>
    public JsonElement Sign(Dictionary<string, string> fields, string version = "2", string certificateUrl = CertificateUrl)
    {
        var envelope = new Dictionary<string, string>(fields)
        {
            ["SignatureVersion"] = version,
            ["SigningCertURL"] = certificateUrl,
        };
        var element = JsonSerializer.SerializeToElement(envelope);
        var toSign = SnsSignatureVerifier.StringToSign(element)!;
        var hash = version == "1" ? HashAlgorithmName.SHA1 : HashAlgorithmName.SHA256;
        envelope["Signature"] = Convert.ToBase64String(_key.SignData(Encoding.UTF8.GetBytes(toSign), hash, RSASignaturePadding.Pkcs1));
        return JsonSerializer.SerializeToElement(envelope);
    }

    public static Dictionary<string, string> Notification(string message) => new()
    {
        ["Type"] = "Notification",
        ["MessageId"] = "6f0f0a0e-1111-2222-3333-444455556666",
        ["TopicArn"] = "arn:aws:sns:us-east-1:123456789012:inbound",
        ["Subject"] = "Amazon SES Email Receipt Notification",
        ["Message"] = message,
        ["Timestamp"] = "2026-12-11T10:00:00.000Z",
    };

    public void Dispose()
    {
        Certificate.Dispose();
        _key.Dispose();
    }
}

public class SnsSignatureVerifierTests
{
    private static readonly string SesMessage = JsonSerializer.Serialize(new
    {
        mail = new
        {
            source = "dana@example.com",
            destination = new[] { "support@d.test" },
            commonHeaders = new { from = new[] { "dana@example.com" }, to = new[] { "support@d.test" }, subject = "x" },
        },
        receipt = new
        {
            spfVerdict = new { status = "PASS" },
            dkimVerdict = new { status = "PASS" },
            dmarcVerdict = new { status = "PASS" },
        },
    });

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    public async Task AcceptsAMessageSignedWithTheCertificate(string version)
    {
        using var signer = new SnsTestSigner();

        Assert.True(await signer.Verifier().VerifyAsync(signer.Sign(SnsTestSigner.Notification(SesMessage), version)));
    }

    [Fact]
    public async Task RejectsAMessageChangedAfterSigning()
    {
        using var signer = new SnsTestSigner();
        var signed = JsonSerializer.Deserialize<Dictionary<string, string>>(signer.Sign(SnsTestSigner.Notification(SesMessage)).GetRawText())!;
        signed["Message"] = signed["Message"].Replace("dana@example.com", "boss@example.com");

        Assert.False(await signer.Verifier().VerifyAsync(JsonSerializer.SerializeToElement(signed)));
    }

    [Fact]
    public async Task RejectsAMessageWithNoSignature()
    {
        using var signer = new SnsTestSigner();

        Assert.False(await signer.Verifier().VerifyAsync(JsonSerializer.SerializeToElement(SnsTestSigner.Notification(SesMessage))));
        Assert.Empty(signer.Loaded);
    }

    [Theory]
    [InlineData("http://sns.us-east-1.amazonaws.com/cert.pem")]
    [InlineData("https://sns.us-east-1.amazonaws.com.attacker.test/cert.pem")]
    [InlineData("https://attacker.test/sns.us-east-1.amazonaws.com/cert.pem")]
    [InlineData("https://sns.us-east-1.amazonaws.com:8443/cert.pem")]
    [InlineData("https://user@sns.us-east-1.amazonaws.com/cert.pem")]
    [InlineData("https://s3.amazonaws.com/cert.pem")]
    public async Task NeverFetchesACertificateFromAnywhereButSns(string url)
    {
        using var signer = new SnsTestSigner();

        Assert.False(await signer.Verifier().VerifyAsync(signer.Sign(SnsTestSigner.Notification(SesMessage), certificateUrl: url)));
        Assert.Empty(signer.Loaded);
    }

    [Theory]
    [InlineData("https://sns.us-east-1.amazonaws.com/cert.pem")]
    [InlineData("https://sns.cn-north-1.amazonaws.com.cn/cert.pem")]
    public void AcceptsSnsCertificateUrls(string url) => Assert.True(SnsSignatureVerifier.IsValidCertificateUrl(url));

    [Fact]
    public async Task SesVerdictsCountOnlyInASignedMessage()
    {
        using var signer = new SnsTestSigner();
        var parser = new SESInboundParser(signer.Verifier());

        var signed = await parser.ParseAsync(signer.Sign(SnsTestSigner.Notification(SesMessage)));
        Assert.Equal(SenderAuthentication.ResultPass, SenderAuthentication.Evaluate(signed.Authentication, "example.com"));

        // Same verdicts, no signature: written by whoever posted to the webhook.
        var unsigned = await parser.ParseAsync(JsonSerializer.SerializeToElement(SnsTestSigner.Notification(SesMessage)));
        Assert.Null(unsigned.Authentication);
        Assert.NotEqual(SenderAuthentication.ResultPass, SenderAuthentication.Evaluate(unsigned.Authentication, "example.com"));
        Assert.Equal("dana@example.com", unsigned.FromEmail);
    }

    [Fact]
    public async Task WithoutAVerifierSesVerdictsAreNeverTrusted()
    {
        using var signer = new SnsTestSigner();

        var parsed = await new SESInboundParser().ParseAsync(signer.Sign(SnsTestSigner.Notification(SesMessage)));

        Assert.Null(parsed.Authentication);
    }
}
