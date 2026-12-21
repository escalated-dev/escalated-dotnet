using System.Text;
using System.Text.Json;
using Escalated.Services.Email.Inbound;
using Xunit;

namespace Escalated.Tests.Services.Email.Inbound;

public class SESInboundParserTests
{
    private readonly SESInboundParser _parser = new();

    private sealed class StoredParser(SnsSignatureVerifier verifier) : SESInboundParser(verifier)
    {
        public bool Partial { get; set; }
        public string Stored { get; set; } = "Content-Type: text/plain\r\n\r\nHello";
        protected override Task<HttpResponseMessage> SendStorageRequestAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("https://s3.us-east-1.amazonaws.com/mail.example.org/mail/a%20%2Bb", request.RequestUri!.AbsoluteUri);
            Assert.Contains("Credential=testkey/", request.Headers.Authorization!.ToString());
            return Task.FromResult(new HttpResponseMessage(Partial ? System.Net.HttpStatusCode.PartialContent : System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(Stored)
            });
        }
    }

    [Fact]
    public async Task Parse_VerifiedStorage_PreservesKeyAndRejectsPartialResponse()
    {
        using var signer = new SnsTestSigner();
        var parser = new StoredParser(signer.Verifier());
        var envelope = Confirmation();
        envelope["Type"] = "Notification";
        envelope["Message"] = JsonSerializer.Serialize(new
        {
            mail = new { },
            receipt = new { action = new { type = "S3", bucketName = "mail.example.org", objectKey = "mail/a +b" } }
        });
        var settings = new Dictionary<string, string>
        {
            ["ESCALATED_SES_TOPIC_ARN"] = envelope["TopicArn"],
            ["ESCALATED_SES_S3_BUCKET"] = "mail.example.org",
            ["ESCALATED_SES_S3_REGION"] = "us-east-1",
            ["ESCALATED_SES_S3_KEY"] = "testkey",
            ["ESCALATED_SES_S3_SECRET"] = "testsecret"
        };
        var previous = settings.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var pair in settings)
            {
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            }
            var signed = signer.Sign(envelope);
            Assert.Equal("Hello", (await parser.ParseAsync(signed)).BodyText);
            parser.Partial = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => parser.ParseAsync(signed));
        }
        finally
        {
            foreach (var pair in previous)
            {
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            }
        }
    }

    [Fact]
    public async Task Parse_StoredMessage_RequiresVerifiedTopicBeforeReading()
    {
        const string bucket = "ESCALATED_SES_S3_BUCKET";
        var previous = Environment.GetEnvironmentVariable(bucket);
        try
        {
            Environment.SetEnvironmentVariable(bucket, "mail.example.org");
            var envelope = Confirmation();
            envelope["Type"] = "Notification";
            envelope["Message"] = JsonSerializer.Serialize(new
            {
                mail = new { },
                receipt = new { action = new { type = "S3", bucketName = "mail.example.org", objectKey = "inbound/1" } }
            });
            await Assert.ThrowsAsync<InvalidOperationException>(() => _parser.ParseAsync(JsonSerializer.SerializeToElement(envelope)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(bucket, previous);
        }
    }

    private const string MixedMime =
        "From: alice@example.com\r\n" +
        "To: support@example.com\r\n" +
        "Subject: Invoice\r\n" +
        "Content-Type: multipart/mixed; boundary=\"mix\"\r\n" +
        "\r\n" +
        "--mix\r\n" +
        "Content-Type: text/plain; charset=\"utf-8\"\r\n" +
        "\r\n" +
        "See the attached file\r\n" +
        "--mix\r\n" +
        "Content-Type: application/pdf; name=\"invoice.pdf\"\r\n" +
        "Content-Disposition: attachment; filename=\"invoice.pdf\"\r\n" +
        "Content-Transfer-Encoding: base64\r\n" +
        "\r\n" +
        "JVBERi0xLjQ=\r\n" +
        "--mix--\r\n";

    [Fact]
    public async Task Parse_StoredMessage_ExtractsAttachments()
    {
        using var signer = new SnsTestSigner();
        var parser = new StoredParser(signer.Verifier()) { Stored = MixedMime };
        var envelope = Confirmation();
        envelope["Type"] = "Notification";
        envelope["Message"] = JsonSerializer.Serialize(new
        {
            mail = new { },
            receipt = new { action = new { type = "S3", bucketName = "mail.example.org", objectKey = "mail/a +b" } }
        });
        var settings = new Dictionary<string, string>
        {
            ["ESCALATED_SES_TOPIC_ARN"] = envelope["TopicArn"],
            ["ESCALATED_SES_S3_BUCKET"] = "mail.example.org",
            ["ESCALATED_SES_S3_REGION"] = "us-east-1",
            ["ESCALATED_SES_S3_KEY"] = "testkey",
            ["ESCALATED_SES_S3_SECRET"] = "testsecret"
        };
        var previous = settings.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var pair in settings)
            {
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            }

            var message = await parser.ParseAsync(signer.Sign(envelope));

            Assert.StartsWith("See the attached file", message.BodyText);
            var file = Assert.Single(message.Attachments);
            Assert.Equal("invoice.pdf", file.Name);
            Assert.Equal("application/pdf", file.ContentType);
            Assert.Equal("%PDF-1.4", Encoding.ASCII.GetString(file.Content!));
            Assert.Equal(8, file.SizeBytes);
        }
        finally
        {
            foreach (var pair in previous)
            {
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            }
        }
    }

    [Fact]
    public async Task Parse_InlineContent_ExtractsAttachments()
    {
        var envelope = new
        {
            Type = "Notification",
            Message = JsonSerializer.Serialize(new
            {
                mail = new { commonHeaders = new { from = new[] { "alice@example.com" }, subject = "Invoice" } },
                content = Convert.ToBase64String(Encoding.UTF8.GetBytes(MixedMime)),
            }),
        };

        var message = await _parser.ParseAsync(envelope);

        Assert.Equal("invoice.pdf", Assert.Single(message.Attachments).Name);
    }

    [Fact]
    public void Name_IsSes()
    {
        Assert.Equal("ses", _parser.Name);
    }

    private static Dictionary<string, string> Confirmation(string subscribeUrl = "https://sns.us-east-1.amazonaws.com/?Action=ConfirmSubscription&Token=x") => new()
    {
        ["Type"] = "SubscriptionConfirmation",
        ["MessageId"] = "165545c9-2a5c-472c-8df2-7ff2be2b3b1b",
        ["TopicArn"] = "arn:aws:sns:us-east-1:123:escalated-inbound",
        ["Message"] = "You have chosen to subscribe to the topic.",
        ["SubscribeURL"] = subscribeUrl,
        ["Token"] = "abc",
        ["Timestamp"] = "2026-12-11T10:00:00.000Z",
    };

    [Fact]
    public async Task Parse_SubscriptionConfirmation_ThrowsWithSubscribeUrl()
    {
        using var signer = new SnsTestSigner();

        var ex = await Assert.ThrowsAsync<SESSubscriptionConfirmationException>(
            () => new SESInboundParser(signer.Verifier()).ParseAsync(signer.Sign(Confirmation())));

        Assert.Equal("arn:aws:sns:us-east-1:123:escalated-inbound", ex.TopicArn);
        Assert.Contains("ConfirmSubscription", ex.SubscribeUrl);
        Assert.Equal("abc", ex.Token);
    }

    [Fact]
    public async Task Parse_UnsignedSubscriptionConfirmation_IsNotPassedOnForConfirming()
    {
        using var signer = new SnsTestSigner();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new SESInboundParser(signer.Verifier()).ParseAsync(JsonSerializer.SerializeToElement(Confirmation())));

        Assert.IsNotType<SESSubscriptionConfirmationException>(ex);
    }

    [Theory]
    [InlineData("https://attacker.test/?Action=ConfirmSubscription")]
    [InlineData("http://sns.us-east-1.amazonaws.com/?Action=ConfirmSubscription")]
    [InlineData("https://sns.us-east-1.amazonaws.com.attacker.test/?Action=ConfirmSubscription")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    public async Task Parse_SignedSubscriptionConfirmation_ToAnotherHost_IsNotPassedOnForConfirming(string subscribeUrl)
    {
        using var signer = new SnsTestSigner();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new SESInboundParser(signer.Verifier()).ParseAsync(signer.Sign(Confirmation(subscribeUrl))));

        Assert.IsNotType<SESSubscriptionConfirmationException>(ex);
    }

    [Fact]
    public async Task Parse_SubscriptionConfirmation_WithoutAVerifier_IsNotPassedOnForConfirming()
    {
        using var signer = new SnsTestSigner();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _parser.ParseAsync(signer.Sign(Confirmation())));

        Assert.IsNotType<SESSubscriptionConfirmationException>(ex);
    }

    [Fact]
    public async Task Parse_Notification_ExtractsThreadingMetadata()
    {
        var sesMessage = new
        {
            notificationType = "Received",
            mail = new
            {
                source = "alice@example.com",
                destination = new[] { "support@example.com" },
                headers = new object[]
                {
                    new { name = "From", value = "Alice <alice@example.com>" },
                    new { name = "To", value = "support@example.com" },
                    new { name = "Subject", value = "[ESC-42] Re: Help" },
                    new { name = "Message-ID", value = "<external-xyz@mail.alice.com>" },
                    new { name = "In-Reply-To", value = "<ticket-42@support.example.com>" },
                    new { name = "References", value = "<ticket-42@support.example.com> <prev@mail.com>" },
                },
                commonHeaders = new
                {
                    from = new[] { "Alice <alice@example.com>" },
                    to = new[] { "support@example.com" },
                    subject = "[ESC-42] Re: Help",
                },
            },
        };

        var envelope = new
        {
            Type = "Notification",
            Message = JsonSerializer.Serialize(sesMessage),
        };

        var msg = await _parser.ParseAsync(envelope);

        Assert.Equal("alice@example.com", msg.FromEmail);
        Assert.Equal("Alice", msg.FromName);
        Assert.Equal("support@example.com", msg.ToEmail);
        Assert.Equal("[ESC-42] Re: Help", msg.Subject);
        Assert.Equal("<external-xyz@mail.alice.com>", msg.MessageId);
        Assert.Equal("<ticket-42@support.example.com>", msg.InReplyTo);
        Assert.Contains("ticket-42@support.example.com", msg.References);
        Assert.Equal("Alice <alice@example.com>", msg.Headers["From"]);
    }

    [Fact]
    public async Task Parse_Notification_DecodesPlainTextBody()
    {
        var mime = "From: alice@example.com\r\n" +
                   "To: support@example.com\r\n" +
                   "Subject: Hi\r\n" +
                   "Content-Type: text/plain; charset=\"utf-8\"\r\n" +
                   "\r\n" +
                   "This is the plain text body.";
        var contentB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(mime));

        var envelope = new
        {
            Type = "Notification",
            Message = JsonSerializer.Serialize(new
            {
                mail = new
                {
                    commonHeaders = new
                    {
                        from = new[] { "alice@example.com" },
                        to = new[] { "support@example.com" },
                        subject = "Hi",
                    },
                },
                content = contentB64,
            }),
        };

        var msg = await _parser.ParseAsync(envelope);

        Assert.Equal("This is the plain text body.", msg.BodyText);
    }

    [Fact]
    public async Task Parse_Notification_DecodesMultipartBody()
    {
        const string boundary = "boundary-abc";
        var mime = "From: alice@example.com\r\n" +
                   "To: support@example.com\r\n" +
                   "Subject: Hi\r\n" +
                   $"Content-Type: multipart/alternative; boundary=\"{boundary}\"\r\n" +
                   "\r\n" +
                   $"--{boundary}\r\n" +
                   "Content-Type: text/plain; charset=\"utf-8\"\r\n" +
                   "\r\n" +
                   "Plain body\r\n" +
                   $"--{boundary}\r\n" +
                   "Content-Type: text/html; charset=\"utf-8\"\r\n" +
                   "\r\n" +
                   "<p>HTML body</p>\r\n" +
                   $"--{boundary}--\r\n";
        var contentB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(mime));

        var envelope = new
        {
            Type = "Notification",
            Message = JsonSerializer.Serialize(new
            {
                mail = new
                {
                    commonHeaders = new
                    {
                        from = new[] { "alice@example.com" },
                        to = new[] { "support@example.com" },
                        subject = "Hi",
                    },
                },
                content = contentB64,
            }),
        };

        var msg = await _parser.ParseAsync(envelope);

        Assert.StartsWith("Plain body", msg.BodyText);
        Assert.StartsWith("<p>", msg.BodyHtml);
    }

    [Fact]
    public async Task Parse_Notification_MissingContent_LeavesBodyEmpty()
    {
        var envelope = new
        {
            Type = "Notification",
            Message = JsonSerializer.Serialize(new
            {
                mail = new
                {
                    commonHeaders = new
                    {
                        from = new[] { "alice@example.com" },
                        to = new[] { "support@example.com" },
                        subject = "Hi",
                    },
                },
            }),
        };

        var msg = await _parser.ParseAsync(envelope);

        Assert.Null(msg.BodyText);
        Assert.Null(msg.BodyHtml);
        Assert.Equal("alice@example.com", msg.FromEmail);
    }

    [Fact]
    public async Task Parse_UnknownType_Throws()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _parser.ParseAsync(new { Type = "UnknownEnvelopeType" }));
    }

    [Fact]
    public async Task Parse_MissingMessage_Throws()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _parser.ParseAsync(new { Type = "Notification" }));
    }

    [Fact]
    public async Task Parse_MalformedMessage_Throws()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _parser.ParseAsync(new { Type = "Notification", Message = "not json" }));
    }

    [Fact]
    public async Task Parse_FallsBackToHeadersArrayForThreadingFields()
    {
        // commonHeaders only has from/to/subject (no messageId /
        // inReplyTo / references) — fall back to the raw headers array.
        var envelope = new
        {
            Type = "Notification",
            Message = JsonSerializer.Serialize(new
            {
                mail = new
                {
                    headers = new object[]
                    {
                        new { name = "Message-ID", value = "<fallback@mail.com>" },
                        new { name = "In-Reply-To", value = "<ticket-99@support.example.com>" },
                    },
                    commonHeaders = new
                    {
                        from = new[] { "alice@example.com" },
                        to = new[] { "support@example.com" },
                        subject = "Fallback",
                    },
                },
            }),
        };

        var msg = await _parser.ParseAsync(envelope);

        Assert.Equal("<fallback@mail.com>", msg.MessageId);
        Assert.Equal("<ticket-99@support.example.com>", msg.InReplyTo);
    }
}
